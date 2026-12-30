using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Statistics;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Application.Services;

public sealed class LiveTrackerQueries : ILiveTrackerQueries
{
    private const string CacheKey = "admin-live-dashboard-state";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StaleFeedThreshold = TimeSpan.FromMinutes(3);

    private readonly ApplicationDbContext _dbContext;
    private readonly ILiveModelEvaluationService _evaluationService;
    private readonly LiveTrackerSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _timeProvider;

    public LiveTrackerQueries(
        ApplicationDbContext dbContext,
        ILiveModelEvaluationService evaluationService,
        IOptions<LiveTrackerSettings> settings,
        IMemoryCache cache,
        TimeProvider? timeProvider = null)
    {
        _dbContext = dbContext;
        _evaluationService = evaluationService;
        _settings = settings.Value;
        _cache = cache;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<LiveDashboardState> GetDashboardStateAsync(CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(CacheKey, out LiveDashboardState? cached) && cached is not null)
        {
            return cached;
        }

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var todayLocal = DateOnly.FromDateTime(DateTimeProvider.ConvertUtcToLocal(nowUtc));
        var yesterdayLocal = todayLocal.AddDays(-1);
        var upcomingCutoffUtc = nowUtc.AddHours(3);

        var tracks = await _dbContext.LiveMatchTracks
            .AsNoTracking()
            .Where(t => t.MatchLocalDate >= yesterdayLocal && t.MatchLocalDate <= todayLocal.AddDays(1))
            .OrderBy(t => t.KickoffUtc)
            .ToListAsync(cancellationToken);

        var fixtureKeys = tracks.Select(t => t.FixtureKey).Distinct().ToList();

        // Also include upcoming published predictions (next 3h) even before a track row exists
        var publishedPredictions = await _dbContext.Predictions
            .AsNoTracking()
            .Where(p =>
                p.IsCurrentRevision &&
                p.WasPublished &&
                (fixtureKeys.Contains(p.FixtureKey) ||
                 (p.MatchDateTime != null && p.MatchDateTime >= nowUtc.AddMinutes(-15) && p.MatchDateTime <= upcomingCutoffUtc)))
            .ToListAsync(cancellationToken);

        var predsByFixture = publishedPredictions
            .GroupBy(p => p.FixtureKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var gateReports = _settings.ModelEnabled
            ? await _evaluationService.EvaluateAllMarketsAsync(persistGateStates: false, cancellationToken)
            : [];

        var promotedSet = gateReports.Where(g => g.IsPromoted).Select(g => g.Market).ToHashSet();

        var liveNow = new List<LiveTrackView>();
        var upcoming = new List<LiveTrackView>();
        var finishedToday = new List<LiveTrackView>();
        var seenUpcomingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var track in tracks)
        {
            predsByFixture.TryGetValue(track.FixtureKey, out var picks);
            var view = BuildTrackView(track, picks ?? [], promotedSet);

            if (track.Phase is LivePhase.FirstHalf or LivePhase.HalfTime or LivePhase.SecondHalf or LivePhase.ExtraTime)
            {
                liveNow.Add(view);
            }
            else if (track.Phase is LivePhase.Finished or LivePhase.Void)
            {
                if (track.MatchLocalDate == todayLocal)
                {
                    finishedToday.Add(view);
                }
            }
            else if (track.KickoffUtc.HasValue && track.KickoffUtc.Value <= upcomingCutoffUtc && track.KickoffUtc.Value >= nowUtc.AddMinutes(-15))
            {
                upcoming.Add(view);
                seenUpcomingKeys.Add(track.FixtureKey);
            }
        }

        // Add any upcoming published fixtures not yet in LiveMatchTracks
        foreach (var (fixtureKey, picks) in predsByFixture)
        {
            if (seenUpcomingKeys.Contains(fixtureKey) || tracks.Any(t => t.FixtureKey.Equals(fixtureKey, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var first = picks[0];
            if (!first.MatchDateTime.HasValue || first.MatchDateTime.Value > upcomingCutoffUtc || first.MatchDateTime.Value < nowUtc.AddMinutes(-15))
            {
                continue;
            }

            var syntheticTrack = new LiveMatchTrack
            {
                Id = 0,
                FixtureKey = fixtureKey,
                MatchLocalDate = first.MatchLocalDate,
                KickoffUtc = first.MatchDateTime,
                League = first.League,
                HomeTeam = first.HomeTeam,
                AwayTeam = first.AwayTeam,
                Phase = LivePhase.Scheduled
            };

            upcoming.Add(BuildTrackView(syntheticTrack, picks, promotedSet));
        }

        upcoming = upcoming.OrderBy(u => u.KickoffUtc ?? DateTime.MaxValue).ToList();
        finishedToday = finishedToday.OrderByDescending(f => f.KickoffUtc ?? DateTime.MinValue).ToList();

        var recentRecsRaw = _settings.ModelEnabled
            ? await _dbContext.LiveRecommendations
                .AsNoTracking()
                .Include(r => r.Track)
                .OrderByDescending(r => r.IssuedAtUtc)
                .Take(60)
                .ToListAsync(cancellationToken)
            : [];

        var recViews = recentRecsRaw.Select(r => new LiveRecommendationView(
            r.Id,
            r.LiveMatchTrackId,
            r.Track?.League ?? string.Empty,
            r.Track?.HomeTeam ?? string.Empty,
            r.Track?.AwayTeam ?? string.Empty,
            r.IssuedAtUtc,
            r.IssuedMinute,
            r.ScoreAtIssue,
            r.Market,
            r.Line,
            r.Outcome,
            r.ModelProbability,
            r.FairOdds,
            r.OfferedOdds,
            r.EdgePct,
            r.ValidUntilUtc,
            r.ValidUntilUtc <= nowUtc,
            r.IsShadow,
            r.Rationale,
            r.OutcomeOccurred,
            r.IsVoid)).ToList();

        var visiblePicks = _settings.PicksVisible
            ? recViews.Where(r => !r.IsShadow && promotedSet.Contains(r.Market)).ToList()
            : [];

        var lastFeedUpdateUtc = liveNow
            .Select(t => t.LastFeedUpdateUtc)
            .Where(d => d.HasValue)
            .OrderByDescending(d => d)
            .FirstOrDefault();

        var isFeedStale = liveNow.Count > 0 &&
                          (!lastFeedUpdateUtc.HasValue || nowUtc - lastFeedUpdateUtc.Value > StaleFeedThreshold);

        var result = new LiveDashboardState(
            nowUtc,
            _settings.Enabled,
            _settings.ModelEnabled,
            _settings.PicksVisible,
            lastFeedUpdateUtc,
            isFeedStale,
            liveNow,
            upcoming,
            finishedToday,
            visiblePicks,
            recViews,
            gateReports);

        _cache.Set(CacheKey, result, CacheDuration);
        return result;
    }

    private LiveTrackView BuildTrackView(
        LiveMatchTrack track,
        IReadOnlyList<Prediction> predictions,
        IReadOnlySet<LiveMarket> promotedMarkets)
    {
        var state = new LiveMatchStateSnapshot(
            track.Phase,
            track.Minute,
            track.StoppageMinute,
            track.HomeGoals,
            track.AwayGoals,
            track.HtHomeGoals,
            track.HtAwayGoals,
            track.HomeRedCards,
            track.AwayRedCards);

        InPlayModelOutput? modelOutput = null;
        if (_settings.ModelEnabled &&
            track.PreMatchLambdaHome.HasValue &&
            track.PreMatchLambdaAway.HasValue &&
            track.Phase is LivePhase.FirstHalf or LivePhase.HalfTime or LivePhase.SecondHalf or LivePhase.ExtraTime or LivePhase.Finished)
        {
            modelOutput = InPlayProbabilityModel.Compute(
                track.PreMatchLambdaHome.Value,
                track.PreMatchLambdaAway.Value,
                state);
        }

        var pickViews = predictions.Select(p =>
        {
            PredictionMarketExtensions.TryFromCategory(p.PredictionCategory, out var market);
            var status = LivePickStatusEvaluator.Evaluate(market, p.PredictedOutcome, state, track.HomeTeam, track.AwayTeam);
            var liveProb = modelOutput is not null
                ? InPlayProbabilityModel.EvaluatePreMatchPickProbability(market, p.PredictedOutcome, modelOutput, state)
                : null;
            var mappedLiveMarket = MapToLiveMarket(market, p.PredictedOutcome);
            var isPromoted = mappedLiveMarket.HasValue && promotedMarkets.Contains(mappedLiveMarket.Value);

            return new LivePickView(
                p.Id,
                p.PredictionCategory,
                p.PredictedOutcome,
                p.ConfidenceScore,
                status,
                liveProb.HasValue ? Math.Round(liveProb.Value, 4) : null,
                isPromoted);
        }).ToList();

        return new LiveTrackView(
            track.Id,
            track.FixtureKey,
            track.League,
            track.HomeTeam,
            track.AwayTeam,
            track.KickoffUtc,
            track.Phase,
            track.Minute,
            track.StoppageMinute,
            track.HomeGoals,
            track.AwayGoals,
            track.HtHomeGoals,
            track.HtAwayGoals,
            track.HomeRedCards,
            track.AwayRedCards,
            track.PreMatchLambdaHome.HasValue && track.PreMatchLambdaAway.HasValue,
            track.LambdaSource,
            track.LastFeedUpdateUtc,
            track.FinalRegularTimeScore,
            pickViews);
    }

    private static LiveMarket? MapToLiveMarket(PredictionMarket market, string outcome) =>
        market switch
        {
            PredictionMarket.HomeWin => LiveMarket.HomeWin,
            PredictionMarket.Draw => LiveMarket.Draw,
            PredictionMarket.AwayWin => LiveMarket.AwayWin,
            PredictionMarket.Over25Goals or PredictionMarket.Over15Goals => LiveMarket.OverLine,
            PredictionMarket.Under25Goals => LiveMarket.UnderLine,
            PredictionMarket.BothTeamsScore => outcome.Contains("No", StringComparison.OrdinalIgnoreCase) ? LiveMarket.BttsNo : LiveMarket.BttsYes,
            PredictionMarket.DoubleChance => outcome.Trim().ToLowerInvariant() switch
            {
                "x2" => LiveMarket.DcX2,
                "12" => LiveMarket.Dc12,
                _ => LiveMarket.Dc1X
            },
            _ => null
        };
}
