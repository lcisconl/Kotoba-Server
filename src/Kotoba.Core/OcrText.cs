using System.Text;
using Kotoba.Core.Contracts;

namespace Kotoba.Core;

/// <summary>
/// The reader text of an OCR result. Lines (already in reading order) are joined into
/// paragraphs: a line that wraps on to the next column / row continues without a separator, so
/// a word cut by the wrap (広|げ, てい|る) stays one word and a sentence stays one sentence. A
/// line break is kept only at a paragraph or block boundary.
/// <para>
/// Lines that follow each other are grouped into blocks: same orientation, similar size,
/// next column (vertical) / row (horizontal) at a normal line pitch, overlapping along the
/// reading axis. Within a block, measured in the block's own frame (so slightly rotated photos
/// work) and in units of its character size, the boundary between two lines is a wrap only when
/// both are set in the same size, the first one reaches the block's far edge (and another line
/// nearby confirms where that edge is), is long enough to be wrapped text, and the second starts
/// at the block's near edge. An indented start, a short previous line, a wider gap than the
/// block's line pitch, a list marker or a different block all start a new paragraph. Manga
/// results are one line per text block (bubble) and stay separate.
/// </para>
/// <para>
/// On a vertical page set in tiers (段組), read tier by tier, each tier is a block of its own; a
/// paragraph runs on from the last column of a tier to the first column of the tier below under the
/// same conditions as a wrap inside a block (<see cref="ContinuesInNextTier"/>).
/// </para>
/// <para>
/// A wrong wrap glues two items into one "sentence" (it reaches the sentence panel, the tokens and
/// the translation), while a wrong break only splits a paragraph, so weak evidence keeps the break.
/// Known limits, which still wrap: lists of items of equal width (cut-off headlines ending "…",
/// table cells) and poems of equal-length lines look exactly like wrapped text.
/// </para>
/// </summary>
public static class OcrText
{
    // Thresholds in units of the block's character size (em) unless noted.
    /// <summary>A line starting this much after the block's near edge is indented (a paragraph start).</summary>
    private const double IndentEm = 0.7;
    /// <summary>A line ending this much before the block's far edge ends its paragraph. Text that is
    /// not justified ends a full line up to about one character short (line-breaking rules push a
    /// character to the next line), plus half a cell when the last character is 。、」.</summary>
    private const double ShortEm = 1.5;
    /// <summary>The same for a line ending a sentence (。！？, maybe followed by 」』）): that mark inks only
    /// part of its cell, so a full line ends up to about half a cell short, and a line one cell
    /// shorter than its neighbours (which may end in such a mark too) is a paragraph of its own.
    /// A break here never splits a sentence: the sentence ends anyway. When the recogniser drops
    /// the mark (common at the end of a vertical column today) the same box is judged by
    /// <see cref="ShortEm"/>, which only leans towards a wrap.</summary>
    private const double ShortEmAfterSentence = 0.8;
    /// <summary>Shorter lines are never treated as wrapped: list and menu items, manga columns.</summary>
    private const double MinWrapEm = 8;
    /// <summary>Line pitch over line thickness above which the next line belongs to another block (text set
    /// with a line height up to about 2 stays below; list rows of UI screenshots are usually above).</summary>
    private const double MaxPitch = 2.4;
    /// <summary>Pitch over the block's usual pitch above which there is a gap between paragraphs.</summary>
    private const double GapPitch = 1.35;
    /// <summary>Thicker over thinner line above which two lines belong to different blocks (other font size).</summary>
    private const double MaxSizeRatio = 1.6;
    /// <summary>Lines on either side of a boundary that define the block's local edges (perspective bends them).</summary>
    private const int EdgeWindow = 3;
    /// <summary>Thicker over thinner line, and longer over shorter character advance, above which two
    /// lines of a block are not one paragraph: a title and its subtitle, a headline and its smaller
    /// source line, ruby boxed on its own beside its column.</summary>
    private const double WrapSizeRatio = 1.2;
    /// <summary>A line counts as reaching the far edge only when another line nearby ends within this
    /// of it: otherwise it is merely the longest of a ragged run (one sentence per line, list items,
    /// a poem), which proves nothing. A full line ending 。 may stop half a cell short of one that
    /// does not; a full line pushed short by line-breaking rules stops about one cell short (the
    /// same allowance as <see cref="ShortEm"/>).</summary>
    private const double ConfirmEm = ShortEm;
    /// <summary>The same when the line itself ends a sentence: its 。 already stops half a cell short,
    /// and another full line ends level with it or later, while a line one cell shorter is not full.</summary>
    private const double ConfirmEmAfterSentence = 0.5;
    /// <summary>An opening 「『（ inks only the far part of its cell (about 0.35–0.5 em in), so a line
    /// starting with one has its box start that much after the line's real start.</summary>
    private const double BracketInkEm = 0.4;

