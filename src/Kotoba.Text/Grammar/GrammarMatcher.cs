using Kotoba.Core;

namespace Kotoba.Text.Grammar;

/// <summary>
/// Finds grammar points in a sentence's short units. Patterns are indexed by the lemma of their
/// first element; a match that lies entirely inside a longer match is dropped (「〜ていた」 does not
/// also report 「〜て」). Thread-safe after construction.
/// </summary>
public sealed class GrammarMatcher
{
    private readonly Dictionary<string, List<GrammarPattern>> _byLemma = new(StringComparer.Ordinal);
    private readonly List<GrammarPattern> _unindexed = [];

    public GrammarMatcher(IEnumerable<GrammarPattern> patterns)
    {
        foreach (var p in patterns)
        {
            if (p.Display == GrammarDisplay.Off || p.Rule.Segments.Count == 0) continue;
            var first = p.Rule.Segments[0].Elements.FirstOrDefault();
            if (first is { Optional: false, Lemma.Count: > 0 })
                foreach (var l in first.Lemma)
                    (_byLemma.TryGetValue(l, out var list) ? list : _byLemma[l] = []).Add(p);
            else
                _unindexed.Add(p);
        }
        Count = _byLemma.Values.SelectMany(x => x).Concat(_unindexed).Select(p => p.GrammarId).Distinct().Count();
    }

    public static GrammarMatcher Empty { get; } = new([]);

    /// <summary>Number of grammar points the matcher can detect.</summary>
    public int Count { get; }

    public IReadOnlyList<GrammarMatch> Match(IReadOnlyList<Morpheme> sentence)
    {
        var morphs = sentence.Where(m => m.Pos1 != "空白").ToList();
        var found = new List<GrammarMatch>();
        for (var i = 0; i < morphs.Count; i++)
        {
            if (_byLemma.TryGetValue(morphs[i].Lemma, out var candidates))
                foreach (var p in candidates) TryAt(p, morphs, i, found);
            foreach (var p in _unindexed) TryAt(p, morphs, i, found);
        }
        return Resolve(found);
    }

    private static void TryAt(GrammarPattern p, List<Morpheme> morphs, int i, List<GrammarMatch> found)
    {
        if (p.Rule.Before is { } before && (i == 0 || !Matches(before, morphs[i - 1]))) return;
        if (p.Rule.AtStart && morphs.Take(i).Any(m => m.Pos1 != "補助記号")) return;
        var spans = new List<(int, int)>();
        if (MatchSegments(p.Rule, morphs, 0, i, exactStart: true, spans))
        {
            var specificity = p.Rule.Segments.Sum(s => s.Elements.Count) * 2 + (p.Rule.Before is null ? 0 : 1) + (p.Rule.AtStart ? 1 : 0);
            found.Add(new GrammarMatch(p.GrammarId, p.Level, p.Display, spans.ToList(), specificity));
        }
    }

    /// <summary>Matches segments[k..] starting at morph <paramref name="from"/> (exactly there for the first segment, else within MaxGap).</summary>
    private static bool MatchSegments(GrammarRule rule, List<Morpheme> morphs, int k, int from, bool exactStart, List<(int, int)> spans)
    {
        if (k == rule.Segments.Count) return true;
        var lastStart = exactStart ? from : Math.Min(morphs.Count - 1, from + (rule.Segments[k].MaxGapBefore ?? rule.MaxGap));
        for (var s = from; s <= lastStart; s++)
        {
            foreach (var end in SegmentEnds(rule.Segments[k].Elements, morphs, 0, s, s))
            {
                spans.Add((morphs[s].Start, morphs[end - 1].End));
                if (MatchSegments(rule, morphs, k + 1, end, exactStart: false, spans)) return true;
                spans.RemoveAt(spans.Count - 1);
            }
        }
        return false;
    }

    /// <summary>Exclusive end indices at which elements[e..] can finish when matched from morph j (segment began at <paramref name="segStart"/>).</summary>
    private static IEnumerable<int> SegmentEnds(IReadOnlyList<GrammarElement> elements, List<Morpheme> morphs, int e, int j, int segStart)
    {
        if (e == elements.Count)
        {
            if (j > segStart) yield return j; // a segment must cover at least one unit
            yield break;
        }
        var el = elements[e];
        if (j < morphs.Count && Matches(el, morphs[j]))
            foreach (var end in SegmentEnds(elements, morphs, e + 1, j + 1, segStart)) yield return end;
        if (el.Optional)
            foreach (var end in SegmentEnds(elements, morphs, e + 1, j, segStart)) yield return end;
    }

    public static bool Matches(GrammarElement e, Morpheme m)
    {
        if (e.Lemma is { Count: > 0 } lemmas && !lemmas.Contains(m.Lemma)) return false;
        if (e.Surface is { Count: > 0 } surfaces && !surfaces.Contains(m.Surface) && !surfaces.Contains(KanaUtil.ToHiragana(m.Surface))) return false;
        if (e.Pos is { Count: > 0 } pos && !pos.Contains(m.Pos1)) return false;
        if (e.CForm is { Count: > 0 } forms && !forms.Any(f => m.CForm.StartsWith(f, StringComparison.Ordinal))) return false;
        if (e.Ends is { Count: > 0 } ends && !ends.Any(x => EndsWith(m, x))) return false;
        return true;
    }

    private static bool EndsWith(Morpheme m, string suffix)
    {
        var h = KanaUtil.ToHiragana(suffix);
        return m.Surface.EndsWith(suffix, StringComparison.Ordinal) || m.Base.EndsWith(suffix, StringComparison.Ordinal)
            || m.Reading.EndsWith(h, StringComparison.Ordinal) || m.BaseReading.EndsWith(h, StringComparison.Ordinal);
    }

    /// <summary>
    /// Drops repeats, matches nested inside a longer match, and all but one match on exactly the same
    /// spans (the most specific rule, then the easiest level). Hidden matches absorb but are not returned.
    /// </summary>
    private static List<GrammarMatch> Resolve(List<GrammarMatch> found)
    {
        var ordered = found.OrderByDescending(m => m.Covered).ThenByDescending(m => m.Spans.Count)
            .ThenByDescending(m => m.Specificity).ThenByDescending(m => m.Level).ThenBy(m => m.Start).ToList();
        var kept = new List<GrammarMatch>();
        foreach (var m in ordered)
        {
            if (kept.Any(k => k.GrammarId == m.GrammarId && Overlaps(k, m))) continue;
            if (kept.Any(k => k.Covered > m.Covered && Inside(m, k))) continue;
            if (kept.Any(k => k.Spans.SequenceEqual(m.Spans))) continue;
            kept.Add(m);
        }
        return kept.Where(m => m.Display != GrammarDisplay.Hidden).OrderBy(m => m.Start).ThenBy(m => m.End).ToList();
    }

    private static bool Overlaps(GrammarMatch a, GrammarMatch b) => a.Start < b.End && b.Start < a.End;

    /// <summary>Every span of <paramref name="inner"/> lies within some span of <paramref name="outer"/>.</summary>
    private static bool Inside(GrammarMatch inner, GrammarMatch outer) =>
        inner.Spans.All(s => outer.Spans.Any(o => s.Start >= o.Start && s.End <= o.End));
}
