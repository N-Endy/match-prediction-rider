using System.Text.Json;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Statistics;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Infrastructure.Services;

/// <summary>
/// Learns per-market ensemble stacking weights from settled forecast observations.
///
/// Each settled observation's FeatureContributionsJson records the per-signal probabilities
/// (bookmaker, calculator/feed, Dixon-Coles statistical core, and optional LightGBM ML signal)
/// that fed its blend. This service replays those signals through the same logit blender over
/// a deterministic weight grid, selects the training-window winner by recency-weighted log-loss,
/// and promotes it only when it beats the incumbent weights' Brier score on a chronological
/// holdout split. Unpromoted markets keep the configured defaults, so sparse data degrades gracefully.
/// </summary>
public class EnsembleWeightTuningService : IEnsembleWeightTuningService
{
    private const int EvaluationWindowDays = 90;
    private const int StaleProfileRetentionDays = 90;
    private const double RecencyHalfLifeDays = 30.0;
    private const int MinimumTrainingSampleCount = 120;
    private const int MinimumHoldoutSampleCount = 40;
    private const int MinimumMlTrainingSampleCount = 120;
    private const double MinimumBrierImprovement = 0.0015;
    private const double MinValidSignalProbability = 0.0001;
    private const double MaxValidSignalProbability = 0.9999;

    private static readonly double[] WeightGrid = [0.0, 0.3, 0.6, 0.9, 1.2, 1.5, 1.8];

    private static readonly PredictionMarket[] TunedMarkets =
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
    private readonly ILogger<EnsembleWeightTuningService> _logger;
    private readonly bool _retireCalculatorWhenMlPromoted;
    private Dictionary<(PredictionMarket Market, string LeagueTier), EnsembleWeightProfile>? _profiles;

    public EnsembleWeightTuningService(
        ApplicationDbContext dbContext,
        ILogger<EnsembleWeightTuningService> logger,
        IOptions<PredictionSettings>? predictionOptions = null)
    {
        _dbContext = dbContext;
        _logger = logger;
        _retireCalculatorWhenMlPromoted = predictionOptions?.Value.RetireProbabilityCalculatorWhenMlPromoted ?? true;
    }

    private Dictionary<(PredictionMarket Market, string LeagueTier), EnsembleWeightProfile> Profiles =>
        _profiles ??= _dbContext.EnsembleWeightProfiles
            .AsNoTracking()
            .ToList()
            .GroupBy(profile => (profile.Market, LeagueEfficiencyTierClassifier.NormalizeTier(profile.LeagueTier)))
            .ToDictionary(group => group.Key, group => group.First());

    public EnsembleWeights GetWeights(PredictionMarket market, EnsembleWeights fallback)
    {
        return GetWeights(market, fallback, league: null);
    }

    public EnsembleWeights GetWeights(PredictionMarket market, EnsembleWeights fallback, string? league)
    {
        var tier = LeagueEfficiencyTierClassifier.Classify(league);
        EnsembleWeightProfile? profile = null;

        if (tier != LeagueEfficiencyTierClassifier.Global &&
            Profiles.TryGetValue((market, tier), out var tierProfile))
        {
            profile = tierProfile;
        }
        else if (Profiles.TryGetValue((market, LeagueEfficiencyTierClassifier.Global), out var globalProfile))
        {
            profile = globalProfile;
        }

        if (profile is null)
        {
            return fallback;
        }

        var effectiveMlWeight = profile.MlWeight <= 0.0 && IsStaleProfile(profile, DateTime.UtcNow)
            ? fallback.Ml
            : profile.MlWeight;

        return fallback with
        {
            Bookmaker = profile.BookmakerWeight,
            Market = profile.CalculatorWeight,
            DixonColes = profile.DixonColesWeight,
            Ml = effectiveMlWeight
        };
    }