    /// <summary>
    /// The text of an OCR result and every non-empty line with its offsets in it (trimmed line
    /// text, located character boxes kept only when they still match the text one to one).
    /// <paramref name="manga"/>: manga-ocr results, one line per bubble, always separated.
    /// </summary>
    public static (string Text, List<OcrLine> Lines) Join(OcrResult ocr, bool manga = false)
    {
        var kept = new List<OcrResultLine>();
        foreach (var l in ocr.Lines)
        {
            var text = l.Text.Trim();
            if (text.Length > 0) kept.Add(l with { Text = text, Chars = l.Chars?.Count == text.Length ? l.Chars : null });
        }
        var separators = Separators(kept, manga);
        var sb = new StringBuilder();
        var lines = new List<OcrLine>(kept.Count);
        for (var i = 0; i < kept.Count; i++)
        {
            sb.Append(separators[i]);
            var start = sb.Length;
            sb.Append(kept[i].Text);
            lines.Add(new OcrLine(kept[i].Box, kept[i].Text, start, sb.Length, kept[i].Vertical, kept[i].Chars));
        }
        return (sb.ToString(), lines);
    }

    /// <summary>
    /// The separator to put before each line (lines with trimmed, non-empty text, in reading
    /// order): "" for a wrapped line, " " for a wrap between Latin words, "\n" for a new
    /// paragraph or block. The first entry is "".
    /// </summary>
    public static string[] Separators(IReadOnlyList<OcrResultLine> lines, bool manga = false)
    {
        var sep = new string[lines.Count];
        if (lines.Count == 0) return sep;
        sep[0] = "";
        for (var i = 1; i < lines.Count; i++) sep[i] = "\n";
        if (manga || lines.Count < 2) return sep;

        var items = lines.Select(Shape).ToList();
        // The direction of most lines; used where neither line of a pair has one of its own
        // (single characters, square boxes). Ties go to vertical, like Geometry.ReadingOrder.
        int vertical = items.Count(x => x.Dir == Dir.Vertical), horizontal = items.Count(x => x.Dir == Dir.Horizontal);
        var pageDir = vertical > 0 && vertical >= horizontal ? Dir.Vertical : Dir.Horizontal;

        // Blocks: runs of consecutive lines that continue each other's layout.
        var blocks = new List<List<int>> { new() { 0 } };
        for (var i = 1; i < items.Count; i++)
        {
            if (SameBlock(items[i - 1], items[i], pageDir)) blocks[^1].Add(i);
            else blocks.Add([i]);
        }
        foreach (var block in blocks.Where(b => b.Count > 1))
        {
            var wraps = Wraps(block.Select(i => items[i]).ToList(), pageDir);
            for (var k = 1; k < block.Count; k++)
                if (wraps[k]) sep[block[k]] = WrapSeparator(lines[block[k - 1]].Text, lines[block[k]].Text);
        }
        // On a page set in tiers (段組; Geometry.ReadingOrder reads it tier by tier) a paragraph runs on
        // from the last column of one tier to the first column of the tier below.
        for (var b = 1; b < blocks.Count; b++)
        {
            if (ContinuesInNextTier(blocks[b - 1].Select(i => items[i]).ToList(), blocks[b].Select(i => items[i]).ToList()))
                sep[blocks[b][0]] = WrapSeparator(lines[blocks[b - 1][^1]].Text, lines[blocks[b][0]].Text);
        }
        return sep;
    }

    // ---- geometry ---------------------------------------------------------------------------

    private enum Dir { Neutral, Vertical, Horizontal }

