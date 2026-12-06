using Kotoba.Core;
using Xunit;

namespace Kotoba.Ocr.Tests;

/// <summary>
/// Paragraph-aware joining of OCR lines on synthetic layouts: boxes are placed on a character
/// grid (cells of <see cref="Em"/> px), the way the detector boxes printed text, so where every
/// line starts and ends is known exactly.
/// </summary>
public class OcrTextTests
{
    private const double Em = 50;
    private const string Pool = "あいうえおかきくけこさしすせそたちつてとなにぬねのはひふへほまみむめもやゆよらりるれろわをん";

    /// <summary>n characters of plain text (no punctuation), different for each seed.</summary>
    private static string T(int n, int seed) => string.Concat(Enumerable.Range(0, n).Select(i => Pool[(seed * 7 + i) % Pool.Length]));

    private static double[][] Rect(double x0, double y0, double x1, double y1) => [[x0, y0], [x1, y0], [x1, y1], [x0, y1]];

    /// <summary>The engine's rule: vertical when the box is clearly taller than wide and holds more than one character.</summary>
    private static OcrResultLine Line(string text, double[][] box)
    {
        double w = box.Max(p => p[0]) - box.Min(p => p[0]), h = box.Max(p => p[1]) - box.Min(p => p[1]);
        return new OcrResultLine(box, text, h > w * 1.3 && text.Length > 1, 0.9);
    }

    /// <summary>A vertical column: <paramref name="column"/> counts from the right, the text starts
    /// <paramref name="indent"/> cells below the block's top edge and covers <paramref name="cells"/> cells.</summary>
    private static OcrResultLine Column(string text, int column, double indent = 0, double? cells = null, double right = 1000, double top = 100, double pitch = 1.9, double size = Em)
    {
        var x1 = right - column * pitch * size;
        var y0 = top + indent * size;
        return Line(text, Rect(x1 - size, y0, x1, y0 + (cells ?? text.Length) * size));
    }

    /// <summary>A horizontal row: <paramref name="row"/> counts from the top; boxes are a little taller than the text (detector padding).</summary>
    private static OcrResultLine Row(string text, int row, double indent = 0, double? cells = null, double left = 100, double top = 100, double pitch = 1.7, double size = 40)
    {
        var y0 = top + row * pitch * size;
        var x0 = left + indent * size;
        return Line(text, Rect(x0, y0, x0 + (cells ?? text.Length) * size, y0 + 1.2 * size));
    }

    private static string Join(params OcrResultLine[] lines) => OcrText.Join(new OcrResult(2000, 2000, lines)).Text;

    private static OcrResultLine Rotate(OcrResultLine l, double degrees, double cx = 600, double cy = 800)
    {
        var (s, c) = Math.SinCos(degrees * Math.PI / 180);
        var box = l.Box.Select(p => new[] { cx + (p[0] - cx) * c - (p[1] - cy) * s, cy + (p[0] - cx) * s + (p[1] - cy) * c }).ToArray();
        return l with { Box = box };
    }

    // ---- vertical text ------------------------------------------------------------------------

    /// <summary>Two paragraphs on a 25-cell column: indented first columns, full columns, short last columns.</summary>
    private static OcrResultLine[] VerticalPage() =>
    [
        Column(T(24, 0), 0, indent: 1),
        Column(T(6, 1), 1),
        Column(T(24, 2), 2, indent: 1),
        Column(T(25, 3), 3),
        Column(T(3, 4), 4),
    ];

    [Fact]
    public void Vertical_book_page_wraps_columns_and_breaks_at_paragraph_starts()
    {
        Assert.Equal(T(24, 0) + T(6, 1) + "\n" + T(24, 2) + T(25, 3) + T(3, 4), Join(VerticalPage()));
    }

    [Fact]
    public void Slightly_rotated_photo_gives_the_same_text()
    {
        foreach (var angle in new[] { -2.5, 2.5 })
            Assert.Equal(Join(VerticalPage()), Join(VerticalPage().Select(l => Rotate(l, angle)).ToArray()));
    }

