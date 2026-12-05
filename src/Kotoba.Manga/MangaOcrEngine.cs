using System.Text;
using System.Text.RegularExpressions;
using Kotoba.Core;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace Kotoba.Manga;

public sealed record MangaOcrOptions
{
    /// <summary>Root models directory (contains manga-ocr/ and comic-detector/).</summary>
    public required string ModelsDir { get; init; }
    public string DetectorFile { get; init; } = Path.Combine("comic-detector", "detector.onnx");
    public int Threads { get; init; } = 3;
    public float ScoreThreshold { get; init; } = 0.3f;
    public float DuplicateIou { get; init; } = 0.7f;
    public int MaxTokens { get; init; } = 300;
}

/// <summary>
/// Manga OCR in C# (docs/backend-stack.md §2.3): ogkalu comic-text-and-bubble detector (RT-DETR,
/// ONNX) finds text blocks; each block goes through manga-ocr's ViT encoder + BERT decoder
/// (onnx-community/manga-ocr-base-ONNX) with greedy decoding on ONNX Runtime CPU. Preprocessing
/// follows Pillow exactly (L conversion, bilinear resize to 224) and the text gets manga-ocr's
/// post_process (jaconv.h2z for ASCII/digits/kana).
/// </summary>
public sealed partial class MangaOcrEngine : IMangaOcr, IDisposable
{
    private const int BubbleLabel = 0;
    private const long ClsId = 2, SepId = 3;

    private readonly MangaOcrOptions _options;
    private readonly InferenceSession _detector;
    private readonly InferenceSession _encoder;
    private readonly InferenceSession _decoder;
    private readonly string[] _vocab;
    private readonly Lock _lock = new();

    public MangaOcrEngine(MangaOcrOptions options)
    {
        _options = options;
        var so = new SessionOptions
        {
            IntraOpNumThreads = options.Threads,
            InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        so.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        _detector = new InferenceSession(Path.Combine(options.ModelsDir, options.DetectorFile), so);
        _encoder = new InferenceSession(Path.Combine(options.ModelsDir, "manga-ocr", "encoder_model.onnx"), so);
        _decoder = new InferenceSession(Path.Combine(options.ModelsDir, "manga-ocr", "decoder_model.onnx"), so);
        _vocab = File.ReadAllLines(Path.Combine(options.ModelsDir, "manga-ocr", "vocab.txt"), Encoding.UTF8);
    }

    public void Dispose()
    {
        _detector.Dispose();
        _encoder.Dispose();
        _decoder.Dispose();
    }

    public Task<OcrResult> RecognizeAsync(string imagePath, CancellationToken ct) => Task.Run(() => Recognize(imagePath, ct), ct);

    public OcrResult Recognize(string imagePath, CancellationToken ct = default)
    {
        using var page = Cv2.ImRead(imagePath, ImreadModes.Color);
        if (page.Empty()) throw new InvalidDataException("无法读取图片");
        lock (_lock)
        {
            var blocks = Detect(page);
            var lines = new List<OcrResultLine>();
            foreach (var b in blocks)
            {
                ct.ThrowIfCancellationRequested();
                using var crop = new Mat(page, b.Rect);
                var text = RecognizeCrop(crop);
                if (string.IsNullOrWhiteSpace(text)) continue;
                var r = b.Rect;
                double[][] quad = [[r.Left, r.Top], [r.Right, r.Top], [r.Right, r.Bottom], [r.Left, r.Bottom]];
                lines.Add(new OcrResultLine(quad, text, r.Height > r.Width, b.Score));
            }
            return new OcrResult(page.Width, page.Height, lines);
        }
    }

    // ---- detection -------------------------------------------------------------------------

    internal sealed record Block(Rect Rect, float Score, long Label);

    private List<Block> Detect(Mat page)
    {
        const int size = 640;
        using var resized = new Mat();
        Cv2.Resize(page, resized, new Size(size, size), 0, 0, InterpolationFlags.Linear);
        var input = new DenseTensor<float>([1, 3, size, size]);
        var plane = size * size;
        var buf = input.Buffer.Span;
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var px = resized.At<Vec3b>(y, x);
            var i = y * size + x;
            buf[i] = px.Item2 / 255f;            // R
            buf[plane + i] = px.Item1 / 255f;    // G
            buf[2 * plane + i] = px.Item0 / 255f; // B
        }
        var sizes = new DenseTensor<long>(new long[] { page.Width, page.Height }, [1, 2]);
        var inputNames = _detector.InputMetadata.Keys.ToList();
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(inputNames.First(n => n.Contains("image", StringComparison.OrdinalIgnoreCase)), input),
            NamedOnnxValue.CreateFromTensor(inputNames.First(n => n.Contains("size", StringComparison.OrdinalIgnoreCase)), sizes),
        };
        using var results = _detector.Run(inputs);
        var labels = results.First(r => r.Name.Contains("label", StringComparison.OrdinalIgnoreCase)).AsTensor<long>();
        var boxes = results.First(r => r.Name.Contains("box", StringComparison.OrdinalIgnoreCase)).AsTensor<float>();
        var scores = results.First(r => r.Name.Contains("score", StringComparison.OrdinalIgnoreCase)).AsTensor<float>();

