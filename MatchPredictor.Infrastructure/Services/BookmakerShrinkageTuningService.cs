using System.Text.Json;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Infrastructure.Services;

public sealed class BookmakerShrinkageTuningService : IBookmakerShrinkageTuningService
{
    private const int EvaluationWindowDays = 90;
    private const double RecencyHalfLifeDays = 30.0;
    private const int MinimumTrainingSamples = 80;
    private const int MinimumHoldoutSamples = 30;
    private const int MinimumDivergentHoldoutSamples = 10;
    private const double MinimumDivergentBrierImprovement = 0.0025;
    private const double PromotionAlpha = ModelPromotionGate.DefaultAlpha;
    private const double DefaultDivergenceThreshold = 0.10;
    private const double DefaultDriftBonusAlpha = 0.10;
    private const double MaxEffectiveAlpha = 0.45;

    private static readonly double[] AlphaGrid = [0.05, 0.10, 0.15, 0.20, 0.25, 0.30, 0.35];

    private static readonly PredictionMarket[] TunedMarkets =
    [
        PredictionMarket.BothTeamsScore,
        PredictionMarket.Over25Goals,
        PredictionMarket.Under25Goals,
        PredictionMarket.HomeWin,
        PredictionMarket.AwayWin,
        PredictionMarket.Draw,
        PredictionMarket.Over05HalfTime
    ];

    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<BookmakerShrinkageTuningService> _logger;
    private Dictionary<(PredictionMarket Market, string LeagueTier), DisagreementShrinkageProfile>? _profiles;
    private bool? _cachedSignificantDrift;

    public BookmakerShrinkageTuningService(
        ApplicationDbContext dbContext,
        ILogger<BookmakerShrinkageTuningService> logger)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    private Dictionary<(PredictionMarket Market, string LeagueTier), DisagreementShrinkageProfile> Profiles =>
        _profiles ??= _dbContext.DisagreementShrinkageProfiles
            .AsNoTracking()
            .ToList()
            .GroupBy(p => (p.Market, LeagueEfficiencyTierClassifier.NormalizeTier(p.LeagueTier)))
            .ToDictionary(g => g.Key, g => g.First());

    private bool IsSignificantDriftRecentlyActive()
    {
        if (_cachedSignificantDrift.HasValue)
        {
            return _cachedSignificantDrift.Value;
        }

        var cutoff = DateTime.UtcNow.AddHours(-48);
        _cachedSignificantDrift = _dbContext.FeatureDriftSnapshots
            .AsNoTracking()
            .Where(s => s.GeneratedAtUtc >= cutoff)
            .OrderByDescending(s => s.GeneratedAtUtc)
            .Select(s => (bool?)s.HasSignificantDrift)
            .FirstOrDefault() ?? false;

        return _cachedSignificantDrift.Value;
    }

    public double ApplyShrinkage(
        PredictionMarket market,
        double calibratedProbability,
        double? bookmakerProbability,
        bool hasSignificantDrift,
        out bool shrinkageApplied)
    {
        return ApplyShrinkage(
            market,
            calibratedProbability,
            bookmakerProbability,
            hasSignificantDrift,
            out shrinkageApplied,
            league: null);
    }

    public double ApplyShrinkage(
        PredictionMarket market,
        double calibratedProbability,
        double? bookmakerProbability,
        bool hasSignificantDrift,
        out bool shrinkageApplied,
        string? league)
    {
        shrinkageApplied = false;
        if (bookmakerProbability is null || bookmakerProbability <= 0.0 || bookmakerProbability >= 1.0)
        {
            return calibratedProbability;
        }

        var tier = LeagueEfficiencyTierClassifier.Classify(league);
        DisagreementShrinkageProfile? profile = null;
        if (tier != LeagueEfficiencyTierClassifier.Global &&
            Profiles.TryGetValue((market, tier), out var tierProfile) &&
            tierProfile.IsPromoted &&
            tierProfile.ShrinkageAlpha > 0.0)
        {
            profile = tierProfile;
        }
        else if (Profiles.TryGetValue((market, LeagueEfficiencyTierClassifier.Global), out var globalProfile))
        {
            profile = globalProfile;
        }

        if (profile is null || !profile.IsPromoted || profile.ShrinkageAlpha <= 0.0)
        {
            return calibratedProbability;
        }

        var effectiveDrift = hasSignificantDrift || IsSignificantDriftRecentlyActive();
        var gap = calibratedProbability - bookmakerProbability.Value;
        if (gap <= 0.0 || (gap <= profile.DivergenceThreshold && !effectiveDrift))
        {
            return calibratedProbability;
        }

        var effectiveAlpha = Math.Clamp(
            profile.ShrinkageAlpha + (effectiveDrift ? profile.DriftBonusAlpha : 0.0),
            0.0,
            MaxEffectiveAlpha);

        if (effectiveAlpha <= 0.0)
        {
            return calibratedProbability;
        }

        shrinkageApplied = true;
        return ShrinkInLogitSpace(calibratedProbability, bookmakerProbability.Value, effectiveAlpha);
    }

