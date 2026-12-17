using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatchPredictor.Web.Services;

public sealed class AnalyticsDataSnapshot
{
    public IReadOnlyList<Prediction> Predictions { get; init; } = [];
    public IReadOnlyList<ForecastObservation> Forecasts { get; init; } = [];
    public IReadOnlyList<PredictionOddsSnapshot> OddsSnapshots { get; init; } = [];
    public IReadOnlyDictionary<PredictionMarket, ThresholdProfile> ThresholdProfiles { get; init; }
        = new Dictionary<PredictionMarket, ThresholdProfile>();
    public IReadOnlyDictionary<PredictionMarket, BetaCalibrationProfile> BetaProfiles { get; init; }
        = new Dictionary<PredictionMarket, BetaCalibrationProfile>();
    public IReadOnlyDictionary<PredictionMarket, IsotonicCalibrationProfile> IsotonicProfiles { get; init; }
        = new Dictionary<PredictionMarket, IsotonicCalibrationProfile>();
    public IReadOnlyList<HistoricalBacktestSummary> BacktestTrend { get; init; } = [];
    public int TotalBacktestRuns { get; init; }
    public IReadOnlyList<MarketMlModelProfile> MarketMlProfiles { get; init; } = [];
    public IReadOnlyList<DisagreementShrinkageProfile> ShrinkageProfiles { get; init; } = [];
    public IReadOnlyList<PromotionHistory> RecentPromotionHistory { get; init; } = [];
    public ScrapingLog? LatestExcelFeedLog { get; init; }
    public ScrapingLog? LatestBetslipMatchRateLog { get; init; }
    public ScrapingLog? LatestSettlementMatchRateLog { get; init; }
    public FeatureDriftSnapshot? LatestFeatureDrift { get; init; }
    public SelfAwarenessSummaryDto? SelfAwarenessSummary { get; init; }
    public TipsterEpisodicMemoryDto? TipsterMemory { get; init; }
    public MlXgFeatureReadinessResult? XgFeatureReadiness { get; init; }
    public Over05HalfTimeReadinessResult? Over05HalfTimeReadiness { get; init; }
}

public interface IAnalyticsQueries
{
    Task<AnalyticsDataSnapshot> GetSnapshotAsync(
        IReadOnlyCollection<DateOnly> windowDates,
        DateTime promotionCutoffUtc,
        CancellationToken cancellationToken = default);
}

public sealed class AnalyticsQueries : IAnalyticsQueries
{
    private readonly ApplicationDbContext _dbContext;
    private readonly IErrorAttributionService? _errorAttributionService;
    private readonly ITipsterEpisodicMemoryService? _tipsterEpisodicMemoryService;
    private readonly IMlXgFeatureReadiness? _mlXgFeatureReadiness;
    private readonly IMarketPublishReadinessService? _marketPublishReadinessService;

    public AnalyticsQueries(
        ApplicationDbContext dbContext,
        IErrorAttributionService? errorAttributionService = null,
        ITipsterEpisodicMemoryService? tipsterEpisodicMemoryService = null,
        IMlXgFeatureReadiness? mlXgFeatureReadiness = null,
        IMarketPublishReadinessService? marketPublishReadinessService = null)
    {
        _dbContext = dbContext;
        _errorAttributionService = errorAttributionService;
        _tipsterEpisodicMemoryService = tipsterEpisodicMemoryService;
        _mlXgFeatureReadiness = mlXgFeatureReadiness;
        _marketPublishReadinessService = marketPublishReadinessService;
    }

