using System.Text;

namespace Kotoba.Text;

/// <summary>Kana helpers (docs/backend-stack.md §2.8 "Kana").</summary>
public static class KanaUtil
{
    /// <summary>Katakana → hiragana (ァ..ヴ ↔ ぁ..ゔ, ヽヾ ↔ ゝゞ). ヵ ヶ ー ・ ヷ–ヺ are left alone.</summary>
    public static string ToHiragana(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c is >= 'ァ' and <= 'ヴ' && c != 'ヵ' && c != 'ヶ') sb.Append((char)(c - 0x60));
            else if (c == 'ヽ') sb.Append('ゝ');
            else if (c == 'ヾ') sb.Append('ゞ');
            else sb.Append(c);
        }
        return sb.ToString();
    }

    public static string ToKatakana(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c is >= 'ぁ' and <= 'ゔ') sb.Append((char)(c + 0x60));
            else if (c == 'ゝ') sb.Append('ヽ');
            else if (c == 'ゞ') sb.Append('ヾ');
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>NFKC first (half-width input), then hiragana.</summary>
    public static string NormalizeReading(string s) => ToHiragana(s.Normalize(NormalizationForm.FormKC));

    public static bool IsHiragana(char c) => c is >= 'ぁ' and <= 'ゟ';
    public static bool IsKatakana(char c) => c is >= '゠' and <= 'ヿ' or >= 'ㇰ' and <= 'ㇿ' or >= 'ｦ' and <= 'ﾟ';
    public static bool IsKana(char c) => IsHiragana(c) || IsKatakana(c);

    /// <summary>CJK ideographs (incl. extension A, compatibility) and the iteration mark 々 / 〆 / ヶ.</summary>
    public static bool IsKanjiLike(char c) =>
        c is >= '一' and <= '鿿' or >= '㐀' and <= '䶿' or >= '豈' and <= '﫿'
            or '々' or '〆' or 'ヶ' or 'ヵ' || char.IsSurrogate(c);

    public static bool HasKanji(string s)
    {
        foreach (var c in s) if (IsKanjiLike(c)) return true;
        return false;
    }

    public static bool IsAllKana(string s)
    {
        if (s.Length == 0) return false;
        foreach (var c in s) if (!IsKana(c) && c != 'ー') return false;
        return true;
    }

    /// <summary>Strips the UniDic lemma sub-classification suffix: "コンピューター-computer" → "コンピューター".</summary>
    public static string StripLemmaSuffix(string lemma)
    {
        var i = lemma.IndexOf('-', StringComparison.Ordinal);
        return i > 0 ? lemma[..i] : lemma;
    }
}
