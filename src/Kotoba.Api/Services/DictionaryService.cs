using System.Text.Json;
using Kotoba.Api.Infrastructure;
using Kotoba.Core;
using Kotoba.Core.Contracts;
using Kotoba.Data;
using Kotoba.Data.Jobs;
using Kotoba.Import;
using Kotoba.Text;
using Microsoft.EntityFrameworkCore;

namespace Kotoba.Api.Services;

/// <summary>
/// Dictionary reads: JMdict entries with Tomoshi Chinese senses, the Chinese-Wiktionary supplement,
/// cached AI glosses (queued only when no dictionary has Chinese), kanji, Tatoeba examples and pitch.
/// </summary>
public sealed class DictionaryService(KotobaDb db)
{
    private const int AiGlossPriority = 10;

    public static List<DictSense> Senses(DictEntryRow e) =>
        JsonSerializer.Deserialize<List<DictSense>>(e.Senses, KotobaJson.Options) ?? [];

    public static bool HasZh(DictEntryRow e) => Senses(e).Any(s => s.Zh.Count > 0);

    /// <summary>Short Chinese glosses: the first one or two of each sense, at most <paramref name="max"/>.</summary>
    public static List<string> ShortZh(IEnumerable<DictSense> senses, int max = 4)
    {
        var outp = new List<string>();
        foreach (var s in senses)
        {
            foreach (var g in s.Zh.Take(2))
            {
                if (outp.Count >= max) return outp;
                if (!outp.Contains(g)) outp.Add(g);
            }
        }
        return outp;
    }

    /// <summary>All entries having <paramref name="headword"/> as a kanji or kana form.</summary>
    public async Task<List<DictEntryRow>> EntriesForAsync(string headword, CancellationToken ct)
    {
        var ids = db.DictHeadwords.Where(h => h.Headword == headword).Select(h => h.JmdictId);
        return await db.DictEntries.AsNoTracking().Where(e => ids.Contains(e.JmdictId)).ToListAsync(ct);
    }

    public async Task<Dictionary<string, List<DictEntryRow>>> EntriesForHeadwordsAsync(IReadOnlyCollection<string> headwords, CancellationToken ct)
    {
        var result = new Dictionary<string, List<DictEntryRow>>(StringComparer.Ordinal);
        if (headwords.Count == 0) return result;
        var list = headwords.Distinct().ToList();
        var pairs = await db.DictHeadwords.AsNoTracking().Where(h => list.Contains(h.Headword)).Select(h => new { h.Headword, h.JmdictId }).ToListAsync(ct);
        var ids = pairs.Select(p => p.JmdictId).Distinct().ToList();
        var entries = (await db.DictEntries.AsNoTracking().Where(e => ids.Contains(e.JmdictId)).ToListAsync(ct)).ToDictionary(e => e.JmdictId);
        foreach (var p in pairs)
        {
            if (!entries.TryGetValue(p.JmdictId, out var e)) continue;
            if (!result.TryGetValue(p.Headword, out var l)) result[p.Headword] = l = [];
            l.Add(e);
        }
        return result;
    }

    /// <summary>Orders candidate entries: reading match, then common, then frequency rank.</summary>
    public static List<DictEntryRow> Rank(IEnumerable<DictEntryRow> entries, string? reading)
    {
        var r = reading is null ? null : KanaUtil.ToHiragana(reading);
        return entries
            .OrderByDescending(e => r is not null && e.Kana.Any(k => KanaUtil.ToHiragana(k) == r))
            .ThenByDescending(e => e.Common)
            .ThenBy(e => e.FreqRank ?? int.MaxValue)
            .ThenBy(e => e.JmdictId)
            .ToList();
    }

    public static DictEntryRow? Best(IEnumerable<DictEntryRow>? entries, string? reading) =>
        entries is null ? null : Rank(entries, reading).FirstOrDefault();

    public async Task<int[]?> PitchAsync(string word, string reading, CancellationToken ct)
    {
        var r = KanaUtil.ToHiragana(reading);
        var row = await db.PitchAccents.AsNoTracking().FirstOrDefaultAsync(p => p.Word == word && p.Reading == r, ct)
            ?? await db.PitchAccents.AsNoTracking().FirstOrDefaultAsync(p => p.Word == r && p.Reading == r, ct);
        return row?.Accents;
    }

    private async Task<List<WiktionaryZh>> WiktionaryAsync(DictEntryRow e, CancellationToken ct)
    {
        var forms = e.Kanji.Concat(e.Kana).Distinct().ToList();
        var readings = e.Kana.Select(KanaUtil.ToHiragana).ToList();
        var rows = await db.WiktEntries.AsNoTracking().Where(w => forms.Contains(w.Word)).ToListAsync(ct);
        return rows
            .Where(w => w.Readings.Length == 0 || w.Readings.Any(readings.Contains) || e.Kanji.Length == 0)
            .Select(w => new WiktionaryZh(w.Pos, w.Glosses))
            .ToList();
    }

