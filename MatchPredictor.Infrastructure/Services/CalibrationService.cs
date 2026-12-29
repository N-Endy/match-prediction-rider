using System.Text.Json;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Statistics;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;

namespace MatchPredictor.Infrastructure.Services;

public class CalibrationService : ICalibrationService
{
    private const double BucketSize = 0.05;
    private const int MinimumBetaSampleCount = 40;
    private const int MinimumLeagueSegmentSampleCount = 80;
    private const int MinimumLeagueTrainingSampleCount = 55;
    private const int MinimumLeagueHoldoutSampleCount = 25;
    private const double LeagueShrinkagePriorWeight = 100.0;
    private const double MinimumLeagueHoldoutBrierImprovement = 0.0005;
    private const int RebuildWindowDays = 120;
    private const double RecencyHalfLifeDays = 30.0;
    private const double MaxLeagueLogitAdjustment = 0.20;
    internal const double MinimumBetaBrierImprovement = 0.0002;
    internal const double MinimumIsotonicBrierImprovement = 0.0003;
    private const double IncumbentRetentionAlpha = 0.10;
    private const double SmallSampleFallbackBrierImprovement = 0.0025;
    private const double MinValidInputProbability = 0.001;
    private const double MaxValidInputProbability = 0.999;
    private static readonly PredictionMarket[] ActiveCalibrationMarkets =
    [
        PredictionMarket.BothTeamsScore,
        PredictionMarket.Over25Goals,
        PredictionMarket.Under25Goals,
        PredictionMarket.HomeWin,
        PredictionMarket.AwayWin,
        PredictionMarket.Draw,
        PredictionMarket.Over15Goals,
        PredictionMarket.Over05HalfTime
    ];
    private readonly ApplicationDbContext _dbContext;
    private List<MarketCalibrationProfile>? _profiles;
    private List<BetaCalibrationProfile>? _betaProfiles;
    private List<IsotonicCalibrationProfile>? _isotonicProfiles;
    private Dictionary<(PredictionMarket Market, string League), double>? _leagueLogitAdjustments;

