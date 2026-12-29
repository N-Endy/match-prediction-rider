using System.Text.Json;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Infrastructure.Services;

public sealed class ErrorAttributionService : IErrorAttributionService
{
    private const int AttributionLookbackDays = 60;
    private const int SliceWindowDays = 30;
    private const int ColdPocketMinimumSamples = 15;
    private const int MinimumPricedSamplesForRoiDisplay = 5;
    private const int ColdPocketMinimumPricedSamples = 10;
    private const double ColdPocketRoiFloorPercent = -5.0;
    private const double ColdPocketCalibrationBiasFloor = -0.08;
    private const double MinValidSignalProbability = 0.0001;
    private const double MaxValidSignalProbability = 0.9999;

    public const string SliceDimensionMarketLeague = "MarketLeague";
    public const string SliceDimensionConfidenceBand = "ConfidenceBand";
    public const string SliceDimensionDisagreementBucket = "DisagreementBucket";
    public const string SliceDimensionRiskAuditorLevel = "RiskAuditorLevel";
    public const string SliceDimensionSignalLeaderboard = "SignalLeaderboard";
    public const string SliceDimensionLineupEffectiveness = "LineupEffectiveness";

    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<ErrorAttributionService> _logger;
    private readonly ITipsterEpisodicMemoryService? _tipsterEpisodicMemoryService;
    private readonly ITwitterSlipCurationService? _twitterSlipCurationService;

