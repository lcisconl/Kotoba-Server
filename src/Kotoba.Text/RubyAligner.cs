using System.Text;
using System.Text.RegularExpressions;
using Kotoba.Core.Contracts;

namespace Kotoba.Text;

/// <summary>
/// Aligns a written form with its hiragana reading: kana runs anchor the match and kanji runs get
/// the reading in between, e.g. 取り扱い/とりあつかい → 取[と] り 扱[あつか] い. When the reading
/// cannot be aligned (ateji, irregular forms) the whole word gets one ruby.
/// </summary>
public static class RubyAligner
{
    public static List<RubySegment> Align(string text, string? reading)
    {
        if (string.IsNullOrEmpty(text)) return [];
        if (string.IsNullOrEmpty(reading) || !KanaUtil.HasKanji(text)) return [new RubySegment(text)];
        var hira = KanaUtil.ToHiragana(reading);

        // Split into runs of "needs reading" (kanji, digits, latin…) and kana.
        var runs = new List<(string Text, bool Kana)>();
        var sb = new StringBuilder();
        bool? kana = null;
        foreach (var c in text)
        {
            var isKana = KanaUtil.IsKana(c) || c == 'ー';
            if (kana is not null && isKana != kana && sb.Length > 0)
            {
                runs.Add((sb.ToString(), kana.Value));
                sb.Clear();
            }
            kana = isKana;
            sb.Append(c);
        }
        if (sb.Length > 0) runs.Add((sb.ToString(), kana!.Value));

        var pattern = new StringBuilder("^");
        foreach (var (t, isKana) in runs)
            pattern.Append(isKana ? Regex.Escape(KanaUtil.ToHiragana(t)) : "(.+?)");
        pattern.Append('$');
        var m = Regex.Match(hira, pattern.ToString(), RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        if (!m.Success) return [new RubySegment(text, hira)];

        var result = new List<RubySegment>();
        var g = 1;
        foreach (var (t, isKana) in runs)
        {
            if (isKana) result.Add(new RubySegment(t));
            else
            {
                var r = m.Groups[g++].Value;
                // A run of digits/latin whose reading equals itself needs no ruby.
                result.Add(KanaUtil.HasKanji(t) ? new RubySegment(t, r) : new RubySegment(t));
            }
        }
        return Merge(result);
    }

    /// <summary>Concatenates adjacent segments without readings.</summary>
    public static List<RubySegment> Merge(IEnumerable<RubySegment> segments)
    {
        var outp = new List<RubySegment>();
        foreach (var s in segments)
        {
            if (s.T.Length == 0) continue;
            if (s.R is null && outp.Count > 0 && outp[^1].R is null) outp[^1] = new RubySegment(outp[^1].T + s.T);
            else outp.Add(s);
        }
        return outp;
    }
}
