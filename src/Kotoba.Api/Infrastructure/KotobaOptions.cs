namespace Kotoba.Api.Infrastructure;

/// <summary>Configuration section "Kotoba" (appsettings.json / env Kotoba__X).</summary>
public sealed class KotobaOptions
{
    /// <summary>Root of dict/, models/, uploads/, keys/, audio/, cache/ (dev: G:\Kotoba\data, container: /data).</summary>
    public string DataRoot { get; set; } = "/data";
    public string? DictDir { get; set; }
    public string? UploadsDir { get; set; }
    public string? KeysDir { get; set; }
    public string? AudioDir { get; set; }
    public string? CacheDir { get; set; }

    public string VoicevoxUrl { get; set; } = "http://voicevox:50021";
    public string LlmUrl { get; set; } = "http://llama:8080";
    public string LlmModel { get; set; } = "qwen3-4b-instruct-2507";

    public string JwtIssuer { get; set; } = "kotoba";
    public string JwtAudience { get; set; } = "kotoba-app";
    public int AccessTokenMinutes { get; set; } = 15;
    public int RefreshTokenDays { get; set; } = 60;

    public int DefaultOcrPerDay { get; set; } = 50;
    public int DefaultStorageMb { get; set; } = 1024;
    public string DefaultTimeZone { get; set; } = "Asia/Tokyo";

    /// <summary>Allowed CORS origins for the Expo web build; empty = any origin (bearer tokens, no cookies).</summary>
    public string[] CorsOrigins { get; set; } = [];

    /// <summary>Run the general/llm job queues in this process (default true).</summary>
    public bool RunJobs { get; set; } = true;

    public string Dict => DictDir ?? Path.Combine(DataRoot, "dict");
    public string Uploads => UploadsDir ?? Path.Combine(DataRoot, "uploads");
    public string Keys => KeysDir ?? Path.Combine(DataRoot, "keys");
    public string Audio => AudioDir ?? Path.Combine(DataRoot, "audio");
    public string Cache => CacheDir ?? Path.Combine(DataRoot, "cache");
    public string UniDic => Path.Combine(Dict, "unidic-cwj-202512");
}
