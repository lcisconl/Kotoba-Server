using System.Collections.Concurrent;
using Kotoba.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Kotoba.Data.Jobs;

public sealed record QueueSpec(string Name, int Concurrency, bool Heavy = false);

public sealed class QueueWorkerOptions
{
    public List<QueueSpec> Queues { get; } = [];
    public string WorkerId { get; set; } = $"{Environment.MachineName}-{Environment.ProcessId}";
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(7);
}

/// <summary>
/// Runs the configured queues: one loop per concurrency slot, woken by LISTEN kotoba_jobs with a
/// polling fallback. Handlers (IJobHandler, by job type) run in a DI scope with the job's user
/// as the RLS context; heavy queues take the heavy_inference advisory lock around each job.
/// </summary>
public sealed class QueueWorker(
    IServiceScopeFactory scopes,
    JobQueue queue,
    NpgsqlDataSource dataSource,
    QueueWorkerOptions options,
    ILogger<QueueWorker> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _signals = new();

    private SemaphoreSlim Signal(string name) => _signals.GetOrAdd(name, _ => new SemaphoreSlim(0, int.MaxValue));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Queues.Count == 0) return;
        var loops = new List<Task> { ListenAsync(stoppingToken), MaintenanceAsync(stoppingToken) };
        foreach (var spec in options.Queues)
        {
            for (var i = 0; i < spec.Concurrency; i++) loops.Add(RunLoopAsync(spec, i, stoppingToken));
        }
        logger.LogInformation("Queue worker {Worker} running: {Queues}", options.WorkerId,
            string.Join(", ", options.Queues.Select(q => $"{q.Name}×{q.Concurrency}")));
        await Task.WhenAll(loops);
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var conn = await dataSource.OpenConnectionAsync(ct);
                conn.Notification += (_, e) =>
                {
                    if (_signals.TryGetValue(e.Payload, out var s)) s.Release();
                };
                await using (var cmd = new NpgsqlCommand("listen kotoba_jobs", conn)) await cmd.ExecuteNonQueryAsync(ct);
                while (!ct.IsCancellationRequested) await conn.WaitAsync(TimeSpan.FromSeconds(30), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "LISTEN connection lost; reconnecting");
                await Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    private async Task MaintenanceAsync(CancellationToken ct)
    {
        var names = options.Queues.Select(q => q.Name).ToList();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var n = await queue.RecoverExpiredAsync(ct);
                if (n > 0) logger.LogWarning("Recovered {Count} jobs with expired leases", n);
                await queue.WorkerHeartbeatAsync(options.WorkerId, names, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Queue maintenance failed");
            }
            await Delay(TimeSpan.FromSeconds(30), ct);
        }
    }

    private async Task RunLoopAsync(QueueSpec spec, int slot, CancellationToken ct)
    {
        var workerId = $"{options.WorkerId}/{spec.Name}/{slot}";
        var signal = Signal(spec.Name);
        while (!ct.IsCancellationRequested)
        {
            LeasedJob? job = null;
            try
            {
                job = await queue.DequeueAsync(spec.Name, workerId, ct);
                if (job is null)
                {
                    await signal.WaitAsync(options.PollInterval, ct);
                    continue;
                }
                await RunJobAsync(spec, job, workerId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Queue loop {Queue} error", spec.Name);
                await Delay(TimeSpan.FromSeconds(3), ct);
            }
        }
    }

    private async Task RunJobAsync(QueueSpec spec, LeasedJob job, string workerId, CancellationToken ct)
    {
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = Task.Run(async () =>
        {
            while (!heartbeatCts.IsCancellationRequested)
            {
                await Delay(TimeSpan.FromSeconds(30), heartbeatCts.Token);
                if (!heartbeatCts.IsCancellationRequested) await queue.HeartbeatAsync(job.Id, workerId, CancellationToken.None);
            }
        }, CancellationToken.None);

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var handler = scope.ServiceProvider.GetServices<IJobHandler>().FirstOrDefault(h => h.Type == job.Type)
                ?? throw new PermanentJobFailure($"No handler for job type '{job.Type}'");
            IAsyncDisposable? heavy = spec.Heavy ? await queue.AcquireHeavyLockAsync(ct) : null;
            try
            {
                using (UserContext.Begin(job.UserId))
                {
                    await handler.HandleAsync(new JobContext(job.Id, job.Queue, job.Type, job.Payload, job.UserId, job.Attempts, job.MaxAttempts), ct);
                }
            }
            finally
            {
                if (heavy is not null) await heavy.DisposeAsync();
            }
            await queue.CompleteAsync(job.Id, null, CancellationToken.None);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down: leave the lease to expire so another worker picks it up.
            throw;
        }
        catch (Exception e)
        {
            await queue.FailAsync(job, e.Message, e is PermanentJobFailure, CancellationToken.None);
            if (e is not PermanentJobFailure) logger.LogDebug(e, "Job {Id} exception", job.Id);
        }
        finally
        {
            await heartbeatCts.CancelAsync();
            try { await heartbeat; } catch (OperationCanceledException) { }
        }
    }

    private static async Task Delay(TimeSpan t, CancellationToken ct)
    {
        try { await Task.Delay(t, ct); } catch (OperationCanceledException) { }
    }
}
