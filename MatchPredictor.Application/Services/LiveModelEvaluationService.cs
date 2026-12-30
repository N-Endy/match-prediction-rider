using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Application.Services;

/// <summary>
/// Evaluates shadow in-play model calibration, Brier discrimination vs baseline,
/// chronological stability, and recency to gate promotion from shadow to visible picks.
/// </summary>
public sealed class LiveModelEvaluationService : ILiveModelEvaluationService
{
    public const int MinSettledRecommendations = 150;
    public const int MinSettledSamples = 1000;
    public const int MinBucketCountForErrorCheck = 30;
    public const double MaxAllowedBucketCalibrationError = 0.04;
    public const double MinRecent30dShare = 0.30;

    private readonly ApplicationDbContext _dbContext;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LiveModelEvaluationService> _logger;

    public LiveModelEvaluationService(
        ApplicationDbContext dbContext,
        ILogger<LiveModelEvaluationService> logger,
        TimeProvider? timeProvider = null)
    {
        _dbContext = dbContext;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<LiveMarketGateReport>> EvaluateAllMarketsAsync(
        bool persistGateStates = false,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var recentCutoffUtc = nowUtc.AddDays(-30);

        var samples = await _dbContext.LiveModelSamples
            .AsNoTracking()
            .Where(s => s.SettledAtUtc != null && !s.IsVoid && s.OutcomeOccurred != null)
            .OrderBy(s => s.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        var recCountsByMarket = await _dbContext.LiveRecommendations
            .AsNoTracking()
            .Where(r => r.SettledAtUtc != null && !r.IsVoid && r.OutcomeOccurred != null)
            .GroupBy(r => r.Market)
            .Select(g => new { Market = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Market, x => x.Count, cancellationToken);

        var existingStates = persistGateStates
            ? await _dbContext.LiveMarketGateStates.ToDictionaryAsync(g => g.Market, cancellationToken)
            : new Dictionary<LiveMarket, LiveMarketGateState>();

        var reports = new List<LiveMarketGateReport>();

        foreach (var market in Enum.GetValues<LiveMarket>())
        {
            var marketSamples = samples.Where(s => s.Market == market).ToList();
            var recCount = recCountsByMarket.GetValueOrDefault(market, 0);

            var report = EvaluateSingleMarket(market, marketSamples, recCount, recentCutoffUtc);
            reports.Add(report);

            if (persistGateStates)
            {
                if (!existingStates.TryGetValue(market, out var state))
                {
                    state = new LiveMarketGateState { Market = market };
                    _dbContext.LiveMarketGateStates.Add(state);
                    existingStates[market] = state;
                }

                var wasPromoted = state.IsPromoted;
                state.IsPromoted = report.IsPromoted;
                if (report.IsPromoted && !wasPromoted)
                {
                    state.PromotedAtUtc = nowUtc;
                }
                else if (!report.IsPromoted)
                {
                    state.PromotedAtUtc = null;
                }

                state.LastEvaluatedAtUtc = nowUtc;
                state.SettledRecommendationCount = report.SettledRecommendationCount;
                state.SettledSampleCount = report.SettledSampleCount;
                state.Recent30dShare = report.Recent30dShare;
                state.MaxBucketCalibrationError = report.MaxBucketCalibrationError;
                state.SampleBrierScore = report.SampleBrierScore;
                state.BaselineBrierScore = report.BaselineBrierScore;
                state.PassedFirstHalf = report.PassedStability;
                state.PassedSecondHalf = report.PassedStability;
                state.StatusReason = report.StatusReason;

                _logger.LogInformation(
                    "Live gate [{Market}]: promoted={Promoted} (recs={Recs}, samples={Samples}, brier={Brier:0.0000} vs {Base:0.0000}, maxCalErr={Err:0.000}) - {Reason}",
                    market, report.IsPromoted, report.SettledRecommendationCount, report.SettledSampleCount,
                    report.SampleBrierScore, report.BaselineBrierScore, report.MaxBucketCalibrationError, report.StatusReason);
            }
        }

        if (persistGateStates)
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        return reports;
    }

    public static LiveMarketGateReport EvaluateSingleMarket(
        LiveMarket market,
        IReadOnlyList<LiveModelSample> orderedSamples,
        int settledRecCount,
        DateTime recentCutoffUtc)
    {
        var sampleCount = orderedSamples.Count;
        var buckets = BuildReliabilityBuckets(orderedSamples);
        var maxBucketErr = buckets
            .Where(b => b.Count >= MinBucketCountForErrorCheck)
            .Select(b => b.AbsError)
            .DefaultIfEmpty(0.0)
            .Max();

        var (modelBrier, baseBrier) = ComputeBrierPair(orderedSamples);
        var recentShare = sampleCount > 0
            ? orderedSamples.Count(s => s.CreatedAtUtc >= recentCutoffUtc) / (double)sampleCount
            : 0.0;

        var passedSampleSize = settledRecCount >= MinSettledRecommendations && sampleCount >= MinSettledSamples;
        var passedCalibration = sampleCount > 0 &&
            buckets.Where(b => b.Count >= MinBucketCountForErrorCheck)
                   .All(b => b.AbsError <= MaxAllowedBucketCalibrationError);
        var passedBrier = sampleCount > 0 && modelBrier <= baseBrier + 1e-9;
        var passedRecency = sampleCount > 0 && recentShare >= MinRecent30dShare;

        var passedStability = false;
        if (sampleCount >= 200)
        {
            var mid = sampleCount / 2;
            var firstHalf = orderedSamples.Take(mid).ToList();
            var secondHalf = orderedSamples.Skip(mid).ToList();
            passedStability = PassesSplit(firstHalf) && PassesSplit(secondHalf);
        }

        var isPromoted = passedSampleSize && passedCalibration && passedBrier && passedStability && passedRecency;

        var reasons = new List<string>();
        if (!passedSampleSize) reasons.Add($"needs ≥{MinSettledRecommendations} recs ({settledRecCount}) & ≥{MinSettledSamples} samples ({sampleCount})");
        if (!passedCalibration) reasons.Add($"max bucket cal error {maxBucketErr:P1} > {MaxAllowedBucketCalibrationError:P0}");
        if (!passedBrier) reasons.Add($"Brier {modelBrier:0.0000} > baseline {baseBrier:0.0000}");
        if (!passedStability) reasons.Add("chronological half-split stability check failed");
        if (!passedRecency) reasons.Add($"30d share {recentShare:P0} < {MinRecent30dShare:P0}");

        var statusReason = isPromoted
            ? "Promoted: passed all sample, calibration, Brier, stability, and recency checks."
            : "Shadow: " + string.Join("; ", reasons);

        return new LiveMarketGateReport(
            market,
            FormatMarketLabel(market),
            isPromoted,
            settledRecCount,
            sampleCount,
            Math.Round(recentShare, 4),
            Math.Round(maxBucketErr, 4),
            Math.Round(modelBrier, 4),
            Math.Round(baseBrier, 4),
            passedSampleSize,
            passedCalibration,
            passedBrier,
            passedStability,
            passedRecency,
            statusReason,
            buckets);
    }

    private static bool PassesSplit(IReadOnlyList<LiveModelSample> half)
    {
        if (half.Count == 0) return false;
        var buckets = BuildReliabilityBuckets(half);
        var calOk = buckets
            .Where(b => b.Count >= MinBucketCountForErrorCheck)
            .All(b => b.AbsError <= MaxAllowedBucketCalibrationError);
        var (mBrier, bBrier) = ComputeBrierPair(half);
        return calOk && mBrier <= bBrier + 1e-9;
    }

    private static (double ModelBrier, double BaselineBrier) ComputeBrierPair(IReadOnlyList<LiveModelSample> samples)
    {
        if (samples.Count == 0)
        {
            return (0.0, 0.0);
        }

        var sumModel = 0.0;
        var sumBase = 0.0;
        foreach (var s in samples)
        {
            var y = s.OutcomeOccurred == true ? 1.0 : 0.0;
            sumModel += Math.Pow(s.ModelProbability - y, 2);
            var baseP = s.BookImpliedProbability ?? s.NaiveBaselineProbability ?? 0.5;
            sumBase += Math.Pow(baseP - y, 2);
        }

        return (sumModel / samples.Count, sumBase / samples.Count);
    }

    internal static IReadOnlyList<CalibrationBucketPoint> BuildReliabilityBuckets(IReadOnlyList<LiveModelSample> samples)
    {
        var bounds = new (double Lo, double Hi, string Label)[]
        {
            (0.50, 0.60, "50–60%"),
            (0.60, 0.70, "60–70%"),
            (0.70, 0.80, "70–80%"),
            (0.80, 0.90, "80–90%"),
            (0.90, 1.01, "90–100%")
        };

        var result = new List<CalibrationBucketPoint>(bounds.Length);
        foreach (var (lo, hi, label) in bounds)
        {
            var inBucket = samples
                .Where(s => s.ModelProbability >= lo && s.ModelProbability < hi)
                .ToList();

            if (inBucket.Count == 0)
            {
                result.Add(new CalibrationBucketPoint(label, Math.Min(0.95, (lo + Math.Min(hi, 1.0)) / 2.0), 0, 0, 0, 0));
                continue;
            }

            var meanP = inBucket.Average(s => s.ModelProbability);
            var hit = inBucket.Average(s => s.OutcomeOccurred == true ? 1.0 : 0.0);
            result.Add(new CalibrationBucketPoint(
                label,
                Math.Min(0.95, (lo + Math.Min(hi, 1.0)) / 2.0),
                inBucket.Count,
                Math.Round(meanP, 4),
                Math.Round(hit, 4),
                Math.Round(Math.Abs(meanP - hit), 4)));
        }

        return result;
    }

    public static string FormatMarketLabel(LiveMarket market) =>
        market switch
        {
            LiveMarket.OverLine => "Over Goals",
            LiveMarket.UnderLine => "Under Goals",
            LiveMarket.BttsYes => "BTTS Yes",
            LiveMarket.BttsNo => "No BTTS",
            LiveMarket.HomeWin => "Home Win",
            LiveMarket.Draw => "Draw",
            LiveMarket.AwayWin => "Away Win",
            LiveMarket.Dc1X => "Double Chance 1X",
            LiveMarket.DcX2 => "Double Chance X2",
            LiveMarket.Dc12 => "Double Chance 12",
            _ => market.ToString()
        };
}
