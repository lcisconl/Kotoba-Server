using System.Text;
using Kotoba.Core;
using Kotoba.Core.Contracts;
using NMeCab.Specialized;

namespace Kotoba.Text;

/// <summary>A UniDic short unit (one MeCab node).</summary>
internal sealed record Morph
{
    public required string Surface { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public required string Pos1 { get; init; }
    public required string Pos2 { get; init; }
    public required string Pos3 { get; init; }
    public required string CType { get; init; }
    public required string CForm { get; init; }
    public required string Lemma { get; init; }
    public required string OrthBase { get; init; }
    public required string Kana { get; init; }
    public required string KanaBase { get; init; }
    public bool Unknown { get; init; }

    public bool Is(string pos1) => Pos1 == pos1;
    public bool IsFunctional => Pos1 is "助詞" or "助動詞" or "補助記号" or "記号" or "空白";
    public bool IsNumeral => Pos1 == "名詞" && Pos2 == "数詞";
    public bool IsSuruVerb => Pos1 == "動詞" && (OrthBase is "する" or "為る" || KanaUtil.StripLemmaSuffix(Lemma) is "為る" or "する");
    public bool IsRenyou => CForm.StartsWith("連用形", StringComparison.Ordinal);

    /// <summary>Dictionary form: OrthBase, else Lemma without its "-xxx" suffix, else the surface.</summary>
    public string BaseForm => !string.IsNullOrEmpty(OrthBase) && OrthBase != "*" ? OrthBase
        : !string.IsNullOrEmpty(Lemma) && Lemma != "*" ? KanaUtil.StripLemmaSuffix(Lemma)
        : Surface;

    /// <summary>Hiragana reading of the dictionary form (KanaBase; never Pron).</summary>
    public string? BaseReading => !string.IsNullOrEmpty(KanaBase) && KanaBase != "*" ? KanaUtil.ToHiragana(KanaBase)
        : KanaUtil.IsAllKana(Surface) ? KanaUtil.ToHiragana(Surface) : null;

    /// <summary>Hiragana reading of the surface as written (for furigana).</summary>
    public string? SurfaceReading => !string.IsNullOrEmpty(Kana) && Kana != "*" ? KanaUtil.ToHiragana(Kana)
        : KanaUtil.IsAllKana(Surface) ? KanaUtil.ToHiragana(Surface) : null;
}

/// <summary>A unit after long-unit merging: one morph, or a JMdict-validated compound.</summary>
internal sealed record Unit(IReadOnlyList<Morph> Morphs, string? MergedLemma = null, string? MergedReading = null, int? JmdictId = null)
{
    public Morph Head => Morphs[^1];
    public Morph First => Morphs[0];
    public bool Merged => Morphs.Count > 1;
    public int Start => Morphs[0].Start;
    public int End => Morphs[^1].End;
}

/// <summary>
/// ITextAnalyzer over NMeCab + UniDic CWJ: sentence split → MeCab short units → JMdict-validated
/// long-unit merge → display chunks (content word + trailing auxiliaries) with lemma, hiragana
/// reading, POS, ruby and parts. Thread-safe (parses are serialized on one tagger).
/// </summary>
public sealed class UniDicAnalyzer : ITextAnalyzer, IDisposable
{
    private const int MaxMergeTokens = 6;
    private const int MaxMergeChars = 12;

    private readonly MeCabUniDic22Tagger _tagger;
    private readonly Func<IHeadwordIndex> _index;
    private readonly Lock _lock = new();

    public UniDicAnalyzer(string dicDir, Func<IHeadwordIndex>? index = null)
    {
        _tagger = MeCabUniDic22Tagger.Create(dicDir);
        _index = index ?? (() => EmptyHeadwordIndex.Instance);
    }

    public void Dispose() => _tagger.Dispose();