    [Fact]
    public void Short_last_column_read_as_one_horizontal_character_still_continues()
    {
        // 「た。」 alone in the last column often comes back as one (horizontal, square) character.
        var junk = Line("立", Rect(1000 - 2 * 1.9 * Em - Em, 100, 1000 - 2 * 1.9 * Em, 100 + 1.2 * Em));
        Assert.False(junk.Vertical);
        Assert.Equal(T(24, 0) + T(25, 1) + "立\n" + T(10, 2), Join(Column(T(24, 0), 0, indent: 1), Column(T(25, 1), 1), junk, Column(T(10, 2), 3, indent: 1)));
    }

    [Fact]
    public void Column_left_a_cell_short_by_line_breaking_rules_still_wraps()
    {
        // Unjustified text: 「た。」 may not be split, so the second column ends a cell early (and its
        // last glyph, a small kana, inks only part of its cell); the next column starts at the top.
        Assert.Equal(T(24, 9) + T(23, 0) + T(4, 1) + "\n" + T(20, 2),
            Join(Column(T(24, 9), 0, indent: 1), Column(T(23, 0), 1, cells: 23.6), Column(T(4, 1), 2), Column(T(20, 2), 3, indent: 1)));
    }

    [Fact]
    public void Paragraph_filling_its_last_column_is_ended_by_the_next_indent()
    {
        // The last column of the first paragraph is full: only the indent of the next one tells.
        Assert.Equal(T(24, 0) + T(25, 1) + "\n" + T(24, 2) + T(5, 3),
            Join(Column(T(24, 0), 0, indent: 1), Column(T(25, 1), 1, cells: 24.6), Column(T(24, 2), 2, indent: 1), Column(T(5, 3), 3)));
    }

    [Fact]
    public void Full_column_ending_in_a_sentence_mark_wraps_whether_or_not_the_mark_was_recognised()
    {
        // 。 inks only the top-right of its cell, so the box of a full column ending in it stops
        // short of the far edge (rendered pages: up to about 0.3 cell). Today's recogniser often
        // drops that 。; a better one keeps it. The box is the same either way, and so is the join.
        foreach (var mark in new[] { "。", "" })
        {
            var second = T(24, 1) + mark;
            Assert.Equal(T(24, 0) + second + T(25, 2) + T(6, 3),
                Join(Column(T(24, 0), 0, indent: 1), Column(second, 1, cells: 24.6), Column(T(25, 2), 2), Column(T(6, 3), 3)));
        }
    }

    [Fact]
    public void Dialogue_after_a_sentence_end_starts_a_paragraph_even_without_indent()
    {
        var first = T(24, 0) + "。";
        var second = "「" + T(24, 1);
        Assert.Equal(first + "\n" + second + T(5, 2), Join(Column(first, 0), Column(second, 1), Column(T(5, 2), 2)));
    }

    [Fact]
    public void Short_vertical_columns_such_as_manga_bubbles_in_general_mode_stay_separate()
    {
        Assert.Equal(T(6, 0) + "\n" + T(6, 1) + "\n" + T(3, 2), Join(Column(T(6, 0), 0), Column(T(6, 1), 1), Column(T(3, 2), 2)));
    }

    [Fact]
    public void A_block_of_columns_below_another_is_a_new_block()
    {
        // Two tiers of columns (a magazine page): the lower tier does not overlap the upper one.
        Assert.Equal(T(12, 0) + "\n" + T(12, 1), Join(Column(T(12, 0), 0), Column(T(12, 1), 0, top: 100 + 14 * Em)));
    }

    [Fact]
    public void A_wide_gap_between_columns_is_a_new_block()
    {
        Assert.Equal(T(25, 0) + "\n" + T(25, 1), Join(Column(T(25, 0), 0), Column(T(25, 1), 0, right: 1000 - 4 * Em)));
    }

    // ---- horizontal text ----------------------------------------------------------------------

    [Fact]
    public void Horizontal_paragraphs_wrap_rows_and_break_after_a_short_row()
    {
        Assert.Equal(T(17, 0) + T(7, 1) + "\n" + T(17, 2) + T(3, 3),
            Join(Row(T(17, 0), 0, indent: 1), Row(T(7, 1), 1), Row(T(17, 2), 2, indent: 1), Row(T(3, 3), 3)));
    }

    [Fact]
    public void Text_box_lines_without_indent_break_after_a_line_ending_well_short()
    {
        // A game text box: two one-line paragraphs, no indents; the first ends two cells early.
        Assert.Equal(T(30, 0) + "\n" + T(32, 1), Join(Row(T(30, 0), 0), Row(T(32, 1), 1)));
    }

