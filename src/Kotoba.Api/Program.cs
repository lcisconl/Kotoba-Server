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

var mode = args.FirstOrDefault(a => !a.StartsWith('-')) ?? "serve";
if (args.Contains("--healthcheck")) return await KotobaCli.HealthcheckAsync();

var builder = WebApplication.CreateBuilder(args.Where(a => a is not ("migrate" or "create-admin" or "import")).ToArray());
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
services.AddCors(o => o.AddDefaultPolicy(p =>
{
    var origins = kotoba.CorsOrigins.Where(o => !string.IsNullOrWhiteSpace(o)).ToArray();
    if (origins.Length > 0) p.WithOrigins(origins);
    else p.AllowAnyOrigin();
    p.AllowAnyHeader().AllowAnyMethod().WithExposedHeaders("Content-Disposition");
}));

var app = builder.Build();

switch (mode)
{
    case "migrate":
        await app.Services.GetRequiredService<Migrator>().MigrateAsync();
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
            return res.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception)
        {
            return 1;
        }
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
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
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