    public async Task RebuildProfilesAsync(CancellationToken ct = default)
    {
        var previousProfiles = Profiles;
        var cutoff = DateTime.UtcNow.AddDays(-EvaluationWindowDays);

        var forecasts = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(f =>
                f.IsSettled &&
                f.OutcomeOccurred != null &&
                (f.SettledAt ?? f.CreatedAt) >= cutoff)
            .ToListAsync(ct);

        var pointInTime = PointInTimeBacktestingSelector.SelectForecasts(forecasts);
        var rebuilt = new List<DisagreementShrinkageProfile>();
        var nowUtc = DateTime.UtcNow;

        foreach (var market in TunedMarkets)
        {
            var samples = pointInTime
                .Where(f => f.Market == market)
                .OrderBy(f => f.SettledAt ?? f.CreatedAt)
                .Select(f => BuildSample(f, market))
                .Where(s => s is not null)
                .Cast<ShrinkageSample>()
                .ToList();

            var globalProfile = EvaluateTierProfile(market, LeagueEfficiencyTierClassifier.Global, samples, nowUtc);
            if (globalProfile is not null)
            {
                rebuilt.Add(globalProfile);
            }

            foreach (var tier in LeagueEfficiencyTierClassifier.SpecificTiers)
            {
                var tierSamples = samples.Where(s => s.LeagueTier == tier).ToList();
                var tierProfile = EvaluateTierProfile(market, tier, tierSamples, nowUtc);
                if (tierProfile is not null)
                {
                    rebuilt.Add(tierProfile);
                }
            }
        }

        var promotions = BuildPromotionHistory(previousProfiles, rebuilt, nowUtc);

        try
        {
            await _dbContext.DisagreementShrinkageProfiles.ExecuteDeleteAsync(ct);
        }
        catch (InvalidOperationException)
        {
            var existing = await _dbContext.DisagreementShrinkageProfiles.ToListAsync(ct);
            _dbContext.DisagreementShrinkageProfiles.RemoveRange(existing);
        }

        if (rebuilt.Count > 0)
        {
            await _dbContext.DisagreementShrinkageProfiles.AddRangeAsync(rebuilt, ct);
        }

        if (promotions.Count > 0)
        {
            await _dbContext.PromotionHistories.AddRangeAsync(promotions, ct);
        }

        await _dbContext.SaveChangesAsync(ct);
        _profiles = rebuilt.ToDictionary(p => (p.Market, LeagueEfficiencyTierClassifier.NormalizeTier(p.LeagueTier)));
        _cachedSignificantDrift = null;

        _logger.LogInformation(
            "Bookmaker shrinkage tuning completed: {TotalCount} profiles evaluated, {PromotedCount} promoted.",
            rebuilt.Count,
            rebuilt.Count(p => p.IsPromoted));
    }