    /// <summary>A line's quad and orientation; Axis = unit reading direction (down for vertical,
    /// right for horizontal), null for single characters / square boxes that fit either way;
    /// Length / Thickness = the quad's own extent along / across its axis.</summary>
    private sealed record Item(double[][] Quad, Dir Dir, (double X, double Y)? Axis, double Length, double Thickness, string Text);

    private static Item Shape(OcrResultLine l)
    {
        var q = l.Box.Length == 4 && l.Box.All(p => p.Length >= 2) ? l.Box : BoundsQuad(l.Box);
        // Clockwise from the top-left: p0→p1 and p3→p2 run along the top and bottom edges, p0→p3 and p1→p2 down the sides.
        var h = ((q[1][0] - q[0][0] + q[2][0] - q[3][0]) / 2, (q[1][1] - q[0][1] + q[2][1] - q[3][1]) / 2);
        var v = ((q[3][0] - q[0][0] + q[2][0] - q[1][0]) / 2, (q[3][1] - q[0][1] + q[2][1] - q[1][1]) / 2);
        var lenH = Math.Sqrt(h.Item1 * h.Item1 + h.Item2 * h.Item2);
        var lenV = Math.Sqrt(v.Item1 * v.Item1 + v.Item2 * v.Item2);
        var chars = l.Text.EnumerateRunes().Count();
        if (chars >= 2 && l.Vertical && lenV > 0) return new Item(q, Dir.Vertical, Unit(v.Item1, v.Item2, down: true), lenV, lenH, l.Text);
        if (chars >= 2 && !l.Vertical && lenH >= 1.3 * lenV && lenH > 0) return new Item(q, Dir.Horizontal, Unit(h.Item1, h.Item2, down: false), lenH, lenV, l.Text);
        return new Item(q, Dir.Neutral, null, Math.Max(lenH, lenV), Math.Min(lenH, lenV), l.Text);
    }

    private static double[][] BoundsQuad(double[][] pts)
    {
        var valid = pts.Where(p => p.Length >= 2).ToList();
        if (valid.Count == 0) return [[0, 0], [0, 0], [0, 0], [0, 0]];
        double x0 = valid.Min(p => p[0]), y0 = valid.Min(p => p[1]), x1 = valid.Max(p => p[0]), y1 = valid.Max(p => p[1]);
        return [[x0, y0], [x1, y0], [x1, y1], [x0, y1]];
    }

    /// <summary>Unit vector pointing down (vertical reading) or right (horizontal reading).</summary>
    private static (double X, double Y) Unit(double x, double y, bool down)
    {
        var len = Math.Sqrt(x * x + y * y);
        (x, y) = (x / len, y / len);
        return (down ? y : x) < 0 ? (-x, -y) : (x, y);
    }

    /// <summary>Reading axis u of lines laid out in direction <paramref name="dir"/>: the mean of their
    /// axes weighted by length (the detector tilts a two-character box by several degrees, which
    /// would make a long line next to it look thick across a frame turned that far).</summary>
    private static (double X, double Y) Frame(IEnumerable<Item> items, Dir dir)
    {
        double sx = 0, sy = 0;
        foreach (var it in items)
            if (it.Axis is { } a && it.Dir == dir) { sx += a.X * it.Length; sy += a.Y * it.Length; }
        var len = Math.Sqrt(sx * sx + sy * sy);
        return len > 1e-9 ? (sx / len, sy / len) : dir == Dir.Vertical ? (0, 1) : (1, 0);
    }

    /// <summary>Extents along the reading axis u and across it (w = u turned a quarter, pointing to the next column / row).</summary>
    private readonly record struct Span(double Start, double End, double Cross0, double Cross1)
    {
        public double Length => End - Start;
        public double Thickness => Cross1 - Cross0;
        public double Cross => (Cross0 + Cross1) / 2;
    }

    private static Span Project(Item it, (double X, double Y) u)
    {
        // For vertical text u ≈ (0, 1) and w ≈ (−1, 0): columns advance to the left. For
        // horizontal text u ≈ (1, 0) and w ≈ (0, 1): rows advance downwards.
        var w = (X: -u.Y, Y: u.X);
        double s0 = double.MaxValue, s1 = double.MinValue, c0 = double.MaxValue, c1 = double.MinValue;
        foreach (var p in it.Quad)
        {
            var s = p[0] * u.X + p[1] * u.Y;
            var c = p[0] * w.X + p[1] * w.Y;
            s0 = Math.Min(s0, s); s1 = Math.Max(s1, s);
            c0 = Math.Min(c0, c); c1 = Math.Max(c1, c);
        }
        return new Span(s0, s1, c0, c1);
    }

