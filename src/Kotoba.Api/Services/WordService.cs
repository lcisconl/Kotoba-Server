using System.Globalization;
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

/// <summary>Estimates the level of words outside JMdict with the stored level model.</summary>
public sealed class LevelEstimator(IServiceScopeFactory scopes)
{
    private LevelModel? _model;
    private DateTimeOffset _loadedAt;

    private async Task<LevelModel?> ModelAsync(KotobaDb db, CancellationToken ct)
    {
        if (_model is not null && DateTimeOffset.UtcNow - _loadedAt < TimeSpan.FromMinutes(30)) return _model;
        var meta = await db.AppMeta.AsNoTracking().FirstOrDefaultAsync(m => m.Key == "level_model", ct);
        _model = meta is null ? null : JsonSerializer.Deserialize<LevelModel>(meta.Value);
        _loadedAt = DateTimeOffset.UtcNow;
        return _model;
    }

    public async Task<(JlptLevel Level, double Difficulty)?> EstimateAsync(string lemma, string reading, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KotobaDb>();
        var model = await ModelAsync(db, ct);
        if (model is null) return null;
        var freq = await db.WordFreq.AsNoTracking().Where(f => f.Word == lemma || f.Word == reading).Select(f => (double?)f.Zipf).MaxAsync(ct);
        var chars = DictionaryImporter.EnumerateKanji(lemma).ToList();
        var kanji = await db.Kanji.AsNoTracking().Where(k => chars.Contains(k.Literal)).ToListAsync(ct);
        double maxGrade = 0, maxFreq = 0;
        var nonJoyo = false;
        foreach (var c in chars)
        {
            var k = kanji.FirstOrDefault(x => x.Literal == c);
            double g = k?.Grade switch { null => 10, <= 6 => k.Grade!.Value, 8 => 7, _ => 9 };
            if (k?.Grade is null or >= 9) nonJoyo = true;
            maxGrade = Math.Max(maxGrade, g);
            maxFreq = Math.Max(maxFreq, (k?.Freq ?? 3000) / 1000.0);
        }
        var f = new LevelFeatures(freq ?? 0, freq is not null, false, chars.Count, maxGrade, nonJoyo, maxFreq, reading.Length, chars.Count == 0);
        var score = model.Score(f);
        return (model.LevelOf(score), model.DifficultyScore(score, null));
    }
}

public sealed class WordService(KotobaDb db, DictionaryService dict, Mapper mapper, ISrsScheduler srs, LevelEstimator estimator, TimeProvider clock)
{
    private static long Uid => UserContext.UserId ?? throw new ApiException(401, ErrorCodes.TokenExpired, "登录已过期");

    public async Task<UserSettingsRow> SettingsAsync(CancellationToken ct) =>
        await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(ct) ?? new UserSettingsRow { UserId = Uid };

    private static string Clean(string? s, int max, string field)
    {
        var v = s?.Trim() ?? "";
        if (v.Length == 0) throw ApiException.Validation($"{field} 不能为空");
        if (v.Length > max) throw ApiException.Validation($"{field} 太长");
        return v;
    }

    private static string[] CleanTags(IEnumerable<string>? tags) =>
        (tags ?? []).Select(t => t.Trim().TrimStart('#')).Where(t => t.Length is > 0 and <= 40).Distinct().Take(30).ToArray();

    // ---- add -------------------------------------------------------------------------------

