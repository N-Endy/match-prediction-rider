using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Infrastructure.Services;

public class ThresholdTuningService : IThresholdTuningService
{
    private const int EvaluationWindowDays = 60;
    private const double RecencyHalfLifeDays = 21.0;
    private const int MinimumTrainingSampleCount = 25;
    private const int MinimumValidationSampleCount = 15;
    private const int MinimumPublishedSampleCount = 20;
    private const int MinimumValidationPublishedSampleCount = 8;
    private const double MinimumPublishedPerWeek = 1.5;
    private const double MinimumValidationImprovement = 0.0025;
    private const double ThresholdStep = 0.01;
    private const double MinimumThreshold = 0.50;
    private const double MaximumThreshold = 0.90;
    private const double DrawMinimumThreshold = 0.30;
    private const double DrawMaximumThreshold = 0.60;
    private const double BankerMinimumThreshold = 0.65;
    private const int MinimumLeagueSegmentSampleCount = 30;
    private const double MaxLeagueThresholdAdjustment = 0.03;
    private const int MinimumEconomicGuardrailSamples = 15;
    private const double MaxAllowedRoiDegradation = 0.03;
    private const double MaxAllowedClvDegradation = 0.015;
    private static readonly PredictionMarket[] ActiveThresholdMarkets =
    [
        PredictionMarket.BothTeamsScore,
        PredictionMarket.Over25Goals,
        PredictionMarket.Under25Goals,
        PredictionMarket.HomeWin,
        PredictionMarket.AwayWin,
        PredictionMarket.Draw,
        PredictionMarket.Over15Goals,
        PredictionMarket.DoubleChance,
        PredictionMarket.Over05HalfTime
    ];

    private readonly ApplicationDbContext _dbContext;
    private readonly PredictionSettings _settings;
    private List<ThresholdProfile>? _profiles;
    private Dictionary<(PredictionMarket Market, string League), double>? _leagueThresholdAdjustments;
    private Dictionary<(PredictionMarket Market, string League), double>? _coldPocketBoosts;

    public ThresholdTuningService(ApplicationDbContext dbContext, IOptions<PredictionSettings> options)
    {
        _dbContext = dbContext;
        _settings = options.Value;
    }

    // Loaded lazily so resolving the scoped service does not hit the database
    // on requests that never consult thresholds.
    private List<ThresholdProfile> Profiles => _profiles ??= _dbContext.ThresholdProfiles
        .AsNoTracking()
        .Where(profile => ActiveThresholdMarkets.Contains(profile.Market))
        .ToList();

    private Dictionary<(PredictionMarket Market, string League), double> LeagueThresholdAdjustments =>
        _leagueThresholdAdjustments ??= _dbContext.LeagueThresholdProfiles
            .AsNoTracking()
            .ToList()
            .GroupBy(profile => (profile.Market, NormalizeLeagueKey(profile.League)))
            .ToDictionary(group => group.Key, group => group.First().ThresholdAdjustment);

    private Dictionary<(PredictionMarket Market, string League), double> ColdPocketBoosts =>
        _coldPocketBoosts ??= _dbContext.ColdPocketSuppressionProfiles
            .AsNoTracking()
            .Where(profile => profile.IsSuppressed && profile.ThresholdBoost > 0)
            .ToList()
            .GroupBy(profile => (profile.Market, NormalizeLeagueKey(profile.League)))
            .ToDictionary(group => group.Key, group => group.Max(item => item.ThresholdBoost));

    public double GetThreshold(PredictionMarket market, double fallbackThreshold, string? league = null)
    {
        return GetThresholdDecision(market, fallbackThreshold, league).Threshold;
    }

