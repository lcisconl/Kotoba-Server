using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kotoba.Api.Infrastructure;
using Kotoba.Core;
using Kotoba.Core.Contracts;
using Kotoba.Data;
using Kotoba.Text;
using Microsoft.EntityFrameworkCore;

namespace Kotoba.Api.Services;

/// <summary>llama.cpp server (OpenAI-compatible /v1/chat/completions) with json_schema output. Calls are serialized.</summary>
public sealed class LlamaClient(HttpClient http, KotobaOptions options) : ILlmClient
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public async Task<string> CompleteJsonAsync(string system, string user, JsonElement schema, CancellationToken ct, int maxTokens = 400)
    {
        var body = new
        {
            model = options.LlmModel,
            temperature = 0.2,
            max_tokens = maxTokens,
            messages = new object[] { new { role = "system", content = system }, new { role = "user", content = user } },
            response_format = new { type = "json_schema", json_schema = new { name = "result", strict = true, schema } },
        };
        await Gate.WaitAsync(ct);
        try
        {
            using var res = await http.PostAsJsonAsync($"{options.LlmUrl.TrimEnd('/')}/v1/chat/completions", body, ct);
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "{}";
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            using var res = await http.GetAsync($"{options.LlmUrl.TrimEnd('/')}/health", cts.Token);
            return res.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}

/// <summary>VOICEVOX engine client: /speakers, /audio_query, /mora_pitch, /synthesis. Calls are serialized.</summary>
public sealed class VoicevoxClient(HttpClient http, KotobaOptions options) : ITtsClient
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private string Base => options.VoicevoxUrl.TrimEnd('/');

    public async Task<IReadOnlyList<TtsVoice>> GetVoicesAsync(CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await http.GetStringAsync($"{Base}/speakers", ct));
        var voices = new List<TtsVoice>();
        foreach (var sp in doc.RootElement.EnumerateArray())
        {
            var name = sp.GetProperty("name").GetString() ?? "";
            foreach (var st in sp.GetProperty("styles").EnumerateArray())
            {
                if (st.TryGetProperty("type", out var type) && type.GetString() is { } t && t != "talk") continue;
                voices.Add(new TtsVoice(st.GetProperty("id").GetInt32(), name, st.GetProperty("name").GetString() ?? ""));
            }
        }
        return voices;
    }

    public async Task<byte[]> SynthesizeAsync(string text, int voiceId, string? reading, IReadOnlyList<int>? pitch, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var queryText = reading ?? text;
            using var q = await http.PostAsync($"{Base}/audio_query?text={Uri.EscapeDataString(queryText)}&speaker={voiceId}", null, ct);
            q.EnsureSuccessStatusCode();
            var query = JsonNode.Parse(await q.Content.ReadAsStringAsync(ct))!.AsObject();
            if (reading is not null && pitch is { Count: > 0 } && query["accent_phrases"] is JsonArray phrases && phrases.Count == 1)
            {
                var phrase = phrases[0]!.AsObject();
                var moras = phrase["moras"]?.AsArray().Count ?? 0;
                var accent = pitch[0] == 0 ? moras : pitch[0];
                if (accent >= 1 && accent <= moras)
                {
                    phrase["accent"] = accent;
                    var content = new StringContent(phrases.ToJsonString(), Encoding.UTF8, "application/json");
                    using var mp = await http.PostAsync($"{Base}/mora_pitch?speaker={voiceId}", content, ct);
                    if (mp.IsSuccessStatusCode) query["accent_phrases"] = JsonNode.Parse(await mp.Content.ReadAsStringAsync(ct));
                }
            }
            var body = new StringContent(query.ToJsonString(), Encoding.UTF8, "application/json");
            using var s = await http.PostAsync($"{Base}/synthesis?speaker={voiceId}", body, ct);
            s.EnsureSuccessStatusCode();
            return await s.Content.ReadAsByteArrayAsync(ct);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            using var res = await http.GetAsync($"{Base}/version", cts.Token);
            return res.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}

/// <summary>WAV cache on disk keyed by SHA-256 of (voice, text, reading, pitch).</summary>
public sealed class TtsService(ITtsClient tts, KotobaOptions options, ILogger<TtsService> logger)
{
    public async Task<byte[]> GetAsync(string text, int voiceId, string? reading, IReadOnlyList<int>? pitch, CancellationToken ct)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"v2|{voiceId}|{text}|{reading}|{string.Join(',', pitch ?? [])}"))).ToLowerInvariant();
        var dir = Path.Combine(options.Audio, key[..2]);
        var path = Path.Combine(dir, key + ".wav");
        if (File.Exists(path)) return await File.ReadAllBytesAsync(path, ct);
        byte[] wav;
        try
        {
            wav = await tts.SynthesizeAsync(text, voiceId, reading, pitch, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("VOICEVOX unavailable: {Message}", e.Message);
            throw new ApiException(503, ErrorCodes.TtsUnavailable, "语音合成服务不可用");
        }
        Directory.CreateDirectory(dir);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllBytesAsync(tmp, wav, ct);
        File.Move(tmp, path, overwrite: true);
        return wav;
    }
}

