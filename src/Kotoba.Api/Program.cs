using System.Text;
using System.Threading.RateLimiting;
using Kotoba.Api.Endpoints;
using Kotoba.Api.Infrastructure;
using Kotoba.Api.Services;
using Kotoba.Core;
using Kotoba.Data;
using Kotoba.Data.Jobs;
using Kotoba.Import;
using Kotoba.Srs;
using Kotoba.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

// Startup self-test: ICU must be present, otherwise NFKC silently does nothing (docs/backend-stack.md §1).
if ("ｶﾞ".Normalize(NormalizationForm.FormKC) != "ガ")
{
    Console.Error.WriteLine("FATAL: Unicode normalization unavailable (InvariantGlobalization or missing ICU)");
    return 2;
}

if (args.Contains("--healthcheck")) return await KotobaCli.HealthcheckAsync();
// The command is the first argument; none, or an option first (--urls …), means serve.
var mode = args.Length > 0 && !args[0].StartsWith('-') ? args[0] : "serve";
if (mode is not ("serve" or "migrate" or "create-admin" or "import"))
{
    Console.Error.WriteLine($"Unknown command '{mode}'. Usage: Kotoba.Api [serve | migrate | import <what…> | create-admin --username <name> --password <password>]");
    return 2;
}
using var commandMark = mode == "serve" ? null : KotobaCli.MarkCommand();

var builder = WebApplication.CreateBuilder(args.Where(a => a is not ("serve" or "migrate" or "create-admin" or "import")).ToArray());
var kotoba = builder.Configuration.GetSection("Kotoba").Get<KotobaOptions>() ?? new KotobaOptions();
var data = new DataOptions
{
    AppConnectionString = builder.Configuration.GetConnectionString("App") ?? "",
    OwnerConnectionString = builder.Configuration.GetConnectionString("Owner") ?? "",
    AppRolePassword = builder.Configuration["Kotoba:AppRolePassword"],
    AppRoleName = builder.Configuration["Kotoba:AppRoleName"] ?? "kotoba_app",
};

var services = builder.Services;
services.AddSingleton(kotoba);
services.AddSingleton(TimeProvider.System);
services.AddKotobaData(data);
services.AddMemoryCache();
services.AddHttpContextAccessor();
services.AddSingleton<JwtKeyStore>();
services.AddSingleton<TokenService>();
services.AddSingleton<PasswordHasher>();
services.AddSingleton<ISrsScheduler, Fsrs6Scheduler>();
services.AddSingleton<HeadwordIndexProvider>();
services.AddHostedService(sp => sp.GetRequiredService<HeadwordIndexProvider>());
services.AddSingleton<ITextAnalyzer>(sp => new LazyAnalyzer(kotoba.UniDic, () => sp.GetRequiredService<HeadwordIndexProvider>().Current));
services.AddSingleton<GrammarCatalogProvider>();
services.AddHostedService(sp => sp.GetRequiredService<GrammarCatalogProvider>());
services.AddSingleton<LevelEstimator>();
services.AddSingleton(_ => new ArticleExtractor());
services.AddHttpClient<ILlmClient, LlamaClient>(c => c.Timeout = TimeSpan.FromSeconds(180));
services.AddHttpClient<ITtsClient, VoicevoxClient>(c => c.Timeout = TimeSpan.FromSeconds(60));
services.AddScoped<TtsService>();
services.AddScoped<DictionaryService>();
services.AddScoped<Mapper>();
services.AddScoped<AnalysisService>();
services.AddScoped<WorkService>();
services.AddScoped<WordService>();
services.AddScoped<ReviewService>();
services.AddScoped<GrammarService>();
services.AddScoped<UserTime>();
services.AddScoped<IJobHandler, AnalyzeImageHandler>();
services.AddScoped<IJobHandler, AiGlossHandler>();
services.AddScoped<IJobHandler, TranslateHandler>();
services.AddScoped<IJobHandler, GrammarTranslateHandler>();
services.AddScoped<IJobHandler, SentenceExplainHandler>();
services.AddScoped<IJobHandler, AnalyzeTextHandler>();
services.AddSingleton<DictionaryImporter>(sp => new DictionaryImporter(new DataPaths(kotoba.DataRoot), sp.GetRequiredService<ILogger<DictionaryImporter>>()));
if (kotoba.RunJobs && mode == "serve")
{
    services.AddQueueWorker(o =>
    {
        o.Queues.Add(new QueueSpec(Queues.General, 2));
        o.Queues.Add(new QueueSpec(Queues.Llm, 1, Heavy: true));
    });
}

