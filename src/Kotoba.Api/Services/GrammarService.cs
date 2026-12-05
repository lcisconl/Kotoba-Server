using System.Text.Json;
using System.Text.Json.Serialization;
using Kotoba.Api.Infrastructure;
using Kotoba.Core;
using Kotoba.Core.Contracts;
using Kotoba.Data;
using Kotoba.Data.Jobs;
using Kotoba.Import;
using Kotoba.Text;
using Kotoba.Text.Grammar;
using Microsoft.EntityFrameworkCore;

namespace Kotoba.Api.Services;

public sealed record GrammarInfo(int Id, JlptLevel Level, string Pattern);

/// <summary>The detection rules of one grammar import. <see cref="Version"/> is null until the catalog is loaded.</summary>
public sealed class GrammarSnapshot(GrammarMatcher matcher, IReadOnlyDictionary<int, GrammarInfo> points, string? version)
{
    public static readonly GrammarSnapshot Empty = new(GrammarMatcher.Empty, new Dictionary<int, GrammarInfo>(), null);

    public GrammarMatcher Matcher { get; } = matcher;
    public IReadOnlyDictionary<int, GrammarInfo> Points { get; } = points;
    public string? Version { get; } = version;

    /// <summary>Grammar points in one sentence (statuses are filled in per user later).</summary>
    public List<GrammarHit> Detect(IReadOnlyList<Morpheme> morphs)
    {
        if (Matcher.Count == 0 || morphs.Count == 0) return [];
        var hits = new List<GrammarHit>();
        foreach (var m in Matcher.Match(morphs))
        {
            if (!Points.TryGetValue(m.GrammarId, out var p)) continue;
            hits.Add(new GrammarHit(p.Id, p.Level, p.Pattern, m.Spans.Select(s => new[] { s.Start, s.End }).ToList(),
                m.Display == GrammarDisplay.Panel ? GrammarHitDisplay.Panel : GrammarHitDisplay.Highlight, WordStatus.New, null));
        }
        return hits;
    }

    public static JlptLevel LevelOf(string level) => Wire.ParseOrNull<JlptLevel>(level) ?? JlptLevel.N1;

    /// <summary>N5 → 5 … N1 → 1 (the matcher prefers higher numbers, i.e. easier points, on ties).</summary>
    public static int Rank(JlptLevel level) => level switch { JlptLevel.N5 => 5, JlptLevel.N4 => 4, JlptLevel.N3 => 3, JlptLevel.N2 => 2, _ => 1 };
}

/// <summary>
/// Grammar detection rules loaded from grammar_points; reloaded within a minute after `import grammar`
/// (app_meta.grammar_imported_at changes), so the API needs no restart.
/// </summary>
public sealed class GrammarCatalogProvider(IServiceScopeFactory scopes, ILogger<GrammarCatalogProvider> logger) : BackgroundService
{
    private volatile GrammarSnapshot _current = GrammarSnapshot.Empty;
    private DateTimeOffset? _loadedStamp;

    public GrammarSnapshot Current => _current;

    public async Task<bool> ReloadIfChangedAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KotobaDb>();
        var stamp = await db.AppMeta.AsNoTracking().Where(m => m.Key == "grammar_imported_at").Select(m => (DateTimeOffset?)m.UpdatedAt).FirstOrDefaultAsync(ct);
        if (stamp is null || stamp == _loadedStamp) return false;