    [Fact]
    public void Paragraph_gap_breaks_horizontal_text_without_indents()
    {
        // Web text: paragraphs separated by a margin instead of an indent.
        var lines = new[]
        {
            Row(T(20, 0), 0), Row(T(20, 1), 1), Row(T(20, 2), 2),
            Row(T(20, 3), 0, top: 100 + 3 * 1.7 * 40 + 30), Row(T(9, 4), 1, top: 100 + 3 * 1.7 * 40 + 30),
        };
        Assert.Equal(T(20, 0) + T(20, 1) + T(20, 2) + "\n" + T(20, 3) + T(9, 4), Join(lines));
    }

    [Fact]
    public void Short_list_items_stay_separate()
    {
        // A menu: items at the same left edge, the longest one "reaches" the block's far edge.
        string[] items = ["設定", "アカウント", "通知とサウンド", "ヘルプ"];
        Assert.Equal(string.Join("\n", items), Join(items.Select((t, i) => Row(t, i)).ToArray()));
    }

    [Fact]
    public void Bulleted_and_numbered_items_stay_separate_even_when_long()
    {
        string[] bullets = ["・" + T(20, 0), "・" + T(19, 1), "・" + T(20, 2)];
        Assert.Equal(string.Join("\n", bullets), Join(bullets.Select((t, i) => Row(t, i)).ToArray()));
        string[] numbered = ["1. " + T(20, 0), "2. " + T(20, 1), "（3）" + T(18, 2)];
        Assert.Equal(numbered[0] + "\n" + numbered[1] + "\n" + numbered[2], Join(numbered.Select((t, i) => Row(t, i)).ToArray()));
    }

    [Fact]
    public void Wrapped_numbers_are_not_mistaken_for_list_numbers()
    {
        Assert.Equal(T(20, 0) + "3.5" + T(4, 1), Join(Row(T(20, 0), 0), Row("3.5" + T(4, 1), 1, cells: 5.5)));
    }

    [Fact]
    public void Rows_of_a_spaced_out_ui_list_are_separate_blocks()
    {
        // List rows (48 px rows for 16 px text) are much further apart than lines of text.
        string[] items = [T(12, 0), T(12, 1), T(12, 2)];
        Assert.Equal(string.Join("\n", items), Join(items.Select((t, i) => Row(t, i, pitch: 3.0)).ToArray()));
    }

    [Fact]
    public void Items_side_by_side_on_one_row_stay_separate()
    {
        Assert.Equal("キャンセル\n" + T(10, 0), Join(Row("キャンセル", 0), Row(T(10, 0), 0, indent: 12)));
    }

    [Fact]
    public void A_heading_in_a_larger_font_is_its_own_block()
    {
        // As wide as the text below it and at the same left edge: only the size tells them apart.
        var heading = Row(T(10, 0), 0, size: 80);
        Assert.Equal(T(10, 0) + "\n" + T(20, 1), Join(heading, Row(T(20, 1), 0, top: 230)));
        Assert.Equal(T(10, 0) + "\n" + T(20, 1) + T(5, 2), Join(heading, Row(T(20, 1), 0, top: 230), Row(T(5, 2), 1, top: 230)));
    }

    [Fact]
    public void One_sentence_per_line_stays_one_paragraph_per_line()
    {
        // 。 inks half its cell: boxes of lines ending in it stop half a cell early. Lines one
        // character shorter than the longest are paragraphs of their own, not wrapped lines.
        string[] lines = ["東京都は新しい観光案内所を開きます。", "私は毎日日本語を勉強しています。", "電車が遅れたので、会議に遅刻しました。"];
        Assert.Equal(lines[0] + "\n" + lines[1] + "\n" + lines[2], Join(lines.Select((t, i) => Row(t, i, cells: t.Length - 0.5)).ToArray()));
    }

    [Fact]
    public void Full_line_ending_a_sentence_still_wraps()
    {
        var first = T(19, 0) + "。";
        Assert.Equal(first + T(20, 1) + T(6, 2), Join(Row(first, 0, cells: 19.6), Row(T(20, 1), 1), Row(T(6, 2), 2)));
    }