    public ThresholdDecision GetThresholdDecision(PredictionMarket market, double fallbackThreshold, string? league = null)
    {
        var profile = Profiles.FirstOrDefault(p => p.Market == market);
        ThresholdDecision decision;
        if (profile == null || !profile.IsPromoted)
        {
            decision = new ThresholdDecision
            {
                Threshold = fallbackThreshold,
                ThresholdSource = "Configured"
            };
        }
        else
        {
            decision = new ThresholdDecision
            {
                Threshold = profile.Threshold,
                ThresholdSource = "Tuned"
            };
        }

        if (!string.IsNullOrWhiteSpace(league) &&
            LeagueThresholdAdjustments.TryGetValue((market, NormalizeLeagueKey(league)), out var adjustment))
        {
            decision = new ThresholdDecision
            {
                Threshold = Math.Clamp(
                    decision.Threshold + adjustment,
                    GetLeagueThresholdFloor(fallbackThreshold),
                    GetMaximumThreshold(market)),
                ThresholdSource = decision.ThresholdSource == "Tuned" ? "Tuned+League" : "Configured+League"
            };
        }

        if (!string.IsNullOrWhiteSpace(league) &&
            ColdPocketBoosts.TryGetValue((market, NormalizeLeagueKey(league)), out var coldPocketBoost) &&
            coldPocketBoost > 0)
        {
            decision = new ThresholdDecision
            {
                Threshold = Math.Clamp(
                    decision.Threshold + coldPocketBoost,
                    GetLeagueThresholdFloor(fallbackThreshold),
                    GetMaximumThreshold(market)),
                ThresholdSource = $"{decision.ThresholdSource}+ColdPocket"
            };
        }

        return decision;
    }

