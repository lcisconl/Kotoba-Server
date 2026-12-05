using System.Text.Json.Serialization;
using Kotoba.Core.Contracts;

namespace Kotoba.Import;

/// <summary>Difficulty features of a word (see docs/data-formats.md).</summary>
public sealed record LevelFeatures(
    double Zipf,          // wordfreq Zipf of the best form, 0 when unknown
    bool HasFreq,
    bool Common,          // JMdict priority marker
    int KanjiCount,
    double MaxGrade,      // KANJIDIC grade 1–6, 8 = secondary jōyō → 7, jinmeiyō → 9, none → 10
    bool NonJoyo,
    double MaxKanjiFreq,  // KANJIDIC frequency rank / 1000 (3.0 when unranked)
    int KanaLength,
    bool KanaOnly,
    int? FreqRank = null); // rank derived from JMdict priority markers (Tomoshi freq_rank), 1 = most frequent

/// <summary>
/// Least-squares regression of the JLPT level index (N5 = 0 … N1 = 4) on word features, trained on
/// the JLPT-listed JMdict entries, with ordinal calibration: the four level cut points are the
/// score quantiles that reproduce the listed words' level proportions, and scores above the 95th
/// percentile of listed N1 words become 'beyond'. Difficulty (0–100) is the score's percentile
/// among listed words. Coefficients and calibration are stored in app_meta so words outside JMdict
/// can be estimated when added.
/// </summary>
public sealed class LevelModel
{
    [JsonInclude] public double[] Coefficients { get; private set; } = [];
    [JsonInclude] public string[] FeatureNames { get; private set; } = Names;
    /// <summary>N5|N4, N4|N3, N3|N2, N2|N1, N1|beyond.</summary>
    [JsonInclude] public double[] Cuts { get; private set; } = [0.5, 1.5, 2.5, 3.5, 4.6];
    /// <summary>101 score quantiles of the listed words (difficulty percentiles).</summary>
    [JsonInclude] public double[] Quantiles { get; private set; } = [];

    private static readonly string[] Names =
        ["bias", "zipf", "noFreq", "common", "kanjiCount", "maxGrade", "nonJoyo", "maxKanjiFreq", "kanaLength", "kanaOnly", "logRank", "noRank"];

    public static double[] Vector(LevelFeatures f) =>
    [
        1,
        f.HasFreq ? f.Zipf : 0,
        f.HasFreq ? 0 : 1,
        f.Common ? 1 : 0,
        Math.Min(f.KanjiCount, 6),
        f.KanjiCount > 0 ? f.MaxGrade : 0,
        f.NonJoyo ? 1 : 0,
        f.KanjiCount > 0 ? f.MaxKanjiFreq : 0,
        Math.Min(f.KanaLength, 12),
        f.KanaOnly ? 1 : 0,
        f.FreqRank is { } r ? Math.Log10(Math.Max(1, r)) : 0,
        f.FreqRank is null ? 1 : 0,
    ];

    public static LevelModel Fit(IReadOnlyList<(LevelFeatures Features, int Level)> samples, double ridge = 1e-3)
    {
        var p = Names.Length;
        var xtx = new double[p, p];
        var xty = new double[p];
        foreach (var (features, level) in samples)
        {
            var x = Vector(features);
            for (var i = 0; i < p; i++)
            {
                xty[i] += x[i] * level;
                for (var j = 0; j < p; j++) xtx[i, j] += x[i] * x[j];
            }
        }
        for (var i = 1; i < p; i++) xtx[i, i] += ridge * samples.Count;
        var model = new LevelModel { Coefficients = Solve(xtx, xty) };

        // Ordinal calibration.
        var scored = samples.Select(s => (Score: model.Score(s.Features), s.Level)).OrderBy(s => s.Score).ToList();
        var n = scored.Count;
        var cuts = new double[5];
        var cumulative = 0;
        for (var k = 0; k < 4; k++)
        {
            cumulative += scored.Count(s => s.Level == k);
            cuts[k] = Quantile(scored.Select(s => s.Score).ToList(), (double)cumulative / n);
        }
        var n1 = scored.Where(s => s.Level == 4).Select(s => s.Score).ToList();
        cuts[4] = n1.Count > 0 ? Quantile(n1, 0.95) : cuts[3] + 1;
        model.Cuts = cuts;
        var all = scored.Select(s => s.Score).ToList();
        model.Quantiles = Enumerable.Range(0, 101).Select(i => Quantile(all, i / 100.0)).ToArray();
        return model;
    }

    private static double Quantile(List<double> sorted, double q)
    {
        if (sorted.Count == 0) return 0;
        var pos = Math.Clamp(q, 0, 1) * (sorted.Count - 1);
        var lo = (int)Math.Floor(pos);
        var hi = Math.Min(lo + 1, sorted.Count - 1);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    public double Score(LevelFeatures f)
    {
        var x = Vector(f);
        double s = 0;
        for (var i = 0; i < x.Length && i < Coefficients.Length; i++) s += x[i] * Coefficients[i];
        return s;
    }

    public JlptLevel LevelOf(double score)
    {
        for (var k = 0; k < Cuts.Length; k++)
            if (score < Cuts[k]) return (JlptLevel)k;
        return JlptLevel.Beyond;
    }

    /// <summary>0..100 = percentile among listed words; listed words stay inside their level's band.</summary>
    public double DifficultyScore(double score, JlptLevel? listed)
    {
        double pct;
        if (Quantiles.Length < 2) pct = Math.Clamp((score + 0.5) / 6.0, 0, 1) * 100;
        else
        {
            var i = Array.BinarySearch(Quantiles, score);
            if (i < 0) i = ~i;
            if (i <= 0) pct = 0;
            else if (i >= Quantiles.Length) pct = 100;
            else
            {
                var lo = Quantiles[i - 1];
                var hi = Quantiles[i];
                pct = i - 1 + (hi > lo ? (score - lo) / (hi - lo) : 0);
            }
        }
        if (listed is { } l && l != JlptLevel.Beyond)
        {
            // Bands by level: N5 0–20, N4 20–40, … N1 80–100.
            var idx = (int)l;
            pct = idx * 20 + Math.Clamp(pct, 0, 100) / 5;
        }
        return Math.Round(Math.Clamp(pct, 0, 100), 1);
    }

    private static double[] Solve(double[,] a, double[] b)
    {
        var n = b.Length;
        var m = (double[,])a.Clone();
        var y = (double[])b.Clone();
        for (var col = 0; col < n; col++)
        {
            var pivot = col;
            for (var r = col + 1; r < n; r++) if (Math.Abs(m[r, col]) > Math.Abs(m[pivot, col])) pivot = r;
            if (Math.Abs(m[pivot, col]) < 1e-12) continue;
            if (pivot != col)
            {
                for (var k = 0; k < n; k++) (m[col, k], m[pivot, k]) = (m[pivot, k], m[col, k]);
                (y[col], y[pivot]) = (y[pivot], y[col]);
            }
            for (var r = 0; r < n; r++)
            {
                if (r == col) continue;
                var factor = m[r, col] / m[col, col];
                if (factor == 0) continue;
                for (var k = col; k < n; k++) m[r, k] -= factor * m[col, k];
                y[r] -= factor * y[col];
            }
        }
        var x = new double[n];
        for (var i = 0; i < n; i++) x[i] = Math.Abs(m[i, i]) < 1e-12 ? 0 : y[i] / m[i, i];
        return x;
    }
}
