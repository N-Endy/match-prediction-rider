using System.Globalization;
using System.Text.Json;
using Hangfire;
using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace MatchPredictor.Application.Services;

public partial class AnalyzerService : IAnalyzerService
{
    private const int RecentScoreUpdaterLookbackDays = 1;
    private const int HistoricalScoreBackfillLookbackDays = 14;
    private const double ExactFinishedRepairWindowMinutes = 65d;
    private const double ExtendedExactFinishedRepairWindowMinutes = 240d;
    private static readonly TimeSpan FutureFixtureSettlementTolerance = TimeSpan.Zero;
    private static readonly TimeSpan CurrentRevisionKickoffGrace = TimeSpan.FromMinutes(5);
    private const string DataSyncEventName = ScrapingEventNames.DataSync;
    private const string PredictionGenerationEventName = ScrapingEventNames.PredictionGeneration;
    private const string DailyAnalysisEventName = ScrapingEventNames.DailyAnalysis;
    private const string SourceQualityEventName = ScrapingEventNames.SourceQuality;
    private const string ClosingLineSnapshotEventName = ScrapingEventNames.ClosingLineSnapshot;
    private const string AiScoreRuntimeEventName = ScrapingEventNames.AiScoreRuntime;
    private const string SofaScoreRuntimeEventName = ScrapingEventNames.SofaScoreRuntime;
    internal const string AnalyzerJobResource = "matchpredictor-analyzer";

    private readonly IDataAnalyzerService _dataAnalyzerService;
    private readonly IWebScraperService _webScraperService;
    private readonly ApplicationDbContext _dbContext;
    private readonly IExtractFromExcel _excelExtract;
    private readonly ILogger<AnalyzerService> _logger;
    private readonly IRegressionPredictorService _regressionPredictorService;
    private readonly ICalibrationService _calibrationService;
    private readonly IProbabilityCorrectionService _probabilityCorrectionService;
    private readonly IThresholdTuningService _thresholdTuningService;
    private readonly ISourceMarketPricingService _sourceMarketPricingService;
    private readonly IFixtureFeatureService? _fixtureFeatureService;
    private readonly AiScoreSourceHealthTracker _aiScoreSourceHealthTracker;
    private readonly SofaScoreSourceHealthTracker _sofaScoreSourceHealthTracker;
    private readonly PredictionSettings _predictionSettings;
    private readonly ILearningLoopService _learningLoopService;
    private readonly IPredictionRiskAuditorService? _predictionRiskAuditorService;
    private readonly ITeamResolutionService? _teamResolutionService;
    private readonly IMarketPredictionModelService? _marketPredictionModelService;
    private readonly ISourceComparisonService? _sourceComparisonService;
    private readonly ILiveSettlementService? _liveSettlementService;
    private readonly ILiveModelEvaluationService? _liveModelEvaluationService;
    private readonly Dictionary<(string Date, string Home, string Away, string League), string> _recentFlashDetailPaths = new();