    public async Task RebuildProfilesAsync()
    {
        var previousProfiles = Profiles.ToDictionary(profile => profile.Market);
        var cutoff = DateTime.UtcNow.AddDays(-EvaluationWindowDays);
        var forecasts = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(forecast =>
                forecast.IsSettled &&
                forecast.OutcomeOccurred != null &&
                (forecast.SettledAt ?? forecast.CreatedAt) >= cutoff)
            .ToListAsync();
        var pointInTimeForecasts = PointInTimeBacktestingSelector.SelectForecasts(forecasts)
            .Where(forecast => ActiveThresholdMarkets.Contains(forecast.Market))
            .ToList();

        var oddsLookup = await LoadForecastOddsLookupAsync(pointInTimeForecasts);

        var rebuiltProfiles = new List<ThresholdProfile>();

        var markets = ActiveThresholdMarkets
            .Select(market => (Market: market, FallbackThreshold: ResolveFallbackThreshold(market)))
            .ToArray();

        foreach (var (market, fallbackThreshold) in markets)
        {
            var marketForecasts = pointInTimeForecasts
                .Where(forecast => forecast.Market == market)
                .OrderBy(forecast => forecast.SettledAt ?? forecast.CreatedAt)
                .ToList();

            if (marketForecasts.Count < MinimumTrainingSampleCount + MinimumValidationSampleCount)
            {
                continue;
            }

            var splitIndex = Math.Clamp(
                (int)Math.Round(marketForecasts.Count * 0.7),
                MinimumTrainingSampleCount,
                marketForecasts.Count - MinimumValidationSampleCount);

            if (splitIndex <= 0 || splitIndex >= marketForecasts.Count)
            {
                continue;
            }

            var trainingForecasts = marketForecasts.Take(splitIndex).ToList();
            var validationForecasts = marketForecasts.Skip(splitIndex).ToList();
            var trainingWindowDays = CalculateWindowDays(trainingForecasts);
            var validationWindowDays = CalculateWindowDays(validationForecasts);

            var trainingCandidates = BuildCandidates(market, trainingForecasts, trainingWindowDays).ToList();
            if (trainingCandidates.Count == 0)
            {
                continue;
            }

            var trainingSelected = trainingCandidates
                .Where(candidate =>
                    candidate.SampleCount >= MinimumPublishedSampleCount &&
                    candidate.PublishedPerWeek >= MinimumPublishedPerWeek)
                .OrderByDescending(candidate => candidate.ObjectiveScore)
                .ThenBy(candidate => candidate.BrierScore)
                .ThenByDescending(candidate => candidate.SampleCount)
                .FirstOrDefault();

            trainingSelected ??= trainingCandidates
                .Where(candidate => candidate.SampleCount > 0)
                .OrderBy(candidate => Math.Abs(candidate.Threshold - fallbackThreshold))
                .ThenByDescending(candidate => candidate.SampleCount)
                .First();

            var validationSelected = EvaluateThreshold(validationForecasts, trainingSelected.Threshold, validationWindowDays);
            var baselineValidation = EvaluateThreshold(validationForecasts, fallbackThreshold, validationWindowDays);
            var improvement = CalculateImprovement(validationSelected, baselineValidation);
            var isPromoted =
                validationSelected != null &&
                validationSelected.SampleCount >= Math.Min(MinimumValidationPublishedSampleCount, validationForecasts.Count) &&
                validationSelected.PublishedPerWeek >= Math.Min(MinimumPublishedPerWeek, validationWindowDays / 7.0) &&
                Math.Abs(trainingSelected.Threshold - fallbackThreshold) > 0.0001 &&
                IsSignificantThresholdPromotion(validationForecasts, fallbackThreshold, trainingSelected.Threshold) &&
                PassesEconomicNonDegradationGuardrail(validationForecasts, fallbackThreshold, trainingSelected.Threshold, oddsLookup);

            var activeValidation = isPromoted ? validationSelected : baselineValidation;

            rebuiltProfiles.Add(new ThresholdProfile
            {
                Market = market,
                BaselineThreshold = fallbackThreshold,
                Threshold = trainingSelected.Threshold,
                SampleCount = activeValidation?.SampleCount ?? 0,
                HitRate = activeValidation?.HitRate ?? 0.0,
                PublishedPerWeek = activeValidation?.PublishedPerWeek ?? 0.0,
                AverageCalibratedProbability = activeValidation?.AverageCalibratedProbability ?? 0.0,
                ObservedFrequency = activeValidation?.ObservedFrequency ?? 0.0,
                BrierScore = activeValidation?.BrierScore ?? 0.0,
                TrainingSampleCount = trainingForecasts.Count,
                ValidationSampleCount = validationForecasts.Count,
                BaselineHitRate = baselineValidation?.HitRate ?? 0.0,
                BaselineBrierScore = baselineValidation?.BrierScore ?? 0.0,
                Improvement = improvement,
                IsPromoted = isPromoted,
                LastUpdated = DateTime.UtcNow
            });
        }

        var promotionHistory = BuildPromotionHistory(previousProfiles, rebuiltProfiles);
        var leagueProfiles = BuildLeagueThresholdProfiles(pointInTimeForecasts, rebuiltProfiles);

        try
        {
            await _dbContext.ThresholdProfiles.ExecuteDeleteAsync();
        }
        catch (InvalidOperationException)
        {
            var existingProfiles = await _dbContext.ThresholdProfiles.ToListAsync();
            _dbContext.ThresholdProfiles.RemoveRange(existingProfiles);
        }

        try
        {
            await _dbContext.LeagueThresholdProfiles.ExecuteDeleteAsync();
        }
        catch (InvalidOperationException)
        {
            var existingLeagueProfiles = await _dbContext.LeagueThresholdProfiles.ToListAsync();
            _dbContext.LeagueThresholdProfiles.RemoveRange(existingLeagueProfiles);
        }

        await _dbContext.ThresholdProfiles.AddRangeAsync(rebuiltProfiles);
        if (leagueProfiles.Count > 0)
        {
            await _dbContext.LeagueThresholdProfiles.AddRangeAsync(leagueProfiles);
        }
        if (promotionHistory.Count > 0)
        {
            await _dbContext.PromotionHistories.AddRangeAsync(promotionHistory);
        }
        await _dbContext.SaveChangesAsync();

        _profiles = rebuiltProfiles;
        _leagueThresholdAdjustments = leagueProfiles.ToDictionary(
            profile => (profile.Market, profile.League),
            profile => profile.ThresholdAdjustment);
        _coldPocketBoosts = null;
    }

