using System.Text.RegularExpressions;
using Kotoba.Core;

namespace Kotoba.Text.Grammar;

/// <summary>A grammar point as published (hanabira.org): title like 「Verb たことがある (~ta koto ga aru)」, formation, example sentences.</summary>
public sealed record GrammarSource(int Level, string Title, string? Formation, IReadOnlyList<string> Examples);

/// <summary>Builder outcome: one rule per title variant (「ても/でも」). <see cref="Passed"/> of <see cref="Total"/> examples match.</summary>
public sealed record GrammarBuildResult(IReadOnlyList<GrammarRule> Rules, int Passed, int Total, string Method, string? Problem)
{
    public bool Validated => Rules.Count > 0 && Total > 0 && Passed >= GrammarRuleBuilder.Required(Total);
}

/// <summary>
/// Derives detection rules from a grammar point's title and examples:
/// 1. the title's Japanese runs become anchor segments (placeholders like Verb/Noun and 〜 separate
///    them; 「A/B」 alternatives become separate variants);
/// 2. each anchor is located in every example — by surface, reading or dictionary form, voicing-tolerant,
///    also at the end of a fused unit (書き上げる ⊃ 上げる) — and the units of the majority location become
///    the elements: lemma + part of speech, plus the conjugation form when the title spells an inflected
///    form (たら, ざる, ましょう); a trailing 「〜ない/ません」 segment becomes "any negation";
/// 3. a placeholder right before the anchor (Verb, Noun, い-Adjective …) becomes a constraint on the
///    preceding unit if the examples agree; 「A。では」 requires the sentence start;
/// 4. the rules must match all examples but at most one.
/// </summary>
public sealed partial class GrammarRuleBuilder(ITextAnalyzer analyzer)
{
    /// <summary>Examples a rule must match: all but one (all of one or two).</summary>
    public static int Required(int total) => total <= 2 ? total : total - 1;

    /// <summary>Any negation: ない (aux and adjective 無い), ず/ぬ (ません = ます + ぬ).</summary>
    public static readonly GrammarElement Negation = new() { Lemma = ["ない", "無い", "ず", "ぬ"], Pos = ["助動詞", "形容詞"] };

    private static readonly HashSet<string> NegationAnchors = new(StringComparer.Ordinal)
    {
        "ない", "ません", "ないです", "ありません", "なかった", "ませんでした", "ないで", "ず",
    };

    public GrammarBuildResult Build(GrammarSource source)
    {
        var examples = source.Examples.Where(e => !string.IsNullOrWhiteSpace(e)).Select(Sentences).ToList();
        var variants = ParseTitle(source.Title);
        if (variants.All(v => v.Segments.Count == 0)) return new([], 0, examples.Count, "none", "title has no Japanese anchor");
        if (examples.Count == 0) return new([], 0, 0, "none", "no examples");

        var rules = new List<GrammarRule>();
        var methods = new List<string>();
        var real = variants.Where(v => v.Segments.Count > 0).ToList();
        foreach (var title in real)
        {
            // With 「する/なる」 variants each covers only its own examples; the union is tested below.
            if (BuildVariant(title, source.Formation, examples, real.Count > 1 ? 1 : Required(examples.Count)) is { } r)
            {
                rules.AddRange(r.Rules);
                methods.Add(r.Method);
            }
        }
        if (rules.Count == 0) return new([], 0, examples.Count, "none", "anchor not found in examples");
        var passed = SelfTest(rules, examples);
        var result = new GrammarBuildResult(rules, passed, examples.Count, string.Join('+', methods.Distinct()), null);
        return result.Validated ? result : result with { Problem = $"matches {passed}/{examples.Count} examples" };
    }

