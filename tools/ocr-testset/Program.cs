using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Kotoba.Core;
using Kotoba.Manga;
using Kotoba.Ocr;

// usage: ocr-testset <dataRoot> [outDir] [--pages [--holdout] [--verbose]]
//   default: the G3 gate on simple rendered lines (punctuation ignored)
//   --pages: book-like pages rendered by Edge/Chrome, scored with punctuation (see Pages.cs);
//            --holdout uses other sentences, fonts and sizes, to check that a change generalises;
//            --verbose prints every page with errors (got / want, ⏎ = line break)
var positional = args.Where(a => !a.StartsWith("--")).ToArray();
var dataRoot = positional.ElementAtOrDefault(0) ?? @"G:\Kotoba\data";
var outDir = positional.ElementAtOrDefault(1) ?? Path.Combine(Path.GetTempPath(), "kotoba-ocr-testset");
Directory.CreateDirectory(outDir);
Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Contains("--pages"))
{
    var verbose = args.Contains("--verbose");
    var holdout = args.Contains("--holdout");
    var pages = Pages.Build(outDir, render: true, holdout);
    Console.WriteLine($"{pages.Count} pages in {Path.Combine(outDir, holdout ? "holdout" : "pages")}");
    var models = Path.Combine(dataRoot, "models", "ppocr");
    // One pass of the small recogniser (production), scored with three joins: the old reader text
    // (every OCR line on its own line), the reader's paragraph join (OcrText, used by
    // AnalysisService.JoinOcr), and the paragraph join on the page's true text in the same boxes,
    // which shows whether the join still holds once recognition keeps the 。」 that end columns
    // (see Pages.WithTrueText). Then the medium recogniser, for comparison.
    using (var small = new PaddleOcrEngine(new OcrOptions { ModelsDir = models }))
        Pages.Run(pages, small.Recognize,
        [
            new("PP-OCRv6 small rec, lines joined with newlines", (_, r) => Pages.JoinNewlines(r)),
            new("PP-OCRv6 small rec, paragraph join", (_, r) => Pages.JoinParagraphs(r)),
            new("true text in the same boxes, paragraph join", (p, r) => Pages.JoinParagraphs(Pages.WithTrueText(p, r))),
        ], verbose);
    using (var medium = new PaddleOcrEngine(new OcrOptions { ModelsDir = models, RecognitionModel = "PP-OCRv6_medium_rec" }))
        Pages.Run("PP-OCRv6 medium rec, lines joined with newlines", pages, medium.Recognize, Pages.JoinNewlines, verbose);
    return;
}

string[] sentences =
[
    "今日はいい天気ですね。",
    "東京都は新しい観光案内所を開きます。",
    "私は毎日日本語を勉強しています。",
    "外国人の旅行者が増えています。",
    "困ったときは気軽に来てください。",
    "電車が遅れたので、会議に遅刻しました。",
    "この本はとても面白かったです。",
    "週末に友達と映画を見に行きました。",
];
var fonts = new[] { "Yu Gothic", "MS Mincho", "Meiryo" };

var cases = new List<(string Path, string Truth, bool Vertical)>();
var n = 0;
foreach (var font in fonts)
{
    // Horizontal: a block of lines.
    var hPath = Path.Combine(outDir, $"h-{n++}.png");
    RenderHorizontal(hPath, sentences, font);
    cases.Add((hPath, string.Concat(sentences), false));
    // Vertical: right-to-left columns.
    var vPath = Path.Combine(outDir, $"v-{n++}.png");
    RenderVertical(vPath, sentences.Take(4).ToArray(), font);
    cases.Add((vPath, string.Concat(sentences.Take(4)), true));
}

Run("PP-OCRv6 small rec", new PaddleOcrEngine(new OcrOptions { ModelsDir = Path.Combine(dataRoot, "models", "ppocr") }));
Run("PP-OCRv6 medium rec", new PaddleOcrEngine(new OcrOptions { ModelsDir = Path.Combine(dataRoot, "models", "ppocr"), RecognitionModel = "PP-OCRv6_medium_rec" }));
Run("PP-OCRv6 small, MaxSize 960", new PaddleOcrEngine(new OcrOptions { ModelsDir = Path.Combine(dataRoot, "models", "ppocr"), MaxSize = 960 }));