    private static Dir PairDir(Item a, Item b, Dir pageDir) =>
        a.Dir != Dir.Neutral ? a.Dir : b.Dir != Dir.Neutral ? b.Dir : pageDir;

    /// <summary>Whether <paramref name="b"/> continues the layout of <paramref name="a"/> (the line before it).</summary>
    private static bool SameBlock(Item a, Item b, Dir pageDir)
    {
        if (a.Dir != Dir.Neutral && b.Dir != Dir.Neutral && a.Dir != b.Dir) return false;
        var dir = PairDir(a, b, pageDir);
        var u = Frame([a, b], dir);
        var pa = Project(a, u);
        var pb = Project(b, u);
        var ta = pa.Thickness;
        var tb = pb.Thickness;
        if (ta <= 0 || tb <= 0 || Math.Max(ta, tb) > MaxSizeRatio * Math.Min(ta, tb)) return false;
        var t = (ta + tb) / 2;
        var pitch = pb.Cross - pa.Cross;
        if (pitch < 0.5 * t || pitch > MaxPitch * t) return false;
        var overlap = Math.Min(pa.End, pb.End) - Math.Max(pa.Start, pb.Start);
        return overlap > -0.5 * t;
    }

    /// <summary>For each line of a block (index ≥ 1): whether it continues the line before it.</summary>
    private static bool[] Wraps(List<Item> block, Dir pageDir)
    {
        var n = block.Count;
        var dir = block.FirstOrDefault(x => x.Dir != Dir.Neutral)?.Dir ?? pageDir;
        var u = Frame(block, dir);
        var spans = block.Select(x => Project(x, u)).ToArray();
        var em = CharSize(block);
        // Where each line's text starts: the box of a line opening with 「『（ starts inside that cell.
        var starts = spans.Select((s, k) => s.Start - (OpensWithBracket(block[k].Text) ? BracketInkEm * em : 0)).ToArray();
        var sameSize = new bool[n];
        for (var k = 1; k < n; k++) sameSize[k] = SameSize(block, spans, k - 1, k);
        // The usual pitch between lines of one size (ruby boxed beside its column would halve it).
        var pitches = Enumerable.Range(1, n - 1).Where(k => sameSize[k]).Select(k => spans[k].Cross - spans[k - 1].Cross).OrderBy(x => x).ToList();
        var usualPitch = pitches.Count >= 2 ? pitches[(pitches.Count - 1) / 2] : double.PositiveInfinity;

        var wraps = new bool[n];
        for (var k = 1; k < n; k++)
        {
            var prev = spans[k - 1];
            var cur = spans[k];
            int from = Math.Max(0, k - 1 - EdgeWindow), to = Math.Min(n - 1, k + EdgeWindow);
            double near = double.MaxValue, far = double.MinValue;
            for (var j = from; j <= to; j++) { near = Math.Min(near, starts[j]); far = Math.Max(far, spans[j].End); }

            var sentence = EndsSentence(block[k - 1].Text);
            var indented = starts[k] - near > IndentEm * em;
            var endsShort = far - prev.End > (sentence ? ShortEmAfterSentence : ShortEm) * em;
            var tooShort = prev.Length < MinWrapEm * em;
            var gap = cur.Cross - prev.Cross > GapPitch * usualPitch;
            // The far edge prev reaches must be confirmed by another line nearby. A line that does not
            // end a sentence still wraps without that when there is no other line to compare with (a
            // two-line block: a game text box), or when the next line ends one: the last line of a
            // paragraph (list items and headlines rarely end in 。, and on a page of short paragraphs
            // no column may reach the far edge at all).
            var confirmed = false;
            var others = 0;
            for (var j = from; j <= to; j++)
            {
                if (j == k - 1) continue;
                others++;
                if (spans[j].End >= prev.End - (sentence ? ConfirmEmAfterSentence : ConfirmEm) * em) confirmed = true;
            }
            if (!sentence && (others < 2 || EndsSentence(block[k].Text))) confirmed = true;
            wraps[k] = sameSize[k] && confirmed && !indented && !endsShort && !tooShort && !gap
                && !TextStartsParagraph(block[k - 1].Text, block[k].Text);
        }
        return wraps;
    }

