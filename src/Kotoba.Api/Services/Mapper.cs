using System.Security.Cryptography;
using System.Text;
using Kotoba.Core.Contracts;
using Kotoba.Data;
using Microsoft.EntityFrameworkCore;

namespace Kotoba.Api.Services;

/// <summary>Row → contract DTO conversions that need dictionary/translation lookups.</summary>
public sealed class Mapper(KotobaDb db, DictionaryService dict)
{
    public static byte[] TextHash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text.Normalize(NormalizationForm.FormC)));

    public async Task<List<WordDto>> WordsAsync(IReadOnlyCollection<WordRow> rows, CancellationToken ct)
    {
        var meanings = await dict.MeaningsAsync(rows, ct);
        var pitches = await dict.PitchesAsync(rows, ct);
        return rows.Select(w => Word(w, meanings.GetValueOrDefault(w.Id) ?? new Meaning(MeaningSource.None, [], false), pitches.GetValueOrDefault(w.Id))).ToList();
    }

    public async Task<WordDto> WordAsync(WordRow row, CancellationToken ct) => (await WordsAsync([row], ct))[0];

    public static WordDto Word(WordRow w, Meaning meaning, int[]? pitch) => new()
    {
        Id = w.Id,
        Lemma = w.Lemma,
        Reading = w.Reading,
        Pos = Wire.ParseOrNull<PosCategory>(w.Pos) ?? PosCategory.Other,
        VerbClass = Wire.ParseOrNull<VerbClass>(w.VerbClass),
        Suru = w.Suru,
        JmdictId = w.JmdictId,
        Status = Wire.ParseOrNull<WordStatus>(w.Status) ?? WordStatus.Learning,
        Tags = w.Tags,
        CustomMeaning = w.CustomMeaning,
        Mnemonic = w.Mnemonic,
        Meaning = meaning,
        Level = Wire.ParseOrNull<JlptLevel>(w.Level),
        LevelEstimated = w.LevelEstimated,
        DifficultyScore = w.DifficultyScore,
        Pitch = pitch,
        CreatedAt = w.CreatedAt,
        UpdatedAt = w.UpdatedAt,
        DeletedAt = w.DeletedAt,
    };

    public async Task<List<ExampleDto>> ExamplesAsync(IReadOnlyCollection<ExampleRow> rows, CancellationToken ct)
    {
        var hashes = rows.Where(r => r.TranslationSource != "custom").Select(r => r.TextHash).ToList();
        var translations = hashes.Count == 0
            ? []
            : (await db.SentenceTranslations.AsNoTracking().Where(t => hashes.Contains(t.TextHash)).ToListAsync(ct))
                .ToDictionary(t => Convert.ToHexString(t.TextHash));
        return rows.Select(e =>
        {
            string? translation = null;
            TranslationSource? source = null;
            var pending = false;
            if (e.TranslationSource == "custom")
            {
                translation = e.Translation;
                source = TranslationSource.Custom;
            }
            else if (translations.TryGetValue(Convert.ToHexString(e.TextHash), out var t))
            {
                if (t.Status == "done" && t.Zh is not null) { translation = t.Zh; source = TranslationSource.Ai; }
                else if (t.Status == "pending") pending = true;
            }
            return new ExampleDto
            {
                Id = e.Id,
                WordId = e.WordId,
                Text = e.Text,
                Surface = e.Surface,
                Start = e.StartOffset,
                End = e.EndOffset,
                Translation = translation,
                TranslationSource = source,
                TranslationPending = pending,
                SourceId = e.SourceId,
                UpdatedAt = e.UpdatedAt,
                DeletedAt = e.DeletedAt,
            };
        }).ToList();
    }

    public static CardDto Card(CardRow c) => new()
    {
        Id = c.Id,
        WordId = c.WordId,
        UserGrammarId = c.UserGrammarId,
        Type = Wire.ParseOrNull<CardType>(c.Type) ?? CardType.Recognition,
        DueAt = c.DueAt,
        LastReviewAt = c.LastReviewAt,
        Stability = c.Stability,
        Difficulty = c.Difficulty,
        State = c.State,
        ScheduleStatus = c.ScheduleStatus,
        LearningStep = c.LearningStep,
        ScheduledDays = c.ScheduledDays,
        Reps = c.Reps,
        Lapses = c.Lapses,
        Suspended = c.Suspended,
        UpdatedAt = c.UpdatedAt,
        DeletedAt = c.DeletedAt,
    };

    public static UserSettingsDto Settings(UserSettingsRow? s) => s is null
        ? new UserSettingsDto(null, 3, 20, true, [CardType.Recognition, CardType.Recall], 5, false)
        : new UserSettingsDto(
            Wire.ParseOrNull<JlptLevel>(s.MyLevel),
            s.VoiceId,
            s.DailyNewLimit,
            s.FuriganaDefault,
            s.DefaultCardTypes.Select(Wire.ParseOrNull<CardType>).Where(t => t is not null).Select(t => t!.Value).ToList(),
            s.DailyNewGrammarLimit,
            s.GrammarUnderline);

    public static UserGrammarDto UserGrammar(UserGrammarRow g) =>
        new(g.Id, g.GrammarId, Wire.ParseOrNull<WordStatus>(g.Status) ?? WordStatus.Learning, g.Note, g.CreatedAt, g.UpdatedAt, g.DeletedAt);

    public async Task<List<GrammarExampleDto>> GrammarExamplesAsync(IReadOnlyCollection<GrammarExampleRow> rows, CancellationToken ct)
    {
        var hashes = rows.Where(r => r.TranslationSource != "custom").Select(r => r.TextHash).ToList();
        var translations = hashes.Count == 0
            ? []
            : (await db.SentenceTranslations.AsNoTracking().Where(t => hashes.Contains(t.TextHash)).ToListAsync(ct))
                .ToDictionary(t => Convert.ToHexString(t.TextHash));
        return rows.Select(e =>
        {
            string? translation = null;
            TranslationSource? source = null;
            var pending = false;
            if (e.TranslationSource == "custom") { translation = e.Translation; source = TranslationSource.Custom; }
            else if (translations.TryGetValue(Convert.ToHexString(e.TextHash), out var t))
            {
                if (t.Status == "done" && t.Zh is not null) { translation = t.Zh; source = TranslationSource.Ai; }
                else if (t.Status == "pending") pending = true;
            }
            return new GrammarExampleDto
            {
                Id = e.Id,
                UserGrammarId = e.UserGrammarId,
                Text = e.Text,
                Spans = System.Text.Json.JsonSerializer.Deserialize<int[][]>(e.Spans) ?? [],
                Translation = translation,
                TranslationSource = source,
                TranslationPending = pending,
                SourceId = e.SourceId,
                UpdatedAt = e.UpdatedAt,
                DeletedAt = e.DeletedAt,
            };
        }).ToList();
    }

    public static UserDto User(Data.User u, UserSettingsRow? s) =>
        new(u.Id, u.Username, u.Role == "admin" ? UserRole.Admin : UserRole.User, Settings(s));
}
