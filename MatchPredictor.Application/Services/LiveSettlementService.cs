using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Application.Services;

public sealed class LiveSettlementService : ILiveSettlementService
{
    private readonly ApplicationDbContext _dbContext;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LiveSettlementService> _logger;

    public LiveSettlementService(
        ApplicationDbContext dbContext,
        ILogger<LiveSettlementService> logger,
        TimeProvider? timeProvider = null)
    {
        _dbContext = dbContext;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<int> SettleTrackAsync(LiveMatchTrack track, CancellationToken cancellationToken = default)
    {
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var isVoid = track.Phase == LivePhase.Void ||
                     MarketOutcomeEvaluator.IsVoidOrPostponedScore(track.FinalRegularTimeScore);

        string? score = track.FinalRegularTimeScore;
        if (!isVoid && string.IsNullOrWhiteSpace(score) && track.Phase == LivePhase.Finished)
        {
            score = $"{track.HomeGoals}:{track.AwayGoals}";
        }

        if (!isVoid && !MarketOutcomeEvaluator.TryParseScore(score, out _, out _))
        {
            return 0;
        }

        var samples = await _dbContext.LiveModelSamples
            .Where(s => s.LiveMatchTrackId == track.Id && s.SettledAtUtc == null)
            .ToListAsync(cancellationToken);

        var recs = await _dbContext.LiveRecommendations
            .Where(r => r.LiveMatchTrackId == track.Id && r.SettledAtUtc == null)
            .ToListAsync(cancellationToken);

        var count = 0;

        foreach (var sample in samples)
        {
            if (isVoid)
            {
                sample.IsVoid = true;
                sample.OutcomeOccurred = null;
            }
            else
            {
                sample.IsVoid = false;
                sample.OutcomeOccurred = MarketOutcomeEvaluator.EvaluateLiveMarketOutcome(sample.Market, sample.Line, score);
            }
            sample.SettledAtUtc = nowUtc;
            count++;
        }

        foreach (var rec in recs)
        {
            if (isVoid)
            {
                rec.IsVoid = true;
                rec.OutcomeOccurred = null;
            }
            else
            {
                rec.IsVoid = false;
                rec.OutcomeOccurred = MarketOutcomeEvaluator.EvaluateLiveMarketOutcome(rec.Market, rec.Line, score);
            }
            rec.SettledAtUtc = nowUtc;
            count++;
        }

        if (count > 0)
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        return count;
    }

    public async Task<int> SettlePendingAsync(CancellationToken cancellationToken = default)
    {
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;

        // Find tracks that still have unsettled samples or recommendations
        var trackIdsFromSamples = await _dbContext.LiveModelSamples
            .AsNoTracking()
            .Where(s => s.SettledAtUtc == null)
            .Select(s => s.LiveMatchTrackId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var trackIdsFromRecs = await _dbContext.LiveRecommendations
            .AsNoTracking()
            .Where(r => r.SettledAtUtc == null)
            .Select(r => r.LiveMatchTrackId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var trackIds = trackIdsFromSamples.Union(trackIdsFromRecs).ToList();
        if (trackIds.Count == 0)
        {
            return 0;
        }

        var tracks = await _dbContext.LiveMatchTracks
            .Where(t => trackIds.Contains(t.Id))
            .ToListAsync(cancellationToken);

        // Fallback: hydrate missing final scores from settled ForecastObservations
        var unresolvedTracks = tracks
            .Where(t => t.Phase is not (LivePhase.Finished or LivePhase.Void) || string.IsNullOrWhiteSpace(t.FinalRegularTimeScore))
            .ToList();

        if (unresolvedTracks.Count > 0)
        {
            var keys = unresolvedTracks.Select(t => t.FixtureKey).Distinct().ToList();
            var dates = unresolvedTracks.Select(t => t.MatchLocalDate).Distinct().ToList();

            var obsScores = await _dbContext.ForecastObservations
                .AsNoTracking()
                .Where(f =>
                    keys.Contains(f.FixtureKey) &&
                    dates.Contains(f.MatchLocalDate) &&
                    f.ActualScore != null &&
                    (f.IsSettled || !f.IsLive))
                .OrderByDescending(f => f.IsSettled)
                .ThenByDescending(f => f.SettledAt)
                .Select(f => new { f.FixtureKey, f.MatchLocalDate, f.ActualScore, f.IsSettled })
                .ToListAsync(cancellationToken);

            var lookup = new Dictionary<(string, DateOnly), string>();
            foreach (var o in obsScores)
            {
                if (!string.IsNullOrWhiteSpace(o.ActualScore) &&
                    (o.IsSettled || MarketOutcomeEvaluator.IsVoidOrPostponedScore(o.ActualScore)))
                {
                    lookup.TryAdd((o.FixtureKey, o.MatchLocalDate), o.ActualScore);
                }
            }

            foreach (var track in unresolvedTracks)
            {
                if (lookup.TryGetValue((track.FixtureKey, track.MatchLocalDate), out var score))
                {
                    track.FinalRegularTimeScore = score;
                    if (MarketOutcomeEvaluator.IsVoidOrPostponedScore(score))
                    {
                        track.Phase = LivePhase.Void;
                    }
                    else if (MarketOutcomeEvaluator.TryParseScore(score, out var hg, out var ag))
                    {
                        track.HomeGoals = hg;
                        track.AwayGoals = ag;
                        track.Phase = LivePhase.Finished;
                    }
                    track.LastChangeUtc = nowUtc;
                }
            }
        }

        var totalSettled = 0;
        foreach (var track in tracks.Where(t => t.Phase is LivePhase.Finished or LivePhase.Void))
        {
            totalSettled += await SettleTrackAsync(track, cancellationToken);
        }

        if (totalSettled > 0)
        {
            _logger.LogInformation("Settled {Count} pending live model sample/recommendation row(s).", totalSettled);
        }

        return totalSettled;
    }
}
