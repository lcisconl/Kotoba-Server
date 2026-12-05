using Kotoba.Core;
using Kotoba.Core.Contracts;
using Xunit;

namespace Kotoba.Text.Tests;

public class AnalyzerTests(AnalyzerFixture f) : IClassFixture<AnalyzerFixture>
{
    private List<Chunk> Chunks(string text)
    {
        Assert.SkipUnless(AnalyzerFixture.Available, $"UniDic/JMdict not found under {AnalyzerFixture.DataRoot}");
        return f.Analyzer!.Analyze(text).Sentences.SelectMany(s => s.Chunks).ToList();
    }

    private static string Describe(IEnumerable<Chunk> chunks) => string.Join(" | ", chunks.Select(c => $"{c.Text}({c.Lemma}/{c.Reading}/{c.Pos}{(c.Clickable ? "" : ",x")})"));

    [Fact]
    public void Verb_with_auxiliaries_is_one_chunk()
    {
        var c = Chunks("食べられなかった");
        var only = Assert.Single(c);
        Assert.Equal("食べられなかった", only.Text);
        Assert.Equal("食べる", only.Lemma);
        Assert.Equal("たべる", only.Reading);
        Assert.Equal(PosCategory.Verb, only.Pos);
        Assert.Equal(VerbClass.Ichidan, only.VerbClass);
        Assert.Equal("食", only.Ruby[0].T);
        Assert.Equal("た", only.Ruby[0].R);
    }

    [Fact]
    public void Kuru_and_suru()
    {
        var kita = Chunks("来た").Single();
        Assert.Equal("来る", kita.Lemma);
        Assert.Equal("くる", kita.Reading);
        Assert.Equal(VerbClass.Kuru, kita.VerbClass);
        Assert.Equal("き", kita.Ruby[0].R); // furigana follows the surface reading, not the lemma

        var c = Chunks("毎日日本語を勉強しています。");
        var study = c.Single(x => x.Lemma == "勉強");
        Assert.Equal("勉強しています", study.Text);
        Assert.True(study.Suru);
        Assert.Equal(PosCategory.Noun, study.Pos);
        Assert.Contains(c, x => x.Text == "を" && !x.Clickable);
        Assert.Contains(c, x => x.Text == "。" && !x.Clickable);
    }

    [Fact]
    public void Na_adjective_takes_na()
    {
        var c = Chunks("静かな部屋");
        Assert.Equal("静かな", c[0].Text);
        Assert.Equal(PosCategory.NaAdj, c[0].Pos);
        Assert.Equal("静か", c[0].Lemma);
        Assert.Equal("部屋", c[1].Lemma);
    }

    [Fact]
    public void Offsets_survive_emoji_and_supplementary_kanji()
    {
        const string text = "😀食べる。𠮟る。  先頭";
        var chunks = f.Analyzer is null ? [] : f.Analyzer.Analyze(text).Sentences.SelectMany(s => s.Chunks).ToList();
        Assert.SkipUnless(AnalyzerFixture.Available, "data missing");
        foreach (var ch in chunks) Assert.Equal(text[ch.Start..ch.End], ch.Text);
        Assert.Contains(chunks, x => x.Lemma == "食べる" && x.Start == 2);
        Assert.Contains(chunks, x => x.Text.StartsWith("先頭", StringComparison.Ordinal) && x.Start == text.IndexOf("先頭", StringComparison.Ordinal));
    }

    [Fact]
    public void Long_units_merge_against_jmdict_and_keep_parts()
    {
        var c = Chunks("国家公務員試験を受ける。");
        var merged = c.First(x => x.Lemma == "国家公務員");
        Assert.NotNull(merged.JmdictId);
        Assert.NotNull(merged.Parts);
        Assert.Equal("国家公務員", string.Concat(merged.Parts!.Select(p => p.Text)));
        Assert.Equal("こっかこうむいん", merged.Reading);

        var t = Chunks("取り扱い説明書を読む");
        Assert.Contains(t, x => x.Lemma is "取り扱い説明書" or "取り扱い");
    }

    [Fact]
    public void Compound_verb_merges_and_parts_cover_the_whole_chunk()
    {
        var c = Chunks("荷物を取り扱った。");
        var v = c.Single(x => x.Lemma == "取り扱う");
        Assert.Equal("取り扱った", v.Text);
        Assert.Equal(PosCategory.Verb, v.Pos);
        // UniDic may already have the compound as one word (then there are no parts).
        if (v.Parts is not null) Assert.Equal(v.Text, string.Concat(v.Parts.Select(p => p.Text)));
    }

    [Fact]
    public void Katakana_lemma_has_no_suffix_and_no_ruby()
    {
        var c = Chunks("コンピューターを使う");
        Assert.Equal("コンピューター", c[0].Lemma);
        Assert.Equal("こんぴゅーたー", c[0].Reading);
        Assert.Null(c[0].Ruby.Single().R);
        Assert.Equal(VerbClass.Godan, c.Single(x => x.Lemma == "使う").VerbClass);
    }

    [Fact]
    public void Numbers_and_symbols_are_not_clickable()
    {
        var c = Chunks("3人が来た。");
        Assert.False(c[0].Clickable);
    }

    [Fact]
    public void Long_article_is_tokenized_with_consistent_offsets()
    {
        var text = string.Concat(Enumerable.Repeat("今日はいい天気ですね。私は毎日日本語を勉強しています。\n", 1000));
        Assert.SkipUnless(AnalyzerFixture.Available, "data missing");
        var a = f.Analyzer!.Analyze(text);
        Assert.Equal(2000, a.Sentences.Count);
        foreach (var s in a.Sentences)
        foreach (var ch in s.Chunks)
            Assert.Equal(text[ch.Start..ch.End], ch.Text);
    }

    [Theory]
    [InlineData("食べる", "たべる", "食[た]べる")]
    [InlineData("お茶", "おちゃ", "お茶[ちゃ]")]
    [InlineData("取り扱い", "とりあつかい", "取[と]り扱[あつか]い")]
    [InlineData("今日", "きょう", "今日[きょう]")]
    [InlineData("カタカナ", "かたかな", "カタカナ")]
    [InlineData("人々", "ひとびと", "人々[ひとびと]")]
    public void Ruby_alignment(string text, string reading, string expected)
    {
        var segs = RubyAligner.Align(text, reading);
        Assert.Equal(expected, string.Concat(segs.Select(s => s.R is null ? s.T : $"{s.T}[{s.R}]")));
    }

    [Fact]
    public void Sentence_splitter_keeps_closing_quotes()
    {
        var spans = SentenceSplitter.Split("「行こう！」と言った。\n次の文");
        Assert.Equal(3, spans.Count);
        Assert.Equal((0, 6), spans[0]);
    }

    [Fact]
    public void Wordfreq_reads_zipf()
    {
        var path = Path.Combine(AnalyzerFixture.DataRoot, "dict", "wordfreq", "large_ja.msgpack.gz");
        Assert.SkipUnless(File.Exists(path), "wordfreq missing");
        var map = new Dictionary<string, double>();
        foreach (var (w, z) in WordfreqReader.Read(path)) map.TryAdd(w, z);
        Assert.True(map.Count > 100_000, $"{map.Count} words");
        Assert.InRange(map["の"], 7.0, 8.5);
        Assert.InRange(map["勉強"], 4.0, 6.0);
    }
}
