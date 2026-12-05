using System.Text.Json;
using Kotoba.Core;
using Kotoba.Core.Contracts;
using Xunit;

namespace Kotoba.Srs.Tests;

/// <summary>Replays ts-fsrs 6.0.1 golden sequences (tools/fsrs-fixtures) through the C# port.</summary>
public class GoldenFixtureTests
{
    private sealed record Expected(long DueAt, long? LastReviewAt, double Stability, double Difficulty, int State, string ScheduleStatus, int LearningStep, int ScheduledDays, int Reps, int Lapses);
    private sealed record Review(int Rating, long At, Expected Expected);
    private sealed record Sequence(long CardId, long CreatedAt, List<Review> Reviews);
    private sealed record Fixture(string Generator, List<Sequence> Sequences);

    private static readonly Fixture Data = JsonSerializer.Deserialize<Fixture>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "fsrs6-golden.json")),
        new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public void Every_golden_review_matches_ts_fsrs()
    {
        var scheduler = new Fsrs6Scheduler();
        var failures = new List<string>();
        var reviews = 0;
        foreach (var seq in Data.Sequences)
        {
            var card = scheduler.NewCard(seq.CardId, DateTimeOffset.FromUnixTimeMilliseconds(seq.CreatedAt));
            for (var i = 0; i < seq.Reviews.Count; i++)
            {
                var r = seq.Reviews[i];
                card = scheduler.Review(card, r.Rating, DateTimeOffset.FromUnixTimeMilliseconds(r.At)).Card;
                reviews++;
                var e = r.Expected;
                var problems = new List<string>();
                if (card.DueAt.ToUnixTimeMilliseconds() != e.DueAt) problems.Add($"dueAt {card.DueAt.ToUnixTimeMilliseconds()} != {e.DueAt}");
                if (card.LastReviewAt?.ToUnixTimeMilliseconds() != e.LastReviewAt) problems.Add($"lastReviewAt {card.LastReviewAt?.ToUnixTimeMilliseconds()} != {e.LastReviewAt}");
                if ((int)card.State != e.State) problems.Add($"state {(int)card.State} != {e.State}");
                if (card.ScheduleStatus != e.ScheduleStatus) problems.Add($"status {card.ScheduleStatus} != {e.ScheduleStatus}");
                if (card.LearningStep != e.LearningStep) problems.Add($"learningStep {card.LearningStep} != {e.LearningStep}");
                if (card.ScheduledDays != e.ScheduledDays) problems.Add($"scheduledDays {card.ScheduledDays} != {e.ScheduledDays}");
                if (card.Reps != e.Reps || card.Lapses != e.Lapses) problems.Add($"reps/lapses {card.Reps}/{card.Lapses} != {e.Reps}/{e.Lapses}");
                if (Math.Abs(card.Stability - e.Stability) > 1e-8) problems.Add($"S {card.Stability:R} != {e.Stability:R}");
                if (Math.Abs(card.Difficulty - e.Difficulty) > 1e-8) problems.Add($"D {card.Difficulty:R} != {e.Difficulty:R}");
                if (problems.Count > 0)
                {
                    failures.Add($"card {seq.CardId} review {i} (rating {r.Rating}): {string.Join("; ", problems)}");
                    // Continue from the expected state so one divergence is reported once.
                    card = card with
                    {
                        DueAt = DateTimeOffset.FromUnixTimeMilliseconds(e.DueAt),
                        LastReviewAt = e.LastReviewAt is { } l ? DateTimeOffset.FromUnixTimeMilliseconds(l) : null,
                        Stability = e.Stability, Difficulty = e.Difficulty, State = (CardState)e.State,
                        ScheduleStatus = e.ScheduleStatus, LearningStep = e.LearningStep, ScheduledDays = e.ScheduledDays,
                        Reps = e.Reps, Lapses = e.Lapses,
                    };
                }
            }
        }
        Assert.True(reviews > 10_000, $"only {reviews} reviews in the fixture");
        Assert.True(failures.Count == 0, $"{failures.Count} of {reviews} reviews differ:\n" + string.Join("\n", failures.Take(25)));
    }

    [Fact]
    public void Replay_equals_step_by_step_reviews()
    {
        var scheduler = new Fsrs6Scheduler();
        foreach (var seq in Data.Sequences.Take(300))
        {
            var created = DateTimeOffset.FromUnixTimeMilliseconds(seq.CreatedAt);
            var replayed = scheduler.Replay(seq.CardId, created, seq.Reviews.Select(r => new FsrsLogInput(r.Rating, DateTimeOffset.FromUnixTimeMilliseconds(r.At))));
            var last = seq.Reviews[^1].Expected;
            Assert.Equal(last.DueAt, replayed.DueAt.ToUnixTimeMilliseconds());
            Assert.Equal(last.Reps, replayed.Reps);
            Assert.Equal(last.Stability, replayed.Stability, 8);
        }
    }

    [Fact]
    public void New_card_good_then_good_matches_the_documented_example()
    {
        // ts-fsrs probe (2026-12-05): Good → learning step 1 due +10 min; Good at +10 min → review, 2 days.
        var s = new Fsrs6Scheduler();
        var t0 = DateTimeOffset.Parse("2026-12-05T00:00:00Z");
        var c1 = s.Review(s.NewCard(42, t0), 3, t0).Card;
        Assert.Equal(CardState.Learning, c1.State);
        Assert.Equal(1, c1.LearningStep);
        Assert.Equal(t0.AddMinutes(10), c1.DueAt);
        Assert.Equal(2.3065, c1.Stability);
        Assert.Equal(2.11810397, c1.Difficulty);
        var c2 = s.Review(c1, 3, t0.AddMinutes(10)).Card;
        Assert.Equal(CardState.Review, c2.State);
        Assert.Equal(2, c2.ScheduledDays);
        Assert.Equal(DateTimeOffset.Parse("2026-12-07T00:10:00Z"), c2.DueAt);
        Assert.Equal(2.11121424, c2.Difficulty);
    }

    [Theory]
    [InlineData(2.5, 3)]
    [InlineData(-2.5, -2)]
    [InlineData(0.49999999999999994, 0)]
    [InlineData(1.4999999999999998, 1)]
    public void JsRound_matches_JavaScript(double x, double expected) => Assert.Equal(expected, Fsrs6Scheduler.JsRound(x));
}
