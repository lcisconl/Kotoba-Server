using OpenCvSharp;

namespace Kotoba.Ocr;

/// <summary>
/// Turns vertical text columns into horizontal strips of upright characters, so the recogniser
/// (trained mostly on horizontal lines) reads them as ordinary horizontal text.
/// <para>
/// Why: the library's own crop turns a column 90° and feeds it as a line of sideways glyphs. The
/// PP-OCR recognisers read that poorly: on the book-like test pages (tools/ocr-testset --pages) the
/// small model dropped most punctuation and 「ー」 and many small kana (≈15% CER). Re-laid upright,
/// the same model reads those columns almost without error.
/// </para>
/// <para>
/// How: each column is warped upright and binarised; the page's character pitch is measured from
/// the rhythm of ink along the columns; a dynamic program cuts every column into character cells
/// (about one pitch long, edges in the gaps between glyphs, half cells allowed for trimmed
/// punctuation). The cells are then laid left-to-right. Glyph forms that only exist in vertical
/// writing are recognised by measurement and turned back into their horizontal forms: a lone
/// vertical bar (ー, ～), a column of dots (…) and wide flat strokes in one half of their cell
/// (「」『』（）) are rotated 90° counter-clockwise; tiny marks in the top-right of their cell (、。)
/// are moved to the bottom-left, where horizontal writing puts them; small kana (shifted right in
/// vertical writing) are set on the baseline. After recognition, <see cref="Fix"/> uses the same
/// measurements to settle look-alikes the recogniser confuses (ー/一, small/full-size kana).
/// </para>
/// </summary>
public static class UprightStack
{
    /// <summary>Upright: copied as is. Rotated: turned 90° CCW. Moved: offset mirrored on the diagonal
    /// (、。). Small: set on the baseline, as small kana sit in horizontal text. Blank: no ink.</summary>
    public enum Form { Upright, Rotated, Moved, Small, Blank }

    /// <summary>One character cell: rows [Start, End) of the upright column, and how it is laid out in the strip.</summary>
    public readonly record struct Cell(int Start, int End, Form Form, Shape Shape);

    /// <summary>Measurements of the ink in one cell, in units of the pitch; offsets are from the cell centre
    /// (Ox to the right of the glyph band's centre, Oy down the column).</summary>
    /// <param name="Parts">Connected ink parts, ignoring specks.</param>
    /// <param name="MaxPart">Longest side of the largest connected part.</param>
    /// <param name="Density">Ink pixels / bounding-box area.</param>
    public readonly record struct Shape(double W, double H, double Ox, double Oy, int Parts, double MaxPart, double Density)
    {
        public double Size => Math.Max(W, H);
    }

    /// <summary>
    /// The binarised upright column: ink mask (1 = ink, row-major), the band across the column that
    /// holds its glyphs, and the inked extent along it. Coordinates are pixels of the warped column.
    /// </summary>
    /// <param name="Rhythm">Normalised autocorrelation of the ink profile along the column by lag (px);
    /// null when the column is too short to measure it.</param>
    public sealed record InkMask(byte[] Ink, int Width, int Height, int BandLeft, int BandRight, int FirstInk, int LastInk, double[]? Rhythm)
    {
        public double BandCenter => (BandLeft + BandRight) / 2.0;
        public int BandWidth => BandRight - BandLeft + 1;
        public int InkLength => LastInk - FirstInk + 1;
    }

    /// <summary>An upright column ready to be cut and stacked: gray image (background outside the
    /// line's region), its background level and its ink.</summary>
    public sealed class Column(Mat gray, byte background, InkMask mask) : IDisposable
    {
        public Mat Gray { get; } = gray;
        public byte Background { get; } = background;
        public InkMask Mask { get; } = mask;
        public void Dispose() => Gray.Dispose();
    }

    /// <summary>A column laid out as a horizontal BGR image for the recogniser (owned by the caller),
    /// with the cells it was cut into and the pitch used.</summary>
    public sealed record Strip(Mat Image, IReadOnlyList<Cell> Cells, double Pitch);

    private const double ExtendAcross = 0.35; // crop margin across the column, × box width
    private const double ExtendAlong = 1.2;   // crop margin along the column, × box width (room for cells past the ink)
    private const double RoiAcross = 0.2;     // ink kept beyond the detector box across the column, × box width
    private const double RoiAlong = 0.15;     // ... and along it
    private const int MaxColumnWidth = 96;    // columns are scaled down so a typical box is this wide (px)

