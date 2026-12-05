using Kotoba.Core;
using Kotoba.Ocr;
using Xunit;

namespace Kotoba.Ocr.Tests;

/// <summary>
/// Character layout on synthetic binarised strips: glyphs are filled rectangles, so the expected
/// position of every character is known exactly.
/// </summary>
public class CharLayoutTests
{
    /// <summary>A strip with ink rectangles (x0, y0, x1, y1), end exclusive.</summary>
    private static bool[,] Strip(int w, int h, params (int X0, int Y0, int X1, int Y1)[] rects)
    {
        var ink = new bool[h, w];
        foreach (var (x0, y0, x1, y1) in rects)
            for (var y = y0; y < y1; y++)
                for (var x = x0; x < x1; x++)
                    ink[y, x] = true;
        return ink;
    }

    private static double[][] Rect(double x0, double y0, double x1, double y1) => [[x0, y0], [x1, y0], [x1, y1], [x0, y1]];

    private static (double X, double Y) Center(double[][] box) => (box.Average(p => p[0]), box.Average(p => p[1]));

    [Fact]
    public void Vertical_line_with_dropped_final_punctuation_stays_on_its_glyphs()
    {
        // 10 glyphs on a 40 px pitch, then a small 「。」 the recogniser did not output.
        const int w = 32, h = 450;
        var rects = Enumerable.Range(0, 10).Select(k => (2, 4 + 40 * k, 30, 32 + 40 * k)).ToList();
        rects.Add((4, 405, 12, 413));
        var ink = Strip(w, h, [.. rects]);
        var chars = CharLayout.Layout(ink, w, h, vertical: true, "今日はいい天気ですね", Rect(100, 50, 132, 500));

        Assert.NotNull(chars);
        Assert.Equal(10, chars.Count);
        for (var k = 0; k < 10; k++)
        {
            var (_, cy) = Center(chars[k].Box);
            var glyphTop = 50 + 4 + 40 * k;
            Assert.InRange(cy, glyphTop, glyphTop + 28); // the centre is on glyph k
            Assert.Equal(0, chars[k].Run);
        }
        // The even split would have put the last character on the 「。」.
        var even = OcrBoxes.ForChars(Rect(100, 50, 132, 500), true, 10, null, 9, 10)[0];
        Assert.True(Center(even).Y > 50 + 4 + 40 * 9 + 28);
    }

    [Fact]
    public void Kana_stroke_gaps_and_a_box_truncated_final_period_do_not_shift_the_line()
    {
        // 「今日はいい天気ですね。」 on a 30 px pitch: は and い have gaps between their strokes, and
        // the box ends right after the 「。」, which sits at the start of its cell.
        const int w = 310, h = 30;
        var rects = new List<(int, int, int, int)>();
        string[] kinds = ["solid", "solid", "ha", "i", "i", "solid", "solid", "solid", "solid", "solid", "maru"];
        for (var k = 0; k < kinds.Length; k++)
        {
            var x = 30 * k;
            switch (kinds[k])
            {
                case "ha": rects.Add((x + 4, 3, x + 7, 27)); rects.Add((x + 11, 3, x + 28, 27)); break;
                case "i": rects.Add((x + 5, 5, x + 13, 25)); rects.Add((x + 19, 7, x + 26, 21)); break;
                case "maru": rects.Add((x + 3, 18, x + 10, 26)); break;
                default: rects.Add((x + 2, 3, x + 28, 27)); break;
            }
        }
        var ink = Strip(w, h, [.. rects]);
        var chars = CharLayout.Layout(ink, w, h, vertical: false, "今日はいい天気ですね。", Rect(0, 0, w, h));

        Assert.NotNull(chars);
        for (var k = 0; k < 10; k++) Assert.InRange(Center(chars[k].Box).X, 30 * k + 7, 30 * k + 23);
        Assert.InRange(Center(chars[10].Box).X, 300, 310);
    }

    [Fact]
    public void Half_width_characters_take_half_a_cell()
    {
        // "ab字x": 12 px Latin letters, a 24 px kanji, 4 px gaps.
        const int w = 70, h = 30;
        var ink = Strip(w, h, (2, 3, 14, 27), (18, 3, 30, 27), (34, 3, 58, 27), (62, 3, 69, 27));
        var chars = CharLayout.Layout(ink, w, h, vertical: false, "ab字x", Rect(0, 0, 70, 30));

        Assert.NotNull(chars);
        double[] glyphCentres = [8, 24, 46, 65.5];
        for (var k = 0; k < 4; k++) Assert.InRange(Center(chars[k].Box).X, glyphCentres[k] - 5, glyphCentres[k] + 5);
    }

