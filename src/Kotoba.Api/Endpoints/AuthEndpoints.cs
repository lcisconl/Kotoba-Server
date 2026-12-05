using System.Security.Claims;
using System.Text.RegularExpressions;
using Kotoba.Api.Infrastructure;
using Kotoba.Api.Services;
using Kotoba.Core.Contracts;
using Kotoba.Data;
using Microsoft.EntityFrameworkCore;

namespace Kotoba.Api.Endpoints;

public static partial class AuthEndpoints
{
    [GeneratedRegex("^[A-Za-z0-9_.-]{3,32}$")]
    private static partial Regex UsernameRegex();

    private static void ValidatePassword(string? p)
    {
        if (p is null || p.Length < 8 || p.Length > 128) throw ApiException.Validation("密码需为 8–128 位");
    }

    public static void Map(RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth").RequireRateLimiting("auth");

        auth.MapPost("/register", async (RegisterRequest req, KotobaDb db, PasswordHasher hasher, TokenService tokens, KotobaOptions options, CancellationToken ct) =>
        {
            var username = req.Username?.Trim() ?? "";
            if (!UsernameRegex().IsMatch(username)) throw ApiException.Validation("用户名需为 3–32 位字母、数字或 _ . -");
            ValidatePassword(req.Password);
            var code = req.InviteCode?.Trim() ?? "";
            var now = DateTimeOffset.UtcNow;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var claimed = await db.Invites.Where(i => i.Code == code && i.ExpiresAt > now && i.Uses < i.MaxUses)
                .ExecuteUpdateAsync(u => u.SetProperty(i => i.Uses, i => i.Uses + 1), ct);
            if (claimed == 0) throw new ApiException(400, ErrorCodes.InviteInvalid, "邀请码无效或已过期");
            var norm = username.ToLowerInvariant();
            if (await db.Users.AnyAsync(u => u.UsernameNorm == norm, ct)) throw new ApiException(409, ErrorCodes.UsernameTaken, "用户名已被占用");
            var user = new User
            {
                Username = username,
                UsernameNorm = norm,
                PasswordHash = await hasher.HashAsync(req.Password!),
                Role = "user",
                OcrPerDay = options.DefaultOcrPerDay,
                StorageMb = options.DefaultStorageMb,
                CreatedAt = now,
            };
            db.Users.Add(user);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                throw new ApiException(409, ErrorCodes.UsernameTaken, "用户名已被占用");
            }
            UserSettingsRow settings;
            using (UserContext.Begin(user.Id))
            {
                settings = new UserSettingsRow { UserId = user.Id, UpdatedAt = now };
                db.UserSettings.Add(settings);
                // The RLS GUC is applied per opened connection; reapply on the transaction's connection.
                await UserContext.ApplyAsync(db.Database.GetDbConnection(), ct);
                await db.SaveChangesAsync(ct);
            }
            await UserContext.ApplyAsync(db.Database.GetDbConnection(), ct);
            var issued = await tokens.StartSessionAsync(db, user, req.DeviceName ?? "", ct);
            await tx.CommitAsync(ct);
            return Results.Ok(new AuthResult(issued.AccessToken, issued.AccessTokenExpiresAt, issued.RefreshToken, Mapper.User(user, settings)));
        });

