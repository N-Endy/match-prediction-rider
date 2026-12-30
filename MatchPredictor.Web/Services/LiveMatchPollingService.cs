using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Web.Services;

/// <summary>
/// Window-gated background poller for live published predictions.
/// Runs in-process on the worker (0 Hangfire rows) and sleeps with zero outbound HTTP traffic
/// whenever no tracked fixture is inside [kickoff - 5m, kickoff + 135m].
/// </summary>
public sealed class LiveMatchPollingService : BackgroundService
{
    private static readonly TimeSpan WindowLead = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan WindowTrail = TimeSpan.FromMinutes(135);
    private static readonly TimeSpan TrackRefreshInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxIdleSleep = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan KickoffTolerance = TimeSpan.FromMinutes(20);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly LiveTrackerSettings _settings;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LiveMatchPollingService> _logger;

    private DateTime _lastTrackRefreshUtc = DateTime.MinValue;

    public LiveMatchPollingService(
        IServiceScopeFactory scopeFactory,
        IOptions<LiveTrackerSettings> settings,
        ILogger<LiveMatchPollingService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _settings = settings.Value;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "LiveMatchPollingService started (poll={PollSec}s, model={ModelEnabled}).",
            _settings.EffectivePollSeconds,
            _settings.ModelEnabled);

        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                delay = await ExecuteTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "LiveMatchPollingService tick failed; retrying after poll interval.");
                delay = TimeSpan.FromSeconds(_settings.EffectivePollSeconds);
            }

            try
            {
                await Task.Delay(delay, _timeProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal async Task<TimeSpan> ExecuteTickAsync(CancellationToken cancellationToken)
    {
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var liveClient = scope.ServiceProvider.GetRequiredService<ILiveScoreLiveClient>();
        var lambdaResolver = scope.ServiceProvider.GetRequiredService<IPreMatchGoalExpectationResolver>();
        var orchestrator = scope.ServiceProvider.GetRequiredService<ILiveModelOrchestrator>();
        var settlement = scope.ServiceProvider.GetRequiredService<ILiveSettlementService>();

        if (nowUtc - _lastTrackRefreshUtc >= TrackRefreshInterval)
        {
            await RefreshTrackedFixturesAsync(db, lambdaResolver, nowUtc, cancellationToken);
            _lastTrackRefreshUtc = nowUtc;
        }

        var activeWindowStart = nowUtc - WindowTrail;
        var activeWindowEnd = nowUtc + TimeSpan.FromMinutes(5);

        var activeTracks = await db.LiveMatchTracks
            .Where(t =>
                t.Phase != LivePhase.Finished &&
                t.Phase != LivePhase.Void &&
                t.KickoffUtc != null &&
                t.KickoffUtc >= activeWindowStart &&
                t.KickoffUtc <= activeWindowEnd)
            .ToListAsync(cancellationToken);

        if (activeTracks.Count == 0)
        {
            var nextKickoff = await db.Predictions
                .AsNoTracking()
                .Where(p =>
                    p.IsCurrentRevision &&
                    p.WasPublished &&
                    p.MatchDateTime != null &&
                    p.MatchDateTime > nowUtc &&
                    p.MatchDateTime <= nowUtc.AddHours(24))
                .OrderBy(p => p.MatchDateTime)
                .Select(p => p.MatchDateTime)
                .FirstOrDefaultAsync(cancellationToken);

            var sleep = MaxIdleSleep;
            if (nextKickoff.HasValue)
            {
                var untilWindow = nextKickoff.Value - TimeSpan.FromMinutes(5) - nowUtc;
                if (untilWindow > TimeSpan.Zero && untilWindow < sleep)
                {
                    sleep = untilWindow;
                }
                else if (untilWindow <= TimeSpan.Zero)
                {
                    sleep = TimeSpan.FromSeconds(_settings.EffectivePollSeconds);
                }
            }

            _logger.LogDebug("Live tracker idle (0 active fixtures); sleeping {SleepSeconds:0}s.", sleep.TotalSeconds);
            return sleep;
        }

        var utcTodayStart = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, 0, 0, 0, DateTimeKind.Utc);
        var includeYesterdayUtc = activeTracks.Any(t => t.KickoffUtc.HasValue && t.KickoffUtc.Value < utcTodayStart);

        var fetch = await liveClient.FetchLiveStatesAsync(includeYesterdayUtc, cancellationToken);
        if (!fetch.Succeeded)
        {
            foreach (var track in activeTracks)
            {
                track.FeedFailureCount++;
            }

            if (fetch.CircuitBreakerOpen)
            {
                db.ScrapingLogs.Add(new ScrapingLog
                {
                    EventName = ScrapingEventNames.LiveTracker,
                    Timestamp = nowUtc,
                    Status = "Warning",
                    Message = fetch.ErrorMessage ?? "LiveScore circuit breaker opened."
                });
            }

            await db.SaveChangesAsync(cancellationToken);
            return TimeSpan.FromSeconds(_settings.EffectivePollSeconds);
        }

        var byEventId = fetch.Events
            .Where(e => !string.IsNullOrWhiteSpace(e.EventId))
            .GroupBy(e => e.EventId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var changedTracks = new List<(LiveMatchTrack Track, LiveMatchStateSnapshot Previous)>();
        var finishedOrVoidTracks = new List<LiveMatchTrack>();

        foreach (var track in activeTracks)
        {
            LiveScoreEventState? matched = null;
            if (!string.IsNullOrWhiteSpace(track.LiveScoreEventId))
            {
                byEventId.TryGetValue(track.LiveScoreEventId, out matched);
            }

            matched ??= MatchEvent(track, fetch.Events);
            if (matched is null)
            {
                continue;
            }

            var prev = new LiveMatchStateSnapshot(
                track.Phase,
                track.Minute,
                track.StoppageMinute,
                track.HomeGoals,
                track.AwayGoals,
                track.HtHomeGoals,
                track.HtAwayGoals,
                track.HomeRedCards,
                track.AwayRedCards);

            var eventIdChanged = string.IsNullOrWhiteSpace(track.LiveScoreEventId) && !string.IsNullOrWhiteSpace(matched.EventId);
            var meaningfulChange = HasMeaningfulChange(prev, matched) || eventIdChanged;

            if (eventIdChanged)
            {
                track.LiveScoreEventId = matched.EventId;
            }

            track.LastFeedUpdateUtc = nowUtc;
            track.FeedFailureCount = 0;

            if (meaningfulChange)
            {
                track.Phase = matched.Phase;
                track.Minute = matched.Minute;
                track.StoppageMinute = matched.StoppageMinute;
                track.HomeGoals = matched.HomeGoals;
                track.AwayGoals = matched.AwayGoals;
                track.HtHomeGoals = matched.HtHomeGoals ?? track.HtHomeGoals;
                track.HtAwayGoals = matched.HtAwayGoals ?? track.HtAwayGoals;
                track.HomeRedCards = matched.HomeRedCards;
                track.AwayRedCards = matched.AwayRedCards;
                track.LastChangeUtc = nowUtc;

                if (matched.Phase == LivePhase.Finished)
                {
                    track.FinalRegularTimeScore = matched.RegularTimeScore ?? $"{matched.HomeGoals}:{matched.AwayGoals}";
                    finishedOrVoidTracks.Add(track);
                }
                else if (matched.Phase == LivePhase.Void)
                {
                    track.FinalRegularTimeScore = matched.RawStatus;
                    finishedOrVoidTracks.Add(track);
                }

                changedTracks.Add((track, prev));
            }
        }

        if (db.ChangeTracker.HasChanges())
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        if (_settings.ModelEnabled)
        {
            foreach (var (track, prev) in changedTracks)
            {
                try
                {
                    await orchestrator.OnStateChangedAsync(track, prev, cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "In-play model orchestrator failed for track {TrackId}.", track.Id);
                }
            }
        }

        foreach (var doneTrack in finishedOrVoidTracks)
        {
            try
            {
                await settlement.SettleTrackAsync(doneTrack, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Live settlement failed for finished track {TrackId}.", doneTrack.Id);
            }
        }

        return TimeSpan.FromSeconds(_settings.EffectivePollSeconds);
    }

    internal async Task RefreshTrackedFixturesAsync(
        ApplicationDbContext db,
        IPreMatchGoalExpectationResolver lambdaResolver,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var windowStart = nowUtc - WindowTrail;
        var windowEnd = nowUtc + WindowLead;

        var candidates = await db.Predictions
            .AsNoTracking()
            .Where(p =>
                p.IsCurrentRevision &&
                p.WasPublished &&
                p.MatchDateTime != null &&
                p.MatchDateTime >= windowStart &&
                p.MatchDateTime <= windowEnd)
            .ToListAsync(cancellationToken);

        if (candidates.Count == 0)
        {
            return;
        }

        var grouped = candidates
            .Where(p => !string.IsNullOrWhiteSpace(p.FixtureKey))
            .GroupBy(p => (p.FixtureKey, p.MatchLocalDate))
            .Select(g => g.First())
            .ToList();

        var keys = grouped.Select(g => g.FixtureKey).Distinct().ToList();
        var dates = grouped.Select(g => g.MatchLocalDate).Distinct().ToList();

        var existingKeys = (await db.LiveMatchTracks
            .AsNoTracking()
            .Where(t => keys.Contains(t.FixtureKey) && dates.Contains(t.MatchLocalDate))
            .Select(t => new { t.FixtureKey, t.MatchLocalDate })
            .ToListAsync(cancellationToken))
            .Select(x => (x.FixtureKey, x.MatchLocalDate))
            .ToHashSet();

        var inserted = 0;
        foreach (var p in grouped)
        {
            if (existingKeys.Contains((p.FixtureKey, p.MatchLocalDate)))
            {
                continue;
            }

            var resolvedLambda = await lambdaResolver.ResolveAsync(
                p.FixtureKey,
                p.MatchLocalDate,
                p.HomeTeam,
                p.AwayTeam,
                p.League,
                cancellationToken);

            db.LiveMatchTracks.Add(new LiveMatchTrack
            {
                FixtureKey = p.FixtureKey,
                MatchLocalDate = p.MatchLocalDate,
                KickoffUtc = p.MatchDateTime,
                League = p.League,
                HomeTeam = p.HomeTeam,
                AwayTeam = p.AwayTeam,
                Phase = LivePhase.Scheduled,
                PreMatchLambdaHome = resolvedLambda?.LambdaHome,
                PreMatchLambdaAway = resolvedLambda?.LambdaAway,
                LambdaSource = resolvedLambda?.Source ?? string.Empty,
                LastChangeUtc = nowUtc,
                CreatedAtUtc = nowUtc
            });
            inserted++;
        }

        if (inserted > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Added {Count} fixture(s) to LiveMatchTracks.", inserted);
        }
    }

    internal static bool HasMeaningfulChange(LiveMatchStateSnapshot prev, LiveScoreEventState next)
    {
        if (prev.Phase != next.Phase ||
            prev.HomeGoals != next.HomeGoals ||
            prev.AwayGoals != next.AwayGoals ||
            prev.HomeRedCards != next.HomeRedCards ||
            prev.AwayRedCards != next.AwayRedCards)
        {
            return true;
        }

        if (prev.Minute.HasValue != next.Minute.HasValue)
        {
            return true;
        }

        if (prev.Minute.HasValue && next.Minute.HasValue && next.Minute.Value - prev.Minute.Value >= 5)
        {
            return true;
        }

        return false;
    }

    private static LiveScoreEventState? MatchEvent(LiveMatchTrack track, IReadOnlyList<LiveScoreEventState> events)
    {
        LiveScoreEventState? best = null;
        var bestScore = 0.0;

        foreach (var ev in events)
        {
            if (track.KickoffUtc.HasValue && Math.Abs((ev.KickoffUtc - track.KickoffUtc.Value).TotalMinutes) > KickoffTolerance.TotalMinutes)
            {
                continue;
            }

            var homeMatch = TeamIdentityMatcher.GetTeamMatchResult(track.HomeTeam, ev.HomeTeam, track.League, ev.League);
            if (!homeMatch.IsMatch)
            {
                continue;
            }

            var awayMatch = TeamIdentityMatcher.GetTeamMatchResult(track.AwayTeam, ev.AwayTeam, track.League, ev.League);
            if (!awayMatch.IsMatch)
            {
                continue;
            }

            var score = homeMatch.Score + awayMatch.Score;
            if (!string.IsNullOrWhiteSpace(track.League) &&
                !string.IsNullOrWhiteSpace(ev.League) &&
                ev.League.Contains(track.League, StringComparison.OrdinalIgnoreCase))
            {
                score += 0.5;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = ev;
            }
        }

        return best;
    }
}
