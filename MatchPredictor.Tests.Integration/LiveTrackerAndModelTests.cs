using MatchPredictor.Application.Services;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Infrastructure.Statistics;
using MatchPredictor.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class LiveTrackerAndModelTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public FakeTimeProvider(DateTimeOffset now) => Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeLiveClient : ILiveScoreLiveClient
    {
        public int FetchCount { get; private set; }
        public IReadOnlyList<LiveScoreEventState> NextEvents { get; set; } = [];

        public Task<LiveFeedFetchResult> FetchLiveStatesAsync(bool includeYesterdayUtc, CancellationToken cancellationToken = default)
        {
            FetchCount++;
            return Task.FromResult(new LiveFeedFetchResult(true, NextEvents));
        }
    }

    private static ServiceProvider BuildServices(string dbName, FakeTimeProvider clock, FakeLiveClient liveClient, bool modelEnabled = true)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ILiveScoreLiveClient>(liveClient);
        services.AddScoped<IPreMatchGoalExpectationResolver, PreMatchGoalExpectationResolver>();
        services.AddScoped<LiveRecommendationService>();
        services.AddScoped<ILiveModelOrchestrator, LiveModelOrchestrator>();
        services.AddScoped<ILiveSettlementService, LiveSettlementService>();
        services.AddScoped<ILiveModelEvaluationService, LiveModelEvaluationService>();
        services.AddLogging();
        services.Configure<LiveTrackerSettings>(opts =>
        {
            opts.Enabled = true;
            opts.PollSeconds = 60;
            opts.ModelEnabled = modelEnabled;
        });
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task PollingService_IdleOutsideWindow_AndTracksSamplesAndSettlesFullTimeline()
    {
        var kickoff = new DateTime(2026, 12, 30, 18, 0, 0, DateTimeKind.Utc);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        var client = new FakeLiveClient();
        using var sp = BuildServices(nameof(PollingService_IdleOutsideWindow_AndTracksSamplesAndSettlesFullTimeline), clock, client);

        // Seed published prediction + calibrated forecast observations for lambda solving
        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var date = new DateOnly(2026, 12, 30);
            const string fk = "2026-12-30|epl|arsenal|chelsea";

            db.Predictions.Add(new Prediction
            {
                FixtureKey = fk,
                Date = "30-12-2026",
                Time = "19:00",
                MatchLocalDate = date,
                MatchDateTime = kickoff,
                League = "Premier League",
                HomeTeam = "Arsenal",
                AwayTeam = "Chelsea",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                IsCurrentRevision = true,
                WasPublished = true
            });

            var pre = InPlayProbabilityModel.Compute(1.8, 1.1, new LiveMatchStateSnapshot(LivePhase.Scheduled, null, null, 0, 0, null, null, 0, 0));
            db.ForecastObservations.AddRange(
                new ForecastObservation { FixtureKey = fk, MatchLocalDate = date, IsCurrentRevision = true, Market = PredictionMarket.HomeWin, CalibratedProbability = pre.HomeWin },
                new ForecastObservation { FixtureKey = fk, MatchLocalDate = date, IsCurrentRevision = true, Market = PredictionMarket.Draw, CalibratedProbability = pre.Draw },
                new ForecastObservation { FixtureKey = fk, MatchLocalDate = date, IsCurrentRevision = true, Market = PredictionMarket.AwayWin, CalibratedProbability = pre.AwayWin },
                new ForecastObservation { FixtureKey = fk, MatchLocalDate = date, IsCurrentRevision = true, Market = PredictionMarket.Over25Goals, CalibratedProbability = pre.OverLines[2.5m] });
            await db.SaveChangesAsync();
        }

        var poller = new LiveMatchPollingService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IOptions<LiveTrackerSettings>>(),
            NullLogger<LiveMatchPollingService>.Instance,
            clock);

        // 1. Six hours before kickoff: ZERO outbound requests
        await poller.ExecuteTickAsync(CancellationToken.None);
        Assert.Equal(0, client.FetchCount);

        // Helper to push a timeline event
        async Task TickAt(int minutesFromKickoff, LivePhase phase, int? min, int hg, int ag, string? rt = null)
        {
            clock.Now = new DateTimeOffset(kickoff.AddMinutes(minutesFromKickoff), TimeSpan.Zero);
            client.NextEvents =
            [
                new LiveScoreEventState(
                    "livescore:999", "England - Premier League", "Arsenal", "Chelsea",
                    kickoff, phase == LivePhase.Finished ? "FT" : $"{min}'", phase, min, null,
                    hg, ag, min >= 45 ? 1 : null, min >= 45 ? 0 : null, 0, 0, rt)
            ];
            await poller.ExecuteTickAsync(CancellationToken.None);
        }

        // 2. Simulate full match timeline: 15' -> goal at 22' -> HT -> 60' -> 75' -> FT (2:1)
        await TickAt(15, LivePhase.FirstHalf, 15, 0, 0);
        Assert.Equal(1, client.FetchCount);
        await TickAt(22, LivePhase.FirstHalf, 22, 1, 0);
        await TickAt(50, LivePhase.HalfTime, 45, 1, 0);
        await TickAt(75, LivePhase.SecondHalf, 60, 1, 0);
        await TickAt(90, LivePhase.SecondHalf, 75, 2, 1);
        await TickAt(110, LivePhase.Finished, 90, 2, 1, "2:1");

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var track = await db.LiveMatchTracks.SingleAsync();
            Assert.Equal("livescore:999", track.LiveScoreEventId);
            Assert.Equal("ImpliedFromApp", track.LambdaSource);
            Assert.Equal(LivePhase.Finished, track.Phase);
            Assert.Equal("2:1", track.FinalRegularTimeScore);

            var samples = await db.LiveModelSamples.ToListAsync();
            Assert.True(samples.Count >= 40, $"Expected samples across 5 buckets/events, got {samples.Count}");
            Assert.All(samples, s =>
            {
                Assert.NotNull(s.SettledAtUtc);
                Assert.NotNull(s.OutcomeOccurred);
                Assert.False(s.IsVoid);
            });

            var recs = await db.LiveRecommendations.ToListAsync();
            Assert.All(recs, r =>
            {
                Assert.True(r.IsShadow); // No market promoted yet
                Assert.NotNull(r.SettledAtUtc);
                Assert.NotNull(r.OutcomeOccurred);
            });
        }
    }

    [Fact]
    public async Task LiveRecommendationService_EnforcesMinuteStaleCapDedupAndCorrelationGuards()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 19, 0, 0, TimeSpan.Zero));
        var opts = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(nameof(LiveRecommendationService_EnforcesMinuteStaleCapDedupAndCorrelationGuards))
            .Options;
        await using var db = new ApplicationDbContext(opts);

        var track = new LiveMatchTrack
        {
            FixtureKey = "fx-rec",
            MatchLocalDate = new DateOnly(2026, 12, 30),
            HomeTeam = "A", AwayTeam = "B",
            PreMatchLambdaHome = 2.0, PreMatchLambdaAway = 0.8,
            LastFeedUpdateUtc = clock.Now.UtcDateTime
        };
        db.LiveMatchTracks.Add(track);
        await db.SaveChangesAsync();

        var svc = new LiveRecommendationService(db, clock);

        // 1. Minute < 15 => blocked
        var earlyState = new LiveMatchStateSnapshot(LivePhase.FirstHalf, 10, null, 1, 0, null, null, 0, 0);
        var earlyOut = InPlayProbabilityModel.Compute(2.0, 0.8, earlyState);
        var rEarly = await svc.EvaluateAsync(track, earlyState, earlyOut, false, new HashSet<LiveMarket>());
        Assert.Empty(rEarly);

        // 2. Stale feed (> 2 min) => blocked
        track.LastFeedUpdateUtc = clock.Now.UtcDateTime.AddMinutes(-3);
        var midState = new LiveMatchStateSnapshot(LivePhase.SecondHalf, 60, null, 1, 0, 1, 0, 0, 0);
        var midOut = InPlayProbabilityModel.Compute(2.0, 0.8, midState);
        var rStale = await svc.EvaluateAsync(track, midState, midOut, false, new HashSet<LiveMarket>());
        Assert.Empty(rStale);

        // 3. Fresh feed at 60' (1-0 with balanced lambdas => HomeWin ~0.76, squarely inside [0.65, 0.8333])
        track.PreMatchLambdaHome = 1.4;
        track.PreMatchLambdaAway = 1.2;
        track.LastFeedUpdateUtc = clock.Now.UtcDateTime;
        var balancedOut = InPlayProbabilityModel.Compute(1.4, 1.2, midState);
        var issued = await svc.EvaluateAsync(track, midState, balancedOut, false, new HashSet<LiveMarket>());
        await db.SaveChangesAsync();
        Assert.InRange(issued.Count, 1, LiveRecommendationService.MaxActivePerMatch);
        Assert.All(issued, r =>
        {
            Assert.True(r.ModelProbability <= LiveRecommendationService.MaxFairOddsProbability);
            Assert.True(r.FairOdds >= 1.20 - 0.005);
        });

        // 4. Re-evaluating same score state does not duplicate
        var dup = await svc.EvaluateAsync(track, midState, balancedOut, false, new HashSet<LiveMarket>());
        Assert.Empty(dup);

        // 5. Correlation guard check: BTTS Yes + Over 1.5 at 1-0 are correlated
        Assert.True(LiveRecommendationService.IsCorrelatedWithExisting(
            LiveMarket.BttsYes, null, midState, [(LiveMarket.OverLine, 1.5m)]));
    }

    [Fact]
    public void LiveModelEvaluationService_PromotesWellCalibratedAndRejectsMiscalibrated()
    {
        var now = new DateTime(2026, 12, 30, 0, 0, 0, DateTimeKind.Utc);
        var cutoff = now.AddDays(-30);

        // Build 1,200 well-calibrated samples (50% in bucket 0.65, 50% in bucket 0.75) beating a naive 0.50 baseline
        var goodSamples = new List<LiveModelSample>(1200);
        for (var i = 0; i < 1200; i++)
        {
            var isLow = i % 2 == 0;
            var p = isLow ? 0.65 : 0.75;
            var bucketIdx = i / 2;
            var hit = (bucketIdx % 20) < (isLow ? 13 : 15); // exact 65% and 75% hit rate per bucket
            goodSamples.Add(new LiveModelSample
            {
                Market = LiveMarket.OverLine,
                ModelProbability = p,
                NaiveBaselineProbability = 0.50,
                OutcomeOccurred = hit,
                CreatedAtUtc = now.AddDays(-((bucketIdx % 40) + 1)),
                SettledAtUtc = now
            });
        }
        goodSamples = goodSamples.OrderBy(s => s.CreatedAtUtc).ToList();

        var passReport = LiveModelEvaluationService.EvaluateSingleMarket(LiveMarket.OverLine, goodSamples, 180, cutoff);
        Assert.True(passReport.IsPromoted, passReport.StatusReason);

        // Same samples but only 50 recs => fails sample-size gate
        var smallRecReport = LiveModelEvaluationService.EvaluateSingleMarket(LiveMarket.OverLine, goodSamples, 50, cutoff);
        Assert.False(smallRecReport.IsPromoted);
        Assert.False(smallRecReport.PassedSampleSize);

        // Badly miscalibrated samples (predicts 0.85, hits only 50%) => fails calibration & Brier
        var badSamples = goodSamples.Select((s, idx) => new LiveModelSample
        {
            Market = LiveMarket.OverLine,
            ModelProbability = 0.85,
            NaiveBaselineProbability = 0.50,
            OutcomeOccurred = idx % 2 == 0,
            CreatedAtUtc = s.CreatedAtUtc,
            SettledAtUtc = now
        }).ToList();

        var badReport = LiveModelEvaluationService.EvaluateSingleMarket(LiveMarket.OverLine, badSamples, 200, cutoff);
        Assert.False(badReport.IsPromoted);
        Assert.False(badReport.PassedCalibration);
        Assert.False(badReport.PassedBrier);
    }
}
