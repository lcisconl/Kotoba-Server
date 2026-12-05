using Kotoba.Core;

namespace Kotoba.Text;

/// <summary>In-memory JMdict headword set (kanji and kana forms) with (headword, reading) → id lookup.</summary>
public sealed class HeadwordIndex : IHeadwordIndex
{
    private readonly HashSet<string> _headwords = new(StringComparer.Ordinal);
    // headword → entries (id, hiragana kana forms)
    private readonly Dictionary<string, List<(int Id, string[] Kana)>> _entries = new(StringComparer.Ordinal);

    public int Count => _headwords.Count;

    public void Add(int jmdictId, IEnumerable<string> kanji, IEnumerable<string> kana)
    {
        var kanaForms = kana.Select(KanaUtil.ToHiragana).ToArray();
        foreach (var h in kanji.Concat(kanaForms).Distinct(StringComparer.Ordinal))
        {
            _headwords.Add(h);
            if (!_entries.TryGetValue(h, out var list)) _entries[h] = list = [];
            list.Add((jmdictId, kanaForms));
        }
    }

    public bool Contains(string headword) => _headwords.Contains(headword);

    public int? Lookup(string headword, string? reading)
    {
        if (!_entries.TryGetValue(headword, out var list)) return null;
        if (reading is not null)
        {
            var r = KanaUtil.ToHiragana(reading);
            foreach (var (id, kana) in list) if (Array.IndexOf(kana, r) >= 0) return id;
        }
        return list[0].Id;
    }
}

/// <summary>Accepts nothing; used when no dictionary is loaded (no long-unit merging).</summary>
public sealed class EmptyHeadwordIndex : IHeadwordIndex
{
    public static readonly EmptyHeadwordIndex Instance = new();
    public bool Contains(string headword) => false;
    public int? Lookup(string headword, string? reading) => null;
}
