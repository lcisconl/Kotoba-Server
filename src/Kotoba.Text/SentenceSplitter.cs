namespace Kotoba.Text;

/// <summary>Splits text into sentence spans (UTF-16 offsets), each at most <see cref="MaxLength"/> chars.</summary>
public static class SentenceSplitter
{
    public const int MaxLength = 1000;

    private static bool IsTerminal(char c) => c is '。' or '！' or '？' or '!' or '?' or '．' or '…' or '‼' or '⁉';
    private static bool IsClosing(char c) => c is '」' or '』' or '）' or ')' or '】' or '〉' or '》' or '"' or '\'' or '”' or '’' or '〕' or '］';

    public static List<(int Start, int End)> Split(string text)
    {
        var raw = new List<(int, int)>();
        var s = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '\n' or '\r')
            {
                raw.Add((s, i));
                s = i + 1;
            }
            else if (IsTerminal(c))
            {
                var e = i + 1;
                while (e < text.Length && (IsTerminal(text[e]) || IsClosing(text[e]))) e++;
                raw.Add((s, e));
                s = e;
                i = e - 1;
            }
        }
        raw.Add((s, text.Length));

        var result = new List<(int, int)>();
        foreach (var (a, b) in raw)
        {
            var start = a;
            var end = b;
            while (start < end && char.IsWhiteSpace(text[start])) start++;
            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            if (end <= start) continue;
            while (end - start > MaxLength)
            {
                var cut = FindCut(text, start, start + MaxLength);
                result.Add((start, cut));
                start = cut;
            }
            result.Add((start, end));
        }
        return result;
    }

    private static int FindCut(string text, int start, int limit)
    {
        for (var i = limit - 1; i > start + MaxLength / 2; i--)
        {
            if (text[i] is '、' or '，' or ',' or ' ' or '　') return i + 1;
        }
        return char.IsLowSurrogate(text[limit]) ? limit - 1 : limit;
    }
}