    public async Task<AnalyticsDataSnapshot> GetSnapshotAsync(
        IReadOnlyCollection<DateOnly> windowDates,
        DateTime promotionCutoffUtc,
        CancellationToken cancellationToken = default)
    {
        var windowDateSet = windowDates.ToHashSet();

        var predictions = await _dbContext.Predictions
            .AsNoTracking()
            .Where(prediction => windowDateSet.Contains(prediction.MatchLocalDate) && prediction.WasPublished)
            .ToListAsync(cancellationToken);

        var forecasts = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(forecast => windowDateSet.Contains(forecast.MatchLocalDate))
            .ToListAsync(cancellationToken);

        var predictionIds = predictions.Select(prediction => prediction.Id).ToHashSet();
        var oddsSnapshots = await _dbContext.PredictionOddsSnapshots
            .AsNoTracking()
            .Where(snapshot => predictionIds.Contains(snapshot.PredictionId))
            .Where(snapshot =>
                snapshot.SnapshotKind == PredictionOddsSnapshotKind.Publish ||
                snapshot.SnapshotKind == PredictionOddsSnapshotKind.Close)
            .ToListAsync(cancellationToken);

        var thresholdProfiles = await _dbContext.ThresholdProfiles
            .AsNoTracking()
            .ToDictionaryAsync(profile => profile.Market, cancellationToken);

        var betaProfiles = await _dbContext.BetaCalibrationProfiles
            .AsNoTracking()
            .ToDictionaryAsync(profile => profile.Market, cancellationToken);

        var isotonicProfiles = await _dbContext.IsotonicCalibrationProfiles
            .AsNoTracking()
            .ToDictionaryAsync(profile => profile.Market, cancellationToken);

        var totalBacktestRuns = await _dbContext.HistoricalBacktestSummaries
            .AsNoTracking()
            .CountAsync(cancellationToken);

        var backtestTrend = await _dbContext.HistoricalBacktestSummaries
            .AsNoTracking()
            .OrderByDescending(summary => summary.RunAtUtc)
            .Take(30)
            .ToListAsync(cancellationToken);

        var marketMlProfiles = await _dbContext.MarketMlModelProfiles
            .AsNoTracking()
            .OrderBy(profile => profile.Market)
            .ToListAsync(cancellationToken);

        var shrinkageProfiles = (await _dbContext.DisagreementShrinkageProfiles
                .AsNoTracking()
                .ToListAsync(cancellationToken))
            .OrderBy(profile => profile.Market)
            .ThenBy(profile => string.Equals(profile.LeagueTier, "Global", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(profile => profile.LeagueTier, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var recentPromotionHistory = await _dbContext.PromotionHistories
            .AsNoTracking()
            .Where(history => history.EffectiveAt >= promotionCutoffUtc)
            .OrderByDescending(history => history.EffectiveAt)
            .ToListAsync(cancellationToken);

        var latestExcelFeedLog = await _dbContext.ScrapingLogs
            .AsNoTracking()
            .Where(log => log.EventName == ScrapingEventNames.ExcelFeedQuality)
            .OrderByDescending(log => log.Timestamp)
            .FirstOrDefaultAsync(cancellationToken);

        var latestBetslipMatchRateLog = await _dbContext.ScrapingLogs
            .AsNoTracking()
            .Where(log => log.EventName == ScrapingEventNames.BetslipMatchRate)
            .OrderByDescending(log => log.Timestamp)
            .FirstOrDefaultAsync(cancellationToken);

        var latestSettlementMatchRateLog = await _dbContext.ScrapingLogs
            .AsNoTracking()
            .Where(log => log.EventName == ScrapingEventNames.SettlementMatchRate)
            .OrderByDescending(log => log.Timestamp)
            .FirstOrDefaultAsync(cancellationToken);

        var latestFeatureDrift = await _dbContext.FeatureDriftSnapshots
            .AsNoTracking()
            .OrderByDescending(snapshot => snapshot.GeneratedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

        var attributionService = _errorAttributionService ??
            new ErrorAttributionService(_dbContext, NullLogger<ErrorAttributionService>.Instance);
        var selfAwarenessSummary = await attributionService.GetSelfAwarenessSummaryAsync(30, cancellationToken);

        var memoryService = _tipsterEpisodicMemoryService ??
            new TipsterEpisodicMemoryService(_dbContext, NullLogger<TipsterEpisodicMemoryService>.Instance);
        var tipsterMemory = await memoryService.BuildEpisodicMemoryAsync(30, cancellationToken);

        var xgReadinessService = _mlXgFeatureReadiness ?? new MlXgFeatureReadiness(_dbContext);
        var xgFeatureReadiness = await xgReadinessService.EvaluateAsync(cancellationToken);

        var htReadinessService = _marketPublishReadinessService ?? new MarketPublishReadinessService(_dbContext);
        var over05HalfTimeReadiness = await htReadinessService.GetOver05HalfTimeReadinessAsync(cancellationToken);

        return new AnalyticsDataSnapshot
        {
            Predictions = predictions,
            Forecasts = forecasts,
            OddsSnapshots = oddsSnapshots,
            ThresholdProfiles = thresholdProfiles,
            BetaProfiles = betaProfiles,
            IsotonicProfiles = isotonicProfiles,
            BacktestTrend = backtestTrend,
            TotalBacktestRuns = totalBacktestRuns,
            MarketMlProfiles = marketMlProfiles,
            ShrinkageProfiles = shrinkageProfiles,
            RecentPromotionHistory = recentPromotionHistory,
            LatestExcelFeedLog = latestExcelFeedLog,
            LatestBetslipMatchRateLog = latestBetslipMatchRateLog,
            LatestSettlementMatchRateLog = latestSettlementMatchRateLog,
            LatestFeatureDrift = latestFeatureDrift,
            SelfAwarenessSummary = selfAwarenessSummary,
            TipsterMemory = tipsterMemory,
            XgFeatureReadiness = xgFeatureReadiness,
            Over05HalfTimeReadiness = over05HalfTimeReadiness
        };
    }
}
