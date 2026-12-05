using Kotoba.Core;
using Kotoba.Core.Contracts;

namespace Kotoba.Srs;

/// <summary>Scheduler options; the defaults are exactly the ones in docs/api.md.</summary>
public sealed record Fsrs6Options
{
    public double DesiredRetention { get; init; } = 0.9;
    public int MaximumInterval { get; init; } = 36500;
    public bool EnableShortTerm { get; init; } = true;
    /// <summary>Learning steps in minutes (ts-fsrs ['1m','10m']).</summary>
    public IReadOnlyList<double> LearningSteps { get; init; } = [1, 10];
    /// <summary>Relearning steps in minutes (ts-fsrs ['10m']).</summary>
    public IReadOnlyList<double> RelearningSteps { get; init; } = [10];
    public double GraduatingInterval { get; init; } = 1;
    public IReadOnlyList<double>? Weights { get; init; }
}

/// <summary>
/// Port of ts-fsrs 6.0.1 <c>DefaultScheduler({ version: 'FSRS-6', enableFuzz: false, ... })</c>:
/// the FSRS-6 model plus the default middleware chain
/// (desired-retention → fuzzing(off) → stats → scheduled-days → learning-steps →
/// maximum-interval → monotonic-interval) on the srs-kit base scheduler with the Date chrono
/// (UTC calendar-day elapsed days, millisecond arithmetic with JS truncation).
/// Source: ts-fsrs/dist/fsrs-6-*.mjs, middlewares-*.mjs, srs-kit scheduler-*.js, chrono/date.
/// </summary>
public sealed class Fsrs6Scheduler : ISrsScheduler
{
    public const string ModelName = "FSRS-6";

    public static readonly double[] DefaultWeights =
    [
        0.212, 1.2931, 2.3065, 8.2956, 6.4133, 0.8334, 3.0194, 0.001, 1.8722, 0.1666, 0.796,
        1.4835, 0.0614, 0.2629, 1.6483, 0.6014, 1.8729, 0.5425, 0.0912, 0.0658, 0.1542,
    ];

    private const double SMin = 0.001;
    private const double SMax = 36500;
    private const double MsPerDay = 86_400_000;
    private const int Again = 1, Hard = 2, Good = 3, Easy = 4;

    private readonly Fsrs6Options _options;
    private readonly double[] _w;
    private readonly double _decay;
    private readonly double _factor;

    public Fsrs6Scheduler() : this(new Fsrs6Options()) { }

    public Fsrs6Scheduler(Fsrs6Options options)
    {
        _options = options;
        var weights = (options.Weights ?? DefaultWeights).ToArray();
        if (weights.Length != 21) throw new ArgumentException("FSRS-6 needs 21 weights");
        _w = ClipParameters(weights, options.RelearningSteps.Count, options.EnableShortTerm);
        _decay = -_w[20];
        _factor = RoundTo(Math.Exp(Math.Pow(_decay, -1) * Math.Log(0.9)) - 1, 8);
    }

    // ---- JS numeric helpers ----------------------------------------------------------------

    /// <summary>JavaScript Math.round: rounds half towards +∞ (also for negative numbers).</summary>
    internal static double JsRound(double x)
    {
        if (double.IsNaN(x) || double.IsInfinity(x)) return x;
        var floor = Math.Floor(x);
        return x - floor >= 0.5 ? floor + 1 : floor;
    }

    /// <summary>ts-fsrs help.ts roundTo: Math.round(num * 10**d) / 10**d.</summary>
    internal static double RoundTo(double num, int decimals)
    {
        var factor = Math.Pow(10, decimals);
        return JsRound(num * factor) / factor;
    }

    private static double Clamp(double v, double min, double max) => Math.Min(Math.Max(v, min), max);

