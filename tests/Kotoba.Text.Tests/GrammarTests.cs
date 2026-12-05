using Kotoba.Core;
using Kotoba.Text.Grammar;
using Xunit;

namespace Kotoba.Text.Tests;

public class GrammarTests(AnalyzerFixture f) : IClassFixture<AnalyzerFixture>
{
    private UniDicAnalyzer Analyzer
    {
        get
        {
            Assert.SkipUnless(AnalyzerFixture.Available, $"UniDic/JMdict not found under {AnalyzerFixture.DataRoot}");
            return f.Analyzer!;
        }
    }

    private GrammarBuildResult Build(string title, string? formation, params string[] examples) =>
        new GrammarRuleBuilder(Analyzer).Build(new GrammarSource(5, title, formation, examples));

    /// <summary>Matched surface texts (segments joined with …) for the rules on the first sentence of text.</summary>
    private List<string> Hits(IReadOnlyList<GrammarRule> rules, string text, int level = 5, GrammarDisplay display = GrammarDisplay.Highlight)
    {
        var matcher = new GrammarMatcher(rules.Select(r => new GrammarPattern(1, level, r, display)));
        var sentence = Analyzer.Analyze(text).Sentences[0];
        return matcher.Match(sentence.Morphemes!).Select(m => string.Join("…", m.Spans.Select(s => text[s.Start..s.End]))).ToList();
    }

    [Fact]
    public void Title_parsing_separates_placeholders_variants_and_sentence_start()
    {
        var t = Assert.Single(GrammarRuleBuilder.ParseTitle("Verb たことがある (~ta koto ga aru)"));
        Assert.Equal(["たことがある"], t.Segments);
        Assert.Equal("Verb", t.LeadingPlaceholder);

        var variants = GrammarRuleBuilder.ParseTitle("～ても/でも (〜te mo/demo)");
        Assert.Equal(2, variants.Count);
        Assert.Equal(["ても"], variants[0].Segments);
        Assert.Equal(["でも"], variants[1].Segments);

        var gap = Assert.Single(GrammarRuleBuilder.ParseTitle("あまり～ありません (amari ~ arimasen)"));
        Assert.Equal(["あまり", "ありません"], gap.Segments);

        var start = Assert.Single(GrammarRuleBuilder.ParseTitle("文A。それで 文B (Bun A. Sorede Bun B)"));
        Assert.Equal(["それで"], start.Segments);
        Assert.True(start.AtStart);

        var dict = Assert.Single(GrammarRuleBuilder.ParseTitle("Verb る ことがある (〜ru koto ga aru)"));
        Assert.Equal(["ことがある"], dict.Segments);
        Assert.True(dict.DictionaryForm);
    }

    [Fact]
    public void Rule_from_examples_matches_inflected_forms_only_after_ta()
    {
        var r = Build("Verb たことがある (~ta koto ga aru)", "Verb-た form + ことがある",
            "日本に行ったことがあります。", "寿司を食べたことがある。", "その映画を見たことがありますか。", "富士山に登ったことがあります。");
        Assert.True(r.Validated, r.Problem);
        Assert.Equal(["だことがあっ"], Hits(r.Rules, "子供のころ、北海道に住んだことがあった。"));
        Assert.Equal(["たことがある"], Hits(r.Rules, "一度会ったことがある。"));
        Assert.Empty(Hits(r.Rules, "忘れることがある。"));
    }

    [Fact]
    public void Voiced_auxiliary_matches_the_unvoiced_title()
    {
        var r = Build("Verb たら (~tara)", "Verb-た form + ら",
            "雨が降ったら、家にいます。", "駅に着いたら、電話してください。", "本を読んだら、感想を教えて。", "安かったら、買います。");
        Assert.True(r.Validated, r.Problem);
        Assert.Equal(["だら"], Hits(r.Rules, "この本を読んだら、返してください。"));
    }

    [Fact]
    public void Trailing_negation_matches_plain_and_polite_negatives_across_a_gap()
    {
        var r = Build("あまり～ない (amari ~nai)", "あまり + Verb-ない",
            "あまり食べない。", "肉はあまり好きではありません。", "最近あまり寝ていない。", "この店はあまり高くない。");
        Assert.True(r.Validated, r.Problem);
        Assert.Equal(["あまり…ない"], Hits(r.Rules, "あまり時間がない。"));
        Assert.Equal(["あまり…ません"], Hits(r.Rules, "あまり行きません。"));
    }

    [Fact]
    public void Slash_variants_each_count()
    {
        var r = Build("～ても/でも (〜te mo/demo)", "Verb-て form + も",
            "雨が降っても、行きます。", "いくら読んでも、わからない。", "安くても、買わない。", "泳いでも、疲れない。");
        Assert.True(r.Validated, r.Problem);
        Assert.Equal(2, r.Rules.Count);
        Assert.Single(Hits(r.Rules, "何度呼んでも返事がない。"));
    }

    [Fact]
    public void Longer_match_absorbs_nested_one_and_hidden_matches_are_not_reported()
    {
        GrammarElement L(string lemma) => new() { Lemma = [lemma] };
        var te = new GrammarRule { Segments = [new([L("て")])] };
        var teiru = new GrammarRule { Segments = [new([L("て"), L("居る")])] };
        var temiru = new GrammarRule { Segments = [new([L("て"), L("見る")])] };
        var matcher = new GrammarMatcher([
            new GrammarPattern(1, 5, te, GrammarDisplay.Panel),
            new GrammarPattern(2, 5, teiru, GrammarDisplay.Hidden),
            new GrammarPattern(3, 4, temiru, GrammarDisplay.Highlight),
        ]);
        IReadOnlyList<GrammarMatch> Match(string s) => matcher.Match(Analyzer.Analyze(s).Sentences[0].Morphemes!);

        Assert.Equal(3, Assert.Single(Match("一度食べてみたい。")).GrammarId);
        Assert.Empty(Match("雨が降っている。"));           // 〜ている is hidden and absorbs て
        Assert.Equal(1, Assert.Single(Match("走って帰った。")).GrammarId);
    }

    [Fact]
    public void Fused_grammar_inside_a_compound_verb_is_found()
    {
        var r = Build("～上げる (〜ageru)", "Verb-ますstem + 上げる",
            "レポートを書き上げる。", "一晩で絵を仕上げた。", "論文を書き上げました。", "彼は作品を作り上げた。");
        Assert.True(r.Validated, r.Problem);
        Assert.NotEmpty(Hits(r.Rules, "ようやく小説を書き上げた。"));
    }
}
