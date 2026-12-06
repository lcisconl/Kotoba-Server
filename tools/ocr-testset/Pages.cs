using System.Diagnostics;
using System.Text;
using Kotoba.Core;
using OpenCvSharp;

/// <summary>
/// Book-like test pages rendered by a headless Chromium browser (Edge or Chrome), so vertical text
/// gets real typesetting: 「。」「、」 in the top-right of their cell, small kana offset, 「ー」 and
/// brackets turned for vertical writing, short last columns, paragraph indents. Every page has a
/// "photo" variant (slight rotation, perspective, uneven light, blur, JPEG). The text is original.
/// Scoring keeps punctuation: CER over all characters, recall of small kana, 「ー」 and
/// punctuation, and line-break errors of the joined text against the page's paragraphs.
/// </summary>
public static class Pages
{
    /// <param name="Group">Row the page is scored under; default "vertical" / "horizontal" (+ " photo").</param>
    public sealed record Page(string Name, string Path, IReadOnlyList<string> Paragraphs, bool Vertical, bool Photo, string? Group = null);

    /// <summary>Original sentences covering small kana, 「ー」, 。、「」『』！？…（）, ヴ.</summary>
    public static readonly string[] Corpus =
    [
        "「明日は早起きしなきゃ」と、弟はコーヒーを飲みながらつぶやいた。",
        "駅前のスーパーでショートケーキを三つ買って、友だちの家へ向かった。",
        "メールを読み終えると、私はノートに来週の予定を書きこんだ。",
        "「ちょっと待って！　その話、本当なの？」",
        "窓の外では、雪がしんしんと降り続いている。",
        "『夜の図書館』という本を、先週ようやく読み終えた。",
        "キャンプの準備は、もうすっかり整っていた。",
        "彼はシャツのボタンを一つずつ留めて、静かに部屋を出ていった。",
        "ジュースとチョコレートを持って、子どもたちは公園へ走っていった。",
        "雨はやみそうにない。……それでも、私は出かけることにした。",
        "先生は（少し困った顔で）「宿題は、来週まででいいよ」と言った。",
        "ヴァイオリンの音が、ホールいっぱいに響きわたった。",
    ];

    private static readonly string[] Fonts =
    [
        "Noto Serif JP", "BIZ UDMincho", "MS Mincho", "HG明朝E",
        "Noto Sans JP", "Yu Gothic", "Meiryo", "BIZ UDGothic",
    ];

    /// <summary>Held-out sentences (also original), for checking that a change generalises (--holdout).</summary>
    public static readonly string[] HoldoutCorpus =
    [
        "「もう少しだけ、ここにいてもいい？」と妹は小さな声で聞いた。",
        "古いラジオから、懐かしいメロディーが流れてきた。",
        "夏休みの宿題は、まだ半分しか終わっていない。",
        "コンビニでおにぎりとお茶を買ってから、バスに乗った。",
        "『星を数える夜』は、祖母がよく読んでくれた絵本だ。",
        "「大丈夫だよ。きっと、うまくいくから」",
        "パソコンの画面には、見たことのないエラーが表示されていた。",
        "庭のチューリップが、今年もきれいに咲いた。",
        "……どうして、あの時何も言えなかったのだろう。",
        "電車は（いつものように）五分ほど遅れて到着した。",
        "シェフは、フライパンを軽く振ってオムレツを仕上げた。",
        "机の上には、読みかけの小説とメモ帳が置いてあった。",
    ];

    private static readonly string[] HoldoutFonts = ["HG明朝B", "MS Gothic", "Yu Gothic", "BIZ UDMincho", "Noto Serif JP", "MS Mincho"];