    private static double[] ClipParameters(double[] p, int numRelearningSteps, bool enableShortTerm)
    {
        double[][] bounds =
        [
            [SMin, 100], [SMin, 100], [SMin, 100], [SMin, 100], [1, 10], [0.001, 4], [0.001, 4],
            [0.001, 0.75], [0, 4.5], [0, 0.8], [0.001, 3.5], [0.001, 5], [0.001, 0.25], [0.001, 0.9],
            [0, 4], [0, 1], [1, 6], [0, 2], [0, 2], [enableShortTerm ? 0.01 : 0, 0.8], [0.1, 0.8],
        ];
        if (Math.Max(0, numRelearningSteps) > 1)
        {
            var w11 = Clamp(p[11], bounds[11][0], bounds[11][1]);
            var w13 = Clamp(p[13], bounds[13][0], bounds[13][1]);
            var w14 = Clamp(p[14], bounds[14][0], bounds[14][1]);
            var value = -(Math.Log(w11) + Math.Log(Math.Pow(2, w13) - 1) + w14 * 0.3) / numRelearningSteps;
            var ceiling = Clamp(RoundTo(Math.Sqrt(Math.Max(value, 0)), 8), 0.01, 2);
            bounds[17] = [bounds[17][0], ceiling];
            bounds[18] = [bounds[18][0], ceiling];
        }
        var outp = new double[p.Length];
        for (var i = 0; i < p.Length; i++) outp[i] = Clamp(p[i], bounds[i][0], bounds[i][1]);
        return outp;
    }

    // ---- FSRS-6 algorithm (fsrs-6/algorithm.ts) ----------------------------------------------

    internal double ForgettingCurve(double elapsedDays, double stability) =>
        RoundTo(Math.Pow(1 + _factor * elapsedDays / stability, _decay), 8);

    private double InitStability(int g) => Clamp(_w[g - 1], SMin, SMax);

    private double InitDifficulty(int g) => RoundTo(_w[4] - Math.Exp((g - 1) * _w[5]) + 1, 8);

    private double NextIntervalDays(double s, double desiredRetention) =>
        Math.Max(JsRound(s / _factor * (Math.Pow(desiredRetention, 1 / _decay) - 1)), 1);

    private double LinearDamping(double deltaD, double oldD) => RoundTo(deltaD * (10 - oldD) / 9, 8);

    private double MeanReversion(double init, double current) => RoundTo(_w[7] * init + (1 - _w[7]) * current, 8);

    private double NextDifficulty(double d, int g)
    {
        var deltaD = -_w[6] * (g - 3);
        var nextD = d + LinearDamping(deltaD, d);
        return Clamp(MeanReversion(InitDifficulty(Easy), nextD), 1, 10);
    }

    private double NextRecallStability(double d, double s, double r, int g)
    {
        var hardPenalty = g == Hard ? _w[15] : 1;
        var easyBound = g == Easy ? _w[16] : 1;
        return RoundTo(Clamp(
            s * (1 + Math.Exp(_w[8]) * (11 - d) * Math.Pow(s, -_w[9]) * (Math.Exp((1 - r) * _w[10]) - 1) * hardPenalty * easyBound),
            SMin, SMax), 8);
    }

    private double NextForgetStability(double d, double s, double r) =>
        RoundTo(Clamp(_w[11] * Math.Pow(d, -_w[12]) * (Math.Pow(s + 1, _w[13]) - 1) * Math.Exp((1 - r) * _w[14]), SMin, SMax), 8);

    private double NextShortTermStability(double s, int g)
    {
        var sinc = Math.Pow(s, -_w[19]) * Math.Exp(_w[17] * (g - 3 + _w[18]));
        var masked = g >= Hard ? Math.Max(sinc, 1) : sinc;
        return RoundTo(Clamp(s * masked, SMin, SMax), 8);
    }

    private (double D, double S) NextState(double d, double s, double t, int g, double r)
    {
        if (t < 0) throw new ArgumentException($"Invalid delta_t {t}");
        if (d == 0 && s == 0) return (Clamp(InitDifficulty(g), 1, 10), InitStability(g));
        if (d < 1 || s < SMin) throw new InvalidOperationException($"Invalid memory state d={d} s={s}");
        if (double.IsNaN(r)) r = ForgettingCurve(t, s);
        double newS;
        if (t == 0 && _options.EnableShortTerm) newS = NextShortTermStability(s, g);
        else if (g == Again)
        {
            var afterFail = NextForgetStability(d, s, r);
            double w17 = 0, w18 = 0;
            if (_options.EnableShortTerm) { w17 = _w[17]; w18 = _w[18]; }
            var nextSMin = s / Math.Exp(w17 * w18);
            newS = Clamp(RoundTo(nextSMin, 8), SMin, afterFail);
        }
        else newS = NextRecallStability(d, s, r, g);
        return (NextDifficulty(d, g), newS);
    }