        var found = new List<Block>();
        for (var i = 0; i < scores.Dimensions[1]; i++)
        {
            var score = scores[0, i];
            var label = labels[0, i];
            if (score < _options.ScoreThreshold || label == BubbleLabel) continue;
            var x0 = (int)Math.Clamp(Math.Floor(boxes[0, i, 0]), 0, page.Width - 1);
            var y0 = (int)Math.Clamp(Math.Floor(boxes[0, i, 1]), 0, page.Height - 1);
            var x1 = (int)Math.Clamp(Math.Ceiling(boxes[0, i, 2]), x0 + 1, page.Width);
            var y1 = (int)Math.Clamp(Math.Ceiling(boxes[0, i, 3]), y0 + 1, page.Height);
            if (x1 - x0 < 4 || y1 - y0 < 4) continue;
            found.Add(new Block(new Rect(x0, y0, x1 - x0, y1 - y0), score, label));
        }
        // The detector often proposes a tight and a loose box for the same text: drop a box that
        // overlaps a better one (IoU) or lies mostly inside it / contains it (containment).
        var kept = new List<Block>();
        foreach (var b in found.OrderByDescending(b => b.Score))
            if (kept.All(k => Iou(k.Rect, b.Rect) < _options.DuplicateIou && Containment(k.Rect, b.Rect) < 0.8)) kept.Add(b);
        return ReadingOrder(kept);
    }

    private static double Iou(Rect a, Rect b)
    {
        var inter = (a & b);
        if (inter.Width <= 0 || inter.Height <= 0) return 0;
        double i = inter.Width * inter.Height;
        return i / (a.Width * a.Height + b.Width * b.Height - i);
    }

    /// <summary>Intersection over the smaller box's area.</summary>
    internal static double Containment(Rect a, Rect b)
    {
        var inter = (a & b);
        if (inter.Width <= 0 || inter.Height <= 0) return 0;
        double i = inter.Width * inter.Height;
        return i / Math.Min(a.Width * a.Height, b.Width * b.Height);
    }

    /// <summary>Manga order: tiers top-to-bottom (blocks whose vertical extents overlap), each tier right-to-left.</summary>
    internal static List<Block> ReadingOrder(List<Block> blocks)
    {
        var tiers = new List<List<Block>>();
        foreach (var b in blocks.OrderBy(b => b.Rect.Top))
        {
            var tier = tiers.FirstOrDefault(t => t.Any(o =>
                Math.Min(o.Rect.Bottom, b.Rect.Bottom) - Math.Max(o.Rect.Top, b.Rect.Top) > 0.5 * Math.Min(o.Rect.Height, b.Rect.Height)));
            if (tier is null) tiers.Add([b]);
            else tier.Add(b);
        }
        return tiers.SelectMany(t => t.OrderByDescending(b => b.Rect.Right)).ToList();
    }

    // ---- recognition -----------------------------------------------------------------------

    private string RecognizeCrop(Mat bgr)
    {
        const int size = 224;
        var w = bgr.Width;
        var h = bgr.Height;
        var rgb = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var px = bgr.At<Vec3b>(y, x);
            var p = (y * w + x) * 3;
            rgb[p] = px.Item2;
            rgb[p + 1] = px.Item1;
            rgb[p + 2] = px.Item0;
        }
        var luma = PilImage.ToLuma(rgb, w, h);
        var resized = PilImage.ResizeBilinear(luma, w, h, size, size);
        var pixel = new DenseTensor<float>([1, 3, size, size]);
        var span = pixel.Buffer.Span;
        for (var i = 0; i < size * size; i++)
        {
            var v = (float)(resized[i] * (1.0 / 255)) ;
            v = (v - 0.5f) / 0.5f;
            span[i] = v;
            span[size * size + i] = v;
            span[2 * size * size + i] = v;
        }

        var encName = _encoder.InputMetadata.Keys.First();
        using var enc = _encoder.Run([NamedOnnxValue.CreateFromTensor(encName, pixel)]);
        var hidden = enc.First().AsTensor<float>().ToDenseTensor();

        var decInputs = _decoder.InputMetadata.Keys.ToList();
        var idsName = decInputs.First(n => n.Contains("input_ids", StringComparison.Ordinal));
        var hiddenName = decInputs.First(n => n.Contains("encoder_hidden_states", StringComparison.Ordinal));
        var ids = new List<long> { ClsId };
        var repeats = 0;
        for (var step = 0; step < _options.MaxTokens; step++)
        {
            var idTensor = new DenseTensor<long>(ids.ToArray(), [1, ids.Count]);
            using var dec = _decoder.Run([NamedOnnxValue.CreateFromTensor(idsName, idTensor), NamedOnnxValue.CreateFromTensor(hiddenName, hidden)]);
            var logits = dec.First(r => r.Name.Contains("logits", StringComparison.Ordinal)).AsTensor<float>();
            var vocab = logits.Dimensions[2];
            var last = ids.Count - 1;
            var best = 0;
            var bestValue = float.NegativeInfinity;
            for (var v = 0; v < vocab; v++)
            {
                var value = logits[0, last, v];
                if (value > bestValue) { bestValue = value; best = v; }
            }
            if (best == SepId) break;
            repeats = ids.Count > 0 && ids[^1] == best ? repeats + 1 : 0;
            if (repeats > 20) break;
            ids.Add(best);
        }
        return PostProcess(Decode(ids));
    }

    private string Decode(IEnumerable<long> ids)
    {
        var sb = new StringBuilder();
        foreach (var id in ids)
        {
            if (id < 5 || id >= _vocab.Length) continue; // [PAD] [UNK] [CLS] [SEP] [MASK]
            var tok = _vocab[id];
            if (tok.StartsWith("##", StringComparison.Ordinal)) tok = tok[2..];
            if (tok.StartsWith("[unused", StringComparison.Ordinal)) continue;
            sb.Append(tok);
        }
        return sb.ToString();
    }

    [GeneratedRegex("[・.]{2,}")]
    private static partial Regex Dots();

    /// <summary>manga_ocr.ocr.post_process.</summary>
    internal static string PostProcess(string text)
    {
        text = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        text = text.Replace("…", "...", StringComparison.Ordinal);
        text = Dots().Replace(text, m => new string('.', m.Length));
        return HalfToFull(text);
    }

    private static readonly Dictionary<char, char> HalfKana = BuildHalfKana();

    private static Dictionary<char, char> BuildHalfKana()
    {
        const string half = "｡｢｣､･ｦｧｨｩｪｫｬｭｮｯｰｱｲｳｴｵｶｷｸｹｺｻｼｽｾｿﾀﾁﾂﾃﾄﾅﾆﾇﾈﾉﾊﾋﾌﾍﾎﾏﾐﾑﾒﾓﾔﾕﾖﾗﾘﾙﾚﾛﾜﾝﾞﾟ";
        const string full = "。「」、・ヲァィゥェォャュョッーアイウエオカキクケコサシスセソタチツテトナニヌネノハヒフヘホマミムメモヤユヨラリルレロワン゛゜";
        var d = new Dictionary<char, char>();
        for (var i = 0; i < half.Length; i++) d[half[i]] = full[i];
        return d;
    }

    /// <summary>jaconv.h2z(text, kana=True, ascii=True, digit=True).</summary>
    internal static string HalfToFull(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is >= '!' and <= '~') { sb.Append((char)(c + 0xFEE0)); continue; }
            if (c == ' ') { sb.Append('　'); continue; }
            if (HalfKana.TryGetValue(c, out var f))
            {
                var next = i + 1 < text.Length ? text[i + 1] : '\0';
                if (next == 'ﾞ' && "カキクケコサシスセソタチツテトハヒフヘホウ".Contains(f))
                {
                    sb.Append(f == 'ウ' ? 'ヴ' : (char)(f + 1));
                    i++;
                    continue;
                }
                if (next == 'ﾟ' && "ハヒフヘホ".Contains(f))
                {
                    sb.Append((char)(f + 2));
                    i++;
                    continue;
                }
                sb.Append(f);
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }
}
