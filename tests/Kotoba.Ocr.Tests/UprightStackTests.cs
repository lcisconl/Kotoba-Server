using Kotoba.Ocr;
using OpenCvSharp;
using Xunit;
using static Kotoba.Ocr.UprightStack;

namespace Kotoba.Ocr.Tests;

/// <summary>
/// Cutting and classifying vertical columns on synthetic ink masks (glyphs are filled rectangles,
/// so every cell and measurement is known), and the text fixes that use the measurements.
/// </summary>
public class UprightStackTests
{
    /// <summary>An upright column mask with ink rectangles (x0, y0, x1, y1), end exclusive.</summary>
    private static InkMask Column(int w, int h, params (int X0, int Y0, int X1, int Y1)[] rects)
    {
        var ink = new byte[w * h];
        foreach (var (x0, y0, x1, y1) in rects)
            for (var y = y0; y < y1; y++)
                for (var x = x0; x < x1; x++)
                    ink[y * w + x] = 1;
        var mask = Analyze(ink, w, h, new Rect(0, 0, w, h), boxWidth: w);
        Assert.NotNull(mask);
        return mask;
    }

    [Fact]
    public void Column_of_glyphs_is_cut_into_one_cell_per_glyph_at_the_measured_pitch()
    {
        // 12 glyphs 40 px tall with 10 px gaps: a 50 px pitch.
        var glyphs = Enumerable.Range(0, 12).Select(k => (10, 60 + 50 * k, 50, 100 + 50 * k)).ToArray();
        var mask = Column(60, 720, glyphs);

        var pitch = PagePitch([mask]);
        Assert.InRange(pitch, 48, 52);
        var cells = Cut(mask, pitch).Where(c => c.Form != Form.Blank).ToList();

        Assert.Equal(12, cells.Count);
        for (var k = 0; k < 12; k++)
        {
            Assert.Equal(Form.Upright, cells[k].Form);
            Assert.InRange(cells[k].Start, 50 + 50 * k, 60 + 50 * k);   // edges in the gaps
            Assert.InRange(cells[k].End, 100 + 50 * k, 110 + 50 * k);
        }
    }

    [Fact]
    public void Vertical_only_forms_are_recognised_by_measurement()
    {
        // Cells of 50 px from y = 25 in a glyph band x 5..45: a full glyph, a vertical bar (ー),
        // a tiny mark in the top-right corner (、), a small glyph shifted right (small kana), a full glyph.
        var mask = Column(50, 300,
            (5, 30, 45, 70),
            (23, 83, 28, 117),
            (35, 128, 44, 137),
            (15, 190, 45, 212),
            (5, 230, 45, 270));

        var cells = Cut(mask, 50).Where(c => c.Form != Form.Blank).ToList();

        Assert.Equal([Form.Upright, Form.Rotated, Form.Moved, Form.Small, Form.Upright], cells.Select(c => c.Form));
    }

    [Fact]
    public void Flat_stroke_in_one_half_of_its_cell_is_a_turned_bracket()
    {
        // 「 in vertical writing (﹁): a wide, thin stroke turning down at the right, in the bottom
        // half of its cell (75..125), between two full glyphs.
        var mask = Column(50, 200, (5, 30, 45, 70), (8, 110, 42, 113), (39, 110, 42, 122), (5, 130, 45, 170));

        var cells = Cut(mask, 50).Where(c => c.Form != Form.Blank).ToList();

        Assert.Equal([Form.Upright, Form.Rotated, Form.Upright], cells.Select(c => c.Form));
    }

    [Fact]
    public void Blurred_bracket_is_turned_but_a_solid_bar_is_not()
    {
        // On a small or blurred page the bracket's strokes are thick for its box (density 0.62).
        Assert.Equal(Form.Rotated, Classify(new Shape(0.79, 0.20, 0.15, 0.25, 1, 0.79, 0.62), 1.0));
        // A solid bar off the cell's centre stays upright (一, read as such by the recogniser).
        Assert.Equal(Form.Upright, Classify(new Shape(0.80, 0.15, 0, 0.25, 1, 0.80, 0.90), 1.0));
    }

    [Fact]
    public void Cut_between_two_glyphs_goes_in_the_gap_nearest_the_middle()
    {
        // Glyph band x 5..45; glyphs at 0..40 and 60..100, then a flat one at 130..140.
        var mask = Column(50, 200, (5, 0, 45, 40), (5, 60, 45, 100), (5, 130, 45, 140));
        Assert.Equal(49.5, InkGap(mask, 30, 70, mid: 45));
        // Mid inside the flat glyph: the nearer gap is the one before it.
        Assert.Equal(114.5, InkGap(mask, 90, 150, mid: 133));
        // No gap in range: the least-inked row nearest the middle.
        Assert.Equal(65, InkGap(mask, 62, 90, mid: 65));
    }