    public async Task RebuildProfilesAsync()
    {
        var cutoff = DateTime.UtcNow.AddDays(-EvaluationWindowDays);
        var forecasts = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(forecast =>
                forecast.IsSettled &&
                forecast.OutcomeOccurred != null &&
                (forecast.SettledAt ?? forecast.CreatedAt) >= cutoff)
            .ToListAsync();

        var pointInTimeForecasts = PointInTimeBacktestingSelector.SelectForecasts(forecasts);
        var rebuiltProfiles = new List<EnsembleWeightProfile>();

        foreach (var market in TunedMarkets)
        {
            var samples = pointInTimeForecasts
                .Where(forecast => forecast.Market == market)
                .OrderBy(forecast => forecast.SettledAt ?? forecast.CreatedAt)
                .Select(forecast => BuildSample(forecast, market))
                .Where(sample => sample is not null)
                .Cast<SignalSample>()
                .ToList();

            var globalProfile = TryTuneTier(
                market,
                LeagueEfficiencyTierClassifier.Global,
                samples,
                ResolvePromotionIncumbent(market, LeagueEfficiencyTierClassifier.Global, fallbackIncumbent: null));

            if (globalProfile is not null)
            {
                rebuiltProfiles.Add(globalProfile);
            }

            var effectiveGlobalWeights = globalProfile is not null
                ? ToEnsembleWeights(globalProfile)
                : ResolvePromotionIncumbent(market, LeagueEfficiencyTierClassifier.Global, fallbackIncumbent: null);

            foreach (var tier in LeagueEfficiencyTierClassifier.SpecificTiers)
            {
                var tierSamples = samples.Where(sample => sample.LeagueTier == tier).ToList();
                var tierIncumbent = ResolvePromotionIncumbent(market, tier, effectiveGlobalWeights);
                var tierProfile = TryTuneTier(market, tier, tierSamples, tierIncumbent);
                if (tierProfile is not null)
                {
                    rebuiltProfiles.Add(tierProfile);
                }
            }
        }

        // Keep incumbent profiles for (Market, LeagueTier) keys that did not earn a new promotion
        // this run but previously had one — deleting fresh ones would silently revert to defaults,
        // while stale profiles (> 90d, e.g. pre-ML July rows) expire so fresh signals can participate.
        var nowUtc = DateTime.UtcNow;
        var promotedKeys = rebuiltProfiles
            .Select(profile => (profile.Market, LeagueEfficiencyTierClassifier.NormalizeTier(profile.LeagueTier)))
            .ToHashSet();
        var retainedProfiles = Profiles.Values
            .Where(profile =>
                !promotedKeys.Contains((profile.Market, LeagueEfficiencyTierClassifier.NormalizeTier(profile.LeagueTier))) &&
                !IsStaleProfile(profile, nowUtc))
            .Select(profile => new EnsembleWeightProfile
            {
                Market = profile.Market,
                LeagueTier = LeagueEfficiencyTierClassifier.NormalizeTier(profile.LeagueTier),
                BookmakerWeight = profile.BookmakerWeight,
                CalculatorWeight = profile.CalculatorWeight,
                DixonColesWeight = profile.DixonColesWeight,
                MlWeight = profile.MlWeight,
                SampleCount = profile.SampleCount,
                HoldoutCount = profile.HoldoutCount,
                BaselineHoldoutBrier = profile.BaselineHoldoutBrier,
                CandidateHoldoutBrier = profile.CandidateHoldoutBrier,
                UpdatedAt = profile.UpdatedAt
            })
            .ToList();

        var nextProfiles = rebuiltProfiles.Concat(retainedProfiles).ToList();

        try
        {
            await _dbContext.EnsembleWeightProfiles.ExecuteDeleteAsync();
        }
        catch (InvalidOperationException)
        {
            var existing = await _dbContext.EnsembleWeightProfiles.ToListAsync();
            _dbContext.EnsembleWeightProfiles.RemoveRange(existing);
        }

        await _dbContext.EnsembleWeightProfiles.AddRangeAsync(nextProfiles);
        await _dbContext.SaveChangesAsync();

        _profiles = nextProfiles
            .GroupBy(profile => (profile.Market, LeagueEfficiencyTierClassifier.NormalizeTier(profile.LeagueTier)))
            .ToDictionary(group => group.Key, group => group.First());
    }

