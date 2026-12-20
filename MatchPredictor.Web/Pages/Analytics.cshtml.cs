using System.Globalization;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Utils;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Web.Pages;

public class AnalyticsModel : PageModel
{
    private readonly IAnalyticsQueries _analyticsQueries;
    private readonly IForecastEvaluationService _forecastEvaluationService;
    private readonly PredictionSettings _settings;

    public string DefaultTabId { get; private set; } = "7days";
    public AnalyticsStats TodayStats { get; set; } = new();
    public AnalyticsStats YesterdayStats { get; set; } = new();
    public AnalyticsStats Last3DaysStats { get; set; } = new();
    public AnalyticsStats Last7DaysStats { get; set; } = new();
    public AnalyticsLiveConfigSnapshot CurrentLiveConfig { get; set; } = new();
    public IReadOnlyDictionary<PredictionMarket, BetaCalibrationProfile> BetaProfiles { get; private set; }
        = new Dictionary<PredictionMarket, BetaCalibrationProfile>();
    public IReadOnlyDictionary<PredictionMarket, IsotonicCalibrationProfile> IsotonicProfiles { get; private set; }
        = new Dictionary<PredictionMarket, IsotonicCalibrationProfile>();
    public IReadOnlyList<HistoricalBacktestSummary> BacktestTrend { get; private set; } = [];
    public int TotalBacktestRuns { get; private set; }
    public IReadOnlyList<MarketMlModelProfile> MarketMlProfiles { get; private set; } = [];
    public IReadOnlyList<DisagreementShrinkageProfile> ShrinkageProfiles { get; private set; } = [];
    public FeatureDriftSnapshot? LatestFeatureDrift { get; private set; }
    public SelfAwarenessSummaryDto? SelfAwarenessSummary { get; private set; }
    public TipsterEpisodicMemoryDto? TipsterMemory { get; private set; }
    public MlXgFeatureReadinessResult? XgFeatureReadiness { get; private set; }
    public Over05HalfTimeReadinessResult? Over05HalfTimeReadiness { get; private set; }

    public AnalyticsModel(
        IAnalyticsQueries analyticsQueries,
        IForecastEvaluationService forecastEvaluationService,
        IOptions<PredictionSettings> options)
    {
        _analyticsQueries = analyticsQueries;
        _forecastEvaluationService = forecastEvaluationService;
        _settings = options.Value;
    }

    public async Task OnGetAsync()
    {
        await LoadAnalyticsDataAsync();
    }

    public static string BuildCurvePoints(IEnumerable<ReliabilityCurvePoint> points)
    {
        return string.Join(
            " ",
            points.Select(point =>
                $"{CurveX(point).ToString("F2", CultureInfo.InvariantCulture)},{CurveY(point).ToString("F2", CultureInfo.InvariantCulture)}"));
    }

    public static double CurveX(ReliabilityCurvePoint point) => point.AveragePredictedProbability * 100.0;

    public static double CurveY(ReliabilityCurvePoint point) => 100.0 - (point.ObservedFrequency * 100.0);