    public CalibrationService(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    // Loaded lazily so resolving the scoped service does not hit the database
    // on requests that never calibrate.
    private List<MarketCalibrationProfile> Profiles => _profiles ??= _dbContext.MarketCalibrationProfiles
        .AsNoTracking()
        .Where(profile => ActiveCalibrationMarkets.Contains(profile.Market))
        .ToList();

    private List<BetaCalibrationProfile> BetaProfiles => _betaProfiles ??= _dbContext.BetaCalibrationProfiles
        .AsNoTracking()
        .Where(profile => ActiveCalibrationMarkets.Contains(profile.Market))
        .ToList();

    private List<IsotonicCalibrationProfile> IsotonicProfiles => _isotonicProfiles ??= _dbContext.IsotonicCalibrationProfiles
        .AsNoTracking()
        .Where(profile => ActiveCalibrationMarkets.Contains(profile.Market))
        .ToList();

    private Dictionary<(PredictionMarket Market, string League), double> LeagueLogitAdjustments =>
        _leagueLogitAdjustments ??= _dbContext.LeagueCalibrationProfiles
            .AsNoTracking()
            .ToDictionary(profile => (profile.Market, profile.League), profile => profile.LogitAdjustment);

    public double Calibrate(PredictionMarket market, double rawProbability, string? league = null)
    {
        return CalibrateWithDecision(market, rawProbability, league).Probability;
    }

    public CalibrationDecision CalibrateWithDecision(PredictionMarket market, double rawProbability, string? league = null)
    {
        rawProbability = Math.Clamp(rawProbability, 0.0, 1.0);

        if (market == PredictionMarket.DoubleChance)
        {
            // Double Chance probabilities are algebraically derived from the normalized
            // 1X2 simplex in DataAnalyzerService.NormalizeSimplexProbabilities.
            return new CalibrationDecision
            {
                Probability = rawProbability,
                CalibratorUsed = "1X2-Derived"
            };
        }

        var isotonicProfile = IsotonicProfiles.FirstOrDefault(profile => profile.Market == market && profile.IsRecommended);
        CalibrationDecision decision;
        if (isotonicProfile != null)
        {
            var knots = DeserializeKnots(isotonicProfile.KnotsJson);
            decision = new CalibrationDecision
            {
                Probability = IsotonicRegression.Apply(rawProbability, knots),
                CalibratorUsed = "Isotonic"
            };
        }
        else
        {
            var betaProfile = BetaProfiles.FirstOrDefault(profile => profile.Market == market && profile.IsRecommended);
            if (betaProfile != null)
            {
                decision = new CalibrationDecision
                {
                    Probability = ApplyBetaCalibration(rawProbability, betaProfile.Alpha, betaProfile.Beta, betaProfile.Gamma),
                    CalibratorUsed = "Beta"
                };
            }
            else
            {
                decision = new CalibrationDecision
                {
                    Probability = CalibrateWithBucket(rawProbability, Profiles.Where(profile => profile.Market == market)),
                    CalibratorUsed = "Bucket"
                };
            }
        }

        if (!string.IsNullOrWhiteSpace(league) &&
            LeagueLogitAdjustments.TryGetValue((market, NormalizeLeagueKey(league)), out var logitAdjustment))
        {
            decision.Probability = ApplyLeagueLogitAdjustment(decision.Probability, logitAdjustment);
        }

        return decision;
    }

    public async Task RebuildProfilesAsync()
    {
        var previousCalibratorByMarket = IsotonicProfiles
            .Where(profile => profile.IsRecommended)
            .ToDictionary(profile => profile.Market, _ => "Isotonic");
        foreach (var profile in BetaProfiles.Where(profile => profile.IsRecommended))
        {
            if (!previousCalibratorByMarket.ContainsKey(profile.Market))
            {
                previousCalibratorByMarket[profile.Market] = "Beta";
            }
        }

        var settledForecasts = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(p =>
                p.IsSettled &&
                p.OutcomeOccurred != null &&
                (p.SettledAt ?? p.CreatedAt) >= DateTime.UtcNow.AddDays(-RebuildWindowDays))
            .ToListAsync();
        var canonicalForecasts = CanonicalizeCalibrationForecasts(settledForecasts);
        var pointInTimeForecasts = PointInTimeBacktestingSelector.SelectForecasts(canonicalForecasts)
            .Where(forecast => ActiveCalibrationMarkets.Contains(forecast.Market) && !IsZeroSignalArtifact(forecast))
            .ToList();

        var rebuiltProfiles = pointInTimeForecasts
            .GroupBy(x => new
            {
                x.Market,
                BucketStart = GetBucketStart(GetCalibrationInput(x))
            })
            .Select(group =>
            {
                var observationCount = group.Count();
                var successCount = group.Count(item => item.OutcomeOccurred == true);
                var weightedSuccesses = group.Sum(item => item.OutcomeOccurred == true ? CalculateRecencyWeight(item.SettledAt ?? item.CreatedAt) : 0.0);
                var weightedObservations = group.Sum(item => CalculateRecencyWeight(item.SettledAt ?? item.CreatedAt));
                var empiricalBucketProbability = (weightedSuccesses + 1.0) / (weightedObservations + 2.0);
                var weight = Math.Min(weightedObservations / 20.0, 1.0);
                var averageInputProbability = weightedObservations <= 0
                    ? group.Average(GetCalibrationInput)
                    : group.Sum(item => GetCalibrationInput(item) * CalculateRecencyWeight(item.SettledAt ?? item.CreatedAt)) / weightedObservations;

                return new MarketCalibrationProfile
                {
                    Market = group.Key.Market,
                    BucketStart = group.Key.BucketStart,
                    BucketEnd = Math.Min(group.Key.BucketStart + BucketSize, 1.0),
                    ObservationCount = observationCount,
                    SuccessCount = successCount,
                    ObservationWeight = weightedObservations,
                    SuccessWeight = weightedSuccesses,
                    CalibratedProbability = Math.Clamp(
                        averageInputProbability + (weight * (empiricalBucketProbability - averageInputProbability)),
                        0.0,
                        1.0),
                    LastUpdated = DateTime.UtcNow
                };
            })
            .ToList();

        var betaProfiles = BuildBetaCalibrationProfiles(pointInTimeForecasts, previousCalibratorByMarket);
        var isotonicProfiles = BuildIsotonicCalibrationProfiles(pointInTimeForecasts, betaProfiles, previousCalibratorByMarket);
        var promotionHistory = BuildPromotionHistory(previousCalibratorByMarket, betaProfiles, isotonicProfiles);

        try
        {
            await _dbContext.MarketCalibrationProfiles.ExecuteDeleteAsync();
        }
        catch (InvalidOperationException)
        {
            var existingProfiles = await _dbContext.MarketCalibrationProfiles.ToListAsync();
            _dbContext.MarketCalibrationProfiles.RemoveRange(existingProfiles);
        }

        await _dbContext.MarketCalibrationProfiles.AddRangeAsync(rebuiltProfiles);

        try
        {
            await _dbContext.BetaCalibrationProfiles.ExecuteDeleteAsync();
        }
        catch (InvalidOperationException)
        {
            var existingBetaProfiles = await _dbContext.BetaCalibrationProfiles.ToListAsync();
            _dbContext.BetaCalibrationProfiles.RemoveRange(existingBetaProfiles);
        }

        await _dbContext.BetaCalibrationProfiles.AddRangeAsync(betaProfiles);

        try
        {
            await _dbContext.IsotonicCalibrationProfiles.ExecuteDeleteAsync();
        }
        catch (InvalidOperationException)
        {
            var existingIsotonic = await _dbContext.IsotonicCalibrationProfiles.ToListAsync();
            _dbContext.IsotonicCalibrationProfiles.RemoveRange(existingIsotonic);
        }

        await _dbContext.IsotonicCalibrationProfiles.AddRangeAsync(isotonicProfiles);
        var existingLeague = await _dbContext.LeagueCalibrationProfiles.ToListAsync();
        _dbContext.LeagueCalibrationProfiles.RemoveRange(existingLeague);

        var leagueProfiles = BuildLeagueCalibrationProfiles(
            pointInTimeForecasts,
            rebuiltProfiles,
            betaProfiles,
            isotonicProfiles);
        await _dbContext.LeagueCalibrationProfiles.AddRangeAsync(leagueProfiles);

        if (promotionHistory.Count > 0)
        {
            await _dbContext.PromotionHistories.AddRangeAsync(promotionHistory);
        }

        await _dbContext.SaveChangesAsync();

        _profiles = rebuiltProfiles;
        _betaProfiles = betaProfiles;
        _isotonicProfiles = isotonicProfiles;
        _leagueLogitAdjustments = leagueProfiles.ToDictionary(p => (p.Market, p.League), p => p.LogitAdjustment);
    }

    private static List<LeagueCalibrationProfile> BuildLeagueCalibrationProfiles(
        IReadOnlyCollection<ForecastObservation> forecasts,
        IReadOnlyCollection<MarketCalibrationProfile> bucketProfiles,
        IReadOnlyCollection<BetaCalibrationProfile> betaProfiles,
        IReadOnlyCollection<IsotonicCalibrationProfile> isotonicProfiles)
    {
        var profiles = new List<LeagueCalibrationProfile>();
        var nowUtc = DateTime.UtcNow;

        var isotonicKnotsByMarket = isotonicProfiles
            .Where(p => p.IsRecommended)
            .ToDictionary(p => p.Market, p => DeserializeKnots(p.KnotsJson));
        var betaByMarket = betaProfiles
            .Where(p => p.IsRecommended)
            .ToDictionary(p => p.Market);
        var bucketsByMarket = bucketProfiles
            .GroupBy(p => p.Market)
            .ToDictionary(g => g.Key, g => g.ToList());

        double ApplyGlobalCalibrator(PredictionMarket market, double input)
        {
            if (isotonicKnotsByMarket.TryGetValue(market, out var knots) && knots.Count > 0)
            {
                return IsotonicRegression.Apply(input, knots);
            }

            if (betaByMarket.TryGetValue(market, out var beta))
            {
                return ApplyBetaCalibration(input, beta.Alpha, beta.Beta, beta.Gamma);
            }

            if (bucketsByMarket.TryGetValue(market, out var marketBuckets))
            {
                return CalibrateWithBucket(input, marketBuckets);
            }

            return input;
        }

        foreach (var group in forecasts
                     .Where(forecast => !string.IsNullOrWhiteSpace(forecast.League))
                     .GroupBy(forecast => (forecast.Market, League: NormalizeLeagueKey(forecast.League))))
        {
            var ordered = group
                .OrderBy(forecast => forecast.SettledAt ?? forecast.CreatedAt)
                .ToList();
            if (ordered.Count < MinimumLeagueSegmentSampleCount)
            {
                continue;
            }

            var splitIndex = Math.Clamp(
                (int)Math.Round(ordered.Count * 0.7),
                MinimumLeagueTrainingSampleCount,
                ordered.Count - MinimumLeagueHoldoutSampleCount);
            if (splitIndex < MinimumLeagueTrainingSampleCount ||
                ordered.Count - splitIndex < MinimumLeagueHoldoutSampleCount)
            {
                continue;
            }

            var training = ordered.Take(splitIndex).ToList();
            var holdout = ordered.Skip(splitIndex).ToList();

            var trainWeightedPredicted = 0.0;
            var trainWeightedOutcome = 0.0;
            var trainTotalWeight = 0.0;
            foreach (var forecast in training)
            {
                var weight = CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt);
                var globalCal = Math.Clamp(ApplyGlobalCalibrator(group.Key.Market, GetCalibrationInput(forecast)), 0.02, 0.98);
                trainWeightedPredicted += globalCal * weight;
                trainWeightedOutcome += (forecast.OutcomeOccurred == true ? 1.0 : 0.0) * weight;
                trainTotalWeight += weight;
            }

            if (trainTotalWeight <= 0)
            {
                continue;
            }

            var trainMeanPredicted = trainWeightedPredicted / trainTotalWeight;
            var trainEmpiricalRate = trainWeightedOutcome / trainTotalWeight;
            var rawTrainAdjustment = ToLogit(trainEmpiricalRate) - ToLogit(trainMeanPredicted);
            var trainShrinkage = trainTotalWeight / (trainTotalWeight + LeagueShrinkagePriorWeight);
            var candidateAdjustment = Math.Clamp(rawTrainAdjustment * trainShrinkage, -MaxLeagueLogitAdjustment, MaxLeagueLogitAdjustment);

            // Chronological holdout gate: only persist league logit overrides that genuinely
            // reduce out-of-sample Brier on top of the active global calibrator.
            var holdoutWeight = 0.0;
            var holdoutBaseSum = 0.0;
            var holdoutAdjSum = 0.0;
            foreach (var forecast in holdout)
            {
                var weight = CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt);
                var globalCal = Math.Clamp(ApplyGlobalCalibrator(group.Key.Market, GetCalibrationInput(forecast)), 0.02, 0.98);
                var adjusted = ApplyLeagueLogitAdjustment(globalCal, candidateAdjustment);
                var outcome = forecast.OutcomeOccurred == true;
                holdoutBaseSum += SquaredError(globalCal, outcome) * weight;
                holdoutAdjSum += SquaredError(adjusted, outcome) * weight;
                holdoutWeight += weight;
            }

            if (holdoutWeight <= 0)
            {
                continue;
            }

            var holdoutImprovement = (holdoutBaseSum - holdoutAdjSum) / holdoutWeight;
            if (holdoutImprovement < MinimumLeagueHoldoutBrierImprovement)
            {
                continue;
            }

            // Re-estimate the shrunk adjustment on the full window for deployment once holdout clears.
            var fullWeightedPredicted = 0.0;
            var fullWeightedOutcome = 0.0;
            var fullTotalWeight = 0.0;
            foreach (var forecast in ordered)
            {
                var weight = CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt);
                var globalCal = Math.Clamp(ApplyGlobalCalibrator(group.Key.Market, GetCalibrationInput(forecast)), 0.02, 0.98);
                fullWeightedPredicted += globalCal * weight;
                fullWeightedOutcome += (forecast.OutcomeOccurred == true ? 1.0 : 0.0) * weight;
                fullTotalWeight += weight;
            }