    public AnalyzerService(
        IDataAnalyzerService dataAnalyzerService,
        IWebScraperService webScraperService,
        ApplicationDbContext dbContext,
        IExtractFromExcel excelExtract,
        IRegressionPredictorService regressionPredictorService,
        ICalibrationService calibrationService,
        IProbabilityCorrectionService probabilityCorrectionService,
        IThresholdTuningService thresholdTuningService,
        ISourceMarketPricingService sourceMarketPricingService,
        AiScoreSourceHealthTracker aiScoreSourceHealthTracker,
        SofaScoreSourceHealthTracker sofaScoreSourceHealthTracker,
        IOptions<PredictionSettings> predictionOptions,
        ILogger<AnalyzerService> logger,
        ILearningLoopService? learningLoopService = null,
        IFixtureFeatureService? fixtureFeatureService = null,
        IPredictionRiskAuditorService? predictionRiskAuditorService = null,
        ITeamResolutionService? teamResolutionService = null,
        IMarketPredictionModelService? marketPredictionModelService = null,
        ISourceComparisonService? sourceComparisonService = null,
        ILiveSettlementService? liveSettlementService = null,
        ILiveModelEvaluationService? liveModelEvaluationService = null)
    {
        _dataAnalyzerService = dataAnalyzerService;
        _webScraperService = webScraperService;
        _dbContext = dbContext;
        _excelExtract = excelExtract;
        _regressionPredictorService = regressionPredictorService;
        _calibrationService = calibrationService;
        _probabilityCorrectionService = probabilityCorrectionService;
        _thresholdTuningService = thresholdTuningService;
        _sourceMarketPricingService = sourceMarketPricingService;
        _fixtureFeatureService = fixtureFeatureService;
        _aiScoreSourceHealthTracker = aiScoreSourceHealthTracker;
        _sofaScoreSourceHealthTracker = sofaScoreSourceHealthTracker;
        _predictionSettings = predictionOptions.Value;
        _logger = logger;
        _predictionRiskAuditorService = predictionRiskAuditorService;
        _teamResolutionService = teamResolutionService;
        _marketPredictionModelService = marketPredictionModelService;
        _sourceComparisonService = sourceComparisonService;
        _liveSettlementService = liveSettlementService;
        _liveModelEvaluationService = liveModelEvaluationService;
        _learningLoopService = learningLoopService ?? new LearningLoopService(
            calibrationService,
            probabilityCorrectionService,
            thresholdTuningService,
            dbContext,
            NullLogger<LearningLoopService>.Instance);
    }
    [AutomaticRetry(OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    [DisableConcurrentExecution(AnalyzerJobResource, 300)]
    public async Task CaptureClosingLineSnapshotsAsync(int lookaheadMinutes = 15)
    {
        var normalizedLookaheadMinutes = Math.Clamp(lookaheadMinutes, 1, 60);
        var nowUtc = DateTime.UtcNow;
        var windowEndUtc = nowUtc.AddMinutes(normalizedLookaheadMinutes);

        try
        {
            var candidatePredictions = await _dbContext.Predictions
                .AsNoTracking()
                .Where(prediction => prediction.IsCurrentRevision && prediction.WasPublished)
                .Where(prediction =>
                    prediction.MatchDateTime.HasValue &&
                    prediction.MatchDateTime.Value >= nowUtc &&
                    prediction.MatchDateTime.Value <= windowEndUtc)
                .OrderBy(prediction => prediction.MatchDateTime)
                .ToListAsync();

            if (candidatePredictions.Count == 0)
            {
                return;
            }

            var predictionIds = candidatePredictions.Select(prediction => prediction.Id).ToList();
            var existingClosePredictionIds = await _dbContext.PredictionOddsSnapshots
                .AsNoTracking()
                .Where(snapshot =>
                    predictionIds.Contains(snapshot.PredictionId) &&
                    snapshot.SnapshotKind == PredictionOddsSnapshotKind.Close)
                .Select(snapshot => snapshot.PredictionId)
                .Distinct()
                .ToListAsync();

            var pendingPredictions = candidatePredictions
                .Where(prediction => !existingClosePredictionIds.Contains(prediction.Id))
                .ToList();

            if (pendingPredictions.Count == 0)
            {
                return;
            }

            IReadOnlyList<SourceMarketFixture> sourceFixtures = [];
            try
            {
                sourceFixtures = await _sourceMarketPricingService.GetTodaySourceMarketFixturesAsync();
            }
            catch (Exception pricingEx)
            {
                _logger.LogWarning(pricingEx, "Failed to load live source pricing for closing-line snapshots. Close snapshots will fall back to derived pricing when possible.");
            }

            var targetDates = pendingPredictions
                .Select(prediction => prediction.MatchLocalDate)
                .Distinct()
                .ToList();

            var matchDatas = await _dbContext.MatchDatas
                .AsNoTracking()
                .Where(match => match.MatchLocalDate.HasValue && targetDates.Contains(match.MatchLocalDate.Value))
                .ToListAsync();

            var createdCount = await SavePredictionOddsSnapshotsAsync(pendingPredictions, matchDatas, sourceFixtures, PredictionOddsSnapshotKind.Close);

            if (createdCount > 0)
            {
                await LogScrapingStatus(
                    ClosingLineSnapshotEventName,
                    "Success",
                    $"✅ Captured {createdCount} closing-line snapshot(s) in the final {normalizedLookaheadMinutes}-minute window.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ An error occurred while capturing closing-line snapshots.");
            await LogScrapingStatus(ClosingLineSnapshotEventName, "Failed", $"Closing-line snapshot error: {ex.Message}");
            throw;
        }
    }
    [AutomaticRetry(OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    [DisableConcurrentExecution(AnalyzerJobResource, 3600)]
    public async Task RunDailyAnalysisAsync()
    {
        _logger.LogInformation("Starting daily analysis process...");

        try
        {
            await BackfillStoredPredictionTimesAsync();
            _logger.LogInformation("✅ Stored prediction time backfill completed.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "⚠️ Stored prediction time backfill failed, continuing with analytics rebuild.");
        }
        finally
        {
            _dbContext.ChangeTracker.Clear();
        }

        try
        {
            await BackfillCanonicalFixtureFieldsAsync();
            _logger.LogInformation("✅ Canonical fixture field backfill completed.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "⚠️ Canonical fixture field backfill failed, continuing with analytics rebuild.");
        }
        finally
        {
            _dbContext.ChangeTracker.Clear();
        }

        try
        {
            await BackfillDecisionProvenanceAsync();
            _logger.LogInformation("✅ Decision provenance backfill completed.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "⚠️ Decision provenance backfill failed, continuing with analytics rebuild.");
        }
        finally
        {
            _dbContext.ChangeTracker.Clear();
        }

        // ── Step 1: Learning-loop retraining (correction → calibration → thresholds) ──
        await _learningLoopService.RebuildAllProfilesAsync();

        try
        {
            var sourceQualityRebuild = await RebuildSourceQualityProfilesAsync();
            if (sourceQualityRebuild.Completed)
            {
                _logger.LogInformation(
                    "✅ Source quality rebuild completed with {ProfileCount} profile(s).",
                    sourceQualityRebuild.ProfileCount);
                await LogScrapingStatus(
                    SourceQualityEventName,
                    "Success",
                    $"✅ Source quality profiles rebuilt successfully ({sourceQualityRebuild.ProfileCount} profile(s)).");
            }
            else
            {
                _logger.LogWarning(
                    "⚠️ Source quality rebuild skipped: {Reason}",
                    sourceQualityRebuild.StatusMessage);
                await LogScrapingStatus(
                    SourceQualityEventName,
                    "Failed",
                    $"Source quality rebuild skipped: {sourceQualityRebuild.StatusMessage}");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "⚠️ Source quality rebuild failed, continuing with regression predictions.");
            await LogScrapingStatus(SourceQualityEventName, "Failed", $"Source quality rebuild error: {ex.Message}");
        }

        // ── Step 2: Download fresh data and generate regression predictions ──
        try
        {
            List<MatchData> scraped;

            // Try to download fresh Excel with the latest odds
            try
            {
                await _webScraperService.ScrapeMatchDataAsync();
                scraped = _excelExtract.ExtractMatchDatasetFromFile().ToList();
                _logger.LogInformation("✅ Fresh Excel downloaded. Extracted {Count} matches for regression.", scraped.Count);
            }
            catch (Exception dlEx)
            {
                _logger.LogWarning(dlEx, "⚠️ Fresh Excel download failed. Falling back to database data.");
                var todayDate = DateTimeProvider.GetLocalDate();
                scraped = await _dbContext.MatchDatas
                    .Where(match => match.MatchLocalDate == todayDate)
                    .ToListAsync();
            }

            if (scraped.Count == 0)
            {
                _logger.LogWarning("⚠️ No match data available for regression predictions. Skipping.");
            }
            else
            {
                var regressionPredictions = _regressionPredictorService.GeneratePredictions(scraped);
                await SaveRegressionPredictions(regressionPredictions);
                _logger.LogInformation("✅ Regression-based predictions saved ({Count} matches, {PredCount} predictions).", scraped.Count, regressionPredictions.Count());
            }

            await LogScrapingStatus(DailyAnalysisEventName, "Success", "✅ Daily analysis completed successfully.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "❌ An error occurred during regression prediction generation.");
            await LogScrapingStatus(DailyAnalysisEventName, "Failed", $"Daily Analysis Error: {ex.Message}");
            throw;
        }

        // Nightly in-play model promotion gate re-evaluation (non-fatal)
        if (_liveModelEvaluationService is not null)
        {
            try
            {
                await _liveModelEvaluationService.EvaluateAllMarketsAsync(persistGateStates: true, CancellationToken.None);
            }
            catch (Exception gateEx)
            {
                _logger.LogWarning(gateEx, "Nightly live model promotion gate evaluation failed.");
            }
        }
    }
    private async Task LogScrapingStatus(string eventName, string status, string message)
    {
        try
        {
            var log = new ScrapingLog
            {
                EventName = string.IsNullOrWhiteSpace(eventName) ? "general" : eventName.Trim().ToLowerInvariant(),
                Timestamp = DateTime.UtcNow,
                Status = status,
                Message = message
            };
            await _dbContext.ScrapingLogs.AddAsync(log);
            await _dbContext.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write scraping log.");
        }
    }
    [AutomaticRetry(OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    [DisableConcurrentExecution(AnalyzerJobResource, 1800)]
    public async Task CleanupOldPredictionsAndMatchDataAsync()
    {
        // Retention aligned to model lookbacks (Dixon-Coles 540d, LightGBM 180d, features 365d).
        const int predictionRetentionDays = 200;
        const int settledForecastRetentionDays = 400;
        const int unsettledForecastRetentionDays = 90;
        const int matchDataRetentionDays = 90;
        const int matchScoreRetentionDays = 600;
        const int aiScoreRetentionDays = 120;
        const int sofaScoreRetentionDays = 120;
        const int fixtureFeatureRetentionDays = 400;
        const int errorAttributionRetentionDays = 180;

        var localNow = DateTimeProvider.GetLocalTime();
        var predictionCutoffLocal = localNow.AddDays(-predictionRetentionDays).Date;
        var unsettledForecastCutoffLocal = localNow.AddDays(-unsettledForecastRetentionDays).Date;
        var settledForecastCutoffLocal = localNow.AddDays(-settledForecastRetentionDays).Date;
        var matchDataCutoffLocal = localNow.AddDays(-matchDataRetentionDays).Date;
        var matchScoreCutoffLocal = localNow.AddDays(-matchScoreRetentionDays).Date;
        var aiScoreCutoffLocal = localNow.AddDays(-aiScoreRetentionDays).Date;
        var sofaScoreCutoffLocal = localNow.AddDays(-sofaScoreRetentionDays).Date;
        var featureCutoffLocal = localNow.AddDays(-fixtureFeatureRetentionDays).Date;

        var predictionCutoffUtc = DateTime.SpecifyKind(predictionCutoffLocal, DateTimeKind.Utc);
        var unsettledForecastCutoffUtc = DateTime.SpecifyKind(unsettledForecastCutoffLocal, DateTimeKind.Utc);
        var settledForecastCutoffUtc = DateTime.SpecifyKind(settledForecastCutoffLocal, DateTimeKind.Utc);
        var matchDataCutoffDateOnly = DateOnly.FromDateTime(matchDataCutoffLocal);
        var matchScoreCutoffUtc = DateTime.SpecifyKind(matchScoreCutoffLocal, DateTimeKind.Utc);
        var aiScoreCutoffUtc = DateTime.SpecifyKind(aiScoreCutoffLocal, DateTimeKind.Utc);
        var sofaScoreCutoffUtc = DateTime.SpecifyKind(sofaScoreCutoffLocal, DateTimeKind.Utc);
        var featureCutoffDateOnly = DateOnly.FromDateTime(featureCutoffLocal);

        // Compare CreatedAt directly (no .Date) so the filter stays sargable in SQL.
        await _dbContext.Predictions
            .Where(p => p.CreatedAt < predictionCutoffUtc)
            .ExecuteDeleteAsync();

        // Settled forecasts feed LightGBM/calibration — keep longer. Unsettled rows stay short-lived.
        await _dbContext.ForecastObservations
            .Where(f => f.IsSettled && f.CreatedAt < settledForecastCutoffUtc)
            .ExecuteDeleteAsync();
        await _dbContext.ForecastObservations
            .Where(f => !f.IsSettled && f.CreatedAt < unsettledForecastCutoffUtc)
            .ExecuteDeleteAsync();

        // Delete old match data in the database via the indexed MatchLocalDate column.
        await _dbContext.MatchDatas
            .Where(m => m.MatchLocalDate != null && m.MatchLocalDate < matchDataCutoffDateOnly)
            .ExecuteDeleteAsync();

        // Legacy rows without a canonical MatchLocalDate only store a date string;
        // those few are filtered in memory.
        var legacyMatchData = await _dbContext.MatchDatas
            .Where(m => m.MatchLocalDate == null)
            .ToListAsync();
        var oldLegacyMatchData = legacyMatchData
            .Where(m => DateTime.TryParse(m.Date, out var d) && d.Date < matchDataCutoffLocal)
            .ToList();

        if (oldLegacyMatchData.Count > 0)
        {
            _dbContext.MatchDatas.RemoveRange(oldLegacyMatchData);
            await _dbContext.SaveChangesAsync();
        }

        await _dbContext.AiScoreMatchScores
            .Where(s => s.MatchTime < aiScoreCutoffUtc)
            .ExecuteDeleteAsync();

        await _dbContext.SofaScoreMatchScores
            .Where(s => s.MatchTime < sofaScoreCutoffUtc)
            .ExecuteDeleteAsync();

        // MatchScores feed Dixon-Coles (540d) and feature form (365d) — retain ~600d with slack.
        await _dbContext.MatchScores
            .Where(s => s.MatchTime < matchScoreCutoffUtc)
            .ExecuteDeleteAsync();

        await _dbContext.FixtureFeatureSnapshots
            .Where(s => s.MatchLocalDate < featureCutoffDateOnly)
            .ExecuteDeleteAsync();

        var attributionCutoffDateOnly = DateOnly.FromDateTime(localNow.AddDays(-errorAttributionRetentionDays).Date);
        await _dbContext.PredictionErrorAttributions
            .Where(a => a.MatchLocalDate < attributionCutoffDateOnly)
            .ExecuteDeleteAsync();

        var driftCutoffUtc = DateTime.SpecifyKind(localNow.AddDays(-errorAttributionRetentionDays).Date, DateTimeKind.Utc);
        await _dbContext.FeatureDriftSnapshots
            .Where(d => d.GeneratedAtUtc < driftCutoffUtc)
            .ExecuteDeleteAsync();

        // Cleanup interim odds snapshots older than 30 days to keep the time-series table bounded.
        var interimOddsCutoffUtc = DateTime.SpecifyKind(localNow.AddDays(-30).Date, DateTimeKind.Utc);
        await _dbContext.PredictionOddsSnapshots
            .Where(s => s.SnapshotKind == PredictionOddsSnapshotKind.Interim && s.CapturedAtUtc < interimOddsCutoffUtc)
            .ExecuteDeleteAsync();

        // Retain SourceComparisons for 365 days.
        var comparisonCutoffDateOnly = DateOnly.FromDateTime(localNow.AddDays(-365).Date);
        await _dbContext.SourceComparisons
            .Where(c => c.MatchLocalDate < comparisonCutoffDateOnly)
            .ExecuteDeleteAsync();

        // Retain LiveModelSamples for 120 days; LiveRecommendations & LiveMatchTracks for 365 days.
        var liveSampleCutoffUtc = DateTime.SpecifyKind(localNow.AddDays(-120).Date, DateTimeKind.Utc);
        await _dbContext.LiveModelSamples
            .Where(s => s.CreatedAtUtc < liveSampleCutoffUtc)
            .ExecuteDeleteAsync();

        var liveRecCutoffUtc = DateTime.SpecifyKind(localNow.AddDays(-365).Date, DateTimeKind.Utc);
        await _dbContext.LiveRecommendations
            .Where(r => r.IssuedAtUtc < liveRecCutoffUtc)
            .ExecuteDeleteAsync();

        await _dbContext.LiveMatchTracks
            .Where(t => t.MatchLocalDate < comparisonCutoffDateOnly)
            .ExecuteDeleteAsync();

        // Cleanup scraping logs older than 2 days
        var logCutoff = localNow.AddDays(-2);
        var deletedLogs = await _dbContext.ScrapingLogs
            .Where(l => l.Timestamp < logCutoff)
            .ExecuteDeleteAsync();

        if (deletedLogs > 0)
        {
            _logger.LogInformation("Deleted {Count} scraping logs older than 2 days.", deletedLogs);
        }
    }
}