    [Fact]
    public void Glyph_made_of_separate_strokes_is_one_character()
    {
        // 「二」 = two bars with a gap inside one cell, between two solid glyphs.
        const int w = 30, h = 120;
        var ink = Strip(w, h, (2, 4, 28, 32), (4, 46, 26, 50), (2, 62, 28, 66), (2, 84, 28, 112));
        var chars = CharLayout.Layout(ink, w, h, vertical: true, "一二三", Rect(0, 0, 30, 120));

        Assert.NotNull(chars);
        Assert.InRange(Center(chars[0].Box).Y, 4, 32);
        Assert.InRange(Center(chars[1].Box).Y, 44, 68);
        Assert.InRange(Center(chars[2].Box).Y, 84, 112);
    }

    [Fact]
    public void Manga_block_is_split_into_columns_right_to_left_ignoring_furigana()
    {
        // Right column: 3 glyphs (x 60..88) with a furigana strip at x 90..95; left column: 2 glyphs (x 10..38).
        const int w = 100, h = 130;
        var ink = Strip(w, h,
            (60, 4, 88, 32), (60, 44, 88, 72), (60, 84, 88, 112),
            (90, 4, 95, 30),
            (10, 4, 38, 32), (10, 44, 38, 72));
        var chars = CharLayout.Layout(ink, w, h, vertical: true, "今日は雨だ", Rect(0, 0, 100, 130));

        Assert.NotNull(chars);
        Assert.Equal([0, 0, 0, 1, 1], chars.Select(c => c.Run));
        for (var k = 0; k < 3; k++)
        {
            var (cx, cy) = Center(chars[k].Box);
            Assert.InRange(cx, 60, 88);
            Assert.InRange(cy, 4 + 40 * k, 32 + 40 * k);
        }
        for (var k = 0; k < 2; k++)
        {
            var (cx, cy) = Center(chars[3 + k].Box);
            Assert.InRange(cx, 10, 38);
            Assert.InRange(cy, 4 + 40 * k, 32 + 40 * k);
        }
    }

    [Fact]
    public void Surrogate_pairs_get_one_box_per_utf16_unit()
    {
        const int w = 30, h = 80;
        var ink = Strip(w, h, (2, 4, 28, 32), (2, 44, 28, 72));
        var chars = CharLayout.Layout(ink, w, h, vertical: true, "𠮷野", Rect(0, 0, 30, 80));

        Assert.NotNull(chars);
        Assert.Equal(3, chars.Count);
        Assert.Same(chars[0], chars[1]);
    }

    [Fact]
    public void Blank_strip_gives_no_layout()
    {
        Assert.Null(CharLayout.Layout(new bool[40, 30], 30, 40, vertical: true, "字", Rect(0, 0, 30, 40)));
    }
}

public class OcrBoxesTests
{
    private static double[][] Box(double y0, double y1, double x0 = 0, double x1 = 10) => [[x0, y0], [x1, y0], [x1, y1], [x0, y1]];

    [Fact]
    public void Located_characters_are_merged_per_run()
    {
        OcrChar[] chars =
        [
            new(Box(0, 10, 50, 60), 0), new(Box(10, 20, 50, 60), 0), new(Box(20, 30, 50, 60), 0),
            new(Box(0, 10, 20, 30), 1), new(Box(10, 20, 20, 30), 1),
        ];
        var boxes = OcrBoxes.ForChars(Box(0, 30, 20, 60), vertical: true, length: 5, chars, from: 1, to: 4);

        Assert.Equal(2, boxes.Count);
        Assert.Equal(Box(10, 30, 50, 60), boxes[0]);
        Assert.Equal(Box(0, 10, 20, 30), boxes[1]);
    }

    [Fact]
    public void Without_located_characters_the_line_is_split_evenly()
    {
        var boxes = OcrBoxes.ForChars(Box(0, 100), vertical: true, length: 10, chars: null, from: 2, to: 5);
        Assert.Equal(Box(20, 50), Assert.Single(boxes));
        // A character count that does not match the text falls back as well.
        var stale = OcrBoxes.ForChars(Box(0, 100), true, 10, [new OcrChar(Box(0, 1), 0)], 2, 5);
        Assert.Equal(Box(20, 50), Assert.Single(stale));
    }
}