    private (List<GrammarRule> Rules, string Method)? BuildVariant(ParsedTitle title, string? formation, List<List<List<Morpheme>>> examples, int required)
    {
        // Joined segments first; then split at the title's spaces (「と どっち」 vs 「と、どっち」) with a short gap.
        var attempts = new List<(string Method, List<(string Text, int? Gap)> Segments)>
        {
            ("examples", title.Segments.Select(s => (s.Replace(" ", "", StringComparison.Ordinal), (int?)null)).ToList()),
        };
        if (title.Segments.Any(s => s.Contains(' ', StringComparison.Ordinal)))
            attempts.Add(("examples-split", title.Segments.SelectMany(s => s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select((p, k) => (p, k == 0 ? (int?)null : 2))).ToList()));

        (List<GrammarRule> Rules, string Method, int Passed)? best = null;
        foreach (var (method, segments) in attempts)
        {
            foreach (var (m, built) in new[] { (method, FromExamples(segments, examples)), ("title", FromTitle(segments)) })
            {
                if (built is null) continue;
                // 「A。では」 asks for the sentence start, unless the examples say otherwise.
                foreach (var atStart in title.AtStart ? new[] { true, false } : [false])
                {
                    var rules = Expand(built with { AtStart = atStart });
                    var passed = SelfTest(rules, examples);
                    if (best is null || passed > best.Value.Passed) best = (rules, m, passed);
                    if (passed >= required) break;
                }
                if (best is { } b0 && b0.Passed >= required) break;
            }
            if (best is { } b && b.Passed >= required) break;
        }
        if (best is not { } chosen) return null;

        // Preceding-unit constraint, kept only when the examples still pass.
        if (BeforeConstraint(title, formation) is { } before)
        {
            var constrained = chosen.Rules.Select(r => r with { Before = before }).ToList();
            var passed = SelfTest(constrained, examples);
            if (passed >= required) chosen = (constrained, chosen.Method, passed);
        }
        return (chosen.Rules, chosen.Method);
    }

    /// <summary>A segment ending in a negation also matches the polite 「〜ありません」 (有る + ます + ぬ).</summary>
    public static List<GrammarRule> Expand(GrammarRule rule)
    {
        var rules = new List<GrammarRule> { rule };
        if (!rule.Segments.Any(s => IsNegation(s.Elements[^1]))) return rules;
        var polite = rule.Segments.Select(s => !IsNegation(s.Elements[^1]) ? s : new GrammarSegment(
            [.. s.Elements.Take(s.Elements.Count - 1), Arimasu, Masu, PoliteNegation])).ToList();
        rules.Add(rule with { Segments = polite });
        return rules;
    }

    /// <summary>The "any negation" element (also when read back from JSON).</summary>
    public static bool IsNegation(GrammarElement e) => e.Lemma is { } l && l.Contains("無い") && l.Contains("ず") && !e.Optional;

    /// <summary>「〜ません」: the negation segment also covers the ます before ん.</summary>
    private static readonly GrammarElement OptionalMasu = new() { Lemma = ["ます"], Pos = ["助動詞"], Optional = true };

    private static readonly GrammarElement Arimasu = new() { Lemma = ["有る"], Pos = ["動詞"] };
    private static readonly GrammarElement Masu = new() { Lemma = ["ます"], Pos = ["助動詞"] };
    private static readonly GrammarElement PoliteNegation = new() { Lemma = ["ず", "ぬ"], Pos = ["助動詞"] };

    private List<List<Morpheme>> Sentences(string text) =>
        analyzer.Analyze(text).Sentences.Select(s => (s.Morphemes ?? []).Where(m => m.Pos1 != "空白").ToList()).ToList();

    /// <summary>Number of examples (lists of sentences) with at least one sentence matching any of the rules.</summary>
    public static int SelfTest(IReadOnlyList<GrammarRule> rules, IReadOnlyList<List<List<Morpheme>>> examples)
    {
        var matcher = new GrammarMatcher(rules.Select(r => new GrammarPattern(1, 5, r, GrammarDisplay.Highlight)));
        return examples.Count(ex => ex.Any(s => matcher.Match(s).Count > 0));
    }

    // ---- title ---------------------------------------------------------------------------------

    public sealed record ParsedTitle(IReadOnlyList<string> Segments, string? LeadingPlaceholder, bool DictionaryForm, bool AtStart);

    [GeneratedRegex(@"\s*[（(][^（）()]*[A-Za-z][^（）()]*[)）]\s*$")]
    private static partial Regex TrailingRomaji();

    [GeneratedRegex(@"文(?=[A-Z])")]
    private static partial Regex SentencePlaceholder();

    [GeneratedRegex(@"(?<ph>(?:[なのい]-)?[A-Za-z][A-Za-z0-9]*(?:[-'][A-Za-z0-9]+)*)|(?<gap>[～〜~…‥]+|\.{2,}|・{2,})|(?<paren>[（(][^（）()]*[)）])|(?<slash>[／/])|(?<stop>[。．])|(?<punct>[、，,！？!?「」『』:：;；\[\]［］])|(?<sp>[\s+＋]+)|(?<ja>[^\sA-Za-z0-9～〜~…‥。．、，,！？!?／/（）()+＋「」『』:：;；\[\]［］-]+)|(?<other>.)")]
    private static partial Regex TitleToken();

