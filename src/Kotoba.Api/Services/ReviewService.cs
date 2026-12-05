using Kotoba.Api.Infrastructure;
using Kotoba.Core;
using Kotoba.Core.Contracts;
using Kotoba.Data;
using Kotoba.Srs;
using Microsoft.EntityFrameworkCore;

namespace Kotoba.Api.Services;

/// <summary>The user's day boundaries (X-Timezone header, default Asia/Tokyo).</summary>
public sealed class UserTime(IHttpContextAccessor http, KotobaOptions options)
{
    public TimeZoneInfo Zone
    {
        get
        {
            var name = http.HttpContext?.Request.Headers["X-Timezone"].FirstOrDefault();
            foreach (var candidate in new[] { name, options.DefaultTimeZone, "Asia/Tokyo" })
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                if (TimeZoneInfo.TryFindSystemTimeZoneById(candidate, out var tz)) return tz;
            }
            return TimeZoneInfo.Utc;
        }
    }

    public DateTimeOffset StartOfToday(DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, Zone);
        var midnight = new DateTime(local.Year, local.Month, local.Day, 0, 0, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(midnight, Zone.GetUtcOffset(midnight)).ToUniversalTime();
    }

    public DateOnly LocalDate(DateTimeOffset t) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, Zone).DateTime);
}

public sealed class ReviewService(KotobaDb db, Mapper mapper, ISrsScheduler srs, UserTime time, TimeProvider clock)
{
    private static long Uid => UserContext.UserId ?? throw new ApiException(401, ErrorCodes.TokenExpired, "登录已过期");

    /// <summary>
    /// Cards of learning words and learning grammar matching the filters. <c>kind</c> = word|grammar
    /// (default both); pos/tag only apply to words, level and sourceId to both.
    /// </summary>
    private IQueryable<CardRow> FilteredCards(HttpRequest http)
    {
        var q = http.Query;
        var kind = q["kind"].FirstOrDefault();
        var includeWords = kind is null or "" or "all" or "word";
        var includeGrammar = (kind is null or "" or "all" or "grammar") && string.IsNullOrEmpty(q["pos"]) && string.IsNullOrEmpty(q["tag"]);
        var words = db.Words.Where(w => w.DeletedAt == null && w.Status == "learning");
        if (Wire.TryParse<PosCategory>(q["pos"], out var pos)) { var p = Wire.Name(pos); words = words.Where(w => w.Pos == p); }
        if (Wire.TryParse<JlptLevel>(q["level"], out var level))
        {
            var l = Wire.Name(level);
            words = level == JlptLevel.Beyond ? words.Where(w => w.Level == l || w.Level == null) : words.Where(w => w.Level == l);
        }
        if (q["tag"].FirstOrDefault() is { Length: > 0 } tag) words = words.Where(w => w.Tags.Contains(tag));
        if (long.TryParse(q["sourceId"], out var sourceId))
            words = words.Where(w => db.Examples.Any(e => e.WordId == w.Id && e.SourceId == sourceId && e.DeletedAt == null));
        var wordIds = words.Select(w => w.Id);

        var grammar = db.UserGrammar.Where(g => g.DeletedAt == null && g.Status == "learning");
        if (Wire.TryParse<JlptLevel>(q["level"], out var gl))
        {
            var l = Wire.Name(gl);
            grammar = grammar.Where(g => db.GrammarPoints.Any(p => p.Id == g.GrammarId && p.Level == l));
        }
        if (long.TryParse(q["sourceId"], out var gSource))
            grammar = grammar.Where(g => db.GrammarExamples.Any(e => e.UserGrammarId == g.Id && e.SourceId == gSource && e.DeletedAt == null));
        var grammarIds = grammar.Select(g => g.Id);

        var cards = db.Cards.AsNoTracking().Where(c => c.DeletedAt == null && !c.Suspended
            && (includeWords && c.WordId != null && wordIds.Contains(c.WordId.Value)
                || includeGrammar && c.UserGrammarId != null && grammarIds.Contains(c.UserGrammarId.Value)));
        var types = q["types"].SelectMany(t => (t ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)).Where(t => Wire.TryParse<CardType>(t, out _)).ToList();
        if (types.Count > 0) cards = cards.Where(c => types.Contains(c.Type));
        return cards;
    }