            if (fullTotalWeight <= 0)
            {
                continue;
            }

            var fullRawAdjustment = ToLogit(fullWeightedOutcome / fullTotalWeight) - ToLogit(fullWeightedPredicted / fullTotalWeight);
            var fullShrinkage = fullTotalWeight / (fullTotalWeight + LeagueShrinkagePriorWeight);
            var deployedAdjustment = Math.Clamp(fullRawAdjustment * fullShrinkage, -MaxLeagueLogitAdjustment, MaxLeagueLogitAdjustment);

            profiles.Add(new LeagueCalibrationProfile
            {
                Market = group.Key.Market,
                League = group.Key.League,
                LogitAdjustment = deployedAdjustment,
                SampleCount = ordered.Count,
                LastUpdated = nowUtc
            });
        }

        return profiles;
    }

    private static double ApplyLeagueLogitAdjustment(double probability, double logitAdjustment)
    {
        probability = Math.Clamp(probability, 0.02, 0.98);
        return Math.Clamp(1.0 / (1.0 + Math.Exp(-(ToLogit(probability) + logitAdjustment))), 0.0, 1.0);
    }

    private static double ToLogit(double probability)
    {
        probability = Math.Clamp(probability, 1e-6, 1.0 - 1e-6);
        return Math.Log(probability / (1.0 - probability));
    }

    private static string NormalizeLeagueKey(string league) => league.Trim().ToLowerInvariant();

    private static List<IsotonicCalibrationProfile> BuildIsotonicCalibrationProfiles(
        IReadOnlyCollection<ForecastObservation> settledForecasts,
        IReadOnlyCollection<BetaCalibrationProfile> betaProfiles,
        IReadOnlyDictionary<PredictionMarket, string> previousCalibratorByMarket)
    {
        return settledForecasts
            .GroupBy(forecast => forecast.Market)
            .Select(group => BuildIsotonicProfile(
                group.Key,
                group.OrderBy(forecast => forecast.SettledAt ?? forecast.CreatedAt).ToList(),
                betaProfiles,
                previousCalibratorByMarket.TryGetValue(group.Key, out var prev) && string.Equals(prev, "Isotonic", StringComparison.Ordinal)))
            .Where(profile => profile != null)
            .Cast<IsotonicCalibrationProfile>()
            .ToList();
    }

    private static IsotonicCalibrationProfile? BuildIsotonicProfile(
        PredictionMarket market,
        IReadOnlyList<ForecastObservation> forecasts,
        IReadOnlyCollection<BetaCalibrationProfile> betaProfiles,
        bool isIncumbent)
    {
        if (forecasts.Count < MinimumBetaSampleCount)
        {
            return null;
        }

        var splitIndex = Math.Clamp((int)Math.Round(forecasts.Count * 0.7), 20, forecasts.Count - 15);
        if (splitIndex <= 0 || splitIndex >= forecasts.Count)
        {
            return null;
        }

        var training = forecasts.Take(splitIndex)
            .Select(forecast => (
                RawProbability: GetCalibrationInput(forecast),
                Outcome: forecast.OutcomeOccurred == true,
                Weight: CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt)))
            .ToList();
        var validation = forecasts.Skip(splitIndex)
            .Select(forecast => (
                RawProbability: GetCalibrationInput(forecast),
                Outcome: forecast.OutcomeOccurred == true,
                Weight: CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt)))
            .ToList();

        if (training.Count < 20 || validation.Count < 15)
        {
            return null;
        }

        var trainingKnots = IsotonicRegression.FitRegularized(training);
        var trainingBucketProfiles = BuildTrainingBucketProfiles(training);
        var betaProfile = betaProfiles.FirstOrDefault(profile => profile.Market == market);
        // Fit Beta strictly on the 70% training split when evaluating out-of-sample against Isotonic
        // (betaProfile.Alpha/Beta/Gamma were re-fitted on 100% of forecasts for deployment).
        var validationBetaParameters = betaProfile is { IsRecommended: true }
            ? FitBetaCalibration(training)
            : ((double alpha, double beta, double gamma)?)null;
        var validationWeight = validation.Sum(item => item.Weight);
        var baselineLosses = new List<double>(validation.Count);
        var isotonicLosses = new List<double>(validation.Count);
        var validationWeights = new List<double>(validation.Count);
        var weightedBaselineSum = 0.0;
        var weightedIsotonicSum = 0.0;
        foreach (var item in validation)
        {
            var baseProb = validationBetaParameters is { } betaParams
                ? ApplyBetaCalibration(item.RawProbability, betaParams.alpha, betaParams.beta, betaParams.gamma)
                : CalibrateWithBucket(item.RawProbability, trainingBucketProfiles);
            var isoProb = IsotonicRegression.Apply(item.RawProbability, trainingKnots);
            var rawBaseLoss = SquaredError(baseProb, item.Outcome);
            var rawIsoLoss = SquaredError(isoProb, item.Outcome);
            baselineLosses.Add(rawBaseLoss);
            isotonicLosses.Add(rawIsoLoss);
            validationWeights.Add(item.Weight);
            weightedBaselineSum += rawBaseLoss * item.Weight;
            weightedIsotonicSum += rawIsoLoss * item.Weight;
        }

        var baselineBrier = validationWeight <= 0 ? 0.0 : weightedBaselineSum / validationWeight;
        var isotonicBrier = validationWeight <= 0 ? 0.0 : weightedIsotonicSum / validationWeight;
        var improvement = baselineBrier - isotonicBrier;
        var (shouldPromote, promotionPValue) = EvaluateCalibratorPromotion(
            baselineLosses,
            isotonicLosses,
            validationWeights,
            improvement,
            isotonicBrier,
            baselineBrier,
            MinimumIsotonicBrierImprovement,
            isIncumbent);
        var deployedKnots = IsotonicRegression.FitRegularized(forecasts
            .Select(forecast => (
                RawProbability: GetCalibrationInput(forecast),
                Outcome: forecast.OutcomeOccurred == true,
                Weight: CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt)))
            .ToList());

        return new IsotonicCalibrationProfile
        {
            Market = market,
            KnotsJson = SerializeKnots(deployedKnots),
            TrainingSampleCount = training.Count,
            ValidationSampleCount = validation.Count,
            BaselineBrierScore = baselineBrier,
            ValidationBrierScore = isotonicBrier,
            Improvement = improvement,
            PromotionPValue = promotionPValue,
            IsRecommended = shouldPromote,
            LastUpdated = DateTime.UtcNow
        };
    }

    private static string SerializeKnots(IReadOnlyList<IsotonicRegression.Knot> knots) =>
        JsonSerializer.Serialize(knots.Select(knot => new { input = knot.Input, output = knot.Output }));

    private static IReadOnlyList<IsotonicRegression.Knot> DeserializeKnots(string knotsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(knotsJson);
            return document.RootElement.EnumerateArray()
                .Select(element => new IsotonicRegression.Knot(
                    element.GetProperty("input").GetDouble(),
                    element.GetProperty("output").GetDouble()))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static List<BetaCalibrationProfile> BuildBetaCalibrationProfiles(
        IReadOnlyCollection<ForecastObservation> settledForecasts,
        IReadOnlyDictionary<PredictionMarket, string> previousCalibratorByMarket)
    {
        return settledForecasts
            .GroupBy(forecast => forecast.Market)
            .Select(group => BuildBetaProfile(
                group.Key,
                group.OrderBy(forecast => forecast.SettledAt ?? forecast.CreatedAt).ToList(),
                previousCalibratorByMarket.TryGetValue(group.Key, out var prev) && string.Equals(prev, "Beta", StringComparison.Ordinal)))
            .Where(profile => profile != null)
            .Cast<BetaCalibrationProfile>()
            .ToList();
    }

    private static List<PromotionHistory> BuildPromotionHistory(
        IReadOnlyDictionary<PredictionMarket, string> previousCalibratorByMarket,
        IReadOnlyCollection<BetaCalibrationProfile> betaProfiles,
        IReadOnlyCollection<IsotonicCalibrationProfile> isotonicProfiles)
    {
        var history = new List<PromotionHistory>();
        var nextCalibratorByMarket = isotonicProfiles
            .Where(profile => profile.IsRecommended)
            .ToDictionary(profile => profile.Market, _ => "Isotonic");
        foreach (var profile in betaProfiles.Where(profile => profile.IsRecommended))
        {
            nextCalibratorByMarket.TryAdd(profile.Market, "Beta");
        }
        foreach (var market in ActiveCalibrationMarkets)
        {
            nextCalibratorByMarket.TryAdd(market, "Bucket");
        }

        var markets = previousCalibratorByMarket.Keys
            .Union(nextCalibratorByMarket.Keys)
            .Where(market => ActiveCalibrationMarkets.Contains(market))
            .Distinct()
            .ToList();

        foreach (var market in markets)
        {
            var previous = previousCalibratorByMarket.TryGetValue(market, out var previousState)
                ? previousState
                : "Bucket";
            var next = nextCalibratorByMarket.TryGetValue(market, out var nextState)
                ? nextState
                : "Bucket";

            if (string.Equals(previous, next, StringComparison.Ordinal))
            {
                continue;
            }

            var profile = isotonicProfiles.FirstOrDefault(item => item.Market == market && item.IsRecommended)
                ?? (object?)betaProfiles.FirstOrDefault(item => item.Market == market);
            history.Add(new PromotionHistory
            {
                Market = market,
                ChangeType = "Calibrator",
                PreviousValue = previous,
                NewValue = next,
                BaselineScore = profile switch
                {
                    IsotonicCalibrationProfile isotonic => isotonic.BaselineBrierScore,
                    BetaCalibrationProfile beta => beta.BaselineBrierScore,
                    _ => null
                },
                CandidateScore = profile switch
                {
                    IsotonicCalibrationProfile isotonic => isotonic.ValidationBrierScore,
                    BetaCalibrationProfile beta => beta.ValidationBrierScore,
                    _ => null
                },
                Improvement = profile switch
                {
                    IsotonicCalibrationProfile isotonic => isotonic.Improvement,
                    BetaCalibrationProfile beta => beta.Improvement,
                    _ => null
                },
                EffectiveAt = DateTime.UtcNow
            });
        }

        return history;
    }

    private static BetaCalibrationProfile? BuildBetaProfile(
        PredictionMarket market,
        IReadOnlyList<ForecastObservation> forecasts,
        bool isIncumbent)
    {
        if (forecasts.Count < MinimumBetaSampleCount)
        {
            return null;
        }

        var splitIndex = Math.Clamp((int)Math.Round(forecasts.Count * 0.7), 20, forecasts.Count - 15);
        if (splitIndex <= 0 || splitIndex >= forecasts.Count)
        {
            return null;
        }

        // Calibration receives meta-corrected probabilities at inference time, so it must
        // also be trained on the corrected values (falling back to raw for legacy rows).
        var training = forecasts.Take(splitIndex)
            .Select(forecast => (
                RawProbability: GetCalibrationInput(forecast),
                Outcome: forecast.OutcomeOccurred == true,
                Weight: CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt)))
            .ToList();
        var validation = forecasts.Skip(splitIndex)
            .Select(forecast => (
                RawProbability: GetCalibrationInput(forecast),
                Outcome: forecast.OutcomeOccurred == true,
                Weight: CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt)))
            .ToList();

        if (training.Count < 20 || validation.Count < 15)
        {
            return null;
        }

        var trainingBucketProfiles = BuildTrainingBucketProfiles(training);
        var bestValidationParameters = FitBetaCalibration(training);
        var validationWeight = validation.Sum(item => item.Weight);
        var baselineLosses = new List<double>(validation.Count);
        var betaLosses = new List<double>(validation.Count);
        var validationWeights = new List<double>(validation.Count);
        var weightedBaselineSum = 0.0;
        var weightedBetaSum = 0.0;
        foreach (var item in validation)
        {
            var baseProb = CalibrateWithBucket(item.RawProbability, trainingBucketProfiles);
            var betaProb = ApplyBetaCalibration(item.RawProbability, bestValidationParameters.alpha, bestValidationParameters.beta, bestValidationParameters.gamma);
            var rawBaseLoss = SquaredError(baseProb, item.Outcome);
            var rawBetaLoss = SquaredError(betaProb, item.Outcome);
            baselineLosses.Add(rawBaseLoss);
            betaLosses.Add(rawBetaLoss);
            validationWeights.Add(item.Weight);
            weightedBaselineSum += rawBaseLoss * item.Weight;
            weightedBetaSum += rawBetaLoss * item.Weight;
        }

        var baselineBrier = validationWeight <= 0 ? 0.0 : weightedBaselineSum / validationWeight;
        var betaBrier = validationWeight <= 0 ? 0.0 : weightedBetaSum / validationWeight;
        var improvement = baselineBrier - betaBrier;
        var (shouldPromote, promotionPValue) = EvaluateCalibratorPromotion(
            baselineLosses,
            betaLosses,
            validationWeights,
            improvement,
            betaBrier,
            baselineBrier,
            MinimumBetaBrierImprovement,
            isIncumbent);
        var deployedParameters = FitBetaCalibration(forecasts
            .Select(forecast => (
                RawProbability: GetCalibrationInput(forecast),
                Outcome: forecast.OutcomeOccurred == true,
                Weight: CalculateRecencyWeight(forecast.SettledAt ?? forecast.CreatedAt)))
            .ToList());

        return new BetaCalibrationProfile
        {
            Market = market,
            Alpha = deployedParameters.alpha,
            Beta = deployedParameters.beta,
            Gamma = deployedParameters.gamma,
            TrainingSampleCount = training.Count,
            ValidationSampleCount = validation.Count,
            BaselineBrierScore = baselineBrier,
            ValidationBrierScore = betaBrier,
            Improvement = improvement,
            PromotionPValue = promotionPValue,
            IsRecommended = shouldPromote,
            LastUpdated = DateTime.UtcNow
        };
    }

    private static IReadOnlyDictionary<double, BucketCalibrationStats> BuildTrainingBucketProfiles(
        IReadOnlyCollection<(double RawProbability, bool Outcome, double Weight)> training)
    {
        return training
            .GroupBy(item => GetBucketStart(item.RawProbability))
            .ToDictionary(
                group => group.Key,
                group => new BucketCalibrationStats(
                    group.Sum(item => item.Weight),
                    group.Sum(item => item.Outcome ? item.Weight : 0.0)));
    }

    private static double CalibrateWithBucket(
        double rawProbability,
        IEnumerable<MarketCalibrationProfile> profiles)
    {
        var bucketStart = GetBucketStart(rawProbability);
        var profile = profiles.FirstOrDefault(p => p.BucketStart == bucketStart);
        if (profile == null || profile.ObservationWeight <= 0)
        {
            return rawProbability;
        }

        var empiricalBucketProbability = (profile.SuccessWeight + 1.0) / (profile.ObservationWeight + 2.0);
        var weight = Math.Min(profile.ObservationWeight / 20.0, 1.0);
        return Math.Clamp(rawProbability + (weight * (empiricalBucketProbability - rawProbability)), 0.0, 1.0);
    }

    private static double CalibrateWithBucket(
        double rawProbability,
        IReadOnlyDictionary<double, BucketCalibrationStats> profiles)
    {
        var bucketStart = GetBucketStart(rawProbability);
        if (!profiles.TryGetValue(bucketStart, out var profile) || profile.ObservationWeight <= 0)
        {
            return rawProbability;
        }

        var empiricalBucketProbability = (profile.SuccessWeight + 1.0) / (profile.ObservationWeight + 2.0);
        var weight = Math.Min(profile.ObservationWeight / 20.0, 1.0);
        return Math.Clamp(rawProbability + (weight * (empiricalBucketProbability - rawProbability)), 0.0, 1.0);
    }

    internal static (double alpha, double beta, double gamma) FitBetaCalibration(IReadOnlyList<(double RawProbability, bool Outcome, double Weight)> training)
    {
        if (training.Count == 0)
        {
            return (1.0, 1.0, 0.0);
        }

        var totalWeight = Math.Max(training.Sum(item => item.Weight), 1e-9);

        // Precompute features x1 = ln(p), x2 = -ln(1-p), y = outcome ? 1 : 0
        var samples = training.Select(item =>
        {
            var p = Math.Clamp(item.RawProbability, 1e-6, 1.0 - 1e-6);
            return (
                X1: Math.Log(p),
                X2: -Math.Log(1.0 - p),
                Y: item.Outcome ? 1.0 : 0.0,
                Weight: item.Weight
            );
        }).ToArray();

        var alpha = 1.0;
        var beta = 1.0;
        var gamma = 0.0;
        var bestScore = ScoreBetaParameters(training, alpha, beta, gamma);
        var best = (alpha, beta, gamma);

        var learningRate = 1.0;
        for (var iter = 0; iter < 250; iter++)
        {
            var gradAlpha = 0.0;
            var gradBeta = 0.0;
            var gradGamma = 0.0;

            foreach (var s in samples)
            {
                var logit = (alpha * s.X1) + (beta * s.X2) + gamma;
                var pred = 1.0 / (1.0 + Math.Exp(-logit));
                // Brier score gradient: d/dtheta (pred - y)^2 = 2 * (pred - y) * pred * (1 - pred) * dlogit/dtheta
                var errorFactor = 2.0 * (pred - s.Y) * pred * (1.0 - pred) * s.Weight;
                gradAlpha += errorFactor * s.X1;
                gradBeta += errorFactor * s.X2;
                gradGamma += errorFactor;
            }

            gradAlpha /= totalWeight;
            gradBeta /= totalWeight;
            gradGamma /= totalWeight;

            var newAlpha = Math.Clamp(alpha - (learningRate * gradAlpha), 0.05, 10.0);
            var newBeta = Math.Clamp(beta - (learningRate * gradBeta), 0.05, 10.0);
            var newGamma = Math.Clamp(gamma - (learningRate * gradGamma), -5.0, 5.0);

            var newScore = ScoreBetaParameters(training, newAlpha, newBeta, newGamma);
            if (newScore < bestScore)
            {
                var delta = bestScore - newScore;
                bestScore = newScore;
                best = (Math.Round(newAlpha, 4), Math.Round(newBeta, 4), Math.Round(newGamma, 4));
                alpha = newAlpha;
                beta = newBeta;
                gamma = newGamma;
                learningRate = Math.Min(learningRate * 1.2, 16.0);
                if (delta < 1e-10)
                {
                    break;
                }
            }
            else
            {
                learningRate *= 0.5;
                if (learningRate < 1e-5)
                {
                    break;
                }
            }
        }

        return best;
    }

    private static double ScoreBetaParameters(IReadOnlyList<(double RawProbability, bool Outcome, double Weight)> observations, double alpha, double beta, double gamma)
    {
        var weightedError = observations.Sum(item =>
            SquaredError(ApplyBetaCalibration(item.RawProbability, alpha, beta, gamma), item.Outcome) * item.Weight);
        var totalWeight = observations.Sum(item => item.Weight);
        return totalWeight <= 0 ? 0.0 : weightedError / totalWeight;
    }

    internal static double ApplyBetaCalibration(double rawProbability, double alpha, double beta, double gamma)
    {
        var clamped = Math.Clamp(rawProbability, 1e-6, 1.0 - 1e-6);
        var logit = (alpha * Math.Log(clamped)) - (beta * Math.Log(1.0 - clamped)) + gamma;
        return 1.0 / (1.0 + Math.Exp(-logit));
    }

    private static double SquaredError(double probability, bool outcome)
    {
        return Math.Pow(probability - (outcome ? 1.0 : 0.0), 2);
    }

    private static double GetBucketStart(double probability)
    {
        var clamped = Math.Clamp(probability, 0.0, 0.999999);
        return Math.Floor(clamped / BucketSize) * BucketSize;
    }

    private static double CalculateRecencyWeight(DateTime timestampUtc)
    {
        return RecencyWeighting.CalculateWeight(timestampUtc, RecencyHalfLifeDays);
    }

    /// <summary>
    /// Ensures BothTeamsScore calibration trains strictly on canonical P(BTTS = Yes) observations,
    /// matching inference in DataAnalyzerService (which calibrates BTTS Yes and derives No BTTS as 1 - p).
    /// When a fixture already has a BTTS Yes observation, companion No BTTS rows are dropped; if only
    /// a No BTTS row exists, it is inverted back onto the P(BTTS = Yes) scale.
    /// </summary>
    internal static IReadOnlyList<ForecastObservation> CanonicalizeCalibrationForecasts(
        IReadOnlyCollection<ForecastObservation> forecasts)
    {
        if (forecasts.Count == 0)
        {
            return [];
        }

        var fixturesWithBttsYes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var forecast in forecasts)
        {
            if (forecast.Market == PredictionMarket.BothTeamsScore && !IsBttsNoOutcome(forecast.PredictedOutcome))
            {
                fixturesWithBttsYes.Add(BuildCanonicalFixtureIdentity(forecast));
            }
        }

        var result = new List<ForecastObservation>(forecasts.Count);
        foreach (var forecast in forecasts)
        {
            if (forecast.Market == PredictionMarket.BothTeamsScore && IsBttsNoOutcome(forecast.PredictedOutcome))
            {
                if (fixturesWithBttsYes.Contains(BuildCanonicalFixtureIdentity(forecast)))
                {
                    continue;
                }

                result.Add(new ForecastObservation
                {
                    Id = forecast.Id,
                    Date = forecast.Date,
                    Time = forecast.Time,
                    MatchLocalDate = forecast.MatchLocalDate,
                    MatchLocalTime = forecast.MatchLocalTime,
                    MatchDateTime = forecast.MatchDateTime,
                    FixtureKey = forecast.FixtureKey,
                    League = forecast.League,
                    HomeTeam = forecast.HomeTeam,
                    AwayTeam = forecast.AwayTeam,
                    Market = forecast.Market,
                    PredictedOutcome = "BTTS",
                    RawProbability = Math.Clamp(1.0 - forecast.RawProbability, 0.0, 1.0),
                    CorrectedProbability = forecast.CorrectedProbability > 0
                        ? Math.Clamp(1.0 - forecast.CorrectedProbability, 0.0, 1.0)
                        : 0.0,
                    CalibratedProbability = forecast.CalibratedProbability > 0
                        ? Math.Clamp(1.0 - forecast.CalibratedProbability, 0.0, 1.0)
                        : 0.0,
                    OutcomeOccurred = forecast.OutcomeOccurred.HasValue ? !forecast.OutcomeOccurred.Value : null,
                    IsSettled = forecast.IsSettled,
                    IsPublished = forecast.IsPublished,
                    IsCurrentRevision = forecast.IsCurrentRevision,
                    RevisionNumber = forecast.RevisionNumber,
                    CreatedAt = forecast.CreatedAt,
                    SettledAt = forecast.SettledAt
                });
                continue;
            }

            result.Add(forecast);
        }

        return result;
    }

    private static string BuildCanonicalFixtureIdentity(ForecastObservation forecast)
    {
        if (!string.IsNullOrWhiteSpace(forecast.FixtureKey))
        {
            return forecast.FixtureKey.Trim();
        }

        return $"{forecast.MatchLocalDate:yyyy-MM-dd}|{forecast.League?.Trim()}|{forecast.HomeTeam?.Trim()}|{forecast.AwayTeam?.Trim()}";
    }

    private static bool IsBttsNoOutcome(string? outcome)
    {
        if (string.IsNullOrWhiteSpace(outcome))
        {
            return false;
        }

        var normalized = outcome.Trim().ToLowerInvariant();
        return normalized is "no btts" or "btts no" or "no";
    }

    private static (bool ShouldPromote, double? PValue) EvaluateCalibratorPromotion(
        IReadOnlyList<double> baselineLosses,
        IReadOnlyList<double> candidateLosses,
        IReadOnlyList<double> weights,
        double improvement,
        double candidateBrier,
        double baselineBrier,
        double minPairedImprovement,
        bool isIncumbent)
    {
        if (candidateBrier >= baselineBrier)
        {
            return (false, 1.0);
        }

        if (baselineLosses.Count >= ModelPromotionGate.DefaultMinimumSampleCount)
        {
            var gate = ModelPromotionGate.EvaluateMeanLoss(
                baselineLosses,
                candidateLosses,
                weights,
                minSamples: ModelPromotionGate.DefaultMinimumSampleCount,
                alpha: ModelPromotionGate.DefaultAlpha);

            if (isIncumbent)
            {
                // Hysteresis: retain the incumbent calibrator while it still improves mean Brier
                // and remains directionally significant (p < 0.10), preventing nightly flip-flops.
                var retain = improvement > 0 && gate.PValue < IncumbentRetentionAlpha;
                return (retain, gate.PValue);
            }

            var promote = improvement > minPairedImprovement && gate.ShouldPromote;
            return (promote, gate.PValue);
        }

        return (improvement > SmallSampleFallbackBrierImprovement, null);
    }

    internal static bool IsZeroSignalArtifact(ForecastObservation forecast)
    {
        var input = GetCalibrationInput(forecast);
        return double.IsNaN(input) ||
               double.IsInfinity(input) ||
               input <= MinValidInputProbability ||
               input >= MaxValidInputProbability;
    }

    private static double GetCalibrationInput(ForecastObservation forecast)
    {
        var input = forecast.CorrectedProbability > 0
            ? forecast.CorrectedProbability
            : forecast.RawProbability;
        return Math.Clamp(input, 0.0, 1.0);
    }

    private sealed record BucketCalibrationStats(double ObservationWeight, double SuccessWeight);
}