    private sealed record Tok(string Kind, string Value);

    /// <summary>Title → one parse per 「X/Y」 variant.</summary>
    public static IReadOnlyList<ParsedTitle> ParseTitle(string rawTitle)
    {
        var title = SentencePlaceholder().Replace(TrailingRomaji().Replace(rawTitle.Trim(), ""), "");
        var tokens = new List<Tok>();
        foreach (Match t in TitleToken().Matches(title))
        {
            var kind = new[] { "ph", "gap", "paren", "slash", "stop", "punct", "sp", "ja" }.FirstOrDefault(k => t.Groups[k].Success) ?? "other";
            tokens.Add(new Tok(kind, t.Value));
        }

        // Split at slashes: an alternative starting with Japanese replaces the last Japanese run
        // (「ても/でも」, 「する/なる」); one starting with a placeholder is a whole alternative title.
        var parts = new List<List<Tok>> { new() };
        foreach (var t in tokens)
        {
            if (t.Kind == "slash") parts.Add([]);
            else parts[^1].Add(t);
        }
        var variants = new List<List<Tok>> { parts[0] };
        foreach (var part in parts.Skip(1))
        {
            var firstReal = part.FirstOrDefault(t => t.Kind != "sp");
            if (firstReal is null) continue;
            if (firstReal.Kind == "ja")
            {
                var lastJa = parts[0].FindLastIndex(t => t.Kind == "ja");
                variants.Add(lastJa < 0 ? part : [.. parts[0].Take(lastJa), .. part]);
            }
            else variants.Add(part);
        }
        return variants.Select(Parse).ToList();
    }

    private static ParsedTitle Parse(List<Tok> tokens)
    {
        var segments = new List<string>();
        var current = "";
        string? lastPlaceholder = null;
        string? leading = null;
        var dictForm = false;
        var atStart = false;
        var afterPlaceholder = false;
        Tok? previous = null;

        void Close()
        {
            var s = current.Trim();
            if (s.Length > 0) segments.Add(s);
            current = "";
        }

        foreach (var t in tokens)
        {
            switch (t.Kind)
            {
                case "ph":
                    Close();
                    lastPlaceholder = t.Value;
                    afterPlaceholder = true;
                    break;
                case "ja":
                {
                    var ja = t.Value;
                    // 「Verb る」/「Verbる」: る marks the dictionary form, it is not part of the pattern.
                    if (afterPlaceholder && current.Length == 0 && lastPlaceholder?.StartsWith("Verb", StringComparison.Ordinal) == true && ja.StartsWith('る'))
                    {
                        if (segments.Count == 0) dictForm = true;
                        ja = ja[1..];
                        if (ja.Length == 0) break;
                    }
                    if (segments.Count == 0 && current.Length == 0)
                    {
                        leading = afterPlaceholder ? lastPlaceholder : null;
                        atStart = previous?.Kind == "stop";
                    }
                    current += ja;
                    afterPlaceholder = false;
                    break;
                }
                case "sp":
                    if (current.Length > 0) current += " ";
                    break;
                default:
                    Close();
                    afterPlaceholder = false;
                    lastPlaceholder = null;
                    break;
            }
            if (t.Kind != "sp") previous = t;
        }
        Close();
        return new ParsedTitle(segments, leading, dictForm, atStart);
    }

    private static GrammarElement? BeforeConstraint(ParsedTitle title, string? formation)
    {
        var ph = title.LeadingPlaceholder;
        if (ph is null) return null;
        string[]? pos = ph switch
        {
            _ when ph.StartsWith("Verb", StringComparison.Ordinal) => ["動詞", "助動詞"],
            _ when ph.StartsWith("Noun", StringComparison.Ordinal) => ["名詞", "代名詞", "接尾辞"],
            "い-Adjective" or "i-Adjective" => ["形容詞"],
            "な-Adjective" or "na-Adjective" or "な-adjective" => ["形状詞", "名詞"],
            _ when ph.StartsWith("Adjective", StringComparison.OrdinalIgnoreCase) => ["形容詞", "形状詞"],
            _ => null,
        };
        if (pos is null) return null;
        string[]? forms = null;
        if (pos[0] == "動詞")
        {
            var first = (formation ?? "").Split([',', '/', '、', '\n'], 2)[0].ToLowerInvariant();
            if (title.DictionaryForm || first.Contains("dictionary", StringComparison.Ordinal)) forms = ["終止形", "連体形"];
            else if (first.Contains("stem", StringComparison.Ordinal)) forms = ["連用形"];
            else if (first.Contains("volitional", StringComparison.Ordinal)) forms = ["意志推量形"];
            else if (first.Contains("ない", StringComparison.Ordinal) && (first.Contains("drop", StringComparison.Ordinal) || first.Contains("remove", StringComparison.Ordinal))) forms = ["未然形"];
        }
        return new GrammarElement { Pos = pos, CForm = forms };
    }

