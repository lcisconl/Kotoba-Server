using Kotoba.Text;
using Xunit;

namespace Kotoba.Text.Tests;

/// <summary>Chapter and part splitting of imported works (no dictionary data needed).</summary>
public class WorkSplitterTests
{
    private static string Para(int lines, int lineLength, char c = 'あ') =>
        string.Join("\n", Enumerable.Range(0, lines).Select(_ => new string(c, lineLength - 1) + "。"));

    [Theory]
    [InlineData("# 第1章", "第1章")]
    [InlineData("## 序章　始まり", "序章　始まり")]
    [InlineData("第三話「雨の日」", "第三話「雨の日」")]
    [InlineData("　第1.5章", "第1.5章")]
    [InlineData("プロローグ", "プロローグ")]
    [InlineData("Chapter 12: The End", "Chapter 12: The End")]
    public void Headings_are_recognised(string line, string title) => Assert.Equal(title, WorkSplitter.Heading(line));

    [Theory]
    [InlineData("第三話を見た。")]
    [InlineData("「第1章はどこ？」")]
    [InlineData("今日はいい天気ですね。")]
    [InlineData("")]
    public void Ordinary_lines_are_not_headings(string line) => Assert.Null(WorkSplitter.Heading(line));

    [Fact]
    public void Text_before_the_first_heading_gets_the_fallback_chapter()
    {
        var parts = WorkSplitter.Split("\n\nまえがき。\n# 第1章\n本文。\n\n# 第2章\n続き。", "作品");
        Assert.Equal(["作品", "第1章", "第2章"], parts.Select(p => p.Chapter));
        Assert.Equal(["まえがき。", "本文。", "続き。"], parts.Select(p => p.Text));
        Assert.All(parts, p => Assert.Equal(p.Chapter, p.Title));
    }

    [Fact]
    public void Long_chapters_are_cut_at_paragraph_breaks_into_even_parts()
    {
        // 10 paragraphs of 1 000 characters → about 4 000 per part, cut only between paragraphs.
        var paragraphs = Enumerable.Range(0, 10).Select(k => Para(10, 100, (char)('ア' + k))).ToList();
        var parts = WorkSplitter.Split("# 第1章\n" + string.Join("\n\n", paragraphs), "x");

        Assert.Equal(3, parts.Count);
        Assert.Equal(["第1章 (1/3)", "第1章 (2/3)", "第1章 (3/3)"], parts.Select(p => p.Title));
        Assert.All(parts, p => Assert.InRange(p.Text.Replace("\n", "").Length, 2000, WorkSplitter.MaxPartChars));
        Assert.Equal(string.Join("\n\n", paragraphs), string.Join("\n\n", parts.Select(p => p.Text)));
    }

    [Fact]
    public void A_chapter_without_blank_lines_is_cut_at_line_breaks_into_even_parts()
    {
        // 15 000 characters → 4 parts of ~3 750, not 6 000 + 6 000 + 3 000.
        var parts = WorkSplitter.Split(Para(150, 100), "x");
        Assert.Equal(4, parts.Count);
        Assert.All(parts, p => Assert.InRange(p.Text.Replace("\n", "").Length, 3000, 4500));
        Assert.Equal(Para(150, 100), string.Join("\n", parts.Select(p => p.Text)));
    }

    [Fact]
    public void A_paragraph_break_within_reach_is_preferred_over_a_line_cut()
    {
        // 3 000 + 2 500 | 2 000 + 3 000: the break after 5 500 characters is still within the maximum.
        var text = Para(30, 100) + "\n" + Para(25, 100, 'イ') + "\n\n" + Para(20, 100, 'ウ') + "\n" + Para(30, 100, 'エ');
        var parts = WorkSplitter.Split(text, "x");
        Assert.Equal(2, parts.Count);
        Assert.EndsWith("イ。", parts[0].Text);
        Assert.StartsWith("ウ", parts[1].Text);
    }

    [Fact]
    public void An_overlong_line_is_cut_after_sentence_ends()
    {
        var line = string.Concat(Enumerable.Repeat(new string('字', 99) + "。", 150)); // 15 000 characters, one line
        var parts = WorkSplitter.Split(line, "x");
        Assert.True(parts.Count >= 3);
        Assert.All(parts, p => Assert.EndsWith("。", p.Text.Split('\n')[^1]));
        Assert.Equal(line, string.Concat(parts.Select(p => p.Text.Replace("\n", ""))));
    }

    [Fact]
    public void Short_chapters_stay_whole_and_empty_chapters_vanish()
    {
        var parts = WorkSplitter.Split("# 第1章\n\n\n# 第2章\n短い。\n\n\n\n二段落目。", "x");
        var part = Assert.Single(parts);
        Assert.Equal("第2章", part.Title);
        Assert.Equal("短い。\n\n二段落目。", part.Text);
    }
}
