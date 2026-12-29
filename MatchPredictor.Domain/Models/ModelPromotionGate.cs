namespace MatchPredictor.Domain.Models;

public sealed record ModelPromotionGateResult(
    bool ShouldPromote,
    double PValue,
    double ChampionLoss,
    double ChallengerLoss,
    double Improvement,
    int SampleCount,
    double TestStatistic,
    string Summary);

public static class ModelPromotionGate
{
    public const int DefaultMinimumSampleCount = 100;
    public const double DefaultAlpha = 0.05;

    public static ModelPromotionGateResult Evaluate(
        IReadOnlyList<double> championLosses,
        IReadOnlyList<double> challengerLosses,
        int minSamples = DefaultMinimumSampleCount,
        double alpha = DefaultAlpha)
    {
        ArgumentNullException.ThrowIfNull(championLosses);
        ArgumentNullException.ThrowIfNull(challengerLosses);

        if (championLosses.Count != challengerLosses.Count)
        {
            throw new ArgumentException("Champion and challenger loss collections must have equal sample counts.");
        }

        var n = championLosses.Count;
        if (n < minSamples)
        {
            return new ModelPromotionGateResult(
                ShouldPromote: false,
                PValue: 1.0,
                ChampionLoss: championLosses.Count > 0 ? championLosses.Average() : 0.0,
                ChallengerLoss: challengerLosses.Count > 0 ? challengerLosses.Average() : 0.0,
                Improvement: 0.0,
                SampleCount: n,
                TestStatistic: 0.0,
                Summary: $"Insufficient samples: {n} < {minSamples} required.");
        }

        var champMean = championLosses.Average();
        var challMean = challengerLosses.Average();
        var improvement = champMean - challMean;

        // If challenger is not better on average, immediately reject
        if (improvement <= 0)
        {
            return new ModelPromotionGateResult(
                ShouldPromote: false,
                PValue: 1.0,
                ChampionLoss: champMean,
                ChallengerLoss: challMean,
                Improvement: improvement,
                SampleCount: n,
                TestStatistic: 0.0,
                Summary: $"Challenger loss ({challMean:F4}) did not beat champion loss ({champMean:F4}).");
        }

        // Wilcoxon Signed-Rank Test on paired differences: d_i = champ_i - chall_i
        // Higher d_i means champion had higher loss -> challenger was better
        var diffs = new List<double>(n);
        for (var i = 0; i < n; i++)
        {
            diffs.Add(championLosses[i] - challengerLosses[i]);
        }

        var nonZero = diffs.Where(d => Math.Abs(d) > 1e-9).ToList();
        var nr = nonZero.Count;
        if (nr < 10)
        {
            return new ModelPromotionGateResult(
                ShouldPromote: false,
                PValue: 1.0,
                ChampionLoss: champMean,
                ChallengerLoss: challMean,
                Improvement: improvement,
                SampleCount: n,
                TestStatistic: 0.0,
                Summary: "Too few non-zero differences to establish statistical significance.");
        }

        // Order by absolute difference
        var indexed = nonZero
            .Select((d, idx) => (Diff: d, AbsDiff: Math.Abs(d)))
            .OrderBy(x => x.AbsDiff)
            .ToList();

        // Assign fractional ranks for ties
        var ranks = new double[nr];
        var iRank = 0;
        var tieAdjustment = 0.0;

        while (iRank < nr)
        {
            var jRank = iRank;
            while (jRank < nr - 1 && Math.Abs(indexed[jRank + 1].AbsDiff - indexed[iRank].AbsDiff) < 1e-9)
            {
                jRank++;
            }

            var groupSize = jRank - iRank + 1;
            var avgRank = (iRank + 1 + jRank + 1) / 2.0;

            for (var k = iRank; k <= jRank; k++)
            {
                ranks[k] = avgRank;
            }

            if (groupSize > 1)
            {
                tieAdjustment += (Math.Pow(groupSize, 3) - groupSize);
            }

            iRank = jRank + 1;
        }

        var wPlus = 0.0;
        for (var i = 0; i < nr; i++)
        {
            if (indexed[i].Diff > 0)
            {
                wPlus += ranks[i];
            }
        }

        var meanW = nr * (nr + 1.0) / 4.0;
        var varW = (nr * (nr + 1.0) * (2.0 * nr + 1.0) - (tieAdjustment / 2.0)) / 24.0;
        var stdW = Math.Sqrt(Math.Max(1e-9, varW));

        // Continuity correction
        var z = (wPlus - meanW - 0.5 * Math.Sign(wPlus - meanW)) / stdW;

        // One-tailed p-value for H1: challenger loss < champion loss (wPlus > meanW)
        var pValue = 1.0 - NormalCdf(z);

        var shouldPromote = pValue < alpha && improvement > 0;
        var summary = shouldPromote
            ? $"Challenger cleared promotion gate: improvement = {improvement:F4}, p-value = {pValue:F4} (< {alpha:F2}), N = {n}."
            : $"Promotion rejected: p-value = {pValue:F4} (threshold = {alpha:F2}), N = {n}.";

        return new ModelPromotionGateResult(
            ShouldPromote: shouldPromote,
            PValue: pValue,
            ChampionLoss: champMean,
            ChallengerLoss: challMean,
            Improvement: improvement,
            SampleCount: n,
            TestStatistic: z,
            Summary: summary);
    }