services.ConfigureHttpJsonOptions(o =>
{
    var src = KotobaJson.Options;
    o.SerializerOptions.PropertyNamingPolicy = src.PropertyNamingPolicy;
    o.SerializerOptions.PropertyNameCaseInsensitive = true;
    o.SerializerOptions.DefaultIgnoreCondition = src.DefaultIgnoreCondition;
    o.SerializerOptions.NumberHandling = src.NumberHandling;
    o.SerializerOptions.Converters.Add(new UtcDateTimeOffsetConverter());
});
services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = 16 * 1024 * 1024);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 20 * 1024 * 1024);

services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure<TokenService, IMemoryCache, IServiceScopeFactory>((o, tokens, cache, scopes) =>
{
    o.MapInboundClaims = false;
    o.TokenValidationParameters = tokens.ValidationParameters();
    o.Events = new JwtBearerEvents
    {
        OnTokenValidated = async ctx =>
        {
            var uid = ctx.Principal!.UserId();
            var sid = ctx.Principal!.SessionId();
            var key = $"auth:{uid}:{sid}";
            if (!cache.TryGetValue(key, out bool ok))
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<KotobaDb>();
                var user = await db.Users.AsNoTracking().Where(u => u.Id == uid).Select(u => new { u.Disabled }).FirstOrDefaultAsync();
                var sessionOk = sid is null || await db.AuthSessions.AnyAsync(s => s.Id == sid && s.RevokedAt == null);
                ok = user is { Disabled: false } && sessionOk;
                cache.Set(key, ok, TimeSpan.FromSeconds(30));
            }
            if (!ok) ctx.Fail("session revoked");
        },
        OnChallenge = async ctx =>
        {
            ctx.HandleResponse();
            await ProblemWriter.WriteAsync(ctx.HttpContext, 401, ErrorCodes.TokenExpired, "登录已过期",
                ctx.AuthenticateFailure is SecurityTokenExpiredException ? "access token expired" : null);
        },
        OnForbidden = ctx => ProblemWriter.WriteAsync(ctx.HttpContext, 403, ErrorCodes.Forbidden, "没有权限"),
    };
});
services.AddAuthorizationBuilder().AddPolicy("admin", p => p.RequireAuthenticatedUser().RequireClaim("role", "admin"));

services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.OnRejected = (ctx, _) => new ValueTask(ProblemWriter.WriteAsync(ctx.HttpContext, 429, ErrorCodes.RateLimited, "请求太频繁，请稍后再试"));
    o.AddPolicy("auth", http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
// Any origin: clients send bearer tokens, never cookies, so a foreign page gains nothing.
services.AddCors(o => o.AddDefaultPolicy(p =>
    p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("Content-Disposition")));

var app = builder.Build();

if (mode == "serve" && KotobaCli.UnwritableFolder(kotoba) is { } folder)
{
    Console.Error.WriteLine($"FATAL: cannot write to {folder}. The API runs as UID 1654: run deploy/provision/provision.sh "
        + "(it prepares the data folders) or chown -R 1654:1654 that folder on the host.");
    return 1;
}

// Schema migrations run on every start (idempotent, one process at a time under an advisory lock),
// so deployments need no one-shot migrate container. Without an owner connection string (it only
// comes from the environment or appsettings.Development.json) they are left to the "migrate"
// command, so a newer image still runs under an older compose file with a separate migrate service.
// After a NAS reboot Docker starts containers in any order, so wait a while for Postgres.
if (mode == "migrate" || !string.IsNullOrWhiteSpace(data.OwnerConnectionString))
{
    const int attempts = 30;
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            await app.Services.GetRequiredService<Migrator>().MigrateAsync();
            break;
        }
        catch (InvalidOperationException e) when (string.IsNullOrWhiteSpace(data.OwnerConnectionString))
        {
            Console.Error.WriteLine($"FATAL: {e.Message} (set ConnectionStrings__Owner)");
            return 1;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InvalidPassword)
        {
            Console.Error.WriteLine($"FATAL: {e.MessageText}. KOTOBA_OWNER_DB_PASSWORD in .env must be the password the "
                + "database was first created with (changing it later does not change the database).");
            return 1;
        }
        // "tuple concurrently updated": the GRANTs collided with an import's TRUNCATE; just try again.
        catch (NpgsqlException e) when ((e.IsTransient || e is PostgresException { SqlState: PostgresErrorCodes.InternalError, MessageText: "tuple concurrently updated" }) && attempt < attempts)
        {
            Console.Error.WriteLine($"Database not ready ({e.Message}), retrying in 2 s");
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
        catch (NpgsqlException e) when (e.IsTransient)
        {
            Console.Error.WriteLine($"FATAL: database not reachable after {attempts} attempts: {e.Message}");
            return 1;
        }
    }
}

