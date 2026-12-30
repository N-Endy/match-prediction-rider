using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Statistics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Application.Services;

/// <summary>
/// Runs the pure in-play probability model on persisted state changes, writes periodic
/// and event-driven calibration samples, and triggers shadow/visible recommendation evaluation.
/// </summary>
public sealed class LiveModelOrchestrator : ILiveModelOrchestrator
{
    private static readonly int[] SampleMinuteBuckets = [15, 30, 45, 60, 75];

    private readonly ApplicationDbContext _dbContext;
    private readonly LiveRecommendationService _recommendationService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LiveModelOrchestrator> _logger;

    public LiveModelOrchestrator(
        ApplicationDbContext dbContext,
        LiveRecommendationService recommendationService,
        ILogger<LiveModelOrchestrator> logger,
        TimeProvider? timeProvider = null)
    {
        _dbContext = dbContext;
        _recommendationService = recommendationService;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task OnStateChangedAsync(
        LiveMatchTrack track,
        LiveMatchStateSnapshot? previousState,
        CancellationToken cancellationToken = default)
    {
        if (!track.PreMatchLambdaHome.HasValue || !track.PreMatchLambdaAway.HasValue)
        {
            return;
        }

        if (track.Phase is not (LivePhase.FirstHalf or LivePhase.HalfTime or LivePhase.SecondHalf))
        {
            return;
        }

        var currentState = new LiveMatchStateSnapshot(
            track.Phase,
            track.Minute,
            track.StoppageMinute,
            track.HomeGoals,
            track.AwayGoals,
            track.HtHomeGoals,
            track.HtAwayGoals,
            track.HomeRedCards,
            track.AwayRedCards);

        var minute = track.Phase == LivePhase.HalfTime ? 45 : (track.Minute ?? 0);
        var scoreChanged = previousState is not null &&
                           (previousState.HomeGoals != track.HomeGoals || previousState.AwayGoals != track.AwayGoals);
        var cardsChanged = previousState is not null &&
                           (previousState.HomeRedCards != track.HomeRedCards || previousState.AwayRedCards != track.AwayRedCards);

        var output = InPlayProbabilityModel.Compute(
            track.PreMatchLambdaHome.Value,
            track.PreMatchLambdaAway.Value,
            currentState);

        var naiveOutput = InPlayProbabilityModel.Compute(
            track.PreMatchLambdaHome.Value,
            track.PreMatchLambdaAway.Value,
            currentState,
            naiveBaseline: true);

        // Determine whether to record calibration samples on this tick
        var bucketMinute = ResolveDueBucket(minute, track.Phase);
        var shouldSampleForEvent = (scoreChanged || cardsChanged) && minute >= 5;

        if (bucketMinute.HasValue || shouldSampleForEvent)
        {
            var existingMinutes = await _dbContext.LiveModelSamples
                .AsNoTracking()
                .Where(s => s.LiveMatchTrackId == track.Id)
                .Select(s => new { s.Minute, s.HomeGoals, s.AwayGoals, s.HomeRedCards, s.AwayRedCards })
                .Distinct()
                .ToListAsync(cancellationToken);

            var alreadySampledExactState = existingMinutes.Any(e =>
                e.Minute == minute &&
                e.HomeGoals == track.HomeGoals &&
                e.AwayGoals == track.AwayGoals &&
                e.HomeRedCards == track.HomeRedCards &&
                e.AwayRedCards == track.AwayRedCards);

            var bucketAlreadySampled = bucketMinute.HasValue &&
                existingMinutes.Any(e => Math.Abs(e.Minute - bucketMinute.Value) <= 3);

            if (!alreadySampledExactState && (shouldSampleForEvent || (bucketMinute.HasValue && !bucketAlreadySampled)))
            {
                var sampleMinute = shouldSampleForEvent ? minute : bucketMinute!.Value;
                AppendSamples(track, currentState, sampleMinute, output, naiveOutput);
            }
        }

        // Load promoted markets for gating
        var promotedMarkets = await _dbContext.LiveMarketGateStates
            .AsNoTracking()
            .Where(g => g.IsPromoted)
            .Select(g => g.Market)
            .ToListAsync(cancellationToken);

        await _recommendationService.EvaluateAsync(
            track,
            currentState,
            output,
            scoreChanged,
            promotedMarkets.ToHashSet(),
            cancellationToken);

        if (_dbContext.ChangeTracker.HasChanges())
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    private void AppendSamples(
        LiveMatchTrack track,
        LiveMatchStateSnapshot state,
        int sampleMinute,
        InPlayModelOutput model,
        InPlayModelOutput naive)
    {
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var total = state.HomeGoals + state.AwayGoals;

        void Add(LiveMarket market, decimal? line, double prob, double naiveProb)
        {
            _dbContext.LiveModelSamples.Add(new LiveModelSample
            {
                LiveMatchTrackId = track.Id,
                Minute = sampleMinute,
                HomeGoals = state.HomeGoals,
                AwayGoals = state.AwayGoals,
                HomeRedCards = state.HomeRedCards,
                AwayRedCards = state.AwayRedCards,
                Market = market,
                Line = line,
                ModelProbability = Math.Round(prob, 4),
                NaiveBaselineProbability = Math.Round(naiveProb, 4),
                ModelVersion = InPlayProbabilityModel.CurrentModelVersion,
                CreatedAtUtc = nowUtc
            });
        }

        Add(LiveMarket.HomeWin, null, model.HomeWin, naive.HomeWin);
        Add(LiveMarket.Draw, null, model.Draw, naive.Draw);
        Add(LiveMarket.AwayWin, null, model.AwayWin, naive.AwayWin);
        Add(LiveMarket.Dc1X, null, model.Dc1X, naive.Dc1X);
        Add(LiveMarket.DcX2, null, model.DcX2, naive.DcX2);
        Add(LiveMarket.Dc12, null, model.Dc12, naive.Dc12);

        if (state.HomeGoals == 0 || state.AwayGoals == 0)
        {
            Add(LiveMarket.BttsYes, null, model.BttsYes, naive.BttsYes);
            Add(LiveMarket.BttsNo, null, model.BttsNo, naive.BttsNo);
        }

        var nextLine = total + 0.5m;
        if (model.OverLines.TryGetValue(nextLine, out var ovNext) && naive.OverLines.TryGetValue(nextLine, out var nOvNext))
        {
            Add(LiveMarket.OverLine, nextLine, ovNext, nOvNext);
            Add(LiveMarket.UnderLine, nextLine, model.UnderLines[nextLine], naive.UnderLines[nextLine]);
        }

        if (total <= 2 && nextLine != 2.5m &&
            model.OverLines.TryGetValue(2.5m, out var ov25) &&
            naive.OverLines.TryGetValue(2.5m, out var nOv25))
        {
            Add(LiveMarket.OverLine, 2.5m, ov25, nOv25);
            Add(LiveMarket.UnderLine, 2.5m, model.UnderLines[2.5m], naive.UnderLines[2.5m]);
        }
    }

    private static int? ResolveDueBucket(int minute, LivePhase phase)
    {
        if (phase == LivePhase.HalfTime)
        {
            return 45;
        }

        foreach (var bucket in SampleMinuteBuckets)
        {
            if (minute >= bucket && minute <= bucket + 3)
            {
                return bucket;
            }
        }

        return null;
    }
}