    /// <summary>
    /// Evaluates whether <paramref name="challengerLosses"/> achieves a statistically significant
    /// reduction in mean loss (e.g., Brier score) versus <paramref name="championLosses"/> using
    /// a one-tailed weighted paired Diebold-Mariano / z-test on paired differences
    /// d_i = champion_i - challenger_i with Kish effective sample size n_eff = (sum w)^2 / sum(w^2).
    /// Unlike Wilcoxon signed-rank (which tests the median difference and can reject smooth
    /// calibrators on skewed binary squared errors), this directly tests E[d] &gt; 0.
    /// </summary>
    public static ModelPromotionGateResult EvaluateMeanLoss(
        IReadOnlyList<double> championLosses,
        IReadOnlyList<double> challengerLosses,
        IReadOnlyList<double>? weights = null,
        int minSamples = DefaultMinimumSampleCount,
        double alpha = DefaultAlpha)
    {
        ArgumentNullException.ThrowIfNull(championLosses);
        ArgumentNullException.ThrowIfNull(challengerLosses);

        if (championLosses.Count != challengerLosses.Count)
        {
            throw new ArgumentException("Champion and challenger loss collections must have equal sample counts.");
        }

        if (weights is not null && weights.Count != championLosses.Count)
        {
            throw new ArgumentException("Weights collection must match loss collection length.");
        }

        var n = championLosses.Count;
        if (n == 0)
        {
            return new ModelPromotionGateResult(
                ShouldPromote: false,
                PValue: 1.0,
                ChampionLoss: 0.0,
                ChallengerLoss: 0.0,
                Improvement: 0.0,
                SampleCount: 0,
                TestStatistic: 0.0,
                Summary: $"Insufficient samples: 0 < {minSamples} required.");
        }

        var sumW = 0.0;
        var sumW2 = 0.0;
        var weightedChamp = 0.0;
        var weightedChall = 0.0;
        var diffs = new double[n];
        var effectiveWeights = new double[n];

        for (var i = 0; i < n; i++)
        {
            var w = weights is not null ? Math.Max(weights[i], 1e-6) : 1.0;
            effectiveWeights[i] = w;
            sumW += w;
            sumW2 += w * w;
            weightedChamp += w * championLosses[i];
            weightedChall += w * challengerLosses[i];
            diffs[i] = championLosses[i] - challengerLosses[i];
        }

        var champMean = weightedChamp / Math.Max(sumW, 1e-12);
        var challMean = weightedChall / Math.Max(sumW, 1e-12);
        var meanDiff = champMean - challMean;

        if (n < minSamples)
        {
            return new ModelPromotionGateResult(
                ShouldPromote: false,
                PValue: 1.0,
                ChampionLoss: champMean,
                ChallengerLoss: challMean,
                Improvement: meanDiff,
                SampleCount: n,
                TestStatistic: 0.0,
                Summary: $"Insufficient samples: {n} < {minSamples} required.");
        }

        if (meanDiff <= 0)
        {
            return new ModelPromotionGateResult(
                ShouldPromote: false,
                PValue: 1.0,
                ChampionLoss: champMean,
                ChallengerLoss: challMean,
                Improvement: meanDiff,
                SampleCount: n,
                TestStatistic: 0.0,
                Summary: $"Challenger mean loss ({challMean:F4}) did not beat champion mean loss ({champMean:F4}).");
        }

        var nEff = (sumW * sumW) / Math.Max(sumW2, 1e-12);
        if (nEff <= 1.0)
        {
            return new ModelPromotionGateResult(
                ShouldPromote: false,
                PValue: 1.0,
                ChampionLoss: champMean,
                ChallengerLoss: challMean,
                Improvement: meanDiff,
                SampleCount: n,
                TestStatistic: 0.0,
                Summary: "Effective sample size too small for paired mean-loss test.");
        }

        var weightedSqDev = 0.0;
        for (var i = 0; i < n; i++)
        {
            var centered = diffs[i] - meanDiff;
            weightedSqDev += effectiveWeights[i] * centered * centered;
        }

        var weightedVar = (weightedSqDev / Math.Max(sumW, 1e-12)) * (nEff / (nEff - 1.0));
        if (weightedVar <= 1e-15)
        {
            return new ModelPromotionGateResult(
                ShouldPromote: true,
                PValue: 0.0,
                ChampionLoss: champMean,
                ChallengerLoss: challMean,
                Improvement: meanDiff,
                SampleCount: n,
                TestStatistic: double.PositiveInfinity,
                Summary: $"Challenger consistently beat champion: improvement = {meanDiff:F4}, p-value = 0.0000, N = {n}.");
        }

        var standardError = Math.Sqrt(weightedVar / nEff);
        var z = meanDiff / standardError;
        var pValue = Math.Clamp(1.0 - NormalCdf(z), 0.0, 1.0);
        var shouldPromote = pValue < alpha && meanDiff > 0;
        var summary = shouldPromote
            ? $"Challenger cleared mean-loss gate: improvement = {meanDiff:F4}, p-value = {pValue:F4} (< {alpha:F2}), N = {n} (n_eff = {nEff:F0})."
            : $"Promotion rejected: mean improvement = {meanDiff:F4}, p-value = {pValue:F4} (threshold = {alpha:F2}), N = {n}.";

        return new ModelPromotionGateResult(
            ShouldPromote: shouldPromote,
            PValue: pValue,
            ChampionLoss: champMean,
            ChallengerLoss: challMean,
            Improvement: meanDiff,
            SampleCount: n,
            TestStatistic: z,
            Summary: summary);
    }

    /// <summary>
    /// Cumulative distribution function for standard normal distribution N(0, 1).
    /// </summary>
    public static double NormalCdf(double z)
    {
        return 0.5 * (1.0 + Erf(z / Math.Sqrt(2.0)));
    }

    /// <summary>
    /// Error function approximation (Chebyshev fitting, maximal error 1.5e-7).
    /// </summary>
    public static double Erf(double x)
    {
        var sign = x < 0 ? -1.0 : 1.0;
        x = Math.Abs(x);

        var t = 1.0 / (1.0 + 0.3275911 * x);
        var poly = t * (0.254829592 + t * (-0.284496736 + t * (1.421413741 + t * (-1.453152027 + t * 1.061405429))));

        return sign * (1.0 - poly * Math.Exp(-x * x));
    }
}
