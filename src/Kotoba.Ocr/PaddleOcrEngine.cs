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
    /// <summary>Read vertical columns as horizontal strips of upright characters (see UprightStack).
    /// False = the library's own pipeline, which turns a column 90° (much worse on vertical text;
    /// kept as the reference the OCR test set compares against).</summary>
    public bool UprightVertical { get; init; } = true;
}

/// <summary>
/// IOcrEngine over Sdcb.OpenVINO.PaddleOCR with the PP-OCRv6 ONNX models (docs/backend-stack.md §2.2).
/// Runs on CPU by default; GPU is explicit (never AUTO) with static shapes, falling back to CPU.
/// Vertical columns are recognised as strips of upright characters (UprightStack); line boxes stay
/// the detector's boxes. Results are put in reading order: vertical pages → tier by tier from the
/// top (段組), in each tier columns right-to-left, top-to-bottom; horizontal pages → rows.
/// </summary>
public sealed class PaddleOcrEngine : IOcrEngine, IDisposable
{
    private readonly PaddleOcrAll _ocr;
    private readonly OcrOptions _options;
    private readonly Lock _lock = new();

    public PaddleOcrEngine(OcrOptions options)
    {
        _options = options;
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
        PaddleOcrResultRegion[] regions;
        lock (_lock) regions = _options.UprightVertical ? Run(mat) : _ocr.Run(mat).Regions;
        var lines = regions
            .Where(r => !string.IsNullOrWhiteSpace(r.Text))
            .Select(r =>
            {
                var quad = Geometry.OrderClockwise(r.Rect.Points());
                var vertical = IsVertical(r.Rect) && r.Text.Trim().Length > 1;
                return new OcrResultLine(quad, r.Text.Trim(), vertical, r.Score);
            })
            .ToList();
        return new OcrResult(mat.Width, mat.Height, Geometry.ReadingOrder(lines));
    }

    private static bool IsVertical(RotatedRect r)
    {
        var bounds = r.BoundingRect();
        return bounds.Height > bounds.Width * 1.3;
    }

    /// <summary>
    /// PaddleOcrAll.Run with vertical columns read as upright strips (UprightStack). Horizontal lines,
    /// columns the stack leaves out (no usable ink, ruby, a doubtful pitch) and all lines of a page
    /// that looks turned are cropped by the library and turned by the 180° classifier, as in
    /// PaddleOcrAll. When the page has too few 、。 to tell its orientation, the stacked columns are
    /// also read from library crops and the reading the recogniser is surer of wins: glyphs stacked
    /// "upright" from a turned page lie on their side and read as low-confidence garbage. A failure
    /// in the stack falls back to the library for the whole page.
    /// </summary>
    private PaddleOcrResultRegion[] Run(Mat src)
    {
        var rects = _ocr.Detector.Run(src);
        var images = new Mat?[rects.Length];
        var library = new Mat?[rects.Length];
        var turned = new UprightStack.Strip?[rects.Length];
        var cells = new IReadOnlyList<UprightStack.Cell>?[rects.Length];
        try
        {
            var columns = Enumerable.Range(0, rects.Length).Where(i => IsVertical(rects[i])).ToArray();
            UprightStack.Strip?[]? strips = null;
            var orientation = UprightStack.Orientation.Upright;
            if (columns.Length > 0)
            {
                try { strips = UprightStack.Build(src, columns.Select(i => rects[i].Points()).ToList(), out orientation); }
                catch (Exception e) when (e is not OutOfMemoryException) { strips = null; }
            }
            for (var k = 0; strips is not null && k < columns.Length; k++)
                if (strips[k] is { } s) (images[columns[k]], cells[columns[k]], turned[columns[k]]) = (s.Image, s.Cells, s.Alternative);
            var check = orientation == UprightStack.Orientation.Unsure;
            for (var i = 0; i < rects.Length; i++)
            {
                if (images[i] is null) images[i] = LibraryCrop(src, rects[i]);
                else if (check) library[i] = LibraryCrop(src, rects[i]);
            }
            var stacked = Enumerable.Range(0, rects.Length).Where(i => library[i] is not null).ToArray();
            var withTurned = Enumerable.Range(0, rects.Length).Where(i => turned[i] is not null).ToArray();
            var results = RecognizeBatched([.. images!, .. stacked.Select(i => library[i]!), .. withTurned.Select(i => turned[i]!.Image)]);
            // A column with touching glyphs (a sideways Latin word?) keeps the reading with that run
            // turned upright when the recogniser is surer of it.
            for (var k = 0; k < withTurned.Length; k++)
            {
                var i = withTurned[k];
                var alt = results[rects.Length + stacked.Length + k];
                if (PreferTurned(results[i], alt)) (results[i], cells[i]) = (alt, turned[i]!.Cells);
            }
            if (stacked.Length > 0)
            {
                var fromLibrary = stacked.Select((i, k) => results[rects.Length + k]).ToArray();
                if (Confidence(fromLibrary) > Confidence(stacked.Select(i => results[i])))
                    for (var k = 0; k < stacked.Length; k++) (results[stacked[k]], cells[stacked[k]]) = (fromLibrary[k], null);
            }
            return rects.Select((r, i) => new PaddleOcrResultRegion(r,
                cells[i] is { } c ? UprightStack.Fix(results[i].Text, c) : results[i].Text, results[i].Score)).ToArray();
        }
        finally
        {
            foreach (var m in images) m?.Dispose();
            foreach (var m in library) m?.Dispose();
            foreach (var t in turned) t?.Image.Dispose();
        }
    }