    [Fact]
    public void Overlap_of_a_column_split_in_two_boxes_is_cut_in_the_gap_before_the_shared_glyph()
    {
        // Page: one column (x 70..130) of glyphs 50 px tall at a 70 px pitch from y = 40, the fifth a
        // flat one at y 330..345. The detector split it into box A (y 20..352) and box B (y 318..740),
        // 80 px wide: each alone holds the flat glyph whole, so both strips would show it.
        Point2f[] Box(float y0, float y1) => [new(60, y0), new(140, y0), new(140, y1), new(60, y1)];
        Point2f[] a = Box(20, 352), b = Box(318, 740);
        // A's ink mask as Prepare lays it out at scale 1: 96 px (1.2 × width) above the box, 28 px
        // (0.35 × width) beside it, ink only within 12 px (0.15 × width) of the box.
        static (int, int, int, int) Glyph(int y0, int y1) => (38, y0 + 76, 98, y1 + 76);
        var maskA = Column(136, 524, Glyph(40, 90), Glyph(110, 160), Glyph(180, 230), Glyph(250, 300), Glyph(330, 345));
        var columns = new Column?[] { new(null!, 255, maskA), new(null!, 255, maskA) };

        var clips = Splits([a, b], columns, 1.0);

        // A now ends, and B starts, between the fourth glyph (bottom y 300) and the flat one (top y 330).
        Assert.Equal([0, 1], clips.Keys.Order());
        Assert.InRange(20 + clips[0].End, 300, 330);
        Assert.InRange(318 + clips[1].Start, 300, 330);
        Assert.Equal(20 + clips[0].End, 318 + clips[1].Start, 3);
        Assert.True(double.IsPositiveInfinity(clips[1].End));
        Assert.True(double.IsNegativeInfinity(clips[0].Start));
    }

    [Fact]
    public void Neighbouring_columns_are_not_split_pairs()
    {
        // Two boxes side by side (one column apart), and a long column skewed past a short one.
        Point2f[] Box(float x0, float y0, float x1, float y1) => [new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)];
        var mask = Column(136, 524, (38, 120, 98, 170));
        var columns = new Column?[] { new(null!, 255, mask), new(null!, 255, mask) };
        Assert.Empty(Splits([Box(60, 20, 140, 352), Box(-40, 300, 40, 740)], columns, 1.0));
        Point2f[] skewed = [new(70, 330), new(150, 330), new(250, 900), new(170, 900)];
        Assert.Empty(Splits([Box(160, 20, 240, 352), skewed], columns, 1.0));
    }

    private static Cell Cell(Form form, Shape shape) => new(0, 50, form, shape);

    private static readonly Shape VerticalBar = new(0.1, 0.7, 0, 0, 1, 0.7, 1);
    private static readonly Shape HorizontalBar = new(0.8, 0.1, 0, 0, 1, 0.8, 1);
    private static readonly Shape SmallKana = new(0.6, 0.45, 0.1, 0, 1, 0.6, 0.3);
    private static readonly Shape FullGlyph = new(0.8, 0.8, 0, 0, 2, 0.8, 0.3);

    [Fact]
    public void Measured_forms_settle_look_alikes()
    {
        // Small kana are restored only next to enough full-size glyphs to compare them with (ClearlySmall).
        var cells = new[]
        {
            Cell(Form.Upright, FullGlyph), Cell(Form.Rotated, VerticalBar), Cell(Form.Small, SmallKana),
            Cell(Form.Upright, HorizontalBar), Cell(Form.Small, SmallKana), Cell(Form.Upright, FullGlyph), Cell(Form.Upright, FullGlyph),
        };

        Assert.Equal("コーっ一ょカキ", Fix("コ一つーよカキ", cells));
    }

    [Fact]
    public void Rare_small_kana_and_unmatched_text_are_left_alone()
    {
        // ぃ is rare: a い measured small is more likely a measurement slip than a small kana.
        Assert.Equal("い", Fix("い", [Cell(Form.Small, SmallKana)]));
        // One character too many: characters and cells no longer correspond.
        Assert.Equal("一つ", Fix("一つ", [Cell(Form.Rotated, VerticalBar)]));
        // Blank cells (full-width spaces) do not take a character.
        var full = Cell(Form.Upright, FullGlyph);
        Assert.Equal("ーっカキク", Fix("一つカキク", [Cell(Form.Rotated, VerticalBar), Cell(Form.Blank, default), Cell(Form.Small, SmallKana), full, full, full]));
        // Without full-size glyphs to compare with, a small-looking つ is left alone.
        Assert.Equal("ーつ", Fix("一つ", [Cell(Form.Rotated, VerticalBar), Cell(Form.Small, SmallKana)]));
        // Nor when it is no smaller than the full-size glyphs around it.
        Assert.Equal("カつキク", Fix("カつキク", [full, Cell(Form.Small, FullGlyph with { Ox = 0.1 }), full, full]));
    }

    private static Cell Mark(double ox, double oy) => Cell(Form.Moved, new Shape(0.2, 0.2, ox, oy, 1, 0.2, 0.5));

    [Fact]
    public void Page_is_sideways_when_its_small_marks_are_not_in_the_top_right_corner()
    {
        var full = Enumerable.Repeat(Cell(Form.Upright, FullGlyph), 20).ToList();

        // Vertical writing: 、。 top-right.
        Assert.False(Sideways([.. full, Mark(0.3, -0.3), Mark(0.3, -0.35), Mark(0.28, -0.3)]));
        // Horizontal text turned clockwise (marks top-left) or counter-clockwise (bottom-right).
        Assert.True(Sideways([.. full, Mark(-0.3, -0.3), Mark(-0.3, -0.35), Mark(-0.28, -0.3)]));
        Assert.True(Sideways([.. full, Mark(0.3, 0.3), Mark(0.3, 0.35)]));
        // A single stray mark decides nothing.
        Assert.False(Sideways([.. full, Mark(-0.3, -0.3)]));
    }
}
