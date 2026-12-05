using System.Text;
using System.Text.Json;
using Kotoba.Api.Infrastructure;
using Kotoba.Core;
using Kotoba.Core.Contracts;
using Kotoba.Data;
using Kotoba.Data.Jobs;
using Kotoba.Text;
using Microsoft.EntityFrameworkCore;

namespace Kotoba.Api.Services;

/// <summary>
/// Works: long texts imported as ordered parts. Import splits the text (WorkSplitter), stores every
/// part as a pending text source and queues one analysis job per part; a part opened before its job
/// ran is analysed on the spot.
/// </summary>
public sealed class WorkService(KotobaDb db)
{
    public const int MaxWorkChars = 2_000_000;
    public const long MaxFileBytes = 12 * 1024 * 1024;

    private sealed record PartRow(long Id, long WorkId, int Index, string? Chapter, string Title, int CharCount, string Status, string? Difficulty);

    public async Task<long> ImportAsync(long userId, string? title, string text, CancellationToken ct)
    {
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimStart('﻿');
        if (string.IsNullOrWhiteSpace(text)) throw ApiException.Validation("文本不能为空");
        if (text.Length > MaxWorkChars) throw ApiException.Validation($"作品最多 {MaxWorkChars} 字");
        var workTitle = AnalysisService.Title(text, title);
        var parts = WorkSplitter.Split(text, workTitle);
        if (parts.Count == 0) throw ApiException.Validation("没有可导入的文本");

        var now = DateTimeOffset.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var work = new WorkRow { UserId = userId, Title = workTitle, CharCount = parts.Sum(p => p.Text.Length), CreatedAt = now, UpdatedAt = now };
        db.Works.Add(work);
        await db.SaveChangesAsync(ct);
        var rows = parts.Select((p, i) => new SourceRow
        {
            UserId = userId,
            Type = Wire.Name(SourceType.Text),
            Title = p.Title.Length > 200 ? p.Title[..200] : p.Title,
            Text = p.Text,
            CharCount = p.Text.Length,
            Status = "pending",
            WorkId = work.Id,
            WorkIndex = i,
            Chapter = p.Chapter.Length > 200 ? p.Chapter[..200] : p.Chapter,
            CreatedAt = now,
            UpdatedAt = now,
        }).ToList();
        db.Sources.AddRange(rows);
        await db.SaveChangesAsync(ct);
        // Below interactive jobs (priority 0+), in reading order.
        foreach (var r in rows)
            JobQueue.Enqueue(db, new JobRequest(Queues.General, JobTypes.AnalyzeText, KotobaJson.ToElement(new { sourceId = r.Id }),
                Priority: -1, UserId: userId, RunAt: now.AddMilliseconds(r.WorkIndex ?? 0), MaxAttempts: 3));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return work.Id;
    }

    public async Task<(List<WorkSummary> Items, bool More)> ListAsync(int offset, int limit, CancellationToken ct)
    {
        var works = await db.Works.AsNoTracking().OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id)
            .Skip(offset).Take(limit + 1).ToListAsync(ct);
        var page = works.Take(limit).ToList();
        var parts = await PartsAsync(page.Select(w => w.Id).ToList(), ct);
        return (page.Select(w => Summary(w, parts.GetValueOrDefault(w.Id) ?? [])).ToList(), works.Count > limit);
    }

    public async Task<WorkDetail> DetailAsync(long id, CancellationToken ct)
    {
        var work = await db.Works.AsNoTracking().FirstOrDefaultAsync(w => w.Id == id, ct) ?? throw ApiException.NotFound("作品");
        var parts = (await PartsAsync([id], ct)).GetValueOrDefault(id) ?? [];
        return new WorkDetail(Summary(work, parts), parts.Select(p =>
            new WorkPart(p.Id, p.Index, p.Chapter, p.Title, p.CharCount, p.Status == "ready", ParseDifficulty(p.Difficulty))).ToList());
    }

    public async Task DeleteAsync(long id, CancellationToken ct)
    {
        // Parts go with the work (on delete cascade); their queued jobs find nothing and finish.
        var n = await db.Works.Where(w => w.Id == id).ExecuteDeleteAsync(ct);
        if (n == 0) throw ApiException.NotFound("作品");
    }

    /// <summary>Remembers the part the user opened last.</summary>
    public Task MarkOpenedAsync(long workId, long sourceId, CancellationToken ct) =>
        db.Works.Where(w => w.Id == workId && w.LastSourceId != sourceId)
            .ExecuteUpdateAsync(u => u.SetProperty(w => w.LastSourceId, sourceId).SetProperty(w => w.UpdatedAt, DateTimeOffset.UtcNow), ct);

    private async Task<Dictionary<long, List<PartRow>>> PartsAsync(List<long> workIds, CancellationToken ct)
    {
        if (workIds.Count == 0) return [];
        var rows = await db.Sources.AsNoTracking().Where(s => s.WorkId != null && workIds.Contains(s.WorkId.Value))
            .Select(s => new PartRow(s.Id, s.WorkId!.Value, s.WorkIndex ?? 0, s.Chapter, s.Title, s.CharCount, s.Status, s.Difficulty))
            .ToListAsync(ct);
        return rows.GroupBy(r => r.WorkId).ToDictionary(g => g.Key, g => g.OrderBy(r => r.Index).ToList());
    }

    private static WorkSummary Summary(WorkRow w, List<PartRow> parts)
    {
        var ready = parts.Where(p => p.Status == "ready").ToList();
        var last = w.LastSourceId is { } lastId ? parts.FirstOrDefault(p => p.Id == lastId) : null;
        return new WorkSummary(w.Id, w.Title, w.CreatedAt, w.CharCount, parts.Count, ready.Count,
            parts.Select(p => p.Chapter).Distinct().Count(), last?.Id, last?.Index,
            AnalysisService.Combine(ready.Select(p => ParseDifficulty(p.Difficulty)).OfType<ArticleDifficulty>()));
    }

    private static ArticleDifficulty? ParseDifficulty(string? json) =>
        json is null ? null : JsonSerializer.Deserialize<ArticleDifficulty>(json, KotobaJson.Options);

    /// <summary>Text file bytes: UTF-8 (with or without BOM), UTF-16 with BOM, else Shift_JIS (older game scripts).</summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes is [0xEF, 0xBB, 0xBF, ..]) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes is [0xFF, 0xFE, ..]) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes is [0xFE, 0xFF, ..]) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(932).GetString(bytes);
        }
    }
}

/// <summary>Analyses one queued part of an imported work.</summary>
public sealed class AnalyzeTextHandler(KotobaDb db, AnalysisService analysis) : IJobHandler
{
    public string Type => JobTypes.AnalyzeText;

    public async Task HandleAsync(JobContext job, CancellationToken ct)
    {
        var sourceId = job.Payload.GetProperty("sourceId").GetInt64();
        var src = await db.Sources.AsTracking().FirstOrDefaultAsync(s => s.Id == sourceId, ct);
        if (src is null) return; // deleted with its work
        try
        {
            await analysis.AnalyzePendingTextAsync(src, ct);
        }
        catch (Exception e) when (job.IsLastAttempt && e is not OperationCanceledException)
        {
            await db.Sources.Where(s => s.Id == sourceId && s.Status == "pending")
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, "failed").SetProperty(s => s.Error, e.Message), CancellationToken.None);
            throw;
        }
    }
}