    public TextAnalysis Analyze(string text)
    {
        var sentences = new List<SentenceSpan>();
        foreach (var (start, end) in SentenceSplitter.Split(text))
        {
            var morphs = Tokenize(text, start, end);
            var units = MergeLongUnits(morphs, _index());
            sentences.Add(new SentenceSpan(start, end, Group(text, units),
                morphs.Select(ToMorpheme).ToList()));
        }
        return new TextAnalysis(text, sentences);
    }

    private static Morpheme ToMorpheme(Morph m) => new(
        m.Surface, m.Start, m.End, m.Pos1, m.Pos2, m.CForm == "*" ? "" : m.CForm,
        m.Lemma is "" or "*" ? m.Surface : KanaUtil.StripLemmaSuffix(m.Lemma),
        m.SurfaceReading ?? "", m.BaseForm, m.BaseReading ?? "");

    internal List<Morph> Tokenize(string text, int start, int end)
    {
        MeCabUniDic22Node[] nodes;
        lock (_lock) nodes = _tagger.Parse(text.Substring(start, end - start));
        var result = new List<Morph>(nodes.Length);
        foreach (var n in nodes)
        {
            if (n.Length == 0) continue;
            var s = start + n.EPos - n.Length;
            result.Add(new Morph
            {
                Surface = text.Substring(s, n.Length),
                Start = s,
                End = s + n.Length,
                Pos1 = n.Pos1 ?? "",
                Pos2 = n.Pos2 ?? "",
                Pos3 = n.Pos3 ?? "",
                CType = n.CType ?? "",
                CForm = n.CForm ?? "",
                Lemma = n.Lemma ?? "",
                OrthBase = n.OrthBase ?? "",
                Kana = n.Kana ?? "",
                KanaBase = n.KanaBase ?? "",
                Unknown = n.Stat == NMeCab.MeCabNodeStat.Unk,
            });
        }
        return result;
    }

    // ---- long-unit merge -----------------------------------------------------------------

    private static bool NounLike(Morph m) => m.Pos1 is "名詞" or "接頭辞" or "接尾辞" or "形状詞";

    internal static List<Unit> MergeLongUnits(List<Morph> morphs, IHeadwordIndex index)
    {
        var units = new List<Unit>(morphs.Count);
        var i = 0;
        while (i < morphs.Count)
        {
            var merged = TryMerge(morphs, i, index);
            if (merged is not null)
            {
                units.Add(merged);
                i += merged.Morphs.Count;
            }
            else
            {
                units.Add(new Unit([morphs[i]]));
                i++;
            }
        }
        return units;
    }

    private static Unit? TryMerge(List<Morph> morphs, int i, IHeadwordIndex index)
    {
        var first = morphs[i];
        if (first.IsFunctional || first.Pos1 == "接尾辞") return null;
        var startsNoun = NounLike(first);
        var startsVerb = first.Is("動詞") && first.IsRenyou && i + 1 < morphs.Count && (morphs[i + 1].Is("動詞") || NounLike(morphs[i + 1]));
        if (!startsNoun && !startsVerb) return null;

        var maxLen = Math.Min(MaxMergeTokens, morphs.Count - i);
        for (var len = maxLen; len >= 2; len--)
        {
            var span = morphs.GetRange(i, len);
            if (span[^1].End - span[0].Start > MaxMergeChars) continue;
            if (!SpanAllowed(span)) continue;
            var key = new StringBuilder();
            var reading = new StringBuilder();
            for (var k = 0; k < len - 1; k++)
            {
                key.Append(span[k].Surface);
                reading.Append(span[k].SurfaceReading ?? span[k].Surface);
            }
            key.Append(span[^1].BaseForm);
            reading.Append(span[^1].BaseReading ?? span[^1].Surface);
            var keyStr = key.ToString();
            if (!index.Contains(keyStr)) continue;
            var readingStr = KanaUtil.ToHiragana(reading.ToString());
            return new Unit(span, keyStr, readingStr, index.Lookup(keyStr, readingStr));
        }
        return null;
    }

