using System.Text.Json;
using System.Text.Json.Serialization;
using Kotoba.Core.Contracts;

namespace Kotoba.Core;

// ---- Japanese text analysis -------------------------------------------------------------------

/// <summary>Tokenizes Japanese text into sentences of display chunks (thread-safe).</summary>
public interface ITextAnalyzer
{
    TextAnalysis Analyze(string text);
}

/// <summary>JMdict kanji/kana headwords, used to validate long-unit merges.</summary>
public interface IHeadwordIndex
{
    bool Contains(string headword);
    /// <summary>JMdict id for a (headword, hiragana reading) pair, or null.</summary>
    int? Lookup(string headword, string? reading);
}

public sealed record TextAnalysis(string Text, IReadOnlyList<SentenceSpan> Sentences);

/// <param name="Morphemes">UniDic short units of the sentence (used by grammar matching).</param>
public sealed record SentenceSpan(int Start, int End, IReadOnlyList<Chunk> Chunks, IReadOnlyList<Morpheme>? Morphemes = null);

/// <summary>
/// A UniDic short unit. Offsets are UTF-16 indices into the analysed text. Lemma is UniDic's
/// normalized lemma (事, 有る); Base is the dictionary form as written (ある); readings are hiragana.
/// </summary>
public sealed record Morpheme(string Surface, int Start, int End, string Pos1, string Pos2, string CForm, string Lemma, string Reading, string Base, string BaseReading);