    [Fact]
    public void Latin_words_wrapped_across_rows_get_a_space()
    {
        Assert.Equal("The quick brown fox jumps over the lazy dog's back", Join(Row("The quick brown fox jumps over", 0, cells: 15), Row("the lazy dog's back", 1, cells: 9.5)));
    }

    [Fact]
    public void Vertical_and_horizontal_lines_never_join()
    {
        Assert.Equal(T(25, 0) + "\n" + T(20, 1), Join(Column(T(25, 0), 0), Row(T(20, 1), 0, left: 100, top: 1500)));
    }

    // ---- adversarial layouts: items that a wrap would glue together ----------------------------
    // A wrong break costs one paragraph break; a wrong wrap merges two items into one "sentence"
    // that reaches the sentence panel, the tokens and the translation. Where the evidence is weak
    // the join keeps the break. Known limits (they still wrap): a list of items of equal width
    // (cut-off headlines ending "…", table cells), a poem of equal-length lines.

    [Fact]
    public void Headline_and_its_smaller_source_line_stay_apart()
    {
        // A news list: each headline (40 px) reaches the right edge, its source line (30 px, ratio
        // 1.33: one block by size, but not one paragraph) starts at the left edge below it.
        OcrResultLine Headline(int i) => Line(T(22, i), Rect(100, 100 + 150 * i, 100 + 22 * 40, 148 + 150 * i));
        OcrResultLine Source(int i) => Line(T(8, i + 10), Rect(100, 160 + 150 * i, 100 + 8 * 30, 196 + 150 * i));
        var lines = Enumerable.Range(0, 3).SelectMany(i => new[] { Headline(i), Source(i) }).ToArray();
        Assert.Equal(string.Join("\n", lines.Select(l => l.Text)), Join(lines));
    }

    [Fact]
    public void Ruby_boxed_on_its_own_beside_a_column_is_not_glued_to_the_previous_one()
    {
        // とうだい beside the top of column 1 (between columns 0 and 1), in a padded box 0.7 as wide.
        var ruby = Line("とうだい", Rect(1000 - 1.9 * Em + 2, 100, 1000 - 1.9 * Em + 37, 100 + 2.2 * Em));
        Assert.Equal(T(24, 0) + "\nとうだい\n" + T(25, 1) + T(5, 2),
            Join(Column(T(24, 0), 0, indent: 1), ruby, Column(T(25, 1), 1), Column(T(5, 2), 2)));
    }

    [Fact]
    public void One_sentence_per_column_stays_one_paragraph_per_column()
    {
        // No indent, every column ends in 。: the longest one is not a full column.
        string[] sentences = [T(19, 0) + "。", T(18, 1) + "。", T(20, 2) + "。", T(17, 3) + "。", T(19, 4) + "。"];
        Assert.Equal(string.Join("\n", sentences),
            Join(sentences.Select((t, i) => Column(t, i, cells: t.Length - 0.5)).ToArray()));
    }

    [Fact]
    public void Narration_of_one_column_paragraphs_all_indented_stays_apart()
    {
        // No column starts at the block's real top edge, so indents cannot tell: the ragged ends do.
        string[] paras = [T(18, 0) + "。", T(22, 1) + "。", T(15, 2) + "。", T(20, 3) + "。"];
        Assert.Equal(string.Join("\n", paras),
            Join(paras.Select((t, i) => Column(t, i, indent: 1, cells: t.Length - 0.5)).ToArray()));
    }

    [Fact]
    public void Settings_list_with_one_long_item_stays_one_item_per_row()
    {
        // 16 px text in 22 px boxes on 48 px rows (close enough to be one block): the longest item
        // is the only one reaching its right end, which does not make it a wrapped line.
        int[] lengths = [13, 15, 9, 12, 10, 11];
        var rows = lengths.Select((n, i) => Line(T(n, i), Rect(40, 100 + 48 * i, 40 + 16 * n, 122 + 48 * i))).ToArray();
        Assert.Equal(string.Join("\n", rows.Select(r => r.Text)), Join(rows));
    }

    [Fact]
    public void Two_line_text_box_still_wraps()
    {
        // A game text box: nothing else on the page to confirm the right edge, and the first line
        // does not end a sentence, so it is read as wrapped.
        Assert.Equal(T(20, 0) + T(7, 1) + "。", Join(Row(T(20, 0), 0), Row(T(7, 1) + "。", 1, cells: 7.5)));
    }