    public ErrorAttributionService(
        ApplicationDbContext dbContext,
        ILogger<ErrorAttributionService> logger,
        ITipsterEpisodicMemoryService? tipsterEpisodicMemoryService = null,
        ITwitterSlipCurationService? twitterSlipCurationService = null)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _tipsterEpisodicMemoryService = tipsterEpisodicMemoryService;
        _twitterSlipCurationService = twitterSlipCurationService;
    }

    public async Task<int> RunNightlyAttributionAsync(CancellationToken ct = default)
    {
        var nowUtc = DateTime.UtcNow;
        var cutoffUtc = nowUtc.AddDays(-AttributionLookbackDays);

        var settledForecasts = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(forecast =>
                forecast.IsSettled &&
                forecast.OutcomeOccurred != null &&
                forecast.IsPublished &&
                (forecast.SettledAt ?? forecast.CreatedAt) >= cutoffUtc)
            .ToListAsync(ct);

        var pointInTime = PointInTimeBacktestingSelector.SelectForecasts(settledForecasts);
        var existingIds = await _dbContext.PredictionErrorAttributions
            .AsNoTracking()
            .Select(item => item.ForecastObservationId)
            .ToListAsync(ct);
        var existingIdSet = existingIds.ToHashSet();

        var newForecasts = pointInTime
            .Where(forecast => !existingIdSet.Contains(forecast.Id))
            .ToList();

        if (newForecasts.Count > 0)
        {
            var attributions = await BuildAttributionsAsync(newForecasts, nowUtc, ct);
            await _dbContext.PredictionErrorAttributions.AddRangeAsync(attributions, ct);
            await _dbContext.SaveChangesAsync(ct);
        }

        var todayLocal = DateTimeProvider.GetLocalDate();
        var sliceStart = todayLocal.AddDays(-SliceWindowDays);
        var repairedCount = await RepairCorruptedSignalAttributionsAsync(sliceStart, ct);
        await BackfillMissingOddsAsync(sliceStart, ct);
        var recentAttributions = await _dbContext.PredictionErrorAttributions
            .AsNoTracking()
            .Where(item => item.MatchLocalDate >= sliceStart)
            .ToListAsync(ct);

        var slices = BuildAllBiasSlices(recentAttributions, nowUtc);
        await ReplaceBiasSliceReportsAsync(SliceWindowDays, slices, ct);
        await UpdateColdPocketSuppressionsAsync(slices, nowUtc, ct);

        if (_tipsterEpisodicMemoryService is not null)
        {
            try
            {
                await _tipsterEpisodicMemoryService.SettlePendingOperationsTicketsAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Operations ticket settlement failed during nightly attribution.");
            }
        }

        if (_twitterSlipCurationService is not null)
        {
            try
            {
                await _twitterSlipCurationService.SettlePendingTicketsAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Twitter promo ticket settlement failed during nightly attribution.");
            }
        }

        await _dbContext.ScrapingLogs.AddAsync(new ScrapingLog
        {
            EventName = ScrapingEventNames.ErrorAttribution,
            Timestamp = nowUtc,
            Status = "Success",
            Message = repairedCount > 0
                ? $"Attributed {newForecasts.Count} newly settled pick(s); repaired {repairedCount} corrupted signal row(s); rebuilt {slices.Count} bias slice(s) over {recentAttributions.Count} 30d picks."
                : $"Attributed {newForecasts.Count} newly settled pick(s); rebuilt {slices.Count} bias slice(s) over {recentAttributions.Count} 30d picks."
        }, ct);
        await _dbContext.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Error attribution completed: {NewCount} new rows attributed, {SliceCount} bias slices updated ({ColdCount} cold pockets).",
            newForecasts.Count,
            slices.Count,
            slices.Count(s => s.IsColdPocket));

        return newForecasts.Count;
    }

    public async Task<SelfAwarenessSummaryDto> GetSelfAwarenessSummaryAsync(
        int lookbackDays = SliceWindowDays,
        CancellationToken ct = default)
    {
        var todayLocal = DateTimeProvider.GetLocalDate();
        var startDate = todayLocal.AddDays(-Math.Max(1, lookbackDays));

        var attributions = await _dbContext.PredictionErrorAttributions
            .AsNoTracking()
            .Where(item => item.MatchLocalDate >= startDate)
            .ToListAsync(ct);

        var slices = await _dbContext.BiasSliceReports
            .AsNoTracking()
            .Where(slice => slice.WindowDays == SliceWindowDays)
            .ToListAsync(ct);

        if (slices.Count == 0 && attributions.Count > 0)
        {
            slices = BuildAllBiasSlices(attributions, DateTime.UtcNow);
        }

        var misses = attributions.Where(item => !item.OutcomeOccurred).ToList();
        var taxonomy = misses
            .GroupBy(item => item.PrimaryFailureTag)
            .Select(group => new FailureTaxonomyItem(
                FailureTag: group.Key,
                Count: group.Count(),
                SharePercent: misses.Count > 0 ? Math.Round(group.Count() * 100.0 / misses.Count, 1) : 0.0,
                AverageBrierLoss: Math.Round(group.Average(item => item.BlendedBrierLoss), 4)))
            .OrderByDescending(item => item.Count)
            .ThenByDescending(item => item.AverageBrierLoss)
            .ToList();

        var leaderboard = BuildLeaderboardRows(attributions);
        // Keep Active Cold Pockets focused on actionable Market|League slices; ConfidenceBand and
        // DisagreementBucket alerts are rendered in their own dedicated sections below.
        var coldPockets = slices
            .Where(slice => slice.IsColdPocket && slice.SliceDimension == SliceDimensionMarketLeague)
            .OrderBy(slice => slice.FlatStakeRoiPercent ?? 0.0)
            .ThenBy(slice => slice.CalibrationBias)
            .ToList();

        var confidenceBands = slices
            .Where(slice => slice.SliceDimension == SliceDimensionConfidenceBand)
            .OrderBy(slice => ResolveConfidenceBandOrder(slice.SliceKey))
            .ThenBy(slice => slice.SliceKey)
            .ToList();

        var disagreementBuckets = slices
            .Where(slice => slice.SliceDimension == SliceDimensionDisagreementBucket)
            .OrderBy(slice => slice.SliceKey)
            .ToList();

        var riskLevels = slices
            .Where(slice => slice.SliceDimension == SliceDimensionRiskAuditorLevel)
            .OrderBy(slice => slice.SliceKey)
            .ToList();

        var lineupEffectiveness = slices
            .FirstOrDefault(slice => slice.SliceDimension == SliceDimensionLineupEffectiveness);

        var lastUpdated = slices.Count > 0
            ? slices.Max(slice => slice.UpdatedAtUtc)
            : (attributions.Count > 0 ? attributions.Max(item => item.AttributedAtUtc) : (DateTime?)null);

        var layerProgression = await BuildLayerProgressionAsync(startDate, lineupEffectiveness, ct);
        var leagueTierCoverage = BuildLeagueTierCoverage(attributions);

        return new SelfAwarenessSummaryDto(
            WindowDays: lookbackDays,
            TotalAttributedCount: attributions.Count,
            TotalMissCount: misses.Count,
            LastUpdatedUtc: lastUpdated,
            FailureTaxonomy: taxonomy,
            SignalLeaderboard: leaderboard,
            ColdPockets: coldPockets,
            ConfidenceBands: confidenceBands,
            DisagreementBuckets: disagreementBuckets,
            RiskAuditorLevels: riskLevels,
            LineupEffectiveness: lineupEffectiveness,
            LayerProgression: layerProgression,
            LeagueTierCoverage: leagueTierCoverage);
    }

    private async Task<IReadOnlyList<PipelineLayerBrierRow>> BuildLayerProgressionAsync(
        DateOnly startDate,
        BiasSliceReport? lineupEffectiveness,
        CancellationToken ct)
    {
        var aggregate = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(f =>
                f.IsCurrentRevision &&
                f.IsSettled &&
                f.OutcomeOccurred != null &&
                f.MatchLocalDate >= startDate)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Count = g.Count(),
                RawBrier = g.Average(f =>
                    (f.RawProbability - (f.OutcomeOccurred == true ? 1.0 : 0.0)) *
                    (f.RawProbability - (f.OutcomeOccurred == true ? 1.0 : 0.0))),
                CorrectedBrier = g.Average(f =>
                    ((f.CorrectedProbability > 0 ? f.CorrectedProbability : f.RawProbability) - (f.OutcomeOccurred == true ? 1.0 : 0.0)) *
                    ((f.CorrectedProbability > 0 ? f.CorrectedProbability : f.RawProbability) - (f.OutcomeOccurred == true ? 1.0 : 0.0))),
                CalibratedBrier = g.Average(f =>
                    ((f.CalibratedProbability > 0 ? f.CalibratedProbability : f.RawProbability) - (f.OutcomeOccurred == true ? 1.0 : 0.0)) *
                    ((f.CalibratedProbability > 0 ? f.CalibratedProbability : f.RawProbability) - (f.OutcomeOccurred == true ? 1.0 : 0.0)))
            })
            .FirstOrDefaultAsync(ct);

        var rows = new List<PipelineLayerBrierRow>();
        if (aggregate is not null && aggregate.Count > 0)
        {
            var raw = Math.Round(aggregate.RawBrier, 4);
            var corrected = Math.Round(aggregate.CorrectedBrier, 4);
            var calibrated = Math.Round(aggregate.CalibratedBrier, 4);

            rows.Add(new PipelineLayerBrierRow("Raw Blend", aggregate.Count, raw, null));
            rows.Add(new PipelineLayerBrierRow("Corrected", aggregate.Count, corrected, Math.Round(corrected - raw, 4)));
            rows.Add(new PipelineLayerBrierRow("Calibrated", aggregate.Count, calibrated, Math.Round(calibrated - corrected, 4)));
        }

        if (lineupEffectiveness is not null && lineupEffectiveness.SampleCount > 0)
        {
            // ExpectedProbability stores Pre-Lineup Brier, BrierScore stores Post-Lineup Brier
            var preLineup = Math.Round(lineupEffectiveness.ExpectedProbability, 4);
            var postLineup = Math.Round(lineupEffectiveness.BrierScore, 4);
            rows.Add(new PipelineLayerBrierRow(
                "Post-Lineup (subset)",
                lineupEffectiveness.SampleCount,
                postLineup,
                Math.Round(postLineup - preLineup, 4)));
        }

        return rows;
    }

    private static IReadOnlyList<LeagueTierCoverageItem> BuildLeagueTierCoverage(
        IReadOnlyCollection<PredictionErrorAttribution> attributions)
    {
        if (attributions.Count == 0)
        {
            return [];
        }

        return attributions
            .GroupBy(item => MatchPredictor.Domain.Helpers.LeagueEfficiencyTierClassifier.Classify(item.League))
            .Select(group => new LeagueTierCoverageItem(
                TierName: group.Key,
                SampleCount: group.Count(),
                SharePercent: Math.Round(group.Count() * 100.0 / attributions.Count, 1)))
            .OrderByDescending(item => item.SampleCount)
            .ToList();
    }

    private async Task<List<PredictionErrorAttribution>> BuildAttributionsAsync(
        IReadOnlyList<ForecastObservation> forecasts,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var runIds = forecasts
            .Select(f => f.PredictionRunId)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();
        var fixtureKeys = forecasts
            .Select(f => f.FixtureKey)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var predictions = runIds.Count == 0 && fixtureKeys.Count == 0
            ? []
            : await _dbContext.Predictions
                .AsNoTracking()
                .Where(p =>
                    (runIds.Count > 0 && runIds.Contains(p.PredictionRunId)) ||
                    (fixtureKeys.Count > 0 && fixtureKeys.Contains(p.FixtureKey)))
                .ToListAsync(ct);

        var predictionById = predictions.ToDictionary(p => p.Id);
        var predictionByRunKey = predictions
            .GroupBy(p => BuildPredictionLookupKey(p.PredictionRunId, p.FixtureKey, p.PredictionCategory, p.PredictedOutcome), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var predictionByFixtureKey = predictions
            .Where(p => p.IsCurrentRevision)
            .GroupBy(p => BuildFixtureMarketKey(p.FixtureKey, p.PredictionCategory, p.PredictedOutcome), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var predictionIds = predictions.Select(p => p.Id).Distinct().ToList();
        var oddsSnapshots = predictionIds.Count == 0
            ? []
            : await _dbContext.PredictionOddsSnapshots
                .AsNoTracking()
                .Where(s =>
                    predictionIds.Contains(s.PredictionId) &&
                    s.DecimalOdds > 1.0 &&
                    (s.SnapshotKind == PredictionOddsSnapshotKind.Publish || s.SnapshotKind == PredictionOddsSnapshotKind.Close))
                .ToListAsync(ct);

        var publishOddsByPrediction = oddsSnapshots
            .Where(s => s.SnapshotKind == PredictionOddsSnapshotKind.Publish)
            .GroupBy(s => s.PredictionId)
            .ToDictionary(g => g.Key, g => g.OrderBy(s => s.CapturedAtUtc).First().DecimalOdds);
        var closeOddsByPrediction = oddsSnapshots
            .Where(s => s.SnapshotKind == PredictionOddsSnapshotKind.Close)
            .GroupBy(s => s.PredictionId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.CapturedAtUtc).First().DecimalOdds);
        var publishOddsByFixtureMarket = oddsSnapshots
            .Where(s => s.SnapshotKind == PredictionOddsSnapshotKind.Publish && predictionById.ContainsKey(s.PredictionId))
            .GroupBy(s =>
            {
                var p = predictionById[s.PredictionId];
                return BuildFixtureMarketKey(p.FixtureKey, p.PredictionCategory, p.PredictedOutcome);
            }, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(s => s.CapturedAtUtc).First().DecimalOdds, StringComparer.OrdinalIgnoreCase);
        var closeOddsByFixtureMarket = oddsSnapshots
            .Where(s => s.SnapshotKind == PredictionOddsSnapshotKind.Close && predictionById.ContainsKey(s.PredictionId))
            .GroupBy(s =>
            {
                var p = predictionById[s.PredictionId];
                return BuildFixtureMarketKey(p.FixtureKey, p.PredictionCategory, p.PredictedOutcome);
            }, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.CapturedAtUtc).First().DecimalOdds, StringComparer.OrdinalIgnoreCase);

        var confirmedLineupFixtures = fixtureKeys.Count == 0
            ? []
            : await _dbContext.MatchLineupSnapshots
                .AsNoTracking()
                .Where(s =>
                    fixtureKeys.Contains(s.FixtureKey) &&
                    s.IsConfirmed &&
                    (Math.Abs(s.HomeAttackAdjustment) > 0.0001 ||
                     Math.Abs(s.HomeDefenseAdjustment) > 0.0001 ||
                     Math.Abs(s.AwayAttackAdjustment) > 0.0001 ||
                     Math.Abs(s.AwayDefenseAdjustment) > 0.0001))
                .Select(s => s.FixtureKey)
                .Distinct()
                .ToListAsync(ct);
        var lineupFixtureSet = confirmedLineupFixtures.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var results = new List<PredictionErrorAttribution>(forecasts.Count);
        foreach (var forecast in forecasts)
        {
            var category = forecast.Market.ToCategory();
            Prediction? matchedPrediction = null;
            if (forecast.PredictionRunId != Guid.Empty)
            {
                predictionByRunKey.TryGetValue(
                    BuildPredictionLookupKey(forecast.PredictionRunId, forecast.FixtureKey, category, forecast.PredictedOutcome),
                    out matchedPrediction);
            }
            var fixtureMarketKey = BuildFixtureMarketKey(forecast.FixtureKey, category, forecast.PredictedOutcome);
            matchedPrediction ??= predictionByFixtureKey.GetValueOrDefault(fixtureMarketKey);

            double? publishOdds = matchedPrediction is not null && publishOddsByPrediction.TryGetValue(matchedPrediction.Id, out var pub)
                ? pub
                : (publishOddsByFixtureMarket.TryGetValue(fixtureMarketKey, out var siblingPub) ? siblingPub : null);
            double? closeOdds = matchedPrediction is not null && closeOddsByPrediction.TryGetValue(matchedPrediction.Id, out var cls)
                ? cls
                : (closeOddsByFixtureMarket.TryGetValue(fixtureMarketKey, out var siblingCls) ? siblingCls : null);
            var clvPercent = BetPricingMath.CalculateClosingLineValuePercent(publishOdds, closeOdds);

            var signals = ParseSignals(forecast);
            var outcome = forecast.OutcomeOccurred == true;
            var outcomeValue = outcome ? 1.0 : 0.0;

            var blendedLoss = Math.Pow(Math.Clamp(forecast.CalibratedProbability, 0.0, 1.0) - outcomeValue, 2);
            var bookmakerLoss = signals.Bookmaker.HasValue ? Math.Pow(signals.Bookmaker.Value - outcomeValue, 2) : (double?)null;
            var calculatorLoss = signals.Calculator.HasValue ? Math.Pow(signals.Calculator.Value - outcomeValue, 2) : (double?)null;
            var statisticalLoss = signals.Statistical.HasValue ? Math.Pow(signals.Statistical.Value - outcomeValue, 2) : (double?)null;
            var mlLoss = signals.Ml.HasValue ? Math.Pow(signals.Ml.Value - outcomeValue, 2) : (double?)null;

            var modelVsBookmakerGap = signals.Bookmaker.HasValue
                ? forecast.CalibratedProbability - signals.Bookmaker.Value
                : (double?)null;

            var lineupAdjusted = signals.LineupAdjusted || lineupFixtureSet.Contains(forecast.FixtureKey);
            var (bestSignal, worstSignal) = ResolveBestAndWorstSignals(
                ("Bookmaker", bookmakerLoss),
                ("Calculator", calculatorLoss),
                ("DixonColes", statisticalLoss),
                ("ML", mlLoss));

            var primaryTag = ClassifyPrimaryFailureTag(
                outcomeOccurred: outcome,
                riskLevel: matchedPrediction?.RiskLevel,
                recommendPublish: matchedPrediction?.RecommendPublish,
                clvPercent: clvPercent,
                modelVsBookmakerGap: modelVsBookmakerGap,
                blendedLoss: blendedLoss,
                bookmakerLoss: bookmakerLoss,
                statisticalLoss: statisticalLoss,
                mlLoss: mlLoss,
                hasStatisticalSignal: signals.Statistical.HasValue,
                lineupAdjusted: lineupAdjusted);

            results.Add(new PredictionErrorAttribution
            {
                ForecastObservationId = forecast.Id,
                PredictionId = matchedPrediction?.Id,
                FixtureKey = forecast.FixtureKey,
                MatchLocalDate = forecast.MatchLocalDate,
                League = forecast.League,
                HomeTeam = forecast.HomeTeam,
                AwayTeam = forecast.AwayTeam,
                Market = forecast.Market,
                PredictedOutcome = forecast.PredictedOutcome,
                OutcomeOccurred = outcome,
                CalibratedProbability = forecast.CalibratedProbability,
                BookmakerProbability = signals.Bookmaker,
                CalculatorProbability = signals.Calculator,
                StatisticalProbability = signals.Statistical,
                MlProbability = signals.Ml,
                PublishDecimalOdds = publishOdds,
                CloseDecimalOdds = closeOdds,
                ClvPercent = clvPercent,
                BlendedBrierLoss = blendedLoss,
                BookmakerBrierLoss = bookmakerLoss,
                CalculatorBrierLoss = calculatorLoss,
                StatisticalBrierLoss = statisticalLoss,
                MlBrierLoss = mlLoss,
                ModelVsBookmakerGap = modelVsBookmakerGap,
                BestSignalName = bestSignal,
                WorstSignalName = worstSignal,
                PrimaryFailureTag = primaryTag,
                RiskLevelAtPublish = matchedPrediction?.RiskLevel,
                RecommendPublishAtPublish = matchedPrediction?.RecommendPublish,
                LineupAdjustedAtPublish = lineupAdjusted,
                PreLineupCalibratedProbability = signals.PreLineupCalibratedProbability,
                PreLineupBrierLoss = signals.PreLineupCalibratedProbability.HasValue
                    ? Math.Pow(signals.PreLineupCalibratedProbability.Value - outcomeValue, 2)
                    : null,
                AttributedAtUtc = nowUtc
            });
        }

        return results;
    }

    internal static string ClassifyPrimaryFailureTag(
        bool outcomeOccurred,
        string? riskLevel,
        bool? recommendPublish,
        double? clvPercent,
        double? modelVsBookmakerGap,
        double blendedLoss,
        double? bookmakerLoss,
        double? statisticalLoss,
        double? mlLoss,
        bool hasStatisticalSignal,
        bool lineupAdjusted)
    {
        if (outcomeOccurred)
        {
            return "Hit";
        }

        if (recommendPublish == false || string.Equals(riskLevel, "high", StringComparison.OrdinalIgnoreCase))
        {
            return "RiskAuditorFlaggedMiss";
        }

        if (clvPercent <= -0.03)
        {
            return "NegativeClvSteamAgainst";
        }

        if (modelVsBookmakerGap >= 0.08 && bookmakerLoss.HasValue && bookmakerLoss.Value < blendedLoss)
        {
            return "OverconfidentVsBookmaker";
        }

        if (mlLoss.HasValue && bookmakerLoss.HasValue && (mlLoss.Value - bookmakerLoss.Value) >= 0.05)
        {
            return "MlSignalHurt";
        }

        if (statisticalLoss.HasValue && bookmakerLoss.HasValue && (statisticalLoss.Value - bookmakerLoss.Value) >= 0.05)
        {
            return "StatisticalSignalHurt";
        }

        if (!hasStatisticalSignal && !bookmakerLoss.HasValue)
        {
            return "ThinStatisticalHistory";
        }

        if (lineupAdjusted)
        {
            return "LineupShock";
        }

        return "HighVarianceUpset";
    }

    private static List<BiasSliceReport> BuildAllBiasSlices(
        IReadOnlyCollection<PredictionErrorAttribution> attributions,
        DateTime nowUtc)
    {
        if (attributions.Count == 0)
        {
            return [];
        }

        var slices = new List<BiasSliceReport>();

        // 1. Market x League
        foreach (var group in attributions
                     .Where(a => !string.IsNullOrWhiteSpace(a.League))
                     .GroupBy(a => (a.Market, League: a.League.Trim().ToLowerInvariant())))
        {
            slices.Add(BuildSliceReport(
                SliceDimensionMarketLeague,
                $"{group.Key.Market}|{group.Key.League}",
                group.Key.Market,
                group.ToList(),
                allowColdPocket: true,
                nowUtc));
        }

        // 2. Confidence Bands
        foreach (var group in attributions.GroupBy(a => ResolveConfidenceBandKey(a.CalibratedProbability)))
        {
            slices.Add(BuildSliceReport(
                SliceDimensionConfidenceBand,
                group.Key,
                market: null,
                group.ToList(),
                allowColdPocket: true,
                nowUtc));
        }

        // 3. Model vs Bookmaker Disagreement Buckets
        foreach (var group in attributions
                     .Where(a => a.ModelVsBookmakerGap.HasValue)
                     .GroupBy(a => ResolveDisagreementBucketKey(a.ModelVsBookmakerGap!.Value)))
        {
            slices.Add(BuildSliceReport(
                SliceDimensionDisagreementBucket,
                group.Key,
                market: null,
                group.ToList(),
                allowColdPocket: true,
                nowUtc));
        }

        // 4. Risk Auditor Levels
        foreach (var group in attributions.GroupBy(ResolveRiskSliceKey))
        {
            slices.Add(BuildSliceReport(
                SliceDimensionRiskAuditorLevel,
                group.Key,
                market: null,
                group.ToList(),
                allowColdPocket: false,
                nowUtc));
        }

        // 5. Sub-Model Leaderboard
        foreach (var row in BuildLeaderboardRows(attributions))
        {
            slices.Add(new BiasSliceReport
            {
                WindowDays = SliceWindowDays,
                SliceDimension = SliceDimensionSignalLeaderboard,
                SliceKey = row.SignalName,
                Market = null,
                SampleCount = row.SampleCount,
                HitRate = row.HitRate,
                ExpectedProbability = 0.0,
                CalibrationBias = row.MatchedBlendedBrierDelta ?? 0.0,
                BrierScore = row.AverageBrierLoss,
                FlatStakeRoiPercent = null,
                AverageClvPercent = null,
                IsColdPocket = false,
                UpdatedAtUtc = nowUtc
            });
        }

        // 6. Lineup Adjustment Effectiveness
        var lineupRows = attributions.Where(a => a.PreLineupBrierLoss.HasValue).ToList();
        if (lineupRows.Count > 0)
        {
            var preBrier = lineupRows.Average(a => a.PreLineupBrierLoss!.Value);
            var postBrier = lineupRows.Average(a => a.BlendedBrierLoss);
            slices.Add(new BiasSliceReport
            {
                WindowDays = SliceWindowDays,
                SliceDimension = SliceDimensionLineupEffectiveness,
                SliceKey = "ConfirmedLineupDelta",
                Market = null,
                SampleCount = lineupRows.Count,
                HitRate = lineupRows.Average(a => a.OutcomeOccurred ? 1.0 : 0.0),
                ExpectedProbability = preBrier,
                CalibrationBias = preBrier - postBrier, // Positive = lineup adjustment reduced Brier loss
                BrierScore = postBrier,
                FlatStakeRoiPercent = null,
                AverageClvPercent = null,
                IsColdPocket = false,
                UpdatedAtUtc = nowUtc
            });
        }

        return slices;
    }

    private async Task UpdateColdPocketSuppressionsAsync(
        IReadOnlyCollection<BiasSliceReport> slices,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var marketLeagueSlices = slices
            .Where(s => s.SliceDimension == SliceDimensionMarketLeague && s.Market.HasValue)
            .ToList();

        var existingProfiles = await _dbContext.ColdPocketSuppressionProfiles
            .ToListAsync(ct);
        if (marketLeagueSlices.Count == 0 && existingProfiles.All(p => !p.IsSuppressed))
        {
            return;
        }

        var profileByKey = existingProfiles
            .ToDictionary(p => (p.Market, p.League.Trim().ToLowerInvariant()));
        var seenActiveSliceKeys = new HashSet<(PredictionMarket Market, string League)>();
        var promotions = new List<PromotionHistory>();

        foreach (var slice in marketLeagueSlices)
        {
            var separatorIndex = slice.SliceKey.IndexOf('|');
            if (separatorIndex < 0 || separatorIndex >= slice.SliceKey.Length - 1)
            {
                continue;
            }

            var market = slice.Market!.Value;
            var league = slice.SliceKey[(separatorIndex + 1)..].Trim().ToLowerInvariant();
            if (league.Length == 0)
            {
                continue;
            }

            seenActiveSliceKeys.Add((market, league));
            profileByKey.TryGetValue((market, league), out var existing);

            if (slice.IsColdPocket)
            {
                var boost = Math.Round(Math.Clamp((-slice.CalibrationBias) * 0.35, 0.03, 0.05), 4);
                var reason = $"Cold pocket in {league}: n={slice.SampleCount}, Bias={slice.CalibrationBias:+0.0%;-0.0%;0.0%}" +
                             (slice.FlatStakeRoiPercent.HasValue ? $", ROI={slice.FlatStakeRoiPercent.Value:+0.0;-0.0;0.0}%" : string.Empty);

                if (existing is null)
                {
                    existing = new ColdPocketSuppressionProfile
                    {
                        Market = market,
                        League = league,
                        TriggeredAtUtc = nowUtc,
                        CooldownUntilUtc = nowUtc.AddDays(7)
                    };
                    await _dbContext.ColdPocketSuppressionProfiles.AddAsync(existing, ct);
                    profileByKey[(market, league)] = existing;

                    promotions.Add(new PromotionHistory
                    {
                        Market = market,
                        ChangeType = "ColdPocket",
                        PreviousValue = "Normal",
                        NewValue = $"Suppressed ({league})",
                        PreviousNumericValue = 0.0,
                        NewNumericValue = boost,
                        EffectiveAt = nowUtc
                    });
                }
                else if (!existing.IsSuppressed)
                {
                    existing.TriggeredAtUtc = nowUtc;
                    existing.CooldownUntilUtc = nowUtc.AddDays(7);
                    promotions.Add(new PromotionHistory
                    {
                        Market = market,
                        ChangeType = "ColdPocket",
                        PreviousValue = "Normal",
                        NewValue = $"Suppressed ({league})",
                        PreviousNumericValue = 0.0,
                        NewNumericValue = boost,
                        EffectiveAt = nowUtc
                    });
                }

                existing.IsSuppressed = true;
                existing.ThresholdBoost = boost;
                existing.BetslipPenalty = 15.0;
                existing.SampleCount = slice.SampleCount;
                existing.RecentRoiPercent = slice.FlatStakeRoiPercent;
                existing.RecentCalibrationBias = slice.CalibrationBias;
                existing.ConsecutiveHealthyRuns = 0;
                existing.Reason = reason;
                existing.UpdatedAtUtc = nowUtc;
            }
            else if (existing is not null && existing.IsSuppressed)
            {
                // Auto-expire low-volume leagues that dropped below the cold-pocket sample floor once
                // cooldown has elapsed (unless a non-trivial subset n >= 5 is still severely biased).
                var expiredLowVolume = slice.SampleCount < ColdPocketMinimumSamples &&
                                       nowUtc >= existing.CooldownUntilUtc &&
                                       !(slice.SampleCount >= 5 && slice.CalibrationBias < ColdPocketCalibrationBiasFloor);

                var isHealthy = slice.CalibrationBias >= -0.02 &&
                                (!slice.FlatStakeRoiPercent.HasValue || slice.FlatStakeRoiPercent.Value >= 0.0);

                if (expiredLowVolume)
                {
                    var previousBoost = existing.ThresholdBoost;
                    existing.IsSuppressed = false;
                    existing.ThresholdBoost = 0.0;
                    existing.BetslipPenalty = 0.0;
                    existing.Reason = $"Expired after cooldown (low 30d volume n={slice.SampleCount} in {league})";
                    promotions.Add(new PromotionHistory
                    {
                        Market = market,
                        ChangeType = "ColdPocket",
                        PreviousValue = $"Suppressed ({league})",
                        NewValue = "Recovered (expired)",
                        PreviousNumericValue = previousBoost,
                        NewNumericValue = 0.0,
                        EffectiveAt = nowUtc
                    });
                }
                else if (nowUtc >= existing.CooldownUntilUtc && isHealthy)
                {
                    existing.ConsecutiveHealthyRuns++;
                    if (existing.ConsecutiveHealthyRuns >= 2)
                    {
                        var previousBoost = existing.ThresholdBoost;
                        existing.IsSuppressed = false;
                        existing.ThresholdBoost = 0.0;
                        existing.BetslipPenalty = 0.0;
                        existing.Reason = $"Recovered after cooldown ({league})";
                        promotions.Add(new PromotionHistory
                        {
                            Market = market,
                            ChangeType = "ColdPocket",
                            PreviousValue = $"Suppressed ({league})",
                            NewValue = "Recovered",
                            PreviousNumericValue = previousBoost,
                            NewNumericValue = 0.0,
                            EffectiveAt = nowUtc
                        });
                    }
                }
                else if (!isHealthy)
                {
                    existing.ConsecutiveHealthyRuns = 0;
                }

                existing.SampleCount = slice.SampleCount;
                existing.RecentRoiPercent = slice.FlatStakeRoiPercent;
                existing.RecentCalibrationBias = slice.CalibrationBias;
                existing.UpdatedAtUtc = nowUtc;
            }
        }

        // Auto-recover zombie suppressions for leagues that completely dropped out of the 30d window
        // once their 7-day cooldown has elapsed so they do not stay permanently suppressed.
        foreach (var stale in existingProfiles)
        {
            if (!stale.IsSuppressed)
            {
                continue;
            }

            var key = (stale.Market, stale.League.Trim().ToLowerInvariant());
            if (seenActiveSliceKeys.Contains(key) || nowUtc < stale.CooldownUntilUtc)
            {
                continue;
            }

            var previousBoost = stale.ThresholdBoost;
            stale.IsSuppressed = false;
            stale.ThresholdBoost = 0.0;
            stale.BetslipPenalty = 0.0;
            stale.SampleCount = 0;
            stale.RecentRoiPercent = null;
            stale.RecentCalibrationBias = 0.0;
            stale.ConsecutiveHealthyRuns = 0;
            stale.Reason = $"Expired after cooldown (no 30d activity in {stale.League})";
            stale.UpdatedAtUtc = nowUtc;

            promotions.Add(new PromotionHistory
            {
                Market = stale.Market,
                ChangeType = "ColdPocket",
                PreviousValue = $"Suppressed ({stale.League})",
                NewValue = "Recovered (expired)",
                PreviousNumericValue = previousBoost,
                NewNumericValue = 0.0,
                EffectiveAt = nowUtc
            });
        }

        if (promotions.Count > 0)
        {
            await _dbContext.PromotionHistories.AddRangeAsync(promotions, ct);
        }

        await _dbContext.SaveChangesAsync(ct);
    }

    private static BiasSliceReport BuildSliceReport(
        string dimension,
        string sliceKey,
        PredictionMarket? market,
        IReadOnlyList<PredictionErrorAttribution> items,
        bool allowColdPocket,
        DateTime nowUtc)
    {
        var hitRate = items.Average(item => item.OutcomeOccurred ? 1.0 : 0.0);
        var expectedProb = items.Average(item => item.CalibratedProbability);
        var calibrationBias = hitRate - expectedProb;
        var brier = items.Average(item => item.BlendedBrierLoss);

        var oddsItems = items.Where(item => item.PublishDecimalOdds is > 1.0).ToList();
        double? roiPercent = null;
        if (oddsItems.Count >= MinimumPricedSamplesForRoiDisplay)
        {
            var returned = oddsItems.Sum(item => item.OutcomeOccurred ? item.PublishDecimalOdds!.Value : 0.0);
            roiPercent = ((returned - oddsItems.Count) / oddsItems.Count) * 100.0;
        }

        var clvItems = items.Where(item => item.ClvPercent.HasValue).ToList();
        double? avgClvPercent = clvItems.Count > 0
            ? clvItems.Average(item => item.ClvPercent!.Value * 100.0)
            : null;

        var requiredPricedSamplesForRoiColdPocket = calibrationBias >= 0.0
            ? ColdPocketMinimumSamples
            : ColdPocketMinimumPricedSamples;
        var isRoiColdPocket = roiPercent.HasValue &&
                              oddsItems.Count >= requiredPricedSamplesForRoiColdPocket &&
                              roiPercent.Value < ColdPocketRoiFloorPercent;
        var isBiasColdPocket = calibrationBias < ColdPocketCalibrationBiasFloor;
        var isColdPocket = allowColdPocket &&
                           items.Count >= ColdPocketMinimumSamples &&
                           (isRoiColdPocket || isBiasColdPocket);

        return new BiasSliceReport
        {
            WindowDays = SliceWindowDays,
            SliceDimension = dimension,
            SliceKey = sliceKey,
            Market = market,
            SampleCount = items.Count,
            HitRate = hitRate,
            ExpectedProbability = expectedProb,
            CalibrationBias = calibrationBias,
            BrierScore = brier,
            FlatStakeRoiPercent = roiPercent,
            AverageClvPercent = avgClvPercent,
            IsColdPocket = isColdPocket,
            UpdatedAtUtc = nowUtc
        };
    }

    private static List<SubModelLeaderboardRow> BuildLeaderboardRows(IReadOnlyCollection<PredictionErrorAttribution> items)
    {
        var rows = new List<SubModelLeaderboardRow>();

        void AddSignalRow(string name, Func<PredictionErrorAttribution, double?> lossSelector)
        {
            var valid = items
                .Select(item => (item.OutcomeOccurred, Loss: lossSelector(item), item.BlendedBrierLoss))
                .Where(pair => pair.Loss.HasValue)
                .ToList();
            if (valid.Count == 0)
            {
                return;
            }

            var avgLoss = valid.Average(pair => pair.Loss!.Value);
            var matchedBlendedLoss = valid.Average(pair => pair.BlendedBrierLoss);
            double? matchedDelta = string.Equals(name, "Blended", StringComparison.Ordinal)
                ? null
                : Math.Round(avgLoss - matchedBlendedLoss, 4);

            rows.Add(new SubModelLeaderboardRow(
                SignalName: name,
                SampleCount: valid.Count,
                AverageBrierLoss: Math.Round(avgLoss, 4),
                HitRate: Math.Round(valid.Average(pair => pair.OutcomeOccurred ? 1.0 : 0.0), 4),
                MatchedBlendedBrierDelta: matchedDelta));
        }

        AddSignalRow("Blended", item => item.BlendedBrierLoss);
        AddSignalRow("Bookmaker", item => item.BookmakerBrierLoss);
        AddSignalRow("DixonColes", item => item.StatisticalBrierLoss);
        AddSignalRow("ML", item => item.MlBrierLoss);
        AddSignalRow("Calculator", item => item.CalculatorBrierLoss);

        return rows
            .OrderBy(row => row.MatchedBlendedBrierDelta ?? 0.0)
            .ThenBy(row => row.AverageBrierLoss)
            .ToList();
    }

    private async Task ReplaceBiasSliceReportsAsync(
        int windowDays,
        IReadOnlyCollection<BiasSliceReport> slices,
        CancellationToken ct)
    {
        try
        {
            await _dbContext.BiasSliceReports
                .Where(slice => slice.WindowDays == windowDays)
                .ExecuteDeleteAsync(ct);
        }
        catch (InvalidOperationException)
        {
            var existing = await _dbContext.BiasSliceReports
                .Where(slice => slice.WindowDays == windowDays)
                .ToListAsync(ct);
            _dbContext.BiasSliceReports.RemoveRange(existing);
        }

        if (slices.Count > 0)
        {
            await _dbContext.BiasSliceReports.AddRangeAsync(slices, ct);
        }

        await _dbContext.SaveChangesAsync(ct);
    }

    private static string ResolveConfidenceBandKey(double probability)
    {
        return probability switch
        {
            < 0.50 => "<50%",
            < 0.60 => "50-60%",
            < 0.70 => "60-70%",
            < 0.80 => "70-80%",
            < 0.90 => "80-90%",
            _ => "90-100%"
        };
    }

    private static int ResolveConfidenceBandOrder(string sliceKey) =>
        sliceKey switch
        {
            "<50%" => 0,
            "50-60%" => 1,
            "60-70%" => 2,
            "70-80%" => 3,
            "80-90%" => 4,
            "90-100%" => 5,
            _ => 99
        };

    private static string ResolveDisagreementBucketKey(double gap)
    {
        return gap switch
        {
            < -0.05 => "1. ModelBelowBookmaker (<-5%)",
            <= 0.05 => "2. Aligned (-5%..+5%)",
            <= 0.10 => "3. ModerateEdge (+5%..+10%)",
            _ => "4. HighDivergence (>+10%)"
        };
    }

    private static string ResolveRiskSliceKey(PredictionErrorAttribution item)
    {
        if (item.RecommendPublishAtPublish == false)
        {
            return "Blocked (RecommendPublish=false)";
        }

        return (item.RiskLevelAtPublish ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "high" => "High Risk",
            "medium" => "Medium Risk",
            "low" => "Low Risk",
            _ => "Unaudited"
        };
    }

    private static (string Best, string Worst) ResolveBestAndWorstSignals(params (string Name, double? Loss)[] signals)
    {
        var available = signals
            .Where(s => s.Loss.HasValue)
            .OrderBy(s => s.Loss!.Value)
            .ToList();

        if (available.Count == 0)
        {
            return (string.Empty, string.Empty);
        }

        return (available[0].Name, available[^1].Name);
    }

    private static ParsedSignals ParseSignals(ForecastObservation forecast)
    {
        if (string.IsNullOrWhiteSpace(forecast.FeatureContributionsJson) ||
            forecast.FeatureContributionsJson == "{}")
        {
            return default;
        }

        try
        {
            using var document = JsonDocument.Parse(forecast.FeatureContributionsJson);
            var root = document.RootElement;
            var invertBtts = forecast.Market == PredictionMarket.BothTeamsScore &&
                             IsBttsNoOutcome(forecast.PredictedOutcome);

            var bookmaker = ReadSignalProbability(root, "bookmakerSignal", forecast.Market, forecast.PredictedOutcome, invertBtts);
            var calculator = ReadSignalProbability(root, "calculatorSignal", forecast.Market, forecast.PredictedOutcome, invertBtts);
            var statistical = ReadSignalProbability(root, "statisticalSignal", forecast.Market, forecast.PredictedOutcome, invertBtts);

            double? ml = null;
            if (root.TryGetProperty("mlSignal", out var mlElement) &&
                mlElement.ValueKind == JsonValueKind.Number &&
                mlElement.TryGetDouble(out var mlValue) &&
                IsValidSignalProbability(mlValue))
            {
                var resolvedMl = invertBtts ? 1.0 - mlValue : mlValue;
                ml = IsValidSignalProbability(resolvedMl) ? Math.Clamp(resolvedMl, 0.0, 1.0) : null;
            }

            var lineupAdjusted = root.TryGetProperty("lineupAdjusted", out var lineupElem) &&
                                 lineupElem.ValueKind == JsonValueKind.True;
            double? preLineupCalibrated = null;
            if (lineupAdjusted &&
                root.TryGetProperty("preLineupCalibratedProbability", out var preElem) &&
                preElem.ValueKind == JsonValueKind.Number &&
                preElem.TryGetDouble(out var preVal))
            {
                preLineupCalibrated = Math.Clamp(preVal, 0.0, 1.0);
            }

            return new ParsedSignals(bookmaker, calculator, statistical, ml, lineupAdjusted, preLineupCalibrated);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static double? ReadSignalProbability(
        JsonElement root,
        string sectionName,
        PredictionMarket market,
        string predictedOutcome,
        bool invertBtts)
    {
        if (!root.TryGetProperty(sectionName, out var section) || section.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (market == PredictionMarket.DoubleChance)
        {
            return ReadDoubleChanceProbability(section, predictedOutcome);
        }

        var (propertyName, complement) = market switch
        {
            PredictionMarket.BothTeamsScore => ("btts", invertBtts),
            PredictionMarket.Over25Goals => ("over25", false),
            PredictionMarket.Under25Goals => ("under25", false),
            PredictionMarket.Over15Goals => ("over15", false),
            PredictionMarket.Over05HalfTime => ("over05Ht", false),
            PredictionMarket.HomeWin => ("homeWin", false),
            PredictionMarket.AwayWin => ("awayWin", false),
            PredictionMarket.Draw => ("draw", false),
            _ => (string.Empty, false)
        };

        if (propertyName.Length > 0 &&
            section.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out var directProb) &&
            IsValidSignalProbability(directProb))
        {
            var resolved = complement ? 1.0 - directProb : directProb;
            return IsValidSignalProbability(resolved) ? Math.Clamp(resolved, 0.0, 1.0) : null;
        }

        if (market == PredictionMarket.Under25Goals &&
            section.TryGetProperty("over25", out var over25Value) &&
            over25Value.ValueKind == JsonValueKind.Number &&
            over25Value.TryGetDouble(out var over25Prob) &&
            IsValidSignalProbability(over25Prob))
        {
            return Math.Clamp(1.0 - over25Prob, 0.0, 1.0);
        }

        return null;
    }

    private static double? ReadDoubleChanceProbability(JsonElement section, string predictedOutcome)
    {
        var key = predictedOutcome.Trim().ToUpperInvariant() switch
        {
            "1X" or "1/X" => "doubleChance1X",
            "X2" or "X/2" => "doubleChanceX2",
            "12" or "1/2" => "doubleChance12",
            _ => string.Empty
        };

        if (key.Length == 0)
        {
            return null;
        }

        if (section.TryGetProperty(key, out var direct) &&
            direct.ValueKind == JsonValueKind.Number &&
            direct.TryGetDouble(out var directProb) &&
            IsValidSignalProbability(directProb))
        {
            return Math.Clamp(directProb, 0.0, 1.0);
        }

        var home = ReadValidProbability(section, "homeWin");
        var draw = ReadValidProbability(section, "draw");
        var away = ReadValidProbability(section, "awayWin");

        return key switch
        {
            "doubleChance1X" when home.HasValue && draw.HasValue => Math.Clamp(home.Value + draw.Value, 0.0, 1.0),
            "doubleChanceX2" when away.HasValue && draw.HasValue => Math.Clamp(away.Value + draw.Value, 0.0, 1.0),
            "doubleChance12" when home.HasValue && away.HasValue => Math.Clamp(home.Value + away.Value, 0.0, 1.0),
            _ => null
        };
    }

    private static bool IsValidSignalProbability(double value) =>
        !double.IsNaN(value) &&
        !double.IsInfinity(value) &&
        value > MinValidSignalProbability &&
        value < MaxValidSignalProbability;

    private static double? ReadValidProbability(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var prop) &&
               prop.ValueKind == JsonValueKind.Number &&
               prop.TryGetDouble(out var val) &&
               IsValidSignalProbability(val)
            ? val
            : null;
    }

    private async Task<int> RepairCorruptedSignalAttributionsAsync(DateOnly sliceStart, CancellationToken ct)
    {
        var corrupted = await _dbContext.PredictionErrorAttributions
            .Where(item =>
                item.MatchLocalDate >= sliceStart &&
                ((item.StatisticalProbability != null && (item.StatisticalProbability <= MinValidSignalProbability || item.StatisticalProbability >= MaxValidSignalProbability)) ||
                 (item.BookmakerProbability != null && (item.BookmakerProbability <= MinValidSignalProbability || item.BookmakerProbability >= MaxValidSignalProbability)) ||
                 (item.CalculatorProbability != null && (item.CalculatorProbability <= MinValidSignalProbability || item.CalculatorProbability >= MaxValidSignalProbability)) ||
                 (item.MlProbability != null && (item.MlProbability <= MinValidSignalProbability || item.MlProbability >= MaxValidSignalProbability))))
            .ToListAsync(ct);

        if (corrupted.Count == 0)
        {
            return 0;
        }

        var forecastIds = corrupted.Select(item => item.ForecastObservationId).Distinct().ToList();
        var forecastsById = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(forecast => forecastIds.Contains(forecast.Id))
            .ToDictionaryAsync(forecast => forecast.Id, ct);

        foreach (var row in corrupted)
        {
            var outcomeValue = row.OutcomeOccurred ? 1.0 : 0.0;
            if (forecastsById.TryGetValue(row.ForecastObservationId, out var forecast))
            {
                var signals = ParseSignals(forecast);
                row.BookmakerProbability = signals.Bookmaker;
                row.CalculatorProbability = signals.Calculator;
                row.StatisticalProbability = signals.Statistical;
                row.MlProbability = signals.Ml;
            }
            else
            {
                if (row.StatisticalProbability.HasValue && !IsValidSignalProbability(row.StatisticalProbability.Value))
                    row.StatisticalProbability = null;
                if (row.BookmakerProbability.HasValue && !IsValidSignalProbability(row.BookmakerProbability.Value))
                    row.BookmakerProbability = null;
                if (row.CalculatorProbability.HasValue && !IsValidSignalProbability(row.CalculatorProbability.Value))
                    row.CalculatorProbability = null;
                if (row.MlProbability.HasValue && !IsValidSignalProbability(row.MlProbability.Value))
                    row.MlProbability = null;
            }

            row.BookmakerBrierLoss = row.BookmakerProbability.HasValue ? Math.Pow(row.BookmakerProbability.Value - outcomeValue, 2) : null;
            row.CalculatorBrierLoss = row.CalculatorProbability.HasValue ? Math.Pow(row.CalculatorProbability.Value - outcomeValue, 2) : null;
            row.StatisticalBrierLoss = row.StatisticalProbability.HasValue ? Math.Pow(row.StatisticalProbability.Value - outcomeValue, 2) : null;
            row.MlBrierLoss = row.MlProbability.HasValue ? Math.Pow(row.MlProbability.Value - outcomeValue, 2) : null;
            row.ModelVsBookmakerGap = row.BookmakerProbability.HasValue
                ? row.CalibratedProbability - row.BookmakerProbability.Value
                : null;

            var (bestSignal, worstSignal) = ResolveBestAndWorstSignals(
                ("Bookmaker", row.BookmakerBrierLoss),
                ("Calculator", row.CalculatorBrierLoss),
                ("DixonColes", row.StatisticalBrierLoss),
                ("ML", row.MlBrierLoss));
            row.BestSignalName = bestSignal;
            row.WorstSignalName = worstSignal;
            row.PrimaryFailureTag = ClassifyPrimaryFailureTag(
                outcomeOccurred: row.OutcomeOccurred,
                riskLevel: row.RiskLevelAtPublish,
                recommendPublish: row.RecommendPublishAtPublish,
                clvPercent: row.ClvPercent,
                modelVsBookmakerGap: row.ModelVsBookmakerGap,
                blendedLoss: row.BlendedBrierLoss,
                bookmakerLoss: row.BookmakerBrierLoss,
                statisticalLoss: row.StatisticalBrierLoss,
                mlLoss: row.MlBrierLoss,
                hasStatisticalSignal: row.StatisticalProbability.HasValue,
                lineupAdjusted: row.LineupAdjustedAtPublish);
        }

        await _dbContext.SaveChangesAsync(ct);
        _logger.LogInformation("Repaired {Count} error attribution row(s) with uninitialized 0/1 sub-signal defaults.", corrupted.Count);
        return corrupted.Count;
    }

    private async Task<int> BackfillMissingOddsAsync(DateOnly sliceStart, CancellationToken ct)
    {
        var missingOddsRows = await _dbContext.PredictionErrorAttributions
            .Where(item =>
                item.MatchLocalDate >= sliceStart &&
                (item.PublishDecimalOdds == null || item.CloseDecimalOdds == null))
            .ToListAsync(ct);

        if (missingOddsRows.Count == 0)
        {
            return 0;
        }

        var fixtureKeys = missingOddsRows
            .Select(item => item.FixtureKey)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (fixtureKeys.Count == 0)
        {
            return 0;
        }

        var predictions = await _dbContext.Predictions
            .AsNoTracking()
            .Where(p => fixtureKeys.Contains(p.FixtureKey))
            .Select(p => new { p.Id, p.FixtureKey, p.PredictionCategory, p.PredictedOutcome })
            .ToListAsync(ct);

        if (predictions.Count == 0)
        {
            return 0;
        }

        var predictionById = predictions.ToDictionary(p => p.Id);
        var predictionIds = predictions.Select(p => p.Id).ToList();
        var oddsSnapshots = await _dbContext.PredictionOddsSnapshots
            .AsNoTracking()
            .Where(s =>
                predictionIds.Contains(s.PredictionId) &&
                s.DecimalOdds > 1.0 &&
                (s.SnapshotKind == PredictionOddsSnapshotKind.Publish || s.SnapshotKind == PredictionOddsSnapshotKind.Close))
            .ToListAsync(ct);

        if (oddsSnapshots.Count == 0)
        {
            return 0;
        }

        var publishByFixtureMarket = oddsSnapshots
            .Where(s => s.SnapshotKind == PredictionOddsSnapshotKind.Publish && predictionById.ContainsKey(s.PredictionId))
            .GroupBy(s =>
            {
                var p = predictionById[s.PredictionId];
                return BuildFixtureMarketKey(p.FixtureKey, p.PredictionCategory, p.PredictedOutcome);
            }, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(s => s.CapturedAtUtc).First().DecimalOdds, StringComparer.OrdinalIgnoreCase);

        var closeByFixtureMarket = oddsSnapshots
            .Where(s => s.SnapshotKind == PredictionOddsSnapshotKind.Close && predictionById.ContainsKey(s.PredictionId))
            .GroupBy(s =>
            {
                var p = predictionById[s.PredictionId];
                return BuildFixtureMarketKey(p.FixtureKey, p.PredictionCategory, p.PredictedOutcome);
            }, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.CapturedAtUtc).First().DecimalOdds, StringComparer.OrdinalIgnoreCase);

        var updatedCount = 0;
        foreach (var row in missingOddsRows)
        {
            var key = BuildFixtureMarketKey(row.FixtureKey, row.Market.ToCategory(), row.PredictedOutcome);
            var changed = false;

            if (!row.PublishDecimalOdds.HasValue && publishByFixtureMarket.TryGetValue(key, out var siblingPub))
            {
                row.PublishDecimalOdds = siblingPub;
                changed = true;
            }

            if (!row.CloseDecimalOdds.HasValue && closeByFixtureMarket.TryGetValue(key, out var siblingCls))
            {
                row.CloseDecimalOdds = siblingCls;
                changed = true;
            }

            if (!changed)
            {
                continue;
            }

            row.ClvPercent = BetPricingMath.CalculateClosingLineValuePercent(row.PublishDecimalOdds, row.CloseDecimalOdds);
            row.PrimaryFailureTag = ClassifyPrimaryFailureTag(
                outcomeOccurred: row.OutcomeOccurred,
                riskLevel: row.RiskLevelAtPublish,
                recommendPublish: row.RecommendPublishAtPublish,
                clvPercent: row.ClvPercent,
                modelVsBookmakerGap: row.ModelVsBookmakerGap,
                blendedLoss: row.BlendedBrierLoss,
                bookmakerLoss: row.BookmakerBrierLoss,
                statisticalLoss: row.StatisticalBrierLoss,
                mlLoss: row.MlBrierLoss,
                hasStatisticalSignal: row.StatisticalProbability.HasValue,
                lineupAdjusted: row.LineupAdjustedAtPublish);
            updatedCount++;
        }

        if (updatedCount > 0)
        {
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Backfilled sibling-revision publish/close odds on {Count} error attribution row(s).", updatedCount);
        }

        return updatedCount;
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

    private static string BuildPredictionLookupKey(Guid runId, string fixtureKey, string category, string outcome) =>
        $"{runId}|{fixtureKey.Trim()}|{category.Trim()}|{outcome.Trim()}";

    private static string BuildFixtureMarketKey(string fixtureKey, string category, string outcome) =>
        $"{fixtureKey.Trim()}|{category.Trim()}|{outcome.Trim()}";

    private readonly record struct ParsedSignals(
        double? Bookmaker,
        double? Calculator,
        double? Statistical,
        double? Ml,
        bool LineupAdjusted,
        double? PreLineupCalibratedProbability);
}
