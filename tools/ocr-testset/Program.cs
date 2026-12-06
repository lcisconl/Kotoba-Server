using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using Kotoba.Core;
using Kotoba.Manga;
using Kotoba.Ocr;

// usage: ocr-testset <dataRoot> [outDir] [--pages [--holdout] [--verbose] [--medium] [--only=<page>] [--strips] [--sideways]]
//                   [--dir <folder> [--verbose] [--only=<name>] [--strips] [--lines]]
//   default: the G3 gate on simple rendered lines (punctuation ignored)
//   --pages: book-like pages rendered by Edge/Chrome, scored with punctuation (see Pages.cs): the
//            library's own pipeline (reference) next to vertical columns stacked upright (UprightStack)
//            --holdout   other sentences, fonts and sizes, to check that a change generalises
//            --verbose   prints every page with errors (got / want, ⏎ = line break)
//            --medium    also the medium recogniser (library pipeline)
//            --only=v3   only page v3 and its photo (any page name or prefix before "-")
//            --strips    instead of scoring: writes the upright strips of every vertical column to
//                        <outDir>/strips and prints the recognised text with the cell layout
//            --sideways  scores the horizontal pages turned 90° both ways instead (a photo without
//                        orientation; written to <outDir>/sideways): they must be read as rotated lines
//   --hard:  hard layouts (ruby, 傍点, letter-spacing, 縦中横 + Latin, column-initial 「, a sign, a page
//            turned 180°, a list turned 90°, pages in two or three tiers 段組 and with a headline
//            column), flat, curved and photographed (see HardPages.cs), grouped
//            by layout; takes --verbose, --only and --strips like --pages
//   --dir <folder>: scores the images of a folder in the format of DirPages (truth .txt beside each
//            image, optional .json with category), grouped by category, with the same rows as --pages;
//            --lines prints the recognised lines and their boxes instead (for tuning the paragraph join)
var dirArg = Array.IndexOf(args, "--dir") is var di and >= 0 && di + 1 < args.Length ? args[di + 1] : null;
var positional = args.Where((a, i) => !a.StartsWith("--") && (dirArg is null || i != Array.IndexOf(args, "--dir") + 1)).ToArray();
var dataRoot = positional.ElementAtOrDefault(0) ?? @"G:\Kotoba\data";
var outDir = positional.ElementAtOrDefault(1) ?? Path.Combine(Path.GetTempPath(), "kotoba-ocr-testset");
Directory.CreateDirectory(outDir);
Console.OutputEncoding = System.Text.Encoding.UTF8;

if (dirArg is not null)
{
    var pages = DirPages.Load(dirArg);
    Console.WriteLine($"{pages.Count} images in {dirArg}");
    var only = args.FirstOrDefault(a => a.StartsWith("--only="))?["--only=".Length..];
    if (only is not null) pages = pages.Where(p => Path.GetFileNameWithoutExtension(p.Path).StartsWith(only)).ToList();
    var models = Path.Combine(dataRoot, "models", "ppocr");
    var upright = new OcrOptions { ModelsDir = models };
    if (args.Contains("--strips"))
    {
        DumpStrips(pages, upright, Path.Combine(outDir, "strips"));
        return;
    }
    if (args.Contains("--lines"))
    {
        PrintLines(pages, upright);
        return;
    }
    Compare(pages, upright with { UprightVertical = false }, upright, args.Contains("--verbose"));
    return;
}

if (args.Contains("--pages") || args.Contains("--hard"))
{
    var verbose = args.Contains("--verbose");
    var holdout = args.Contains("--holdout");
    var hard = args.Contains("--hard");
    var pages = hard ? HardPages.Build(outDir) : Pages.Build(outDir, render: true, holdout);
    Console.WriteLine($"{pages.Count} pages in {Path.Combine(outDir, hard ? "hard" : holdout ? "holdout" : "pages")}");
    var only = args.FirstOrDefault(a => a.StartsWith("--only="))?["--only=".Length..];
    if (only is not null) pages = pages.Where(p => p.Name == only || p.Name.StartsWith(only + "-")).ToList();
    var models = Path.Combine(dataRoot, "models", "ppocr");
    var reference = new OcrOptions { ModelsDir = models, UprightVertical = false };
    var upright = new OcrOptions { ModelsDir = models };
    if (args.Contains("--strips"))
    {
        DumpStrips(pages, upright, Path.Combine(outDir, "strips"));
        return;
    }
    if (args.Contains("--lines"))
    {
        PrintLines(pages, upright);
        return;
    }
    if (args.Contains("--sideways")) pages = Sideways(pages, Path.Combine(outDir, "sideways"));
    Compare(pages, reference, upright, verbose);
    if (args.Contains("--medium"))
        using (var medium = new PaddleOcrEngine(reference with { RecognitionModel = "PP-OCRv6_medium_rec" }))
            Pages.Run("PP-OCRv6 medium rec, lines joined with newlines", pages, medium.Recognize, Pages.JoinNewlines, verbose);
    return;
}