// manga-ocr on single vertical bubbles (its intended input).
using (var manga = new MangaOcrEngine(new MangaOcrOptions { ModelsDir = Path.Combine(dataRoot, "models") }))
{
    var errs = 0; var chars = 0; var sw = Stopwatch.StartNew();
    foreach (var s in sentences.Take(4))
    {
        var p = Path.Combine(outDir, $"bubble-{chars}.png");
        RenderVertical(p, [s], "Yu Gothic", bubble: true);
        var r = manga.Recognize(p);
        var got = Normalize(string.Concat(r.Lines.Select(l => l.Text)));
        var e = Levenshtein(got, Normalize(s));
        errs += e; chars += s.Length;
        Console.WriteLine($"  manga: '{got}' vs '{s}' (errors {e})");
    }
    Console.WriteLine($"manga-ocr (detector + greedy): CER {100.0 * errs / chars:F1}%  avg {sw.ElapsedMilliseconds / 4} ms/page");
}

void Run(string name, PaddleOcrEngine engine)
{
    using var _ = engine;
    engine.Recognize(cases[0].Path); // warm-up
    var errs = 0; var chars = 0; long ms = 0;
    foreach (var (path, truth, vertical) in cases)
    {
        var sw = Stopwatch.StartNew();
        var r = engine.Recognize(path);
        ms += sw.ElapsedMilliseconds;
        var got = Normalize(string.Concat(r.Lines.Select(l => l.Text)));
        var e = Levenshtein(got, Normalize(truth));
        errs += e; chars += truth.Length;
        if (e > 0) Console.WriteLine($"  {Path.GetFileName(path)} ({(vertical ? "vertical" : "horizontal")}): {e} errors\n    got:  {got}\n    want: {Normalize(truth)}");
    }
    Console.WriteLine($"{name}: CER {100.0 * errs / chars:F1}%  avg {ms / cases.Count} ms/image  ({cases.Count} images)");
}

static string Normalize(string s) => new(s.Normalize(System.Text.NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c) && c is not ('。' or '、' or '.' or ',' or '．' or '，')).ToArray());

static int Levenshtein(string a, string b)
{
    var d = new int[a.Length + 1, b.Length + 1];
    for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
    for (var j = 0; j <= b.Length; j++) d[0, j] = j;
    for (var i = 1; i <= a.Length; i++)
    for (var j = 1; j <= b.Length; j++)
        d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
    return d[a.Length, b.Length];
}

static void RenderHorizontal(string path, string[] lines, string font)
{
    using var bmp = new Bitmap(1200, 80 + lines.Length * 70);
    using var g = Graphics.FromImage(bmp);
    g.Clear(Color.White);
    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    using var f = new Font(font, 30, FontStyle.Regular, GraphicsUnit.Pixel);
    for (var i = 0; i < lines.Length; i++) g.DrawString(lines[i], f, Brushes.Black, 40, 40 + i * 70);
    bmp.Save(path, ImageFormat.Png);
}

static void RenderVertical(string path, string[] columns, string font, bool bubble = false)
{
    var maxLen = columns.Max(c => c.Length);
    var colW = 56; var charH = 40;
    using var bmp = new Bitmap(80 + columns.Length * colW + (bubble ? 40 : 0), 80 + maxLen * charH);
    using var g = Graphics.FromImage(bmp);
    g.Clear(Color.White);
    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    if (bubble) g.DrawEllipse(new Pen(Color.Black, 3), 5, 5, bmp.Width - 10, bmp.Height - 10);
    using var f = new Font(font, 32, FontStyle.Regular, GraphicsUnit.Pixel);
    for (var c = 0; c < columns.Length; c++)
    {
        var x = bmp.Width - 60 - (bubble ? 20 : 0) - c * colW;
        for (var i = 0; i < columns[c].Length; i++)
        {
            var ch = columns[c][i].ToString();
            var y = 40 + i * charH;
            if (ch is "。" or "、") g.DrawString(ch, f, Brushes.Black, x + 14, y - 14);
            else if (ch is "ー") { g.TranslateTransform(x + 20, y + 20); g.RotateTransform(90); g.DrawString(ch, f, Brushes.Black, -16, -20); g.ResetTransform(); }
            else g.DrawString(ch, f, Brushes.Black, x, y);
        }
    }
    bmp.Save(path, ImageFormat.Png);
}
