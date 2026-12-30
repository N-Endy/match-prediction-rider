using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Application.Services;

public class SourceComparisonService : ISourceComparisonService
{
    private const int SettlementLookbackDays = 14;

    private readonly ApplicationDbContext _dbContext;
    private readonly SourceComparisonThresholds _thresholds;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SourceComparisonService> _logger;

    public SourceComparisonService(
        ApplicationDbContext dbContext,
        IOptions<SourceComparisonThresholds> thresholds,
        ILogger<SourceComparisonService> logger,
        TimeProvider? timeProvider = null)
    {
        _dbContext = dbContext;
        _thresholds = thresholds.Value;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<int> CaptureAsync(
        IReadOnlyList<MatchData> generationMatches,
        IReadOnlyList<PredictionCandidate> forecastCandidates,
        IReadOnlyList<PredictionCandidate> publishedCandidates,
        PredictionRun run,
        CancellationToken cancellationToken = default)
    {
        if (!_thresholds.Enabled || generationMatches.Count == 0)
        {
            return 0;
        }

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var targetDates = generationMatches
            .Select(m => m.MatchLocalDate)
            .Where(d => d.HasValue)
            .Select(d => d!.Value)
            .Distinct()
            .ToList();

        if (targetDates.Count == 0)
        {
            targetDates.Add(run.TargetLocalDate);
        }

        var existingRows = await _dbContext.SourceComparisons
            .Where(row => targetDates.Contains(row.MatchLocalDate))
            .ToListAsync(cancellationToken);

        var existingByKey = existingRows.ToDictionary(
            row => (row.FixtureKey, row.MatchLocalDate, row.MarketGroup));

        var candidatesByFixture = forecastCandidates
            .GroupBy(c => c.FixtureKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PredictionCandidate>)g.ToList(), StringComparer.OrdinalIgnoreCase);

        var publishedByFixture = publishedCandidates
            .GroupBy(c => c.FixtureKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PredictionCandidate>)g.ToList(), StringComparer.OrdinalIgnoreCase);

        var touched = 0;

        // Freeze any existing rows whose kickoff has already passed.
        foreach (var existing in existingRows)
        {
            if (!existing.IsFrozen && existing.MatchDateTimeUtc.HasValue && existing.MatchDateTimeUtc.Value <= nowUtc)
            {
                existing.IsFrozen = true;
                existing.UpdatedAtUtc = nowUtc;
            }
        }

        foreach (var match in generationMatches)
        {
            if (string.IsNullOrWhiteSpace(match.FixtureKey))
            {
                continue;
            }

            candidatesByFixture.TryGetValue(match.FixtureKey, out var fixtureCandidates);
            publishedByFixture.TryGetValue(match.FixtureKey, out var fixturePublished);

            var drafts = SourceComparisonBuilder.Build(
                match,
                fixtureCandidates ?? [],
                fixturePublished ?? [],
                _thresholds);

            foreach (var draft in drafts)
            {
                var key = (draft.FixtureKey, draft.MatchLocalDate, draft.MarketGroup);
                var hasStarted = draft.MatchDateTimeUtc.HasValue && draft.MatchDateTimeUtc.Value <= nowUtc;

                if (existingByKey.TryGetValue(key, out var existing))
                {
                    if (existing.IsFrozen || hasStarted)
                    {
                        if (!existing.IsFrozen && hasStarted)
                        {
                            existing.IsFrozen = true;
                            existing.UpdatedAtUtc = nowUtc;
                        }
                        continue;
                    }

                    ApplyDraft(existing, draft, run.Id, nowUtc);
                    existing.RevisionCount++;
                    touched++;
                }
                else
                {
                    var created = new SourceComparison
                    {
                        FixtureKey = draft.FixtureKey,
                        MatchLocalDate = draft.MatchLocalDate,
                        CapturedAtUtc = nowUtc,
                        RevisionCount = 1,
                        IsFrozen = hasStarted
                    };
                    ApplyDraft(created, draft, run.Id, nowUtc);
                    _dbContext.SourceComparisons.Add(created);
                    existingByKey[key] = created;
                    touched++;
                }
            }
        }

        if (touched > 0 || _dbContext.ChangeTracker.HasChanges())
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        _logger.LogInformation(
            "Captured/updated {Count} SourceComparison row(s) for run {RunId}.",
            touched,
            run.Id);