    public async Task<(WordDto Word, bool Created)> AddAsync(AddWordRequest req, CancellationToken ct)
    {
        var lemma = Clean(req.Lemma, 100, "lemma");
        var reading = KanaUtil.ToHiragana(Clean(req.Reading, 100, "reading"));
        var pos = req.Pos ?? throw ApiException.Validation("pos 不能为空");
        var now = clock.GetUtcNow();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.Words.AsTracking().FirstOrDefaultAsync(w => w.DeletedAt == null && w.Lemma == lemma && w.Reading == reading, ct);
        if (existing is not null)
        {
            if (req.Sentence is not null) await AddExampleRowAsync(existing, req.Sentence.Text, req.Sentence.Surface, req.Sentence.Start, req.Sentence.End, req.Sentence.SourceId, now, ct);
            existing.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (await mapper.WordAsync(existing, ct), false);
        }

        var entry = req.JmdictId is { } jid
            ? await db.DictEntries.AsNoTracking().FirstOrDefaultAsync(e => e.JmdictId == jid, ct)
            : DictionaryService.Best(await dict.EntriesForAsync(lemma, ct), reading);
        string? level = entry?.Level;
        var levelEstimated = entry?.LevelEstimated ?? true;
        var score = entry?.DifficultyScore;
        if (entry is null && await estimator.EstimateAsync(lemma, reading, ct) is { } est)
        {
            level = Wire.Name(est.Level);
            score = est.Difficulty;
        }

        var word = new WordRow
        {
            UserId = Uid,
            Lemma = lemma,
            Reading = reading,
            Pos = Wire.Name(pos),
            VerbClass = Wire.Name(req.VerbClass),
            Suru = req.Suru ?? false,
            JmdictId = entry?.JmdictId,
            Status = "learning",
            Tags = CleanTags(req.Tags),
            Level = level,
            LevelEstimated = levelEstimated,
            DifficultyScore = score,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Words.Add(word);
        await db.SaveChangesAsync(ct);

        var settings = await SettingsAsync(ct);
        var types = (req.CardTypes is { Count: > 0 } ? req.CardTypes.Select(Wire.Name) : settings.DefaultCardTypes).Distinct().ToList();
        foreach (var type in types)
        {
            var fresh = srs.NewCard(0, now);
            db.Cards.Add(new CardRow
            {
                UserId = Uid,
                WordId = word.Id,
                Type = type,
                DueAt = fresh.DueAt,
                State = (short)fresh.State,
                ScheduleStatus = fresh.ScheduleStatus,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        string? sentenceText = null;
        if (req.Sentence is not null)
        {
            await AddExampleRowAsync(word, req.Sentence.Text, req.Sentence.Surface, req.Sentence.Start, req.Sentence.End, req.Sentence.SourceId, now, ct);
            sentenceText = req.Sentence.Text;
        }
        await db.SaveChangesAsync(ct);

        // AI gloss when no dictionary has Chinese for this word.
        var hasZh = entry is not null && DictionaryService.HasZh(entry)
            || await db.WiktEntries.AnyAsync(w => w.Word == lemma, ct);
        if (!hasZh)
        {
            var context = new AiGlossContext(lemma, reading, Wire.Name(pos), sentenceText,
                entry is null ? [] : DictionaryService.Senses(entry).SelectMany(s => s.En).Take(6).ToList());
            await dict.AiGlossAsync(lemma, reading, enqueue: true, context, ct);
        }
        await tx.CommitAsync(ct);
        return (await mapper.WordAsync(word, ct), true);
    }

    private async Task<ExampleRow?> AddExampleRowAsync(WordRow word, string? text, string? surface, int start, int end, long? sourceId, DateTimeOffset now, CancellationToken ct)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return null;
        if (t.Length > 1000) t = t[..1000];
        var s = surface ?? "";
        if (start < 0 || end > t.Length || end < start || t[start..end] != s)
        {
            var idx = s.Length > 0 ? t.IndexOf(s, StringComparison.Ordinal) : -1;
            if (idx < 0 && t.Contains(word.Lemma, StringComparison.Ordinal)) { idx = t.IndexOf(word.Lemma, StringComparison.Ordinal); s = word.Lemma; }
            (start, end) = idx >= 0 ? (idx, idx + s.Length) : (0, 0);
            if (idx < 0) s = "";
        }
        var hash = Mapper.TextHash(t);
        var duplicate = await db.Examples.AnyAsync(e => e.WordId == word.Id && e.DeletedAt == null && e.TextHash == hash, ct);
        if (duplicate) return null;
        if (sourceId is { } sid && !await db.Sources.AnyAsync(x => x.Id == sid, ct)) sourceId = null;
        var row = new ExampleRow
        {
            UserId = Uid,
            WordId = word.Id,
            Text = t,
            TextHash = hash,
            Surface = s,
            StartOffset = start,
            EndOffset = end,
            SourceId = sourceId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Examples.Add(row);
        await EnsureTranslationAsync(t, hash, force: false, ct);
        return row;
    }

    /// <summary>Queues the global (cached by sentence hash) AI translation if it is not there yet.</summary>
    private Task EnsureTranslationAsync(string text, byte[] hash, bool force, CancellationToken ct) =>
        SentenceTranslationQueue.EnsureAsync(db, clock.GetUtcNow(), text, hash, force, ct);

    // ---- read ------------------------------------------------------------------------------

    public async Task<WordRow> GetRowAsync(long id, CancellationToken ct) =>
        await db.Words.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id && w.DeletedAt == null, ct) ?? throw ApiException.NotFound("单词");

    public async Task<WordDetailDto> DetailAsync(long id, CancellationToken ct)
    {
        var w = await GetRowAsync(id, ct);
        var examples = await db.Examples.AsNoTracking().Where(e => e.WordId == id && e.DeletedAt == null).OrderBy(e => e.Id).ToListAsync(ct);
        var cards = await db.Cards.AsNoTracking().Where(c => c.WordId == id && c.DeletedAt == null).OrderBy(c => c.Id).ToListAsync(ct);
        var lookup = await dict.LookupAsync(w.Lemma, w.Reading, false, ct);
        return new WordDetailDto(await mapper.WordAsync(w, ct), await mapper.ExamplesAsync(examples, ct), cards.Select(Mapper.Card).ToList(), lookup);
    }

    public async Task<Paged<WordDto>> ListAsync(HttpRequest http, CancellationToken ct)
    {
        var q = http.Query;
        IQueryable<WordRow> query = db.Words.AsNoTracking().Where(w => w.DeletedAt == null);
        if (Wire.TryParse<PosCategory>(q["pos"], out var pos)) { var p = Wire.Name(pos); query = query.Where(w => w.Pos == p); }
        if (Wire.TryParse<JlptLevel>(q["level"], out var level))
        {
            var l = Wire.Name(level);
            query = level == JlptLevel.Beyond ? query.Where(w => w.Level == l || w.Level == null) : query.Where(w => w.Level == l);
        }
        if (q["tag"].FirstOrDefault() is { Length: > 0 } tag) query = query.Where(w => w.Tags.Contains(tag));
        if (Wire.TryParse<WordStatus>(q["status"], out var status) && status != WordStatus.New) { var st = Wire.Name(status); query = query.Where(w => w.Status == st); }
        if (long.TryParse(q["sourceId"], out var sourceId))
            query = query.Where(w => db.Examples.Any(e => e.WordId == w.Id && e.SourceId == sourceId && e.DeletedAt == null));
        if (q["q"].FirstOrDefault()?.Trim() is { Length: > 0 } text)
        {
            var like = "%" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            var hira = "%" + KanaUtil.ToHiragana(text) + "%";
            query = query.Where(w => EF.Functions.ILike(w.Lemma, like) || EF.Functions.ILike(w.Reading, hira) || (w.CustomMeaning != null && EF.Functions.ILike(w.CustomMeaning, like)));
        }
        query = q["sort"].FirstOrDefault() switch
        {
            "difficulty" => query.OrderBy(w => w.DifficultyScore == null).ThenBy(w => w.DifficultyScore).ThenBy(w => w.Id),
            "kana" => query.OrderBy(w => w.Reading).ThenBy(w => w.Id),
            _ => query.OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id),
        };
        var (offset, limit) = Paging.Parse(q["cursor"], q["limit"], 30, 100);
        var rows = await query.Skip(offset).Take(limit + 1).ToListAsync(ct);
        var page = rows.Take(limit).ToList();
        return new Paged<WordDto>(await mapper.WordsAsync(page, ct), rows.Count > limit ? Paging.Cursor(offset + limit) : null);
    }

    // ---- update / delete -------------------------------------------------------------------

    public async Task<WordDto> PatchAsync(long id, WordPatch patch, CancellationToken ct)
    {
        var w = await db.Words.AsTracking().FirstOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct) ?? throw ApiException.NotFound("单词");
        if (patch.Reading is not null) w.Reading = KanaUtil.ToHiragana(Clean(patch.Reading, 100, "reading"));
        if (patch.HasCustomMeaning) w.CustomMeaning = string.IsNullOrWhiteSpace(patch.CustomMeaning) ? null : patch.CustomMeaning.Trim()[..Math.Min(patch.CustomMeaning.Trim().Length, 500)];
        if (patch.HasMnemonic) w.Mnemonic = string.IsNullOrWhiteSpace(patch.Mnemonic) ? null : patch.Mnemonic.Trim()[..Math.Min(patch.Mnemonic.Trim().Length, 1000)];
        if (patch.Status is { } st)
        {
            if (st == WordStatus.New) throw ApiException.Validation("status 不能为 new");
            w.Status = Wire.Name(st);
        }
        if (patch.Tags is not null) w.Tags = CleanTags(patch.Tags);
        if (patch.Pos is { } p) w.Pos = Wire.Name(p);
        if (patch.HasVerbClass) w.VerbClass = Wire.Name(patch.VerbClass);
        w.UpdatedAt = clock.GetUtcNow();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            throw new ApiException(409, ErrorCodes.Validation, "已存在相同读音的单词");
        }
        return await mapper.WordAsync(w, ct);
    }

