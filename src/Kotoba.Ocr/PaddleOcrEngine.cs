using Kotoba.Core;
using OpenCvSharp;
using Sdcb.OpenVINO;
using Sdcb.OpenVINO.PaddleOCR;
using Sdcb.OpenVINO.PaddleOCR.Models;

namespace Kotoba.Ocr;

public sealed record OcrOptions
{
    /// <summary>Directory holding PP-OCRv6_small_det, PP-OCRv6_small_rec (or _medium_rec) and PP-LCNet_x1_0_textline_ori.</summary>
    public required string ModelsDir { get; init; }
    public string RecognitionModel { get; init; } = "PP-OCRv6_small_rec";
    /// <summary>"CPU" (default) or "GPU" (Intel iGPU; only after it passes the accuracy gate).</summary>
    public string Device { get; init; } = "CPU";
    public int Threads { get; init; } = 3;
    /// <summary>Longest image side fed to the detector (the library default of 960 shrinks phone screenshots too much).</summary>
    public int MaxSize { get; init; } = 2560;
    public float BoxThreshold { get; init; } = 0.3f;
    public float BoxScoreThreshold { get; init; } = 0.6f;
    public float UnclipRatio { get; init; } = 1.5f;
    public string? CacheDir { get; init; }
}

/// <summary>
/// IOcrEngine over Sdcb.OpenVINO.PaddleOCR with the PP-OCRv6 ONNX models (docs/backend-stack.md §2.2).
/// Runs on CPU by default; GPU is explicit (never AUTO) with static shapes, falling back to CPU.
/// Results are put in reading order: vertical pages → columns right-to-left, top-to-bottom.
/// </summary>
public sealed class PaddleOcrEngine : IOcrEngine, IDisposable
{
    private readonly PaddleOcrAll _ocr;
    private readonly Lock _lock = new();

    public PaddleOcrEngine(OcrOptions options)
    {
        var root = options.ModelsDir;
        var det = DetectionModel.FromDirectory(Path.Combine(root, "PP-OCRv6_small_det"), ModelVersion.V6);
        var cls = ClassificationModel.FromDirectory(Path.Combine(root, "PP-LCNet_x1_0_textline_ori"), ModelVersion.V6);
        var rec = RecognizationModel.FromV6Directory(Path.Combine(root, options.RecognitionModel));
        var model = new FullOcrModel(det, cls, rec);
        _ocr = Create(model, options, options.Device) ?? Create(model, options, "CPU")
            ?? throw new InvalidOperationException("OpenVINO could not compile the OCR models");
        _ocr.AllowRotateDetection = true;
        _ocr.Enable180Classification = true;
        _ocr.Detector.MaxSize = options.MaxSize;
        _ocr.Detector.BoxThreshold = options.BoxThreshold;
        _ocr.Detector.BoxScoreThreahold = options.BoxScoreThreshold;
        _ocr.Detector.UnclipRatio = options.UnclipRatio;
    }

    private static PaddleOcrAll? Create(FullOcrModel model, OcrOptions options, string device)
    {
        try
        {
            var dev = new DeviceOptions(device) { InferenceNumThreads = options.Threads };
            dev.Properties["EXECUTION_MODE_HINT"] = "ACCURACY";
            if (options.CacheDir is { } cache && device != "CPU")
            {
                Directory.CreateDirectory(cache);
                dev.Properties["CACHE_DIR"] = cache;
            }
            var po = new PaddleOcrOptions(dev);
            if (device != "CPU")
            {
                // On GPU the library otherwise silently uses 1024×1024 / 512.
                po.DetectionStaticSize = new Size(options.MaxSize, options.MaxSize);
                po.RecognitionStaticWidth = 960;
            }
            return new PaddleOcrAll(model, po);
        }
        catch (Exception) when (device != "CPU")
        {
            return null;
        }
    }