    public static List<Page> Build(string outDir, bool render, bool holdout = false)
    {
        var Corpus = holdout ? HoldoutCorpus : Pages.Corpus;
        var Fonts = holdout ? HoldoutFonts : Pages.Fonts;
        var sizes = holdout ? new[] { 40, 48, 58, 66 } : new[] { 46, 54, 60, 50 };
        var dir = Path.Combine(outDir, holdout ? "holdout" : "pages");
        Directory.CreateDirectory(dir);
        var pages = new List<Page>();
        var browser = render ? FindBrowser() : null;
        for (var i = 0; i < Fonts.Length; i++)
        {
            // Vertical book page: 3 paragraphs, sizes and spacing vary per font.
            var paras = Enumerable.Range(0, 3).Select(k => Corpus[(i * 3 + k) % Corpus.Length]).ToArray();
            var size = sizes[i % 4];
            var lh = new[] { 1.75, 1.9, 2.0, 1.8 }[i % 4];
            var (w, h) = holdout ? (i % 2 == 0 ? (1200, 1600) : (1080, 1920)) : i % 3 == 2 ? (900, 1600) : (1080, 1440);
            pages.Add(Make(dir, $"v{i}", paras, vertical: true, Fonts[i], size, lh, w, h, browser));
        }
        for (var i = 0; i < 4; i++)
        {
            // Horizontal: a plain page and a game-style text box (white on dark), for regressions.
            var paras = Enumerable.Range(0, 2).Select(k => Corpus[(i * 2 + k + 5) % Corpus.Length]).ToArray();
            var font = Fonts[(i * 3) % Fonts.Length];
            pages.Add(i % 2 == 0
                ? Make(dir, $"h{i}", paras, vertical: false, font, 44, 1.7, 1080, 1440, browser)
                : Make(dir, $"g{i}", paras, vertical: false, font, 40, 1.6, 1600, 900, browser, gameBox: true));
        }
        var photos = pages.Select((p, k) => Photo(p, k)).ToList();
        pages.AddRange(photos);
        return pages;
    }

    private static Page Make(string dir, string name, string[] paras, bool vertical, string font, int size, double lineHeight,
        int w, int h, string? browser, bool gameBox = false)
    {
        var html = Path.Combine(dir, name + ".html");
        var png = Path.Combine(dir, name + ".png");
        var body = string.Concat(paras.Select(p => $"<p>{System.Net.WebUtility.HtmlEncode(p)}</p>"));
        var css = vertical
            ? $"writing-mode:vertical-rl;box-sizing:border-box;width:{w}px;height:{h}px;padding:100px 90px;"
            : gameBox
                ? $"position:absolute;left:80px;right:80px;bottom:60px;padding:40px 50px;background:rgba(20,24,40,.82);color:#fff;border-radius:16px;"
                : $"box-sizing:border-box;width:{w}px;padding:110px 100px;";
        var pageBg = gameBox ? "linear-gradient(160deg,#6b8fb5,#c9a27e)" : "#f5efe2";
        var indent = gameBox ? "0" : "1em";
        File.WriteAllText(html, $$"""
            <!DOCTYPE html><html lang="ja"><head><meta charset="utf-8"><style>
            html,body{margin:0;width:{{w}}px;height:{{h}}px;overflow:hidden}
            body{background:{{pageBg}};color:#2a251f;font-family:"{{font}}",serif}
            .t{ {{css}} font-size:{{size}}px;line-height:{{lineHeight}};letter-spacing:.03em}
            p{margin:0;text-indent:{{indent}}}
            </style></head><body><div class="t">{{body}}</div></body></html>
            """, new UTF8Encoding(false));
        if (browser is not null && !File.Exists(png)) Render(browser, html, png, w, h, dir);
        return new Page(name, png, paras, vertical, Photo: false);
    }

