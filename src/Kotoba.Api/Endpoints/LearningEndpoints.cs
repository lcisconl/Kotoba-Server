using System.Security.Claims;
using System.Text.Json;
using Kotoba.Api.Infrastructure;
using Kotoba.Api.Services;
using Kotoba.Core;
using Kotoba.Core.Contracts;
using Kotoba.Data;
using Kotoba.Import;
using Kotoba.Text;
using Microsoft.EntityFrameworkCore;

namespace Kotoba.Api.Endpoints;

/// <summary>/words, /examples, /reviews, /sync, /levels, /tts, /export.</summary>
public static class LearningEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var words = api.MapGroup("/words").RequireAuthorization();

        words.MapPost("", async (AddWordRequest req, WordService svc, CancellationToken ct) =>
        {
            var (word, created) = await svc.AddAsync(req, ct);
            return created ? Results.Json(word, KotobaJson.Options, statusCode: 201) : Results.Ok(word);
        });
        words.MapGet("", (HttpRequest http, WordService svc, CancellationToken ct) => svc.ListAsync(http, ct));
        words.MapGet("/{id:long}", (long id, WordService svc, CancellationToken ct) => svc.DetailAsync(id, ct));
        words.MapPatch("/{id:long}", (long id, WordPatch patch, WordService svc, CancellationToken ct) => svc.PatchAsync(id, patch, ct));
        words.MapDelete("/{id:long}", async (long id, WordService svc, CancellationToken ct) =>
        {
            await svc.DeleteAsync(id, ct);
            return Results.NoContent();
        });
        words.MapPost("/{id:long}/examples", (long id, NewExampleRequest req, WordService svc, CancellationToken ct) => svc.AddExampleAsync(id, req, ct));
        words.MapPost("/mark-known", (MarkKnownRequest req, WordService svc, CancellationToken ct) =>
            svc.MarkKnownAsync(req.Level ?? throw ApiException.Validation("level 不能为空"), ct));

        var examples = api.MapGroup("/examples").RequireAuthorization();
        examples.MapPatch("/{id:long}", (long id, ExamplePatch patch, WordService svc, CancellationToken ct) => svc.PatchExampleAsync(id, patch, ct));
        examples.MapPost("/{id:long}/translate", (long id, WordService svc, CancellationToken ct) => svc.RetranslateAsync(id, ct));
        examples.MapDelete("/{id:long}", async (long id, WordService svc, CancellationToken ct) =>
        {
            await svc.DeleteExampleAsync(id, ct);
            return Results.NoContent();
        });

        var reviews = api.MapGroup("/reviews").RequireAuthorization();
        reviews.MapGet("/due", (HttpRequest http, ReviewService svc, CancellationToken ct) => svc.DueAsync(http, ct));
        reviews.MapGet("/stats", (int? days, ReviewService svc, CancellationToken ct) => svc.StatsAsync(days ?? 30, ct));
        api.MapPost("/sync", (SyncRequest req, ReviewService svc, CancellationToken ct) => svc.SyncAsync(req, ct)).RequireAuthorization();

        var levels = api.MapGroup("/levels").RequireAuthorization();
        levels.MapGet("/progress", async (KotobaDb db, CancellationToken ct) =>
        {
            var totals = await db.JlptWords.AsNoTracking().GroupBy(j => j.Level).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
            var mine = await (from w in db.Words.AsNoTracking()
                              join j in db.JlptWords.AsNoTracking() on w.JmdictId equals j.JmdictId
                              where w.DeletedAt == null
                              select new { j.Level, w.Status, w.JmdictId }).Distinct().ToListAsync(ct);
            var grammarTotals = await db.GrammarPoints.AsNoTracking().Where(g => !g.Retired).GroupBy(g => g.Level).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
            var myGrammar = await (from u in db.UserGrammar.AsNoTracking()
                                   join g in db.GrammarPoints.AsNoTracking() on u.GrammarId equals g.Id
                                   where u.DeletedAt == null && !g.Retired
                                   select new { g.Level, u.Status }).ToListAsync(ct);
            var result = new[] { JlptLevel.N5, JlptLevel.N4, JlptLevel.N3, JlptLevel.N2, JlptLevel.N1 }.Select(l =>
            {
                var name = Wire.Name(l);
                var rows = mine.Where(m => m.Level == name).ToList();
                var grammar = myGrammar.Where(g => g.Level == name).ToList();
                return new LevelProgressDto(l, totals.FirstOrDefault(t => t.Key == name)?.Count ?? 0,
                    rows.Select(r => r.JmdictId).Distinct().Count(), rows.Where(r => r.Status == "known").Select(r => r.JmdictId).Distinct().Count(),
                    grammarTotals.FirstOrDefault(t => t.Key == name)?.Count ?? 0, grammar.Count, grammar.Count(g => g.Status == "known"));
            });
            return Results.Ok(result);
        });

        levels.MapGet("/{level}/words", async (string level, string? status, string? cursor, string? limit, KotobaDb db, CancellationToken ct) =>
        {
            if (!Wire.TryParse<JlptLevel>(level, out var l) || l == JlptLevel.Beyond) throw ApiException.NotFound("等级");
            var name = Wire.Name(l);
            var unlearned = status != "all";
            var mine = db.Words.Where(w => w.DeletedAt == null && w.JmdictId != null).Select(w => w.JmdictId!.Value);
            var query = from j in db.JlptWords.AsNoTracking()
                        join e in db.DictEntries.AsNoTracking() on j.JmdictId equals e.JmdictId
                        where j.Level == name
                        select new { j.JmdictId, j.Kanji, j.Kana, e.Senses, e.FreqRank, InLibrary = mine.Contains(j.JmdictId) };
            if (unlearned) query = query.Where(x => !x.InLibrary);
            var (offset, take) = Paging.Parse(cursor, limit, 50, 200);
            var rows = await query.OrderBy(x => x.FreqRank == null).ThenBy(x => x.FreqRank).ThenBy(x => x.JmdictId).Skip(offset).Take(take + 1).ToListAsync(ct);
            var items = rows.Take(take).Select(x => new LevelWordDto(x.JmdictId, x.Kanji, x.Kana,
                DictionaryService.ShortZh(JsonSerializer.Deserialize<List<DictSense>>(x.Senses, KotobaJson.Options) ?? [], 3), x.FreqRank, x.InLibrary)).ToList();
            return Results.Ok(new Paged<LevelWordDto>(items, rows.Count > take ? Paging.Cursor(offset + take) : null));
        });

        var tts = api.MapGroup("/tts").RequireAuthorization();
        tts.MapGet("/voices", async (ITtsClient client, CancellationToken ct) =>
        {
            try { return Results.Ok(await client.GetVoicesAsync(ct)); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                throw new ApiException(503, ErrorCodes.TtsUnavailable, "语音合成服务不可用");
            }
        });
        tts.MapGet("/word/{id:long}", async (long id, KotobaDb db, DictionaryService dict, TtsService svc, CancellationToken ct) =>
        {
            var w = await db.Words.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct) ?? throw ApiException.NotFound("单词");
            var voice = (await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(ct))?.VoiceId ?? 3;
            var pitch = await dict.PitchAsync(w.Lemma, w.Reading, ct);
            return Results.File(await svc.GetAsync(w.Lemma, voice, w.Reading, pitch, ct), "audio/wav");
        });
        tts.MapGet("/example/{id:long}", async (long id, KotobaDb db, TtsService svc, CancellationToken ct) =>
        {
            var e = await db.Examples.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct) ?? throw ApiException.NotFound("例句");
            var voice = (await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(ct))?.VoiceId ?? 3;
            return Results.File(await svc.GetAsync(e.Text, voice, null, null, ct), "audio/wav");
        });
        tts.MapGet("/text", async (string? text, string? reading, int? voice, KotobaDb db, DictionaryService dict, TtsService svc, CancellationToken ct) =>
        {
            text = text?.Trim();
            if (string.IsNullOrEmpty(text) || text.Length > 200) throw ApiException.Validation("text 需为 1–200 字");
            var v = voice ?? (await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(ct))?.VoiceId ?? 3;
            var r = string.IsNullOrWhiteSpace(reading) ? null : KanaUtil.ToHiragana(reading.Trim());
            var pitch = r is null ? null : await dict.PitchAsync(text, r, ct);
            return Results.File(await svc.GetAsync(text, v, r, pitch, ct), "audio/wav");
        });

        var export = api.MapGroup("/export").RequireAuthorization();
        export.MapGet("/csv", async (KotobaDb db, Mapper mapper, CancellationToken ct) =>
            Results.File(CsvExporter.Write(await ExportWordsAsync(db, mapper, ct)), "text/csv; charset=utf-8", "kotoba-words.csv"));
        export.MapGet("/anki", async (KotobaDb db, Mapper mapper, CancellationToken ct) =>
            Results.File(AnkiPackageWriter.Write(await ExportWordsAsync(db, mapper, ct), DateTimeOffset.UtcNow), "application/octet-stream", "kotoba.apkg"));
    }

    private static async Task<List<ExportWord>> ExportWordsAsync(KotobaDb db, Mapper mapper, CancellationToken ct)
    {
        var rows = await db.Words.AsNoTracking().Where(w => w.DeletedAt == null).OrderBy(w => w.CreatedAt).ToListAsync(ct);
        var dtos = await mapper.WordsAsync(rows, ct);
        var exRows = await db.Examples.AsNoTracking().Where(e => e.DeletedAt == null).OrderBy(e => e.Id).ToListAsync(ct);
        var examples = (await mapper.ExamplesAsync(exRows, ct)).GroupBy(e => e.WordId).ToDictionary(g => g.Key, g => g.First());
        return dtos.Select(w =>
        {
            examples.TryGetValue(w.Id, out var ex);
            var meaning = w.CustomMeaning ?? string.Join("；", w.Meaning.Zh);
            return new ExportWord(w.Id, w.Lemma, w.Reading, Wire.Name(w.Pos), Wire.Name(w.Level), meaning, ex?.Text, ex?.Translation, w.Tags);
        }).ToList();
    }
}