    /// <summary>
    /// Builds the strips for the vertical columns of a page (detector boxes, page pixels). One scale
    /// and one character pitch serve the whole page, so a short last column is cut like the full
    /// ones. Entries are null where a box holds no usable ink. Returns null when the page looks
    /// sideways (<see cref="Sideways"/>): its tall boxes are horizontal lines and are better read
    /// as rotated lines.
    /// </summary>
    public static Strip?[]? Build(Mat page, IReadOnlyList<Point2f[]> boxes)
    {
        var columns = new Column?[boxes.Count];
        var strips = new Strip?[boxes.Count];
        try
        {
            using (var gray = new Mat())
            {
                switch (page.Channels())
                {
                    case 1: page.CopyTo(gray); break;
                    case 4: Cv2.CvtColor(page, gray, ColorConversionCodes.BGRA2GRAY); break;
                    default: Cv2.CvtColor(page, gray, ColorConversionCodes.BGR2GRAY); break;
                }
                var scale = PageScale(boxes);
                for (var k = 0; k < boxes.Count; k++) columns[k] = Prepare(gray, boxes[k], scale);
            }
            var pagePitch = PagePitch(columns.OfType<Column>().Select(c => c.Mask).ToList());
            var pitches = new double[boxes.Count];
            var cells = new List<Cell>?[boxes.Count];
            for (var k = 0; k < boxes.Count; k++)
            {
                if (columns[k] is not { } c) continue;
                pitches[k] = ColumnPitch(c.Mask, pagePitch);
                cells[k] = Cut(c.Mask, pitches[k]);
            }
            if (Sideways(cells.OfType<List<Cell>>().SelectMany(x => x))) return null;
            for (var k = 0; k < boxes.Count; k++)
                if (columns[k] is { } c) strips[k] = new Strip(Stack(c, cells[k]!, pitches[k]), cells[k]!, pitches[k]);
            return strips;
        }
        catch
        {
            foreach (var s in strips) s?.Image.Dispose();
            throw;
        }
        finally
        {
            foreach (var c in columns) c?.Dispose();
        }
    }

    /// <summary>Box width across the column (px) of a detector box.</summary>
    public static double BoxWidth(Point2f[] box)
    {
        var q = Geometry.OrderClockwise(box);
        return (Math.Sqrt(Sq(q[1][0] - q[0][0]) + Sq(q[1][1] - q[0][1])) + Math.Sqrt(Sq(q[2][0] - q[3][0]) + Sq(q[2][1] - q[3][1]))) / 2;
    }

    /// <summary>One scale for all columns of a page (so their pitches compare): typical box width → MaxColumnWidth px.
    /// Large photos are scaled down, which keeps the per-pixel work bounded; small text is never scaled up.</summary>
    public static double PageScale(IEnumerable<Point2f[]> verticalBoxes)
    {
        var widths = verticalBoxes.Select(BoxWidth).Order().ToList();
        return widths.Count == 0 ? 1 : Math.Min(1.0, MaxColumnWidth / Math.Max(1, widths[widths.Count / 2]));
    }

    /// <summary>Warps the column under a detector box upright (scaled by <paramref name="s"/>) and
    /// binarises it. Null if it holds no usable ink.</summary>
    public static Column? Prepare(Mat grayPage, Point2f[] box, double s)
    {
        var q = Geometry.OrderClockwise(box);
        Point2d P(int i) => new(q[i][0], q[i][1]);
        Point2d tl = P(0), tr = P(1), br = P(2), bl = P(3);
        var w = (Len(tr - tl) + Len(br - bl)) / 2;
        var h = (Len(bl - tl) + Len(br - tr)) / 2;
        if (w * s < 4 || h * s < 4) return null;
        var ex = Unit((tr - tl) + (br - bl));
        var ey = Unit((bl - tl) + (br - tr));
        var mx = ExtendAcross * w;
        var my = ExtendAlong * w;
        var W = (int)Math.Round((w + 2 * mx) * s);
        var H = (int)Math.Round((h + 2 * my) * s);
        Point2f F(Point2d p) => new((float)p.X, (float)p.Y);
        var src = new[]
        {
            F(tl - ex * mx - ey * my), F(tr + ex * mx - ey * my),
            F(br + ex * mx + ey * my), F(bl - ex * mx + ey * my),
        };
        var dst = new[] { new Point2f(0, 0), new Point2f(W, 0), new Point2f(W, H), new Point2f(0, H) };
        var gray = new Mat();
        using (var m = Cv2.GetPerspectiveTransform(src, dst))
            Cv2.WarpPerspective(grayPage, gray, m, new Size(W, H), InterpolationFlags.Area, BorderTypes.Replicate);

        // Region that may hold this line's ink; everything else becomes background (neighbouring
        // columns must not leak into the strip).
        var x0 = Math.Max(0, (int)Math.Floor((mx - RoiAcross * w) * s));
        var x1 = Math.Min(W, (int)Math.Ceiling((mx + w + RoiAcross * w) * s));
        var y0 = Math.Max(0, (int)Math.Floor((my - RoiAlong * w) * s));
        var y1 = Math.Min(H, (int)Math.Ceiling((my + h + RoiAlong * w) * s));
        if (x1 - x0 < 4 || y1 - y0 < 4) { gray.Dispose(); return null; }

        double threshold;
        bool darkInk;
        using (var roi = new Mat(gray, new Rect(x0, y0, x1 - x0, y1 - y0)))
        using (var bin = new Mat())
        {
            threshold = Cv2.Threshold(roi, bin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
            var bright = Cv2.CountNonZero(bin);
            darkInk = bright * 2 >= bin.Rows * bin.Cols; // ink is the minority class (also white-on-dark)
        }
        var ink = new byte[W * H];
        var bgSum = 0L; var bgCount = 0;
        gray.GetArray(out byte[] pixels);
        for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++)
        {
            var v = pixels[y * W + x];
            if (darkInk ? v < threshold : v > threshold) ink[y * W + x] = 1;
            else { bgSum += v; bgCount++; }
        }
        var bg = (byte)(bgCount > 0 ? bgSum / bgCount : 255);
        if (y0 > 0) gray[new Rect(0, 0, W, y0)].SetTo(bg);
        if (y1 < H) gray[new Rect(0, y1, W, H - y1)].SetTo(bg);
        if (x0 > 0) gray[new Rect(0, 0, x0, H)].SetTo(bg);
        if (x1 < W) gray[new Rect(x1, 0, W - x1, H)].SetTo(bg);

        var mask = Analyze(ink, W, H, new Rect(x0, y0, x1 - x0, y1 - y0), w * s);
        if (mask is null) { gray.Dispose(); return null; }
        return new Column(gray, bg, mask);
    }

