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

    private static Cell Cell(Form form, Shape shape) => new(0, 50, form, shape);

    private static readonly Shape VerticalBar = new(0.1, 0.7, 0, 0, 1, 0.7, 1);
    private static readonly Shape HorizontalBar = new(0.8, 0.1, 0, 0, 1, 0.8, 1);
    private static readonly Shape SmallKana = new(0.6, 0.45, 0.1, 0, 1, 0.6, 0.3);
    private static readonly Shape FullGlyph = new(0.8, 0.8, 0, 0, 2, 0.8, 0.3);

    [Fact]
    public void Measured_forms_settle_look_alikes()
    {
        var cells = new[]
        {
            Cell(Form.Upright, FullGlyph), Cell(Form.Rotated, VerticalBar), Cell(Form.Small, SmallKana),
            Cell(Form.Upright, HorizontalBar), Cell(Form.Small, SmallKana),
        };

        Assert.Equal("コーっ一ょ", Fix("コ一つーよ", cells));
    }

    [Fact]
    public void Rare_small_kana_and_unmatched_text_are_left_alone()
    {
        // ぃ is rare: a い measured small is more likely a measurement slip than a small kana.
        Assert.Equal("い", Fix("い", [Cell(Form.Small, SmallKana)]));
        // One character too many: characters and cells no longer correspond.
        Assert.Equal("一つ", Fix("一つ", [Cell(Form.Rotated, VerticalBar)]));
        // Blank cells (full-width spaces) do not take a character.
        Assert.Equal("ーっ", Fix("一つ", [Cell(Form.Rotated, VerticalBar), Cell(Form.Blank, default), Cell(Form.Small, SmallKana)]));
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
