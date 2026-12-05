using System.Text;
using System.Text.Json;
using Kotoba.Core;
using Kotoba.Data;
using Kotoba.Data.Jobs;
using Kotoba.Manga;
using Kotoba.Ocr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Same ICU self-test as the API (NFKC must work).
if ("ｶﾞ".Normalize(NormalizationForm.FormKC) != "ガ")
{
    Console.Error.WriteLine("FATAL: Unicode normalization unavailable");
    return 2;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = AppContext.BaseDirectory });
var dataRoot = builder.Configuration["Kotoba:DataRoot"] ?? "/data";
var uploads = builder.Configuration["Kotoba:UploadsDir"] ?? Path.Combine(dataRoot, "uploads");
var models = builder.Configuration["Kotoba:ModelsDir"] ?? Path.Combine(dataRoot, "models");
var ocrSection = builder.Configuration.GetSection("Ocr");

builder.Services.AddKotobaData(new DataOptions { AppConnectionString = builder.Configuration.GetConnectionString("App") ?? "" });
builder.Services.AddSingleton(new WorkerPaths(uploads, models));
builder.Services.AddSingleton<Lazy<IOcrEngine>>(_ => new(() => new PaddleOcrEngine(new OcrOptions
{
    ModelsDir = Path.Combine(models, "ppocr"),
    Device = ocrSection["Device"] ?? "CPU",
    Threads = int.TryParse(ocrSection["Threads"], out var t) ? t : 3,
    MaxSize = int.TryParse(ocrSection["MaxSize"], out var m) ? m : 2560,
    RecognitionModel = ocrSection["RecognitionModel"] ?? "PP-OCRv6_small_rec",
    CacheDir = Path.Combine(dataRoot, "ov-cache"),
})));
builder.Services.AddSingleton<Lazy<IMangaOcr>>(_ => new(() => new MangaOcrEngine(new MangaOcrOptions { ModelsDir = models })));
builder.Services.AddScoped<IJobHandler, OcrJobHandler>();
builder.Services.AddQueueWorker(o =>
{
    o.Queues.Add(new QueueSpec(Queues.Ocr, 1, Heavy: true));
    o.Queues.Add(new QueueSpec(Queues.Manga, 1, Heavy: true));
});

await builder.Build().RunAsync();
return 0;

public sealed record WorkerPaths(string Uploads, string Models);

/// <summary>
/// Queue 'ocr' / 'manga': recognizes the uploaded image, stores the OCR result on the source and
/// hands over to the API's 'analyze' job (tokenizer and dictionary live in the API container).
/// </summary>
public sealed class OcrJobHandler(KotobaDb db, WorkerPaths paths, Lazy<IOcrEngine> ocr, Lazy<IMangaOcr> manga, ILogger<OcrJobHandler> logger) : IJobHandler
{
    public string Type => JobTypes.Ocr;

    public async Task HandleAsync(JobContext job, CancellationToken ct)
    {
        var sourceId = job.Payload.GetProperty("sourceId").GetInt64();
        var src = await db.Sources.AsTracking().FirstOrDefaultAsync(s => s.Id == sourceId, ct)
            ?? throw new PermanentJobFailure($"source {sourceId} not found (deleted?)");
        if (src.ImagePath is null) throw new PermanentJobFailure("source has no image");
        var root = Path.GetFullPath(paths.Uploads);
        var path = Path.GetFullPath(Path.Combine(root, src.ImagePath));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new PermanentJobFailure("bad image path");
        try
        {
            var started = DateTimeOffset.UtcNow;
            var result = src.OcrMode == "manga"
                ? await manga.Value.RecognizeAsync(path, ct)
                : await ocr.Value.RecognizeAsync(path, ct);
            result = LocateChars(result, path, sourceId);
            logger.LogInformation("OCR source {Source} ({Mode}): {Lines} lines in {Ms} ms", sourceId, src.OcrMode, result.Lines.Count, (DateTimeOffset.UtcNow - started).TotalMilliseconds);
            if (result.Lines.Count == 0) throw new PermanentJobFailure("图片中没有识别到文字");
            src.Ocr = JsonSerializer.Serialize(result, KotobaJson.Options);
            src.UpdatedAt = DateTimeOffset.UtcNow;
            JobQueue.Enqueue(db, new JobRequest(Queues.General, JobTypes.Analyze, KotobaJson.ToElement(new { sourceId }), Priority: 5, UserId: job.UserId, MaxAttempts: 3));
            await db.SaveChangesAsync(ct);
        }
        catch (Exception e) when ((job.IsLastAttempt || e is PermanentJobFailure) && e is not OperationCanceledException)
        {
            await db.Sources.Where(s => s.Id == sourceId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, "failed").SetProperty(s => s.Error, e.Message), CancellationToken.None);
            throw;
        }
    }

    /// <summary>Per-character boxes for the token highlights; on any failure the lines keep the even split.</summary>
    private OcrResult LocateChars(OcrResult result, string path, long sourceId)
    {
        try
        {
            using var page = OpenCvSharp.Cv2.ImRead(path, OpenCvSharp.ImreadModes.Color);
            return page.Empty() ? result : Kotoba.Ocr.CharLayout.Refine(result, page);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Character layout failed for source {Source}", sourceId);
            return result;
        }
    }
}
