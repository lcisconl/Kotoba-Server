using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json.Serialization;

namespace Kotoba.Core.Contracts;

// Contract enumerations (docs/api.md). Wire names are given explicitly so JSON, query strings
// and database text columns all use exactly the contract spelling.

[JsonConverter(typeof(JsonStringEnumConverter<PosCategory>))]
public enum PosCategory
{
    [JsonStringEnumMemberName("noun")] Noun,
    [JsonStringEnumMemberName("verb")] Verb,
    [JsonStringEnumMemberName("i_adj")] IAdj,
    [JsonStringEnumMemberName("na_adj")] NaAdj,
    [JsonStringEnumMemberName("adverb")] Adverb,
    [JsonStringEnumMemberName("other")] Other,
}

[JsonConverter(typeof(JsonStringEnumConverter<VerbClass>))]
public enum VerbClass
{
    [JsonStringEnumMemberName("godan")] Godan,
    [JsonStringEnumMemberName("ichidan")] Ichidan,
    [JsonStringEnumMemberName("suru")] Suru,
    [JsonStringEnumMemberName("kuru")] Kuru,
}

/// <summary>Ordered easiest → hardest.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JlptLevel>))]
public enum JlptLevel
{
    [JsonStringEnumMemberName("N5")] N5,
    [JsonStringEnumMemberName("N4")] N4,
    [JsonStringEnumMemberName("N3")] N3,
    [JsonStringEnumMemberName("N2")] N2,
    [JsonStringEnumMemberName("N1")] N1,
    [JsonStringEnumMemberName("beyond")] Beyond,
}

[JsonConverter(typeof(JsonStringEnumConverter<WordStatus>))]
public enum WordStatus
{
    [JsonStringEnumMemberName("new")] New,
    [JsonStringEnumMemberName("learning")] Learning,
    [JsonStringEnumMemberName("known")] Known,
    [JsonStringEnumMemberName("ignored")] Ignored,
}

[JsonConverter(typeof(JsonStringEnumConverter<CardType>))]
public enum CardType
{
    [JsonStringEnumMemberName("recognition")] Recognition,
    [JsonStringEnumMemberName("recall")] Recall,
    [JsonStringEnumMemberName("listening")] Listening,
    /// <summary>Grammar: sentence with the pattern highlighted → recall its meaning and use.</summary>
    [JsonStringEnumMemberName("grammar_usage")] GrammarUsage,
    /// <summary>Grammar: the pattern blanked out of a sentence → recall the form.</summary>
    [JsonStringEnumMemberName("grammar_cloze")] GrammarCloze,
}

/// <summary>How a detected grammar point is shown in the reader.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GrammarHitDisplay>))]
public enum GrammarHitDisplay
{
    /// <summary>Underlined (when the grammar toggle is on) and listed in the sentence panel.</summary>
    [JsonStringEnumMemberName("highlight")] Highlight,
    /// <summary>Very common or ambiguous: listed in the sentence panel only.</summary>
    [JsonStringEnumMemberName("panel")] Panel,
}

[JsonConverter(typeof(JsonStringEnumConverter<AiStatus>))]
public enum AiStatus
{
    [JsonStringEnumMemberName("pending")] Pending,
    [JsonStringEnumMemberName("done")] Done,
    [JsonStringEnumMemberName("failed")] Failed,
}

[JsonConverter(typeof(JsonStringEnumConverter<SourceType>))]
public enum SourceType
{
    [JsonStringEnumMemberName("text")] Text,
    [JsonStringEnumMemberName("url")] Url,
    [JsonStringEnumMemberName("image")] Image,
    [JsonStringEnumMemberName("manual")] Manual,
}

[JsonConverter(typeof(JsonStringEnumConverter<MeaningSource>))]
public enum MeaningSource
{
    [JsonStringEnumMemberName("custom")] Custom,
    [JsonStringEnumMemberName("tomoshi")] Tomoshi,
    [JsonStringEnumMemberName("wiktionary")] Wiktionary,
    [JsonStringEnumMemberName("ai")] Ai,
    [JsonStringEnumMemberName("none")] None,
}

[JsonConverter(typeof(JsonStringEnumConverter<TranslationSource>))]
public enum TranslationSource
{
    [JsonStringEnumMemberName("custom")] Custom,
    [JsonStringEnumMemberName("ai")] Ai,
}

[JsonConverter(typeof(JsonStringEnumConverter<UserRole>))]
public enum UserRole
{
    [JsonStringEnumMemberName("user")] User,
    [JsonStringEnumMemberName("admin")] Admin,
}

[JsonConverter(typeof(JsonStringEnumConverter<OcrMode>))]
public enum OcrMode
{
    [JsonStringEnumMemberName("general")] General,
    [JsonStringEnumMemberName("manga")] Manga,
}

[JsonConverter(typeof(JsonStringEnumConverter<PublicJobType>))]
public enum PublicJobType
{
    [JsonStringEnumMemberName("ocr")] Ocr,
    [JsonStringEnumMemberName("ai_gloss")] AiGloss,
    [JsonStringEnumMemberName("translate")] Translate,
}

[JsonConverter(typeof(JsonStringEnumConverter<PublicJobStatus>))]
public enum PublicJobStatus
{
    [JsonStringEnumMemberName("queued")] Queued,
    [JsonStringEnumMemberName("running")] Running,
    [JsonStringEnumMemberName("done")] Done,
    [JsonStringEnumMemberName("failed")] Failed,
}

/// <summary>ts-fsrs State numbering.</summary>
public enum CardState
{
    New = 0,
    Learning = 1,
    Review = 2,
    Relearning = 3,
}

/// <summary>Maps contract enums to and from their wire names (JSON, query strings, DB text).</summary>
public static class Wire
{
    private static readonly ConcurrentDictionary<Type, (Dictionary<object, string> ToName, Dictionary<string, object> FromName)> Cache = new();

    private static (Dictionary<object, string> ToName, Dictionary<string, object> FromName) Maps(Type t) =>
        Cache.GetOrAdd(t, static type =>
        {
            var to = new Dictionary<object, string>();
            var from = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.Static))
            {
                var value = f.GetValue(null)!;
                var name = f.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name ?? f.Name;
                to[value] = name;
                from[name] = value;
            }
            return (to, from);
        });

    public static string Name<T>(T value) where T : struct, Enum => Maps(typeof(T)).ToName[value];

    public static string? Name<T>(T? value) where T : struct, Enum => value is { } v ? Name(v) : null;

    public static T Parse<T>(string name) where T : struct, Enum =>
        TryParse<T>(name, out var v) ? v : throw new FormatException($"'{name}' is not a valid {typeof(T).Name}");

    public static bool TryParse<T>(string? name, out T value) where T : struct, Enum
    {
        if (name is not null && Maps(typeof(T)).FromName.TryGetValue(name, out var o))
        {
            value = (T)o;
            return true;
        }
        value = default;
        return false;
    }

    public static T? ParseOrNull<T>(string? name) where T : struct, Enum => TryParse<T>(name, out var v) ? v : null;
}