    public Task<OcrResult> RecognizeAsync(string imagePath, CancellationToken ct) => Task.Run(() => Recognize(imagePath), ct);

    public OcrResult Recognize(string imagePath)
    {
        // IMREAD_COLOR applies the JPEG EXIF orientation.
        using var mat = Cv2.ImRead(imagePath, ImreadModes.Color);
        if (mat.Empty()) throw new InvalidDataException("无法读取图片");
        PaddleOcrResult result;
        lock (_lock) result = _ocr.Run(mat);
        var lines = result.Regions
            .Where(r => !string.IsNullOrWhiteSpace(r.Text))
            .Select(r =>
            {
                var quad = Geometry.OrderClockwise(r.Rect.Points());
                var bounds = r.Rect.BoundingRect();
                var vertical = bounds.Height > bounds.Width * 1.3 && r.Text.Trim().Length > 1;
                return new OcrResultLine(quad, r.Text.Trim(), vertical, r.Score);
            })
            .ToList();
        return new OcrResult(mat.Width, mat.Height, Geometry.ReadingOrder(lines));
    }

    public void Dispose() => _ocr.Dispose();
}

public static class Geometry
{
    /// <summary>Four points clockwise starting at the top-left one.</summary>
    public static double[][] OrderClockwise(IReadOnlyList<Point2f> pts)
    {
        var cx = pts.Average(p => p.X);
        var cy = pts.Average(p => p.Y);
        var sorted = pts.OrderBy(p => Math.Atan2(p.Y - cy, p.X - cx)).ToList(); // clockwise in image coords (y down)
        var start = sorted.IndexOf(sorted.OrderBy(p => p.X + p.Y).First());
        return Enumerable.Range(0, 4).Select(i => sorted[(start + i) % 4]).Select(p => new[] { Math.Round(p.X, 1), Math.Round(p.Y, 1) }).ToArray();
    }

    private static (double MinX, double MinY, double MaxX, double MaxY) Bounds(double[][] q) =>
        (q.Min(p => p[0]), q.Min(p => p[1]), q.Max(p => p[0]), q.Max(p => p[1]));

    /// <summary>
    /// Horizontal pages: rows top-to-bottom (lines whose vertical extents overlap form a row), each
    /// row left-to-right. Vertical pages: columns right-to-left, each column top-to-bottom.
    /// </summary>
    public static List<OcrResultLine> ReadingOrder(IReadOnlyList<OcrResultLine> lines)
    {
        if (lines.Count < 2) return [.. lines];
        var vertical = lines.Count(l => l.Vertical) * 2 >= lines.Count;
        var items = lines.Select(l => (Line: l, B: Bounds(l.Box))).ToList();
        var groups = new List<List<(OcrResultLine Line, (double MinX, double MinY, double MaxX, double MaxY) B)>>();
        foreach (var it in vertical ? items.OrderByDescending(x => x.B.MaxX) : items.OrderBy(x => x.B.MinY))
        {
            var g = groups.FirstOrDefault(g =>
            {
                var a = g[0].B;
                return vertical
                    ? Overlap(a.MinX, a.MaxX, it.B.MinX, it.B.MaxX) > 0.5 * Math.Min(a.MaxX - a.MinX, it.B.MaxX - it.B.MinX)
                    : Overlap(a.MinY, a.MaxY, it.B.MinY, it.B.MaxY) > 0.5 * Math.Min(a.MaxY - a.MinY, it.B.MaxY - it.B.MinY);
            });
            if (g is null) groups.Add([it]);
            else g.Add(it);
        }
        return vertical
            ? groups.SelectMany(g => g.OrderBy(x => x.B.MinY)).Select(x => x.Line).ToList()
            : groups.SelectMany(g => g.OrderBy(x => x.B.MinX)).Select(x => x.Line).ToList();
    }

    private static double Overlap(double a0, double a1, double b0, double b1) => Math.Max(0, Math.Min(a1, b1) - Math.Max(a0, b0));
}