    private static bool SpanAllowed(List<Morph> span)
    {
        var last = span[^1];
        if (last.Pos1 == "接頭辞") return false;
        for (var k = 0; k < span.Count; k++)
        {
            var m = span[k];
            if (m.IsFunctional || m.Unknown) return false;
            var isLast = k == span.Count - 1;
            if (m.Is("動詞"))
            {
                if (!isLast && !m.IsRenyou) return false;
                // A verb can end the span only in a verb+verb compound (取り扱う, 思い出す).
                if (isLast && span.Take(span.Count - 1).Any(x => !x.Is("動詞"))) return false;
            }
            else if (!NounLike(m) && !m.IsNumeral) return false;
        }
        return true;
    }

    // ---- chunk grouping ------------------------------------------------------------------

    private static bool IsContent(Unit u)
    {
        var m = u.Merged ? u.Head : u.First;
        if (u.Merged) return true;
        if (m.IsFunctional || m.IsNumeral) return false;
        if (m.Pos1 is "名詞" or "代名詞" or "動詞" or "形容詞" or "形状詞" or "副詞" or "連体詞" or "接続詞" or "感動詞" or "接頭辞" or "接尾辞")
        {
            // Pure latin/digits/symbol runs are not looked up.
            return m.Surface.Any(c => KanaUtil.IsKana(c) || KanaUtil.IsKanjiLike(c));
        }
        return false;
    }

    private static bool IsAux(Unit u) => !u.Merged && u.First.Is("助動詞");
    private static bool IsTeDe(Unit u) => !u.Merged && u.First.Pos1 == "助詞" && u.First.Pos2 == "接続助詞" && u.First.Surface is "て" or "で";
    private static bool IsNonIndependent(Unit u) =>
        !u.Merged && (u.First.Is("動詞") || u.First.Is("形容詞")) && u.First.Pos2 == "非自立可能";

    internal List<Chunk> Group(string text, List<Unit> units)
    {
        var chunks = new List<Chunk>();
        var i = 0;
        while (i < units.Count)
        {
            var u = units[i];
            if (!IsContent(u))
            {
                chunks.Add(Plain(text, u));
                i++;
                continue;
            }
            var members = new List<Unit> { u };
            var head = u.Merged ? u.Head : u.First;
            var suru = false;
            var isNoun = head.Pos1 is "名詞" or "代名詞" or "接尾辞" && !(u.Merged && u.Head.Is("動詞"));
            var j = i + 1;
            while (j < units.Count)
            {
                var v = units[j];
                var prev = members[^1];
                if (IsAux(v))
                {
                    members.Add(v);
                }
                else if (isNoun && !suru && !v.Merged && v.First.IsSuruVerb && head.Pos3.Contains("サ変", StringComparison.Ordinal))
                {
                    suru = true;
                    members.Add(v);
                }
                else if (IsTeDe(v) && j + 1 < units.Count && IsNonIndependent(units[j + 1]) && (!isNoun || suru))
                {
                    members.Add(v);
                    members.Add(units[j + 1]);
                    j++;
                }
                else if (IsNonIndependent(v) && IsTeDe(prev))
                {
                    members.Add(v);
                }
                else break;
                j++;
            }
            chunks.Add(Content(text, members, suru));
            i = j;
        }
        return chunks;
    }

    private static List<RubySegment> RubyOf(IEnumerable<Morph> morphs) =>
        RubyAligner.Merge(morphs.SelectMany(m => RubyAligner.Align(m.Surface, m.SurfaceReading)));

    private static Chunk Plain(string text, Unit u) => new()
    {
        Text = text[u.Start..u.End],
        Start = u.Start,
        End = u.End,
        Clickable = false,
        Ruby = RubyOf(u.Morphs),
    };