// ---- job handlers (queue 'llm' and 'general') ---------------------------------------------

public sealed class AiGlossHandler(KotobaDb db, ILlmClient llm) : IJobHandler
{
    public string Type => JobTypes.AiGloss;

    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {"type":"object","properties":{"zh":{"type":"array","items":{"type":"string"},"minItems":1,"maxItems":4}},"required":["zh"],"additionalProperties":false}
        """).RootElement.Clone();

    public async Task HandleAsync(JobContext job, CancellationToken ct)
    {
        var c = job.Payload.Deserialize<AiGlossContext>(KotobaJson.Options) ?? throw new PermanentJobFailure("bad payload");
        var reading = KanaUtil.ToHiragana(c.Reading);
        try
        {
            var system = "你是日汉词典编辑。给出日语词语最常用的简体中文释义，每条释义简短（2–8 个汉字），不要解释，不要罗马音。";
            var user = new StringBuilder();
            user.Append("词语：").Append(c.Lemma).Append("\n读音：").Append(reading);
            if (c.Pos is not null) user.Append("\n词性：").Append(c.Pos);
            if (c.English.Count > 0) user.Append("\n英文释义：").Append(string.Join("; ", c.English));
            if (!string.IsNullOrWhiteSpace(c.Sentence)) user.Append("\n例句：").Append(c.Sentence);
            user.Append("\n请输出 JSON：{\"zh\": [\"释义1\", …]}");
            var json = await llm.CompleteJsonAsync(system, user.ToString(), Schema, ct);
            var zh = ParseList(json);
            if (zh.Count == 0) throw new InvalidOperationException("empty gloss");
            var now = DateTimeOffset.UtcNow;
            await db.AiGlosses.Where(a => a.Lemma == c.Lemma && a.Reading == reading)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.Zh, zh.ToArray()).SetProperty(a => a.Status, "done").SetProperty(a => a.Error, (string?)null).SetProperty(a => a.UpdatedAt, now), ct);
        }
        catch (Exception e) when (job.IsLastAttempt && e is not OperationCanceledException)
        {
            var now = DateTimeOffset.UtcNow;
            await db.AiGlosses.Where(a => a.Lemma == c.Lemma && a.Reading == reading)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.Status, "failed").SetProperty(a => a.Error, e.Message).SetProperty(a => a.UpdatedAt, now), CancellationToken.None);
            throw;
        }
    }

    internal static List<string> ParseList(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("zh", out var zh) || zh.ValueKind != JsonValueKind.Array) return [];
        return zh.EnumerateArray().Select(x => x.GetString()?.Trim() ?? "").Where(x => x.Length is > 0 and <= 40).Distinct().Take(4).ToList();
    }
}

public sealed class TranslateHandler(KotobaDb db, ILlmClient llm) : IJobHandler
{
    public string Type => JobTypes.Translate;

    private static readonly JsonElement Schema = JsonDocument.Parse("""
        {"type":"object","properties":{"zh":{"type":"string"}},"required":["zh"],"additionalProperties":false}
        """).RootElement.Clone();

    public async Task HandleAsync(JobContext job, CancellationToken ct)
    {
        var hex = job.Payload.GetProperty("hash").GetString() ?? throw new PermanentJobFailure("bad payload");
        var hash = Convert.FromHexString(hex);
        var row = await db.SentenceTranslations.AsNoTracking().FirstOrDefaultAsync(t => t.TextHash == hash, ct);
        if (row is null || row.Status == "done") return;
        try
        {
            var json = await llm.CompleteJsonAsync(
                "你是专业的日译中译者。把日语句子准确、自然地翻译成简体中文，只输出译文。",
                $"日语：{row.Text}\n请输出 JSON：{{\"zh\": \"译文\"}}", Schema, ct);
            using var doc = JsonDocument.Parse(json);
            var zh = doc.RootElement.GetProperty("zh").GetString()?.Trim();
            if (string.IsNullOrEmpty(zh)) throw new InvalidOperationException("empty translation");
            var now = DateTimeOffset.UtcNow;
            await db.SentenceTranslations.Where(t => t.TextHash == hash)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.Zh, zh).SetProperty(t => t.Status, "done").SetProperty(t => t.Error, (string?)null).SetProperty(t => t.UpdatedAt, now), ct);
        }
        catch (Exception e) when (job.IsLastAttempt && e is not OperationCanceledException)
        {
            var now = DateTimeOffset.UtcNow;
            await db.SentenceTranslations.Where(t => t.TextHash == hash)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, "failed").SetProperty(t => t.Error, e.Message).SetProperty(t => t.UpdatedAt, now), CancellationToken.None);
            throw;
        }
    }
}

/// <summary>After the worker stored the OCR result: tokenize the text, map tokens to boxes, mark the source ready.</summary>
public sealed class AnalyzeImageHandler(KotobaDb db, AnalysisService analysis) : IJobHandler
{
    public string Type => JobTypes.Analyze;

    public async Task HandleAsync(JobContext job, CancellationToken ct)
    {
        var sourceId = job.Payload.GetProperty("sourceId").GetInt64();
        var src = await db.Sources.AsTracking().FirstOrDefaultAsync(s => s.Id == sourceId, ct)
            ?? throw new PermanentJobFailure($"source {sourceId} not found");
        if (src.Ocr is null) throw new PermanentJobFailure("no OCR result");
        try
        {
            var ocr = JsonSerializer.Deserialize<OcrResult>(src.Ocr, KotobaJson.Options)!;
            var (text, lines) = AnalysisService.JoinOcr(ocr, manga: src.OcrMode == "manga");
            var sentences = AnalysisService.AttachBoxes(await analysis.BuildSentencesAsync(text, ct), lines);
            var difficulty = AnalysisService.Difficulty(await analysis.ApplyStatusesAsync(sentences, ct));
            src.Text = text;
            src.CharCount = text.Length;
            src.Analysis = analysis.Store(sentences, new AnalysisImage(ocr.Width, ocr.Height, lines));
            src.Difficulty = JsonSerializer.Serialize(difficulty, KotobaJson.Options);
            src.DifficultyRank = AnalysisService.DifficultyRank(difficulty);
            src.Status = "ready";
            src.Error = null;
            src.UpdatedAt = DateTimeOffset.UtcNow;
            if (string.IsNullOrWhiteSpace(src.Title) || src.Title == "图片") src.Title = AnalysisService.Title(text, null) is { Length: > 0 } t ? t : "图片";
            await db.SaveChangesAsync(ct);
        }
        catch (Exception e) when (job.IsLastAttempt && e is not OperationCanceledException)
        {
            await db.Sources.Where(s => s.Id == sourceId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, "failed").SetProperty(s => s.Error, e.Message), CancellationToken.None);
            throw;
        }
    }
}

/// <summary>
/// JMdict headwords for the long-unit merger, loaded from the database in the background. Reloaded
/// whenever a dictionary import finishes (<c>app_meta.dictionary_imported_at</c> changes), so starting
/// the API before the first import, or re-importing while it runs, needs no restart.
/// </summary>
public sealed class HeadwordIndexProvider(IServiceScopeFactory scopes, ILogger<HeadwordIndexProvider> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    private volatile IHeadwordIndex _index = EmptyHeadwordIndex.Instance;
    private DateTimeOffset? _loadedImportStamp;

    public IHeadwordIndex Current => _index;

    /// <summary>Reloads when the dictionaries were (re)imported since the last load. Returns true when it reloaded.</summary>
    public async Task<bool> ReloadIfChangedAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KotobaDb>();
        var stamp = await db.AppMeta.AsNoTracking()
            .Where(m => m.Key == "dictionary_imported_at").Select(m => (DateTimeOffset?)m.UpdatedAt).FirstOrDefaultAsync(ct);
        if (stamp is null || stamp == _loadedImportStamp) return false;

        var index = new HeadwordIndex();
        var entries = await db.DictEntries.AsNoTracking().Select(e => new { e.JmdictId, e.Kanji, e.Kana }).ToListAsync(ct);
        foreach (var e in entries) index.Add(e.JmdictId, e.Kanji, e.Kana);
        _index = index;
        _loadedImportStamp = stamp;
        logger.LogInformation("Loaded {Count} JMdict headwords for long-unit merging (dictionaries imported {Stamp:u})", index.Count, stamp);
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
                if (_loadedImportStamp is null && !warned)
                {
                    logger.LogWarning("Dictionaries not imported yet — run `import all`; long-unit merging is off until then");
                    warned = true;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("Headword index not loaded ({Message}); retrying", e.Message);
            }
            await Task.Delay(_loadedImportStamp is null ? TimeSpan.FromSeconds(10) : PollInterval, stoppingToken);
        }
    }
}
