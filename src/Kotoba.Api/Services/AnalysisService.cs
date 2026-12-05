using System.Text;
using System.Text.Json;
using Kotoba.Core;
using Kotoba.Core.Contracts;
using Kotoba.Data;
using Microsoft.EntityFrameworkCore;

namespace Kotoba.Api.Services;

/// <summary>
/// What a source stores: tokens and grammar hits without per-user statuses, plus OCR line geometry.
/// <paramref name="GrammarVersion"/> identifies the grammar rules the hits came from; when the rules
/// are re-imported the hits are recomputed on the next read.
/// </summary>
public sealed record StoredAnalysis(IReadOnlyList<Sentence> Sentences, AnalysisImage? Image, string? GrammarVersion = null);

/// <summary>
/// Turns text into the contract's Analysis: tokenizer chunks enriched with JMdict ids and levels and
/// the grammar points detected per sentence, then (per request) the user's word and grammar statuses
/// and the article difficulty.
/// </summary>
public sealed class AnalysisService(ITextAnalyzer analyzer, DictionaryService dict, KotobaDb db, GrammarCatalogProvider grammar)
{
    public string Store(IReadOnlyList<Sentence> sentences, AnalysisImage? image) =>
        JsonSerializer.Serialize(new StoredAnalysis(sentences, image, grammar.Current.Version), KotobaJson.Options);

    public async Task<List<Sentence>> BuildSentencesAsync(string text, CancellationToken ct)
    {
        var analysis = analyzer.Analyze(text);
        var catalog = grammar.Current;
        var lemmas = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in analysis.Sentences)
        foreach (var c in s.Chunks)
        {
            if (c.Lemma is not null) lemmas.Add(c.Lemma);
            if (c.Parts is not null) foreach (var p in c.Parts) if (p.Lemma is not null) lemmas.Add(p.Lemma);
        }
        var entries = await dict.EntriesForHeadwordsAsync(lemmas, ct);
        var byId = entries.Values.SelectMany(x => x).GroupBy(e => e.JmdictId).ToDictionary(g => g.Key, g => g.First());

        AnalyzedToken Convert(Chunk c)
        {
            DictEntryRow? entry = null;
            if (c.Clickable && c.Lemma is not null)
            {
                if (c.JmdictId is { } id && byId.TryGetValue(id, out var e)) entry = e;
                else entry = DictionaryService.Best(entries.GetValueOrDefault(c.Lemma), c.Reading);
            }
            return new AnalyzedToken
            {
                Text = c.Text,
                Start = c.Start,
                End = c.End,
                Clickable = c.Clickable,
                Lemma = c.Lemma,
                Reading = c.Reading,
                Pos = c.Pos,
                VerbClass = c.VerbClass,
                Suru = c.Suru,
                Proper = c.Proper,
                Ruby = c.Ruby,
                Parts = c.Parts?.Select(Convert).ToList(),
                JmdictId = c.Clickable ? c.JmdictId ?? entry?.JmdictId : null,
                Level = Wire.ParseOrNull<JlptLevel>(entry?.Level),
                LevelEstimated = entry?.LevelEstimated ?? false,
                Status = WordStatus.New,
                WordId = null,
            };
        }