    /// <summary>
    /// Whether vertical block <paramref name="b"/> is the next tier of block <paramref name="a"/> and
    /// the paragraph at the end of a runs on into b. b lies wholly below a (across the gutter), starts
    /// again on the side of a's first column and shares a's width; both are set in the same size. As
    /// for a wrap inside a block (<see cref="Wraps"/>), a's last column must be wrapped text reaching
    /// a's far edge, confirmed by another column before it, and b's first column must start at b's
    /// near edge. When b is a single column it has no edge to compare with, so only a sentence cut by
    /// the gutter runs on.
    /// </summary>
    private static bool ContinuesInNextTier(List<Item> a, List<Item> b)
    {
        if (a.Count < 2 || a[^1].Dir != Dir.Vertical || b[0].Dir != Dir.Vertical) return false;
        var u = Frame(a.Concat(b), Dir.Vertical);
        var sa = a.Select(x => Project(x, u)).ToArray();
        var sb = b.Select(x => Project(x, u)).ToArray();
        double em = CharSize(a), emB = CharSize(b);
        if (em <= 0 || emB <= 0 || Math.Max(em, emB) > WrapSizeRatio * Math.Min(em, emB)) return false;
        var last = sa[^1];
        var first = sb[0];
        if (last.Length >= 4 * last.Thickness && first.Length >= 4 * first.Thickness
            && Math.Max(last.Thickness, first.Thickness) > WrapSizeRatio * Math.Min(last.Thickness, first.Thickness)) return false;

        // Placement: below a, back on the first-column side, sharing a's width.
        if (sb.Min(s => s.Start) < sa.Max(s => s.End) - 0.5 * em) return false;
        if (first.Cross > last.Cross - 0.5 * em) return false;
        double a0 = sa.Min(s => s.Cross0), a1 = sa.Max(s => s.Cross1), b0 = sb.Min(s => s.Cross0), b1 = sb.Max(s => s.Cross1);
        if (Math.Min(a1, b1) - Math.Max(a0, b0) < 0.5 * Math.Min(a1 - a0, b1 - b0)) return false;

        // a's last column is wrapped text that reaches a's far edge, and another column confirms the edge.
        var prev = a[^1].Text;
        var cur = b[0].Text;
        var sentence = EndsSentence(prev);
        int n = a.Count, from = Math.Max(0, n - 1 - EdgeWindow);
        var far = double.MinValue;
        for (var j = from; j < n; j++) far = Math.Max(far, sa[j].End);
        if (far - last.End > (sentence ? ShortEmAfterSentence : ShortEm) * em || last.Length < MinWrapEm * em) return false;
        var confirmed = !sentence && (n - 1 - from < 2 || EndsSentence(cur));
        for (var j = from; j < n - 1; j++)
            if (sa[j].End >= last.End - (sentence ? ConfirmEmAfterSentence : ConfirmEm) * em) confirmed = true;
        if (!confirmed) return false;

        // b's first column starts at b's near edge.
        if (b.Count < 2 && sentence) return false;
        double Start(int j) => sb[j].Start - (OpensWithBracket(b[j].Text) ? BracketInkEm * em : 0);
        var near = double.MaxValue;
        for (var j = 0; j < Math.Min(b.Count, EdgeWindow + 1); j++) near = Math.Min(near, Start(j));
        return Start(0) - near <= IndentEm * em && !TextStartsParagraph(prev, cur);
    }

    /// <summary>
    /// The block's character size: the median line thickness, or the median advance per character
    /// when smaller. Detector boxes are padded and photos blur, so the thickness of horizontal
    /// lines overstates the size; the advance overstates it when the recogniser dropped
    /// characters (common for punctuation in vertical text), so the smaller one is taken.
    /// </summary>
    private static double CharSize(List<Item> block)
    {
        var thick = new List<double>();
        var advance = new List<double>();
        for (var i = 0; i < block.Count; i++)
        {
            if (block[i].Dir != Dir.Neutral || block.All(x => x.Dir == Dir.Neutral)) thick.Add(block[i].Thickness);
            var width = Width(block[i].Text);
            if (width >= 4 && block[i].Dir != Dir.Neutral) advance.Add(block[i].Length / width);
        }
        var size = Median(thick);
        return advance.Count > 0 ? Math.Min(size, Median(advance)) : size;
    }

