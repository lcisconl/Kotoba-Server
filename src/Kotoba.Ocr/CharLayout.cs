using Kotoba.Core;
using OpenCvSharp;

namespace Kotoba.Ocr;

/// <summary>
/// Locates every recognised character of an OCR line (or manga text block) in the image, so that
/// token highlights sit on their glyphs instead of on an even split of the line box.
/// <para>
/// The even split drifts whenever the box and the text disagree: the detector pads line boxes,
/// the recogniser drops punctuation it saw (a final 「。」 inside the box but not in the text),
/// half-width characters take half a cell, and a manga block holds several columns.
/// </para>
/// <para>
/// Method: the line is warped to a straight strip and binarised (Otsu; ink is the minority
/// class). The cross-axis ink profile splits it into runs (columns of vertical text, rows of
/// horizontal text; narrow runs such as furigana are ignored). Along the reading axis a dynamic
/// program places one cell per character over the concatenated run profiles: cells should be
/// about one character pitch long (half for half-width characters), should start and end in gaps
/// between glyphs, never cross a run boundary, and may leave out ink the recogniser did not
/// output (skipping ink costs a little, so recognised characters are not squeezed). The pitch is
/// the inked length divided by the summed character widths.
/// </para>
/// </summary>
public static class CharLayout
{
    // Cost weights of the dynamic program (see Locate).
    private const double SkipCost = 1.5;   // per character pitch of fully inked length left out
    private const double SizeCost = 1.0;   // per squared relative deviation from the expected length
    private const double CutCost = 1.0;    // per cell edge placed through ink (0 = in a gap)
    private const double MinCellRatio = 0.4, MaxCellRatio = 2.2;
    // A cell at either end of a run may be short without cost: detector boxes are tight to the ink,
    // so a line ending in 「。」 (ink at the start of its cell) gets its last cell cut off by the box.
    private const double EdgeMinRatio = 0.25;
    private const double InkThreshold = 0.02;

    /// <summary>The result with <see cref="OcrResultLine.Chars"/> filled in where the layout succeeded.</summary>
    public static OcrResult Refine(OcrResult result, Mat page) =>
        result with { Lines = result.Lines.Select(l => l with { Chars = Locate(page, l) }).ToList() };

    /// <summary>
    /// One box per UTF-16 unit of the trimmed line text (a surrogate pair gets the same box twice),
    /// or null when the line cannot be laid out (then callers split the line box evenly).
    /// </summary>
    public static IReadOnlyList<OcrChar>? Locate(Mat page, OcrResultLine line)
    {
        var text = line.Text.Trim();
        if (text.Length == 0 || line.Box.Length != 4) return null;
        var p = line.Box;
        var w = (int)Math.Round(Dist(p[0], p[1]));
        var h = (int)Math.Round(Dist(p[0], p[3]));
        if (w < 4 || h < 4) return null;
        bool[,] ink;
        try
        {
            ink = Binarize(page, p, w, h);
        }
        catch (OpenCVException)
        {
            return null;
        }
        return Layout(ink, w, h, line.Vertical, text, p);
    }