// Scores a page set three ways: "baseline" = the library pipeline with every OCR line on its own
// line (what shipped before UprightStack and OcrText); the default pipeline with that newline join;
// and "shipped" = the default pipeline with the reader's paragraph join (OcrText, as
// AnalysisService.JoinOcr does it). The last two share one recognition pass. A fourth row joins the
// page's true text in the same boxes, which isolates the join from recognition errors.
static void Compare(List<Pages.Page> pages, OcrOptions reference, OcrOptions upright, bool verbose)
{
    using (var baseline = new PaddleOcrEngine(reference))
        Pages.Run("baseline: library pipeline, lines joined with newlines", pages, baseline.Recognize, Pages.JoinNewlines, verbose);
    using var engine = new PaddleOcrEngine(upright);
    Pages.Run(pages, engine.Recognize,
    [
        new("default pipeline, lines joined with newlines", (_, r) => Pages.JoinNewlines(r)),
        new("shipped: default pipeline, paragraph join", (_, r) => Pages.JoinParagraphs(r)),
        new("true text in the same boxes, paragraph join", (p, r) => Pages.JoinParagraphs(Pages.WithTrueText(p, r))),
    ], verbose);
}

// The engine's lines in reading order with their boxes (--lines), for tuning the paragraph join.
static void PrintLines(List<Pages.Page> pages, OcrOptions options)
{
    using var engine = new PaddleOcrEngine(options);
    foreach (var p in pages)
    {
        Console.WriteLine(p.Name);
        foreach (var l in engine.Recognize(p.Path).Lines)
            Console.WriteLine($"  {(l.Vertical ? 'V' : 'H')} {string.Join(" ", l.Box.Select(q => $"{q[0]:F0},{q[1]:F0}"))}  {l.Text}");
    }
}

// The strips the recogniser sees, for tuning UprightStack. Boxes come from the engine's result (its
// vertical lines), so page-level measurements can differ slightly from the engine's own run when it
// dropped a box with empty text.
static void DumpStrips(List<Pages.Page> pages, OcrOptions options, string dir)
{
    Directory.CreateDirectory(dir);
    using var engine = new PaddleOcrEngine(options);
    foreach (var p in pages.Where(p => p.Vertical))
    {
        var lines = engine.Recognize(p.Path).Lines.Where(l => l.Vertical).ToList();
        using var page = OpenCvSharp.Cv2.ImRead(p.Path);
        var boxes = lines.Select(l => l.Box.Select(q => new OpenCvSharp.Point2f((float)q[0], (float)q[1])).ToArray()).ToList();
        var strips = UprightStack.Build(page, boxes);
        if (strips is null)
        {
            Console.WriteLine($"{p.Name}: looks sideways, read as rotated lines");
            continue;
        }
        for (var k = 0; k < strips.Length; k++)
        {
            if (strips[k] is not { } s) continue;
            var name = $"{Path.GetFileName(p.Name)}-{k:D2}";
            OpenCvSharp.Cv2.ImWrite(Path.Combine(dir, name + ".png"), s.Image);
            if (s.Alternative is { } alt)
            {
                OpenCvSharp.Cv2.ImWrite(Path.Combine(dir, name + "-turned.png"), alt.Image);
                Console.WriteLine($"{name}: has runs of touching glyphs, also read turned (see {name}-turned.png)");
            }
            s.DisposeImages();
            // Cell length in px + form: R rotated, M moved, s small, _ blank.
            var layout = string.Join(" ", s.Cells.Select(c => $"{c.End - c.Start}" + c.Form switch
            {
                UprightStack.Form.Rotated => "R", UprightStack.Form.Moved => "M", UprightStack.Form.Small => "s", UprightStack.Form.Blank => "_", _ => "",
            }));
            var corners = string.Join(" ", lines[k].Box.Select(q => $"{q[0]:F0},{q[1]:F0}"));
            Console.WriteLine($"{name} pitch {s.Pitch:F1}: {lines[k].Text}\n    box {corners}\n    {layout}");
            // With --shapes: one line per inked cell (char, form, measured shape), when characters and cells correspond.
            var inked = s.Cells.Where(c => c.Form != UprightStack.Form.Blank).ToList();
            var chars = lines[k].Text.Where(ch => !char.IsWhiteSpace(ch)).ToList();
            if (Environment.GetCommandLineArgs().Contains("--shapes"))
                for (var i = 0; i < inked.Count; i++)
                {
                    var c = inked[i].Shape;
                    Console.WriteLine($"SHAPE {(chars.Count == inked.Count ? chars[i] : '?')} {inked[i].Form} W {c.W:F2} H {c.H:F2} Ox {c.Ox:F2} Oy {c.Oy:F2} parts {c.Parts} max {c.MaxPart:F2} dens {c.Density:F2} len {(inked[i].End - inked[i].Start) / s.Pitch:F2} pos {i}/{chars.Count}");
                }
        }
    }
}

// Horizontal pages turned 90° clockwise and counter-clockwise (written once to dir).
static List<Pages.Page> Sideways(List<Pages.Page> pages, string dir)
{
    Directory.CreateDirectory(dir);
    var turned = new List<Pages.Page>();
    foreach (var p in pages.Where(p => !p.Vertical))
        foreach (var (flag, tag) in new[] { (OpenCvSharp.RotateFlags.Rotate90Clockwise, "cw"), (OpenCvSharp.RotateFlags.Rotate90Counterclockwise, "ccw") })
        {
            var path = Path.Combine(dir, $"{p.Name}-{tag}.png");
            if (!File.Exists(path))
            {
                using var src = OpenCvSharp.Cv2.ImRead(p.Path);
                using var dst = new OpenCvSharp.Mat();
                OpenCvSharp.Cv2.Rotate(src, dst, flag);
                OpenCvSharp.Cv2.ImWrite(path, dst);
            }
            turned.Add(p with { Name = $"{p.Name}-{tag}", Path = path });
        }
    return turned;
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