    private EnsembleWeightProfile? TryTuneTier(
        PredictionMarket market,
        string leagueTier,
        IReadOnlyList<SignalSample> samples,
        EnsembleWeights incumbent)
    {
        if (samples.Count < MinimumTrainingSampleCount + MinimumHoldoutSampleCount)
        {
            return null;
        }

        var splitIndex = Math.Max(
            MinimumTrainingSampleCount,
            (int)Math.Round(samples.Count * 0.7));
        if (splitIndex >= samples.Count - MinimumHoldoutSampleCount + 1)
        {
            splitIndex = samples.Count - MinimumHoldoutSampleCount;
        }

        var training = samples.Take(splitIndex).ToList();
        var holdout = samples.Skip(splitIndex).ToList();

        var candidate = SelectBestWeights(training);
        if (candidate is null)
        {
            return null;
        }

        var incumbentHoldoutBrier = EvaluateBrier(holdout, incumbent);
        var candidateHoldoutBrier = EvaluateBrier(holdout, candidate);

        if (candidateHoldoutBrier >= incumbentHoldoutBrier - MinimumBrierImprovement)
        {
            _logger.LogInformation(
                "Ensemble weights for {Market} ({LeagueTier}) not promoted: candidate holdout Brier {Candidate:F4} vs incumbent {Incumbent:F4}.",
                market,
                leagueTier,
                candidateHoldoutBrier,
                incumbentHoldoutBrier);
            return null;
        }

        _logger.LogInformation(
            "Promoted ensemble weights for {Market} ({LeagueTier}): bookmaker={Bookmaker:F2} calculator={Calculator:F2} dixonColes={DixonColes:F2} ml={Ml:F2} (holdout Brier {Candidate:F4} vs {Incumbent:F4}).",
            market,
            leagueTier,
            candidate.Bookmaker,
            candidate.Market,
            candidate.DixonColes,
            candidate.Ml,
            candidateHoldoutBrier,
            incumbentHoldoutBrier);

        return new EnsembleWeightProfile
        {
            Market = market,
            LeagueTier = leagueTier,
            BookmakerWeight = candidate.Bookmaker,
            CalculatorWeight = candidate.Market,
            DixonColesWeight = candidate.DixonColes,
            MlWeight = candidate.Ml,
            SampleCount = training.Count,
            HoldoutCount = holdout.Count,
            BaselineHoldoutBrier = incumbentHoldoutBrier,
            CandidateHoldoutBrier = candidateHoldoutBrier,
            UpdatedAt = DateTime.UtcNow
        };
    }

    private EnsembleWeights? SelectBestWeights(IReadOnlyList<SignalSample> training)
    {
        EnsembleWeights? best = null;
        var bestLogLoss = double.MaxValue;
        var tuneMl = training.Count(sample => sample.Ml.HasValue) >= MinimumMlTrainingSampleCount;
        var mlGrid = tuneMl ? WeightGrid : new[] { EnsembleWeights.ProductionDefault.Ml };

        foreach (var bookmakerWeight in WeightGrid)
        {
            foreach (var calculatorWeight in WeightGrid)
            {
                foreach (var dixonColesWeight in WeightGrid)
                {
                    foreach (var mlWeight in mlGrid)
                    {
                        if (bookmakerWeight + calculatorWeight + dixonColesWeight + (tuneMl ? mlWeight : 0.0) <= 0)
                        {
                            continue;
                        }

                        var weights = new EnsembleWeights
                        {
                            Bookmaker = bookmakerWeight,
                            Market = calculatorWeight,
                            Base = 0.0,
                            DixonColes = dixonColesWeight,
                            Elo = 0.0,
                            Ml = mlWeight
                        };

                        var logLoss = EvaluateLogLoss(training, weights);
                        if (logLoss < bestLogLoss)
                        {
                            bestLogLoss = logLoss;
                            best = weights;
                        }
                    }
                }
            }
        }

        return best;
    }

    private double EvaluateLogLoss(IReadOnlyList<SignalSample> samples, EnsembleWeights weights)
    {
        var weightedLoss = 0.0;
        var totalWeight = 0.0;

        foreach (var sample in samples)
        {
            var probability = BlendSample(sample, weights);
            var clamped = Math.Clamp(probability, 1e-6, 1.0 - 1e-6);
            var loss = sample.Outcome ? -Math.Log(clamped) : -Math.Log(1.0 - clamped);
            weightedLoss += loss * sample.RecencyWeight;
            totalWeight += sample.RecencyWeight;
        }

        return totalWeight > 0 ? weightedLoss / totalWeight : double.MaxValue;
    }

    private double EvaluateBrier(IReadOnlyList<SignalSample> samples, EnsembleWeights weights)
    {
        var weightedError = 0.0;
        var totalWeight = 0.0;

        foreach (var sample in samples)
        {
            var probability = BlendSample(sample, weights);
            var error = Math.Pow(probability - (sample.Outcome ? 1.0 : 0.0), 2);
            weightedError += error * sample.RecencyWeight;
            totalWeight += sample.RecencyWeight;
        }

        return totalWeight > 0 ? weightedError / totalWeight : double.MaxValue;
    }

    private double BlendSample(SignalSample sample, EnsembleWeights weights)
    {
        var calculatorWeight = _retireCalculatorWhenMlPromoted && sample.Ml is > 0
            ? 0.0
            : weights.Market;

        return EnsembleProbabilityBlender.BlendLogit(
            (sample.Bookmaker, weights.Bookmaker),
            (sample.Calculator, calculatorWeight),
            (sample.DixonColes, weights.DixonColes),
            (sample.Ml, weights.Ml));
    }

