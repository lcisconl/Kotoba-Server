namespace Kotoba.Core;

/// <summary>Token boxes cut from OCR lines (image sources).</summary>
public static class OcrBoxes
{
    private static double[] Lerp(double[] a, double[] b, double t) =>
        [Math.Round(a[0] + (b[0] - a[0]) * t, 1), Math.Round(a[1] + (b[1] - a[1]) * t, 1)];

    /// <summary>The part of a line quad covering fractions [a, b) of the line, split along its long axis.</summary>
    public static double[][] SubQuad(double[][] p, bool vertical, double a, double b) => vertical
        ? [Lerp(p[0], p[3], a), Lerp(p[1], p[2], a), Lerp(p[1], p[2], b), Lerp(p[0], p[3], b)]
        : [Lerp(p[0], p[1], a), Lerp(p[0], p[1], b), Lerp(p[3], p[2], b), Lerp(p[3], p[2], a)];

    /// <summary>
    /// Boxes covering characters [from, to) of a line of <paramref name="length"/> characters
    /// (offsets relative to the line text): the located character boxes merged per run (one box per
    /// column / row the range touches) when <paramref name="chars"/> has one box per character,
    /// otherwise the even split of the line box.
    /// </summary>
    public static List<double[][]> ForChars(double[][] box, bool vertical, int length, IReadOnlyList<OcrChar>? chars, int from, int to)
    {
        from = Math.Clamp(from, 0, length);
        to = Math.Clamp(to, from, length);
        if (chars is not null && chars.Count == length && length > 0)
        {
            var boxes = new List<double[][]>();
            var i = from;
            while (i < to)
            {
                var j = i;
                while (j + 1 < to && chars[j + 1].Run == chars[i].Run) j++;
                boxes.Add(Merge(chars[i].Box, chars[j].Box, vertical));
                i = j + 1;
            }
            if (boxes.Count > 0) return boxes;
        }
        var len = Math.Max(1, length);
        return [SubQuad(box, vertical, (double)from / len, (double)to / len)];
    }

    /// <summary>The box from the leading edge of <paramref name="first"/> to the trailing edge of <paramref name="last"/>.</summary>
    private static double[][] Merge(double[][] first, double[][] last, bool vertical) => vertical
        ? [first[0], first[1], last[2], last[3]]
        : [first[0], last[1], last[2], first[3]];
}
