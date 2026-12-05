using System.Security.Claims;
using System.Text.Json;
using Kotoba.Api.Infrastructure;
using Kotoba.Api.Services;
using Kotoba.Core;
using Kotoba.Core.Contracts;
using Kotoba.Data;
using Kotoba.Data.Jobs;
using Kotoba.Import;
using Microsoft.EntityFrameworkCore;

namespace Kotoba.Api.Endpoints;

/// <summary>/analyze, /sources, /jobs, /dict.</summary>
public static class ContentEndpoints
{
    public const int MaxTextLength = 50_000;
    public const long MaxImageBytes = 15 * 1024 * 1024;

    private static async Task<Analysis> AnalyzeAndSaveAsync(string text, string? title, bool save, SourceType type, AnalysisService analysis, KotobaDb db, ClaimsPrincipal p, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) throw ApiException.Validation("文本不能为空");
        if (text.Length > MaxTextLength) throw ApiException.Validation($"文本最多 {MaxTextLength} 字");
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var sentences = await analysis.BuildSentencesAsync(text, ct);
        var withStatus = await analysis.ApplyStatusesAsync(sentences, ct);
        var difficulty = AnalysisService.Difficulty(withStatus);
        SourceSummary? summary = null;
        if (save)
        {
            var now = DateTimeOffset.UtcNow;
            var row = new SourceRow
            {
                UserId = p.UserId(),
                Type = Wire.Name(type),
                Title = AnalysisService.Title(text, title),
                Text = text,
                CharCount = text.Length,
                Status = "ready",
                Analysis = analysis.Store(sentences, null),
                Difficulty = JsonSerializer.Serialize(difficulty, KotobaJson.Options),
                DifficultyRank = AnalysisService.DifficultyRank(difficulty),
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Sources.Add(row);
            await db.SaveChangesAsync(ct);
            summary = AnalysisService.Summary(row, difficulty);
        }
        return new Analysis { Source = summary, Text = text, Sentences = withStatus, Difficulty = difficulty };
    }