    public async Task DeleteAsync(long id, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var n = await db.Words.Where(w => w.Id == id && w.DeletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(w => w.DeletedAt, now).SetProperty(w => w.UpdatedAt, now), ct);
        if (n == 0) throw ApiException.NotFound("单词");
        await db.Cards.Where(c => c.WordId == id && c.DeletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.DeletedAt, now).SetProperty(c => c.UpdatedAt, now), ct);
        await db.Examples.Where(e => e.WordId == id && e.DeletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, now).SetProperty(e => e.UpdatedAt, now), ct);
        await tx.CommitAsync(ct);
    }

    // ---- examples --------------------------------------------------------------------------

    public async Task<ExampleDto> AddExampleAsync(long wordId, NewExampleRequest req, CancellationToken ct)
    {
        var word = await GetRowAsync(wordId, ct);
        var now = clock.GetUtcNow();
        var row = await AddExampleRowAsync(word, req.Text, req.Surface, req.Start, req.End, req.SourceId, now, ct);
        if (row is null)
        {
            var hash = Mapper.TextHash((req.Text ?? "").Trim());
            row = await db.Examples.AsNoTracking().FirstOrDefaultAsync(e => e.WordId == wordId && e.TextHash == hash && e.DeletedAt == null, ct)
                ?? throw ApiException.Validation("例句不能为空");
            return (await mapper.ExamplesAsync([row], ct))[0];
        }
        await db.Words.Where(w => w.Id == wordId).ExecuteUpdateAsync(u => u.SetProperty(w => w.UpdatedAt, now), ct);
        await db.SaveChangesAsync(ct);
        return (await mapper.ExamplesAsync([row], ct))[0];
    }

    private async Task<ExampleRow> ExampleRowAsync(long id, CancellationToken ct) =>
        await db.Examples.AsTracking().FirstOrDefaultAsync(e => e.Id == id && e.DeletedAt == null, ct) ?? throw ApiException.NotFound("例句");

    public async Task<ExampleDto> PatchExampleAsync(long id, ExamplePatch patch, CancellationToken ct)
    {
        var e = await ExampleRowAsync(id, ct);
        var t = patch.Translation?.Trim();
        if (string.IsNullOrEmpty(t)) { e.Translation = null; e.TranslationSource = null; }
        else { e.Translation = t[..Math.Min(t.Length, 1000)]; e.TranslationSource = "custom"; }
        e.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return (await mapper.ExamplesAsync([e], ct))[0];
    }

    public async Task<ExampleDto> RetranslateAsync(long id, CancellationToken ct)
    {
        var e = await ExampleRowAsync(id, ct);
        e.Translation = null;
        e.TranslationSource = null;
        e.UpdatedAt = clock.GetUtcNow();
        await EnsureTranslationAsync(e.Text, e.TextHash, force: true, ct);
        await db.SaveChangesAsync(ct);
        return (await mapper.ExamplesAsync([e], ct))[0];
    }

    public async Task DeleteExampleAsync(long id, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var n = await db.Examples.Where(e => e.Id == id && e.DeletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.DeletedAt, now).SetProperty(e => e.UpdatedAt, now), ct);
        if (n == 0) throw ApiException.NotFound("例句");
    }

    // ---- mark a JLPT level known -----------------------------------------------------------

    public async Task<MarkKnownResult> MarkKnownAsync(JlptLevel level, CancellationToken ct)
    {
        if (level == JlptLevel.Beyond) throw ApiException.Validation("level 必须是 N5–N1");
        var l = Wire.Name(level);
        var list = await (from j in db.JlptWords.AsNoTracking()
                          join e in db.DictEntries.AsNoTracking() on j.JmdictId equals e.JmdictId
                          where j.Level == l
                          select new { j.JmdictId, j.Kanji, j.Kana, e.Senses, e.Level, e.LevelEstimated, e.DifficultyScore }).ToListAsync(ct);
        var now = clock.GetUtcNow();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var mine = await db.Words.AsTracking().Where(w => w.DeletedAt == null).ToListAsync(ct);
        var byJmdict = mine.Where(w => w.JmdictId is not null).GroupBy(w => w.JmdictId!.Value).ToDictionary(g => g.Key, g => g.First());
        var byKey = mine.GroupBy(w => (w.Lemma, w.Reading)).ToDictionary(g => g.Key, g => g.First());
        int created = 0, updated = 0;
        foreach (var item in list)
        {
            var lemma = item.Kanji ?? item.Kana;
            var reading = KanaUtil.ToHiragana(item.Kana);
            var w = byJmdict.GetValueOrDefault(item.JmdictId) ?? byKey.GetValueOrDefault((lemma, reading));
            if (w is not null)
            {
                if (w.Status != "known")
                {
                    w.Status = "known";
                    w.UpdatedAt = now;
                    updated++;
                }
                continue;
            }
            var senses = JsonSerializer.Deserialize<List<DictSense>>(item.Senses, KotobaJson.Options) ?? [];
            var (p, vc, suru) = PosMapping.FromJmdict(senses);
            var row = new WordRow
            {
                UserId = Uid,
                Lemma = lemma,
                Reading = reading,
                Pos = Wire.Name(p),
                VerbClass = Wire.Name(vc),
                Suru = suru,
                JmdictId = item.JmdictId,
                Status = "known",
                Level = item.Level,
                LevelEstimated = item.LevelEstimated,
                DifficultyScore = item.DifficultyScore,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Words.Add(row);
            byKey[(lemma, reading)] = row;
            byJmdict[item.JmdictId] = row;
            created++;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new MarkKnownResult(created, updated);
    }
}

/// <summary>JMdict part-of-speech tags → contract POS (same rules as the app's posFromJmdict).</summary>
public static class PosMapping
{
    public static (PosCategory Pos, VerbClass? VerbClass, bool Suru) FromTags(IReadOnlyCollection<string> tags)
    {
        bool Has(string t) => tags.Contains(t);
        var suru = Has("vs");
        if (Has("vk")) return (PosCategory.Verb, VerbClass.Kuru, false);
        if (tags.Any(t => t is "vs-i" or "vs-s" or "vz")) return (PosCategory.Verb, VerbClass.Suru, false);
        if (tags.Any(t => t is "v1" or "v1-s")) return (PosCategory.Verb, VerbClass.Ichidan, false);
        if (tags.Any(t => t.StartsWith("v5", StringComparison.Ordinal))) return (PosCategory.Verb, VerbClass.Godan, false);
        if (tags.Any(t => t is "adj-i" or "adj-ix")) return (PosCategory.IAdj, null, false);
        if (Has("adj-na")) return (PosCategory.NaAdj, null, false);
        if (tags.Any(t => t is "n" or "n-adv" or "n-t" or "pn" or "n-pr")) return (PosCategory.Noun, null, suru);
        if (tags.Any(t => t is "adv" or "adv-to")) return (PosCategory.Adverb, null, false);
        return (PosCategory.Other, null, suru);
    }

    public static (PosCategory Pos, VerbClass? VerbClass, bool Suru) FromJmdict(IReadOnlyList<DictSense> senses)
    {
        foreach (var s in senses)
        {
            var r = FromTags(s.Pos.ToList());
            if (r.Pos != PosCategory.Other) return r;
        }
        return FromTags(senses.FirstOrDefault()?.Pos.ToList() ?? []);
    }
}

/// <summary>Offset cursors ("30", "60", …) for list endpoints.</summary>
public static class Paging
{
    public static (int Offset, int Limit) Parse(string? cursor, string? limit, int defaultLimit, int maxLimit)
    {
        var offset = int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var o) && o >= 0 ? o : 0;
        var l = int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 1, maxLimit) : defaultLimit;
        return (offset, l);
    }

    public static string Cursor(int offset) => offset.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The shared, hash-keyed AI sentence translations (word and grammar examples).</summary>
public static class SentenceTranslationQueue
{
    /// <summary>Queues the translation unless it exists (force: also redo a finished one).</summary>
    public static async Task EnsureAsync(KotobaDb db, DateTimeOffset now, string text, byte[] hash, bool force, CancellationToken ct)
    {
        var changed = force
            ? await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into sentence_translations (text_hash, text, status, created_at, updated_at) values ({hash}, {text}, 'pending', {now}, {now})
                on conflict (text_hash) do update set status = 'pending', error = null, updated_at = {now}
                where sentence_translations.status <> 'pending'
                """, ct)
            : await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into sentence_translations (text_hash, text, status, created_at, updated_at) values ({hash}, {text}, 'pending', {now}, {now})
                on conflict (text_hash) do update set status = 'pending', error = null, updated_at = {now}
                where sentence_translations.status = 'failed'
                """, ct);
        if (changed > 0)
        {
            JobQueue.Enqueue(db, new JobRequest(Queues.Llm, JobTypes.Translate,
                KotobaJson.ToElement(new { hash = Convert.ToHexString(hash) }), Priority: 0, MaxAttempts: 3));
        }
    }
}