    /// <summary>A phone-photo version: perspective + rotation, uneven light, blur, noise, JPEG 70.</summary>
    internal static Page Photo(Page p, int seed)
    {
        var jpg = Path.ChangeExtension(p.Path, null) + "-photo.jpg";
        if (!File.Exists(jpg) && File.Exists(p.Path))
        {
            using var src = Cv2.ImRead(p.Path, ImreadModes.Color);
            var (w, h) = (src.Width, src.Height);
            var d = 0.02 * Math.Min(w, h);
            var rnd = new Random(seed);
            Point2f J(float x, float y) => new(x + (float)((rnd.NextDouble() - 0.5) * 2 * d), y + (float)((rnd.NextDouble() - 0.5) * 2 * d));
            var from = new[] { new Point2f(0, 0), new Point2f(w, 0), new Point2f(w, h), new Point2f(0, h) };
            var to = new[] { J(0, 0), J(w, 0), J(w, h), J(0, h) };
            using var m = Cv2.GetPerspectiveTransform(from, to);
            using var warped = new Mat();
            Cv2.WarpPerspective(src, warped, m, new Size(w, h), InterpolationFlags.Cubic, BorderTypes.Replicate);
            using var rot = Cv2.GetRotationMatrix2D(new Point2f(w / 2f, h / 2f), (rnd.NextDouble() - 0.5) * 3, 1.0);
            using var turned = new Mat();
            Cv2.WarpAffine(warped, turned, rot, new Size(w, h), InterpolationFlags.Cubic, BorderTypes.Replicate);
            // Light falls off towards one corner.
            using var f = new Mat();
            turned.ConvertTo(f, MatType.CV_32FC3);
            var cx = rnd.NextDouble() * w; var cy = rnd.NextDouble() * h; var r = Math.Sqrt(w * w + h * h);
            var gains = new float[w * h];
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                gains[y * w + x] = (float)(1.0 - 0.28 * Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) / r);
            using var gain = new Mat(h, w, MatType.CV_32FC1);
            gain.SetArray(gains);
            using var gain3 = new Mat();
            Cv2.Merge([gain, gain, gain], gain3);
            Cv2.Multiply(f, gain3, f);
            using var noise = new Mat(f.Size(), MatType.CV_32FC3);
            Cv2.Randn(noise, new Scalar(0, 0, 0), new Scalar(5, 5, 5));
            Cv2.Add(f, noise, f);
            using var blurred = new Mat();
            Cv2.GaussianBlur(f, blurred, new Size(0, 0), 0.9);
            using var out8 = new Mat();
            blurred.ConvertTo(out8, MatType.CV_8UC3);
            Cv2.ImWrite(jpg, out8, new ImageEncodingParam(ImwriteFlags.JpegQuality, 70));
        }
        return p with { Name = p.Name + "-photo", Path = jpg, Photo = true };
    }

    internal static string? FindBrowser()
    {
        string?[] candidates =
        [
            Environment.GetEnvironmentVariable("KOTOBA_BROWSER"),
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
        ];
        return candidates.FirstOrDefault(c => c is not null && File.Exists(c));
    }

    internal static void Render(string browser, string html, string png, int w, int h, string dir)
    {
        var psi = new ProcessStartInfo(browser) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[]
        {
            "--headless=new", "--disable-gpu", "--hide-scrollbars", "--force-device-scale-factor=1",
            $"--window-size={w},{h}", $"--user-data-dir={Path.Combine(dir, ".browser")}",
            $"--screenshot={png}", new Uri(html).AbsoluteUri,
        }) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        if (!proc.WaitForExit(60_000)) proc.Kill(true);
        // msedge.exe may hand the work to a child process and exit first: wait for the file.
        var sw = Stopwatch.StartNew();
        while (!(File.Exists(png) && new FileInfo(png).Length > 0) && sw.Elapsed < TimeSpan.FromSeconds(60)) Thread.Sleep(200);
        Thread.Sleep(300);
        if (!File.Exists(png)) throw new InvalidOperationException($"browser did not render {html}");
    }

    // ---- scoring ------------------------------------------------------------------------------

    private const string SmallKana = "ぁぃぅぇぉっゃゅょゎァィゥェォッャュョヮヵヶ";
    private const string FullKana = "あいうえおつやゆよわアイウエオツヤユヨワカケ";
    private const string SmallOfFull = "ぁぃぅぇぉっゃゅょゎァィゥェォッャュョヮヵヶ";
    private const string Punct = "。、「」『』!?().・";

    /// <summary>NFKC (vertical presentation forms → normal forms, 「…」 → "..."), whitespace removed.</summary>
    public static string Norm(string s) => new(s.Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c)).ToArray());

    private static string NormKeepBreaks(string s) => new(s.Normalize(NormalizationForm.FormKC).Where(c => c == '\n' || !char.IsWhiteSpace(c)).ToArray());

    public sealed class Score
    {
        public int Errors, Chars, BreakErrors, ExtraBreaks, MissingBreaks, Invented, Pages;
        public long Ms;
        public readonly Dictionary<string, (int Hit, int Total)> Cats = new() { ["small kana"] = (0, 0), ["ー"] = (0, 0), ["punct"] = (0, 0) };
        public void Add(Score o)
        {
            Errors += o.Errors; Chars += o.Chars; BreakErrors += o.BreakErrors; Pages += o.Pages; Ms += o.Ms;
            ExtraBreaks += o.ExtraBreaks; MissingBreaks += o.MissingBreaks; Invented += o.Invented;
            foreach (var (k, v) in o.Cats) Cats[k] = (Cats[k].Hit + v.Hit, Cats[k].Total + v.Total);
        }
        public override string ToString() =>
            $"CER {100.0 * Errors / Math.Max(1, Chars):F1}% ({Errors}/{Chars}) | " +
            string.Join(" | ", Cats.Select(c => $"{c.Key} {c.Value.Hit}/{c.Value.Total}")) +
            $" | invented small kana {Invented} | line-break errors {BreakErrors} (newlines +{ExtraBreaks}/-{MissingBreaks}) | {Ms / Math.Max(1, Pages)} ms/page";
    }

    /// <summary>Scores the reader's text of one recognised page; details go to <paramref name="log"/> (verbose) when it has errors.</summary>
    public static Score Evaluate(Page page, string gotText, long ms, TextWriter? log)
    {
        var want = Norm(string.Concat(page.Paragraphs));
        var got = Norm(gotText);
        var s = new Score { Pages = 1, Ms = ms, Chars = want.Length };
        var (dist, pairs) = AlignPairs(want, got);
        var matched = pairs.Select((j, i) => j >= 0 && want[i] == got[j]).ToArray();
        s.Errors = dist;
        // A full-size kana read as its small form changes the word (つ → っ): counted on its own.
        for (var i = 0; i < want.Length; i++)
            if (pairs[i] >= 0 && FullKana.IndexOf(want[i]) is var f and >= 0 && got[pairs[i]] == SmallOfFull[f]) s.Invented++;
        for (var i = 0; i < want.Length; i++)
        {
            var cat = want[i] == 'ー' ? "ー" : SmallKana.Contains(want[i]) ? "small kana" : Punct.Contains(want[i]) || want[i] == '.' ? "punct" : null;
            if (cat is null) continue;
            var (hit, total) = s.Cats[cat];
            s.Cats[cat] = (hit + (matched[i] ? 1 : 0), total + 1);
        }
        var wantB = NormKeepBreaks(string.Join("\n", page.Paragraphs));
        var gotB = NormKeepBreaks(gotText);
        var (distB, pairsB) = AlignPairs(wantB, gotB);
        s.BreakErrors = Math.Max(0, distB - dist);
        var kept = 0;
        for (var i = 0; i < wantB.Length; i++)
        {
            if (wantB[i] != '\n') continue;
            if (pairsB[i] >= 0 && gotB[pairsB[i]] == '\n') kept++;
            else s.MissingBreaks++;
        }
        s.ExtraBreaks = gotB.Count(c => c == '\n') - kept;
        if (log is not null && (dist > 0 || s.BreakErrors > 0 || s.Invented > 0))
            log.WriteLine($"  {page.Name}: {dist} errors, {s.BreakErrors} break errors{(s.Invented > 0 ? $", {s.Invented} invented small kana" : "")}\n    got:  {gotB.Replace("\n", "⏎")}\n    want: {wantB.Replace("\n", "⏎")}");
        return s;
    }

    /// <summary>Levenshtein distance and, per character of a, whether it was matched to an equal character of b.</summary>
    public static (int Dist, bool[] Matched) Align(string a, string b)
    {
        var (dist, pairs) = AlignPairs(a, b);
        return (dist, pairs.Select((j, i) => j >= 0 && a[i] == b[j]).ToArray());
    }

    /// <summary>Levenshtein distance and, per character of a, the character of b it was aligned to (equal or substituted), -1 when deleted.</summary>
    private static (int Dist, int[] Pairs) AlignPairs(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
        for (var j = 1; j <= b.Length; j++)
            d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        var pairs = Enumerable.Repeat(-1, a.Length).ToArray();
        for (int i = a.Length, j = b.Length; i > 0 && j > 0;)
        {
            if (a[i - 1] == b[j - 1] && d[i, j] == d[i - 1, j - 1]) { pairs[i - 1] = j - 1; i--; j--; }
            else if (d[i, j] == d[i - 1, j - 1] + 1) { pairs[i - 1] = j - 1; i--; j--; }
            else if (d[i, j] == d[i - 1, j] + 1) i--;
            else j--;
        }
        return (d[a.Length, b.Length], pairs);
    }

    /// <summary>A way of turning a page's OCR result into the reader's text, scored under its own name.</summary>
    public sealed record TextJoin(string Name, Func<Page, OcrResult, string> Apply);

    /// <summary>Runs an engine over the pages and prints the score per kind of page.</summary>
    public static Score Run(string name, IReadOnlyList<Page> pages, Func<string, OcrResult> recognize, Func<OcrResult, string> join, bool verbose) =>
        Run(pages, recognize, [new TextJoin(name, (_, r) => join(r))], verbose)[0];

    /// <summary>
    /// Runs an engine over the pages once and prints, for each join, the score per kind of page.
    /// ms/page is the recognition time plus that join's own time, so joins of one run compare
    /// under the same CPU load.
    /// </summary>
    public static List<Score> Run(IReadOnlyList<Page> pages, Func<string, OcrResult> recognize, IReadOnlyList<TextJoin> joins, bool verbose)
    {
        recognize(pages[0].Path); // warm-up
        var groups = joins.Select(_ => new Dictionary<string, Score>()).ToArray();
        var totals = joins.Select(_ => new Score()).ToArray();
        var logs = joins.Select(_ => verbose ? new StringWriter() : null).ToArray();
        foreach (var p in pages)
        {
            var sw = Stopwatch.StartNew();
            var r = recognize(p.Path);
            var recognitionMs = sw.Elapsed.TotalMilliseconds;
            var key = p.Group ?? (p.Vertical ? "vertical" : "horizontal") + (p.Photo ? " photo" : "");
            for (var k = 0; k < joins.Count; k++)
            {
                sw.Restart();
                var text = joins[k].Apply(p, r);
                var s = Evaluate(p, text, (long)Math.Round(recognitionMs + sw.Elapsed.TotalMilliseconds), logs[k]);
                if (!groups[k].TryGetValue(key, out var g)) groups[k][key] = g = new Score();
                g.Add(s);
                totals[k].Add(s);
            }
        }
        for (var k = 0; k < joins.Count; k++)
        {
            Console.Write(logs[k]?.ToString());
            Console.WriteLine($"== {joins[k].Name}");
            var width = Math.Max(17, groups[k].Keys.Select(x => x.Length).DefaultIfEmpty(0).Max());
            foreach (var (name, g) in groups[k].OrderBy(x => x.Key, StringComparer.Ordinal)) Console.WriteLine($"   {name.PadRight(width)} {g}");
            Console.WriteLine($"   {"all".PadRight(width)} {totals[k]}");
        }
        return [.. totals];
    }

    /// <summary>The old reader text: every OCR line on its own line.</summary>
    public static string JoinNewlines(OcrResult r) => string.Join("\n", r.Lines.Select(l => l.Text.Trim()).Where(t => t.Length > 0));

    /// <summary>
    /// The reader text (AnalysisService.JoinOcr → OcrText): wrapped lines joined, a newline only
    /// between paragraphs / blocks. Also checks the line offsets AnalysisService.AttachBoxes
    /// relies on: every line's text at its [Start, End) in the text, lines in order, not overlapping.
    /// </summary>
    public static string JoinParagraphs(OcrResult r)
    {
        var (text, lines) = OcrText.Join(r);
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            if (text[l.Start..l.End] != l.Text || (i > 0 && l.Start < lines[i - 1].End))
                throw new InvalidOperationException($"OcrText.Join: offsets of line {i} ({l.Start}..{l.End}) do not match its text");
        }
        return text;
    }

    /// <summary>
    /// The result with each line's text replaced by the page's true text for that line, to score a
    /// join as if recognition were perfect, on the same detector boxes: the 。」 that today's
    /// recogniser often drops at the end of a vertical column are there. The recognised text is
    /// aligned to the truth; a true character takes the line of the character it is aligned to.
    /// Characters missed between two lines go to the earlier line (a column ends with them:
    /// 。、」 may not start a line), except from a paragraph start or an opening bracket on, which go
    /// to the later one. Lines without any true character keep their text; the vertical flag is
    /// recomputed from the new text with the engine's rule.
    /// </summary>
    public static OcrResult WithTrueText(Page page, OcrResult result)
    {
        // Compared after NFKC per character (vertical presentation forms → normal forms), whitespace skipped.
        static char Fold(char c) => c.ToString().Normalize(NormalizationForm.FormKC) is { Length: 1 } s ? s[0] : c;
        var ocrLine = new List<int>();
        var ocr = new StringBuilder();
        for (var k = 0; k < result.Lines.Count; k++)
            foreach (var c in result.Lines[k].Text.Where(c => !char.IsWhiteSpace(c))) { ocr.Append(Fold(c)); ocrLine.Add(k); }
        var truth = new List<(char C, bool ParagraphStart)>(); // ParagraphStart: first character of a paragraph after the first
        foreach (var para in page.Paragraphs)
        {
            var first = true;
            foreach (var c in para.Where(c => !char.IsWhiteSpace(c))) { truth.Add((c, first && truth.Count > 0)); first = false; }
        }
        var (_, pairs) = AlignPairs(new string(truth.Select(t => Fold(t.C)).ToArray()), ocr.ToString());

        var line = pairs.Select(j => j >= 0 ? ocrLine[j] : -1).ToArray();
        for (var i = 0; i < line.Length;)
        {
            if (line[i] >= 0) { i++; continue; }
            var end = i;
            while (end < line.Length && line[end] < 0) end++;
            int before = i > 0 ? line[i - 1] : -1, after = end < line.Length ? line[end] : -1;
            var split = end;
            for (var m = i; m < end && before >= 0 && after >= 0; m++)
                if (truth[m].ParagraphStart || truth[m].C is '「' or '『' or '（' or '(' or '【') { split = m; break; }
            for (var m = i; m < end; m++) line[m] = before < 0 ? after : after < 0 ? before : m < split ? before : after;
            i = end;
        }

        var lines = result.Lines.Select((l, k) =>
        {
            var text = new string(truth.Where((_, i) => line[i] == k).Select(t => t.C).ToArray());
            if (text.Length == 0) return l;
            double w = l.Box.Max(p => p[0]) - l.Box.Min(p => p[0]), h = l.Box.Max(p => p[1]) - l.Box.Min(p => p[1]);
            return l with { Text = text, Vertical = h > w * 1.3 && text.Length > 1 };
        }).ToList();
        return result with { Lines = lines };
    }
}