        auth.MapPost("/login", async (LoginRequest req, KotobaDb db, PasswordHasher hasher, TokenService tokens, CancellationToken ct) =>
        {
            var norm = req.Username?.Trim().ToLowerInvariant() ?? "";
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UsernameNorm == norm, ct);
            var ok = await hasher.VerifyAsync(user?.PasswordHash ?? PasswordHasher.DummyHash.Value, req.Password ?? "");
            if (user is null || !ok || user.Disabled) throw new ApiException(401, ErrorCodes.InvalidCredentials, "用户名或密码错误");
            var issued = await tokens.StartSessionAsync(db, user, req.DeviceName ?? "", ct);
            UserSettingsRow? settings;
            using (UserContext.Begin(user.Id)) settings = await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(ct);
            return Results.Ok(new AuthResult(issued.AccessToken, issued.AccessTokenExpiresAt, issued.RefreshToken, Mapper.User(user, settings)));
        });

        auth.MapPost("/refresh", async (RefreshRequest req, KotobaDb db, TokenService tokens, CancellationToken ct) =>
        {
            var result = string.IsNullOrWhiteSpace(req.RefreshToken) ? null : await tokens.RefreshAsync(db, req.RefreshToken, ct);
            if (result is not { } r) throw new ApiException(401, ErrorCodes.RefreshInvalid, "登录已失效，请重新登录");
            UserSettingsRow? settings;
            using (UserContext.Begin(r.User.Id)) settings = await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(ct);
            return Results.Ok(new AuthResult(r.Tokens.AccessToken, r.Tokens.AccessTokenExpiresAt, r.Tokens.RefreshToken, Mapper.User(r.User, settings)));
        });

        auth.MapPost("/logout", async (RefreshRequest req, KotobaDb db, CancellationToken ct) =>
        {
            if (!string.IsNullOrWhiteSpace(req.RefreshToken))
            {
                var hash = TokenService.HashToken(req.RefreshToken);
                var now = DateTimeOffset.UtcNow;
                await db.AuthSessions.Where(s => s.TokenHash == hash && s.RevokedAt == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, now), ct);
            }
            return Results.NoContent();
        });

        var me = api.MapGroup("/me").RequireAuthorization();

        me.MapGet("", async (ClaimsPrincipal p, KotobaDb db, CancellationToken ct) =>
        {
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == p.UserId(), ct) ?? throw ApiException.NotFound("用户");
            return Results.Ok(Mapper.User(user, await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(ct)));
        });

        me.MapPatch("/settings", async (SettingsPatch patch, ClaimsPrincipal p, KotobaDb db, CancellationToken ct) =>
        {
            var s = await db.UserSettings.AsTracking().FirstOrDefaultAsync(ct);
            if (s is null)
            {
                s = new UserSettingsRow { UserId = p.UserId() };
                db.UserSettings.Add(s);
            }
            if (patch.HasMyLevel) s.MyLevel = Wire.Name(patch.MyLevel);
            if (patch.VoiceId is { } v)
            {
                if (v is < 0 or > 100_000) throw ApiException.Validation("voiceId 无效");
                s.VoiceId = v;
            }
            if (patch.DailyNewLimit is { } n)
            {
                if (n is < 0 or > 500) throw ApiException.Validation("每日新卡上限需在 0–500 之间");
                s.DailyNewLimit = n;
            }
            if (patch.FuriganaDefault is { } f) s.FuriganaDefault = f;
            if (patch.DefaultCardTypes is { } types)
            {
                if (types.Count == 0) throw ApiException.Validation("至少保留一种卡片类型");
                if (types.Any(t => t is CardType.GrammarUsage or CardType.GrammarCloze)) throw ApiException.Validation("单词卡片类型无效");
                s.DefaultCardTypes = types.Distinct().Select(Wire.Name).ToArray();
            }
            if (patch.DailyNewGrammarLimit is { } g)
            {
                if (g is < 0 or > 100) throw ApiException.Validation("语法每日新卡上限需在 0–100 之间");
                s.DailyNewGrammarLimit = g;
            }
            if (patch.GrammarUnderline is { } u) s.GrammarUnderline = u;
            s.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.Ok(Mapper.Settings(s));
        });

        me.MapPost("/password", async (ChangePasswordRequest req, ClaimsPrincipal p, KotobaDb db, PasswordHasher hasher, CancellationToken ct) =>
        {
            ValidatePassword(req.NewPassword);
            var user = await db.Users.AsTracking().FirstOrDefaultAsync(u => u.Id == p.UserId(), ct) ?? throw ApiException.NotFound("用户");
            if (!await hasher.VerifyAsync(user.PasswordHash, req.OldPassword ?? "")) throw new ApiException(400, ErrorCodes.InvalidCredentials, "当前密码不正确");
            user.PasswordHash = await hasher.HashAsync(req.NewPassword!);
            await db.SaveChangesAsync(ct);
            // Other devices must sign in again.
            var current = p.SessionId();
            var now = DateTimeOffset.UtcNow;
            await db.AuthSessions.Where(s => s.UserId == user.Id && s.Id != current && s.RevokedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, now), ct);
            return Results.NoContent();
        });

        me.MapGet("/sessions", async (ClaimsPrincipal p, KotobaDb db, CancellationToken ct) =>
        {
            var uid = p.UserId();
            var current = p.SessionId();
            var now = DateTimeOffset.UtcNow;
            var rows = await db.AuthSessions.AsNoTracking().Where(s => s.UserId == uid && s.RevokedAt == null && s.ExpiresAt > now)
                .OrderByDescending(s => s.LastSeenAt).ToListAsync(ct);
            return Results.Ok(rows.Select(s => new DeviceSessionDto(s.Id, s.DeviceName, s.CreatedAt, s.LastSeenAt, s.Id == current)));
        });

        me.MapDelete("/sessions/{id:long}", async (long id, ClaimsPrincipal p, KotobaDb db, CancellationToken ct) =>
        {
            var uid = p.UserId();
            var now = DateTimeOffset.UtcNow;
            var n = await db.AuthSessions.Where(s => s.Id == id && s.UserId == uid && s.RevokedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, now), ct);
            return n == 0 ? throw ApiException.NotFound("设备") : Results.NoContent();
        });
    }
}
