using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Geralt;
using Kotoba.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Kotoba.Api.Infrastructure;

/// <summary>ES256 signing key, generated on first start into the keys directory.</summary>
public sealed class JwtKeyStore
{
    public ECDsaSecurityKey Key { get; }

    public JwtKeyStore(KotobaOptions options, ILogger<JwtKeyStore> logger)
    {
        Directory.CreateDirectory(options.Keys);
        var path = Path.Combine(options.Keys, "jwt-es256.pem");
        var ecdsa = ECDsa.Create();
        if (File.Exists(path))
        {
            ecdsa.ImportFromPem(File.ReadAllText(path));
        }
        else
        {
            ecdsa.GenerateKey(ECCurve.NamedCurves.nistP256);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, ecdsa.ExportPkcs8PrivateKeyPem());
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, path);
            logger.LogInformation("Generated JWT signing key {Path}", path);
        }
        var kid = Convert.ToHexString(SHA256.HashData(ecdsa.ExportSubjectPublicKeyInfo()))[..16];
        Key = new ECDsaSecurityKey(ecdsa) { KeyId = kid };
    }
}

/// <summary>Argon2id (libsodium via Geralt); NFC-normalized UTF-8 passwords; at most 2 concurrent hashes.</summary>
public sealed class PasswordHasher
{
    private const int Iterations = 3;
    private const int MemoryBytes = 64 * 1024 * 1024;
    private static readonly SemaphoreSlim Gate = new(2, 2);

    private static byte[] Bytes(string password) => Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC));

    public async Task<string> HashAsync(string password)
    {
        await Gate.WaitAsync();
        try
        {
            var hash = new char[Argon2id.HashSize];
            Argon2id.ComputeHash(hash, Bytes(password), Iterations, MemoryBytes);
            return new string(hash).TrimEnd('\0');
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<bool> VerifyAsync(string hash, string password)
    {
        await Gate.WaitAsync();
        try
        {
            // Geralt expects the encoded hash NUL-padded to HashSize characters.
            if (hash.Length > Argon2id.HashSize) return false;
            var stored = new char[Argon2id.HashSize];
            hash.AsSpan().CopyTo(stored);
            return Argon2id.VerifyHash(stored, Bytes(password));
        }
        catch (Exception e) when (e is ArgumentException or FormatException)
        {
            return false;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>A real hash to verify against when the user does not exist (constant-ish timing).</summary>
    public static readonly Lazy<string> DummyHash = new(() =>
    {
        var hash = new char[Argon2id.HashSize];
        Argon2id.ComputeHash(hash, "not-a-real-password"u8, Iterations, MemoryBytes);
        return new string(hash).TrimEnd('\0');
    });
}

public sealed record IssuedTokens(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string RefreshToken, long SessionId);

/// <summary>
/// Access tokens: ES256 JWT (sub = user id, sid = session id, role). Refresh tokens: opaque 32
/// random bytes, stored as SHA-256 per device session and rotated on every use; presenting a
/// rotated-away token revokes the whole session (reuse detection).
/// </summary>
public sealed class TokenService(JwtKeyStore keys, KotobaOptions options, TimeProvider clock)
{
    public static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static string NewRefreshToken() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    public (string Token, DateTimeOffset Expires) CreateAccessToken(Data.User user, long sessionId)
    {
        var now = clock.GetUtcNow();
        var expires = now.AddMinutes(options.AccessTokenMinutes);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = options.JwtIssuer,
            Audience = options.JwtAudience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime.AddSeconds(-5),
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(keys.Key, SecurityAlgorithms.EcdsaSha256),
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["sid"] = sessionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["role"] = user.Role,
            },
        };
        return (new JsonWebTokenHandler().CreateToken(descriptor), expires);
    }

    /// <summary>Creates a device session and its first token pair.</summary>
    public async Task<IssuedTokens> StartSessionAsync(KotobaDb db, Data.User user, string deviceName, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var refresh = NewRefreshToken();
        var session = new AuthSession
        {
            UserId = user.Id,
            DeviceName = string.IsNullOrWhiteSpace(deviceName) ? "未知设备" : deviceName.Trim()[..Math.Min(deviceName.Trim().Length, 80)],
            TokenHash = HashToken(refresh),
            CreatedAt = now,
            LastSeenAt = now,
            ExpiresAt = now.AddDays(options.RefreshTokenDays),
        };
        db.AuthSessions.Add(session);
        await db.SaveChangesAsync(ct);
        var (access, exp) = CreateAccessToken(user, session.Id);
        return new IssuedTokens(access, exp, refresh, session.Id);
    }

    /// <summary>Rotates a refresh token. Returns null when it is unknown, expired, revoked or reused.</summary>
    public async Task<(IssuedTokens Tokens, Data.User User)?> RefreshAsync(KotobaDb db, string refreshToken, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var hash = HashToken(refreshToken);
        var session = await db.AuthSessions.AsTracking().FirstOrDefaultAsync(s => s.TokenHash == hash, ct);
        if (session is null)
        {
            var retired = await db.RetiredRefreshTokens.AsNoTracking().FirstOrDefaultAsync(r => r.TokenHash == hash, ct);
            if (retired is not null)
            {
                // Reuse of a rotated token: someone else may hold the current one. Revoke the session.
                await db.AuthSessions.Where(s => s.Id == retired.SessionId && s.RevokedAt == null)
                    .ExecuteUpdateAsync(u => u.SetProperty(s => s.RevokedAt, now), ct);
            }
            return null;
        }
        if (session.RevokedAt is not null || session.ExpiresAt <= now) return null;
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == session.UserId, ct);
        if (user is null || user.Disabled) return null;

        var next = NewRefreshToken();
        db.RetiredRefreshTokens.Add(new RetiredRefreshToken { TokenHash = session.TokenHash, SessionId = session.Id, RetiredAt = now });
        session.TokenHash = HashToken(next);
        session.LastSeenAt = now;
        session.ExpiresAt = now.AddDays(options.RefreshTokenDays);
        await db.SaveChangesAsync(ct);
        var (access, exp) = CreateAccessToken(user, session.Id);
        return (new IssuedTokens(access, exp, next, session.Id), user);
    }

    public TokenValidationParameters ValidationParameters() => new()
    {
        ValidIssuer = options.JwtIssuer,
        ValidAudience = options.JwtAudience,
        IssuerSigningKey = keys.Key,
        ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = JwtRegisteredClaimNames.Sub,
        RoleClaimType = "role",
    };
}

public static class ClaimsExtensions
{
    public static long UserId(this ClaimsPrincipal p) =>
        long.TryParse(p.FindFirstValue(JwtRegisteredClaimNames.Sub), out var id) ? id : throw new ApiException(401, ErrorCodes.TokenExpired, "登录已过期");

    public static long? SessionId(this ClaimsPrincipal p) =>
        long.TryParse(p.FindFirstValue("sid"), out var id) ? id : null;

    public static bool IsAdmin(this ClaimsPrincipal p) => p.FindFirstValue("role") == "admin";
}