    /// <summary>
    /// Measures a binarised column whose ink lies inside <paramref name="roi"/>: removes specks, finds
    /// the glyph band (the run of inked columns around the strongest one; a furigana line beside it
    /// is cut off by the gap) and the column's ink rhythm. Null when there is no ink.
    /// </summary>
    /// <param name="boxWidth">The detector box width at this scale (px), for the largest gap inside the band.</param>
    public static InkMask? Analyze(byte[] ink, int width, int height, Rect roi, double boxWidth)
    {
        RemoveSpecks(ink, width, height, roi);
        var cross = new double[width];
        for (var y = roi.Top; y < roi.Bottom; y++)
        for (var x = roi.Left; x < roi.Right; x++)
            cross[x] += ink[y * width + x];
        var peak = 0;
        for (var x = 0; x < width; x++) if (cross[x] > cross[peak]) peak = x;
        if (cross[peak] < 2) return null;
        var thr = Math.Max(1, 0.04 * cross[peak]);
        var maxGap = Math.Max(2, (int)(0.08 * boxWidth));
        int left = peak, right = peak;
        for (int x = peak - 1, gap = 0; x >= 0; x--)
        {
            if (cross[x] >= thr) { left = x; gap = 0; }
            else if (++gap > maxGap) break;
        }
        for (int x = peak + 1, gap = 0; x < width; x++)
        {
            if (cross[x] >= thr) { right = x; gap = 0; }
            else if (++gap > maxGap) break;
        }
        var rows = RowProfile(ink, width, height, left, right);
        int first = -1, last = -1;
        for (var y = 0; y < height; y++) if (rows[y] > 0) { if (first < 0) first = y; last = y; }
        if (first < 0) return null;
        var rhythm = Autocorrelation(rows, first, last, (int)Math.Ceiling(1.6 * (right - left + 1)));
        return new InkMask(ink, width, height, left, right, first, last, rhythm);
    }

    /// <summary>The typical pitch / band-width ratio of a column, used when its rhythm cannot be measured.</summary>
    public const double PitchPerBand = 1.08;

    /// <summary>
    /// The page's character pitch (px at the page scale): the strongest common period of the columns'
    /// ink rhythm, searched near the typical glyph band. NaN when no column is long enough or the
    /// rhythm shows no period.
    /// </summary>
    public static double PagePitch(IReadOnlyList<InkMask> columns)
    {
        var withRhythm = columns.Where(c => c.Rhythm is not null).ToList();
        if (withRhythm.Count == 0) return double.NaN;
        var band = withRhythm.Select(c => c.BandWidth).Order().ElementAt(withRhythm.Count / 2);
        var maxLag = withRhythm.Max(c => c.Rhythm!.Length) - 1;
        var sum = new double[maxLag + 1];
        foreach (var c in withRhythm)
        {
            // Columns of another font size do not vote.
            if (c.BandWidth < 0.75 * band || c.BandWidth > 1.33 * band) continue;
            for (var t = 0; t < c.Rhythm!.Length; t++) sum[t] += c.InkLength * c.Rhythm[t];
        }
        // Mixed kana and kanji give a weak rhythm (the pitch peak is often only 0.1–0.2 of lag 0 on
        // crisp renders), but summed over several columns its position is reliable; a single
        // column needs a stronger peak (ColumnPitch).
        return Peak(sum, (int)Math.Floor(0.85 * band), Math.Min(maxLag - 1, (int)Math.Ceiling(1.5 * band)), minStrength: 0.08);
    }

