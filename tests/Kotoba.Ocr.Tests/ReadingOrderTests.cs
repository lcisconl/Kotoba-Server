using Kotoba.Core;
using Xunit;

namespace Kotoba.Ocr.Tests;

/// <summary>
/// Reading order of detected lines (Geometry.ReadingOrder) on synthetic layouts: vertical pages set
/// in tiers (段組) are read tier by tier; pages of one tier and horizontal pages keep the plain order.
/// Columns are boxes of <see cref="Em"/> px cells, one every 1.8 em, counted from the right edge.
/// </summary>
public class ReadingOrderTests
{
    private const double Em = 40;
    private const double Pitch = 1.8 * Em;

    private static OcrResultLine Box(string id, double x0, double y0, double x1, double y1, bool vertical) =>
        new([[x0, y0], [x1, y0], [x1, y1], [x0, y1]], id, vertical, 0.9);

    /// <summary>A column with its right edge at <paramref name="right"/>, <paramref name="cells"/> long from <paramref name="top"/>.</summary>
    private static OcrResultLine Col(string id, double right, double top, double cells, double width = Em) =>
        Box(id, right - width, top, right, top + cells * Em, vertical: true);

    /// <summary>A tier: columns named name1, name2… from x = 1000 leftwards, the given lengths in cells.</summary>
    private static List<OcrResultLine> Tier(string name, double top, params double[] cells) =>
        cells.Select((c, i) => Col($"{name}{i + 1}", 1000 - i * Pitch, top, c)).ToList();

    private static OcrResultLine Rotate(OcrResultLine l, double degrees, double cx = 600, double cy = 800)
    {
        var (s, c) = Math.SinCos(degrees * Math.PI / 180);
        return l with { Box = l.Box.Select(p => new[] { cx + (p[0] - cx) * c - (p[1] - cy) * s, cy + (p[0] - cx) * s + (p[1] - cy) * c }).ToArray() };
    }

    /// <summary>The order of the lines' texts, for the lines given in reverse and shuffled (the order must not depend on the input order).</summary>
    private static string Order(IEnumerable<OcrResultLine> lines)
    {
        var list = lines.ToList();
        var reversed = string.Join(" ", Geometry.ReadingOrder(Enumerable.Reverse(list).ToList()).Select(l => l.Text));
        var shuffled = string.Join(" ", Geometry.ReadingOrder(list.OrderBy(l => l.Text.GetHashCode() % 7).ToList()).Select(l => l.Text));
        Assert.Equal(reversed, shuffled);
        return reversed;
    }

    private static string Names(IEnumerable<OcrResultLine> lines) => string.Join(" ", lines.Select(l => l.Text));

    // Tier 1: 14 cells from y = 100; tier 2 below a gutter of 2.5 em.
    private const double Tier2Top = 100 + 14 * Em + 2.5 * Em;

    [Fact]
    public void Two_tiers_are_read_one_after_the_other()
    {
        var a = Tier("a", 100, 13, 14, 14, 6, 13, 14);
        var b = Tier("b", Tier2Top, 14, 14, 3);
        Assert.Equal(Names([.. a, .. b]), Order([.. a, .. b]));
    }

    [Fact]
    public void Three_tiers_of_a_turned_photo_are_read_tier_by_tier()
    {
        var a = Tier("a", 100, 9, 10, 10, 10, 4, 9, 10);
        var b = Tier("b", 100 + 12.5 * Em, 10, 10, 10, 10, 10, 10, 10);
        var c = Tier("c", 100 + 25 * Em, 10, 10, 2);
        foreach (var angle in new[] { -3.0, 3.0 })
            Assert.Equal(Names([.. a, .. b, .. c]), Order(a.Concat(b).Concat(c).Select(l => Rotate(l, angle))));
    }

    [Fact]
    public void Headline_column_spanning_the_tiers_is_read_before_them()
    {
        var head = Col("head", 1000 + 2 * Em + 1.5 * Em, 100, 20, width: 1.5 * Em);
        var a = Tier("a", 100, 14, 14, 14, 14, 14);
        var b = Tier("b", Tier2Top, 14, 14, 5);
        Assert.Equal(Names([head, .. a, .. b]), Order([head, .. a, .. b]));
    }

    [Fact]
    public void Caption_column_beside_the_tiers_is_read_after_them()
    {
        var a = Tier("a", 100, 14, 14, 14, 14, 14, 14);
        var b = Tier("b", Tier2Top, 14, 14, 14, 14, 14, 9);
        var caption = Col("caption", 1000 - 5 * Pitch - Em - 2 * Em, 100, 30);
        Assert.Equal(Names([.. a, .. b, caption]), Order([.. a, .. b, caption]));
    }

    [Fact]
    public void Page_of_one_tier_keeps_columns_right_to_left()
    {
        // Indented and short columns, a column ending with a signature set at the foot of the page,
        // and one column the detector split at a gap (two boxes, read top to bottom).
        var lines = new List<OcrResultLine>
        {
            Col("c1", 1000, 140, 24), Col("c2", 1000 - Pitch, 100, 25), Col("c3", 1000 - 2 * Pitch, 100, 3),
            Col("c4a", 1000 - 3 * Pitch, 100, 8), Col("c4b", 1000 - 3 * Pitch, 100 + 10 * Em, 15),
            Col("c5", 1000 - 4 * Pitch, 140, 20), Col("c6", 1000 - 5 * Pitch, 100, 6),
            Col("sign", 1000 - 6 * Pitch, 100 + 20 * Em, 5),
        };
        Assert.Equal(Names(lines), Order(lines));
    }

    [Fact]
    public void Running_head_comes_first_and_page_number_last()
    {
        // A running head (柱) 1.25 em above the text, the page number 2 em below it.
        var head = Box("head", 700, 20, 960, 50, vertical: false);
        var body = Tier("c", 100, 24, 25, 25, 10, 25);
        var number = Box("12", 560, 1180, 600, 1210, vertical: false);
        Assert.Equal(Names([head, .. body, number]), Order([head, .. body, number]));
    }

    [Fact]
    public void Horizontal_pages_keep_rows_across_the_page()
    {
        // A settings screen: labels on the left, values on the right, a wide white gap between them.
        var lines = new List<OcrResultLine>();
        for (var r = 0; r < 4; r++)
        {
            lines.Add(Box($"label{r}", 60, 100 + r * 120, 360, 150 + r * 120, vertical: false));
            lines.Add(Box($"value{r}", 800, 100 + r * 120, 1000, 150 + r * 120, vertical: false));
        }
        Assert.Equal(Names(lines), Order(lines));
    }
}