    /// <summary>The library's crop of a line: turned horizontal, then by 180° when the classifier says so.</summary>
    private Mat LibraryCrop(Mat src, RotatedRect rect)
    {
        var image = PaddleOcrAll.GetRotateCropImage(src, rect);
        if (_ocr.Enable180Classification) _ocr.Classifier!.Run(image);
        return image;
    }

    /// <summary>
    /// Whether the column reading with its touching runs turned upright beats the plain one. Glyphs
    /// the recogniser cannot read are mostly dropped rather than misread, so the plain reading of a
    /// sideways word can look confident while it lost the word: the turned reading wins when it
    /// keeps more characters at about the same confidence, or is surer outright.
    /// </summary>
    private static bool PreferTurned(PaddleOcrRecognizerResult plain, PaddleOcrRecognizerResult turned)
    {
        static int Len(PaddleOcrRecognizerResult r) => r.Text.Count(c => !char.IsWhiteSpace(c));
        if (Len(turned) == 0) return false;
        if (Len(plain) == 0) return turned.Score >= 0.8;
        return turned.Score > plain.Score || (Len(turned) > Len(plain) && turned.Score >= plain.Score - 0.02);
    }

    /// <summary>Mean recogniser score per character over lines (an empty reading counts as one character of score 0).</summary>
    private static double Confidence(IEnumerable<PaddleOcrRecognizerResult> lines)
    {
        double sum = 0, n = 0;
        foreach (var r in lines)
        {
            var len = Math.Max(1, r.Text.Count(c => !char.IsWhiteSpace(c)));
            sum += (string.IsNullOrWhiteSpace(r.Text) ? 0 : r.Score) * len;
            n += len;
        }
        return n > 0 ? sum / n : 0;
    }