        var rows = await db.GrammarPoints.AsNoTracking().Where(g => !g.Retired)
            .Select(g => new { g.Id, g.Level, g.Pattern, g.Rules, g.Display }).ToListAsync(ct);
        var points = new Dictionary<int, GrammarInfo>();
        var patterns = new List<GrammarPattern>();
        foreach (var r in rows)
        {
            var level = GrammarSnapshot.LevelOf(r.Level);
            points[r.Id] = new GrammarInfo(r.Id, level, r.Pattern);
            var display = r.Display switch { "highlight" => GrammarDisplay.Highlight, "panel" => GrammarDisplay.Panel, "hidden" => GrammarDisplay.Hidden, _ => GrammarDisplay.Off };
            if (display == GrammarDisplay.Off) continue;
            foreach (var rule in GrammarCatalog.DeserializeRules(r.Rules))
                patterns.Add(new GrammarPattern(r.Id, GrammarSnapshot.Rank(level), rule, display));
        }
        _current = new GrammarSnapshot(new GrammarMatcher(patterns), points, stamp.Value.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        _loadedStamp = stamp;
        logger.LogInformation("Loaded {Points} grammar points ({Rules} detection rules)", points.Count, patterns.Count);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var warned = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReloadIfChangedAsync(stoppingToken);
                if (_loadedStamp is null && !warned)
                {
                    logger.LogWarning("Grammar not imported yet — run `import grammar`; grammar detection is off until then");
                    warned = true;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("Grammar catalog not loaded ({Message}); retrying", e.Message);
            }
            await Task.Delay(_loadedStamp is null ? TimeSpan.FromSeconds(10) : TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}

/// <summary>The grammar library: catalog browsing, adding points (with the sentence they came from), cards, AI sentence analysis.</summary>
public sealed class GrammarService(KotobaDb db, Mapper mapper, ISrsScheduler srs, TimeProvider clock)
{
    private static long Uid => UserContext.UserId ?? throw new ApiException(401, ErrorCodes.TokenExpired, "登录已过期");

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static readonly CardType[] DefaultCardTypes = [CardType.GrammarUsage, CardType.GrammarCloze];

    private sealed record StoredZh(string? Short, string? Long, string? Formation);
    private sealed record StoredExample(string Ja, string? En, int[][]? Spans);

    // ---- catalog ---------------------------------------------------------------------------

    public static GrammarPointDto Point(GrammarPointRow g)
    {
        var zh = g.Zh is null ? null : JsonSerializer.Deserialize<StoredZh>(g.Zh, Web);
        var examples = JsonSerializer.Deserialize<List<StoredExample>>(g.Examples, Web) ?? [];
        return new GrammarPointDto(
            g.Id, GrammarSnapshot.LevelOf(g.Level), g.Pattern, g.Romaji,
            new GrammarText(Blank(zh?.Short), g.ShortEn),
            new GrammarText(Blank(zh?.Long), g.LongEn),
            new GrammarText(Blank(zh?.Formation), g.Formation),
            g.ZhStatus == "pending",
            examples.Select(e => new GrammarSourceExample(e.Ja, e.En, e.Spans ?? [])).ToList(),
            g.Display is "highlight" or "panel",
            g.UpdatedAt);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>Short Chinese meaning for lists (null until translated).</summary>
    public static string? ShortZh(string? zhJson) => zhJson is null ? null : Blank(JsonSerializer.Deserialize<StoredZh>(zhJson, Web)?.Short);

    public async Task<Paged<GrammarListItemDto>> ListAsync(HttpRequest http, CancellationToken ct)
    {
        var q = http.Query;
        var points = db.GrammarPoints.AsNoTracking().Where(g => !g.Retired);
        if (Wire.TryParse<JlptLevel>(q["level"], out var level))
        {
            var l = Wire.Name(level);
            points = points.Where(g => g.Level == l);
        }
        var rows = await points.OrderByDescending(g => g.Level).ThenBy(g => g.SortOrder)
            .Select(g => new { g.Id, g.Level, g.Pattern, g.Romaji, g.ShortEn, g.Zh, g.Display }).ToListAsync(ct);
        var mine = (await db.UserGrammar.AsNoTracking().Where(u => u.DeletedAt == null).Select(u => new { u.Id, u.GrammarId, u.Status }).ToListAsync(ct))
            .GroupBy(u => u.GrammarId).ToDictionary(g => g.Key, g => g.First());

        var status = q["status"].FirstOrDefault();
        var text = q["q"].FirstOrDefault()?.Trim();
        var hira = string.IsNullOrEmpty(text) ? null : KanaUtil.ToHiragana(text).Replace(" ", "", StringComparison.Ordinal);
        var items = rows.Select(r =>
        {
            var m = mine.GetValueOrDefault(r.Id);
            return new GrammarListItemDto(r.Id, GrammarSnapshot.LevelOf(r.Level), r.Pattern, ShortZh(r.Zh), r.ShortEn, r.Display is "highlight" or "panel",
                m is null ? WordStatus.New : Wire.ParseOrNull<WordStatus>(m.Status) ?? WordStatus.Learning, m?.Id);
        }).Where(i => status switch
        {
            null or "" or "all" => true,
            "unlearned" => i.Status is WordStatus.New or WordStatus.Learning,
            "mine" => i.Status != WordStatus.New,
            _ => Wire.TryParse<WordStatus>(status, out var st) && i.Status == st,
        }).Where(i => hira is null
            || KanaUtil.ToHiragana(i.Pattern).Replace(" ", "", StringComparison.Ordinal).Contains(hira, StringComparison.Ordinal)
            || (i.MeaningZh?.Contains(text!, StringComparison.OrdinalIgnoreCase) ?? false)
            || (i.MeaningEn?.Contains(text!, StringComparison.OrdinalIgnoreCase) ?? false)
            || (rows.First(r => r.Id == i.Id).Romaji?.Contains(text!, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        var (offset, take) = Paging.Parse(q["cursor"], q["limit"], 50, 200);
        var page = items.Skip(offset).Take(take).ToList();
        return new Paged<GrammarListItemDto>(page, items.Count > offset + take ? Paging.Cursor(offset + take) : null);
    }

    private async Task<GrammarPointRow> PointRowAsync(int id, CancellationToken ct) =>
        await db.GrammarPoints.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id && !g.Retired, ct) ?? throw ApiException.NotFound("语法");

    public async Task<GrammarDetailDto> DetailAsync(int id, CancellationToken ct)
    {
        var point = await db.GrammarPoints.AsNoTracking().FirstOrDefaultAsync(g => g.Id == id, ct) ?? throw ApiException.NotFound("语法");
        var mine = await db.UserGrammar.AsNoTracking().FirstOrDefaultAsync(u => u.GrammarId == id && u.DeletedAt == null, ct);
        if (point.Retired && mine is null) throw ApiException.NotFound("语法");
        List<GrammarExampleDto> examples = [];
        List<CardDto> cards = [];
        if (mine is not null)
        {
            var rows = await db.GrammarExamples.AsNoTracking().Where(e => e.UserGrammarId == mine.Id && e.DeletedAt == null).OrderBy(e => e.Id).ToListAsync(ct);
            examples = await mapper.GrammarExamplesAsync(rows, ct);
            cards = (await db.Cards.AsNoTracking().Where(c => c.UserGrammarId == mine.Id && c.DeletedAt == null).OrderBy(c => c.Id).ToListAsync(ct)).Select(Mapper.Card).ToList();
        }
        return new GrammarDetailDto(Point(point), mine is null ? null : Mapper.UserGrammar(mine), examples, cards);
    }

    // ---- library ---------------------------------------------------------------------------

    public async Task<(UserGrammarDto Grammar, bool Created)> AddAsync(int grammarId, AddGrammarRequest req, CancellationToken ct)
    {
        var point = await PointRowAsync(grammarId, ct);
        var now = clock.GetUtcNow();
        var types = (req.CardTypes is { Count: > 0 } ? req.CardTypes : [.. DefaultCardTypes]).Distinct().ToList();
        if (types.Any(t => t is not (CardType.GrammarUsage or CardType.GrammarCloze))) throw ApiException.Validation("语法卡片类型只能是 grammar_usage 或 grammar_cloze");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await db.UserGrammar.AsTracking().FirstOrDefaultAsync(u => u.GrammarId == grammarId && u.DeletedAt == null, ct);
        var created = row is null;
        if (row is null)
        {
            row = new UserGrammarRow { UserId = Uid, GrammarId = grammarId, Status = "learning", CreatedAt = now, UpdatedAt = now };
            db.UserGrammar.Add(row);
            await db.SaveChangesAsync(ct);
        }
        else
        {
            // Adding again (also after "known"/"ignored") puts it back into study.
            row.Status = "learning";
            row.UpdatedAt = now;
        }

        var example = req.Sentence is null ? null : await AddExampleRowAsync(row, req.Sentence, now, ct);
        var existingTypes = await db.Cards.Where(c => c.UserGrammarId == row.Id && c.DeletedAt == null).Select(c => c.Type).ToListAsync(ct);
        // A cloze card needs a sentence with the pattern located in it.
        var clozeable = example is not null && example.Spans != "[]"
            || await db.GrammarExamples.AnyAsync(e => e.UserGrammarId == row.Id && e.DeletedAt == null && e.Spans != "[]", ct)
            || (JsonSerializer.Deserialize<List<StoredExample>>(point.Examples, Web) ?? []).Any(e => e.Spans is { Length: > 0 });
        foreach (var type in types)
        {
            var name = Wire.Name(type);
            if (existingTypes.Contains(name) || type == CardType.GrammarCloze && !clozeable) continue;
            var fresh = srs.NewCard(0, now);
            db.Cards.Add(new CardRow
            {
                UserId = Uid,
                UserGrammarId = row.Id,
                Type = name,
                DueAt = fresh.DueAt,
                State = (short)fresh.State,
                ScheduleStatus = fresh.ScheduleStatus,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (Mapper.UserGrammar(row), created);
    }

    private async Task<GrammarExampleRow?> AddExampleRowAsync(UserGrammarRow grammar, GrammarSentenceInput input, DateTimeOffset now, CancellationToken ct)
    {
        var text = (input.Text ?? "").Trim();
        if (text.Length == 0) return null;
        if (text.Length > 1000) throw ApiException.Validation("例句最多 1000 字");
        var spans = (input.Spans ?? []).Where(s => s is { Length: 2 } && s[0] >= 0 && s[1] > s[0] && s[1] <= text.Length).Take(8).ToArray();
        var hash = Mapper.TextHash(text);
        if (await db.GrammarExamples.AnyAsync(e => e.UserGrammarId == grammar.Id && e.DeletedAt == null && e.TextHash == hash, ct)) return null;
        var sourceId = input.SourceId is { } sid && await db.Sources.AnyAsync(x => x.Id == sid, ct) ? sid : (long?)null;
        var row = new GrammarExampleRow
        {
            UserId = Uid,
            UserGrammarId = grammar.Id,
            Text = text,
            TextHash = hash,
            Spans = JsonSerializer.Serialize(spans),
            SourceId = sourceId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.GrammarExamples.Add(row);
        await SentenceTranslationQueue.EnsureAsync(db, now, text, hash, force: false, ct);
        return row;
    }

    private async Task<UserGrammarRow> MineAsync(long id, CancellationToken ct) =>
        await db.UserGrammar.AsTracking().FirstOrDefaultAsync(u => u.Id == id && u.DeletedAt == null, ct) ?? throw ApiException.NotFound("语法");

    public async Task<UserGrammarDto> PatchAsync(long id, UserGrammarPatch patch, CancellationToken ct)
    {
        var row = await MineAsync(id, ct);
        if (patch.Status is { } st)
        {
            if (st == WordStatus.New) throw ApiException.Validation("status 只能是 learning、known 或 ignored");
            row.Status = Wire.Name(st);
        }
        if (patch.HasNote)
        {
            var note = patch.Note?.Trim();
            if (note?.Length > 2000) throw ApiException.Validation("笔记最多 2000 字");
            row.Note = string.IsNullOrEmpty(note) ? null : note;
        }
        row.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return Mapper.UserGrammar(row);
    }

    public async Task DeleteAsync(long id, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.UserGrammar.Where(u => u.Id == id && u.DeletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, now).SetProperty(x => x.UpdatedAt, now), ct);
        if (n == 0) throw ApiException.NotFound("语法");
        await db.Cards.Where(c => c.UserGrammarId == id && c.DeletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.DeletedAt, now).SetProperty(c => c.UpdatedAt, now), ct);
        await db.GrammarExamples.Where(e => e.UserGrammarId == id && e.DeletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, now).SetProperty(e => e.UpdatedAt, now), ct);
        await tx.CommitAsync(ct);
    }

    public async Task<GrammarExampleDto> AddExampleAsync(long id, GrammarSentenceInput input, CancellationToken ct)
    {
        var row = await MineAsync(id, ct);
        var now = clock.GetUtcNow();
        var example = await AddExampleRowAsync(row, input, now, ct);
        if (example is null)
        {
            var hash = Mapper.TextHash((input.Text ?? "").Trim());
            var existing = await db.GrammarExamples.AsNoTracking().FirstOrDefaultAsync(e => e.UserGrammarId == id && e.TextHash == hash && e.DeletedAt == null, ct)
                ?? throw ApiException.Validation("例句不能为空");
            return (await mapper.GrammarExamplesAsync([existing], ct))[0];
        }
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return (await mapper.GrammarExamplesAsync([example], ct))[0];
    }

    public async Task DeleteExampleAsync(long exampleId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var n = await db.GrammarExamples.Where(e => e.Id == exampleId && e.DeletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, now).SetProperty(e => e.UpdatedAt, now), ct);
        if (n == 0) throw ApiException.NotFound("例句");
    }

    /// <summary>Every grammar point of a level known (creates library rows without cards).</summary>
    public async Task<MarkKnownResult> MarkKnownAsync(JlptLevel level, CancellationToken ct)
    {
        if (level == JlptLevel.Beyond) throw ApiException.Validation("level 必须是 N5–N1");
        var l = Wire.Name(level);
        var ids = await db.GrammarPoints.AsNoTracking().Where(g => g.Level == l && !g.Retired).Select(g => g.Id).ToListAsync(ct);
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var mine = (await db.UserGrammar.AsTracking().Where(u => u.DeletedAt == null && ids.Contains(u.GrammarId)).ToListAsync(ct))
            .GroupBy(u => u.GrammarId).ToDictionary(g => g.Key, g => g.First());
        int created = 0, updated = 0;
        foreach (var id in ids)
        {
            if (mine.TryGetValue(id, out var row))
            {
                if (row.Status == "known") continue;
                row.Status = "known";
                row.UpdatedAt = now;
                updated++;
            }
            else
            {
                db.UserGrammar.Add(new UserGrammarRow { UserId = Uid, GrammarId = id, Status = "known", CreatedAt = now, UpdatedAt = now });
                created++;
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new MarkKnownResult(created, updated);
    }

    // ---- AI sentence analysis ----------------------------------------------------------------

    public const int ExplainMaxLength = 300;

    public sealed record StoredExplanation(string? Translation, List<StoredExplainedPoint> Points);
    public sealed record StoredExplainedPoint(int GrammarId, string Note);

    /// <summary>Queues (or returns the cached) local-LLM grammar analysis of one sentence. Poll by posting again.</summary>
    public async Task<SentenceExplanationDto> ExplainAsync(ExplainSentenceRequest req, CancellationToken ct)
    {
        var text = (req.Text ?? "").Trim();
        if (text.Length == 0) throw ApiException.Validation("句子不能为空");
        if (text.Length > ExplainMaxLength) throw ApiException.Validation($"句子最多 {ExplainMaxLength} 字");
        var hash = Mapper.TextHash(text);
        var now = clock.GetUtcNow();
        var queued = await db.Database.ExecuteSqlInterpolatedAsync($"""
            insert into sentence_explanations (text_hash, text, status, created_at, updated_at) values ({hash}, {text}, 'pending', {now}, {now})
            on conflict (text_hash) do update set status = 'pending', error = null, updated_at = {now}
            where sentence_explanations.status = 'failed'
            """, ct);
        if (queued > 0)
        {
            JobQueue.Enqueue(db, new JobRequest(Queues.Llm, JobTypes.SentenceExplain,
                KotobaJson.ToElement(new { hash = Convert.ToHexString(hash) }), Priority: 10, UserId: Uid, MaxAttempts: 2));
            await db.SaveChangesAsync(ct);
        }
        var row = await db.SentenceExplanations.AsNoTracking().FirstAsync(e => e.TextHash == hash, ct);
        return await ExplanationAsync(row, ct);
    }

    private async Task<SentenceExplanationDto> ExplanationAsync(SentenceExplanationRow row, CancellationToken ct)
    {
        var status = Wire.ParseOrNull<AiStatus>(row.Status) ?? AiStatus.Pending;
        if (status != AiStatus.Done || row.Result is null) return new SentenceExplanationDto(status, null, [], status == AiStatus.Failed ? row.Error : null);
        var result = JsonSerializer.Deserialize<StoredExplanation>(row.Result, Web) ?? new StoredExplanation(null, []);
        var ids = result.Points.Select(p => p.GrammarId).Distinct().ToList();
        var known = await db.GrammarPoints.AsNoTracking().Where(g => ids.Contains(g.Id)).Select(g => new { g.Id, g.Level, g.Pattern }).ToListAsync(ct);
        var points = result.Points.Select(p => known.FirstOrDefault(k => k.Id == p.GrammarId) is { } k
            ? new ExplainedPoint(k.Id, GrammarSnapshot.LevelOf(k.Level), k.Pattern, p.Note) : null).OfType<ExplainedPoint>().ToList();
        return new SentenceExplanationDto(AiStatus.Done, result.Translation, points, null);
    }
}

// ---- LLM jobs -----------------------------------------------------------------------------------

/// <summary>Translates a grammar point's English short/long explanation and formation into Chinese.</summary>
public sealed class GrammarTranslateHandler(KotobaDb db, ILlmClient llm) : IJobHandler
{
    public string Type => JobTypes.GrammarZh;

    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {"type":"object","properties":{"short":{"type":"string"},"long":{"type":"string"},"formation":{"type":"string"}},
         "required":["short","long","formation"],"additionalProperties":false}
        """).RootElement.Clone();

    private sealed record Result(string? Short, string? Long, string? Formation);

    public async Task HandleAsync(JobContext job, CancellationToken ct)
    {
        var id = job.Payload.GetProperty("grammarId").GetInt32();
        var g = await db.GrammarPoints.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (g is null || g.ZhStatus == "done") return;
        try
        {
            var system = "你是日语语法教材的译者。把英文写的日语语法说明翻译成简体中文：日语部分（假名、汉字、例词）保持原样不译，术语用中国日语教材的常用说法（如“动词ます形”“て形”“辞书形”“い形容词”“な形容词”），简洁准确，不要增加内容。";
            var user = $"语法：{g.Pattern}\n接续：{g.Formation}\n简要说明：{g.ShortEn}\n详细说明：{g.LongEn}\n请输出 JSON：{{\"short\": \"简要说明的译文（一句）\", \"long\": \"详细说明的译文\", \"formation\": \"接续的译文\"}}";
            var json = await llm.CompleteJsonAsync(system, user, Schema, ct, maxTokens: 1200);
            var r = JsonSerializer.Deserialize<Result>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (string.IsNullOrWhiteSpace(r?.Short)) throw new InvalidOperationException("empty translation");
            var zh = JsonSerializer.Serialize(new { @short = r.Short.Trim(), @long = r.Long?.Trim(), formation = r.Formation?.Trim() });
            var now = DateTimeOffset.UtcNow;
            await db.GrammarPoints.Where(x => x.Id == id)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Zh, zh).SetProperty(x => x.ZhStatus, "done").SetProperty(x => x.UpdatedAt, now), ct);
        }
        catch (Exception e) when (job.IsLastAttempt && e is not OperationCanceledException)
        {
            await db.GrammarPoints.Where(x => x.Id == id)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.ZhStatus, "failed").SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), CancellationToken.None);
            throw;
        }
    }
}

/// <summary>
/// AI grammar analysis of one sentence: the LLM picks the points used from a candidate list built
/// from our catalog (detected points first, then points whose anchor words occur in the sentence),
/// so it can only answer with ids that exist; it also translates the sentence.
/// </summary>
public sealed class SentenceExplainHandler(KotobaDb db, ILlmClient llm, ITextAnalyzer analyzer, GrammarCatalogProvider catalog) : IJobHandler
{
    public string Type => JobTypes.SentenceExplain;

    private const int MaxCandidates = 30;

    private sealed record LlmPoint(int Id, string Note);
    private sealed record LlmResult(string? Translation, List<LlmPoint>? Points);

    public async Task HandleAsync(JobContext job, CancellationToken ct)
    {
        var hash = Convert.FromHexString(job.Payload.GetProperty("hash").GetString() ?? throw new PermanentJobFailure("bad payload"));
        var row = await db.SentenceExplanations.AsNoTracking().FirstOrDefaultAsync(e => e.TextHash == hash, ct);
        if (row is null || row.Status == "done") return;
        try
        {
            var candidates = await CandidatesAsync(row.Text, ct);
            var list = string.Join('\n', candidates.Select(c => $"{c.Id}: {c.Pattern}（{c.Level}）— {c.Meaning}"));
            var schema = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["translation"] = new { type = "string" },
                    ["points"] = new
                    {
                        type = "array",
                        maxItems = 8,
                        items = new
                        {
                            type = "object",
                            properties = new Dictionary<string, object>
                            {
                                ["id"] = candidates.Count > 0 ? new { type = "integer", @enum = candidates.Select(c => c.Id).ToArray() } : new { type = "integer" },
                                ["note"] = new { type = "string" },
                            },
                            required = new[] { "id", "note" },
                            additionalProperties = false,
                        },
                    },
                },
                required = new[] { "translation", "points" },
                additionalProperties = false,
            })).RootElement.Clone();
            var system = "你是日语语法老师。先把日语句子翻译成简体中文；再从给出的候选语法列表中选出这句话里实际用到的语法点（只能用列表里的 id，列表里没有用到的就不要选），并用一句中文说明它在本句中的意思或作用。";
            var user = $"句子：{row.Text}\n候选语法：\n{(list.Length > 0 ? list : "（无）")}\n请输出 JSON：{{\"translation\": \"译文\", \"points\": [{{\"id\": 编号, \"note\": \"说明\"}}]}}";
            var json = await llm.CompleteJsonAsync(system, user, schema, ct, maxTokens: 900);
            var r = JsonSerializer.Deserialize<LlmResult>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var allowed = candidates.Select(c => c.Id).ToHashSet();
            var points = (r?.Points ?? []).Where(p => allowed.Contains(p.Id) && !string.IsNullOrWhiteSpace(p.Note))
                .DistinctBy(p => p.Id).Select(p => new GrammarService.StoredExplainedPoint(p.Id, p.Note.Trim())).ToList();
            var result = JsonSerializer.Serialize(new GrammarService.StoredExplanation(r?.Translation?.Trim(), points), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var now = DateTimeOffset.UtcNow;
            await db.SentenceExplanations.Where(e => e.TextHash == hash)
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.Result, result).SetProperty(e => e.Status, "done").SetProperty(e => e.Error, (string?)null).SetProperty(e => e.UpdatedAt, now), ct);
        }
        catch (Exception e) when (job.IsLastAttempt && e is not OperationCanceledException)
        {
            await db.SentenceExplanations.Where(x => x.TextHash == hash)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "failed").SetProperty(x => x.Error, e.Message).SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), CancellationToken.None);
            throw;
        }
    }

    private sealed record Candidate(int Id, string Level, string Pattern, string Meaning);

    private async Task<List<Candidate>> CandidatesAsync(string text, CancellationToken ct)
    {
        var snapshot = catalog.Current;
        var analysis = analyzer.Analyze(text);
        var detected = analysis.Sentences.SelectMany(s => snapshot.Detect(s.Morphemes ?? [])).Select(h => h.GrammarId).ToList();
        var lemmas = analysis.Sentences.SelectMany(s => s.Morphemes ?? []).Select(m => m.Lemma).ToHashSet(StringComparer.Ordinal);
        var hira = KanaUtil.ToHiragana(text);

        var rows = await db.GrammarPoints.AsNoTracking().Where(g => !g.Retired)
            .Select(g => new { g.Id, g.Level, g.Pattern, g.ShortEn, g.Zh, g.Rules, g.RuleStatus }).ToListAsync(ct);
        var related = new List<int>();
        foreach (var g in rows)
        {
            if (detected.Contains(g.Id)) continue;
            // Undetectable points whose Japanese anchor occurs in the sentence, and rules whose first word occurs.
            var anchors = GrammarRuleBuilder.ParseTitle(g.Pattern).SelectMany(t => t.Segments).Select(s => s.Replace(" ", "", StringComparison.Ordinal)).Where(s => s.Length >= 2);
            var anchorHit = anchors.Any(a => text.Contains(a, StringComparison.Ordinal) || hira.Contains(KanaUtil.ToHiragana(a), StringComparison.Ordinal));
            var lemmaHit = GrammarCatalog.DeserializeRules(g.Rules).Any(r => r.Segments.FirstOrDefault()?.Elements.FirstOrDefault()?.Lemma is { } l && l.Any(x => x.Length >= 2 && lemmas.Contains(x)));
            if (anchorHit || lemmaHit) related.Add(g.Id);
        }
        var byId = rows.ToDictionary(r => r.Id);
        return detected.Distinct().Concat(related).Take(MaxCandidates).Select(id =>
        {
            var r = byId[id];
            return new Candidate(id, r.Level, r.Pattern, GrammarService.ShortZh(r.Zh) ?? r.ShortEn ?? "");
        }).ToList();
    }
}