    private List<LeagueThresholdProfile> BuildLeagueThresholdProfiles(
        IReadOnlyCollection<ForecastObservation> forecasts,
        IReadOnlyCollection<ThresholdProfile> profiles)
    {
        var leagueProfiles = new List<LeagueThresholdProfile>();
        var nowUtc = DateTime.UtcNow;
        foreach (var group in forecasts
                     .Where(forecast => !string.IsNullOrWhiteSpace(forecast.League))
                     .GroupBy(forecast => (forecast.Market, League: NormalizeLeagueKey(forecast.League))))
        {
            if (group.Count() < MinimumLeagueSegmentSampleCount)
            {
                continue;
            }

            var globalThreshold = profiles.FirstOrDefault(profile => profile.Market == group.Key.Market && profile.IsPromoted)?.Threshold
                ?? ResolveFallbackThreshold(group.Key.Market);
            var published = group
                .Where(forecast => forecast.CalibratedProbability >= globalThreshold)
                .ToList();
            if (published.Count < 10)
            {
                continue;
            }

            var weightedHitRate = 0.0;
            var weightedProbability = 0.0;
            var totalWeight = 0.0;
            foreach (var forecast in published)
            {
                var weight = CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt);
                weightedHitRate += (forecast.OutcomeOccurred == true ? 1.0 : 0.0) * weight;
                weightedProbability += forecast.CalibratedProbability * weight;
                totalWeight += weight;
            }

            if (totalWeight <= 0)
            {
                continue;
            }

            var hitRate = weightedHitRate / totalWeight;
            var averageProbability = weightedProbability / totalWeight;
            var adjustment = Math.Clamp((averageProbability - hitRate) * 0.15, -MaxLeagueThresholdAdjustment, MaxLeagueThresholdAdjustment);
            if (Math.Abs(adjustment) >= 0.005)
            {
                leagueProfiles.Add(new LeagueThresholdProfile
                {
                    Market = group.Key.Market,
                    League = group.Key.League,
                    ThresholdAdjustment = adjustment,
                    SampleCount = published.Count,
                    HitRate = hitRate,
                    AverageCalibratedProbability = averageProbability,
                    LastUpdated = nowUtc
                });
            }
        }

