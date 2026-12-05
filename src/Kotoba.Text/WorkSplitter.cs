using System.Text;
using System.Text.RegularExpressions;

namespace Kotoba.Text;

/// <summary>One readable piece of an imported work: <paramref name="Title"/> is the chapter title plus "(i/n)" when the chapter was cut.</summary>
public sealed record SplitPart(string Chapter, string Title, string Text);

/// <summary>
/// Splits a long text (a novel, a game script) into chapters at heading lines and every chapter into
/// parts of a readable size, so that no single source has to be analysed, downloaded or rendered whole.
/// <para>
/// Headings: Markdown "# …" lines, Japanese 「第N章」 / 「第三話」 / 序章 / 終章 / プロローグ / エピローグ / 幕間 /
/// 番外 lines (optionally followed by a subtitle), "Chapter N". Text before the first heading forms a
/// chapter named <c>fallbackChapter</c>.
/// </para>
/// <para>
/// Parts: a chapter of more than <see cref="MaxPartChars"/> characters is cut into about equal parts
/// near <see cref="TargetPartChars"/>, preferring paragraph breaks (blank lines), then line breaks,
/// then sentence ends inside an overlong line.
/// </para>
/// </summary>
public static partial class WorkSplitter
{
    public const int TargetPartChars = 4000;
    public const int MaxPartChars = 6000;
    private const int MaxHeadingLength = 60;

    [GeneratedRegex(@"^#{1,6}[ \t　]+(?<t>\S.*)$")]
    private static partial Regex MarkdownHeading();

    [GeneratedRegex(@"^[ \t　]*(?<t>(?:第[0-9０-９一二三四五六七八九十百千〇零]+(?:[.．・][0-9０-９]+)?[章話幕部節回編巻]|序章|終章|プロローグ|エピローグ|幕間|番外編?|Chapter[ \t]+\w+|CHAPTER[ \t]+\w+)(?:[ \t　:：・\-－—―「『(（].*)?)$")]
    private static partial Regex NamedHeading();

    /// <summary>The heading title when <paramref name="line"/> is a chapter heading, else null.</summary>
    public static string? Heading(string line)
    {
        if (line.Length == 0 || line.Length > MaxHeadingLength) return null;
        var m = MarkdownHeading().Match(line);
        if (!m.Success) m = NamedHeading().Match(line);
        return m.Success ? m.Groups["t"].Value.Trim() : null;
    }

    public static List<SplitPart> Split(string text, string fallbackChapter)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var chapters = new List<(string Title, List<string> Lines)>();
        List<string>? current = null;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (Heading(line) is { } heading)
            {
                current = [];
                chapters.Add((heading, current));
                continue;
            }
            if (current is null)
            {
                if (line.Trim().Length == 0) continue; // blank lines before any text
                current = [];
                chapters.Add((fallbackChapter, current));
            }
            current.Add(line.Trim().Length == 0 ? "" : line);
        }

        var parts = new List<SplitPart>();
        foreach (var (title, body) in chapters)
        {
            var pieces = Pieces(body);
            for (var i = 0; i < pieces.Count; i++)
                parts.Add(new SplitPart(title, pieces.Count == 1 ? title : $"{title} ({i + 1}/{pieces.Count})", pieces[i]));
        }
        return parts;
    }

    /// <summary>The chapter body cut into parts (see the class remarks).</summary>
    private static List<string> Pieces(List<string> body)
    {
        // Overlong lines become several lines first, cut after sentence ends.
        var lines = new List<string>();
        foreach (var l in body)
        {
            if (l.Length <= MaxPartChars) lines.Add(l);
            else lines.AddRange(CutLine(l));
        }
        var total = lines.Sum(l => l.Length);
        if (total == 0) return [];
        var count = (int)Math.Ceiling(total / (double)TargetPartChars);
        if (total <= MaxPartChars) count = 1;
        var ideal = total / (double)count;

        var pieces = new List<string>();
        var buf = new List<string>();
        var size = 0;
        void Flush()
        {
            var start = buf.FindIndex(l => l.Length > 0);
            var end = buf.FindLastIndex(l => l.Length > 0);
            if (start >= 0) pieces.Add(Join(buf.GetRange(start, end - start + 1)));
            buf.Clear();
            size = 0;
        }
        // untilBreak[i]: characters from line i to the next paragraph break (or the end).
        var untilBreak = new int[lines.Count + 1];
        for (var i = lines.Count - 1; i >= 0; i--) untilBreak[i] = lines[i].Length == 0 ? 0 : lines[i].Length + untilBreak[i + 1];
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var paragraphBreak = line.Length == 0;
            if (size >= ideal && (paragraphBreak || size + untilBreak[i] > MaxPartChars)) Flush(); // the next break is out of reach: cut at this line
            else if (size > 0 && size + line.Length > MaxPartChars) Flush();
            if (paragraphBreak && size == 0) continue;
            buf.Add(line);
            size += line.Length;
        }
        Flush();

        // A short tail joins the previous part when they fit together.
        if (pieces.Count >= 2 && pieces[^1].Length < ideal * 0.3 && pieces[^2].Length + pieces[^1].Length <= MaxPartChars)
        {
            pieces[^2] = pieces[^2] + "\n\n" + pieces[^1];
            pieces.RemoveAt(pieces.Count - 1);
        }
        return pieces;
    }

    /// <summary>Paragraphs separated by one blank line (runs of blank lines collapse).</summary>
    private static string Join(List<string> lines)
    {
        var sb = new StringBuilder();
        var blank = false;
        foreach (var l in lines)
        {
            if (l.Length == 0) { blank = true; continue; }
            if (sb.Length > 0) sb.Append(blank ? "\n\n" : "\n");
            sb.Append(l);
            blank = false;
        }
        return sb.ToString();
    }

    private static IEnumerable<string> CutLine(string line)
    {
        var start = 0;
        while (line.Length - start > MaxPartChars)
        {
            var window = line.AsSpan(start, MaxPartChars);
            var cut = window.LastIndexOfAny("。！？!?」』\n");
            var len = cut >= MaxPartChars / 2 ? cut + 1 : TargetPartChars;
            yield return line.Substring(start, len);
            start += len;
        }
        if (start < line.Length) yield return line[start..];
    }
}