    /// <summary>
    /// A column's pitch: the page pitch when the column's glyph band fits it (same font size), refined
    /// by the column's own rhythm when it is long enough; else the column's own rhythm or its band.
    /// </summary>
    public static double ColumnPitch(InkMask c, double pagePitch)
    {
        var fits = !double.IsNaN(pagePitch) && c.BandWidth >= 0.55 * pagePitch && c.BandWidth <= 1.05 * pagePitch;
        if (fits)
        {
            if (c.Rhythm is { } r && c.InkLength >= 10 * pagePitch)
            {
                var own = Peak(r, (int)Math.Floor(0.94 * pagePitch), Math.Min(r.Length - 2, (int)Math.Ceiling(1.06 * pagePitch)));
                if (!double.IsNaN(own)) return own;
            }
            return pagePitch;
        }
        if (c.Rhythm is { } rr)
        {
            var own = Peak(rr, (int)Math.Floor(0.85 * c.BandWidth), Math.Min(rr.Length - 2, (int)Math.Ceiling(1.5 * c.BandWidth)));
            if (!double.IsNaN(own)) return own;
        }
        return PitchPerBand * c.BandWidth;
    }

    // Cost terms of the cutting program, per cell.
    private const double SizeStiffness = 0.08; // relative length deviation that costs 0.5 (full and half cells)
    private const double HalfCellCost = 2.0;   // a half cell (punctuation trimmed by the font) instead of a full one
    private const double BlankCost = 0.3;      // a cell without ink (full-width space)
    private const double CenterCost = 0.5;     // per (0.05 pitch)² a full-size glyph sits off its cell's centre

    /// <summary>
    /// Cuts the column into cells (see the class summary) for a character pitch in pixels. Cells are
    /// [lmin, lmax] long; an edge through ink costs more the more ink it cuts; full-size glyphs should
    /// be centred in their cell. Leading and trailing cells may extend past the ink (blank rows).
    /// </summary>
    public static List<Cell> Cut(InkMask c, double pitch)
    {
        var rows = RowProfile(c.Ink, c.Width, c.Height, c.BandLeft, c.BandRight);
        var band = (double)c.BandWidth;
        var lmin = Math.Max(2, (int)Math.Round(0.36 * pitch));
        var lmax = Math.Max(lmin + 1, (int)Math.Round(1.42 * pitch));
        // Edge positions run from 'lo' to 'hi' (may lie outside the image: those rows are blank).
        var lo = c.FirstInk - lmax;
        var hi = c.LastInk + 1 + lmax;
        var n = hi - lo + 1;
        int Ink(int y) => y >= 0 && y < c.Height ? rows[y] : 0;
        // nextInk[i]: first inked index ≥ i; prevInk[i]: last inked index < i (DP index space).
        var nextInk = new int[n + 1];
        var prevInk = new int[n + 1];
        nextInk[n] = int.MaxValue;
        for (var i = n - 1; i >= 0; i--) nextInk[i] = Ink(lo + i) > 0 ? i : nextInk[i + 1];
        prevInk[0] = int.MinValue;
        for (var i = 1; i <= n; i++) prevInk[i] = Ink(lo + i - 1) > 0 ? i - 1 : prevInk[i - 1];
        double EdgeCost(int y)
        {
            int a = Ink(y - 1), b = Ink(y);
            return a > 0 && b > 0 ? 1.0 + 6.0 * Math.Min(a, b) / band : 0;
        }
        var cost = new double[n];
        var from = new int[n];
        Array.Fill(cost, double.PositiveInfinity);
        Array.Fill(from, -1);
        for (var i = 0; i < n; i++)
        {
            var y = lo + i;
            if (y <= c.FirstInk) { cost[i] = EdgeCost(y); continue; } // start of the first cell
            var edge = EdgeCost(y);
            for (var l = lmin; l <= lmax && l <= i; l++)
            {
                var j = i - l;
                if (double.IsPositiveInfinity(cost[j]) || lo + j > c.LastInk) continue;
                var r = l / pitch;
                var full = 0.5 * Sq((r - 1) / SizeStiffness);
                var half = HalfCellCost + 0.5 * Sq((r - 0.5) / SizeStiffness);
                var cellCost = Math.Min(full, half);
                var a = nextInk[j];
                if (a >= i) cellCost += BlankCost;
                else
                {
                    var b = prevInk[i];
                    var extent = (b - a + 1) / pitch;
                    if (extent >= 0.7)
                    {
                        var off = Math.Abs((a + b + 1) / 2.0 - (i + j) / 2.0) / pitch;
                        cellCost += CenterCost * Sq(Math.Max(0, off - 0.04) / 0.05);
                    }
                }
                var total = cost[j] + cellCost + edge;
                if (total < cost[i]) { cost[i] = total; from[i] = j; }
            }
        }
        var end = -1;
        for (var i = c.LastInk + 1 - lo; i < n; i++)
            if (from[i] >= 0 && (end < 0 || cost[i] < cost[end])) end = i;
        var cuts = new List<int>();
        for (var i = end; i >= 0; i = from[i]) cuts.Add(lo + i);
        cuts.Reverse();
        var cells = new List<Cell>();
        for (var k = 0; k + 1 < cuts.Count; k++)
        {
            var shape = Measure(c, cuts[k], cuts[k + 1], pitch);
            cells.Add(new Cell(cuts[k], cuts[k + 1], Classify(shape, (cuts[k + 1] - cuts[k]) / pitch), shape));
        }
        return cells;
    }