    [Fact]
    public void Page_of_short_paragraphs_still_wraps_into_a_closing_line()
    {
        // Large type, paragraphs of about one column: no column reaches the far edge (the longest
        // stops a cell early, since 「た。」 may not be split), but its paragraph ends in the next one.
        var last = T(21, 2);
        Assert.Equal(T(18, 0) + "。\n" + T(20, 1) + "。\n" + last + "た。",
            Join(Column(T(18, 0) + "。", 0, indent: 1, cells: 18.5), Column(T(20, 1) + "。", 1, indent: 1, cells: 20.5),
                Column(last, 2, indent: 1), Column("た。", 3, cells: 1.5)));
    }

    [Fact]
    public void Indented_narration_between_dialogue_columns_starts_a_paragraph()
    {
        // 「 inks only the lower part of its cell, so a dialogue column's box starts 0.4 em down;
        // narration indented 1 em then sits only 0.6 em below it. Each column is full.
        var d1 = "「" + T(22, 0) + "ね」";
        var n1 = T(23, 1) + "。";
        var d2 = "「" + T(22, 2) + "よ」";
        var n2 = T(23, 3) + "。";
        Assert.Equal(d1 + "\n" + n1 + "\n" + d2 + "\n" + n2, Join(
            Column(d1, 0, indent: 0.4, cells: 24.6), Column(n1, 1, indent: 1, cells: 23.6),
            Column(d2, 2, indent: 0.4, cells: 24.6), Column(n2, 3, indent: 1, cells: 23.6)));
    }

    // ---- pages set in tiers (段組) -------------------------------------------------------------

    // Tiers of 12 cells: the first from y = 100, the second below a gutter of 2.5 cells. Lines come
    // in reading order (Geometry.ReadingOrder reads such a page tier by tier).
    private const double Tier2 = 100 + 12 * Em + 2.5 * Em;

    [Fact]
    public void Paragraph_runs_on_from_one_tier_into_the_next()
    {
        Assert.Equal(T(11, 0) + T(12, 1) + T(12, 2) + T(12, 3) + T(12, 4) + T(5, 5), Join(
            Column(T(11, 0), 0, indent: 1), Column(T(12, 1), 1), Column(T(12, 2), 2), Column(T(12, 3), 3),
            Column(T(12, 4), 0, top: Tier2), Column(T(5, 5), 1, top: Tier2)));
    }

    [Fact]
    public void Next_tier_wraps_on_and_keeps_its_own_paragraphs()
    {
        // Tier 2: the run-on column, then a paragraph of its own (indented).
        Assert.Equal(T(11, 0) + T(12, 1) + T(12, 2) + T(4, 3) + "\n" + T(11, 4) + T(12, 5) + T(3, 6), Join(
            Column(T(11, 0), 0, indent: 1), Column(T(12, 1), 1), Column(T(12, 2), 2),
            Column(T(4, 3), 0, top: Tier2),
            Column(T(11, 4), 1, indent: 1, top: Tier2), Column(T(12, 5), 2, top: Tier2), Column(T(3, 6), 3, top: Tier2)));
    }

    [Fact]
    public void Indented_first_column_of_the_next_tier_starts_a_paragraph()
    {
        Assert.Equal(T(11, 0) + T(12, 1) + T(12, 2) + "\n" + T(11, 3) + T(4, 4), Join(
            Column(T(11, 0), 0, indent: 1), Column(T(12, 1), 1), Column(T(12, 2), 2),
            Column(T(11, 3), 0, indent: 1, top: Tier2), Column(T(4, 4), 1, top: Tier2)));
    }

    [Fact]
    public void Tier_ending_with_a_short_column_ends_its_paragraph()
    {
        Assert.Equal(T(11, 0) + T(12, 1) + T(5, 2) + "\n" + T(12, 3) + T(4, 4), Join(
            Column(T(11, 0), 0, indent: 1), Column(T(12, 1), 1), Column(T(5, 2), 2),
            Column(T(12, 3), 0, top: Tier2), Column(T(4, 4), 1, top: Tier2)));
    }