    // ---- anchors in examples -------------------------------------------------------------------

    /// <summary>
    /// Units covering an anchor. <see cref="Spelled"/>[k]: the title spells unit k's inflected form.
    /// <see cref="FusedEnd"/>: the anchor starts inside the first unit, covering its last characters.
    /// </summary>
    private sealed record Found(List<Morpheme> Units, bool[] Spelled, string? FusedEnd);

    private static GrammarRule? FromExamples(List<(string Text, int? Gap)> segments, List<List<List<Morpheme>>> examples)
    {
        var built = new List<GrammarSegment>();
        for (var si = 0; si < segments.Count; si++)
        {
            var (anchor, gap) = segments[si];
            if (si > 0 && NegationAnchors.Contains(anchor))
            {
                built.Add(new GrammarSegment([OptionalMasu, Negation], gap));
                continue;
            }
            var found = new List<Found>();
            foreach (var ex in examples)
            {
                foreach (var sentence in ex)
                {
                    if (Locate(sentence, anchor) is { } f) { found.Add(f); break; }
                }
            }
            if (found.Count == 0) return null;
            var group = found.GroupBy(Key).OrderByDescending(g => g.Count()).First().ToList();
            var units = group[0].Units;
            var elements = new List<GrammarElement>();
            for (var k = 0; k < units.Count; k++)
            {
                if (k == 0 && group[0].FusedEnd is not null)
                {
                    elements.Add(new GrammarElement { Pos = [units[0].Pos1], Ends = group.Select(g => g.FusedEnd!).Distinct().ToList() });
                    continue;
                }
                if (units[k].Lemma is "ない" or "無い" && units[k].Pos1 is "助動詞" or "形容詞")
                {
                    elements.Add(Negation);
                    continue;
                }
                var spelled = group.Count(g => g.Spelled[k]) * 2 > group.Count;
                var forms = spelled ? group.Select(g => FormOf(g.Units[k])).Where(f => f.Length > 0).Distinct().ToArray() : null;
                elements.Add(new GrammarElement { Lemma = [units[k].Lemma], Pos = [units[k].Pos1], CForm = forms is { Length: > 0 } ? forms : null });
            }
            built.Add(new GrammarSegment(Generalize(elements), gap));
        }
        return new GrammarRule { Segments = built };
    }

    private static string Key(Found f) =>
        (f.FusedEnd is null ? "" : "~" + f.FusedEnd + "/") + string.Join('|', f.Units.Select((u, k) =>
            k == 0 && f.FusedEnd is not null ? u.Pos1 : u.Lemma is "ない" or "無い" ? "NEG" : u.Lemma + "/" + u.Pos1));

    /// <summary>
    /// 「行きます」 in a title means the verb, not the politeness: drop a final ます and free the verb's form.
    /// A final 「verb + て」 also stands for the written 連用形 (によって/により, に沿って/に沿い): て becomes optional.
    /// </summary>
    private static List<GrammarElement> Generalize(List<GrammarElement> elements)
    {
        if (elements.Count >= 2 && elements[^1].Lemma is ["ます"] && elements[^2].Pos is ["動詞"])
        {
            elements = elements[..^1];
            elements[^1] = elements[^1] with { CForm = null };
        }
        if (elements.Count >= 3 && elements[^1].Lemma is ["て"] && elements[^2].Pos is ["動詞"] && elements[^2].Lemma is { Count: > 0 })
        {
            elements = [.. elements[..^2], elements[^2] with { CForm = null }, elements[^1] with { Optional = true }];
        }
        return elements;
    }

    /// <summary>Auxiliaries keep the full form (だ 連用形-ニ 「に」 ≠ 連用形-一般 「で」); others only its head (連用形).</summary>
    private static string FormOf(Morpheme u)
    {
        if (u.Pos1 == "助動詞") return u.CForm;
        var i = u.CForm.IndexOf('-', StringComparison.Ordinal);
        return i < 0 ? u.CForm : u.CForm[..i];
    }