    private static (PosCategory Pos, VerbClass? VerbClass) Classify(Morph m)
    {
        return m.Pos1 switch
        {
            "名詞" or "代名詞" => (PosCategory.Noun, null),
            "動詞" => (PosCategory.Verb, VerbClassOf(m.CType)),
            "形容詞" => (PosCategory.IAdj, null),
            "形状詞" => (PosCategory.NaAdj, null),
            "副詞" => (PosCategory.Adverb, null),
            _ => (PosCategory.Other, null),
        };
    }

    internal static VerbClass? VerbClassOf(string cType)
    {
        if (cType.StartsWith("五段", StringComparison.Ordinal)) return VerbClass.Godan;
        if (cType.StartsWith("上一段", StringComparison.Ordinal) || cType.StartsWith("下一段", StringComparison.Ordinal)) return VerbClass.Ichidan;
        if (cType.StartsWith("サ行変格", StringComparison.Ordinal)) return VerbClass.Suru;
        if (cType.StartsWith("カ行変格", StringComparison.Ordinal)) return VerbClass.Kuru;
        return null;
    }

    private static Chunk Content(string text, List<Unit> members, bool suru)
    {
        var content = members[0];
        var start = content.Start;
        var end = members[^1].End;
        var allMorphs = members.SelectMany(m => m.Morphs).ToList();

        string lemma;
        string? reading;
        PosCategory pos;
        VerbClass? verbClass;
        Morph head;
        if (content.Merged)
        {
            head = content.Head.Pos1 == "接尾辞" ? content.First : content.Head;
            lemma = content.MergedLemma!;
            reading = content.MergedReading;
            (pos, verbClass) = content.Morphs.All(m => m.Is("動詞")) ? Classify(content.Head)
                : content.Head.Is("形状詞") ? (PosCategory.NaAdj, (VerbClass?)null)
                : (PosCategory.Noun, null);
        }
        else
        {
            head = content.First;
            lemma = head.BaseForm;
            reading = head.BaseReading;
            (pos, verbClass) = Classify(head);
        }
        // A compound's suru-ness is not its first part's (観光案内所 is not a する noun).
        var nounSuru = !content.Merged && pos == PosCategory.Noun && head.Pos3.Contains("サ変", StringComparison.Ordinal);
        var proper = content.Morphs.Any(m => m.Pos2 == "固有名詞");

        List<Chunk>? parts = null;
        if (content.Merged)
        {
            // Short units covering the whole chunk; trailing auxiliaries stay with the last part.
            parts = [];
            var morphs = content.Morphs;
            for (var k = 0; k < morphs.Count; k++)
            {
                var m = morphs[k];
                var isLast = k == morphs.Count - 1;
                var partEnd = isLast ? end : m.End;
                var tail = isLast ? allMorphs.Skip(morphs.Count).Prepend(m).ToList() : [m];
                var (ppos, pvc) = Classify(m);
                var clickable = !m.IsFunctional && !m.IsNumeral;
                parts.Add(new Chunk
                {
                    Text = text[m.Start..partEnd],
                    Start = m.Start,
                    End = partEnd,
                    Clickable = clickable,
                    Lemma = clickable ? m.BaseForm : null,
                    Reading = clickable ? m.BaseReading : null,
                    Pos = clickable ? ppos : null,
                    VerbClass = clickable ? pvc : null,
                    Suru = clickable && m.Pos3.Contains("サ変", StringComparison.Ordinal),
                    Proper = m.Pos2 == "固有名詞",
                    Ruby = RubyOf(tail),
                    Surface = m.Surface,
                });
            }
        }

        return new Chunk
        {
            Text = text[start..end],
            Start = start,
            End = end,
            Clickable = true,
            Lemma = lemma,
            Reading = reading,
            Pos = pos,
            VerbClass = verbClass,
            Suru = suru || nounSuru,
            Proper = proper,
            Ruby = RubyOf(allMorphs),
            Parts = parts,
            JmdictId = content.JmdictId,
            Surface = content.Merged ? string.Concat(content.Morphs.Select(m => m.Surface)) : head.Surface,
        };
    }
}
