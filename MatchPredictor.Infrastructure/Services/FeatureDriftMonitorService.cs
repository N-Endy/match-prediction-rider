using System.Text.Json;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Infrastructure.Services;

public sealed class FeatureDriftMonitorService : IFeatureDriftMonitorService
{
    private readonly ApplicationDbContext _db;
    private readonly ILogger<FeatureDriftMonitorService> _logger;
    private readonly IMarketPredictionModelService? _marketPredictionModelService;

    public FeatureDriftMonitorService(
        ApplicationDbContext db,
        ILogger<FeatureDriftMonitorService> logger,
        IMarketPredictionModelService? marketPredictionModelService = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _marketPredictionModelService = marketPredictionModelService;
    }

    public async Task<FeatureDriftReport> ComputeDriftReportAsync(
        int referenceWindowDays = 90,
        int currentWindowDays = 30,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var currentCutoff = now.AddDays(-currentWindowDays);
        var referenceCutoff = now.AddDays(-referenceWindowDays);

        var snapshots = await _db.FixtureFeatureSnapshots
            .AsNoTracking()
            .Where(s => s.CapturedAtUtc >= referenceCutoff)
            .OrderBy(s => s.CapturedAtUtc)
            .ToListAsync(ct);

        var refSnapshots = snapshots.Where(s => s.CapturedAtUtc < currentCutoff).ToList();
        var curSnapshots = snapshots.Where(s => s.CapturedAtUtc >= currentCutoff).ToList();

        _logger.LogInformation(
            "Computing feature drift across {RefTotal} reference snapshots and {CurTotal} current snapshots.",
            refSnapshots.Count,
            curSnapshots.Count);

        var results = new List<FeatureDriftResult>();

        void EvaluateMetric(string featureName, Func<FixtureFeatureSnapshot, double?> selector)
        {
            var refVals = refSnapshots.Select(selector).Where(v => v.HasValue).Select(v => v!.Value).ToList();
            var curVals = curSnapshots.Select(selector).Where(v => v.HasValue).Select(v => v!.Value).ToList();

            if (refVals.Count > 0 && curVals.Count > 0)
            {
                results.Add(FeatureDriftMath.EvaluateFeature(featureName, refVals, curVals));
            }
        }

        EvaluateMetric("HomeExpectedGoalsFor", s => s.HomeExpectedGoalsFor);
        EvaluateMetric("AwayExpectedGoalsFor", s => s.AwayExpectedGoalsFor);
        EvaluateMetric("HomeFormGoalsForPerMatch", s => s.HomeFormGoalsForPerMatch);
        EvaluateMetric("AwayFormGoalsForPerMatch", s => s.AwayFormGoalsForPerMatch);
        EvaluateMetric("HomeFormPointsPerMatch", s => s.HomeFormPointsPerMatch);
        EvaluateMetric("AwayFormPointsPerMatch", s => s.AwayFormPointsPerMatch);
        EvaluateMetric("HomeRestDays", s => s.HomeRestDays);
        EvaluateMetric("AwayRestDays", s => s.AwayRestDays);

        var hasSignificant = results.Any(r => r.Severity == DriftSeverity.Significant);
        var hasModerate = results.Any(r => r.Severity == DriftSeverity.Moderate);

        var recommendedAction = hasSignificant
            ? "Significant covariate shift detected. Immediate champion/challenger retraining recommended."
            : hasModerate
                ? "Moderate drift observed in one or more features. Continue shadow monitoring."
                : "All feature distributions are stable.";

        return new FeatureDriftReport(
            GeneratedAtUtc: now,
            ReferenceWindowDays: referenceWindowDays,
            CurrentWindowDays: currentWindowDays,
            ReferenceSnapshotCount: refSnapshots.Count,
            CurrentSnapshotCount: curSnapshots.Count,
            FeatureResults: results,
            HasSignificantDrift: hasSignificant,
            HasModerateDrift: hasModerate,
            RecommendedAction: recommendedAction);
    }

    public async Task<FeatureDriftReport> RunNightlyDriftCheckAsync(CancellationToken ct = default)
    {
        var report = await ComputeDriftReportAsync(referenceWindowDays: 90, currentWindowDays: 30, ct);
        var triggeredChallengerRetrain = false;

        if (report.HasSignificantDrift && _marketPredictionModelService is not null)
        {
            try
            {
                _logger.LogWarning(
                    "Significant covariate drift detected ({Action}). Triggering shadow challenger retraining while preserving promotion gates.",
                    report.RecommendedAction);
                await _marketPredictionModelService.TrainChallengerProfilesAsync(ct);
                triggeredChallengerRetrain = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Challenger retraining triggered by feature drift failed.");
            }
        }

        var topFeature = report.FeatureResults
            .OrderByDescending(result => result.PopulationStabilityIndex)
            .ThenByDescending(result => result.WassersteinDistance)
            .FirstOrDefault();

        var snapshot = new FeatureDriftSnapshot
        {
            GeneratedAtUtc = report.GeneratedAtUtc,
            ReferenceWindowDays = report.ReferenceWindowDays,
            CurrentWindowDays = report.CurrentWindowDays,
            ReferenceSnapshotCount = report.ReferenceSnapshotCount,
            CurrentSnapshotCount = report.CurrentSnapshotCount,
            HasSignificantDrift = report.HasSignificantDrift,
            HasModerateDrift = report.HasModerateDrift,
            MaxPsi = report.FeatureResults.Count > 0
                ? report.FeatureResults.Max(result => result.PopulationStabilityIndex)
                : 0.0,
            MaxWassersteinDistance = report.FeatureResults.Count > 0
                ? report.FeatureResults.Max(result => result.WassersteinDistance)
                : 0.0,
            TopDriftedFeature = topFeature?.FeatureName ?? string.Empty,
            RecommendedAction = report.RecommendedAction,
            FeatureResultsJson = JsonSerializer.Serialize(report.FeatureResults),
            TriggeredChallengerRetrain = triggeredChallengerRetrain
        };

        await _db.FeatureDriftSnapshots.AddAsync(snapshot, ct);

        var status = report.HasSignificantDrift ? "Warning" : "Success";
        var summaryMessage = report.HasSignificantDrift
            ? $"⚠️ Significant feature drift on {topFeature?.FeatureName ?? "features"} (PSI {snapshot.MaxPsi:0.000}). Challenger retrain={(triggeredChallengerRetrain ? "triggered" : "skipped")}."
            : report.HasModerateDrift
                ? $"Moderate feature drift on {topFeature?.FeatureName ?? "features"} (PSI {snapshot.MaxPsi:0.000})."
                : $"✅ Feature distributions stable (max PSI {snapshot.MaxPsi:0.000}).";

        await _db.ScrapingLogs.AddAsync(new ScrapingLog
        {
            EventName = ScrapingEventNames.FeatureDrift,
            Timestamp = report.GeneratedAtUtc,
            Status = status,
            Message = summaryMessage
        }, ct);

        await _db.SaveChangesAsync(ct);
        return report;
    }
}