        return leagueProfiles;
    }

    private static string NormalizeLeagueKey(string league) => league.Trim().ToLowerInvariant();

    private static bool IsSignificantThresholdPromotion(
        IReadOnlyList<ForecastObservation> validationForecasts,
        double fallbackThreshold,
        double candidateThreshold)
    {
        if (validationForecasts.Count < MinimumValidationSampleCount)
        {
            return false;
        }

        var baselineSamples = validationForecasts
            .Where(forecast => forecast.CalibratedProbability >= fallbackThreshold)
            .Select(forecast => (
                Predicted: forecast.CalibratedProbability,
                Outcome: forecast.OutcomeOccurred == true,
                Weight: CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt)))
            .ToList();
        var candidateSamples = validationForecasts
            .Where(forecast => forecast.CalibratedProbability >= candidateThreshold)
            .Select(forecast => (
                Predicted: forecast.CalibratedProbability,
                Outcome: forecast.OutcomeOccurred == true,
                Weight: CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt)))
            .ToList();

        if (candidateSamples.Count < MinimumValidationPublishedSampleCount)
        {
            return false;
        }

        var baselineBrier = PromotionStatistics.WeightedBrier(baselineSamples);
        var candidateBrier = PromotionStatistics.WeightedBrier(candidateSamples);
        if (baselineBrier - candidateBrier <= MinimumValidationImprovement || candidateBrier >= baselineBrier)
        {
            return false;
        }

        const int bootstrapIterations = 200;
        var random = new Random(validationForecasts.Count * 43 + (int)(baselineBrier * 10_000));
        var bootstrapImprovements = new List<double>(bootstrapIterations);
        var validationWindowDays = CalculateWindowDays(validationForecasts);
        for (var iteration = 0; iteration < bootstrapIterations; iteration++)
        {
            var resampled = new List<ForecastObservation>(validationForecasts.Count);
            for (var index = 0; index < validationForecasts.Count; index++)
            {
                resampled.Add(validationForecasts[random.Next(validationForecasts.Count)]);
            }

            var resampledBaseline = EvaluateThreshold(resampled, fallbackThreshold, validationWindowDays);
            var resampledCandidate = EvaluateThreshold(resampled, candidateThreshold, validationWindowDays);
            bootstrapImprovements.Add(CalculateImprovement(resampledCandidate, resampledBaseline));
        }

        bootstrapImprovements.Sort();
        var lowerBoundIndex = (int)Math.Floor(bootstrapIterations * 0.05);
        return bootstrapImprovements[lowerBoundIndex] > MinimumValidationImprovement;
    }

    private async Task<Dictionary<string, ForecastOddsPair>> LoadForecastOddsLookupAsync(
        IReadOnlyCollection<ForecastObservation> forecasts)
    {
        var runIds = forecasts
            .Select(forecast => forecast.PredictionRunId)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        if (runIds.Count == 0)
        {
            return new Dictionary<string, ForecastOddsPair>(StringComparer.OrdinalIgnoreCase);
        }

        var rows = await (from snapshot in _dbContext.PredictionOddsSnapshots.AsNoTracking()
                          where runIds.Contains(snapshot.PredictionRunId) &&
                                snapshot.DecimalOdds > 1.0 &&
                                (snapshot.SnapshotKind == PredictionOddsSnapshotKind.Publish ||
                                 snapshot.SnapshotKind == PredictionOddsSnapshotKind.Close)
                          join prediction in _dbContext.Predictions.AsNoTracking()
                              on snapshot.PredictionId equals prediction.Id
                          select new
                          {
                              prediction.PredictionRunId,
                              prediction.FixtureKey,
                              prediction.PredictionCategory,
                              prediction.PredictedOutcome,
                              snapshot.SnapshotKind,
                              snapshot.DecimalOdds,
                              snapshot.CapturedAtUtc
                          })
            .ToListAsync();

        var lookup = new Dictionary<string, ForecastOddsPair>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in rows.GroupBy(row =>
                     BuildForecastOddsKey(row.PredictionRunId, row.FixtureKey, row.PredictionCategory, row.PredictedOutcome),
                     StringComparer.OrdinalIgnoreCase))
        {
            var publishOdds = group
                .Where(row => row.SnapshotKind == PredictionOddsSnapshotKind.Publish)
                .OrderBy(row => row.CapturedAtUtc)
                .Select(row => (double?)row.DecimalOdds)
                .FirstOrDefault();

            var closeOdds = group
                .Where(row => row.SnapshotKind == PredictionOddsSnapshotKind.Close)
                .OrderByDescending(row => row.CapturedAtUtc)
                .Select(row => (double?)row.DecimalOdds)
                .FirstOrDefault();

            if (publishOdds is > 1.0)
            {
                lookup[group.Key] = new ForecastOddsPair(publishOdds.Value, closeOdds is > 1.0 ? closeOdds : null);
            }
        }

        return lookup;
    }

    internal static bool PassesEconomicNonDegradationGuardrail(
        IReadOnlyList<ForecastObservation> validationForecasts,
        double fallbackThreshold,
        double candidateThreshold,
        IReadOnlyDictionary<string, ForecastOddsPair> oddsLookup)
    {
        if (oddsLookup.Count == 0)
        {
            return true;
        }

        var baselineMetrics = EvaluateEconomicMetrics(validationForecasts, fallbackThreshold, oddsLookup);
        var candidateMetrics = EvaluateEconomicMetrics(validationForecasts, candidateThreshold, oddsLookup);

        if (baselineMetrics.RoiSampleCount >= MinimumEconomicGuardrailSamples &&
            candidateMetrics.RoiSampleCount >= MinimumEconomicGuardrailSamples &&
            candidateMetrics.FlatStakeRoi < baselineMetrics.FlatStakeRoi - MaxAllowedRoiDegradation)
        {
            return false;
        }

        if (baselineMetrics.ClvSampleCount >= MinimumEconomicGuardrailSamples &&
            candidateMetrics.ClvSampleCount >= MinimumEconomicGuardrailSamples &&
            candidateMetrics.AverageClv < baselineMetrics.AverageClv - MaxAllowedClvDegradation)
        {
            return false;
        }

        return true;
    }

    private static (int RoiSampleCount, double FlatStakeRoi, int ClvSampleCount, double AverageClv) EvaluateEconomicMetrics(
        IReadOnlyList<ForecastObservation> forecasts,
        double threshold,
        IReadOnlyDictionary<string, ForecastOddsPair> oddsLookup)
    {
        var roiCount = 0;
        var roiSum = 0.0;
        var clvCount = 0;
        var clvSum = 0.0;

        foreach (var forecast in forecasts)
        {
            if (forecast.CalibratedProbability < threshold || forecast.PredictionRunId == Guid.Empty)
            {
                continue;
            }

            var key = BuildForecastOddsKey(
                forecast.PredictionRunId,
                forecast.FixtureKey,
                forecast.Market.ToCategory(),
                forecast.PredictedOutcome);

            if (!oddsLookup.TryGetValue(key, out var odds) || odds.PublishDecimalOdds <= 1.0)
            {
                continue;
            }

            roiCount++;
            roiSum += forecast.OutcomeOccurred == true ? odds.PublishDecimalOdds - 1.0 : -1.0;

            if (odds.CloseDecimalOdds is > 1.0)
            {
                clvCount++;
                clvSum += (odds.PublishDecimalOdds / odds.CloseDecimalOdds.Value) - 1.0;
            }
        }

        return (
            RoiSampleCount: roiCount,
            FlatStakeRoi: roiCount > 0 ? roiSum / roiCount : 0.0,
            ClvSampleCount: clvCount,
            AverageClv: clvCount > 0 ? clvSum / clvCount : 0.0);
    }

    internal static string BuildForecastOddsKey(
        Guid predictionRunId,
        string fixtureKey,
        string predictionCategory,
        string predictedOutcome)
    {
        return $"{predictionRunId:N}|{fixtureKey.Trim()}|{predictionCategory.Trim()}|{predictedOutcome.Trim()}";
    }

    internal sealed record ForecastOddsPair(double PublishDecimalOdds, double? CloseDecimalOdds);

    private static IEnumerable<ThresholdCandidate> BuildCandidates(
        PredictionMarket market,
        IReadOnlyCollection<ForecastObservation> marketForecasts,
        double totalWindowDays)
    {
        var minimumThreshold = GetMinimumThreshold(market);
        var maximumThreshold = GetMaximumThreshold(market);
        for (var threshold = minimumThreshold; threshold <= maximumThreshold + 0.000001; threshold += ThresholdStep)
        {
            var roundedThreshold = Math.Round(threshold, 2);
            var candidate = EvaluateThreshold(marketForecasts, roundedThreshold, totalWindowDays);
            if (candidate != null)
            {
                yield return candidate;
            }
        }
    }

    private static double GetMinimumThreshold(PredictionMarket market) => market switch
    {
        PredictionMarket.Draw => DrawMinimumThreshold,
        PredictionMarket.Over15Goals or PredictionMarket.DoubleChance or PredictionMarket.Over05HalfTime => BankerMinimumThreshold,
        _ => MinimumThreshold
    };

    private static double GetMaximumThreshold(PredictionMarket market) =>
        market == PredictionMarket.Draw ? DrawMaximumThreshold : MaximumThreshold;

    private static double GetLeagueThresholdFloor(double fallbackThreshold) =>
        Math.Min(MinimumThreshold, fallbackThreshold);

    private static ThresholdCandidate? EvaluateThreshold(
        IReadOnlyCollection<ForecastObservation> forecasts,
        double threshold,
        double totalWindowDays)
    {
        var published = forecasts
            .Where(forecast => forecast.CalibratedProbability >= threshold)
            .ToList();

        if (published.Count == 0)
        {
            return null;
        }

        var weightedCount = published.Sum(forecast => CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt));
        var weightedHits = published.Sum(forecast => (forecast.OutcomeOccurred == true ? 1.0 : 0.0) * CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt));
        var weightedProbability = published.Sum(forecast => forecast.CalibratedProbability * CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt));
        var weightedBrier = published.Sum(forecast =>
            Math.Pow(forecast.CalibratedProbability - (forecast.OutcomeOccurred == true ? 1.0 : 0.0), 2) *
            CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt));
        var weightedLogLoss = published.Sum(forecast =>
            BinaryLogLoss(forecast.CalibratedProbability, forecast.OutcomeOccurred == true) *
            CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt));

        var totalWeeks = Math.Max(totalWindowDays / 7.0, 1.0);
        var hitRate = weightedCount > 0 ? weightedHits / weightedCount : 0.0;
        var averageProbability = weightedCount > 0 ? weightedProbability / weightedCount : 0.0;
        var brierScore = weightedCount > 0 ? weightedBrier / weightedCount : 0.0;
        var logLoss = weightedCount > 0 ? weightedLogLoss / weightedCount : 0.0;
        var publishedPerWeek = weightedCount / totalWeeks;

        // Proper-scoring objective: minimize log-loss on the published slate. Volume is
        // enforced as a hard constraint (MinimumPublishedSampleCount/MinimumPublishedPerWeek)
        // rather than optimizing hit rate, which previously just pushed thresholds toward
        // the few near-certain picks.
        var objectiveScore = -logLoss;

        return new ThresholdCandidate
        {
            Threshold = threshold,
            SampleCount = published.Count,
            WeightedSampleCount = weightedCount,
            HitRate = hitRate,
            PublishedPerWeek = publishedPerWeek,
            AverageCalibratedProbability = averageProbability,
            ObservedFrequency = hitRate,
            BrierScore = brierScore,
            LogLoss = logLoss,
            ObjectiveScore = objectiveScore
        };
    }

    private static double CalculateImprovement(ThresholdCandidate? candidate, ThresholdCandidate? baseline)
    {
        if (candidate == null)
        {
            return double.NegativeInfinity;
        }

        if (baseline == null)
        {
            return candidate.ObjectiveScore;
        }

        return candidate.ObjectiveScore - baseline.ObjectiveScore;
    }

    private static double CalculateWindowDays(IReadOnlyList<ForecastObservation> forecasts)
    {
        if (forecasts.Count <= 1)
        {
            return 7.0;
        }

        var minDate = forecasts.Min(forecast => forecast.SettledAt ?? forecast.CreatedAt);
        var maxDate = forecasts.Max(forecast => forecast.SettledAt ?? forecast.CreatedAt);
        return Math.Max((maxDate - minDate).TotalDays + 1.0, 7.0);
    }

    private List<PromotionHistory> BuildPromotionHistory(
        IReadOnlyDictionary<PredictionMarket, ThresholdProfile> previousProfiles,
        IReadOnlyCollection<ThresholdProfile> rebuiltProfiles)
    {
        var history = new List<PromotionHistory>();
        var rebuiltLookup = rebuiltProfiles.ToDictionary(profile => profile.Market);

        var markets = ActiveThresholdMarkets
            .Select(market => (Market: market, FallbackThreshold: ResolveFallbackThreshold(market)))
            .ToArray();

        foreach (var (market, fallbackThreshold) in markets)
        {
            var previousProfile = previousProfiles.TryGetValue(market, out var existingProfile)
                ? existingProfile
                : null;
            var nextProfile = rebuiltLookup.TryGetValue(market, out var rebuiltProfile)
                ? rebuiltProfile
                : null;

            var previousSource = previousProfile?.IsPromoted == true ? "Tuned" : "Configured";
            var nextSource = nextProfile?.IsPromoted == true ? "Tuned" : "Configured";
            var previousThreshold = previousProfile?.IsPromoted == true
                ? previousProfile.Threshold
                : fallbackThreshold;
            var nextThreshold = nextProfile?.IsPromoted == true
                ? nextProfile.Threshold
                : fallbackThreshold;

            if (string.Equals(previousSource, nextSource, StringComparison.Ordinal) &&
                Math.Abs(previousThreshold - nextThreshold) < 0.0001)
            {
                continue;
            }

            history.Add(new PromotionHistory
            {
                Market = market,
                ChangeType = "Threshold",
                PreviousValue = previousSource,
                NewValue = nextSource,
                PreviousNumericValue = previousThreshold,
                NewNumericValue = nextThreshold,
                BaselineScore = nextProfile?.BaselineBrierScore,
                CandidateScore = nextProfile?.BrierScore,
                Improvement = nextProfile?.Improvement,
                EffectiveAt = DateTime.UtcNow
            });
        }

        return history;
    }

    private double ResolveFallbackThreshold(PredictionMarket market)
    {
        return _settings.ResolveFallbackThreshold(market);
    }

    private sealed class ThresholdCandidate
    {
        public double Threshold { get; init; }
        public int SampleCount { get; init; }
        public double WeightedSampleCount { get; init; }
        public double HitRate { get; init; }
        public double PublishedPerWeek { get; init; }
        public double AverageCalibratedProbability { get; init; }
        public double ObservedFrequency { get; init; }
        public double BrierScore { get; init; }
        public double LogLoss { get; init; }
        public double ObjectiveScore { get; init; }
    }

    private static double CalculateRecencyWeight(DateTime timestampUtc)
    {
        return RecencyWeighting.CalculateWeight(timestampUtc, RecencyHalfLifeDays);
    }

    private static double BinaryLogLoss(double probability, bool outcome)
    {
        var clamped = Math.Clamp(probability, 1e-6, 1.0 - 1e-6);
        return outcome ? -Math.Log(clamped) : -Math.Log(1.0 - clamped);
    }
}
