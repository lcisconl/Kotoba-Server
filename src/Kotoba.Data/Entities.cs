namespace Kotoba.Data;

// Table rows (column names are the snake_case of the property names, see KotobaDb).
// jsonb columns are mapped as raw JSON strings.

public sealed class AppMeta
{
    public required string Key { get; set; }
    public required string Value { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class User
{
    public long Id { get; set; }
    public required string Username { get; set; }
    public required string UsernameNorm { get; set; }
    public required string PasswordHash { get; set; }
    public string Role { get; set; } = "user";
    public bool Disabled { get; set; }
    public int OcrPerDay { get; set; } = 50;
    public int StorageMb { get; set; } = 1024;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class Invite
{
    public required string Code { get; set; }
    public long? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public int MaxUses { get; set; }
    public int Uses { get; set; }
}

public sealed class AuthSession
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public required string DeviceName { get; set; }
    public required byte[] TokenHash { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
}

public sealed class RetiredRefreshToken
{
    public required byte[] TokenHash { get; set; }
    public long SessionId { get; set; }
    public DateTimeOffset RetiredAt { get; set; }
}

public sealed class UsageCounter
{
    public long UserId { get; set; }
    public DateOnly Day { get; set; }
    public int Ocr { get; set; }
}

public sealed class UserSettingsRow
{
    public long UserId { get; set; }
    public string? MyLevel { get; set; }
    public int VoiceId { get; set; } = 3;
    public int DailyNewLimit { get; set; } = 20;
    public bool FuriganaDefault { get; set; } = true;
    public string[] DefaultCardTypes { get; set; } = ["recognition", "recall"];
    public int DailyNewGrammarLimit { get; set; } = 5;
    public bool GrammarUnderline { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SourceRow
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public required string Type { get; set; }
    public required string Title { get; set; }
    public string Text { get; set; } = "";
    public int CharCount { get; set; }
    public string Status { get; set; } = "ready";
    public string? Error { get; set; }
    public string? OcrMode { get; set; }
    public string? ImagePath { get; set; }
    public long ImageBytes { get; set; }
    public string? Ocr { get; set; }
    public string? Analysis { get; set; }
    public string? Difficulty { get; set; }
    public double? DifficultyRank { get; set; }
    /// <summary>Set for the parts of an imported work (see WorkRow).</summary>
    public long? WorkId { get; set; }
    public int? WorkIndex { get; set; }
    public string? Chapter { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A long text imported as ordered parts (sources with WorkId set).</summary>
public sealed class WorkRow
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public required string Title { get; set; }
    public int CharCount { get; set; }
    public long? LastSourceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class WordRow
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public required string Lemma { get; set; }
    public required string Reading { get; set; }
    public required string Pos { get; set; }
    public string? VerbClass { get; set; }
    public bool Suru { get; set; }
    public int? JmdictId { get; set; }
    public required string Status { get; set; }
    public string[] Tags { get; set; } = [];
    public string? CustomMeaning { get; set; }
    public string? Mnemonic { get; set; }
    public string? Level { get; set; }
    public bool LevelEstimated { get; set; }
    public double? DifficultyScore { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class ExampleRow
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public long WordId { get; set; }
    public required string Text { get; set; }
    public required byte[] TextHash { get; set; }
    public required string Surface { get; set; }
    public int StartOffset { get; set; }
    public int EndOffset { get; set; }
    public string? Translation { get; set; }
    public string? TranslationSource { get; set; }
    public long? SourceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class CardRow
{
    public long Id { get; set; }
    public long UserId { get; set; }
    /// <summary>Set for word cards; null for grammar cards (<see cref="UserGrammarId"/>).</summary>
    public long? WordId { get; set; }
    public long? UserGrammarId { get; set; }
    public required string Type { get; set; }
    public string Model { get; set; } = "FSRS-6";
    public DateTimeOffset DueAt { get; set; }
    public DateTimeOffset? LastReviewAt { get; set; }
    public double Stability { get; set; }
    public double Difficulty { get; set; }
    public short State { get; set; }
    public string ScheduleStatus { get; set; } = "new";
    public int LearningStep { get; set; }
    public int ScheduledDays { get; set; }
    public int Reps { get; set; }
    public int Lapses { get; set; }
    public bool Suspended { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class ReviewLogRow
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public long CardId { get; set; }
    public Guid ClientId { get; set; }
    public short Rating { get; set; }
    public DateTimeOffset ReviewedAt { get; set; }
    public int? DurationMs { get; set; }
    public string? DeviceId { get; set; }
    public bool WasNew { get; set; }
    public short? CardState { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class DictEntryRow
{
    public int JmdictId { get; set; }
    public string[] Kanji { get; set; } = [];
    public string[] Kana { get; set; } = [];
    public bool Common { get; set; }
    public string Senses { get; set; } = "[]";
    public string? Level { get; set; }
    public bool LevelEstimated { get; set; }
    public double? DifficultyScore { get; set; }
    public double? FreqZipf { get; set; }
    public int? FreqRank { get; set; }
}

public sealed class DictHeadword
{
    public required string Headword { get; set; }
    public int JmdictId { get; set; }
    public bool IsKana { get; set; }
}

public sealed class WiktEntry
{
    public long Id { get; set; }
    public required string Word { get; set; }
    public string[] Readings { get; set; } = [];
    public string Pos { get; set; } = "";
    public string[] Glosses { get; set; } = [];
}

public sealed class KanjiRow
{
    public required string Literal { get; set; }
    public string[] OnYomi { get; set; } = [];
    public string[] KunYomi { get; set; } = [];
    public string[] Meanings { get; set; } = [];
    public int? Grade { get; set; }
    public int? Strokes { get; set; }
    public int? Freq { get; set; }
    public int? JlptOld { get; set; }
    public string[] Radicals { get; set; } = [];
}

public sealed class JlptWord
{
    public int JmdictId { get; set; }
    public required string Level { get; set; }
    public string? Kanji { get; set; }
    public required string Kana { get; set; }
}

public sealed class WordFreq
{
    public required string Word { get; set; }
    public double Zipf { get; set; }
}

public sealed class PitchAccent
{
    public required string Word { get; set; }
    public required string Reading { get; set; }
    public int[] Accents { get; set; } = [];
}

public sealed class TatoebaPair
{
    public int JaId { get; set; }
    public required string Ja { get; set; }
    public required string Zh { get; set; }
}

public sealed class TatoebaIndex
{
    public required string Lemma { get; set; }
    public required string Reading { get; set; }
    public int JaId { get; set; }
}

public sealed class AiGloss
{
    public required string Lemma { get; set; }
    public required string Reading { get; set; }
    public string[] Zh { get; set; } = [];
    public string Status { get; set; } = "pending";
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SentenceTranslation
{
    public required byte[] TextHash { get; set; }
    public required string Text { get; set; }
    public string? Zh { get; set; }
    public string Status { get; set; } = "pending";
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class JobRow
{
    public long Id { get; set; }
    public required string Queue { get; set; }
    public required string Type { get; set; }
    public int Priority { get; set; }
    public DateTimeOffset RunAt { get; set; }
    public string Status { get; set; } = "queued";
    public int Attempts { get; set; }
    public int MaxAttempts { get; set; } = 5;
    public string? LockedBy { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public string Payload { get; set; } = "{}";
    public string? Result { get; set; }
    public string? LastError { get; set; }
    public long? UserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class WorkerHeartbeat
{
    public required string WorkerId { get; set; }
    public string[] Queues { get; set; } = [];
    public DateTimeOffset SeenAt { get; set; }
}

/// <summary>A grammar point of the global catalog (hanabira.org).</summary>
public sealed class GrammarPointRow
{
    public int Id { get; set; }
    public required string Slug { get; set; }
    public required string Level { get; set; }
    public required string Pattern { get; set; }
    public string? Romaji { get; set; }
    public string? Formation { get; set; }
    public string? ShortEn { get; set; }
    public string? LongEn { get; set; }
    public required byte[] EnHash { get; set; }
    /// <summary>jsonb {short, long, formation}.</summary>
    public string? Zh { get; set; }
    public string ZhStatus { get; set; } = "pending";
    /// <summary>jsonb [{ja, en, spans}].</summary>
    public string Examples { get; set; } = "[]";
    /// <summary>jsonb GrammarRule[].</summary>
    public string Rules { get; set; } = "[]";
    public required string RuleStatus { get; set; }
    public required string Display { get; set; }
    public double PerThousand { get; set; }
    public int SortOrder { get; set; }
    public bool Retired { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class UserGrammarRow
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public int GrammarId { get; set; }
    public required string Status { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class GrammarExampleRow
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public long UserGrammarId { get; set; }
    public required string Text { get; set; }
    public required byte[] TextHash { get; set; }
    /// <summary>jsonb [[start, end], …].</summary>
    public string Spans { get; set; } = "[]";
    public string? Translation { get; set; }
    public string? TranslationSource { get; set; }
    public long? SourceId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
}

public sealed class SentenceExplanationRow
{
    public required byte[] TextHash { get; set; }
    public required string Text { get; set; }
    /// <summary>jsonb {translation, points: [{grammarId, note}]}.</summary>
    public string? Result { get; set; }
    public string Status { get; set; } = "pending";
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
