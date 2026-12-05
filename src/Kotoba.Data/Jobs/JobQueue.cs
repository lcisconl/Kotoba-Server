using System.Text.Json;
using Kotoba.Core;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Kotoba.Data.Jobs;

public sealed record LeasedJob(long Id, string Queue, string Type, JsonElement Payload, long? UserId, int Attempts, int MaxAttempts);

/// <summary>
/// Hand-rolled Postgres job queue (docs/backend-stack.md §2.7). Jobs live in <c>jobs</c>; a
/// worker leases one with FOR UPDATE SKIP LOCKED, heartbeats the lease while it runs, and
/// completes, retries (exponential backoff) or fails it. Expired leases are recovered.
/// </summary>
public sealed class JobQueue(NpgsqlDataSource dataSource, ILogger<JobQueue> logger)
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    /// <summary>Adds a job to the EF unit of work (committed with the caller's other changes).</summary>
    public static JobRow Enqueue(KotobaDb db, JobRequest request)
    {
        var now = DateTimeOffset.UtcNow;
        var row = new JobRow
        {
            Queue = request.Queue,
            Type = request.Type,
            Priority = request.Priority,
            RunAt = request.RunAt ?? now,
            Payload = request.Payload.GetRawText(),
            UserId = request.UserId,
            MaxAttempts = request.MaxAttempts,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Jobs.Add(row);
        return row;
    }

    /// <summary>Enqueues immediately on its own connection.</summary>
    public async Task<long> EnqueueAsync(JobRequest request, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("""
            insert into jobs (queue, type, priority, run_at, payload, user_id, max_attempts)
            values (@queue, @type, @priority, coalesce(@run_at, now()), @payload, @user_id, @max_attempts)
            returning id
            """);
        cmd.Parameters.AddWithValue("queue", request.Queue);
        cmd.Parameters.AddWithValue("type", request.Type);
        cmd.Parameters.AddWithValue("priority", request.Priority);
        cmd.Parameters.Add(new NpgsqlParameter("run_at", NpgsqlDbType.TimestampTz) { Value = (object?)request.RunAt ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("payload", NpgsqlDbType.Jsonb) { Value = request.Payload.GetRawText() });
        cmd.Parameters.Add(new NpgsqlParameter("user_id", NpgsqlDbType.Bigint) { Value = (object?)request.UserId ?? DBNull.Value });
        cmd.Parameters.AddWithValue("max_attempts", request.MaxAttempts);
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public async Task<LeasedJob?> DequeueAsync(string queue, string workerId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            with next as (
                select id from jobs
                where queue = @queue and status = 'queued' and run_at <= now()
                order by priority desc, run_at, id
                limit 1
                for update skip locked)
            update jobs j
               set status = 'running', attempts = j.attempts + 1, locked_by = @worker,
                   locked_until = now() + @lease, updated_at = now()
              from next
             where j.id = next.id
            returning j.id, j.type, j.payload::text, j.user_id, j.attempts, j.max_attempts
            """);
        cmd.Parameters.AddWithValue("queue", queue);
        cmd.Parameters.AddWithValue("worker", workerId);
        cmd.Parameters.AddWithValue("lease", Lease);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        using var doc = JsonDocument.Parse(r.GetString(2));
        return new LeasedJob(
            r.GetInt64(0), queue, r.GetString(1), doc.RootElement.Clone(),
            r.IsDBNull(3) ? null : r.GetInt64(3), r.GetInt32(4), r.GetInt32(5));
    }

    public async Task HeartbeatAsync(long jobId, string workerId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            "update jobs set locked_until = now() + @lease where id = @id and locked_by = @worker and status = 'running'");
        cmd.Parameters.AddWithValue("id", jobId);
        cmd.Parameters.AddWithValue("worker", workerId);
        cmd.Parameters.AddWithValue("lease", Lease);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task CompleteAsync(long jobId, string? resultJson, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            update jobs set status = 'done', result = @result, locked_by = null, locked_until = null,
                            last_error = null, updated_at = now()
            where id = @id
            """);
        cmd.Parameters.AddWithValue("id", jobId);
        cmd.Parameters.Add(new NpgsqlParameter("result", NpgsqlDbType.Jsonb) { Value = (object?)resultJson ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Retries with exponential backoff, or marks the job failed when out of attempts / permanent.</summary>
    public async Task<bool> FailAsync(LeasedJob job, string error, bool permanent, CancellationToken ct)
    {
        var retry = !permanent && job.Attempts < job.MaxAttempts;
        var delay = TimeSpan.FromSeconds(Math.Min(600, 5 * Math.Pow(3, Math.Max(0, job.Attempts - 1))));
        await using var cmd = dataSource.CreateCommand(retry
            ? "update jobs set status = 'queued', run_at = now() + @delay, locked_by = null, locked_until = null, last_error = @error, updated_at = now() where id = @id"
            : "update jobs set status = 'failed', locked_by = null, locked_until = null, last_error = @error, updated_at = now() where id = @id");
        cmd.Parameters.AddWithValue("id", job.Id);
        cmd.Parameters.AddWithValue("error", error.Length > 2000 ? error[..2000] : error);
        if (retry) cmd.Parameters.AddWithValue("delay", delay);
        await cmd.ExecuteNonQueryAsync(ct);
        if (retry) logger.LogWarning("Job {Id} ({Type}) attempt {Attempt} failed, retry in {Delay}: {Error}", job.Id, job.Type, job.Attempts, delay, error);
        else logger.LogError("Job {Id} ({Type}) failed: {Error}", job.Id, job.Type, error);
        return retry;
    }

    /// <summary>Puts jobs whose lease expired (crashed worker) back in the queue.</summary>
    public async Task<int> RecoverExpiredAsync(CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            update jobs set status = case when attempts >= max_attempts then 'failed' else 'queued' end,
                            locked_by = null, locked_until = null,
                            last_error = coalesce(last_error, 'lease expired'), updated_at = now()
            where status = 'running' and locked_until < now()
            """);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task WorkerHeartbeatAsync(string workerId, IReadOnlyList<string> queues, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            insert into worker_heartbeats (worker_id, queues, seen_at) values (@w, @q, now())
            on conflict (worker_id) do update set queues = excluded.queues, seen_at = now()
            """);
        cmd.Parameters.AddWithValue("w", workerId);
        cmd.Parameters.AddWithValue("q", queues.ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Holds the cluster-wide <c>heavy_inference</c> advisory lock (OCR, manga, LLM): only one
    /// heavy job runs at a time across the API and worker containers. Dispose to release.
    /// </summary>
    public async Task<IAsyncDisposable> AcquireHeavyLockAsync(CancellationToken ct)
    {
        var conn = await dataSource.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = new NpgsqlCommand("select pg_advisory_lock(hashtext('heavy_inference'))", conn);
            await cmd.ExecuteNonQueryAsync(ct);
            return new HeavyLock(conn);
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private sealed class HeavyLock(NpgsqlConnection conn) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var cmd = new NpgsqlCommand("select pg_advisory_unlock(hashtext('heavy_inference'))", conn);
                await cmd.ExecuteNonQueryAsync();
            }
            finally
            {
                await conn.DisposeAsync();
            }
        }
    }
}
