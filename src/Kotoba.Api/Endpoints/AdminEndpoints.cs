using System.Security.Claims;
using System.Security.Cryptography;
using Kotoba.Api.Infrastructure;
using Kotoba.Core;
using Kotoba.Core.Contracts;
using Kotoba.Data;
using Microsoft.EntityFrameworkCore;

namespace Kotoba.Api.Endpoints;

/// <summary>/admin/* (role admin) and /health.</summary>
public static class AdminEndpoints
{
    private static string NewInviteCode()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<char> c = stackalloc char[9];
        for (var i = 0; i < 9; i++) c[i] = i == 4 ? '-' : alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(c);
    }

    private static InviteDto Dto(Invite i) => new(i.Code, i.CreatedAt, i.ExpiresAt, i.MaxUses, i.Uses);

    public static void Map(RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/admin").RequireAuthorization("admin");

        admin.MapGet("/invites", async (KotobaDb db, CancellationToken ct) =>
            Results.Ok((await db.Invites.AsNoTracking().OrderByDescending(i => i.CreatedAt).ToListAsync(ct)).Select(Dto)));

        admin.MapPost("/invites", async (CreateInviteRequest? req, ClaimsPrincipal p, KotobaDb db, CancellationToken ct) =>
        {
            var days = Math.Clamp(req?.ExpiresInDays ?? 7, 1, 365);
            var uses = Math.Clamp(req?.MaxUses ?? 1, 1, 100);
            var now = DateTimeOffset.UtcNow;
            var invite = new Invite { Code = NewInviteCode(), CreatedBy = p.UserId(), CreatedAt = now, ExpiresAt = now.AddDays(days), MaxUses = uses };
            db.Invites.Add(invite);
            await db.SaveChangesAsync(ct);
            return Results.Ok(Dto(invite));
        });

        admin.MapDelete("/invites/{code}", async (string code, KotobaDb db, CancellationToken ct) =>
            await db.Invites.Where(i => i.Code == code).ExecuteDeleteAsync(ct) == 0 ? throw ApiException.NotFound("邀请码") : Results.NoContent());

        admin.MapGet("/users", async (KotobaDb db, CancellationToken ct) =>
        {
            var users = await db.Users.AsNoTracking().OrderBy(u => u.Id).ToListAsync(ct);
            var counts = await db.Database.SqlQuery<WordCountRow>($"select user_id as \"UserId\", word_count as \"WordCount\" from admin_word_counts()").ToListAsync(ct);
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var ocr = await db.UsageCounters.AsNoTracking().Where(u => u.Day == today).ToDictionaryAsync(u => u.UserId, u => u.Ocr, ct);
            return Results.Ok(users.Select(u => Dto(u, counts.FirstOrDefault(c => c.UserId == u.Id)?.WordCount ?? 0, ocr.GetValueOrDefault(u.Id))));
        });

        admin.MapPatch("/users/{id:long}", async (long id, AdminUserPatch patch, ClaimsPrincipal p, KotobaDb db, CancellationToken ct) =>
        {
            var u = await db.Users.AsTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw ApiException.NotFound("用户");
            if (id == p.UserId() && (patch.Role is UserRole.User || patch.Disabled == true))
                throw ApiException.Validation("不能修改自己的角色或停用自己");
            if (patch.Role is { } role) u.Role = Wire.Name(role);
            if (patch.Disabled is { } d)
            {
                u.Disabled = d;
                if (d)
                {
                    var now = DateTimeOffset.UtcNow;
                    await db.AuthSessions.Where(s => s.UserId == id && s.RevokedAt == null).ExecuteUpdateAsync(x => x.SetProperty(s => s.RevokedAt, now), ct);
                }
            }
            if (patch.Quota?.OcrPerDay is { } o) u.OcrPerDay = Math.Clamp(o, 0, 100_000);
            if (patch.Quota?.StorageMb is { } m) u.StorageMb = Math.Clamp(m, 0, 10_000_000);
            await db.SaveChangesAsync(ct);
            var count = (await db.Database.SqlQuery<WordCountRow>($"select user_id as \"UserId\", word_count as \"WordCount\" from admin_word_counts()").ToListAsync(ct))
                .FirstOrDefault(c => c.UserId == id)?.WordCount ?? 0;
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var ocrToday = await db.UsageCounters.AsNoTracking().Where(x => x.UserId == id && x.Day == today).Select(x => x.Ocr).FirstOrDefaultAsync(ct);
            return Results.Ok(Dto(u, count, ocrToday));
        });

        admin.MapGet("/jobs", async (string? status, KotobaDb db, CancellationToken ct) =>
        {
            var q = db.Jobs.AsNoTracking().Where(j => j.Type != JobTypes.Analyze);
            if (status is "queued" or "running" or "done") q = q.Where(j => j.Status == status);
            else if (status == "failed") q = q.Where(j => j.Status == "failed" || j.Status == "dead");
            var rows = await q.OrderByDescending(j => j.Id).Take(200).ToListAsync(ct);
            return Results.Ok(rows.Select(j =>
            {
                var type = j.Type switch { JobTypes.AiGloss => PublicJobType.AiGloss, JobTypes.Translate => PublicJobType.Translate, _ => PublicJobType.Ocr };
                var st = j.Status switch { "queued" => PublicJobStatus.Queued, "running" => PublicJobStatus.Running, "done" => PublicJobStatus.Done, _ => PublicJobStatus.Failed };
                return new AdminJobDto(j.Id, type, st, j.Status is "failed" or "dead" ? j.LastError : null, j.CreatedAt, j.UpdatedAt);
            }));
        });

        admin.MapGet("/stats", async (KotobaDb db, KotobaOptions options, CancellationToken ct) =>
        {
            var users = await db.Users.CountAsync(ct);
            var totals = await db.Database.SqlQuery<TotalsRow>($"select words as \"Words\", sources as \"Sources\" from admin_totals()").FirstAsync(ct);
            var queue = await db.Jobs.AsNoTracking().Where(j => j.Status == "queued" || j.Status == "running")
                .GroupBy(j => j.Queue).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
            long bytes = 0;
            foreach (var dir in new[] { options.Uploads, options.Audio })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories)) bytes += f.Length;
            }
            return Results.Ok(new AdminStatsDto(users, (int)totals.Words, (int)totals.Sources, queue, bytes / (1024 * 1024)));
        });

        api.MapGet("/health", async (KotobaDb db, ITtsClient tts, ILlmClient llm, CancellationToken ct) =>
        {
            var dbOk = false;
            var ocrOk = false;
            try
            {
                var since = DateTimeOffset.UtcNow.AddMinutes(-2);
                ocrOk = await db.WorkerHeartbeats.AsNoTracking().AnyAsync(w => w.SeenAt > since && w.Queues.Contains("ocr"), ct);
                dbOk = true;
            }
            catch (Exception e) when (e is not OperationCanceledException) { }
            var voicevox = tts.IsHealthyAsync(ct);
            var llmOk = llm.IsHealthyAsync(ct);
            return Results.Ok(new HealthDto("ok", dbOk, await voicevox, await llmOk, ocrOk));
        }).AllowAnonymous();
    }

    private static AdminUserDto Dto(User u, long words, int ocrToday) =>
        new(u.Id, u.Username, u.Role == "admin" ? UserRole.Admin : UserRole.User, u.Disabled, u.CreatedAt, (int)words, ocrToday, new UserQuota(u.OcrPerDay, u.StorageMb));

    private sealed record WordCountRow(long UserId, long WordCount);
    private sealed record TotalsRow(long Words, long Sources);
}
