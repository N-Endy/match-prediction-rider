using MatchPredictor.Application.Helpers;
using MatchPredictor.Application.Services;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class SourceComparisonServiceTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public FakeTimeProvider(DateTimeOffset now) => Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ApplicationDbContext CreateDb(string name)
    {
        var opts = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(name)
            .Options;
        return new ApplicationDbContext(opts);
    }

    [Fact]
    public async Task CaptureAsync_UpsertsPreKickoffAndFreezesPostKickoff()
    {
        await using var db = CreateDb(nameof(CaptureAsync_UpsertsPreKickoffAndFreezesPostKickoff));
        var kickoffUtc = new DateTime(2026, 12, 30, 18, 0, 0, DateTimeKind.Utc);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero));
        var svc = new SourceComparisonService(
            db,
            Options.Create(new SourceComparisonThresholds()),
            NullLogger<SourceComparisonService>.Instance,
            clock);

        var match = new MatchData
        {
            FixtureKey = "2026-12-30|epl|arsenal|chelsea",
            MatchLocalDate = new DateOnly(2026, 12, 30),
            MatchDateTime = kickoffUtc,
            League = "EPL",
            HomeTeam = "Arsenal",
            AwayTeam = "Chelsea",
            HomeWin = 0.55, Draw = 0.25, AwayWin = 0.20,
            OverTwoGoals = 0.60, UnderTwoGoals = 0.40,
            BttsYes = 0.55, BttsNo = 0.45
        };

        var run1 = new PredictionRun { Id = Guid.NewGuid(), TargetLocalDate = new DateOnly(2026, 12, 30) };
        var cands1 = new[]
        {
            new PredictionCandidate { FixtureKey = match.FixtureKey, MatchLocalDate = match.MatchLocalDate!.Value, Market = PredictionMarket.HomeWin, PredictedOutcome = "Home Win", CalibratedProbability = 0.30 },
            new PredictionCandidate { FixtureKey = match.FixtureKey, MatchLocalDate = match.MatchLocalDate!.Value, Market = PredictionMarket.Draw, PredictedOutcome = "Draw", CalibratedProbability = 0.25 },
            new PredictionCandidate { FixtureKey = match.FixtureKey, MatchLocalDate = match.MatchLocalDate!.Value, Market = PredictionMarket.AwayWin, PredictedOutcome = "Away Win", CalibratedProbability = 0.45 }
        };

        await svc.CaptureAsync([match], cands1, [], run1);
        var row = await db.SourceComparisons.SingleAsync(r => r.MarketGroup == ComparisonMarketGroup.Result);
        Assert.Equal(1, row.RevisionCount);
        Assert.False(row.IsFrozen);
        Assert.Equal("Away Win", row.AppPick);

        // Second pre-kickoff run updates in place and increments RevisionCount
        clock.Now = new DateTimeOffset(2026, 12, 30, 14, 0, 0, TimeSpan.Zero);
        var run2 = new PredictionRun { Id = Guid.NewGuid(), TargetLocalDate = new DateOnly(2026, 12, 30) };
        var cands2 = new[]
        {
            new PredictionCandidate { FixtureKey = match.FixtureKey, MatchLocalDate = match.MatchLocalDate!.Value, Market = PredictionMarket.HomeWin, PredictedOutcome = "Home Win", CalibratedProbability = 0.60 },
            new PredictionCandidate { FixtureKey = match.FixtureKey, MatchLocalDate = match.MatchLocalDate!.Value, Market = PredictionMarket.Draw, PredictedOutcome = "Draw", CalibratedProbability = 0.20 },
            new PredictionCandidate { FixtureKey = match.FixtureKey, MatchLocalDate = match.MatchLocalDate!.Value, Market = PredictionMarket.AwayWin, PredictedOutcome = "Away Win", CalibratedProbability = 0.20 }
        };

        await svc.CaptureAsync([match], cands2, [], run2);
        row = await db.SourceComparisons.SingleAsync(r => r.MarketGroup == ComparisonMarketGroup.Result);
        Assert.Equal(2, row.RevisionCount);
        Assert.Equal("Home Win", row.AppPick);

        // Post-kickoff run freezes and does NOT overwrite
        clock.Now = new DateTimeOffset(2026, 12, 30, 18, 15, 0, TimeSpan.Zero);
        var run3 = new PredictionRun { Id = Guid.NewGuid(), TargetLocalDate = new DateOnly(2026, 12, 30) };
        await svc.CaptureAsync([match], cands1, [], run3);
        row = await db.SourceComparisons.SingleAsync(r => r.MarketGroup == ComparisonMarketGroup.Result);
        Assert.True(row.IsFrozen);
        Assert.Equal(2, row.RevisionCount);
        Assert.Equal("Home Win", row.AppPick);
    }

    [Fact]
    public async Task SettlePendingAsync_ScoresCorrectnessBrierAndVoidRows()
    {
        await using var db = CreateDb(nameof(SettlePendingAsync_ScoresCorrectnessBrierAndVoidRows));
        var date = new DateOnly(2026, 12, 30);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 30, 22, 0, 0, TimeSpan.Zero));

        db.SourceComparisons.AddRange(
            new SourceComparison
            {
                FixtureKey = "fx-normal",
                MatchLocalDate = date,
                MatchDateTimeUtc = new DateTime(2026, 12, 30, 18, 0, 0, DateTimeKind.Utc),
                League = "EPL", HomeTeam = "A", AwayTeam = "B",
                MarketGroup = ComparisonMarketGroup.Result,
                SourcePick = "Home Win", SourceP1 = 0.60, SourceP2 = 0.20, SourceP3 = 0.20,
                AppPick = "Away Win", AppP1 = 0.20, AppP2 = 0.20, AppP3 = 0.60,
                AgreementType = ComparisonAgreement.Flip
            },
            new SourceComparison
            {
                FixtureKey = "fx-void",
                MatchLocalDate = date,
                MatchDateTimeUtc = new DateTime(2026, 12, 30, 18, 0, 0, DateTimeKind.Utc),
                League = "EPL", HomeTeam = "C", AwayTeam = "D",
                MarketGroup = ComparisonMarketGroup.Goals25,
                SourcePick = "Over 2.5", SourceP1 = 0.60, SourceP2 = 0.40,
                AppPick = "Under 2.5", AppP1 = 0.40, AppP2 = 0.60,
                AgreementType = ComparisonAgreement.Flip
            });

        db.ForecastObservations.AddRange(
            new ForecastObservation
            {
                FixtureKey = "fx-normal",
                MatchLocalDate = date,
                Market = PredictionMarket.HomeWin,
                PredictedOutcome = "Home Win",
                ActualScore = "1:2",
                IsSettled = true,
                SettledAt = DateTime.UtcNow
            },
            new ForecastObservation
            {
                FixtureKey = "fx-void",
                MatchLocalDate = date,
                Market = PredictionMarket.Over25Goals,
                PredictedOutcome = "Over 2.5",
                ActualScore = "Postp.",
                IsSettled = false,
                IsLive = false
            });
        await db.SaveChangesAsync();

        var svc = new SourceComparisonService(
            db,
            Options.Create(new SourceComparisonThresholds()),
            NullLogger<SourceComparisonService>.Instance,
            clock);

        var settled = await svc.SettlePendingAsync();
        Assert.Equal(2, settled);

        var normal = await db.SourceComparisons.SingleAsync(r => r.FixtureKey == "fx-normal");
        Assert.False(normal.IsVoid);
        Assert.Equal(false, normal.SourceCorrect);
        Assert.Equal(true, normal.AppCorrect);
        // Away win (0,0,1): App Brier = 0.2^2 + 0.2^2 + 0.4^2 = 0.24; Source Brier = 0.6^2 + 0.2^2 + 0.8^2 = 1.04
        Assert.Equal(0.24, normal.AppBrier!.Value, 4);
        Assert.Equal(1.04, normal.SourceBrier!.Value, 4);

        var voidRow = await db.SourceComparisons.SingleAsync(r => r.FixtureKey == "fx-void");
        Assert.True(voidRow.IsVoid);
        Assert.Null(voidRow.AppCorrect);
        Assert.Null(voidRow.SourceBrier);

        // Scoreboard query check
        var queries = new SourceComparisonQueries(
            db,
            Options.Create(new SourceComparisonThresholds()),
            new MemoryCache(new MemoryCacheOptions()),
            clock);

        var board = await queries.GetScoreboardAsync(30);
        Assert.Equal(1, board.Overall.TotalSettled);
        Assert.Equal(1, board.Overall.FlipCount);
        Assert.Equal(100.0, board.Overall.FlipAppWinRatePct);
        Assert.Equal(0.0, board.Overall.FlipSourceWinRatePct);
        Assert.Equal(0.8, board.Overall.BrierEdge!.Value, 4);
        Assert.True(board.Overall.InsufficientFlipSample);
    }
}