    /// <summary>How a cell goes into the horizontal strip, from its ink measurements (pitch units) and length.</summary>
    public static Form Classify(Shape s, double length)
    {
        if (s.Parts == 0) return Form.Blank;
        // ー ～ ｜: one thin bar along the column, centred in its cell.
        if (IsBar(s)) return Form.Rotated;
        // … ‥ (︙): only dots, stacked along the column.
        if (s.Parts is >= 2 and <= 6 && s.MaxPart <= 0.22 && s.W <= 0.25 && s.H >= 0.3 && Math.Abs(s.Ox) <= 0.15) return Form.Rotated;
        // 「」『』（）: wide flat thin strokes in one half of a full cell (or filling a half cell).
        var flat = s.W >= 0.5 && s.H <= 0.45 && s.W >= 1.6 * s.H && s.Density <= 0.5;
        if (flat && (Math.Abs(s.Oy) >= 0.17 || length <= 0.7) && Math.Abs(s.Ox) <= 0.2) return Form.Rotated;
        // 、。: tiny marks in the top-right corner of their cell.
        if (s.Size <= 0.42 && s.Ox >= 0.12 && s.Oy <= -0.08) return Form.Moved;
        // Small kana: smaller than full-size glyphs and pushed to the right of the column.
        if (s.Size <= 0.77 && s.Ox >= 0.045) return Form.Small;
        return Form.Upright;
    }

    /// <summary>A single thin stroke along the column, centred in its cell: ー ～ ｜ in vertical form.</summary>
    public static bool IsBar(Shape s) => s.Parts == 1 && s.W <= 0.25 && s.H >= 0.45 && s.H >= 2.5 * s.W && Math.Abs(s.Oy) <= 0.2;

    /// <summary>A single thin stroke across the column: 一 (vertical writing draws ー along the column instead).</summary>
    public static bool IsHorizontalBar(Shape s) => s.Parts == 1 && s.H <= 0.16 && s.W >= 0.5;

    private const string FullKana = "つやゆよツヤユヨアイウエオ";
    private const string SmallKana = "っゃゅょッャュョァィゥェォ";

    /// <summary>
    /// Fixes the recognised text of a stacked column where a cell's measured form decides between
    /// look-alikes the recogniser confuses at its 48 px input height:
    /// a rotated vertical bar is the long-vowel mark ー (not 一, -, ｜); an upright horizontal bar is
    /// the kanji 一; a kana measured small (<see cref="Form.Small"/>: smaller than full size and
    /// shifted right, as vertical typesetting places small kana) is the small kana. Only common small
    /// kana are restored: ぁぃぅぇぉゎ and ヵヶ are rare, so a mis-measured full-size glyph would cost
    /// more than it saves. Applied only when the text has exactly one character per inked cell, so
    /// characters and cells correspond.
    /// </summary>
    public static string Fix(string text, IReadOnlyList<Cell> cells)
    {
        var inked = cells.Where(c => c.Form != Form.Blank).ToList();
        if (text.Count(ch => !char.IsWhiteSpace(ch)) != inked.Count) return text;
        var chars = text.ToCharArray();
        for (int i = 0, k = 0; i < chars.Length; i++)
        {
            if (char.IsWhiteSpace(chars[i])) continue;
            var cell = inked[k++];
            var small = FullKana.IndexOf(chars[i]);
            if (cell.Form == Form.Rotated && IsBar(cell.Shape) && cell.Shape.H <= 0.92 && "一-－―—‐_｜|丨lI1".Contains(chars[i])) chars[i] = 'ー';
            else if (cell.Form == Form.Upright && IsHorizontalBar(cell.Shape) && chars[i] == 'ー') chars[i] = '一';
            else if (cell.Form == Form.Small && small >= 0) chars[i] = SmallKana[small];
        }
        return new string(chars);
    }

