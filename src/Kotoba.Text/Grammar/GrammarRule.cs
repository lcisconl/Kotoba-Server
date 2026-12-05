using System.Text.Json.Serialization;

namespace Kotoba.Text.Grammar;

/// <summary>
/// A pattern over UniDic short units. Segments match in order; elements inside a segment are
/// contiguous, and up to <see cref="MaxGap"/> units may separate two segments (「あまり〜ない」).
/// Stored as JSON in grammar_points.rule and in grammar-rules.overrides.json.
/// </summary>
public sealed record GrammarRule
{
    public required IReadOnlyList<GrammarSegment> Segments { get; init; }

    /// <summary>Constraint on the unit right before the first segment (e.g. "Verb + て": a verb or auxiliary).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GrammarElement? Before { get; init; }

    /// <summary>Most units allowed between two segments.</summary>
    public int MaxGap { get; init; } = 10;

    /// <summary>The match must start the sentence (only punctuation before it): 「A。では、B」.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AtStart { get; init; }
}

/// <param name="MaxGapBefore">Overrides <see cref="GrammarRule.MaxGap"/> before this segment (a title space allows only a comma or so).</param>
public sealed record GrammarSegment(
    IReadOnlyList<GrammarElement> Elements,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxGapBefore = null);

/// <summary>One short unit. Every set constraint must hold; list constraints match any of their values.</summary>
public sealed record GrammarElement
{
    /// <summary>UniDic lemma (normalized orthography: 事, 有る, 為る), any of.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Lemma { get; init; }

    /// <summary>Surface form, any of (for patterns the lemma cannot express).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Surface { get; init; }

    /// <summary>Part of speech level 1 (動詞, 助詞, 助動詞, 名詞 …), any of.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Pos { get; init; }

    /// <summary>Conjugation form prefix (連用形, 仮定形, 意志推量形 …), any of.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? CForm { get; init; }

    /// <summary>
    /// Surface, reading or dictionary form ends with any of these: grammar fused into one unit
    /// (書き上げる ⊃ 上げる, 読みかけ ⊃ かけ, おいしく ⊃ く).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Ends { get; init; }

    /// <summary>The element may be absent.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Optional { get; init; }
}

/// <summary>How a grammar point appears in the reader.</summary>
public enum GrammarDisplay
{
    /// <summary>Underlined in articles and listed in the sentence panel.</summary>
    Highlight,
    /// <summary>Too common or too ambiguous to underline: listed in the sentence panel only.</summary>
    Panel,
    /// <summary>No reliable rule: not detected in text (still browsable, addable and reviewable).</summary>
    Off,
    /// <summary>Basic and everywhere (は, 〜ている): matched so it absorbs nested matches, never reported.</summary>
    Hidden,
}

/// <summary>A compiled rule with the grammar point it detects.</summary>
public sealed record GrammarPattern(int GrammarId, int Level, GrammarRule Rule, GrammarDisplay Display);

/// <summary>A detected grammar point: one UTF-16 span per matched segment.</summary>
public sealed record GrammarMatch(int GrammarId, int Level, GrammarDisplay Display, IReadOnlyList<(int Start, int End)> Spans, int Specificity = 0)
{
    public int Start => Spans[0].Start;
    public int End => Spans[^1].End;
    public int Covered => Spans.Sum(s => s.End - s.Start);
}