switch (mode)
{
    case "migrate":
        await KotobaCli.BootstrapAdminAsync(app.Services, builder.Configuration);
        Console.WriteLine("Migrations applied.");
        return 0;
    case "create-admin":
        return await KotobaCli.CreateAdminAsync(app.Services, args);
    case "import":
        return await KotobaCli.ImportAsync(app.Services, kotoba, data, args.SkipWhile(a => a != "import").Skip(1).ToArray());
}

app.UseMiddleware<ProblemMiddleware>();
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.Use(async (ctx, next) =>
{
    long? uid = ctx.User.Identity?.IsAuthenticated == true && long.TryParse(ctx.User.FindFirst("sub")?.Value, out var id) ? id : null;
    using (UserContext.Begin(uid)) await next(ctx);
});
app.UseAuthorization();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
var api = app.MapGroup("/api");
AuthEndpoints.Map(api);
ContentEndpoints.Map(api);
WorkEndpoints.Map(api);
LearningEndpoints.Map(api);
GrammarEndpoints.Map(api);
AdminEndpoints.Map(api);
api.MapFallback(() => Results.Json(new Kotoba.Core.Contracts.Problem("接口不存在", 404, null, ErrorCodes.NotFound), KotobaJson.Options, "application/problem+json", 404));

await KotobaCli.BootstrapAdminAsync(app.Services, builder.Configuration);
await app.RunAsync();
return 0;

/// <summary>ITextAnalyzer that loads UniDic on first use (the API still starts when the dictionary is missing).</summary>
internal sealed class LazyAnalyzer(string dicDir, Func<IHeadwordIndex> index) : ITextAnalyzer
{
    private readonly Lazy<UniDicAnalyzer> _inner = new(() =>
    {
        if (!File.Exists(Path.Combine(dicDir, "sys.dic"))) throw new ApiException(503, "dictionary_missing", "分词词典未安装", dicDir);
        return new UniDicAnalyzer(dicDir, index);
    });

    public TextAnalysis Analyze(string text) => _inner.Value.Analyze(text);
}

