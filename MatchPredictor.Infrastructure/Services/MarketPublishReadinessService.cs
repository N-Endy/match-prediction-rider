using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Infrastructure.Services;

/// <summary>
/// Evaluates and persists the shadow-to-live auto-promotion gate for
/// <see cref="PredictionMarket.Over05HalfTime"/> and enforces the trailing 7-day
/// half-time settlement coverage circuit breaker.
/// </summary>
public sealed class MarketPublishReadinessService : IMarketPublishReadinessService
{
    private const int EvaluationWindowDays = 60;
    private const int TrailingCoverageWindowDays = 7;
    private const double EceBucketSize = 0.05;

    private readonly ApplicationDbContext _dbContext;
    private readonly PredictionSettings _settings;
    private readonly ILogger<MarketPublishReadinessService>? _logger;

    public MarketPublishReadinessService(
        ApplicationDbContext dbContext,
        IOptions<PredictionSettings>? predictionOptions = null,
        ILogger<MarketPublishReadinessService>? logger = null)
    {
        _dbContext = dbContext;
        _settings = predictionOptions?.Value ?? new PredictionSettings();
        _logger = logger;
    }

    public bool IsOver05HalfTimePublishingEnabled()
    {
        var mode = NormalizeMode(_settings.Over05HalfTimePublishMode);
        if (string.Equals(mode, "Live", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(mode, "Shadow", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var state = _dbContext.MarketPublishGateStates
            .AsNoTracking()
            .FirstOrDefault(s => s.Market == PredictionMarket.Over05HalfTime);

        return state is { IsPromoted: true, IsPausedForLowCoverage: false };
    }

    public Task<Over05HalfTimeReadinessResult> GetOver05HalfTimeReadinessAsync(CancellationToken cancellationToken = default)
    {
        return EvaluateCoreAsync(persist: false, cancellationToken);
    }

    public Task<Over05HalfTimeReadinessResult> EvaluateAndPersistOver05HalfTimeAsync(CancellationToken cancellationToken = default)
    {
        return EvaluateCoreAsync(persist: true, cancellationToken);
    }

    private async Task<Over05HalfTimeReadinessResult> EvaluateCoreAsync(bool persist, CancellationToken cancellationToken)
    {
        var nowUtc = DateTime.UtcNow;
        var windowCutoff = nowUtc.AddDays(-EvaluationWindowDays);
        var trailing7Cutoff = nowUtc.AddDays(-TrailingCoverageWindowDays);

        var rawObservations = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(f => f.Market == PredictionMarket.Over05HalfTime &&
                        f.CreatedAt >= windowCutoff)
            .ToListAsync(cancellationToken);

        var observations = PointInTimeBacktestingSelector.SelectForecasts(rawObservations)
            .Where(f => !IsZeroSignalArtifact(f))
            .ToList();

        var existingState = await _dbContext.MarketPublishGateStates
            .FirstOrDefaultAsync(s => s.Market == PredictionMarket.Over05HalfTime, cancellationToken);

        var promotedThreshold = await _dbContext.ThresholdProfiles
            .AsNoTracking()
            .Where(t => t.Market == PredictionMarket.Over05HalfTime && t.IsPromoted)
            .Select(t => (double?)t.Threshold)
            .FirstOrDefaultAsync(cancellationToken);
        var candidateThreshold = promotedThreshold ?? _settings.Over05HalfTimeStrongThreshold;

        // Measure half-time settlement coverage against fixtures whose full-time score was
        // actually captured (rather than penalizing Over 0.5 HT for postponed/unmatched
        // lower-tier fixtures that lack full-time scores across every market).
        static bool IsFullTimeSettledObservation(ForecastObservation f) =>
            f.IsSettled ||
            (!f.IsLive && !string.IsNullOrWhiteSpace(f.ActualScore));

        var finishedObservations = observations.Where(IsFullTimeSettledObservation).ToList();
        var settledObservations = observations
            .Where(f => f.IsSettled && f.OutcomeOccurred.HasValue)
            .ToList();

        var settledCount = settledObservations.Count;
        var distinctDays = settledObservations
            .Select(f => f.MatchLocalDate)
            .Where(d => d != default)
            .Distinct()
            .Count();

        var settlementCoverage = finishedObservations.Count > 0
            ? settledCount / (double)finishedObservations.Count
            : 0.0;

        var trailing7Finished = finishedObservations
            .Where(f => (f.MatchDateTime ?? f.CreatedAt) >= trailing7Cutoff)
            .ToList();
        var trailing7Settled = trailing7Finished
            .Count(f => f.IsSettled && f.OutcomeOccurred.HasValue);
        var trailing7Coverage = trailing7Finished.Count > 0
            ? trailing7Settled / (double)trailing7Finished.Count
            : settlementCoverage;

        var observedRate = settledCount > 0
            ? settledObservations.Average(f => f.OutcomeOccurred == true ? 1.0 : 0.0)
            : 0.0;
        var baselineBrier = observedRate * (1.0 - observedRate);
        var shadowBrier = settledCount > 0
            ? settledObservations.Average(f =>
            {
                var p = Math.Clamp(f.CalibratedProbability, 0.0, 1.0);
                var y = f.OutcomeOccurred == true ? 1.0 : 0.0;
                return (p - y) * (p - y);
            })
            : 0.0;
        var shadowEce = CalculateEce(settledObservations);

        var qualifyingShadow = settledObservations
            .Where(f => f.CalibratedProbability >= candidateThreshold)
            .ToList();
        var qualifyingCount = qualifyingShadow.Count;
        var qualifyingHitRate = qualifyingCount > 0
            ? qualifyingShadow.Average(f => f.OutcomeOccurred == true ? 1.0 : 0.0)
            : 0.0;

        var unmetGates = new List<string>();
        if (settledCount < Over05HalfTimeReadinessResult.MinimumSettledSamples)
        {
            unmetGates.Add($"samples {settledCount}/{Over05HalfTimeReadinessResult.MinimumSettledSamples}");
        }
        if (distinctDays < Over05HalfTimeReadinessResult.MinimumDistinctDays)
        {
            unmetGates.Add($"days {distinctDays}/{Over05HalfTimeReadinessResult.MinimumDistinctDays}");
        }
        if (settlementCoverage < Over05HalfTimeReadinessResult.MinimumSettlementCoverage)
        {
            unmetGates.Add($"HT coverage {settlementCoverage:P0} < {Over05HalfTimeReadinessResult.MinimumSettlementCoverage:P0}");
        }
        if (settledCount > 0 && shadowBrier >= baselineBrier)
        {
            unmetGates.Add($"Brier {shadowBrier:F4} >= baseline {baselineBrier:F4}");
        }
        if (settledCount > 0 && shadowEce > Over05HalfTimeReadinessResult.MaximumExpectedCalibrationError)
        {
            unmetGates.Add($"ECE {shadowEce:F3} > {Over05HalfTimeReadinessResult.MaximumExpectedCalibrationError:F2}");
        }
        if (qualifyingCount < Over05HalfTimeReadinessResult.MinimumShadowQualifyingSamples)
        {
            unmetGates.Add($"qualifying picks {qualifyingCount}/{Over05HalfTimeReadinessResult.MinimumShadowQualifyingSamples} @ {candidateThreshold:P0}");
        }
        else if (qualifyingHitRate < Over05HalfTimeReadinessResult.MinimumShadowThresholdHitRate)
        {
            unmetGates.Add($"hit rate {qualifyingHitRate:P1} < {Over05HalfTimeReadinessResult.MinimumShadowThresholdHitRate:P0}");
        }

        var coverageCircuitBreakerTripped =
            trailing7Finished.Count >= Over05HalfTimeReadinessResult.MinimumTrailing7DayFinishedFixtures &&
            trailing7Coverage < Over05HalfTimeReadinessResult.MinimumTrailing7DayCoverage;

        var allGatesPassed = unmetGates.Count == 0;
        var wasPromoted = existingState?.IsPromoted ?? false;
        var isPromoted = wasPromoted;
        var isPausedForLowCoverage = false;
        var promotedAtUtc = existingState?.PromotedAtUtc;
        string statusReason;

        if (coverageCircuitBreakerTripped)
        {
            isPromoted = false;
            isPausedForLowCoverage = true;
            statusReason = $"Auto-paused: trailing 7-day HT settlement coverage dropped to {trailing7Coverage:P0} ({trailing7Settled}/{trailing7Finished.Count}, floor {Over05HalfTimeReadinessResult.MinimumTrailing7DayCoverage:P0}).";
        }
        else if (allGatesPassed)
        {
            isPromoted = true;
            promotedAtUtc ??= nowUtc;
            statusReason = $"All readiness gates passed ({settledCount} settled across {distinctDays}d, HT coverage {settlementCoverage:P0}, Brier {shadowBrier:F4} < {baselineBrier:F4}, ECE {shadowEce:F3}, hit rate {qualifyingHitRate:P1} on {qualifyingCount} picks @ {candidateThreshold:P0}).";
        }
        else if (wasPromoted)
        {
            // Keep promoted unless circuit breaker trips, while surfacing current diagnostic metrics.
            isPromoted = true;
            statusReason = $"Live (auto-promoted); rolling diagnostics: {string.Join("; ", unmetGates)}.";
        }
        else
        {
            isPromoted = false;
            statusReason = $"Shadow evaluating — waiting on: {string.Join("; ", unmetGates)}.";
        }

        if (persist)
        {
            if (existingState is null)
            {
                existingState = new MarketPublishGateState
                {
                    Market = PredictionMarket.Over05HalfTime
                };
                _dbContext.MarketPublishGateStates.Add(existingState);
            }

            existingState.IsPromoted = isPromoted;
            existingState.PromotedAtUtc = promotedAtUtc;
            existingState.LastEvaluatedAtUtc = nowUtc;
            existingState.SettledSampleCount = settledCount;
            existingState.DistinctDaysCount = distinctDays;
            existingState.SettlementCoverageRate = settlementCoverage;
            existingState.Trailing7DayCoverageRate = trailing7Coverage;
            existingState.ShadowBrierScore = shadowBrier;
            existingState.BaselineBrierScore = baselineBrier;
            existingState.ShadowEce = shadowEce;
            existingState.ShadowThresholdHitRate = qualifyingHitRate;
            existingState.ShadowQualifyingSampleCount = qualifyingCount;
            existingState.IsPausedForLowCoverage = isPausedForLowCoverage;
            existingState.StatusReason = statusReason.Length > 512 ? statusReason[..512] : statusReason;

            await _dbContext.SaveChangesAsync(cancellationToken);

            _logger?.LogInformation(
                "Over 0.5 HT readiness evaluated: Promoted={IsPromoted}, Paused={IsPaused}, Settled={Settled}, Days={Days}, Coverage={Coverage:P1}, Reason={Reason}",
                isPromoted,
                isPausedForLowCoverage,
                settledCount,
                distinctDays,
                settlementCoverage,
                statusReason);
        }

        var mode = NormalizeMode(_settings.Over05HalfTimePublishMode);
        var isPublishingActive = mode switch
        {
            "Live" => true,
            "Shadow" => false,
            _ => isPromoted && !isPausedForLowCoverage
        };

        var effectiveBadge = mode switch
        {
            "Live" => "Live (Manual Override)",
            "Shadow" => "Shadow (Manual Lock)",
            _ when isPausedForLowCoverage => "Paused (Low HT Coverage)",
            _ when isPromoted => "Live (Auto-Promoted)",
            _ => "Shadow (Auto-Evaluating)"
        };

        return new Over05HalfTimeReadinessResult
        {
            ConfiguredMode = mode,
            IsPromoted = isPromoted,
            IsPublishingActive = isPublishingActive,
            IsPausedForLowCoverage = isPausedForLowCoverage,
            PromotedAtUtc = promotedAtUtc,
            LastEvaluatedAtUtc = persist ? nowUtc : existingState?.LastEvaluatedAtUtc,
            SettledSampleCount = settledCount,
            DistinctDaysCount = distinctDays,
            SettlementCoverageRate = settlementCoverage,
            Trailing7DayCoverageRate = trailing7Coverage,
            ShadowBrierScore = shadowBrier,
            BaselineBrierScore = baselineBrier,
            ShadowEce = shadowEce,
            ShadowThresholdHitRate = qualifyingHitRate,
            ShadowQualifyingSampleCount = qualifyingCount,
            CandidateThreshold = candidateThreshold,
            EffectiveBadge = effectiveBadge,
            Reason = statusReason
        };
    }

    private static double CalculateEce(IReadOnlyCollection<ForecastObservation> settled)
    {
        if (settled.Count == 0)
        {
            return 0.0;
        }

        var ece = 0.0;
        foreach (var group in settled.GroupBy(f => Math.Floor(Math.Clamp(f.CalibratedProbability, 0.0, 0.9999) / EceBucketSize) * EceBucketSize))
        {
            var count = group.Count();
            var avgProb = group.Average(f => Math.Clamp(f.CalibratedProbability, 0.0, 1.0));
            var obsRate = group.Average(f => f.OutcomeOccurred == true ? 1.0 : 0.0);
            ece += (count / (double)settled.Count) * Math.Abs(avgProb - obsRate);
        }

        return ece;
    }

    private static bool IsZeroSignalArtifact(ForecastObservation f) =>
        (f.RawProbability > 0.0 && f.RawProbability <= 0.0001) ||
        (f.RawProbability <= 0.0 && f.CalibratedProbability <= 0.0001);

    private static string NormalizeMode(string? configuredMode)
    {
        var trimmed = (configuredMode ?? "Auto").Trim();
        if (string.Equals(trimmed, "Live", StringComparison.OrdinalIgnoreCase)) return "Live";
        if (string.Equals(trimmed, "Shadow", StringComparison.OrdinalIgnoreCase)) return "Shadow";
        return "Auto";
    }
}
