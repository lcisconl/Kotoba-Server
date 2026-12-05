using System.Text.Json.Serialization;

namespace Kotoba.Core.Contracts;

// Records mirroring every type in docs/api.md. Property names serialize camelCase; nullable
// properties serialize as null unless the contract marks them optional ("x?:"), in which case
// they are omitted when null.

public sealed record Problem(string Title, int Status, string? Detail = null, string? Code = null, string? Type = null);

/// <summary>r = hiragana reading over t (only on kanji runs).</summary>
public sealed record RubySegment(
    string T,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? R = null);

public sealed record AnalyzedToken
{
    public required string Text { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public required bool Clickable { get; init; }
    public string? Lemma { get; init; }
    public string? Reading { get; init; }
    public PosCategory? Pos { get; init; }
    public VerbClass? VerbClass { get; init; }
    public bool Suru { get; init; }
    public bool Proper { get; init; }
    public required IReadOnlyList<RubySegment> Ruby { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AnalyzedToken>? Parts { get; init; }
    public int? JmdictId { get; init; }
    public JlptLevel? Level { get; init; }
    public bool LevelEstimated { get; init; }
    public WordStatus Status { get; init; }
    public long? WordId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<double[][]>? Boxes { get; init; }
}

/// <param name="Grammar">Grammar points detected in the sentence (null only in analyses stored before grammar detection).</param>
public sealed record Sentence(string Text, int Start, int End, IReadOnlyList<AnalyzedToken> Tokens, IReadOnlyList<GrammarHit>? Grammar = null);

/// <summary>A grammar point detected in a sentence. Spans: [start, end) UTF-16 offsets into the source text, one per pattern segment.</summary>
public sealed record GrammarHit(
    int GrammarId,
    JlptLevel Level,
    string Pattern,
    IReadOnlyList<int[]> Spans,
    GrammarHitDisplay Display,
    WordStatus Status,
    long? UserGrammarId);

public sealed record ArticleDifficulty(
    double Coverage,
    int TokenCount,
    IReadOnlyDictionary<string, int> Distribution,
    JlptLevel? SuggestedLevel,
    int GrammarCount = 0,
    IReadOnlyDictionary<string, int>? GrammarDistribution = null,
    JlptLevel? GrammarSuggestedLevel = null,
    JlptLevel? OverallLevel = null);

public sealed record SourceSummary(
    long Id,
    SourceType Type,
    string Title,
    DateTimeOffset CreatedAt,
    int CharCount,
    ArticleDifficulty? Difficulty,
    bool HasImage);

/// <param name="Chars">Per-character boxes from OCR (internal: used to cut token boxes, never sent).</param>
public sealed record OcrLine(double[][] Box, string Text, int Start, int End, bool Vertical, [property: JsonIgnore] IReadOnlyList<OcrChar>? Chars = null);

public sealed record AnalysisImage(int Width, int Height, IReadOnlyList<OcrLine> Lines);

public sealed record Analysis
{
    public SourceSummary? Source { get; init; }
    public required string Text { get; init; }
    public required IReadOnlyList<Sentence> Sentences { get; init; }
    public required ArticleDifficulty Difficulty { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AnalysisImage? Image { get; init; }
    /// <summary>Where this source sits in its work (parts of imported works only).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkPosition? Work { get; init; }
}

// ---- works (long texts imported as parts) -----------------------------------------------------

public sealed record WorkPosition(long Id, string Title, string? Chapter, int Index, int Count, long? PrevSourceId, long? NextSourceId);

/// <param name="ReadyCount">Parts already analysed (the rest are queued; opening one analyses it at once).</param>
/// <param name="LastSourceId">The part opened last, null before the first one.</param>
/// <param name="Difficulty">Combined over the analysed parts.</param>
public sealed record WorkSummary(
    long Id,
    string Title,
    DateTimeOffset CreatedAt,
    int CharCount,
    int PartCount,
    int ReadyCount,
    int ChapterCount,
    long? LastSourceId,
    int? LastIndex,
    ArticleDifficulty? Difficulty);

public sealed record WorkPart(long SourceId, int Index, string? Chapter, string Title, int CharCount, bool Ready, ArticleDifficulty? Difficulty);

public sealed record WorkDetail(WorkSummary Work, IReadOnlyList<WorkPart> Parts);

public sealed record CreateWorkRequest(string? Title, string? Text);

public sealed record Meaning(MeaningSource Source, IReadOnlyList<string> Zh, bool Pending);

public sealed record WordDto
{
    public required long Id { get; init; }
    public required string Lemma { get; init; }
    public required string Reading { get; init; }
    public required PosCategory Pos { get; init; }
    public VerbClass? VerbClass { get; init; }
    public bool Suru { get; init; }
    public int? JmdictId { get; init; }
    public required WordStatus Status { get; init; }
    public required IReadOnlyList<string> Tags { get; init; }
    public string? CustomMeaning { get; init; }
    public string? Mnemonic { get; init; }
    public required Meaning Meaning { get; init; }
    public JlptLevel? Level { get; init; }
    public bool LevelEstimated { get; init; }
    public double? DifficultyScore { get; init; }
    public IReadOnlyList<int>? Pitch { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? DeletedAt { get; init; }
}

public sealed record ExampleDto
{
    public required long Id { get; init; }
    public required long WordId { get; init; }
    public required string Text { get; init; }
    public required string Surface { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public string? Translation { get; init; }
    public TranslationSource? TranslationSource { get; init; }
    public bool TranslationPending { get; init; }
    public long? SourceId { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? DeletedAt { get; init; }
}

/// <summary>FSRS-6 card in the exact shape of ts-fsrs 6.0.1 (id doubles as ts-fsrs cardId).</summary>
public sealed record CardDto
{
    public required long Id { get; init; }
    /// <summary>Set for word cards, null for grammar cards.</summary>
    public long? WordId { get; init; }
    /// <summary>Set for grammar cards (grammar_usage, grammar_cloze), null for word cards.</summary>
    public long? UserGrammarId { get; init; }
    public required CardType Type { get; init; }
    public required DateTimeOffset DueAt { get; init; }
    public DateTimeOffset? LastReviewAt { get; init; }
    public required double Stability { get; init; }
    public required double Difficulty { get; init; }
    public required int State { get; init; }
    public required string ScheduleStatus { get; init; }
    public required int LearningStep { get; init; }
    public required int ScheduledDays { get; init; }
    public required int Reps { get; init; }
    public required int Lapses { get; init; }
    public bool Suspended { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? DeletedAt { get; init; }
}

public sealed record UserSettingsDto(
    JlptLevel? MyLevel,
    int VoiceId,
    int DailyNewLimit,
    bool FuriganaDefault,
    IReadOnlyList<CardType> DefaultCardTypes,
    int DailyNewGrammarLimit = 5,
    bool GrammarUnderline = false);

public sealed record UserDto(long Id, string Username, UserRole Role, UserSettingsDto Settings);

public sealed record Paged<T>(IReadOnlyList<T> Items, string? NextCursor);

// ---- auth -------------------------------------------------------------------------------------

public sealed record AuthResult(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string RefreshToken, UserDto User);
public sealed record RegisterRequest(string? InviteCode, string? Username, string? Password, string? DeviceName);
public sealed record LoginRequest(string? Username, string? Password, string? DeviceName);
public sealed record RefreshRequest(string? RefreshToken);
public sealed record ChangePasswordRequest(string? OldPassword, string? NewPassword);
public sealed record DeviceSessionDto(long Id, string DeviceName, DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt, bool Current);

/// <summary>PATCH /me/settings body; absent properties are left unchanged.</summary>
public sealed class SettingsPatch
{
    public bool HasMyLevel { get; private set; }
    private JlptLevel? _myLevel;
    public JlptLevel? MyLevel { get => _myLevel; set { _myLevel = value; HasMyLevel = true; } }
    public int? VoiceId { get; set; }
    public int? DailyNewLimit { get; set; }
    public bool? FuriganaDefault { get; set; }
    public List<CardType>? DefaultCardTypes { get; set; }
    public int? DailyNewGrammarLimit { get; set; }
    public bool? GrammarUnderline { get; set; }
}

// ---- analyze / sources / jobs ------------------------------------------------------------------

public sealed record AnalyzeTextRequest(string? Text, string? Title, bool? Save);
public sealed record AnalyzeUrlRequest(string? Url);
public sealed record AnalyzeImageAccepted(long JobId, long SourceId);

public sealed record JobDto
{
    public required long Id { get; init; }
    public required PublicJobType Type { get; init; }
    public required PublicJobStatus Status { get; init; }
    public string? Error { get; init; }
    public Analysis? Result { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>/admin/jobs item (Job without result).</summary>
public sealed record AdminJobDto(long Id, PublicJobType Type, PublicJobStatus Status, string? Error, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

// ---- dictionary -------------------------------------------------------------------------------

public sealed record DictSense(IReadOnlyList<string> Pos, IReadOnlyList<string> En, IReadOnlyList<string> Zh);
public sealed record WiktionaryZh(string Pos, IReadOnlyList<string> Glosses);

public sealed record DictEntryDto
{
    public required int JmdictId { get; init; }
    public required IReadOnlyList<string> Kanji { get; init; }
    public required IReadOnlyList<string> Kana { get; init; }
    public bool Common { get; init; }
    public required IReadOnlyList<DictSense> Senses { get; init; }
    public required IReadOnlyList<WiktionaryZh> WiktionaryZh { get; init; }
    public IReadOnlyList<int>? Pitch { get; init; }
    public JlptLevel? Level { get; init; }
    public bool LevelEstimated { get; init; }
    public double? DifficultyScore { get; init; }
}

public sealed record KanjiInfo(
    string Literal,
    IReadOnlyList<string> On,
    IReadOnlyList<string> Kun,
    IReadOnlyList<string> Meanings,
    int? Grade,
    int? Strokes,
    int? Freq,
    int? JlptOld,
    IReadOnlyList<string> Radicals);

public sealed record TatoebaExample(string Ja, string Zh);
public sealed record AiGlossDto(IReadOnlyList<string> Zh, DateTimeOffset CreatedAt);

public sealed record LookupResult(
    IReadOnlyList<DictEntryDto> Entries,
    AiGlossDto? AiGloss,
    bool AiGlossPending,
    IReadOnlyList<KanjiInfo> Kanji,
    IReadOnlyList<TatoebaExample> Examples);

// ---- words ------------------------------------------------------------------------------------

public sealed record ExampleSentenceInput(string? Text, string? Surface, int Start, int End, long? SourceId);

public sealed record AddWordRequest(
    string? Lemma,
    string? Reading,
    PosCategory? Pos,
    VerbClass? VerbClass,
    bool? Suru,
    int? JmdictId,
    ExampleSentenceInput? Sentence,
    List<string>? Tags,
    List<CardType>? CardTypes);

/// <summary>PATCH /words/{id}; tracks which nullable properties were present.</summary>
public sealed class WordPatch
{
    public string? Reading { get; set; }
    public bool HasCustomMeaning { get; private set; }
    private string? _customMeaning;
    public string? CustomMeaning { get => _customMeaning; set { _customMeaning = value; HasCustomMeaning = true; } }
    public bool HasMnemonic { get; private set; }
    private string? _mnemonic;
    public string? Mnemonic { get => _mnemonic; set { _mnemonic = value; HasMnemonic = true; } }
    public WordStatus? Status { get; set; }
    public List<string>? Tags { get; set; }
    public PosCategory? Pos { get; set; }
    public bool HasVerbClass { get; private set; }
    private VerbClass? _verbClass;
    public VerbClass? VerbClass { get => _verbClass; set { _verbClass = value; HasVerbClass = true; } }
}

public sealed record WordDetailDto(WordDto Word, IReadOnlyList<ExampleDto> Examples, IReadOnlyList<CardDto> Cards, LookupResult Lookup);
public sealed record NewExampleRequest(string? Text, string? Surface, int Start, int End, long? SourceId);
public sealed record ExamplePatch(string? Translation);
public sealed record MarkKnownRequest(JlptLevel? Level);
public sealed record MarkKnownResult(int Created, int Updated);

// ---- reviews / sync ---------------------------------------------------------------------------

public sealed record DueResponse(
    IReadOnlyList<CardDto> Cards,
    IReadOnlyList<WordDto> Words,
    IReadOnlyList<ExampleDto> Examples,
    int DueCount,
    int NewCount,
    IReadOnlyList<UserGrammarDto> UserGrammar,
    IReadOnlyList<GrammarPointDto> GrammarPoints,
    IReadOnlyList<GrammarExampleDto> GrammarExamples);
public sealed record SyncReviewInput(Guid ClientId, long CardId, int Rating, DateTimeOffset ReviewedAt, int? DurationMs);
public sealed record SyncRequest(string? DeviceId, DateTimeOffset? Since, List<SyncReviewInput>? Reviews);

/// <param name="GrammarPoints">Catalog entries of the grammar in my library, changed since <c>since</c> (for offline review).</param>
public sealed record SyncResponse(
    DateTimeOffset ServerTime,
    IReadOnlyList<Guid> Accepted,
    IReadOnlyList<WordDto> Words,
    IReadOnlyList<ExampleDto> Examples,
    IReadOnlyList<CardDto> Cards,
    UserSettingsDto Settings,
    IReadOnlyList<UserGrammarDto> UserGrammar,
    IReadOnlyList<GrammarExampleDto> GrammarExamples,
    IReadOnlyList<GrammarPointDto> GrammarPoints);

public sealed record DailyStat(string Date, int Reviews, int Again, int NewCards);
public sealed record StatsDto(IReadOnlyList<DailyStat> Daily, double Retention, int TotalWords, int Learning, int Known);

// ---- levels -----------------------------------------------------------------------------------

public sealed record LevelProgressDto(JlptLevel Level, int Total, int InLibrary, int Known, int GrammarTotal = 0, int GrammarInLibrary = 0, int GrammarKnown = 0);
public sealed record LevelWordDto(int JmdictId, string? Kanji, string Kana, IReadOnlyList<string> Zh, int? FreqRank, bool InLibrary);

// ---- audio ------------------------------------------------------------------------------------

public sealed record TtsVoice(int Id, string Speaker, string Style);

// ---- admin ------------------------------------------------------------------------------------

public sealed record InviteDto(string Code, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, int MaxUses, int Uses);
public sealed record CreateInviteRequest(int? ExpiresInDays, int? MaxUses);
public sealed record UserQuota(int OcrPerDay, int StorageMb);
public sealed record AdminUserDto(long Id, string Username, UserRole Role, bool Disabled, DateTimeOffset CreatedAt, int WordCount, int OcrToday, UserQuota Quota);
public sealed record QuotaPatch(int? OcrPerDay, int? StorageMb);
public sealed record AdminUserPatch(UserRole? Role, bool? Disabled, QuotaPatch? Quota);
public sealed record AdminStatsDto(int Users, int Words, int Sources, IReadOnlyDictionary<string, int> Queue, long DiskMb);

public sealed record HealthDto(string Status, bool Db, bool Voicevox, bool Llm, bool Ocr);

// ---- grammar ----------------------------------------------------------------------------------

/// <summary>A text in Chinese (local-LLM translation, null until done) and the published English.</summary>
public sealed record GrammarText(string? Zh, string? En);

/// <summary>A published example sentence; spans locate the pattern (may be empty).</summary>
public sealed record GrammarSourceExample(string Ja, string? En, IReadOnlyList<int[]> Spans);

/// <summary>A grammar point of the catalog (hanabira.org, CC BY 4.0).</summary>
/// <param name="Detectable">false: no reliable rule, so it is never detected in articles (still learnable).</param>
public sealed record GrammarPointDto(
    int Id,
    JlptLevel Level,
    string Pattern,
    string? Romaji,
    GrammarText Meaning,
    GrammarText Explanation,
    GrammarText Formation,
    bool ZhPending,
    IReadOnlyList<GrammarSourceExample> Examples,
    bool Detectable,
    DateTimeOffset UpdatedAt);

public sealed record GrammarListItemDto(int Id, JlptLevel Level, string Pattern, string? MeaningZh, string? MeaningEn, bool Detectable, WordStatus Status, long? UserGrammarId);

public sealed record UserGrammarDto(long Id, int GrammarId, WordStatus Status, string? Note, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt);

public sealed record GrammarExampleDto
{
    public required long Id { get; init; }
    public required long UserGrammarId { get; init; }
    public required string Text { get; init; }
    public required IReadOnlyList<int[]> Spans { get; init; }
    public string? Translation { get; init; }
    public TranslationSource? TranslationSource { get; init; }
    public bool TranslationPending { get; init; }
    public long? SourceId { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? DeletedAt { get; init; }
}

public sealed record GrammarDetailDto(GrammarPointDto Point, UserGrammarDto? Mine, IReadOnlyList<GrammarExampleDto> Examples, IReadOnlyList<CardDto> Cards);

/// <summary>Spans are relative to <paramref name="Text"/>.</summary>
public sealed record GrammarSentenceInput(string? Text, List<int[]>? Spans, long? SourceId);
public sealed record AddGrammarRequest(GrammarSentenceInput? Sentence, List<CardType>? CardTypes);

/// <summary>PATCH /user-grammar/{id}; absent properties are left unchanged.</summary>
public sealed class UserGrammarPatch
{
    public WordStatus? Status { get; set; }
    public bool HasNote { get; private set; }
    private string? _note;
    public string? Note { get => _note; set { _note = value; HasNote = true; } }
}

public sealed record ExplainSentenceRequest(string? Text);
public sealed record ExplainedPoint(int GrammarId, JlptLevel Level, string Pattern, string Note);
public sealed record SentenceExplanationDto(AiStatus Status, string? Translation, IReadOnlyList<ExplainedPoint> Points, string? Error);