/// <summary>
/// A display chunk (content word + trailing auxiliaries) before per-user/dictionary enrichment.
/// Offsets are UTF-16 indices into the analysed text.
/// </summary>
public sealed record Chunk
{
    public required string Text { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public required bool Clickable { get; init; }
    public string? Lemma { get; init; }
    /// <summary>Hiragana reading of the lemma.</summary>
    public string? Reading { get; init; }
    public PosCategory? Pos { get; init; }
    public VerbClass? VerbClass { get; init; }
    public bool Suru { get; init; }
    public bool Proper { get; init; }
    public required IReadOnlyList<RubySegment> Ruby { get; init; }
    /// <summary>Short units when this chunk is a merged compound.</summary>
    public IReadOnlyList<Chunk>? Parts { get; init; }
    /// <summary>JMdict id when the long-unit merger matched a headword.</summary>
    public int? JmdictId { get; init; }
    /// <summary>Surface form of the content word (for frequency lookup).</summary>
    public string? Surface { get; init; }
}

// ---- spaced repetition ------------------------------------------------------------------------

/// <summary>FSRS card state (ts-fsrs 6.0.1 FSRS-6 card shape).</summary>
public sealed record FsrsCard
{
    public required long CardId { get; init; }
    public required DateTimeOffset DueAt { get; init; }
    public DateTimeOffset? LastReviewAt { get; init; }
    public double Stability { get; init; }
    public double Difficulty { get; init; }
    public CardState State { get; init; }
    public string ScheduleStatus { get; init; } = "new";
    public int LearningStep { get; init; }
    public int ScheduledDays { get; init; }
    public int Reps { get; init; }
    public int Lapses { get; init; }
}

public sealed record FsrsReviewLog(long CardId, int Rating, DateTimeOffset ReviewTime, CardState State, int ScheduledDays, int LearningStep, double Stability, double Difficulty, DateTimeOffset DueAt);

public sealed record FsrsLogInput(int Rating, DateTimeOffset ReviewedAt);

public interface ISrsScheduler
{
    FsrsCard NewCard(long cardId, DateTimeOffset now);
    (FsrsCard Card, FsrsReviewLog Log) Review(FsrsCard card, int rating, DateTimeOffset now);
    IReadOnlyDictionary<int, FsrsCard> Preview(FsrsCard card, DateTimeOffset now);
    /// <summary>Replays a review history (already ordered) from a new card created at <paramref name="createdAt"/>.</summary>
    FsrsCard Replay(long cardId, DateTimeOffset createdAt, IEnumerable<FsrsLogInput> logs);
}

// ---- OCR --------------------------------------------------------------------------------------

/// <summary>Raw OCR output in reading order. Box: 4 points clockwise from top-left, image px.</summary>
public sealed record OcrResult(int Width, int Height, IReadOnlyList<OcrResultLine> Lines);

/// <param name="Chars">One box per character of <paramref name="Text"/> located in the image (see
/// Kotoba.Ocr.CharLayout); null when not computed, then the line box is split evenly.</param>
public sealed record OcrResultLine(double[][] Box, string Text, bool Vertical, double Score, IReadOnlyList<OcrChar>? Chars = null);

/// <summary>Where one recognised character sits: its box (4 points, clockwise from top-left) and the
/// run (column of vertical text, row of horizontal text) it belongs to within its line or block.</summary>
public sealed record OcrChar(double[][] Box, int Run);

public interface IOcrEngine
{
    Task<OcrResult> RecognizeAsync(string imagePath, CancellationToken ct);
}

public interface IMangaOcr
{
    Task<OcrResult> RecognizeAsync(string imagePath, CancellationToken ct);
}

// ---- background jobs --------------------------------------------------------------------------

public static class Queues
{
    public const string General = "general";
    public const string Llm = "llm";
    public const string Tts = "tts";
    public const string Ocr = "ocr";
    public const string Manga = "manga";
}

public static class JobTypes
{
    public const string Ocr = "ocr";
    public const string Analyze = "analyze";
    public const string AiGloss = "ai_gloss";
    public const string Translate = "translate";
    /// <summary>Translate a grammar point's English explanation into Chinese (Kotoba.Import.GrammarImporter queues these).</summary>
    public const string GrammarZh = "grammar_zh";
    /// <summary>AI grammar analysis of one sentence (POST /sentences/explain).</summary>
    public const string SentenceExplain = "sentence_explain";
    /// <summary>Analyse one part of an imported work (POST /works queues these).</summary>
    public const string AnalyzeText = "analyze_text";
}

public sealed record JobRequest(string Queue, string Type, JsonElement Payload, int Priority = 0, long? UserId = null, DateTimeOffset? RunAt = null, int MaxAttempts = 5);

public sealed record JobContext(long JobId, string Queue, string Type, JsonElement Payload, long? UserId, int Attempt, int MaxAttempts)
{
    public bool IsLastAttempt => Attempt >= MaxAttempts;
}

public interface IJobHandler
{
    string Type { get; }
    Task HandleAsync(JobContext job, CancellationToken ct);
}

/// <summary>Thrown by a handler for failures that must not be retried.</summary>
public sealed class PermanentJobFailure(string message, Exception? inner = null) : Exception(message, inner);

// ---- local inference services -----------------------------------------------------------------

public interface ILlmClient
{
    /// <summary>JSON-schema constrained chat completion; returns the raw JSON content.</summary>
    Task<string> CompleteJsonAsync(string system, string user, JsonElement schema, CancellationToken ct, int maxTokens = 400);
    Task<bool> IsHealthyAsync(CancellationToken ct);
}

public interface ITtsClient
{
    Task<IReadOnlyList<TtsVoice>> GetVoicesAsync(CancellationToken ct);
    /// <summary>Synthesizes text; for single words pass the hiragana reading and accent positions.</summary>
    Task<byte[]> SynthesizeAsync(string text, int voiceId, string? reading, IReadOnlyList<int>? pitch, CancellationToken ct);
    Task<bool> IsHealthyAsync(CancellationToken ct);
}

// ---- JSON -------------------------------------------------------------------------------------

/// <summary>Writes timestamps as ISO-8601 UTC with millisecond precision: 2026-12-04T09:30:00.000Z.</summary>
public sealed class UtcDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        DateTimeOffset.Parse(reader.GetString()!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
}

public static class KotobaJson
{
    /// <summary>Contract serialization: camelCase, enums by wire name, nulls written.</summary>
    public static readonly JsonSerializerOptions Options = Create();

    public static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            NumberHandling = JsonNumberHandling.Strict,
        };
        o.Converters.Add(new UtcDateTimeOffsetConverter());
        return o;
    }

    public static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Options);
}