    public static void Map(RouteGroupBuilder api)
    {
        var analyze = api.MapGroup("/analyze").RequireAuthorization();

        analyze.MapPost("/text", (AnalyzeTextRequest req, AnalysisService analysis, KotobaDb db, ClaimsPrincipal p, CancellationToken ct) =>
            AnalyzeAndSaveAsync(req.Text ?? "", req.Title, req.Save ?? true, SourceType.Text, analysis, db, p, ct));

        analyze.MapPost("/url", async (AnalyzeUrlRequest req, ArticleExtractor extractor, AnalysisService analysis, KotobaDb db, ClaimsPrincipal p, CancellationToken ct) =>
        {
            if (!Uri.TryCreate(req.Url?.Trim(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
                throw ApiException.Validation("请输入以 http:// 或 https:// 开头的网址");
            ExtractedArticle article;
            try
            {
                article = await extractor.ExtractAsync(url, ct);
            }
            catch (ArticleFetchException e)
            {
                throw new ApiException(422, ErrorCodes.FetchFailed, "无法读取网页", e.Message);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                throw new ApiException(422, ErrorCodes.FetchFailed, "无法读取网页", e.InnerException is ArticleFetchException f ? f.Message : "连接失败或超时");
            }
            var text = article.Text.Length > MaxTextLength ? article.Text[..MaxTextLength] : article.Text;
            return await AnalyzeAndSaveAsync(text, article.Title, true, SourceType.Url, analysis, db, p, ct);
        });

        analyze.MapPost("/image", async (HttpRequest http, KotobaDb db, KotobaOptions options, ClaimsPrincipal p, CancellationToken ct) =>
        {
            if (!http.HasFormContentType) throw ApiException.Validation("需要 multipart/form-data");
            var form = await http.ReadFormAsync(ct);
            var file = form.Files.GetFile("file") ?? throw ApiException.Validation("缺少图片文件");
            if (file.Length == 0 || file.Length > MaxImageBytes) throw ApiException.Validation("图片需小于 15 MB");
            var modeText = form["mode"].FirstOrDefault() ?? "general";
            if (!Wire.TryParse<OcrMode>(modeText, out var mode)) throw ApiException.Validation("mode 必须是 general 或 manga");
            var uid = p.UserId();

            var head = new byte[16];
            await using (var s = file.OpenReadStream()) _ = await s.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
            var ext = ImageExtension(head) ?? throw ApiException.Validation("只支持 JPEG、PNG 或 WebP 图片");

            var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == uid, ct);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var used = await db.UsageCounters.AsNoTracking().Where(u => u.UserId == uid && u.Day == today).Select(u => u.Ocr).FirstOrDefaultAsync(ct);
            if (used >= user.OcrPerDay) throw new ApiException(429, ErrorCodes.QuotaExceeded, "已超出今日识别次数");
            var stored = await db.Sources.Where(s => s.UserId == uid).SumAsync(s => (long?)s.ImageBytes, ct) ?? 0;
            if (stored + file.Length > (long)user.StorageMb * 1024 * 1024) throw new ApiException(429, ErrorCodes.QuotaExceeded, "存储空间已满");

            var dir = Path.Combine(options.Uploads, uid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Directory.CreateDirectory(dir);
            var name = $"{Guid.NewGuid():N}.{ext}";
            var path = Path.Combine(dir, name);
            await using (var fs = File.Create(path)) await file.CopyToAsync(fs, ct);

            var now = DateTimeOffset.UtcNow;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var title = form["title"].FirstOrDefault()?.Trim();
            var source = new SourceRow
            {
                UserId = uid,
                Type = Wire.Name(SourceType.Image),
                Title = string.IsNullOrEmpty(title) ? "图片" : title[..Math.Min(title.Length, 200)],
                Status = "pending",
                OcrMode = Wire.Name(mode),
                ImagePath = Path.Combine(uid.ToString(System.Globalization.CultureInfo.InvariantCulture), name),
                ImageBytes = file.Length,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Sources.Add(source);
            await db.SaveChangesAsync(ct);
            var job = JobQueue.Enqueue(db, new JobRequest(mode == OcrMode.Manga ? Queues.Manga : Queues.Ocr, JobTypes.Ocr,
                KotobaJson.ToElement(new { sourceId = source.Id, mode = Wire.Name(mode) }), Priority: 5, UserId: uid, MaxAttempts: 2));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into usage_counters (user_id, day, ocr) values ({uid}, {today}, 1)
                on conflict (user_id, day) do update set ocr = usage_counters.ocr + 1
                """, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Json(new AnalyzeImageAccepted(job.Id, source.Id), KotobaJson.Options, statusCode: 202);
        }).DisableAntiforgery();

        api.MapGet("/jobs/{id:long}", async (long id, ClaimsPrincipal p, KotobaDb db, AnalysisService analysis, CancellationToken ct) =>
        {
            var uid = p.UserId();
            var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id && j.UserId == uid, ct) ?? throw ApiException.NotFound("任务");
            var (type, status, error, result) = await PublicStateAsync(job, db, analysis, withResult: true, ct);
            return Results.Ok(new JobDto { Id = job.Id, Type = type, Status = status, Error = error, Result = result, CreatedAt = job.CreatedAt, UpdatedAt = job.UpdatedAt });
        }).RequireAuthorization();

        var sources = api.MapGroup("/sources").RequireAuthorization();

        sources.MapGet("", async (HttpRequest http, KotobaDb db, CancellationToken ct) =>
        {
            var q = http.Query;
            IQueryable<SourceRow> query = db.Sources.AsNoTracking().Where(s => s.Status != "failed");
            if (Wire.TryParse<SourceType>(q["type"], out var type)) { var t = Wire.Name(type); query = query.Where(s => s.Type == t); }
            // Parts of imported works are listed under /works, or here with ?work={id}.
            query = long.TryParse(q["work"], out var workId) ? query.Where(s => s.WorkId == workId) : query.Where(s => s.WorkId == null);
            query = q["sort"].FirstOrDefault() == "difficulty"
                ? query.OrderBy(s => s.DifficultyRank == null).ThenBy(s => s.DifficultyRank).ThenByDescending(s => s.Id)
                : query.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id);
            var (offset, limit) = Paging.Parse(q["cursor"], q["limit"], 20, 100);
            var rows = await query.Skip(offset).Take(limit + 1)
                .Select(s => new SourceRow { Id = s.Id, UserId = s.UserId, Type = s.Type, Title = s.Title, CharCount = s.CharCount, Difficulty = s.Difficulty, ImagePath = s.ImagePath, CreatedAt = s.CreatedAt, Status = s.Status })
                .ToListAsync(ct);
            return Results.Ok(new Paged<SourceSummary>(rows.Take(limit).Select(s => AnalysisService.Summary(s)).ToList(), rows.Count > limit ? Paging.Cursor(offset + limit) : null));
        });

        sources.MapGet("/{id:long}", async (long id, KotobaDb db, AnalysisService analysis, WorkService works, CancellationToken ct) =>
        {
            var src = await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) ?? throw ApiException.NotFound("文章");
            if (src.WorkId is { } workId)
            {
                // A part whose queued analysis has not run yet (or failed) is analysed now.
                if (src.Status is "pending" or "failed")
                {
                    src = await db.Sources.AsTracking().FirstAsync(s => s.Id == id, ct);
                    src.Status = "pending";
                    await analysis.AnalyzePendingTextAsync(src, ct);
                }
                await works.MarkOpenedAsync(workId, id, ct);
            }
            if (src.Status == "pending") throw new ApiException(409, ErrorCodes.Validation, "图片还在识别中");
            if (src.Status == "failed") throw new ApiException(422, ErrorCodes.OcrFailed, "文字识别失败", src.Error);
            return Results.Ok(await analysis.ToAnalysisAsync(src, ct));
        });

        sources.MapGet("/{id:long}/image", async (long id, KotobaDb db, KotobaOptions options, CancellationToken ct) =>
        {
            var src = await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) ?? throw ApiException.NotFound("图片");
            if (src.ImagePath is null) throw ApiException.NotFound("图片");
            var path = SafeUploadPath(options, src.ImagePath);
            if (!File.Exists(path)) throw ApiException.NotFound("图片");
            var contentType = Path.GetExtension(path) switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };
            return Results.File(path, contentType, enableRangeProcessing: false);
        });

        sources.MapDelete("/{id:long}", async (long id, KotobaDb db, KotobaOptions options, CancellationToken ct) =>
        {
            var src = await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) ?? throw ApiException.NotFound("文章");
            await db.Sources.Where(s => s.Id == id).ExecuteDeleteAsync(ct);
            if (src.ImagePath is not null)
            {
                try { File.Delete(SafeUploadPath(options, src.ImagePath)); } catch (IOException) { }
            }
            return Results.NoContent();
        });

        var dict = api.MapGroup("/dict").RequireAuthorization();

        dict.MapGet("/lookup", async (string? lemma, string? reading, bool? generate, DictionaryService dictionary, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(lemma) || lemma.Length > 100) throw ApiException.Validation("lemma 不能为空");
            return Results.Ok(await dictionary.LookupAsync(lemma.Trim(), string.IsNullOrWhiteSpace(reading) ? null : reading.Trim(), generate ?? false, ct));
        });

        dict.MapGet("/search", async (string? q, int? limit, DictionaryService dictionary, CancellationToken ct) =>
            Results.Ok(string.IsNullOrWhiteSpace(q) ? [] : await dictionary.SearchAsync(q, limit ?? 20, ct)));
    }

    /// <summary>Maps the internal queue job to the contract Job (OCR jobs finish when the source is analysed).</summary>
    public static async Task<(PublicJobType Type, PublicJobStatus Status, string? Error, Analysis? Result)> PublicStateAsync(
        JobRow job, KotobaDb db, AnalysisService? analysis, bool withResult, CancellationToken ct)
    {
        var type = job.Type switch { JobTypes.AiGloss => PublicJobType.AiGloss, JobTypes.Translate => PublicJobType.Translate, _ => PublicJobType.Ocr };
        PublicJobStatus Map(string s) => s switch { "queued" => PublicJobStatus.Queued, "running" => PublicJobStatus.Running, "done" => PublicJobStatus.Done, _ => PublicJobStatus.Failed };
        if (type != PublicJobType.Ocr) return (type, Map(job.Status), job.Status is "failed" or "dead" ? job.LastError : null, null);
        if (job.Status is "failed" or "dead") return (type, PublicJobStatus.Failed, "文字识别失败", null);
        if (job.Status is "queued") return (type, PublicJobStatus.Queued, null, null);
        using var payload = JsonDocument.Parse(job.Payload);
        var sourceId = payload.RootElement.GetProperty("sourceId").GetInt64();
        var src = await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sourceId, ct);
        if (src is null) return (type, PublicJobStatus.Failed, "图片已被删除", null);
        if (src.Status == "failed") return (type, PublicJobStatus.Failed, src.Error ?? "文字识别失败", null);
        if (src.Status != "ready") return (type, PublicJobStatus.Running, null, null);
        return (type, PublicJobStatus.Done, null, withResult && analysis is not null ? await analysis.ToAnalysisAsync(src, ct) : null);
    }

    public static string SafeUploadPath(KotobaOptions options, string relative)
    {
        var root = Path.GetFullPath(options.Uploads);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw ApiException.NotFound("图片");
        return full;
    }

    private static string? ImageExtension(byte[] h)
    {
        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return "jpg";
        if (h.Length >= 8 && h[0] == 0x89 && h[1] == 0x50 && h[2] == 0x4E && h[3] == 0x47) return "png";
        if (h.Length >= 12 && h[0] == (byte)'R' && h[1] == (byte)'I' && h[2] == (byte)'F' && h[3] == (byte)'F'
            && h[8] == (byte)'W' && h[9] == (byte)'E' && h[10] == (byte)'B' && h[11] == (byte)'P') return "webp";
        return null;
    }
}