    /// <summary>Cards first reviewed today, split into word and grammar cards (separate daily limits).</summary>
    private async Task<(int Words, int Grammar)> NewIntroducedTodayAsync(DateTimeOffset now, CancellationToken ct)
    {
        var start = time.StartOfToday(now);
        var rows = await (from r in db.ReviewLogs
                          join c in db.Cards on r.CardId equals c.Id
                          where r.WasNew && r.ReviewedAt >= start
                          select new { r.CardId, Grammar = c.UserGrammarId != null }).Distinct().ToListAsync(ct);
        return (rows.Count(r => !r.Grammar), rows.Count(r => r.Grammar));
    }

    public async Task<DueResponse> DueAsync(HttpRequest http, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var limit = int.TryParse(http.Query["limit"], out var l) ? Math.Clamp(l, 1, 500) : 100;
        var settings = await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        var dailyNew = settings?.DailyNewLimit ?? 20;
        var dailyNewGrammar = settings?.DailyNewGrammarLimit ?? 5;
        var filtered = FilteredCards(http);
        var dueQuery = filtered.Where(c => c.State > 0 && c.DueAt <= now);
        var dueCount = await dueQuery.CountAsync(ct);
        var due = await dueQuery.OrderBy(c => c.DueAt).ThenBy(c => c.Id).Take(limit).ToListAsync(ct);
        var (wordsToday, grammarToday) = await NewIntroducedTodayAsync(now, ct);
        var remaining = Math.Max(0, dailyNew - wordsToday);
        var remainingGrammar = Math.Max(0, dailyNewGrammar - grammarToday);
        var newWordQuery = filtered.Where(c => c.State == 0 && c.WordId != null);
        var newGrammarQuery = filtered.Where(c => c.State == 0 && c.UserGrammarId != null);
        var newAvailable = await newWordQuery.CountAsync(ct);
        var newGrammarAvailable = await newGrammarQuery.CountAsync(ct);
        var newCards = remaining == 0 ? [] : await newWordQuery.OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).Take(Math.Min(remaining, limit)).ToListAsync(ct);
        var newGrammarCards = remainingGrammar == 0 ? [] : await newGrammarQuery.OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).Take(Math.Min(remainingGrammar, limit)).ToListAsync(ct);
        var cards = due.Concat(newCards).Concat(newGrammarCards).ToList();

        var wordIds = cards.Where(c => c.WordId != null).Select(c => c.WordId!.Value).Distinct().ToList();
        var words = await db.Words.AsNoTracking().Where(w => wordIds.Contains(w.Id)).ToListAsync(ct);
        var examples = await db.Examples.AsNoTracking().Where(e => wordIds.Contains(e.WordId) && e.DeletedAt == null).ToListAsync(ct);
        var grammarIds = cards.Where(c => c.UserGrammarId != null).Select(c => c.UserGrammarId!.Value).Distinct().ToList();
        var userGrammar = await db.UserGrammar.AsNoTracking().Where(g => grammarIds.Contains(g.Id)).ToListAsync(ct);
        var pointIds = userGrammar.Select(g => g.GrammarId).Distinct().ToList();
        var points = await db.GrammarPoints.AsNoTracking().Where(p => pointIds.Contains(p.Id)).ToListAsync(ct);
        var grammarExamples = await db.GrammarExamples.AsNoTracking().Where(e => grammarIds.Contains(e.UserGrammarId) && e.DeletedAt == null).ToListAsync(ct);
        return new DueResponse(cards.Select(Mapper.Card).ToList(), await mapper.WordsAsync(words, ct), await mapper.ExamplesAsync(examples, ct),
            dueCount, Math.Min(newAvailable, remaining) + Math.Min(newGrammarAvailable, remainingGrammar),
            userGrammar.Select(Mapper.UserGrammar).ToList(), points.Select(GrammarService.Point).ToList(), await mapper.GrammarExamplesAsync(grammarExamples, ct));
    }

    public async Task<SyncResponse> SyncAsync(SyncRequest req, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // Changes committed concurrently with this request may carry an updated_at slightly before
        // `now`; hand out a serverTime one second earlier so the next sync re-reads them (idempotent).
        var serverTime = now.AddSeconds(-1);
        var accepted = new List<Guid>();
        var reviews = req.Reviews ?? [];
        if (reviews.Count > 1000) throw ApiException.Validation("一次最多同步 1000 条复习记录");
        var deviceId = req.DeviceId?.Trim() is { Length: > 0 } d ? d[..Math.Min(d.Length, 100)] : null;

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            if (reviews.Count > 0)
            {
                var cardIds = reviews.Select(r => r.CardId).Distinct().ToList();
                var cards = await db.Cards.AsTracking().Where(c => cardIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
                var touched = new HashSet<long>();
                foreach (var r in reviews)
                {
                    if (r.ClientId == Guid.Empty) continue;
                    if (r.Rating is < 1 or > 4) throw ApiException.Validation($"rating 无效: {r.Rating}");
                    if (!cards.TryGetValue(r.CardId, out var card) || card.DeletedAt is not null)
                    {
                        // Unknown or deleted card: accept so the client drops it from its queue.
                        accepted.Add(r.ClientId);
                        continue;
                    }
                    var reviewedAt = r.ReviewedAt > now.AddMinutes(5) ? now : r.ReviewedAt;
                    var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                        insert into review_logs (user_id, card_id, client_id, rating, reviewed_at, duration_ms, device_id, created_at)
                        values ({Uid}, {r.CardId}, {r.ClientId}, {(short)r.Rating}, {reviewedAt}, {r.DurationMs}, {deviceId}, {now})
                        on conflict (user_id, client_id) do nothing
                        """, ct);
                    accepted.Add(r.ClientId);
                    if (inserted > 0) touched.Add(r.CardId);
                }
                foreach (var cardId in touched) await ReplayCardAsync(cards[cardId], now, ct);
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
        }

        List<WordRow> words;
        List<ExampleRow> examples;
        List<CardRow> cardsOut;
        List<UserGrammarRow> userGrammar;
        List<GrammarExampleRow> grammarExamples;
        List<GrammarPointRow> grammarPoints;
        var myGrammar = db.UserGrammar.Where(g => g.DeletedAt == null).Select(g => g.GrammarId);
        if (req.Since is { } since)
        {
            var aiChanged = db.AiGlosses.Where(a => a.UpdatedAt > since);
            var trChanged = db.SentenceTranslations.Where(t => t.UpdatedAt > since).Select(t => t.TextHash);
            words = await db.Words.AsNoTracking()
                .Where(w => w.UpdatedAt > since || (w.DeletedAt == null && aiChanged.Any(a => a.Lemma == w.Lemma && a.Reading == w.Reading)))
                .ToListAsync(ct);
            examples = await db.Examples.AsNoTracking()
                .Where(e => e.UpdatedAt > since || (e.DeletedAt == null && trChanged.Contains(e.TextHash)))
                .ToListAsync(ct);
            cardsOut = await db.Cards.AsNoTracking().Where(c => c.UpdatedAt > since).ToListAsync(ct);
            userGrammar = await db.UserGrammar.AsNoTracking().Where(g => g.UpdatedAt > since).ToListAsync(ct);
            grammarExamples = await db.GrammarExamples.AsNoTracking()
                .Where(e => e.UpdatedAt > since || (e.DeletedAt == null && trChanged.Contains(e.TextHash)))
                .ToListAsync(ct);
            // Catalog entries for library items that are new to the device or whose text changed (Chinese translation done).
            var touched = userGrammar.Where(g => g.DeletedAt == null).Select(g => g.GrammarId).Distinct().ToList();
            grammarPoints = await db.GrammarPoints.AsNoTracking()
                .Where(p => myGrammar.Contains(p.Id) && (p.UpdatedAt > since || touched.Contains(p.Id))).ToListAsync(ct);
        }
        else
        {
            words = await db.Words.AsNoTracking().Where(w => w.DeletedAt == null).ToListAsync(ct);
            examples = await db.Examples.AsNoTracking().Where(e => e.DeletedAt == null).ToListAsync(ct);
            cardsOut = await db.Cards.AsNoTracking().Where(c => c.DeletedAt == null).ToListAsync(ct);
            userGrammar = await db.UserGrammar.AsNoTracking().Where(g => g.DeletedAt == null).ToListAsync(ct);
            grammarExamples = await db.GrammarExamples.AsNoTracking().Where(e => e.DeletedAt == null).ToListAsync(ct);
            grammarPoints = await db.GrammarPoints.AsNoTracking().Where(p => myGrammar.Contains(p.Id)).ToListAsync(ct);
        }
        var settings = await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        return new SyncResponse(serverTime, accepted, await mapper.WordsAsync(words, ct), await mapper.ExamplesAsync(examples, ct),
            cardsOut.Select(Mapper.Card).ToList(), Mapper.Settings(settings),
            userGrammar.Select(Mapper.UserGrammar).ToList(), await mapper.GrammarExamplesAsync(grammarExamples, ct),
            grammarPoints.Select(GrammarService.Point).ToList());
    }

    /// <summary>Server authority: rebuild the card from its whole log (reviewed_at, then id) with FSRS-6.</summary>
    private async Task ReplayCardAsync(CardRow card, DateTimeOffset now, CancellationToken ct)
    {
        var logs = await db.ReviewLogs.AsTracking().Where(r => r.CardId == card.Id).OrderBy(r => r.ReviewedAt).ThenBy(r => r.Id).ToListAsync(ct);
        var state = srs.NewCard(card.Id, card.CreatedAt);
        foreach (var log in logs)
        {
            var at = log.ReviewedAt;
            if (state.LastReviewAt is { } last && at < last) at = last;
            log.WasNew = state.State == CardState.New;
            log.CardState = (short)state.State;
            state = srs.Review(state, log.Rating, at).Card;
        }
        card.DueAt = state.DueAt;
        card.LastReviewAt = state.LastReviewAt;
        card.Stability = state.Stability;
        card.Difficulty = state.Difficulty;
        card.State = (short)state.State;
        card.ScheduleStatus = state.ScheduleStatus;
        card.LearningStep = state.LearningStep;
        card.ScheduledDays = state.ScheduledDays;
        card.Reps = state.Reps;
        card.Lapses = state.Lapses;
        card.Model = Fsrs6Scheduler.ModelName;
        card.UpdatedAt = now;
    }

    public async Task<StatsDto> StatsAsync(int days, CancellationToken ct)
    {
        days = Math.Clamp(days, 1, 366);
        var now = clock.GetUtcNow();
        var today = time.LocalDate(now);
        var firstDay = today.AddDays(-(days - 1));
        var from = time.StartOfToday(now).AddDays(-(days - 1));
        var logs = await db.ReviewLogs.AsNoTracking().Where(r => r.ReviewedAt >= from)
            .Select(r => new { r.ReviewedAt, r.Rating, r.WasNew, r.CardState }).ToListAsync(ct);
        var byDay = Enumerable.Range(0, days).Select(i => firstDay.AddDays(i)).ToDictionary(d => d, _ => (Reviews: 0, Again: 0, New: 0));
        foreach (var l in logs)
        {
            var d = time.LocalDate(l.ReviewedAt);
            if (!byDay.TryGetValue(d, out var v)) continue;
            byDay[d] = (v.Reviews + 1, v.Again + (l.Rating == 1 ? 1 : 0), v.New + (l.WasNew ? 1 : 0));
        }
        var reviewState = logs.Where(l => l.CardState == (short)CardState.Review).ToList();
        var retention = reviewState.Count == 0 ? 0 : Math.Round((double)reviewState.Count(l => l.Rating > 1) / reviewState.Count, 4);
        var counts = await db.Words.Where(w => w.DeletedAt == null).GroupBy(w => w.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        return new StatsDto(
            byDay.OrderBy(kv => kv.Key).Select(kv => new DailyStat(kv.Key.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), kv.Value.Reviews, kv.Value.Again, kv.Value.New)).ToList(),
            retention,
            counts.Sum(c => c.Count),
            counts.FirstOrDefault(c => c.Key == "learning")?.Count ?? 0,
            counts.FirstOrDefault(c => c.Key == "known")?.Count ?? 0);
    }
}