    /// <summary>Finds the anchor as a run of units: whole units first, then starting inside a unit (fused grammar).</summary>
    private static Found? Locate(List<Morpheme> units, string anchor)
    {
        for (var i = 0; i < units.Count; i++)
        {
            var flags = new List<bool>();
            if (Walk(units, i, anchor, flags)) return new Found(units.GetRange(i, flags.Count), [.. flags], null);
        }
        for (var i = 0; i < units.Count; i++)
        {
            var u = units[i];
            if (u.Pos1 is "補助記号" or "記号") continue;
            foreach (var (text, _) in Candidates(u))
            {
                for (var len = Math.Min(text.Length - 1, anchor.Length); len >= 1; len--)
                {
                    var tail = text[^len..];
                    if (Fold(tail, u) != Fold(anchor[..len], u)) continue;
                    var flags = new List<bool> { false };
                    if (len == anchor.Length) return new Found([u], [.. flags], anchor);
                    if (Walk(units, i + 1, anchor[len..], flags)) return new Found(units.GetRange(i, flags.Count), [.. flags], anchor[..len]);
                }
            }
        }
        return null;
    }

    /// <summary>Consumes <paramref name="rest"/> from unit k on; the final unit may match by dictionary form.</summary>
    private static bool Walk(List<Morpheme> units, int k, string rest, List<bool> flags)
    {
        if (k >= units.Count || rest.Length == 0) return false;
        var u = units[k];
        foreach (var (text, isBase) in Candidates(u))
        {
            if (!Same(rest, text, u)) continue;
            flags.Add(!isBase && u.Surface != u.Base);
            return true;
        }
        foreach (var (text, isBase) in Candidates(u))
        {
            if (isBase || !StartsWith(rest, text, u)) continue;
            flags.Add(u.Surface != u.Base);
            if (Walk(units, k + 1, rest[text.Length..], flags)) return true;
            flags.RemoveAt(flags.Count - 1);
        }
        return false;
    }

    private static IEnumerable<(string Text, bool IsBase)> Candidates(Morpheme u)
    {
        yield return (u.Surface, false);
        if (u.Reading.Length > 0 && u.Reading != u.Surface) yield return (u.Reading, false);
        if (u.Base.Length > 0) yield return (u.Base, true);
        if (u.BaseReading.Length > 0 && u.BaseReading != u.Base) yield return (u.BaseReading, true);
    }

    private static bool Same(string rest, string text, Morpheme u) =>
        text.Length > 0 && (rest == text || Fold(rest, u) == Fold(text, u));

    private static bool StartsWith(string rest, string text, Morpheme u)
    {
        if (text.Length == 0 || text.Length >= rest.Length) return false;
        var head = rest[..text.Length];
        return head == text || Fold(head, u) == Fold(text, u);
    }

    /// <summary>Hiragana; for particles and auxiliaries also unvoiced first kana (読んだら ≈ たら, で ≈ て).</summary>
    private static string Fold(string s, Morpheme u)
    {
        var h = KanaUtil.ToHiragana(s);
        if (h.Length == 0 || u.Pos1 is not ("助詞" or "助動詞")) return h;
        var c = h[0];
        var unvoiced = c switch
        {
            >= 'が' and <= 'ぢ' when (c - 'が') % 2 == 0 => (char)(c - 1),
            'づ' or 'で' or 'ど' => (char)(c - 1),
            >= 'ば' and <= 'ぼ' when (c - 'ば') % 3 == 0 => (char)(c - 1),
            _ => c,
        };
        return unvoiced + h[1..];
    }

    /// <summary>Fallback: tokenize the anchor on its own.</summary>
    private GrammarRule? FromTitle(List<(string Text, int? Gap)> segments)
    {
        var built = new List<GrammarSegment>();
        for (var si = 0; si < segments.Count; si++)
        {
            var (anchor, gap) = segments[si];
            if (si > 0 && NegationAnchors.Contains(anchor))
            {
                built.Add(new GrammarSegment([OptionalMasu, Negation], gap));
                continue;
            }
            var units = analyzer.Analyze(anchor).Sentences.SelectMany(s => s.Morphemes ?? []).Where(m => m.Pos1 is not ("空白" or "補助記号")).ToList();
            if (units.Count == 0) return null;
            var elements = units.Select(u => new GrammarElement
            {
                Lemma = [u.Lemma],
                Pos = [u.Pos1],
                CForm = u.Surface != u.Base && u.CForm.Length > 0 ? [FormOf(u)] : null,
            }).ToList();
            built.Add(new GrammarSegment(Generalize(elements), gap));
        }
        return new GrammarRule { Segments = built };
    }
}
