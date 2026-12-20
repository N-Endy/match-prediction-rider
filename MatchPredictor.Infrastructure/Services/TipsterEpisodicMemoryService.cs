using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Infrastructure.Services;

public sealed class TipsterEpisodicMemoryService : ITipsterEpisodicMemoryService
{
    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<TipsterEpisodicMemoryService> _logger;

    public TipsterEpisodicMemoryService(
        ApplicationDbContext dbContext,
        ILogger<TipsterEpisodicMemoryService> logger)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<int> SettlePendingOperationsTicketsAsync(CancellationToken ct = default)
    {
        var pendingTickets = await _dbContext.OperationsTicketRecords
            .Include(t => t.Legs)
            .Where(t => t.Status == "Pending")
            .ToListAsync(ct);

        if (pendingTickets.Count == 0)
        {
            return 0;
        }

        var nowUtc = DateTime.UtcNow;
        var staleVoidCutoffDate = DateTimeProvider.GetLocalDate().AddDays(-2);
        var predictionIds = pendingTickets
            .SelectMany(t => t.Legs)
            .Select(l => l.PredictionId)
            .Distinct()
            .ToList();

        var predictionsById = predictionIds.Count == 0
            ? new Dictionary<int, Prediction>()
            : await _dbContext.Predictions
                .AsNoTracking()
                .Where(p => predictionIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, ct);

        var unresolvedFixtureKeys = predictionsById.Values
            .Where(p => !IsVoidOrPostponed(p) && !ForecastEvaluationService.IsPredictionCompletedForAnalytics(p))
            .Select(p => p.FixtureKey)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var siblingPredictionsByKey = new Dictionary<string, Prediction>(StringComparer.OrdinalIgnoreCase);
        if (unresolvedFixtureKeys.Count > 0)
        {
            var siblings = await _dbContext.Predictions
                .AsNoTracking()
                .Where(p => unresolvedFixtureKeys.Contains(p.FixtureKey))
                .ToListAsync(ct);

            foreach (var group in siblings.GroupBy(
                         p => BuildPredictionSiblingKey(p.FixtureKey, p.PredictionCategory, p.PredictedOutcome),
                         StringComparer.OrdinalIgnoreCase))
            {
                var best = group
                    .OrderByDescending(p => ForecastEvaluationService.IsPredictionCompletedForAnalytics(p) || IsVoidOrPostponed(p))
                    .ThenByDescending(p => p.IsCurrentRevision)
                    .ThenByDescending(p => p.Id)
                    .First();
                siblingPredictionsByKey[group.Key] = best;
            }
        }

        var settledTickets = 0;

        foreach (var ticket in pendingTickets)
        {
            if (ticket.IsPreserved || ticket.Legs.Count == 0)
            {
                ticket.Status = "Preserved";
                ticket.RealizedUnitsPnl = 0m;
                ticket.SettledAtUtc = nowUtc;
                settledTickets++;
                continue;
            }

            foreach (var leg in ticket.Legs.Where(l => l.Status == "Pending"))
            {
                predictionsById.TryGetValue(leg.PredictionId, out var prediction);
                if (prediction is not null &&
                    !IsVoidOrPostponed(prediction) &&
                    !ForecastEvaluationService.IsPredictionCompletedForAnalytics(prediction) &&
                    !string.IsNullOrWhiteSpace(prediction.FixtureKey))
                {
                    var siblingKey = BuildPredictionSiblingKey(
                        prediction.FixtureKey,
                        prediction.PredictionCategory,
                        prediction.PredictedOutcome);
                    if (siblingPredictionsByKey.TryGetValue(siblingKey, out var sibling) &&
                        (ForecastEvaluationService.IsPredictionCompletedForAnalytics(sibling) || IsVoidOrPostponed(sibling)))
                    {
                        prediction = sibling;
                    }
                }

                if (prediction is not null && IsVoidOrPostponed(prediction))
                {
                    leg.Status = "Void";
                    leg.SettledAtUtc = nowUtc;
                }
                else if (prediction is not null && ForecastEvaluationService.IsPredictionCompletedForAnalytics(prediction))
                {
                    leg.Status = ForecastEvaluationService.IsPredictionCorrectForAnalytics(prediction)
                        ? "Won"
                        : "Lost";
                    leg.SettledAtUtc = nowUtc;
                }
                else if (ticket.SlateDate <= staleVoidCutoffDate)
                {
                    leg.Status = "Void";
                    leg.SettledAtUtc = nowUtc;
                }
            }

            if (ticket.Legs.Any(l => l.Status == "Lost"))
            {
                ticket.Status = "Lost";
                ticket.RealizedUnitsPnl = -ticket.RecommendedUnits;
                ticket.SettledAtUtc = nowUtc;
                settledTickets++;
            }
            else if (ticket.Legs.All(l => l.Status == "Void"))
            {
                ticket.Status = "Void";
                ticket.RealizedUnitsPnl = 0m;
                ticket.SettledAtUtc = nowUtc;
                settledTickets++;
            }
            else if (ticket.Legs.All(l => l.Status is "Won" or "Void"))
            {
                var effectiveOdds = ticket.Legs
                    .Where(l => l.Status == "Won" && l.Odds > 1.0m)
                    .Aggregate(1.0m, (acc, l) => acc * l.Odds);
                if (effectiveOdds <= 1.0m)
                {
                    effectiveOdds = ticket.CombinedOdds;
                }

                ticket.Status = "Won";
                ticket.RealizedUnitsPnl = Math.Round(ticket.RecommendedUnits * Math.Max(0m, effectiveOdds - 1.0m), 2);
                ticket.SettledAtUtc = nowUtc;
                settledTickets++;
            }
        }

        if (settledTickets > 0 || pendingTickets.Any(t => t.Legs.Any(l => l.SettledAtUtc == nowUtc)))
        {
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation("Settled {Count} Operations Tipster ticket(s).", settledTickets);
        }

        return settledTickets;
    }