internal static class KotobaCli
{
    public static async Task<int> HealthcheckAsync()
    {
        var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")?.Split(';', ',')[0] ?? "8080";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var res = await http.GetAsync($"http://127.0.0.1:{port}/healthz");
            if (res.IsSuccessStatusCode) return 0;
        }
        catch (Exception)
        {
        }
        return CommandRunning() ? 0 : 1;
    }

    /// <summary>
    /// Marks a running command (import, migrate, create-admin). `docker compose run --rm api import all`
    /// starts a container that inherits the image's healthcheck but serves no HTTP; with the marker it
    /// counts as healthy while the command works, instead of turning "unhealthy" in the NAS's Docker UI.
    /// Only a command that is the container's main process (PID 1, as with `compose run`) is marked:
    /// the container lives exactly as long as it does, so the marker can never outlive it, and a
    /// command started with `docker exec` next to the server never hides a dead server.
    /// </summary>
    public static IDisposable? MarkCommand()
    {
        if (Environment.ProcessId != 1) return null;
        try
        {
            File.WriteAllText(CommandMarker, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return new CommandMark();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static readonly string CommandMarker = Path.Combine(Path.GetTempPath(), "kotoba-command.pid");

    private static bool CommandRunning()
    {
        try
        {
            if (!int.TryParse(File.ReadAllText(CommandMarker), out var pid) || pid != 1) return false;
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private sealed class CommandMark : IDisposable
    {
        public void Dispose()
        {
            try { File.Delete(CommandMarker); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The first data folder the API cannot create or write to (keys, uploads, audio, cache), or null.</summary>
    public static string? UnwritableFolder(KotobaOptions o)
    {
        foreach (var dir in new[] { o.Keys, o.Uploads, o.Audio, o.Cache })
        {
            try
            {
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, $".write-test-{Environment.ProcessId}");
                File.WriteAllText(probe, "");
                File.Delete(probe);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                return dir;
            }
        }
        return null;
    }

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    public static async Task<int> CreateAdminAsync(IServiceProvider sp, string[] args)
    {
        var username = Arg(args, "--username");
        var password = Arg(args, "--password");
        if (username is null || password is null)
        {
            Console.Error.WriteLine("usage: Kotoba.Api create-admin --username <name> --password <password>");
            return 1;
        }
        return await CreateUserAsync(sp, username, password, "admin") ? 0 : 1;
    }

    private static async Task<bool> CreateUserAsync(IServiceProvider sp, string username, string password, string role)
    {
        if (password.Length is < 8 or > 128)
        {
            Console.Error.WriteLine("Password must be 8–128 characters.");
            return false;
        }
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KotobaDb>();
        var hasher = scope.ServiceProvider.GetRequiredService<PasswordHasher>();
        var options = scope.ServiceProvider.GetRequiredService<KotobaOptions>();
        var norm = username.Trim().ToLowerInvariant();
        var existing = await db.Users.AsTracking().FirstOrDefaultAsync(u => u.UsernameNorm == norm);
        if (existing is not null)
        {
            existing.Role = role;
            existing.PasswordHash = await hasher.HashAsync(password);
            existing.Disabled = false;
            await db.SaveChangesAsync();
            Console.WriteLine($"Updated user {existing.Username} (role {role}).");
            return true;
        }
        var now = DateTimeOffset.UtcNow;
        var user = new User
        {
            Username = username.Trim(),
            UsernameNorm = norm,
            PasswordHash = await hasher.HashAsync(password),
            Role = role,
            OcrPerDay = options.DefaultOcrPerDay,
            StorageMb = options.DefaultStorageMb,
            CreatedAt = now,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        using (UserContext.Begin(user.Id))
        {
            await using var scope2 = sp.CreateAsyncScope();
            var db2 = scope2.ServiceProvider.GetRequiredService<KotobaDb>();
            db2.UserSettings.Add(new UserSettingsRow { UserId = user.Id, UpdatedAt = now });
            await db2.SaveChangesAsync();
        }
        Console.WriteLine($"Created {role} {user.Username}.");
        return true;
    }

    public static async Task BootstrapAdminAsync(IServiceProvider sp, IConfiguration config)
    {
        var username = config["KOTOBA_BOOTSTRAP_ADMIN_USERNAME"];
        var password = config["KOTOBA_BOOTSTRAP_ADMIN_PASSWORD"];
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password)) return;
        try
        {
            await using var scope = sp.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<KotobaDb>();
            if (await db.Users.AnyAsync()) return;
            await CreateUserAsync(sp, username, password, "admin");
        }
        // DbUpdateException: another process created the same user at the same moment.
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException or DbUpdateException)
        {
            Console.Error.WriteLine($"Bootstrap admin skipped: {e.Message}");
        }
    }

    public static async Task<int> ImportAsync(IServiceProvider sp, KotobaOptions kotoba, DataOptions data, string[] datasets)
    {
        var importer = sp.GetRequiredService<DictionaryImporter>();
        var logger = sp.GetRequiredService<ILogger<DictionaryImporter>>();
        var only = datasets.Length == 0 ? null : datasets;
        bool Want(string d) => only is null || only.Contains("all") || only.Contains(d);
        // JMdict first (the Tatoeba index uses its headwords for long-unit merging); grammar last (tokenizer).
        var first = (only is null || only.Contains("all") ? DictionaryImporter.Datasets : only).Where(d => d is not ("tatoeba" or "grammar")).ToArray();
        if (first.Length > 0)
        {
            var r = await importer.ImportAsync(data.OwnerConnectionString, null, first, CancellationToken.None);
            if (r.LevelModelSummary is not null) Console.WriteLine(r.LevelModelSummary);
        }
        if (Want("tatoeba") || Want("grammar"))
        {
            var index = new HeadwordIndex();
            await using (var conn = new NpgsqlConnection(data.OwnerConnectionString))
            {
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand("select jmdict_id, kanji, kana from dict_entries", conn);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync()) index.Add(r.GetInt32(0), r.GetFieldValue<string[]>(1), r.GetFieldValue<string[]>(2));
            }
            using var analyzer = new UniDicAnalyzer(kotoba.UniDic, () => index);
            if (Want("tatoeba"))
            {
                logger.LogInformation("Tokenizing Tatoeba with {Count} headwords", index.Count);
                await importer.ImportAsync(data.OwnerConnectionString, analyzer, ["tatoeba"], CancellationToken.None);
            }
            if (Want("grammar"))
            {
                var grammar = new GrammarImporter(new DataPaths(kotoba.DataRoot), sp.GetRequiredService<ILogger<GrammarImporter>>());
                Console.WriteLine(await grammar.ImportAsync(data.OwnerConnectionString, analyzer, null, CancellationToken.None));
            }
        }
        Console.WriteLine("Import finished.");
        return 0;
    }
}
