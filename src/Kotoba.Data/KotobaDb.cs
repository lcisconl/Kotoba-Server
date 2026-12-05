using System.Data.Common;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Kotoba.Data;

/// <summary>Connection strings and paths shared by the API, worker and importer.</summary>
public sealed class DataOptions
{
    /// <summary>App role (non-owner; RLS applies).</summary>
    public string AppConnectionString { get; set; } = "";
    /// <summary>Owner role, used only for migrations and bulk imports.</summary>
    public string OwnerConnectionString { get; set; } = "";
    /// <summary>Password the migrator sets on the app role (created when missing).</summary>
    public string? AppRolePassword { get; set; }
    public string AppRoleName { get; set; } = "kotoba_app";
}

/// <summary>
/// Ambient user for row-level security. The HTTP pipeline and job handlers open a scope; the
/// connection interceptor copies it into the session setting <c>app.user_id</c> on every open.
/// </summary>
public static class UserContext
{
    private static readonly AsyncLocal<long?> Current = new();

    public static long? UserId => Current.Value;

    public static IDisposable Begin(long? userId)
    {
        var previous = Current.Value;
        Current.Value = userId;
        return new Scope(previous);
    }

    private sealed class Scope(long? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }

    /// <summary>Sets app.user_id on an open connection (for raw Npgsql commands).</summary>
    public static async Task ApplyAsync(DbConnection connection, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "select set_config('app.user_id', @uid, false)";
        var p = cmd.CreateParameter();
        p.ParameterName = "uid";
        p.Value = UserId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        cmd.Parameters.Add(p);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static void Apply(DbConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "select set_config('app.user_id', @uid, false)";
        var p = cmd.CreateParameter();
        p.ParameterName = "uid";
        p.Value = UserId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        cmd.Parameters.Add(p);
        cmd.ExecuteNonQuery();
    }
}

/// <summary>
/// Sets <c>app.user_id</c> whenever EF opens a pooled connection, so a connection never carries a
/// previous user's id (an empty value makes every RLS policy match nothing: fail closed).
/// </summary>
public sealed class RlsConnectionInterceptor : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
        UserContext.Apply(connection);

    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default) =>
        UserContext.ApplyAsync(connection, cancellationToken);
}