        return touched;
    }

    public async Task<int> SettlePendingAsync(CancellationToken cancellationToken = default)
    {
        if (!_thresholds.Enabled)
        {
            return 0;
        }

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var todayLocal = DateOnly.FromDateTime(DateTimeProvider.ConvertUtcToLocal(nowUtc));
        var cutoffDate = todayLocal.AddDays(-SettlementLookbackDays);

        var pending = await _dbContext.SourceComparisons
            .Where(row => row.SettledAtUtc == null && row.MatchLocalDate >= cutoffDate)
            .ToListAsync(cancellationToken);

        if (pending.Count == 0)
        {
            return 0;
        }

        // Freeze any started rows even if not yet settled.
        foreach (var row in pending)
        {
            if (!row.IsFrozen && row.MatchDateTimeUtc.HasValue && row.MatchDateTimeUtc.Value <= nowUtc)
            {
                row.IsFrozen = true;
                row.UpdatedAtUtc = nowUtc;
            }
        }

        var pendingKeys = pending.Select(r => r.FixtureKey).Distinct().ToList();
        var pendingDates = pending.Select(r => r.MatchLocalDate).Distinct().ToList();

        // Reuse existing settled ForecastObservations (plus void rows that carry ActualScore).
        var observationScores = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(f =>
                pendingKeys.Contains(f.FixtureKey) &&
                pendingDates.Contains(f.MatchLocalDate) &&
                f.ActualScore != null &&
                (f.IsSettled || !f.IsLive))
            .OrderByDescending(f => f.IsSettled)
            .ThenByDescending(f => f.SettledAt)
            .Select(f => new
            {
                f.FixtureKey,
                f.MatchLocalDate,
                f.ActualScore,
                f.IsSettled
            })
            .ToListAsync(cancellationToken);

        var scoreByFixture = new Dictionary<(string FixtureKey, DateOnly Date), (string Score, bool IsSettled)>();
        foreach (var obs in observationScores)
        {
            var key = (obs.FixtureKey, obs.MatchLocalDate);
            if (!scoreByFixture.ContainsKey(key) && !string.IsNullOrWhiteSpace(obs.ActualScore))
            {
                var isVoid = MarketOutcomeEvaluator.IsVoidOrPostponedScore(obs.ActualScore);
                if (obs.IsSettled || isVoid)
                {
                    scoreByFixture[key] = (obs.ActualScore, obs.IsSettled);
                }
            }
        }

        var settledCount = 0;

        foreach (var row in pending)
        {
            if (!scoreByFixture.TryGetValue((row.FixtureKey, row.MatchLocalDate), out var scoreInfo))
            {
                continue;
            }

            row.ActualScore = scoreInfo.Score;
            row.IsFrozen = true;
            row.UpdatedAtUtc = nowUtc;

            if (MarketOutcomeEvaluator.IsVoidOrPostponedScore(scoreInfo.Score))
            {
                row.IsVoid = true;
                row.SourceCorrect = null;
                row.AppCorrect = null;
                row.SourceBrier = null;
                row.AppBrier = null;
                row.SettledAtUtc = nowUtc;
                settledCount++;
                continue;
            }

            if (!MarketOutcomeEvaluator.TryParseScore(scoreInfo.Score, out var homeGoals, out var awayGoals))
            {
                continue;
            }

            row.IsVoid = false;
            row.SourceCorrect = string.IsNullOrWhiteSpace(row.SourcePick)
                ? null
                : MarketOutcomeEvaluator.EvaluatePickOutcome(row.SourcePick, scoreInfo.Score);
            row.AppCorrect = string.IsNullOrWhiteSpace(row.AppPick)
                ? null
                : MarketOutcomeEvaluator.EvaluatePickOutcome(row.AppPick, scoreInfo.Score);

            row.SourceBrier = ComputeBrier(row.MarketGroup, row.SourceP1, row.SourceP2, row.SourceP3, homeGoals, awayGoals);
            row.AppBrier = ComputeBrier(row.MarketGroup, row.AppP1, row.AppP2, row.AppP3, homeGoals, awayGoals);
            row.SettledAtUtc = nowUtc;
            settledCount++;
        }

        if (_dbContext.ChangeTracker.HasChanges())
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        if (settledCount > 0)
        {
            _logger.LogInformation("Settled {Count} SourceComparison row(s).", settledCount);
        }

        return settledCount;
    }

    internal static double? ComputeBrier(
        ComparisonMarketGroup group,
        double? p1,
        double? p2,
        double? p3,
        int homeGoals,
        int awayGoals)
    {
        if (!p1.HasValue)
        {
            return null;
        }

        switch (group)
        {
            case ComparisonMarketGroup.Result:
                if (!p2.HasValue || !p3.HasValue)
                {
                    return null;
                }

                var yHome = homeGoals > awayGoals ? 1.0 : 0.0;
                var yDraw = homeGoals == awayGoals ? 1.0 : 0.0;
                var yAway = awayGoals > homeGoals ? 1.0 : 0.0;
                return Math.Pow(p1.Value - yHome, 2) +
                       Math.Pow(p2.Value - yDraw, 2) +
                       Math.Pow(p3.Value - yAway, 2);

            case ComparisonMarketGroup.Goals25:
                var yOver = homeGoals + awayGoals > 2 ? 1.0 : 0.0;
                return Math.Pow(p1.Value - yOver, 2);

            case ComparisonMarketGroup.Btts:
                var yBtts = homeGoals > 0 && awayGoals > 0 ? 1.0 : 0.0;
                return Math.Pow(p1.Value - yBtts, 2);

            default:
                return null;
        }
    }

    private static void ApplyDraft(SourceComparison target, SourceComparisonDraft draft, Guid runId, DateTime nowUtc)
    {
        target.MatchDateTimeUtc = draft.MatchDateTimeUtc;
        target.League = draft.League;
        target.HomeTeam = draft.HomeTeam;
        target.AwayTeam = draft.AwayTeam;
        target.MarketGroup = draft.MarketGroup;
        target.SourcePick = draft.SourcePick;
        target.SourceP1 = draft.SourceP1;
        target.SourceP2 = draft.SourceP2;
        target.SourceP3 = draft.SourceP3;
        target.AppPick = draft.AppPick;
        target.AppP1 = draft.AppP1;
        target.AppP2 = draft.AppP2;
        target.AppP3 = draft.AppP3;
        target.AppPublishedPick = draft.AppPublishedPick;
        target.AgreementType = draft.AgreementType;
        target.ConvictionDeltaPp = draft.ConvictionDeltaPp;
        target.PredictionRunId = runId;
        target.UpdatedAtUtc = nowUtc;
    }
}