    /// <summary>
    /// Recognises line images in batches of similar aspect ratio. A batch is padded to its widest
    /// image, and the recogniser mixes context across its whole input, so a short line batched with
    /// long ones is read worse: on the test pages the short last column of a paragraph gained
    /// phantom characters (「た。」 → 「た二。」) and a つ became っ; read alone or with lines of similar
    /// length they were right. (PaddleOCR's own predictor also sorts lines by aspect ratio before
    /// batching.) With GPU static shapes every image is padded to the static width anyway.
    /// </summary>
    private PaddleOcrRecognizerResult[] RecognizeBatched(Mat[] images)
    {
        var ratios = new double[images.Length];
        for (var i = 0; i < images.Length; i++)
        {
            var size = images[i].Size();
            ratios[i] = (double)size.Width / Math.Max(1, size.Height);
        }
        var order = Enumerable.Range(0, images.Length).OrderBy(i => ratios[i]).ToArray();
        var results = new PaddleOcrRecognizerResult[images.Length];
        for (var k = 0; k < order.Length;)
        {
            // Padding of at most half the narrowest image's width (or two line heights for very short ones).
            var limit = Math.Max(1.5 * ratios[order[k]], ratios[order[k]] + 2);
            var batch = order.Skip(k).TakeWhile(i => ratios[i] <= limit).ToArray();
            var batchResults = _ocr.Recognizer.Run(batch.Select(i => images[i]).ToArray());
            for (var j = 0; j < batch.Length; j++) results[batch[j]] = batchResults[j];
            k += batch.Length;
        }
        return results;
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
    /// row left-to-right. Vertical pages: tier by tier from the top (see <see cref="Tiers"/>), in
    /// each tier columns right-to-left, each column top-to-bottom.
    /// </summary>
    public static List<OcrResultLine> ReadingOrder(IReadOnlyList<OcrResultLine> lines)
    {
        if (lines.Count < 2) return [.. lines];
        var vertical = lines.Count(l => l.Vertical) * 2 >= lines.Count;
        if (!vertical) return InLines([.. lines], vertical: false);
        var em = ColumnWidth(lines);
        return Tiers([.. lines], em, depth: 0).SelectMany(t => InLines(t, vertical: true)).ToList();
    }

    /// <summary>Columns right-to-left (vertical) or rows top-to-bottom: lines whose extents across
    /// the reading direction overlap by more than half form one column / row.</summary>
    private static List<OcrResultLine> InLines(List<OcrResultLine> lines, bool vertical)
    {
        if (lines.Count < 2) return lines;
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

    // ---- tiers (段組) --------------------------------------------------------------------------

    /// <summary>Tilts (degrees, both ways) tried for a gutter: photos turn the page and perspective
    /// tilts the gutter against the columns.</summary>
    private const double MaxTiltDeg = 6, TiltStepDeg = 0.5;
    /// <summary>A gutter between tiers is at least this many column widths (the detector's boxes are
    /// padded, so the gap between boxes is narrower than the white space).</summary>
    private const double MinGutter = 0.75;
    /// <summary>A gap beside a block that spans the tiers (a headline column) is at least this many
    /// times the usual gap between columns, and half a column width.</summary>
    private const double SideGapRatio = 1.8, MinSideGap = 0.5;

    /// <summary>
    /// The blocks of a vertical page in reading order, by recursive cuts (an XY cut). A gutter that no
    /// line crosses splits the lines into tiers read top to bottom: 段組 as in magazines, and a running
    /// head or page number apart from the text. Where a block spans the tiers on one side (a headline
    /// column), the lines are first cut beside it, at a gap wider than the usual gap between columns,
    /// when one side is in tiers and the other is not. Lines without such gutters are one block, so a
    /// page of one tier keeps the plain order: columns right to left.
    /// </summary>
    private static List<List<OcrResultLine>> Tiers(List<OcrResultLine> lines, double em, int depth)
    {
        if (lines.Count < 2 || depth > 12) return [lines];
        if (Gutter(lines, em) is { } tiers) return [.. Tiers(tiers.Before, em, depth + 1), .. Tiers(tiers.After, em, depth + 1)];
        if (SideCut(lines, em) is { } side) return [.. Tiers(side.Before, em, depth + 1), .. Tiers(side.After, em, depth + 1)];
        return [lines];
    }

    /// <summary>The widest band across all the lines that no line crosses (tilted by up to
    /// <see cref="MaxTiltDeg"/>), if at least <see cref="MinGutter"/> column widths: the lines above
    /// it and the lines below.</summary>
    private static (List<OcrResultLine> Before, List<OcrResultLine> After)? Gutter(List<OcrResultLine> lines, double em)
    {
        var best = MinGutter * em;
        (double At, (double X, double Y) Axis)? cut = null;
        for (var deg = -MaxTiltDeg; deg <= MaxTiltDeg + 1e-9; deg += TiltStepDeg)
        {
            var a = deg * Math.PI / 180;
            var down = (X: -Math.Sin(a), Y: Math.Cos(a));
            if (WidestGap(lines, down) is { } g && g.Width > best) { best = g.Width; cut = (g.At, down); }
        }
        if (cut is not { } c) return null;
        var before = lines.Where(l => Extent(l.Box, c.Axis).Max < c.At).ToList();
        var after = lines.Where(l => Extent(l.Box, c.Axis).Max >= c.At).ToList();
        return (before, after);
    }

    /// <summary>The widest gap between the lines' extents along <paramref name="axis"/> and its middle.</summary>
    private static (double Width, double At)? WidestGap(List<OcrResultLine> lines, (double X, double Y) axis)
    {
        var spans = lines.Select(l => Extent(l.Box, axis)).OrderBy(s => s.Min).ToList();
        var end = spans[0].Max;
        (double Width, double At)? best = null;
        for (var i = 1; i < spans.Count; i++)
        {
            var gap = spans[i].Min - end;
            if (gap > 0 && (best is null || gap > best.Value.Width)) best = (gap, end + gap / 2);
            end = Math.Max(end, spans[i].Max);
        }
        return best;
    }

    /// <summary>A cut between columns, from the right, at a gap wider than the usual one, where the
    /// lines on one side have a gutter between tiers and the lines on the other side do not.</summary>
    private static (List<OcrResultLine> Before, List<OcrResultLine> After)? SideCut(List<OcrResultLine> lines, double em)
    {
        var right = AcrossColumns(lines);
        var spans = lines.Select(l => (Line: l, S: Extent(l.Box, right))).OrderByDescending(x => x.S.Max).ToList();
        var gaps = new List<(double Width, int First)>();
        var edge = spans[0].S.Min;
        for (var i = 1; i < spans.Count; i++)
        {
            var gap = edge - spans[i].S.Max;
            if (gap > 0) gaps.Add((gap, i));
            edge = Math.Min(edge, spans[i].S.Min);
        }
        var widths = gaps.Select(g => g.Width).Order().ToList();
        var usual = widths.Count >= 3 ? widths[widths.Count / 2] : 0;
        foreach (var (width, first) in gaps)
        {
            if (width < SideGapRatio * usual || width < MinSideGap * em) continue;
            var before = spans.Take(first).Select(x => x.Line).ToList();
            var after = spans.Skip(first).Select(x => x.Line).ToList();
            if ((Gutter(before, em) is null) != (Gutter(after, em) is null)) return (before, after);
        }
        return null;
    }

    /// <summary>The unit vector across the columns, pointing right: the columns' median tilt.</summary>
    private static (double X, double Y) AcrossColumns(List<OcrResultLine> lines)
    {
        var tilts = new List<double>();
        foreach (var l in lines.Where(l => l.Vertical && l.Box.Length == 4))
        {
            var q = l.Box;
            double vx = (q[3][0] - q[0][0] + q[2][0] - q[1][0]) / 2, vy = (q[3][1] - q[0][1] + q[2][1] - q[1][1]) / 2;
            if (vy > 0) tilts.Add(Math.Atan2(-vx, vy));
        }
        if (tilts.Count == 0) return (1, 0);
        tilts.Sort();
        var a = tilts[tilts.Count / 2];
        return (Math.Cos(a), Math.Sin(a));
    }

    /// <summary>The median width of the vertical lines (a column's thickness), else of all lines.</summary>
    private static double ColumnWidth(IReadOnlyList<OcrResultLine> lines)
    {
        static double Thickness(OcrResultLine l)
        {
            var b = Bounds(l.Box);
            return Math.Min(b.MaxX - b.MinX, b.MaxY - b.MinY);
        }
        var widths = lines.Where(l => l.Vertical).Select(Thickness).Order().ToList();
        if (widths.Count == 0) widths = lines.Select(Thickness).Order().ToList();
        return Math.Max(1, widths[widths.Count / 2]);
    }

    private static (double Min, double Max) Extent(double[][] box, (double X, double Y) axis)
    {
        double min = double.MaxValue, max = double.MinValue;
        foreach (var p in box)
        {
            var s = p[0] * axis.X + p[1] * axis.Y;
            min = Math.Min(min, s);
            max = Math.Max(max, s);
        }
        return (min, max);
    }
}