public sealed class KotobaDb(DbContextOptions<KotobaDb> options) : DbContext(options)
{
    public DbSet<AppMeta> AppMeta => Set<AppMeta>();
    public DbSet<User> Users => Set<User>();
    public DbSet<Invite> Invites => Set<Invite>();
    public DbSet<AuthSession> AuthSessions => Set<AuthSession>();
    public DbSet<RetiredRefreshToken> RetiredRefreshTokens => Set<RetiredRefreshToken>();
    public DbSet<UsageCounter> UsageCounters => Set<UsageCounter>();
    public DbSet<UserSettingsRow> UserSettings => Set<UserSettingsRow>();
    public DbSet<SourceRow> Sources => Set<SourceRow>();
    public DbSet<WorkRow> Works => Set<WorkRow>();
    public DbSet<WordRow> Words => Set<WordRow>();
    public DbSet<ExampleRow> Examples => Set<ExampleRow>();
    public DbSet<CardRow> Cards => Set<CardRow>();
    public DbSet<ReviewLogRow> ReviewLogs => Set<ReviewLogRow>();
    public DbSet<DictEntryRow> DictEntries => Set<DictEntryRow>();
    public DbSet<DictHeadword> DictHeadwords => Set<DictHeadword>();
    public DbSet<WiktEntry> WiktEntries => Set<WiktEntry>();
    public DbSet<KanjiRow> Kanji => Set<KanjiRow>();
    public DbSet<JlptWord> JlptWords => Set<JlptWord>();
    public DbSet<WordFreq> WordFreq => Set<WordFreq>();
    public DbSet<PitchAccent> PitchAccents => Set<PitchAccent>();
    public DbSet<TatoebaPair> TatoebaPairs => Set<TatoebaPair>();
    public DbSet<TatoebaIndex> TatoebaIndex => Set<TatoebaIndex>();
    public DbSet<AiGloss> AiGlosses => Set<AiGloss>();
    public DbSet<SentenceTranslation> SentenceTranslations => Set<SentenceTranslation>();
    public DbSet<JobRow> Jobs => Set<JobRow>();
    public DbSet<WorkerHeartbeat> WorkerHeartbeats => Set<WorkerHeartbeat>();
    public DbSet<GrammarPointRow> GrammarPoints => Set<GrammarPointRow>();
    public DbSet<UserGrammarRow> UserGrammar => Set<UserGrammarRow>();
    public DbSet<GrammarExampleRow> GrammarExamples => Set<GrammarExampleRow>();
    public DbSet<SentenceExplanationRow> SentenceExplanations => Set<SentenceExplanationRow>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AppMeta>().ToTable("app_meta").HasKey(x => x.Key);
        b.Entity<AppMeta>().Property(x => x.Value).HasColumnType("jsonb");
        b.Entity<User>().ToTable("users");
        b.Entity<Invite>().ToTable("invites").HasKey(x => x.Code);
        b.Entity<AuthSession>().ToTable("auth_sessions");
        b.Entity<RetiredRefreshToken>().ToTable("retired_refresh_tokens").HasKey(x => x.TokenHash);
        b.Entity<UsageCounter>().ToTable("usage_counters").HasKey(x => new { x.UserId, x.Day });
        b.Entity<UserSettingsRow>().ToTable("user_settings").HasKey(x => x.UserId);
        b.Entity<SourceRow>().ToTable("sources");
        b.Entity<WorkRow>().ToTable("works");
        foreach (var p in new[] { nameof(SourceRow.Ocr), nameof(SourceRow.Analysis), nameof(SourceRow.Difficulty) })
            b.Entity<SourceRow>().Property(p).HasColumnType("jsonb");
        b.Entity<WordRow>().ToTable("words");
        b.Entity<WordRow>().HasIndex(x => x.Tags).HasMethod("gin");
        b.Entity<ExampleRow>().ToTable("examples");
        b.Entity<CardRow>().ToTable("cards");
        b.Entity<ReviewLogRow>().ToTable("review_logs");
        b.Entity<DictEntryRow>().ToTable("dict_entries").HasKey(x => x.JmdictId);
        b.Entity<DictEntryRow>().Property(x => x.JmdictId).ValueGeneratedNever();
        b.Entity<DictEntryRow>().Property(x => x.Senses).HasColumnType("jsonb");
        b.Entity<DictEntryRow>().HasIndex(x => x.Kanji).HasMethod("gin");
        b.Entity<DictEntryRow>().HasIndex(x => x.Kana).HasMethod("gin");
        b.Entity<DictHeadword>().ToTable("dict_headwords").HasKey(x => new { x.Headword, x.JmdictId });
        b.Entity<WiktEntry>().ToTable("wikt_entries");
        b.Entity<KanjiRow>().ToTable("kanji").HasKey(x => x.Literal);
        b.Entity<JlptWord>().ToTable("jlpt_words").HasKey(x => new { x.JmdictId, x.Level });
        b.Entity<WordFreq>().ToTable("word_freq").HasKey(x => x.Word);
        b.Entity<PitchAccent>().ToTable("pitch_accents").HasKey(x => new { x.Word, x.Reading });
        b.Entity<TatoebaPair>().ToTable("tatoeba_pairs").HasKey(x => x.JaId);
        b.Entity<TatoebaPair>().Property(x => x.JaId).ValueGeneratedNever();
        b.Entity<TatoebaIndex>().ToTable("tatoeba_index").HasKey(x => new { x.Lemma, x.Reading, x.JaId });
        b.Entity<AiGloss>().ToTable("ai_glosses").HasKey(x => new { x.Lemma, x.Reading });
        b.Entity<SentenceTranslation>().ToTable("sentence_translations").HasKey(x => x.TextHash);
        b.Entity<JobRow>().ToTable("jobs");
        b.Entity<JobRow>().Property(x => x.Payload).HasColumnType("jsonb");
        b.Entity<JobRow>().Property(x => x.Result).HasColumnType("jsonb");
        b.Entity<WorkerHeartbeat>().ToTable("worker_heartbeats").HasKey(x => x.WorkerId);
        b.Entity<GrammarPointRow>().ToTable("grammar_points");
        foreach (var p in new[] { nameof(GrammarPointRow.Zh), nameof(GrammarPointRow.Examples), nameof(GrammarPointRow.Rules) })
            b.Entity<GrammarPointRow>().Property(p).HasColumnType("jsonb");
        b.Entity<UserGrammarRow>().ToTable("user_grammar");
        b.Entity<GrammarExampleRow>().ToTable("grammar_examples");
        b.Entity<GrammarExampleRow>().Property(x => x.Spans).HasColumnType("jsonb");
        b.Entity<SentenceExplanationRow>().ToTable("sentence_explanations").HasKey(x => x.TextHash);
        b.Entity<SentenceExplanationRow>().Property(x => x.Result).HasColumnType("jsonb");

        // Column names: snake_case of the property name (examples.start_offset etc.).
        foreach (var entity in b.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
                property.SetColumnName(SnakeCase(property.Name));
        }
    }

    public static string SnakeCase(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0) sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    public static void Configure(DbContextOptionsBuilder options, NpgsqlDataSource dataSource)
    {
        options.UseNpgsql(dataSource, o => o.CommandTimeout(120));
        options.AddInterceptors(new RlsConnectionInterceptor());
        // Per-user singleton rows (user_settings) are read with a bare FirstOrDefault: RLS leaves exactly one row.
        options.ConfigureWarnings(w => w.Ignore(CoreEventId.FirstWithoutOrderByAndFilterWarning));
    }
}