    [Fact]
    public void Single_column_tier_runs_on_only_from_a_cut_sentence()
    {
        var head = new[] { Column(T(11, 0), 0, indent: 1), Column(T(12, 1), 1) };
        // Mid-sentence: the sentence goes on below the gutter.
        Assert.Equal(T(11, 0) + T(12, 1) + T(12, 2) + T(4, 3), Join([.. head, Column(T(12, 2), 2), Column(T(4, 3), 0, top: Tier2)]));
        // After a full stop the lone column below could be a new paragraph: keep the break.
        var ended = T(11, 2) + "。";
        Assert.Equal(T(11, 0) + T(12, 1) + ended + "\n" + T(4, 3), Join([.. head, Column(ended, 2), Column(T(4, 3), 0, top: Tier2)]));
    }

    [Fact]
    public void Page_number_below_the_last_column_is_not_glued_to_it()
    {
        var number = Line("12", Rect(560, 1500, 610, 1530));
        Assert.Equal(T(24, 0) + T(25, 1) + "\n12", Join(Column(T(24, 0), 0, indent: 1), Column(T(25, 1), 1), number));
    }

    [Fact]
    public void Tilted_two_character_box_closing_a_paragraph_still_wraps()
    {
        // The last tier of a curved photo: the detector tilted the box of "る。" by about 8°.
        static OcrResultLine L(string t, params double[] p) => new([[p[0], p[1]], [p[2], p[3]], [p[4], p[5]], [p[6], p[7]]], t, true, 0.9);
        OcrResultLine[] lines =
        [
            L("夕方になると、提灯に一", 960, 1020, 989, 1021, 984, 1331, 954, 1331),
            L("斉に明かりがともされる。", 911, 990, 940, 990, 936, 1322, 906, 1322),
            L("山のふもとから見上げる", 862, 988, 892, 988, 887, 1304, 857, 1303),
            L("と、まるで光の川が流れて", 812, 987, 842, 988, 837, 1328, 807, 1327),
            L("いるように見えるそうだ。", 763, 987, 793, 987, 788, 1315, 758, 1315),
            L("祭りが終わると、村には", 714, 1009, 743, 1009, 738, 1324, 709, 1324),
            L("本格的な冬が近づいてく", 664, 980, 694, 980, 690, 1294, 660, 1294),
            L("る。", 617, 982, 640, 978, 646, 1020, 623, 1023),
        ];
        Assert.Equal("夕方になると、提灯に一斉に明かりがともされる。山のふもとから見上げると、まるで光の川が流れているように見えるそうだ。\n"
            + "祭りが終わると、村には本格的な冬が近づいてくる。", Join(lines));
    }

    // ---- results and offsets ------------------------------------------------------------------

    [Fact]
    public void Manga_bubbles_are_always_separate()
    {
        var page = VerticalPage();
        var (text, _) = OcrText.Join(new OcrResult(2000, 2000, page), manga: true);
        Assert.Equal(string.Join("\n", page.Select(l => l.Text)), text);
    }

    [Fact]
    public void Offsets_cover_every_line_and_mismatched_char_boxes_are_dropped()
    {
        var chars = Enumerable.Range(0, 24).Select(i => new OcrChar(Rect(950, 150 + 50 * i, 1000, 200 + 50 * i), 0)).ToList();
        var page = VerticalPage();
        page[0] = page[0] with { Text = " " + page[0].Text + " ", Chars = chars };   // padded text, boxes match the trimmed text
        page[1] = page[1] with { Chars = chars };                                      // boxes for another text length
        var blank = Line("  ", Rect(0, 0, 10, 10));
        var (text, lines) = OcrText.Join(new OcrResult(2000, 2000, [.. page, blank]));

        Assert.Equal(5, lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            Assert.Equal(lines[i].Text, text[lines[i].Start..lines[i].End]);
            Assert.Equal(page[i].Text.Trim(), lines[i].Text);
            if (i > 0) Assert.True(lines[i].Start - lines[i - 1].End <= 1); // "" or "\n" between lines
        }
        Assert.Same(chars, lines[0].Chars);
        Assert.Null(lines[1].Chars);
        // A word cut by the wrap spans the end of one line and the start of the next.
        Assert.Equal(lines[0].End, lines[1].Start);
    }

    [Fact]
    public void Empty_and_single_line_results()
    {
        Assert.Equal("", OcrText.Join(new OcrResult(10, 10, [])).Text);
        Assert.Equal(T(5, 0), Join(Row(" " + T(5, 0) + "\n", 0)));
        Assert.Empty(OcrText.Separators([]));
    }
}