    private static DisagreementShrinkageProfile? EvaluateTierProfile(
        PredictionMarket market,
        string leagueTier,
        IReadOnlyList<ShrinkageSample> samples,
        DateTime nowUtc)
    {
        if (samples.Count < MinimumTrainingSamples + MinimumHoldoutSamples)
        {
            return null;
        }

        var splitIndex = Math.Clamp(
            (int)Math.Round(samples.Count * 0.7),
            MinimumTrainingSamples,
            samples.Count - MinimumHoldoutSamples);

        var training = samples.Take(splitIndex).ToList();
        var holdout = samples.Skip(splitIndex).ToList();

        var bestAlpha = SelectBestAlpha(training);
        if (bestAlpha <= 0.0)
        {
            return null;
        }

        var baselineBrier = EvaluateHoldoutBrier(holdout, alpha: 0.0);
        var candidateBrier = EvaluateHoldoutBrier(holdout, bestAlpha);

        var divergentHoldout = holdout
            .Where(s => (s.ModelProbability - s.BookmakerProbability) > DefaultDivergenceThreshold)
            .ToList();

        var isPromoted = false;
        if (divergentHoldout.Count >= MinimumDivergentHoldoutSamples && candidateBrier < baselineBrier)
        {
            var baselineDivergentLosses = new List<double>(divergentHoldout.Count);
            var candidateDivergentLosses = new List<double>(divergentHoldout.Count);

            foreach (var sample in divergentHoldout)
            {
                var outcome = sample.Outcome ? 1.0 : 0.0;
                var baseProb = ApplyToSample(sample, 0.0);
                var candidateProb = ApplyToSample(sample, bestAlpha);
                baselineDivergentLosses.Add(Math.Pow(baseProb - outcome, 2));
                candidateDivergentLosses.Add(Math.Pow(candidateProb - outcome, 2));
            }

            var gate = ModelPromotionGate.Evaluate(
                baselineDivergentLosses,
                candidateDivergentLosses,
                minSamples: MinimumDivergentHoldoutSamples,
                alpha: PromotionAlpha);

            isPromoted = gate.ShouldPromote && gate.Improvement >= MinimumDivergentBrierImprovement;
        }

        return new DisagreementShrinkageProfile
        {
            Market = market,
            LeagueTier = leagueTier,
            ShrinkageAlpha = bestAlpha,
            DivergenceThreshold = DefaultDivergenceThreshold,
            DriftBonusAlpha = DefaultDriftBonusAlpha,
            TrainingSampleCount = training.Count,
            HoldoutSampleCount = holdout.Count,
            BaselineHoldoutBrier = baselineBrier,
            CandidateHoldoutBrier = candidateBrier,
            IsPromoted = isPromoted,
            UpdatedAtUtc = nowUtc
        };
    }

    private static double SelectBestAlpha(IReadOnlyList<ShrinkageSample> training)
    {
        var bestAlpha = 0.0;
        var bestLogLoss = EvaluateLogLoss(training, 0.0);

        foreach (var alpha in AlphaGrid)
        {
            var logLoss = EvaluateLogLoss(training, alpha);
            if (logLoss < bestLogLoss)
            {
                bestLogLoss = logLoss;
                bestAlpha = alpha;
            }
        }

        return bestAlpha;
    }

    private static double EvaluateLogLoss(IReadOnlyList<ShrinkageSample> samples, double alpha)
    {
        var weightedLoss = 0.0;
        var totalWeight = 0.0;

        foreach (var sample in samples)
        {
            var p = ApplyToSample(sample, alpha);
            var clamped = Math.Clamp(p, 1e-6, 1.0 - 1e-6);
            var loss = sample.Outcome ? -Math.Log(clamped) : -Math.Log(1.0 - clamped);
            weightedLoss += loss * sample.Weight;
            totalWeight += sample.Weight;
        }

        return totalWeight > 0 ? weightedLoss / totalWeight : double.MaxValue;
    }

    private static double EvaluateHoldoutBrier(IReadOnlyList<ShrinkageSample> samples, double alpha)
    {
        var weightedError = 0.0;
        var totalWeight = 0.0;

        foreach (var sample in samples)
        {
            var p = ApplyToSample(sample, alpha);
            var error = Math.Pow(p - (sample.Outcome ? 1.0 : 0.0), 2);
            weightedError += error * sample.Weight;
            totalWeight += sample.Weight;
        }

        return totalWeight > 0 ? weightedError / totalWeight : double.MaxValue;
    }

    private static double ApplyToSample(ShrinkageSample sample, double alpha)
    {
        if (alpha <= 0.0 || (sample.ModelProbability - sample.BookmakerProbability) <= DefaultDivergenceThreshold)
        {
            return sample.ModelProbability;
        }

        return ShrinkInLogitSpace(sample.ModelProbability, sample.BookmakerProbability, alpha);
    }

    internal static double ShrinkInLogitSpace(double modelProbability, double bookmakerProbability, double alpha)
    {
        var pModel = Math.Clamp(modelProbability, 1e-6, 1.0 - 1e-6);
        var pBook = Math.Clamp(bookmakerProbability, 1e-6, 1.0 - 1e-6);
        var logitModel = Math.Log(pModel / (1.0 - pModel));
        var logitBook = Math.Log(pBook / (1.0 - pBook));
        var shrunkLogit = ((1.0 - alpha) * logitModel) + (alpha * logitBook);
        return 1.0 / (1.0 + Math.Exp(-shrunkLogit));
    }