    /// <summary>
    /// True when the page's tall boxes are horizontal text turned 90° (a photo or scan without
    /// orientation) rather than vertical writing. Vertical typesetting puts 、。 in the top-right
    /// corner of their cell; turned horizontal text has them in the top-left (turned clockwise) or
    /// bottom-right (counter-clockwise) corner. Stacking such glyphs "upright" would leave them
    /// sideways, while the library's rotated crop reads those lines correctly.
    /// </summary>
    public static bool Sideways(IEnumerable<Cell> cells)
    {
        int topRight = 0, elsewhere = 0;
        foreach (var c in cells)
        {
            var s = c.Shape;
            // Tiny off-centre marks only (centred ones such as ・ say nothing).
            if (s.Parts == 0 || s.Size > 0.42 || (Math.Abs(s.Ox) < 0.1 && Math.Abs(s.Oy) < 0.1)) continue;
            if (s.Ox > 0.05 && s.Oy < -0.05) topRight++;
            else elsewhere++;
        }
        return elsewhere >= 2 && elsewhere > topRight;
    }

    /// <summary>Measures the ink of rows [y0, y1) of the column, relative to the cell centre, in pitch units.</summary>
    public static Shape Measure(InkMask c, int y0, int y1, double pitch)
    {
        int ix0 = int.MaxValue, ix1 = -1, iy0 = int.MaxValue, iy1 = -1, count = 0;
        var left = Math.Max(0, c.BandLeft - (int)(0.15 * pitch));
        var right = Math.Min(c.Width - 1, c.BandRight + (int)(0.15 * pitch));
        var ya = Math.Max(0, y0); var yb = Math.Min(c.Height, y1);
        for (var y = ya; y < yb; y++)
        for (var x = left; x <= right; x++)
        {
            if (c.Ink[y * c.Width + x] == 0) continue;
            count++;
            if (x < ix0) ix0 = x;
            if (x > ix1) ix1 = x;
            if (y < iy0) iy0 = y;
            if (y > iy1) iy1 = y;
        }
        if (count == 0) return new Shape(0, 0, 0, 0, 0, 0, 0);
        var bw = ix1 - ix0 + 1; var bh = iy1 - iy0 + 1;
        var (parts, maxPart) = Components(c, ix0, iy0, bw, bh);
        return new Shape(
            bw / pitch, bh / pitch,
            ((ix0 + ix1) / 2.0 - c.BandCenter) / pitch,
            ((iy0 + iy1) / 2.0 - (y0 + y1) / 2.0) / pitch,
            parts, maxPart / pitch, (double)count / (bw * bh));
    }