    /// <summary>
    /// Incumbent weights for the promotion gate — matches live inference defaults until
    /// a market/tier-specific profile has already been promoted.
    /// </summary>
    private EnsembleWeights ResolvePromotionIncumbent(
        PredictionMarket market,
        string leagueTier,
        EnsembleWeights? fallbackIncumbent)
    {
        if (Profiles.TryGetValue((market, leagueTier), out var profile) &&
            !IsStaleProfile(profile, DateTime.UtcNow))
        {
            return ToEnsembleWeights(profile);
        }

        return fallbackIncumbent ?? EnsembleWeights.ProductionDefault;
    }

    private static bool IsStaleProfile(EnsembleWeightProfile profile, DateTime nowUtc) =>
        profile.UpdatedAt != default &&
        profile.UpdatedAt < nowUtc.AddDays(-StaleProfileRetentionDays);

    private static EnsembleWeights ToEnsembleWeights(EnsembleWeightProfile profile)
    {
        return new EnsembleWeights
        {
            Bookmaker = profile.BookmakerWeight,
            Market = profile.CalculatorWeight,
            Base = 0.0,
            DixonColes = profile.DixonColesWeight,
            Elo = 0.0,
            Ml = profile.MlWeight
        };
    }

    private static SignalSample? BuildSample(ForecastObservation forecast, PredictionMarket market)
    {
        if (string.IsNullOrWhiteSpace(forecast.FeatureContributionsJson) ||
            forecast.FeatureContributionsJson == "{}")
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(forecast.FeatureContributionsJson);
            var root = document.RootElement;
            var invertBtts = market == PredictionMarket.BothTeamsScore && IsBttsNoOutcome(forecast.PredictedOutcome);

            var calculator = ReadMarketProbability(root, "calculatorSignal", market, invertBtts);
            if (calculator is null)
            {
                // Older observations predate per-signal logging; they cannot be replayed.
                return null;
            }

            double? ml = null;
            if (root.TryGetProperty("mlSignal", out var mlElement) &&
                mlElement.ValueKind == JsonValueKind.Number &&
                mlElement.TryGetDouble(out var rawMl) &&
                IsValidSignalProbability(rawMl))
            {
                var resolvedMl = invertBtts ? 1.0 - rawMl : rawMl;
                ml = IsValidSignalProbability(resolvedMl) ? resolvedMl : null;
            }

            return new SignalSample(
                Bookmaker: ReadMarketProbability(root, "bookmakerSignal", market, invertBtts),
                Calculator: calculator,
                DixonColes: ReadMarketProbability(root, "statisticalSignal", market, invertBtts),
                Ml: ml,
                Outcome: forecast.OutcomeOccurred == true,
                RecencyWeight: RecencyWeighting.CalculateWeight(
                    forecast.SettledAt ?? forecast.CreatedAt,
                    RecencyHalfLifeDays),
                LeagueTier: LeagueEfficiencyTierClassifier.Classify(forecast.League));
        }
        catch (JsonException)
        {
            return null;
        }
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

    private static double? ReadMarketProbability(JsonElement root, string signalKey, PredictionMarket market, bool invertBtts = false)
    {
        if (!root.TryGetProperty(signalKey, out var signal) || signal.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var (propertyName, complement) = market switch
        {
            PredictionMarket.BothTeamsScore => ("btts", invertBtts),
            PredictionMarket.Over25Goals => ("over25", false),
            PredictionMarket.Under25Goals => ("over25", true),
            PredictionMarket.HomeWin => ("homeWin", false),
            PredictionMarket.AwayWin => ("awayWin", false),
            PredictionMarket.Draw => ("draw", false),
            PredictionMarket.Over15Goals => ("over15", false),
            PredictionMarket.Over05HalfTime => ("over05Ht", false),
            _ => (string.Empty, false)
        };

        if (propertyName.Length == 0 ||
            !signal.TryGetProperty(propertyName, out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDouble(out var probability) ||
            !IsValidSignalProbability(probability))
        {
            return null;
        }

        var resolved = complement ? 1.0 - probability : probability;
        return IsValidSignalProbability(resolved) ? resolved : null;
    }

    private static bool IsValidSignalProbability(double value) =>
        !double.IsNaN(value) &&
        !double.IsInfinity(value) &&
        value > MinValidSignalProbability &&
        value < MaxValidSignalProbability;

    private sealed record SignalSample(
        double? Bookmaker,
        double? Calculator,
        double? DixonColes,
        double? Ml,
        bool Outcome,
        double RecencyWeight,
        string LeagueTier);
}