    private static List<PromotionHistory> BuildPromotionHistory(
        IReadOnlyDictionary<(PredictionMarket Market, string LeagueTier), DisagreementShrinkageProfile> previous,
        IReadOnlyCollection<DisagreementShrinkageProfile> next,
        DateTime nowUtc)
    {
        var history = new List<PromotionHistory>();
        foreach (var profile in next)
        {
            var normalizedTier = LeagueEfficiencyTierClassifier.NormalizeTier(profile.LeagueTier);
            previous.TryGetValue((profile.Market, normalizedTier), out var prev);
            var prevPromoted = prev?.IsPromoted == true;
            if (prevPromoted == profile.IsPromoted &&
                Math.Abs((prev?.ShrinkageAlpha ?? 0.0) - profile.ShrinkageAlpha) < 0.001)
            {
                continue;
            }

            if (!prevPromoted && !profile.IsPromoted)
            {
                continue;
            }

            var tierSuffix = normalizedTier == LeagueEfficiencyTierClassifier.Global
                ? string.Empty
                : $" [{normalizedTier}]";

            history.Add(new PromotionHistory
            {
                Market = profile.Market,
                ChangeType = "Shrinkage",
                PreviousValue = (prevPromoted ? $"Active ({prev!.ShrinkageAlpha:P0})" : "Inactive") + tierSuffix,
                NewValue = (profile.IsPromoted ? $"Active ({profile.ShrinkageAlpha:P0})" : "Inactive") + tierSuffix,
                PreviousNumericValue = prevPromoted ? prev!.ShrinkageAlpha : 0.0,
                NewNumericValue = profile.IsPromoted ? profile.ShrinkageAlpha : 0.0,
                BaselineScore = profile.BaselineHoldoutBrier,
                CandidateScore = profile.CandidateHoldoutBrier,
                Improvement = profile.BaselineHoldoutBrier - profile.CandidateHoldoutBrier,
                EffectiveAt = nowUtc
            });
        }

        return history;
    }

    private static ShrinkageSample? BuildSample(ForecastObservation forecast, PredictionMarket market)
    {
        if (string.IsNullOrWhiteSpace(forecast.FeatureContributionsJson) ||
            forecast.FeatureContributionsJson == "{}")
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(forecast.FeatureContributionsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("bookmakerSignal", out var bk) || bk.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var invertBtts = market == PredictionMarket.BothTeamsScore && IsBttsNo(forecast.PredictedOutcome);
            double? bkProb = market switch
            {
                PredictionMarket.BothTeamsScore => ReadNumber(bk, "btts") is double b ? (invertBtts ? 1.0 - b : b) : null,
                PredictionMarket.Over25Goals => ReadNumber(bk, "over25"),
                PredictionMarket.Under25Goals => ReadNumber(bk, "under25") ?? (ReadNumber(bk, "over25") is double o ? 1.0 - o : null),
                PredictionMarket.HomeWin => ReadNumber(bk, "homeWin"),
                PredictionMarket.AwayWin => ReadNumber(bk, "awayWin"),
                PredictionMarket.Draw => ReadNumber(bk, "draw"),
                PredictionMarket.Over05HalfTime => ReadNumber(bk, "over05Ht"),
                _ => null
            };

            if (bkProb is null or <= 0.0 or >= 1.0)
            {
                return null;
            }

            var preShrinkage = ReadNumber(root, "preShrinkageProbability");
            var modelProbability = preShrinkage is > 0.0 and < 1.0
                ? preShrinkage.Value
                : forecast.CalibratedProbability;

            return new ShrinkageSample(
                ModelProbability: Math.Clamp(modelProbability, 1e-6, 1.0 - 1e-6),
                BookmakerProbability: Math.Clamp(bkProb.Value, 1e-6, 1.0 - 1e-6),
                Outcome: forecast.OutcomeOccurred == true,
                Weight: RecencyWeighting.CalculateWeight(forecast.SettledAt ?? forecast.CreatedAt, RecencyHalfLifeDays),
                LeagueTier: LeagueEfficiencyTierClassifier.Classify(forecast.League));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static double? ReadNumber(JsonElement element, string propName)
    {
        return element.TryGetProperty(propName, out var prop) &&
               prop.ValueKind == JsonValueKind.Number &&
               prop.TryGetDouble(out var val)
            ? val
            : null;
    }

    private static bool IsBttsNo(string? outcome)
    {
        var normalized = (outcome ?? string.Empty).Trim().ToLowerInvariant();
        return normalized is "no btts" or "btts no" or "no";
    }

    private sealed record ShrinkageSample(
        double ModelProbability,
        double BookmakerProbability,
        bool Outcome,
        double Weight,
        string LeagueTier);
}