    public static IReadOnlyList<FeatureContributionItem> SelectDisplayContributions(
        ForecastFeatureDiagnostic diagnostic,
        int maxCount = 5)
    {
        if (diagnostic.Contributions.Count == 0 || maxCount <= 0)
        {
            return [];
        }

        var preferredLabels = ResolvePreferredContributionLabels(diagnostic.Market, diagnostic.PredictedOutcome);
        var selected = new List<FeatureContributionItem>(maxCount);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(FeatureContributionItem item)
        {
            if (selected.Count >= maxCount)
            {
                return;
            }

            var key = $"{item.Group}:{item.Label}";
            if (seen.Add(key))
            {
                selected.Add(item);
            }
        }

        var nonNull = diagnostic.Contributions.Where(c => c.Value.HasValue).ToList();
        var groupPriority = new[] { "Model", "Bookmaker", "Statistical", "Calculator", "Market" };

        void AddMatchingLabel(string label)
        {
            foreach (var group in groupPriority)
            {
                foreach (var item in nonNull.Where(c =>
                             string.Equals(c.Group, group, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(c.Label, label, StringComparison.OrdinalIgnoreCase)))
                {
                    TryAdd(item);
                }
            }
        }

        // 1. Prioritize signals directly matching the primary market label across Model / Bookmaker / Statistical / Market.
        if (preferredLabels.Length > 0)
        {
            AddMatchingLabel(preferredLabels[0]);
        }

        // 2. Include ML signal explicitly whenever present for this forecast before secondary companion markets.
        foreach (var mlItem in nonNull.Where(c => string.Equals(c.Group, "ML", StringComparison.OrdinalIgnoreCase)))
        {
            TryAdd(mlItem);
        }

        // 3. Add secondary companion market labels (e.g., over15 / over25 for Over 0.5 HT).
        for (var i = 1; i < preferredLabels.Length; i++)
        {
            AddMatchingLabel(preferredLabels[i]);
        }

        // 2. Fill remaining slots with other non-null market/source context signals.
        foreach (var item in nonNull)
        {
            TryAdd(item);
        }

        // 3. Final fallback if fewer than maxCount non-null items existed.
        foreach (var item in diagnostic.Contributions)
        {
            TryAdd(item);
        }

        return selected;
    }

    private static string[] ResolvePreferredContributionLabels(PredictionMarket market, string? predictedOutcome) =>
        market switch
        {
            PredictionMarket.BothTeamsScore => ["btts", "bttsYes"],
            PredictionMarket.Over25Goals => ["over25"],
            PredictionMarket.Under25Goals => ["under25", "over25"],
            PredictionMarket.HomeWin => ["homeWin"],
            PredictionMarket.AwayWin => ["awayWin"],
            PredictionMarket.Draw => ["draw"],
            PredictionMarket.Over15Goals => ["over15", "over25"],
            PredictionMarket.Over05HalfTime => ["over05Ht", "over15", "over25"],
            PredictionMarket.DoubleChance => (predictedOutcome ?? string.Empty).Trim().ToUpperInvariant() switch
            {
                "1X" => ["doubleChance1X", "homeWin", "draw"],
                "X2" => ["doubleChanceX2", "awayWin", "draw"],
                "12" => ["doubleChance12", "homeWin", "awayWin"],
                _ => ["doubleChance1X", "doubleChanceX2", "doubleChance12"]
            },
            _ => ["homeWin", "draw", "awayWin", "over25", "bttsYes"]
        };

    private async Task LoadAnalyticsDataAsync()
    {
        var today = DateOnly.FromDateTime(DateTimeProvider.GetLocalTime());
        var dateSetToday = new HashSet<DateOnly>([today]);
        var dateSetYesterday = new HashSet<DateOnly>([today.AddDays(-1)]);
        var dateSetLast3 = Enumerable.Range(0, 3).Select(i => today.AddDays(-i)).ToHashSet();
        var dateSetLast7 = Enumerable.Range(0, 7).Select(i => today.AddDays(-i)).ToHashSet();

        var snapshot = await _analyticsQueries.GetSnapshotAsync(dateSetLast7, DateTime.UtcNow.AddDays(-7));

        var last7Predictions = snapshot.Predictions;
        var last7Forecasts = snapshot.Forecasts;
        var last7OddsSnapshots = snapshot.OddsSnapshots;
        var oddsSnapshotsByPrediction = last7OddsSnapshots
            .GroupBy(oddsSnapshot => oddsSnapshot.PredictionId)
            .ToDictionary(group => group.Key, group => group.ToList());

        var thresholdProfiles = snapshot.ThresholdProfiles;
        var betaProfiles = snapshot.BetaProfiles;
        var recentPromotionHistory = snapshot.RecentPromotionHistory;
        BetaProfiles = betaProfiles;
        IsotonicProfiles = snapshot.IsotonicProfiles;
        BacktestTrend = snapshot.BacktestTrend;
        TotalBacktestRuns = snapshot.TotalBacktestRuns > 0 ? snapshot.TotalBacktestRuns : snapshot.BacktestTrend.Count;
        MarketMlProfiles = snapshot.MarketMlProfiles;
        ShrinkageProfiles = snapshot.ShrinkageProfiles;
        LatestFeatureDrift = snapshot.LatestFeatureDrift;
        SelfAwarenessSummary = snapshot.SelfAwarenessSummary;
        TipsterMemory = snapshot.TipsterMemory;
        XgFeatureReadiness = snapshot.XgFeatureReadiness;
        Over05HalfTimeReadiness = snapshot.Over05HalfTimeReadiness;

        List<PredictionOddsSnapshot> SnapshotsFor(IEnumerable<Prediction> windowPredictions) =>
            windowPredictions
                .Where(prediction => oddsSnapshotsByPrediction.ContainsKey(prediction.Id))
                .SelectMany(prediction => oddsSnapshotsByPrediction[prediction.Id])
                .ToList();

        var todayPredictions = last7Predictions.Where(prediction => dateSetToday.Contains(prediction.MatchLocalDate)).ToList();
        TodayStats = _forecastEvaluationService.CalculateStats(
            todayPredictions,
            last7Forecasts.Where(forecast => dateSetToday.Contains(forecast.MatchLocalDate)),
            SnapshotsFor(todayPredictions));
        EnrichForecastStats(TodayStats, thresholdProfiles, betaProfiles, IsotonicProfiles);
        TodayStats.PromotionTimeline = BuildPromotionTimeline(recentPromotionHistory, dateSetToday);

        var yesterdayPredictions = last7Predictions.Where(prediction => dateSetYesterday.Contains(prediction.MatchLocalDate)).ToList();
        YesterdayStats = _forecastEvaluationService.CalculateStats(
            yesterdayPredictions,
            last7Forecasts.Where(forecast => dateSetYesterday.Contains(forecast.MatchLocalDate)),
            SnapshotsFor(yesterdayPredictions));
        EnrichForecastStats(YesterdayStats, thresholdProfiles, betaProfiles, IsotonicProfiles);
        YesterdayStats.PromotionTimeline = BuildPromotionTimeline(recentPromotionHistory, dateSetYesterday);

        var last3Predictions = last7Predictions.Where(prediction => dateSetLast3.Contains(prediction.MatchLocalDate)).ToList();
        Last3DaysStats = _forecastEvaluationService.CalculateStats(
            last3Predictions,
            last7Forecasts.Where(forecast => dateSetLast3.Contains(forecast.MatchLocalDate)),
            SnapshotsFor(last3Predictions));
        EnrichForecastStats(Last3DaysStats, thresholdProfiles, betaProfiles, IsotonicProfiles);
        Last3DaysStats.PromotionTimeline = BuildPromotionTimeline(recentPromotionHistory, dateSetLast3);

        Last7DaysStats = _forecastEvaluationService.CalculateStats(last7Predictions, last7Forecasts, last7OddsSnapshots);
        EnrichForecastStats(Last7DaysStats, thresholdProfiles, betaProfiles, IsotonicProfiles);
        Last7DaysStats.PromotionTimeline = BuildPromotionTimeline(recentPromotionHistory, dateSetLast7);

        CurrentLiveConfig = BuildLiveConfigSnapshot(
            thresholdProfiles,
            betaProfiles,
            IsotonicProfiles,
            recentPromotionHistory,
            DateTimeProvider.GetLocalTime(),
            snapshot.LatestExcelFeedLog,
            snapshot.LatestBetslipMatchRateLog,
            snapshot.LatestSettlementMatchRateLog,
            snapshot.BacktestTrend.FirstOrDefault(),
            Last7DaysStats.BettingPerformance);

        DefaultTabId = SelectDefaultTab();
    }

    private void EnrichForecastStats(
        AnalyticsStats stats,
        IReadOnlyDictionary<PredictionMarket, ThresholdProfile> thresholdProfiles,
        IReadOnlyDictionary<PredictionMarket, BetaCalibrationProfile> betaProfiles,
        IReadOnlyDictionary<PredictionMarket, IsotonicCalibrationProfile> isotonicProfiles)
    {
        foreach (var marketStat in stats.ForecastMarketStats)
        {
            var fallbackThreshold = GetFallbackThreshold(marketStat.Market);
            marketStat.FallbackThreshold = fallbackThreshold;
            marketStat.ActiveThreshold = fallbackThreshold;
            marketStat.ThresholdSource = "Configured";
            marketStat.ActiveCalibrator = marketStat.Market == PredictionMarket.DoubleChance ? "1X2-Derived" : "Bucket";

            if (thresholdProfiles.TryGetValue(marketStat.Market, out var thresholdProfile))
            {
                marketStat.ActiveThreshold = thresholdProfile.IsPromoted ? thresholdProfile.Threshold : fallbackThreshold;
                marketStat.ThresholdSource = thresholdProfile.IsPromoted ? "Tuned" : "Configured";
                marketStat.ThresholdSampleCount = thresholdProfile.SampleCount;
                marketStat.ThresholdHitRate = thresholdProfile.HitRate;
                marketStat.ThresholdPublishedPerWeek = thresholdProfile.PublishedPerWeek;
                marketStat.ThresholdBrierScore = thresholdProfile.BrierScore;
                marketStat.ThresholdLastUpdated = thresholdProfile.LastUpdated;
            }

            if (marketStat.Market == PredictionMarket.DoubleChance)
            {
                continue;
            }

            if (betaProfiles.TryGetValue(marketStat.Market, out var betaProfile))
            {
                marketStat.BetaBaselineBrierScore = betaProfile.BaselineBrierScore;
                marketStat.BetaValidationBrierScore = betaProfile.ValidationBrierScore;
                marketStat.BetaImprovement = betaProfile.Improvement;
                marketStat.BetaRecommended = betaProfile.IsRecommended;
                marketStat.BetaTrainingSampleCount = betaProfile.TrainingSampleCount;
                marketStat.BetaValidationSampleCount = betaProfile.ValidationSampleCount;
                marketStat.BetaLastUpdated = betaProfile.LastUpdated;
            }

            if (isotonicProfiles.TryGetValue(marketStat.Market, out var isotonicProfile) && isotonicProfile.IsRecommended)
            {
                marketStat.ActiveCalibrator = "Isotonic";
            }
            else if (betaProfiles.TryGetValue(marketStat.Market, out var beta) && beta.IsRecommended)
            {
                marketStat.ActiveCalibrator = "Beta";
            }
        }
    }

    private string SelectDefaultTab()
    {
        if (HasWindowActivity(TodayStats))
            return "today";

        if (HasWindowActivity(YesterdayStats))
            return "yesterday";

        if (HasWindowActivity(Last3DaysStats))
            return "3days";

        return "7days";
    }

    // Published Picks is the landing mode, so the shared date tab follows published-card activity.
    private static bool HasWindowActivity(AnalyticsStats stats) =>
        stats.TotalPredictions > 0;

    private AnalyticsLiveConfigSnapshot BuildLiveConfigSnapshot(
        IReadOnlyDictionary<PredictionMarket, ThresholdProfile> thresholdProfiles,
        IReadOnlyDictionary<PredictionMarket, BetaCalibrationProfile> betaProfiles,
        IReadOnlyDictionary<PredictionMarket, IsotonicCalibrationProfile> isotonicProfiles,
        IReadOnlyList<PromotionHistory> recentPromotionHistory,
        DateTime generatedAtLocal,
        ScrapingLog? excelFeedLog,
        ScrapingLog? betslipMatchRateLog,
        ScrapingLog? settlementMatchRateLog,
        HistoricalBacktestSummary? latestBacktest,
        BettingPerformanceStats bettingPerformance)
    {
        var markets = Enum.GetValues<PredictionMarket>()
            .Where(market => market != PredictionMarket.StraightWin)
            .OrderBy(market => market)
            .Select(market =>
            {
                var fallbackThreshold = GetFallbackThreshold(market);
                thresholdProfiles.TryGetValue(market, out var thresholdProfile);
                var isDerivedMarket = market == PredictionMarket.DoubleChance;
                BetaCalibrationProfile? betaProfile = null;
                IsotonicCalibrationProfile? isotonicProfile = null;
                if (!isDerivedMarket)
                {
                    betaProfiles.TryGetValue(market, out betaProfile);
                    isotonicProfiles.TryGetValue(market, out isotonicProfile);
                }

                var activeCalibrator = isDerivedMarket
                    ? "1X2-Derived"
                    : isotonicProfile?.IsRecommended == true
                        ? "Isotonic"
                        : (betaProfile?.IsRecommended == true ? "Beta" : "Bucket");

                return new LiveMarketConfigStat
                {
                    Market = market,
                    MarketName = market.ToDisplayName(),
                    FallbackThreshold = fallbackThreshold,
                    ActiveThreshold = thresholdProfile?.IsPromoted == true ? thresholdProfile.Threshold : fallbackThreshold,
                    ThresholdSource = thresholdProfile?.IsPromoted == true ? "Tuned" : "Configured",
                    ThresholdSampleCount = thresholdProfile?.SampleCount ?? 0,
                    ThresholdHitRate = thresholdProfile?.HitRate ?? 0.0,
                    ThresholdPublishedPerWeek = thresholdProfile?.PublishedPerWeek ?? 0.0,
                    ThresholdBrierScore = thresholdProfile?.BrierScore ?? 0.0,
                    ThresholdLastUpdated = thresholdProfile?.LastUpdated,
                    ActiveCalibrator = activeCalibrator,
                    BetaBaselineBrierScore = betaProfile?.BaselineBrierScore,
                    BetaValidationBrierScore = betaProfile?.ValidationBrierScore,
                    BetaImprovement = betaProfile?.Improvement,
                    BetaRecommended = betaProfile?.IsRecommended ?? false,
                    BetaTrainingSampleCount = betaProfile?.TrainingSampleCount,
                    BetaValidationSampleCount = betaProfile?.ValidationSampleCount,
                    BetaLastUpdated = betaProfile?.LastUpdated,
                    IsotonicBaselineBrierScore = isotonicProfile?.BaselineBrierScore,
                    IsotonicValidationBrierScore = isotonicProfile?.ValidationBrierScore,
                    IsotonicImprovement = isotonicProfile?.Improvement,
                    IsotonicRecommended = isotonicProfile?.IsRecommended ?? false,
                    IsotonicTrainingSampleCount = isotonicProfile?.TrainingSampleCount,
                    IsotonicValidationSampleCount = isotonicProfile?.ValidationSampleCount,
                    IsotonicLastUpdated = isotonicProfile?.LastUpdated
                };
            })
            .ToList();

        const int liveConfigLookbackDays = 3;
        var timelineStartDate = DateOnly.FromDateTime(generatedAtLocal.Date.AddDays(-(liveConfigLookbackDays - 1)));
        var liveConfigTimelineDates = recentPromotionHistory
            .Select(history => DateOnly.FromDateTime(DateTimeProvider.ConvertUtcToLocal(history.EffectiveAt)))
            .Where(date => date >= timelineStartDate)
            .ToHashSet();

        // BettingPerformance ROI/CLV are stored as fractions (0.05 = 5%).
        var suppressed = bettingPerformance.Markets
            .Where(market =>
                market.SettledBetCount >= 20 &&
                (market.RoiPercent < -0.05 ||
                 (market.ClosingLineSamples >= 20 && market.AverageClosingLineValuePercent < -0.02)))
            .Select(market =>
            {
                var reasons = new List<string>();
                if (market.RoiPercent < -0.05)
                {
                    reasons.Add($"ROI {market.RoiPercent * 100:F1}%");
                }

                if (market.ClosingLineSamples >= 20 && market.AverageClosingLineValuePercent < -0.02)
                {
                    reasons.Add($"CLV {market.AverageClosingLineValuePercent * 100:F1}%");
                }

                return $"{market.MarketName} ({string.Join(", ", reasons)})";
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name)
            .ToList();

        return new AnalyticsLiveConfigSnapshot
        {
            GeneratedAtLocal = generatedAtLocal,
            Markets = markets,
            PromotionTimeline = BuildPromotionTimeline(
                recentPromotionHistory,
                liveConfigTimelineDates)
                .Take(18)
                .ToList(),
            OpsQuality = new OpsQualitySnapshot
            {
                ExcelFeedStatus = excelFeedLog?.Status ?? "Unknown",
                ExcelFeedMessage = excelFeedLog?.Message ?? "No excel-feed-quality log yet.",
                ExcelFeedCheckedAtUtc = excelFeedLog?.Timestamp,
                BetslipMatchRateStatus = betslipMatchRateLog?.Status ?? "Unknown",
                BetslipMatchRateMessage = betslipMatchRateLog?.Message ?? "No betslip match-rate log yet.",
                BetslipMatchRateCheckedAtUtc = betslipMatchRateLog?.Timestamp,
                SettlementMatchRateStatus = settlementMatchRateLog?.Status ?? "Unknown",
                SettlementMatchRateMessage = settlementMatchRateLog?.Message ?? "No settlement match-rate log yet.",
                SettlementMatchRateCheckedAtUtc = settlementMatchRateLog?.Timestamp,
                LatestStakeableRoiPercent = latestBacktest?.StakeableFlatStakeRoiPercent,
                LatestAverageClvPercent = latestBacktest?.StakeableAverageClvPercent,
                SuppressedMarkets = suppressed
            }
        };
    }

    private static List<PromotionTimelineItem> BuildPromotionTimeline(
        IEnumerable<PromotionHistory> promotionHistory,
        IReadOnlySet<DateOnly> localDates)
    {
        return promotionHistory
            .Where(history =>
                history.Market != PredictionMarket.StraightWin &&
                localDates.Contains(DateOnly.FromDateTime(DateTimeProvider.ConvertUtcToLocal(history.EffectiveAt))))
            .OrderByDescending(history => history.EffectiveAt)
            .Select(history =>
            {
                var localTime = DateTimeProvider.ConvertUtcToLocal(history.EffectiveAt);
                return new PromotionTimelineItem
                {
                    EffectiveAt = localTime,
                    MarketName = history.Market.ToDisplayName(),
                    ChangeType = history.ChangeType,
                    Summary = BuildTimelineSummary(history),
                    Detail = BuildTimelineDetail(history),
                    Improvement = history.Improvement
                };
            })
            .ToList();
    }

    private static string BuildTimelineSummary(PromotionHistory history)
    {
        if (history.ChangeType == "Threshold")
        {
            return $"{history.PreviousValue} {FormatNumeric(history.PreviousNumericValue)} -> {history.NewValue} {FormatNumeric(history.NewNumericValue)}";
        }

        return $"{history.PreviousValue} -> {history.NewValue}";
    }

    private static string BuildTimelineDetail(PromotionHistory history)
    {
        if (history.ChangeType == "ColdPocket")
        {
            if (history.NewNumericValue is > 0)
            {
                return $"Threshold boost +{history.NewNumericValue.Value:F2}, betslip penalty 15 (7d cooldown)";
            }

            if (history.PreviousNumericValue is > 0)
            {
                return $"Cleared +{history.PreviousNumericValue.Value:F2} threshold boost after cooldown";
            }

            return "League cold-pocket state updated";
        }

        if (history.Improvement.HasValue)
        {
            return $"Delta {history.Improvement.Value:+0.000;-0.000;0.000}";
        }

        if (history.BaselineScore.HasValue && history.CandidateScore.HasValue)
        {
            return $"Base {history.BaselineScore.Value:F3}, New {history.CandidateScore.Value:F3}";
        }

        return "State change recorded";
    }

    private static string FormatNumeric(double? value)
    {
        return value.HasValue ? value.Value.ToString("F2") : "--";
    }

    private double GetFallbackThreshold(PredictionMarket market) =>
        _settings.ResolveFallbackThreshold(market);
}