    public async Task<DictEntryDto> ToDtoAsync(DictEntryRow e, CancellationToken ct)
    {
        var head = e.Kanji.FirstOrDefault() ?? e.Kana.FirstOrDefault() ?? "";
        var reading = e.Kana.FirstOrDefault() ?? head;
        return new DictEntryDto
        {
            JmdictId = e.JmdictId,
            Kanji = e.Kanji,
            Kana = e.Kana,
            Common = e.Common,
            Senses = Senses(e),
            WiktionaryZh = await WiktionaryAsync(e, ct),
            Pitch = await PitchAsync(head, reading, ct),
            Level = Wire.ParseOrNull<JlptLevel>(e.Level),
            LevelEstimated = e.LevelEstimated,
            DifficultyScore = e.DifficultyScore,
        };
    }

    public async Task<List<KanjiInfo>> KanjiAsync(string lemma, CancellationToken ct)
    {
        var chars = DictionaryImporter.EnumerateKanji(lemma).Distinct().ToList();
        if (chars.Count == 0) return [];
        var rows = await db.Kanji.AsNoTracking().Where(k => chars.Contains(k.Literal)).ToDictionaryAsync(k => k.Literal, ct);
        return chars.Where(rows.ContainsKey).Select(c =>
        {
            var k = rows[c];
            return new KanjiInfo(k.Literal, k.OnYomi, k.KunYomi, k.Meanings, k.Grade, k.Strokes, k.Freq, k.JlptOld, k.Radicals);
        }).ToList();
    }

    public async Task<List<TatoebaExample>> ExamplesAsync(string lemma, string? reading, CancellationToken ct, int limit = 5)
    {
        var r = reading is null ? null : KanaUtil.ToHiragana(reading);
        var ids = db.TatoebaIndex.Where(t => t.Lemma == lemma && (r == null || t.Reading == r)).Select(t => t.JaId);
        return await db.TatoebaPairs.AsNoTracking().Where(p => ids.Contains(p.JaId))
            .OrderBy(p => p.Ja.Length).ThenBy(p => p.JaId).Take(limit)
            .Select(p => new TatoebaExample(p.Ja, p.Zh)).ToListAsync(ct);
    }