    /// <summary>The layout on an already binarised strip (ink[y, x], strip w × h, quad = page corners of the strip).</summary>
    public static IReadOnlyList<OcrChar>? Layout(bool[,] ink, int w, int h, bool vertical, string text, double[][] quad)
    {
        var codepoints = Codepoints(text);
        var n = codepoints.Count;
        var length = vertical ? h : w;      // reading axis
        var thickness = vertical ? w : h;   // cross axis
        bool At(int along, int across) => vertical ? ink[along, across] : ink[across, along];

        // ---- runs (columns / rows) from the cross-axis profile ----------------------------------
        var cross = new double[thickness];
        for (var c = 0; c < thickness; c++)
        {
            var count = 0;
            for (var a = 0; a < length; a++) if (At(a, c)) count++;
            cross[c] = (double)count / length;
        }
        var bands = Bands(cross, InkThreshold / 2);
        if (bands.Count == 0) return null;
        var widths = bands.Select(b => b.End - b.Start).OrderBy(x => x).ToList();
        var mergeGap = Math.Max(2, 0.15 * widths[widths.Count / 2]);
        bands = MergeBands(bands, mergeGap);
        var widest = bands.Max(b => b.End - b.Start);
        bands = bands.Where(b => b.End - b.Start >= 0.4 * widest).ToList();
        // Reading order: columns right to left, rows top to bottom.
        if (vertical) bands.Reverse();
        var runs = new List<(int C0, int C1)>();
        if (bands.Count == 1)
        {
            runs.Add((0, thickness)); // a single line keeps the full box thickness
        }
        else
        {
            foreach (var b in bands)
            {
                var pad = (int)Math.Round(0.15 * (b.End - b.Start));
                runs.Add((Math.Max(0, b.Start - pad), Math.Min(thickness, b.End + pad)));
            }
        }

        // ---- reading-axis profiles per run --------------------------------------------------------
        var profiles = new List<double[]>();
        double inked = 0;
        foreach (var (c0, c1) in runs)
        {
            var prof = new double[length];
            for (var a = 0; a < length; a++)
            {
                var count = 0;
                for (var c = c0; c < c1; c++) if (At(a, c)) count++;
                prof[a] = (double)count / Math.Max(1, c1 - c0);
            }
            var first = Array.FindIndex(prof, v => v > InkThreshold);
            var last = Array.FindLastIndex(prof, v => v > InkThreshold);
            if (first >= 0) inked += last - first + 1;
            profiles.Add(prof);
        }
        var weights = codepoints.Select(cp => IsHalfWidth(cp) ? 0.5 : 1.0).ToArray();
        var pitch = inked / weights.Sum();
        if (pitch < 2) return null;

        // Bin so that a character is ~16 positions long (bounds the work on long lines).
        var bin = Math.Max(1, (int)Math.Round(pitch / 16));
        var pitchBins = pitch / bin;
        var runLen = (length + bin - 1) / bin;
        var total = runLen * runs.Count;
        var s = new double[total];
        for (var r = 0; r < runs.Count; r++)
        {
            for (var i = 0; i < runLen; i++)
            {
                double sum = 0;
                var cnt = 0;
                for (var a = i * bin; a < Math.Min(length, (i + 1) * bin); a++, cnt++) sum += profiles[r][a];
                s[r * runLen + i] = cnt > 0 ? sum / cnt : 0;
            }
        }
        double Cut(int pos) => pos % runLen == 0 ? 0 : Math.Min(s[pos - 1], s[pos]);

        // ---- dynamic program over (characters placed, position) ---------------------------------
        var f = new double[n + 1, total + 1];
        var from = new int[n + 1, total + 1]; // start position of the cell ending here, or -1 = skip
        for (var i = 0; i <= n; i++)
            for (var x = 0; x <= total; x++) { f[i, x] = double.PositiveInfinity; from[i, x] = -2; }
        f[0, 0] = 0;
        for (var x = 0; x <= total; x++)
        {
            for (var i = 0; i <= n; i++)
            {
                var cur = f[i, x];
                if (double.IsPositiveInfinity(cur)) continue;
                if (x < total)
                {
                    var skip = cur + SkipCost * s[x] / pitchBins;
                    if (skip < f[i, x + 1]) { f[i, x + 1] = skip; from[i, x + 1] = -1; }
                }
                if (i == n || x == total) continue;
                var expected = weights[i] * pitchBins;
                var runEnd = (x / runLen + 1) * runLen; // cells never cross into the next run
                var atStart = x % runLen == 0;
                var innerMin = Math.Max(1, (int)Math.Ceiling(MinCellRatio * expected));
                var minLen = Math.Max(1, (int)Math.Ceiling(EdgeMinRatio * expected));
                var maxLen = (int)Math.Floor(MaxCellRatio * expected);
                for (var len = minLen; len <= maxLen; len++)
                {
                    var y = x + len;
                    if (y > runEnd) break;
                    var atEdge = atStart || y == runEnd;
                    if (len < innerMin && !atEdge) continue;
                    var dev = (len - expected) / expected;
                    if (atEdge && dev < 0) dev = 0; // truncated by the box, see EdgeMinRatio
                    var cost = cur + SizeCost * dev * dev + CutCost * (Cut(x) + (y == total ? 0 : Cut(y)));
                    if (cost < f[i + 1, y]) { f[i + 1, y] = cost; from[i + 1, y] = x; }
                }
            }
        }
        if (double.IsPositiveInfinity(f[n, total])) return null;

        // ---- backtrack and map cells to page coordinates ----------------------------------------
        var cells = new (int Start, int End)[n];
        {
            var i = n;
            var x = total;
            while (i > 0 || x > 0)
            {
                var prev = from[i, x];
                if (prev == -1) { x--; continue; }
                if (prev < 0) return null;
                cells[i - 1] = (prev, x);
                i--;
                x = prev;
            }
        }
        var result = new List<OcrChar>(text.Length);
        for (var k = 0; k < n; k++)
        {
            var (start, end) = cells[k];
            var run = start / runLen;
            var a0 = Math.Clamp((double)(start - run * runLen) * bin / length, 0, 1);
            var a1 = Math.Clamp((double)(end - run * runLen) * bin / length, 0, 1);
            var c0 = (double)runs[run].C0 / thickness;
            var c1 = (double)runs[run].C1 / thickness;
            double[][] box = vertical
                ? [Bilinear(quad, c0, a0), Bilinear(quad, c1, a0), Bilinear(quad, c1, a1), Bilinear(quad, c0, a1)]
                : [Bilinear(quad, a0, c0), Bilinear(quad, a1, c0), Bilinear(quad, a1, c1), Bilinear(quad, a0, c1)];
            var ch = new OcrChar(box, run);
            result.Add(ch);
            if (codepoints[k] > 0xFFFF) result.Add(ch); // low surrogate unit
        }
        return result;
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private static double Dist(double[] a, double[] b) => Math.Sqrt((a[0] - b[0]) * (a[0] - b[0]) + (a[1] - b[1]) * (a[1] - b[1]));

    /// <summary>The point at (u, v) ∈ [0,1]² of the quad (u along top/bottom edges, v along left/right).</summary>
    private static double[] Bilinear(double[][] q, double u, double v)
    {
        var tx = q[0][0] + (q[1][0] - q[0][0]) * u;
        var ty = q[0][1] + (q[1][1] - q[0][1]) * u;
        var bx = q[3][0] + (q[2][0] - q[3][0]) * u;
        var by = q[3][1] + (q[2][1] - q[3][1]) * u;
        return [Math.Round(tx + (bx - tx) * v, 1), Math.Round(ty + (by - ty) * v, 1)];
    }

    /// <summary>The quad's content warped to a w × h strip and binarised; true = ink.</summary>
    private static bool[,] Binarize(Mat page, double[][] p, int w, int h)
    {
        var src = p.Select(pt => new Point2f((float)pt[0], (float)pt[1])).ToArray();
        Point2f[] dst = [new(0, 0), new(w, 0), new(w, h), new(0, h)];
        using var m = Cv2.GetPerspectiveTransform(src, dst);
        using var strip = new Mat();
        Cv2.WarpPerspective(page, strip, m, new Size(w, h), InterpolationFlags.Linear, BorderTypes.Replicate);
        using var gray = new Mat();
        if (strip.Channels() == 1) strip.CopyTo(gray);
        else Cv2.CvtColor(strip, gray, strip.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        using var bin = new Mat();
        Cv2.Threshold(gray, bin, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        var bright = Cv2.CountNonZero(bin);
        var inkIsBright = bright * 2 < w * h; // ink is the minority class
        var ink = new bool[h, w];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                ink[y, x] = (bin.At<byte>(y, x) > 127) == inkIsBright;
        return ink;
    }

    private static List<(int Start, int End)> Bands(double[] profile, double threshold)
    {
        var bands = new List<(int, int)>();
        var start = -1;
        for (var i = 0; i <= profile.Length; i++)
        {
            var on = i < profile.Length && profile[i] > threshold;
            if (on && start < 0) start = i;
            if (!on && start >= 0) { bands.Add((start, i)); start = -1; }
        }
        return bands;
    }

    private static List<(int Start, int End)> MergeBands(List<(int Start, int End)> bands, double gap)
    {
        var merged = new List<(int Start, int End)> { bands[0] };
        foreach (var b in bands.Skip(1))
        {
            var last = merged[^1];
            if (b.Start - last.End < gap) merged[^1] = (last.Start, b.End);
            else merged.Add(b);
        }
        return merged;
    }

    private static List<int> Codepoints(string s)
    {
        var list = new List<int>(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                list.Add(char.ConvertToUtf32(s[i], s[i + 1]));
                i++;
            }
            else
            {
                list.Add(s[i]);
            }
        }
        return list;
    }

    /// <summary>ASCII, Latin and half-width katakana take half a CJK cell.</summary>
    private static bool IsHalfWidth(int cp) => cp <= 0x024F || (cp >= 0xFF61 && cp <= 0xFF9F);
}