        return analysis.Sentences.Select(s => new Sentence(text[s.Start..s.End], s.Start, s.End, s.Chunks.Select(Convert).ToList(),
            catalog.Detect(s.Morphemes ?? []))).ToList();
    }

    /// <summary>Grammar hits for sentences analysed with older rules (or before grammar existed).</summary>
    private List<Sentence> RedetectGrammar(string text, IReadOnlyList<Sentence> sentences)
    {
        var catalog = grammar.Current;
        var spans = analyzer.Analyze(text).Sentences.ToDictionary(s => (s.Start, s.End));
        return sentences.Select(s => s with
        {
            Grammar = spans.TryGetValue((s.Start, s.End), out var span) ? catalog.Detect(span.Morphemes ?? []) : [],
        }).ToList();
    }

    private sealed record Known(long Id, string Status, int? JmdictId);

    /// <summary>Sets status/wordId on every token from the current user's library (RLS-scoped).</summary>
    public async Task<List<Sentence>> ApplyStatusesAsync(IReadOnlyList<Sentence> sentences, CancellationToken ct)
    {
        var lemmas = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in sentences)
        foreach (var t in s.Tokens)
        {
            if (t.Lemma is not null) lemmas.Add(t.Lemma);
            if (t.Parts is not null) foreach (var p in t.Parts) if (p.Lemma is not null) lemmas.Add(p.Lemma);
        }
        var list = lemmas.ToList();
        var words = await db.Words.AsNoTracking().Where(w => w.DeletedAt == null && list.Contains(w.Lemma))
            .Select(w => new { w.Id, w.Lemma, w.Reading, w.Status, w.JmdictId }).ToListAsync(ct);
        var byKey = words.GroupBy(w => (w.Lemma, w.Reading)).ToDictionary(g => g.Key, g => new Known(g.First().Id, g.First().Status, g.First().JmdictId));
        var byLemma = words.GroupBy(w => w.Lemma).ToDictionary(g => g.Key, g => g.Select(w => new Known(w.Id, w.Status, w.JmdictId)).ToList());

        AnalyzedToken Apply(AnalyzedToken t)
        {
            var parts = t.Parts?.Select(Apply).ToList();
            if (!t.Clickable || t.Lemma is null) return t with { Parts = parts };
            Known? k = null;
            if (byKey.TryGetValue((t.Lemma, t.Reading ?? ""), out var exact)) k = exact;
            else if (byLemma.TryGetValue(t.Lemma, out var same))
                k = same.FirstOrDefault(w => t.JmdictId is not null && w.JmdictId == t.JmdictId) ?? (same.Count == 1 && t.Reading is null ? same[0] : null);
            return t with
            {
                Parts = parts,
                Status = k is null ? WordStatus.New : Wire.ParseOrNull<WordStatus>(k.Status) ?? WordStatus.New,
                WordId = k?.Id,
            };
        }

        var withWords = sentences.Select(s => s with { Tokens = s.Tokens.Select(Apply).ToList() }).ToList();
        return await ApplyGrammarStatusesAsync(withWords, ct);
    }

    /// <summary>Sets status/userGrammarId on every grammar hit from the current user's grammar library.</summary>
    private async Task<List<Sentence>> ApplyGrammarStatusesAsync(List<Sentence> sentences, CancellationToken ct)
    {
        var ids = sentences.SelectMany(s => s.Grammar ?? []).Select(h => h.GrammarId).Distinct().ToList();
        var mine = ids.Count == 0 ? [] : await db.UserGrammar.AsNoTracking().Where(g => g.DeletedAt == null && ids.Contains(g.GrammarId))
            .Select(g => new { g.Id, g.GrammarId, g.Status }).ToListAsync(ct);
        var byId = mine.GroupBy(g => g.GrammarId).ToDictionary(g => g.Key, g => g.First());
        return sentences.Select(s => s with
        {
            Grammar = (s.Grammar ?? []).Select(h => byId.TryGetValue(h.GrammarId, out var g)
                ? h with { Status = Wire.ParseOrNull<WordStatus>(g.Status) ?? WordStatus.Learning, UserGrammarId = g.Id }
                : h with { Status = WordStatus.New, UserGrammarId = null }).ToList(),
        }).ToList();
    }

    /// <summary>
    /// docs/api.md ArticleDifficulty: coverage over clickable non-proper tokens, level distribution and
    /// 95 % suggestion for words and for detected grammar; overall = the harder of the two suggestions.
    /// </summary>
    public static ArticleDifficulty Difficulty(IReadOnlyList<Sentence> sentences)
    {
        var dist = Enum.GetValues<JlptLevel>().ToDictionary(l => Wire.Name(l), _ => 0);
        var grammarDist = Enum.GetValues<JlptLevel>().ToDictionary(l => Wire.Name(l), _ => 0);
        int count = 0, covered = 0, grammarCount = 0;
        foreach (var s in sentences)
        {
            foreach (var t in s.Tokens)
            {
                if (!t.Clickable || t.Proper) continue;
                count++;
                if (t.Status is WordStatus.Learning or WordStatus.Known) covered++;
                dist[Wire.Name(t.Level ?? JlptLevel.Beyond)]++;
            }
            foreach (var g in s.Grammar ?? [])
            {
                grammarCount++;
                grammarDist[Wire.Name(g.Level)]++;
            }
        }
        var suggested = Suggest(dist, count);
        var grammarSuggested = Suggest(grammarDist, grammarCount);
        JlptLevel? overall = suggested is { } a && grammarSuggested is { } b ? (JlptLevel)Math.Max((int)a, (int)b) : suggested ?? grammarSuggested;
        return new ArticleDifficulty(count == 0 ? 0 : Math.Round((double)covered / count, 4), count, dist, suggested,
            grammarCount, grammarDist, grammarSuggested, overall);
    }

    /// <summary>Lowest level L where items at ≤ L reach 95 %.</summary>
    private static JlptLevel? Suggest(Dictionary<string, int> dist, int count)
    {
        if (count == 0) return null;
        var cumulative = 0;
        foreach (var l in Enum.GetValues<JlptLevel>())
        {
            cumulative += dist[Wire.Name(l)];
            if (cumulative >= 0.95 * count) return l;
        }
        return JlptLevel.Beyond;
    }

    /// <summary>The difficulty of several texts read as one (a work's parts): counts add up, coverage is token-weighted.</summary>
    public static ArticleDifficulty? Combine(IEnumerable<ArticleDifficulty> parts)
    {
        var dist = Enum.GetValues<JlptLevel>().ToDictionary(l => Wire.Name(l), _ => 0);
        var grammarDist = Enum.GetValues<JlptLevel>().ToDictionary(l => Wire.Name(l), _ => 0);
        int count = 0, grammarCount = 0, n = 0;
        double covered = 0;
        foreach (var d in parts)
        {
            n++;
            count += d.TokenCount;
            covered += d.Coverage * d.TokenCount;
            grammarCount += d.GrammarCount;
            foreach (var (k, v) in d.Distribution) if (dist.ContainsKey(k)) dist[k] += v;
            foreach (var (k, v) in d.GrammarDistribution ?? new Dictionary<string, int>()) if (grammarDist.ContainsKey(k)) grammarDist[k] += v;
        }
        if (n == 0) return null;
        var suggested = Suggest(dist, count);
        var grammarSuggested = Suggest(grammarDist, grammarCount);
        JlptLevel? overall = suggested is { } a && grammarSuggested is { } b ? (JlptLevel)Math.Max((int)a, (int)b) : suggested ?? grammarSuggested;
        return new ArticleDifficulty(count == 0 ? 0 : Math.Round(covered / count, 4), count, dist, suggested,
            grammarCount, grammarDist, grammarSuggested, overall);
    }

    /// <summary>
    /// Analyses a stored text source that is still pending (a part of an imported work) and saves it.
    /// <paramref name="src"/> must be tracked. No-op when it is already analysed.
    /// </summary>
    public async Task AnalyzePendingTextAsync(SourceRow src, CancellationToken ct)
    {
        if (src.Status != "pending" || src.ImagePath is not null) return;
        var sentences = await BuildSentencesAsync(src.Text, ct);
        var difficulty = Difficulty(await ApplyStatusesAsync(sentences, ct));
        src.Analysis = Store(sentences, null);
        src.Difficulty = JsonSerializer.Serialize(difficulty, KotobaJson.Options);
        src.DifficultyRank = DifficultyRank(difficulty);
        src.Status = "ready";
        src.Error = null;
        src.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Sort key for "difficulty" (easier first): overall level, then vocabulary coverage.</summary>
    public static double DifficultyRank(ArticleDifficulty d) =>
        ((d.OverallLevel ?? d.SuggestedLevel) is { } l ? (int)l : 6) + (1 - d.Coverage) * 0.99;

    public static SourceSummary Summary(SourceRow s, ArticleDifficulty? difficulty = null) => new(
        s.Id,
        Wire.ParseOrNull<SourceType>(s.Type) ?? SourceType.Text,
        s.Title,
        s.CreatedAt,
        s.CharCount,
        difficulty ?? (s.Difficulty is null ? null : JsonSerializer.Deserialize<ArticleDifficulty>(s.Difficulty, KotobaJson.Options)),
        s.ImagePath is not null);

    public static string Title(string text, string? title)
    {
        if (!string.IsNullOrWhiteSpace(title)) return title.Trim()[..Math.Min(title.Trim().Length, 200)];
        var firstLine = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        var si = new System.Globalization.StringInfo(firstLine);
        return si.LengthInTextElements > 30 ? si.SubstringByTextElements(0, 30) + "…" : firstLine;
    }

    /// <summary>Full Analysis of a stored source for the current user (also refreshes the stored difficulty snapshot).</summary>
    public async Task<Analysis> ToAnalysisAsync(SourceRow src, CancellationToken ct)
    {
        var stored = src.Analysis is null ? new StoredAnalysis([], null) : JsonSerializer.Deserialize<StoredAnalysis>(src.Analysis, KotobaJson.Options)!;
        if (stored.Sentences.Count > 0 && stored.GrammarVersion != grammar.Current.Version)
        {
            stored = stored with { Sentences = RedetectGrammar(src.Text, stored.Sentences), GrammarVersion = grammar.Current.Version };
            var storedJson = JsonSerializer.Serialize(stored, KotobaJson.Options);
            await db.Sources.Where(s => s.Id == src.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Analysis, storedJson), ct);
        }
        var sentences = await ApplyStatusesAsync(stored.Sentences, ct);
        var difficulty = Difficulty(sentences);
        var json = JsonSerializer.Serialize(difficulty, KotobaJson.Options);
        if (json != src.Difficulty)
        {
            var rank = DifficultyRank(difficulty);
            await db.Sources.Where(s => s.Id == src.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Difficulty, json).SetProperty(s => s.DifficultyRank, rank), ct);
        }
        return new Analysis
        {
            Source = Summary(src, difficulty),
            Text = src.Text,
            Sentences = sentences,
            Difficulty = difficulty,
            Image = stored.Image,
            Work = src.WorkId is { } workId ? await WorkPositionAsync(workId, src, ct) : null,
        };
    }

    private async Task<WorkPosition?> WorkPositionAsync(long workId, SourceRow src, CancellationToken ct)
    {
        var title = await db.Works.AsNoTracking().Where(w => w.Id == workId).Select(w => w.Title).FirstOrDefaultAsync(ct);
        if (title is null) return null;
        var index = src.WorkIndex ?? 0;
        var parts = db.Sources.AsNoTracking().Where(s => s.WorkId == workId);
        var count = await parts.CountAsync(ct);
        var prev = await parts.Where(s => s.WorkIndex < index).OrderByDescending(s => s.WorkIndex).Select(s => (long?)s.Id).FirstOrDefaultAsync(ct);
        var next = await parts.Where(s => s.WorkIndex > index).OrderBy(s => s.WorkIndex).Select(s => (long?)s.Id).FirstOrDefaultAsync(ct);
        return new WorkPosition(workId, title, src.Chapter, index, count, prev, next);
    }

    // ---- OCR → text and token boxes --------------------------------------------------------

    /// <summary>Joins OCR lines (already in reading order) with newlines and records each line's offsets.</summary>
    public static (string Text, List<OcrLine> Lines) JoinOcr(OcrResult ocr)
    {
        var sb = new StringBuilder();
        var lines = new List<OcrLine>();
        foreach (var l in ocr.Lines)
        {
            var text = l.Text.Trim();
            if (text.Length == 0) continue;
            if (sb.Length > 0) sb.Append('\n');
            var start = sb.Length;
            sb.Append(text);
            // Located character boxes only when they still match the (trimmed) text one to one.
            lines.Add(new OcrLine(l.Box, text, start, sb.Length, l.Vertical, l.Chars?.Count == text.Length ? l.Chars : null));
        }
        return (sb.ToString(), lines);
    }

    /// <summary>The part of a line quad covering characters [a, b) (fractions of the line), split along its long axis.</summary>
    public static double[][] SubQuad(OcrLine line, double a, double b) => OcrBoxes.SubQuad(line.Box, line.Vertical, a, b);

    /// <summary>
    /// Token boxes from the OCR lines a token overlaps: the located character boxes (merged per
    /// column / row) when the worker computed them, else an even split of the line box.
    /// </summary>
    public static List<Sentence> AttachBoxes(IReadOnlyList<Sentence> sentences, IReadOnlyList<OcrLine> lines)
    {
        List<double[][]>? BoxesFor(int start, int end)
        {
            List<double[][]>? boxes = null;
            foreach (var l in lines)
            {
                if (end <= l.Start || start >= l.End) continue;
                var from = Math.Max(start, l.Start) - l.Start;
                var to = Math.Min(end, l.End) - l.Start;
                (boxes ??= []).AddRange(OcrBoxes.ForChars(l.Box, l.Vertical, l.End - l.Start, l.Chars, from, to));
            }
            return boxes;
        }
        AnalyzedToken Attach(AnalyzedToken t) => t with
        {
            Boxes = t.Clickable ? BoxesFor(t.Start, t.End) : null,
            Parts = t.Parts?.Select(Attach).ToList(),
        };
        return sentences.Select(s => s with { Tokens = s.Tokens.Select(Attach).ToList() }).ToList();
    }
}