    /// <summary>Number of connected ink parts (8-connected, ignoring specks) and the longest side of the largest.</summary>
    private static (int Parts, double MaxExtent) Components(InkMask c, int x0, int y0, int w, int h)
    {
        var seen = new bool[w * h];
        var parts = 0; var maxExtent = 0;
        var stack = new Stack<int>();
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            if (seen[y * w + x] || c.Ink[(y0 + y) * c.Width + x0 + x] == 0) continue;
            var size = 0; int minX = x, maxX = x, minY = y, maxY = y;
            stack.Push(y * w + x); seen[y * w + x] = true;
            while (stack.Count > 0)
            {
                var p = stack.Pop(); var px = p % w; var py = p / w; size++;
                if (px < minX) minX = px;
                if (px > maxX) maxX = px;
                if (py < minY) minY = py;
                if (py > maxY) maxY = py;
                for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    int nx = px + dx, ny = py + dy;
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h || seen[ny * w + nx]) continue;
                    if (c.Ink[(y0 + ny) * c.Width + x0 + nx] == 0) continue;
                    seen[ny * w + nx] = true; stack.Push(ny * w + nx);
                }
            }
            if (size < 3) continue;
            parts++;
            maxExtent = Math.Max(maxExtent, Math.Max(maxX - minX + 1, maxY - minY + 1));
        }
        return (parts, maxExtent);
    }

    private const double StripHeight = 1.25;  // strip height in pitches: room for glyphs set off-centre
    private const double StripMargin = 0.25;  // background before the first and after the last cell, in pitches
    private const double SmallBaseline = 0.43; // bottom of a small kana below the cell centre, in pitches

    /// <summary>
    /// Lays the cells out left-to-right as a BGR strip at the column's scale, rotating or moving
    /// cells as classified. Each cell keeps its length, so the strip has the column's rhythm.
    /// </summary>
    public static Mat Stack(Column column, IReadOnlyList<Cell> cells, double pitch)
    {
        var c = column.Mask;
        var bg = new Scalar(column.Background);
        var hs = Math.Max(8, (int)Math.Round(pitch * StripHeight));
        var margin = (int)Math.Round(StripMargin * pitch);
        var widths = cells.Select(cell => Math.Max(2, cell.End - cell.Start)).ToList();
        using var strip = new Mat(hs, widths.Sum() + 2 * margin, MatType.CV_8UC1, bg);
        var cx = c.BandCenter;
        var x = margin;
        for (var k = 0; k < cells.Count; k++)
        {
            var cell = cells[k];
            var l = widths[k];
            using var tile = new Mat(hs, l, MatType.CV_8UC1, bg);
            var cy = (cell.Start + cell.End) / 2.0;
            switch (cell.Form)
            {
                case Form.Upright:
                {
                    // Window of width l across the column, height hs along it, masked to the cell's rows.
                    CopyMasked(column, tile, (int)Math.Round(cx - l / 2.0), (int)Math.Round(cy - hs / 2.0), cell.Start, cell.End);
                    break;
                }
                case Form.Rotated:
                {
                    // Window of width hs across the column, the cell's rows along it, turned 90° CCW.
                    using var win = new Mat(l, hs, MatType.CV_8UC1, bg);
                    CopyMasked(column, win, (int)Math.Round(cx - hs / 2.0), cell.Start, cell.Start, cell.End);
                    Cv2.Rotate(win, tile, RotateFlags.Rotate90Counterclockwise);
                    break;
                }
                case Form.Moved:
                case Form.Small:
                {
                    // The upright window, with the glyph lifted out and set down elsewhere. Moved: its
                    // offset from the cell centre mirrored on the diagonal (top-right → bottom-left).
                    // Small: horizontally centred, standing on the full-size glyphs' baseline.
                    var wx0 = (int)Math.Round(cx - l / 2.0);
                    var wy0 = (int)Math.Round(cy - hs / 2.0);
                    CopyMasked(column, tile, wx0, wy0, cell.Start, cell.End);
                    var s = cell.Shape;
                    var (nx, ny) = cell.Form == Form.Moved ? (s.Oy, s.Ox) : (-0.03, SmallBaseline - s.H / 2);
                    MoveInk(column, tile, wx0, wy0, cell, pitch, (int)Math.Round((nx - s.Ox) * pitch), (int)Math.Round((ny - s.Oy) * pitch));
                    break;
                }
            }
            tile.CopyTo(strip[new Rect(x, 0, l, hs)]);
            x += l;
        }
        var bgr = new Mat();
        Cv2.CvtColor(strip, bgr, ColorConversionCodes.GRAY2BGR);
        return bgr;
    }

    /// <summary>Copies column pixels (x0.., y0..) into dst; rows outside [rowStart, rowEnd) stay background.</summary>
    private static void CopyMasked(Column column, Mat dst, int x0, int y0, int rowStart, int rowEnd)
    {
        var c = column.Mask;
        var sx0 = Math.Max(0, x0); var sx1 = Math.Min(c.Width, x0 + dst.Cols);
        var sy0 = Math.Max(Math.Max(0, y0), rowStart); var sy1 = Math.Min(Math.Min(c.Height, y0 + dst.Rows), rowEnd);
        if (sx1 <= sx0 || sy1 <= sy0) return;
        using var src = new Mat(column.Gray, new Rect(sx0, sy0, sx1 - sx0, sy1 - sy0));
        using var d = new Mat(dst, new Rect(sx0 - x0, sy0 - y0, sx1 - sx0, sy1 - sy0));
        src.CopyTo(d);
    }

    /// <summary>
    /// Moves the cell's ink (plus a one-pixel rim for anti-aliasing) within a tile that shows the column
    /// from (wx0, wy0) by (du, dv): the old place is filled with the tile's own background, so no
    /// patch edges appear.
    /// </summary>
    private static void MoveInk(Column column, Mat tile, int wx0, int wy0, Cell cell, double pitch, int du, int dv)
    {
        var c = column.Mask;
        int tw = tile.Cols, th = tile.Rows;
        tile.GetArray(out byte[] t);
        var mask = new bool[tw * th];
        var left = Math.Max(0, c.BandLeft - (int)(0.15 * pitch));
        var right = Math.Min(c.Width - 1, c.BandRight + (int)(0.15 * pitch));
        for (var y = Math.Max(0, cell.Start); y < Math.Min(c.Height, cell.End); y++)
        for (var x = left; x <= right; x++)
        {
            if (c.Ink[y * c.Width + x] == 0) continue;
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                int u = x - wx0 + dx, v = y - wy0 + dy;
                if (u >= 0 && v >= 0 && u < tw && v < th) mask[v * tw + u] = true;
            }
        }
        long sum = 0; var count = 0;
        for (var i = 0; i < t.Length; i++) if (!mask[i]) { sum += t[i]; count++; }
        var bg = (byte)(count > 0 ? sum / count : column.Background);
        var moved = new List<(int, byte)>();
        for (var v = 0; v < th; v++)
        for (var u = 0; u < tw; u++)
        {
            if (!mask[v * tw + u]) continue;
            int nu = u + du, nv = v + dv;
            if (nu >= 0 && nv >= 0 && nu < tw && nv < th) moved.Add((nv * tw + nu, t[v * tw + u]));
            t[v * tw + u] = bg;
        }
        foreach (var (i, value) in moved) t[i] = value;
        tile.SetArray(t);
    }

    private static int[] RowProfile(byte[] ink, int w, int h, int x0, int x1)
    {
        var rows = new int[h];
        for (var y = 0; y < h; y++)
        {
            var n = 0;
            for (var x = x0; x <= x1; x++) n += ink[y * w + x];
            rows[y] = n;
        }
        return rows;
    }

    /// <summary>Normalised autocorrelation (lag 0 = 1) of the ink profile over [first, last] for lags up to
    /// maxLag, or null when the column is shorter than 2.5 × maxLag.</summary>
    private static double[]? Autocorrelation(int[] rows, int first, int last, int maxLag)
    {
        var n = last - first + 1;
        if (maxLag < 4 || n < 2.5 * maxLag) return null;
        var mean = 0.0;
        for (var y = first; y <= last; y++) mean += rows[y];
        mean /= n;
        var ac = new double[maxLag + 1];
        for (var t = 0; t <= maxLag; t++)
        {
            var s = 0.0;
            for (var y = first; y + t <= last; y++) s += (rows[y] - mean) * (rows[y + t] - mean);
            ac[t] = s / (n - t);
        }
        if (ac[0] <= 0) return null;
        for (var t = maxLag; t >= 0; t--) ac[t] /= ac[0];
        return ac;
    }

    /// <summary>Lag of the highest local maximum of <paramref name="ac"/> in [tmin, tmax] (parabolic
    /// sub-pixel refinement), or NaN when there is none or it is below minStrength × ac[0].</summary>
    private static double Peak(double[] ac, int tmin, int tmax, double minStrength = 0.15)
    {
        tmin = Math.Max(1, tmin);
        tmax = Math.Min(ac.Length - 2, tmax);
        var best = -1; var bestV = double.NegativeInfinity;
        for (var t = tmin; t <= tmax; t++)
            if (ac[t] > bestV && ac[t] >= ac[t - 1] && ac[t] >= ac[t + 1]) { bestV = ac[t]; best = t; }
        if (best < 0 || bestV < minStrength * ac[0]) return double.NaN;
        var (l, m, r) = (ac[best - 1], ac[best], ac[best + 1]);
        var den = l - 2 * m + r;
        return best + (den < 0 ? 0.5 * (l - r) / den : 0);
    }

    /// <summary>Clears isolated single ink pixels (JPEG noise) inside the region.</summary>
    private static void RemoveSpecks(byte[] ink, int w, int h, Rect roi)
    {
        for (var y = Math.Max(1, roi.Top); y < Math.Min(h - 1, roi.Bottom); y++)
        for (var x = Math.Max(1, roi.Left); x < Math.Min(w - 1, roi.Right); x++)
        {
            if (ink[y * w + x] == 0) continue;
            var nb = ink[(y - 1) * w + x - 1] + ink[(y - 1) * w + x] + ink[(y - 1) * w + x + 1]
                   + ink[y * w + x - 1] + ink[y * w + x + 1]
                   + ink[(y + 1) * w + x - 1] + ink[(y + 1) * w + x] + ink[(y + 1) * w + x + 1];
            if (nb == 0) ink[y * w + x] = 0;
        }
    }

    private static double Len(Point2d p) => Math.Sqrt(p.X * p.X + p.Y * p.Y);
    private static Point2d Unit(Point2d p) { var l = Len(p); return l > 0 ? new Point2d(p.X / l, p.Y / l) : new Point2d(1, 0); }
    private static double Sq(double v) => v * v;
}