    public async Task<TipsterEpisodicMemoryDto> BuildEpisodicMemoryAsync(
        int windowDays = 30,
        CancellationToken ct = default)
    {
        var todayLocal = DateTimeProvider.GetLocalDate();
        var startDate = todayLocal.AddDays(-Math.Max(1, windowDays));

        var settledTickets = await _dbContext.OperationsTicketRecords
            .AsNoTracking()
            .Where(t =>
                !t.IsPreserved &&
                (t.Status == "Won" || t.Status == "Lost") &&
                t.SlateDate >= startDate)
            .ToListAsync(ct);

        var totalUnitsWagered = settledTickets.Sum(t => t.RecommendedUnits);
        var totalRealizedPnl = settledTickets.Sum(t => t.RealizedUnitsPnl);
        var totalWon = settledTickets.Count(t => t.Status == "Won");
        var overallRoi = totalUnitsWagered > 0m
            ? (double)(totalRealizedPnl / totalUnitsWagered) * 100.0
            : 0.0;

        var pillarBreakdown = settledTickets
            .GroupBy(t => t.PillarKind)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var wagered = g.Sum(x => x.RecommendedUnits);
                var pnl = g.Sum(x => x.RealizedUnitsPnl);
                var won = g.Count(x => x.Status == "Won");
                var count = g.Count();
                return new TipsterPillarPerformanceRow(
                    PillarKind: g.Key,
                    SettledTickets: count,
                    WonTickets: won,
                    HitRate: count > 0 ? (double)won / count : 0.0,
                    UnitsWagered: wagered,
                    RealizedUnitsPnl: pnl,
                    RoiPercent: wagered > 0m ? (double)(pnl / wagered) * 100.0 : 0.0);
            })
            .ToList();

        var engineBreakdown = settledTickets
            .Where(t => !string.IsNullOrWhiteSpace(t.EngineMode))
            .GroupBy(t => t.EngineMode)
            .OrderByDescending(g => g.Count())
            .Select(g =>
            {
                var wagered = g.Sum(x => x.RecommendedUnits);
                var pnl = g.Sum(x => x.RealizedUnitsPnl);
                var won = g.Count(x => x.Status == "Won");
                var count = g.Count();
                return new TipsterEngineComparisonRow(
                    EngineMode: g.Key,
                    SettledTickets: count,
                    WonTickets: won,
                    HitRate: count > 0 ? (double)won / count : 0.0,
                    RealizedUnitsPnl: pnl,
                    RoiPercent: wagered > 0m ? (double)(pnl / wagered) * 100.0 : 0.0);
            })
            .ToList();

        var misses = await _dbContext.PredictionErrorAttributions
            .AsNoTracking()
            .Where(a => !a.OutcomeOccurred && a.MatchLocalDate >= startDate)
            .Select(a => a.PrimaryFailureTag)
            .ToListAsync(ct);

        var topFailureTags = misses
            .GroupBy(tag => tag)
            .OrderByDescending(g => g.Count())
            .Take(3)
            .Select(g => $"{g.Key} ({g.Count()})")
            .ToList();

        var activeColdPockets = await _dbContext.ColdPocketSuppressionProfiles
            .AsNoTracking()
            .Where(p => p.IsSuppressed)
            .OrderBy(p => p.RecentRoiPercent ?? 0.0)
            .Take(8)
            .Select(p => $"{p.Market.ToDisplayName()} in {p.League} (Bias {p.RecentCalibrationBias:+0.0%;-0.0%;0.0%})")
            .ToListAsync(ct);

        var driftCutoff = DateTime.UtcNow.AddHours(-48);
        var latestDrift = await _dbContext.FeatureDriftSnapshots
            .AsNoTracking()
            .Where(s => s.GeneratedAtUtc >= driftCutoff)
            .OrderByDescending(s => s.GeneratedAtUtc)
            .FirstOrDefaultAsync(ct);

        return new TipsterEpisodicMemoryDto(
            WindowDays: windowDays,
            TotalSettledTickets: settledTickets.Count,
            TotalWonTickets: totalWon,
            TotalUnitsWagered: totalUnitsWagered,
            TotalRealizedUnitsPnl: totalRealizedPnl,
            OverallRoiPercent: overallRoi,
            PillarBreakdown: pillarBreakdown,
            EngineBreakdown: engineBreakdown,
            TopFailureTags: topFailureTags,
            ActiveColdPockets: activeColdPockets,
            HasSignificantFeatureDrift: latestDrift?.HasSignificantDrift ?? false,
            DriftSummary: latestDrift?.HasSignificantDrift == true
                ? $"{latestDrift.TopDriftedFeature} PSI {latestDrift.MaxPsi:0.000}: {latestDrift.RecommendedAction}"
                : null);
    }

    private static string BuildPredictionSiblingKey(string fixtureKey, string category, string outcome) =>
        $"{fixtureKey.Trim()}|{category.Trim()}|{outcome.Trim()}";

    private static bool IsVoidOrPostponed(Prediction prediction)
    {
        var outcome = prediction.ActualOutcome?.Trim().ToLowerInvariant();
        var score = prediction.ActualScore?.Trim().ToLowerInvariant();

        return outcome is "void" or "postponed" or "cancelled" or "canc" or "abandoned"
            || score is "void" or "canc" or "postp" or "postponed" or "abandoned";
    }
}