    // ---- Date chrono (srs-kit chrono/presets/date) -------------------------------------------

    /// <summary>Floor of the UTC calendar-date difference in days.</summary>
    internal static int DateDiffInDays(DateTimeOffset last, DateTimeOffset cur)
    {
        var a = new DateTime(last.UtcDateTime.Year, last.UtcDateTime.Month, last.UtcDateTime.Day, 0, 0, 0, DateTimeKind.Utc);
        var b = new DateTime(cur.UtcDateTime.Year, cur.UtcDateTime.Month, cur.UtcDateTime.Day, 0, 0, 0, DateTimeKind.Utc);
        return (int)Math.Floor((b - a).TotalMilliseconds / MsPerDay);
    }

    /// <summary>new Date(from.getTime() + days * 864e5) — Date applies TimeClip (truncation).</summary>
    internal static DateTimeOffset AddDays(DateTimeOffset from, double days)
    {
        var ms = from.ToUnixTimeMilliseconds() + days * MsPerDay;
        return DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Truncate(ms));
    }

    private static DateTimeOffset TruncMs(DateTimeOffset t) => DateTimeOffset.FromUnixTimeMilliseconds(t.ToUnixTimeMilliseconds());

    // ---- learning steps (middlewares/learning-steps) -----------------------------------------

    private sealed record StepPlan(double ScheduledMinutes, int NextStep);

    private Dictionary<int, StepPlan> CalculateLearningSteps(CardState state, int learningStep)
    {
        var steps = state is CardState.Relearning or CardState.Review ? _options.RelearningSteps : _options.LearningSteps;
        var result = new Dictionary<int, StepPlan>();
        if (steps.Count == 0 || learningStep >= steps.Count) return result;
        var stepUnit = steps[Math.Max(0, learningStep)];
        if (state == CardState.Review)
        {
            result[Again] = new StepPlan(stepUnit, 0);
            return result;
        }
        var first = steps[0];
        double? second = steps.Count > 1 ? steps[1] : null;
        var hard = second is null ? first * 1.5 : (first + second.Value) / 2;
        result[Again] = new StepPlan(first, 0);
        result[Hard] = new StepPlan(hard, learningStep);
        if (learningStep + 1 < steps.Count)
        {
            var nextMinutes = learningStep == 0 && second is not null ? second.Value : steps[learningStep + 1];
            if (nextMinutes > 0) result[Good] = new StepPlan(nextMinutes, learningStep + 1);
        }
        return result;
    }

    /// <summary>Per-review state shared by the four grades (the srs-kit "candidate").</summary>
    private sealed class Candidate
    {
        public required Fsrs6Scheduler Owner { get; init; }
        public required double D { get; init; }
        public required double S { get; init; }
        public required double ElapsedDays { get; init; }
        public required double Retrievability { get; init; }
        public required Dictionary<int, StepPlan> Steps { get; init; }
        public required Dictionary<int, double> StepIntervals { get; init; }
        public required bool HasSteps { get; init; }
        public Dictionary<int, bool> OverridesStep { get; } = new();
        private readonly Dictionary<int, (double D, double S)> _memory = new();

        public (double D, double S) Step(int grade)
        {
            if (!_memory.TryGetValue(grade, out var m))
            {
                m = Owner.NextState(D, S, ElapsedDays, grade, Retrievability);
                _memory[grade] = m;
            }
            return m;
        }

        /// <summary>Model interval wrapped by the learning-steps policy (allowModelOverride = false).</summary>
        public double NextInterval(int grade)
        {
            var model = new Lazy<double>(() => Owner.NextIntervalDays(Step(grade).S, Owner._options.DesiredRetention));
            var hasStep = StepIntervals.TryGetValue(grade, out var stepInterval);
            double interval;
            if (!Owner._options.EnableShortTerm) interval = model.Value;
            else if (grade == Again) interval = hasStep ? stepInterval : model.Value;
            else if (!hasStep) interval = HasSteps ? Math.Max(model.Value, Owner._options.GraduatingInterval) : model.Value;
            else interval = stepInterval;
            if (Owner._options.EnableShortTerm) OverridesStep[grade] = hasStep && interval != stepInterval;
            return interval;
        }
    }

    private Candidate Prepare(FsrsCard card, DateTimeOffset now)
    {
        double elapsed = card.State == CardState.New ? 0 : DateDiffInDays(card.LastReviewAt ?? card.DueAt, now);
        if (elapsed < 0) throw new ArgumentException($"Review time {now:O} is before the last review {card.LastReviewAt:O}");
        var r = card.State == CardState.New || card.Stability == 0 ? double.NaN : ForgettingCurve(elapsed, card.Stability);
        var steps = _options.EnableShortTerm ? CalculateLearningSteps(card.State, card.LearningStep) : new Dictionary<int, StepPlan>();
        var stepIntervals = new Dictionary<int, double>();
        foreach (var (grade, plan) in steps)
        {
            var minutes = JsRound(Math.Max(0, plan.ScheduledMinutes) * 60) / 60;
            if (minutes > 0) stepIntervals[grade] = minutes / 1440;
        }
        var stepList = card.State is CardState.Relearning or CardState.Review ? _options.RelearningSteps : _options.LearningSteps;
        return new Candidate
        {
            Owner = this,
            D = card.Difficulty,
            S = card.Stability,
            ElapsedDays = elapsed,
            Retrievability = r,
            Steps = steps,
            StepIntervals = stepIntervals,
            HasSteps = stepList.Count > 0,
        };
    }

    // ---- monotonic interval (middlewares/monotonic-interval) ---------------------------------

    private static double ToSeconds(double days) => JsRound(days * 86400);

    internal static double CalculateScheduleDay(IReadOnlyList<double> candidates, int maximumInterval)
    {
        double? scheduledDay = null;
        var subDay = candidates[0];
        for (var i = 0; i < candidates.Count; i++)
        {
            var interval = candidates[i];
            if (interval >= 1)
            {
                scheduledDay = Math.Min(scheduledDay is null ? interval : Math.Max(interval, scheduledDay.Value + 1), maximumInterval);
            }
            else if (scheduledDay is null && i > 0)
            {
                var raised = Math.Max(interval, subDay);
                subDay = subDay > 0 && ToSeconds(interval) >= ToSeconds(candidates[i - 1]) && ToSeconds(raised) == ToSeconds(subDay)
                    ? subDay + 1.0 / 86400
                    : raised;
            }
        }
        return scheduledDay ?? subDay;
    }

    // ---- review pipeline ---------------------------------------------------------------------

    private (FsrsCard Card, FsrsReviewLog Log) RunReview(FsrsCard card, Candidate c, int grade, DateTimeOffset now)
    {
        if (grade is < Again or > Easy) throw new ArgumentOutOfRangeException(nameof(grade));

        // core: scheduledDays = candidate.nextInterval(step(grade))
        var memory = c.Step(grade);
        var scheduledDays = c.NextInterval(grade);

        // monotonic-interval (after next())
        scheduledDays = grade switch
        {
            Again => CalculateScheduleDay([scheduledDays], _options.MaximumInterval),
            Hard => CalculateScheduleDay([c.NextInterval(Again), scheduledDays], _options.MaximumInterval),
            Good => CalculateScheduleDay([c.NextInterval(Again), c.NextInterval(Hard), scheduledDays], _options.MaximumInterval),
            _ => CalculateScheduleDay([c.NextInterval(Again), c.NextInterval(Hard), c.NextInterval(Good), scheduledDays], _options.MaximumInterval),
        };
        // maximum-interval
        scheduledDays = Math.Min(scheduledDays, _options.MaximumInterval);
        // learning-steps nextInterval (after next()): explicit steps keep their exact delay
        if (_options.EnableShortTerm && c.StepIntervals.TryGetValue(grade, out var stepInterval) && !c.OverridesStep.GetValueOrDefault(grade))
        {
            scheduledDays = stepInterval;
        }

        // finalizeReview: new memory state, state Review
        var state = CardState.Review;
        var scheduleStatus = "review";
        var learningStep = 0;
        // learning-steps review (after next()); `resolved` only exists with short-term enabled
        var shortTerm = _options.EnableShortTerm;
        var step = shortTerm && c.StepIntervals.ContainsKey(grade) ? c.Steps.GetValueOrDefault(grade) : null;
        if ((shortTerm && grade == Again && c.OverridesStep.GetValueOrDefault(Again)) || scheduledDays < _options.GraduatingInterval)
        {
            state = card.State switch
            {
                CardState.New => CardState.Learning,
                CardState.Review => CardState.Relearning,
                _ => card.State,
            };
            scheduleStatus = "learning";
            if (step is not null) learningStep = Math.Max(0, step.NextStep);
        }
        // stats
        var isLapse = grade == Again && card.State == CardState.Review;
        // scheduled-days: integer days on the card (fractionalDays = false for FSRS-6)
        var cardScheduledDays = (int)Math.Floor(Math.Max(0, scheduledDays));
        // chrono defaults: dueAt = now + scheduledDays, lastReviewAt = now
        var next = new FsrsCard
        {
            CardId = card.CardId,
            DueAt = AddDays(now, scheduledDays),
            LastReviewAt = TruncMs(now),
            Stability = memory.S,
            Difficulty = memory.D,
            State = state,
            ScheduleStatus = scheduleStatus,
            LearningStep = learningStep,
            ScheduledDays = cardScheduledDays,
            Reps = card.Reps + 1,
            Lapses = isLapse ? card.Lapses + 1 : card.Lapses,
        };
        var log = new FsrsReviewLog(card.CardId, grade, TruncMs(now), card.State, card.ScheduledDays, card.LearningStep, card.Stability, card.Difficulty, card.DueAt);
        return (next, log);
    }

    // ---- ISrsScheduler -----------------------------------------------------------------------

    public FsrsCard NewCard(long cardId, DateTimeOffset now) => new()
    {
        CardId = cardId,
        DueAt = TruncMs(now),
        LastReviewAt = null,
        Stability = 0,
        Difficulty = 0,
        State = CardState.New,
        ScheduleStatus = "new",
        LearningStep = 0,
        ScheduledDays = 0,
        Reps = 0,
        Lapses = 0,
    };

    public (FsrsCard Card, FsrsReviewLog Log) Review(FsrsCard card, int rating, DateTimeOffset now)
    {
        now = TruncMs(now);
        return RunReview(card, Prepare(card, now), rating, now);
    }

    public IReadOnlyDictionary<int, FsrsCard> Preview(FsrsCard card, DateTimeOffset now)
    {
        now = TruncMs(now);
        var c = Prepare(card, now);
        var result = new Dictionary<int, FsrsCard>();
        foreach (var g in new[] { Again, Hard, Good, Easy }) result[g] = RunReview(card, c, g, now).Card;
        return result;
    }

    public FsrsCard Replay(long cardId, DateTimeOffset createdAt, IEnumerable<FsrsLogInput> logs)
    {
        var card = NewCard(cardId, createdAt);
        foreach (var log in logs)
        {
            var at = TruncMs(log.ReviewedAt);
            // A log stamped before the previous review (device clock skew) is applied at the
            // previous review time so elapsed days never go negative.
            if (card.LastReviewAt is { } last && at < last) at = last;
            card = Review(card, log.Rating, at).Card;
        }
        return card;
    }

    /// <summary>Probability of recall at <paramref name="now"/> (0 for new cards).</summary>
    public double Retrievability(FsrsCard card, DateTimeOffset now)
    {
        if (card.State == CardState.New || card.Stability <= 0) return 0;
        var elapsed = Math.Max(0, DateDiffInDays(card.LastReviewAt ?? card.DueAt, now));
        return ForgettingCurve(elapsed, card.Stability);
    }
}