    /// <summary>
    /// When no dictionary has Chinese for the word, makes sure an AI gloss exists or is queued.
    /// Returns (gloss, pending).
    /// </summary>
    public async Task<(AiGlossDto? Gloss, bool Pending)> AiGlossAsync(string lemma, string reading, bool enqueue, AiGlossContext context, CancellationToken ct)
    {
        reading = KanaUtil.ToHiragana(reading);
        var row = await db.AiGlosses.AsNoTracking().FirstOrDefaultAsync(a => a.Lemma == lemma && a.Reading == reading, ct);
        if (row?.Status == "done" && row.Zh.Length > 0) return (new AiGlossDto(row.Zh, row.UpdatedAt), false);
        if (row?.Status == "pending") return (null, true);
        if (!enqueue) return (null, false);
        if (row?.Status == "failed" && row.UpdatedAt > DateTimeOffset.UtcNow.AddHours(-1)) return (null, false);

        var now = DateTimeOffset.UtcNow;
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            insert into ai_glosses (lemma, reading, status, created_at, updated_at) values ({lemma}, {reading}, 'pending', {now}, {now})
            on conflict (lemma, reading) do update set status = 'pending', error = null, updated_at = {now}
            where ai_glosses.status = 'failed'
            """, ct);
        if (inserted > 0)
        {
            JobQueue.Enqueue(db, new JobRequest(Queues.Llm, JobTypes.AiGloss,
                KotobaJson.ToElement(context with { Lemma = lemma, Reading = reading }), Priority: AiGlossPriority, MaxAttempts: 3));
            await db.SaveChangesAsync(ct);
        }
        return (null, true);
    }

    public async Task<LookupResult> LookupAsync(string lemma, string? reading, bool generate, CancellationToken ct)
    {
        var ranked = Rank(await EntriesForAsync(lemma, ct), reading).Take(6).ToList();
        var entries = new List<DictEntryDto>();
        foreach (var e in ranked) entries.Add(await ToDtoAsync(e, ct));
        var hasZh = entries.Any(e => e.Senses.Any(s => s.Zh.Count > 0) || e.WiktionaryZh.Count > 0);

        AiGlossDto? gloss = null;
        var pending = false;
        if (!hasZh)
        {
            var effectiveReading = reading ?? entries.FirstOrDefault()?.Kana.FirstOrDefault() ?? lemma;
            // Proper-noun heuristic (the lookup has no POS): an unknown, katakana-only word is most
            // likely a name, so it is only generated on request (?generate=true).
            var likelyName = entries.Count == 0 && KanaUtil.IsAllKana(lemma) && lemma.Any(KanaUtil.IsKatakana);
            var context = new AiGlossContext(lemma, effectiveReading, null, null,
                entries.FirstOrDefault()?.Senses.SelectMany(s => s.En).Take(6).ToList() ?? []);
            (gloss, pending) = await AiGlossAsync(lemma, effectiveReading, generate || !likelyName, context, ct);
        }
        return new LookupResult(entries, gloss, pending, await KanjiAsync(lemma, ct), await ExamplesAsync(lemma, reading, ct));
    }

    public async Task<List<DictEntryDto>> SearchAsync(string q, int limit, CancellationToken ct)
    {
        q = q.Trim();
        if (q.Length == 0) return [];
        var variants = new[] { q, KanaUtil.ToHiragana(q) }.Distinct().ToList();
        var prefix1 = variants[0] + "%";
        var prefix2 = variants[^1] + "%";
        var ids = await db.DictHeadwords.AsNoTracking()
            .Where(h => EF.Functions.Like(h.Headword, prefix1) || EF.Functions.Like(h.Headword, prefix2))
            .Select(h => new { h.JmdictId, h.Headword })
            .OrderBy(h => h.Headword.Length).ThenBy(h => h.Headword).ThenBy(h => h.JmdictId) // exact and short matches first
            .Take(400)
            .ToListAsync(ct);
        var entryIds = ids.Select(i => i.JmdictId).Distinct().ToList();
        var exact = ids.Where(i => variants.Contains(i.Headword)).Select(i => i.JmdictId).ToHashSet();
        var rows = await db.DictEntries.AsNoTracking().Where(e => entryIds.Contains(e.JmdictId)).ToListAsync(ct);
        var ordered = rows.OrderByDescending(e => exact.Contains(e.JmdictId)).ThenByDescending(e => e.Common)
            .ThenBy(e => e.FreqRank ?? int.MaxValue).Take(Math.Clamp(limit, 1, 50)).ToList();
        var result = new List<DictEntryDto>();
        foreach (var e in ordered) result.Add(await ToDtoAsync(e, ct));
        return result;
    }

    /// <summary>Meaning for each word (custom → Tomoshi → Wiktionary → AI).</summary>
    public async Task<Dictionary<long, Meaning>> MeaningsAsync(IReadOnlyCollection<WordRow> words, CancellationToken ct)
    {
        var result = new Dictionary<long, Meaning>();
        if (words.Count == 0) return result;
        var ids = words.Where(w => w.JmdictId is not null).Select(w => w.JmdictId!.Value).Distinct().ToList();
        var entries = await db.DictEntries.AsNoTracking().Where(e => ids.Contains(e.JmdictId)).ToDictionaryAsync(e => e.JmdictId, ct);
        var lemmas = words.Select(w => w.Lemma).Distinct().ToList();
        var wikt = (await db.WiktEntries.AsNoTracking().Where(w => lemmas.Contains(w.Word)).ToListAsync(ct)).ToLookup(w => w.Word);
        var ai = (await db.AiGlosses.AsNoTracking().Where(a => lemmas.Contains(a.Lemma)).ToListAsync(ct))
            .ToDictionary(a => (a.Lemma, a.Reading));

        foreach (var w in words)
        {
            if (!string.IsNullOrWhiteSpace(w.CustomMeaning))
            {
                result[w.Id] = new Meaning(MeaningSource.Custom, [w.CustomMeaning.Trim()], false);
                continue;
            }
            if (w.JmdictId is { } jid && entries.TryGetValue(jid, out var e))
            {
                var zh = ShortZh(Senses(e));
                if (zh.Count > 0)
                {
                    result[w.Id] = new Meaning(MeaningSource.Tomoshi, zh, false);
                    continue;
                }
            }
            var wk = wikt[w.Lemma].Where(x => x.Readings.Length == 0 || x.Readings.Contains(w.Reading)).SelectMany(x => x.Glosses).Take(3).ToList();
            if (wk.Count > 0)
            {
                result[w.Id] = new Meaning(MeaningSource.Wiktionary, wk, false);
                continue;
            }
            if (ai.TryGetValue((w.Lemma, w.Reading), out var a))
            {
                if (a.Status == "done" && a.Zh.Length > 0) { result[w.Id] = new Meaning(MeaningSource.Ai, a.Zh, false); continue; }
                if (a.Status == "pending") { result[w.Id] = new Meaning(MeaningSource.None, [], true); continue; }
            }
            result[w.Id] = new Meaning(MeaningSource.None, [], false);
        }
        return result;
    }

    /// <summary>Pitch for each word by (lemma, reading).</summary>
    public async Task<Dictionary<long, int[]>> PitchesAsync(IReadOnlyCollection<WordRow> words, CancellationToken ct)
    {
        var lemmas = words.Select(w => w.Lemma).Concat(words.Select(w => w.Reading)).Distinct().ToList();
        var rows = await db.PitchAccents.AsNoTracking().Where(p => lemmas.Contains(p.Word)).ToListAsync(ct);
        var map = rows.GroupBy(r => (r.Word, r.Reading)).ToDictionary(g => g.Key, g => g.First().Accents);
        var result = new Dictionary<long, int[]>();
        foreach (var w in words)
        {
            if (map.TryGetValue((w.Lemma, w.Reading), out var a) || map.TryGetValue((w.Reading, w.Reading), out a)) result[w.Id] = a;
        }
        return result;
    }
}

/// <summary>Payload of an ai_gloss job.</summary>
public sealed record AiGlossContext(string Lemma, string Reading, string? Pos, string? Sentence, List<string> English);