    /// <summary>Lines a and b of a block are set in about the same size: the advance per character when
    /// both hold enough characters to measure it, and the thickness when both are long. The thickness
    /// of a short box (under four times as long as thick: the last line of a paragraph) tells
    /// nothing: the detector pads short boxes more, up to 1.3 times the full lines next to them.</summary>
    private static bool SameSize(List<Item> block, Span[] spans, int a, int b)
    {
        static bool Close(double x, double y) => x > 0 && y > 0 && Math.Max(x, y) <= WrapSizeRatio * Math.Min(x, y);
        static bool Long(Span s) => s.Length >= 4 * s.Thickness;
        if (Long(spans[a]) && Long(spans[b]) && !Close(spans[a].Thickness, spans[b].Thickness)) return false;
        double wa = Width(block[a].Text), wb = Width(block[b].Text);
        return wa < 4 || wb < 4 || block[a].Dir == Dir.Neutral || block[b].Dir == Dir.Neutral
            || Close(spans[a].Length / wa, spans[b].Length / wb);
    }

    private static double Width(string text) => text.EnumerateRunes().Sum(r => IsHalfWidth(r) ? 0.5 : 1.0);

    private static bool OpensWithBracket(string text) => text[0] is '「' or '『' or '（' or '(' or '【' or '〈' or '《' or '〔' or '“';

    private static double Median(List<double> xs)
    {
        if (xs.Count == 0) return 0;
        xs.Sort();
        return xs.Count % 2 == 1 ? xs[xs.Count / 2] : (xs[xs.Count / 2 - 1] + xs[xs.Count / 2]) / 2;
    }

    private static bool IsHalfWidth(Rune r) => r.Value < 0x1100 || r.Value is >= 0xFF61 and <= 0xFFDC;

    // ---- text cues ---------------------------------------------------------------------------

    /// <summary>
    /// List markers (・ may not start a wrapped line, so a line starting with it is an item),
    /// item numbers (1. / 1) / (1) / ①) and a quotation opening right after a sentence end
    /// (dialogue starts its own paragraph).
    /// </summary>
    private static bool TextStartsParagraph(string prev, string cur)
    {
        var c = cur[0];
        if (c is '・' or '●' or '○' or '■' or '□' or '◆' or '◇' or '•' or '※' or '★' or '☆' or '▶' or '►' or '◎' or '▪') return true;
        if (c is >= '①' and <= '⑳') return true; // ① .. ⑳
        var i = c is '(' or '（' ? 1 : 0;
        var digits = 0;
        while (i + digits < cur.Length && IsDigit(cur[i + digits])) digits++;
        var after = i + digits;
        // "3.5" or "1)2" are numbers in running text, not item numbers.
        if (digits is > 0 and <= 2 && after + 1 < cur.Length && !IsDigit(cur[after + 1])
            && (i == 0 ? cur[after] is '.' or '．' or ')' or '）' : cur[after] is ')' or '）')) return true;
        return c is '「' or '『' && prev[^1] is '。' or '！' or '？' or '!' or '?' or '」' or '』';
    }

    private static bool IsDigit(char c) => char.IsAsciiDigit(c) || c is >= '０' and <= '９';

    /// <summary>Ends with 。！？ (maybe followed by closing brackets).</summary>
    private static bool EndsSentence(string text)
    {
        var i = text.Length - 1;
        while (i > 0 && text[i] is '」' or '』' or '）' or ')' or '】' or '"' or '”') i--;
        return text[i] is '。' or '．' or '！' or '？' or '!' or '?';
    }

    /// <summary>"" between Japanese text; a space when the wrap falls between two Latin words.</summary>
    private static string WrapSeparator(string prev, string cur)
    {
        var a = prev[^1];
        var b = cur[0];
        if (a == '-' && char.IsAsciiLetterLower(b)) return "";
        return (IsLatin(a) || a is ',' or '.' or ';' or ':' or '!' or '?' or ')') && (IsLatin(b) || b == '(') ? " " : "";
    }

    private static bool IsLatin(char c) => c < 0x250 && char.IsLetterOrDigit(c);
}
