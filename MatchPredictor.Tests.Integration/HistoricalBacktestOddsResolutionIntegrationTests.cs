using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class HistoricalBacktestOddsResolutionIntegrationTests
{
    private static ApplicationDbContext CreateInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new ApplicationDbContext(options);
    }

    [Fact]
    public async Task RunNightlyBacktestAsync_ResolvesBttsNoOddsAndDoubleChanceProperly()
    {
        using var dbContext = CreateInMemoryDbContext();
        var runId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        var forecasts = new List<ForecastObservation>();
        for (var i = 0; i < 35; i++)
        {
            var isBttsNo = i % 2 == 0;
            var fixtureKey = $"fixture_{i}";
            var forecast = new ForecastObservation
            {
                Id = i + 1,
                FixtureKey = fixtureKey,
                PredictionRunId = runId,
                Market = isBttsNo ? PredictionMarket.BothTeamsScore : PredictionMarket.DoubleChance,
                PredictedOutcome = isBttsNo ? "No BTTS" : "1X",
                RawProbability = 0.65,
                CalibratedProbability = 0.65,
                IsPublished = true,
                IsSettled = true,
                OutcomeOccurred = true,
                CreatedAt = now.AddDays(-10),
                SettledAt = now.AddDays(-9)
            };
            forecasts.Add(forecast);

            dbContext.MarketOddsSnapshots.Add(new MarketOddsSnapshot
            {
                FixtureKey = fixtureKey,
                CapturedAtUtc = now.AddDays(-10),
                BttsYesOdds = 1.65,
                BttsNoOdds = 2.20,
                FairBttsYes = 0.58,
                FairBttsNo = 0.42,
                HomeWinOdds = 1.80,
                DrawOdds = 3.40,
                AwayWinOdds = 4.50,
                FairHomeWin = 0.52,
                FairDraw = 0.28,
                FairAwayWin = 0.20
            });
        }

        dbContext.ForecastObservations.AddRange(forecasts);
        await dbContext.SaveChangesAsync();

        var service = new HistoricalBacktestService(
            dbContext,
            NullLogger<HistoricalBacktestService>.Instance,
            Options.Create(new PredictionSettings { ValueBetMinimumEdge = 0.03 }));

        await service.RunNightlyBacktestAsync();

        var summary = await dbContext.HistoricalBacktestSummaries.FirstOrDefaultAsync();
        Assert.NotNull(summary);
        Assert.Equal(35, summary.SampleCount);
        Assert.True(summary.FlatStakeRoiPercent > 0, "FlatStakeRoiPercent should be positive given winning bets at > 1.0 odds.");
        Assert.True(summary.StakeableBetCount > 0, "StakeableBetCount should include qualifying BTTS No and Double Chance bets.");
    }

    [Fact]
    public async Task RunNightlyBacktestAsync_IncludesDrawBelow55_Over15_AndPrefersPublishClosePredictionSnapshots()
    {
        using var dbContext = CreateInMemoryDbContext();
        var run1 = Guid.NewGuid();
        var run2 = Guid.NewGuid();
        var now = DateTime.UtcNow;

        for (var i = 0; i < 32; i++)
        {
            var isDraw = i % 2 == 0;
            var fixtureKey = $"bt_fx_{i}";
            var category = isDraw ? "Draw" : "Over1.5Goals";
            var outcome = isDraw ? "Draw" : "Over 1.5";

            dbContext.ForecastObservations.Add(new ForecastObservation
            {
                Id = 200 + i,
                FixtureKey = fixtureKey,
                PredictionRunId = run2,
                Market = isDraw ? PredictionMarket.Draw : PredictionMarket.Over15Goals,
                PredictedOutcome = outcome,
                RawProbability = isDraw ? 0.36 : 0.84,
                CalibratedProbability = isDraw ? 0.36 : 0.84,
                IsPublished = true,
                IsSettled = true,
                OutcomeOccurred = true,
                CreatedAt = now.AddDays(-5),
                SettledAt = now.AddDays(-4)
            });

            // Sibling revision (run1) holds Publish & Close snapshots
            dbContext.Predictions.Add(new Prediction
            {
                Id = 300 + i,
                PredictionRunId = run1,
                FixtureKey = fixtureKey,
                MatchLocalDate = DateOnly.FromDateTime(now.AddDays(-5)),
                Date = now.AddDays(-5).ToString("dd-MM-yyyy"),
                Time = "15:00",
                League = "Premier League",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                PredictionCategory = category,
                PredictedOutcome = outcome,
                WasPublished = true,
                IsCurrentRevision = false
            });

            dbContext.PredictionOddsSnapshots.AddRange(
                new PredictionOddsSnapshot
                {
                    PredictionId = 300 + i,
                    PredictionRunId = run1,
                    SnapshotKind = PredictionOddsSnapshotKind.Publish,
                    DecimalOdds = isDraw ? 3.50 : 1.35,
                    ImpliedProbability = isDraw ? 0.28 : 0.74,
                    CapturedAtUtc = now.AddDays(-5)
                },
                new PredictionOddsSnapshot
                {
                    PredictionId = 300 + i,
                    PredictionRunId = run1,
                    SnapshotKind = PredictionOddsSnapshotKind.Close,
                    DecimalOdds = isDraw ? 3.20 : 1.28,
                    ImpliedProbability = isDraw ? 0.31 : 0.78,
                    CapturedAtUtc = now.AddDays(-5).AddHours(2)
                });
        }

        await dbContext.SaveChangesAsync();

        var service = new HistoricalBacktestService(
            dbContext,
            NullLogger<HistoricalBacktestService>.Instance,
            Options.Create(new PredictionSettings { ValueBetMinimumEdge = 0.03 }));

        await service.RunNightlyBacktestAsync();

        var summary = await dbContext.HistoricalBacktestSummaries.SingleAsync();
        Assert.Equal(32, summary.SampleCount);
        Assert.Equal(32, summary.PricedBetCount);
        Assert.Equal(32, summary.RealClvSampleCount);
        Assert.Equal(32, summary.MovedClvSampleCount);
        Assert.Equal(32, summary.StakeableBetCount);
        Assert.Equal(30, summary.LookbackDays);
        Assert.True(summary.FlatStakeRoiPercent > 0);
        Assert.True(summary.AverageClvPercent > 0, "Close PredictionOddsSnapshots must drive positive CLV.");
    }

    [Fact]
    public async Task RunNightlyBacktestAsync_ExcludesSyntheticOdds_BlocksCrossSourceClv_AndRejectsNegativeEvFromStakeable()
    {
        using var dbContext = CreateInMemoryDbContext();
        var runId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        for (var i = 0; i < 36; i++)
        {
            var fixtureKey = $"hygiene_fx_{i}";
            dbContext.ForecastObservations.Add(new ForecastObservation
            {
                Id = 500 + i,
                FixtureKey = fixtureKey,
                PredictionRunId = runId,
                Market = PredictionMarket.HomeWin,
                PredictedOutcome = "Home Win",
                RawProbability = 0.54,
                CalibratedProbability = 0.54,
                IsPublished = true,
                IsSettled = true,
                OutcomeOccurred = i % 2 == 0,
                CreatedAt = now.AddDays(-5),
                SettledAt = now.AddDays(-4)
            });

            dbContext.Predictions.Add(new Prediction
            {
                Id = 600 + i,
                PredictionRunId = runId,
                FixtureKey = fixtureKey,
                MatchLocalDate = DateOnly.FromDateTime(now.AddDays(-5)),
                Date = now.AddDays(-5).ToString("dd-MM-yyyy"),
                Time = "15:00",
                League = "Premier League",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                PredictionCategory = "StraightWin",
                PredictedOutcome = "Home Win",
                WasPublished = true,
                IsCurrentRevision = true
            });

            if (i < 12)
            {
                // Synthetic "Stored sync snapshot" odds must be ignored for ROI/CLV
                dbContext.PredictionOddsSnapshots.Add(new PredictionOddsSnapshot
                {
                    PredictionId = 600 + i,
                    PredictionRunId = runId,
                    SnapshotKind = PredictionOddsSnapshotKind.Publish,
                    SourceName = HistoricalBacktestService.SyntheticOddsSourceName,
                    DecimalOdds = 2.40,
                    ImpliedProbability = 0.4167,
                    CapturedAtUtc = now.AddDays(-5)
                });
            }
            else if (i < 24)
            {
                // Real SportyBet odds at 1.80 (EV = 0.54 * 1.80 - 1 = -2.8% NEGATIVE EV!),
                // even though fair prob is 0.50 (+4% fair edge). Must NOT count as Stakeable.
                dbContext.PredictionOddsSnapshots.Add(new PredictionOddsSnapshot
                {
                    PredictionId = 600 + i,
                    PredictionRunId = runId,
                    SnapshotKind = PredictionOddsSnapshotKind.Publish,
                    SourceName = "SportyBet",
                    DecimalOdds = 1.80,
                    ImpliedProbability = 0.5556,
                    CapturedAtUtc = now.AddDays(-5)
                });
                // Different source Close snapshot must NOT create cross-source CLV
                dbContext.PredictionOddsSnapshots.Add(new PredictionOddsSnapshot
                {
                    PredictionId = 600 + i,
                    PredictionRunId = runId,
                    SnapshotKind = PredictionOddsSnapshotKind.Close,
                    SourceName = "OtherBookie",
                    DecimalOdds = 1.50,
                    ImpliedProbability = 0.6667,
                    CapturedAtUtc = now.AddDays(-5).AddHours(2)
                });
                dbContext.MarketOddsSnapshots.Add(new MarketOddsSnapshot
                {
                    FixtureKey = fixtureKey,
                    SourceName = "MarketFeed",
                    CapturedAtUtc = now.AddDays(-5),
                    HomeWinOdds = 1.80,
                    FairHomeWin = 0.50
                });
            }
            else
            {
                // Genuine positive-EV SportyBet bet (0.54 * 2.10 - 1 = +13.4% EV) with same-source close
                dbContext.PredictionOddsSnapshots.AddRange(
                    new PredictionOddsSnapshot
                    {
                        PredictionId = 600 + i,
                        PredictionRunId = runId,
                        SnapshotKind = PredictionOddsSnapshotKind.Publish,
                        SourceName = "SportyBet",
                        DecimalOdds = 2.10,
                        ImpliedProbability = 0.4762,
                        CapturedAtUtc = now.AddDays(-5)
                    },
                    new PredictionOddsSnapshot
                    {
                        PredictionId = 600 + i,
                        PredictionRunId = runId,
                        SnapshotKind = PredictionOddsSnapshotKind.Close,
                        SourceName = "SportyBet",
                        DecimalOdds = 2.00,
                        ImpliedProbability = 0.50,
                        CapturedAtUtc = now.AddDays(-5).AddHours(2)
                    });
            }
        }

        await dbContext.SaveChangesAsync();

        var service = new HistoricalBacktestService(
            dbContext,
            NullLogger<HistoricalBacktestService>.Instance,
            Options.Create(new PredictionSettings { ValueBetMinimumEdge = 0.03 }));

        await service.RunNightlyBacktestAsync();

        var summary = await dbContext.HistoricalBacktestSummaries.SingleAsync();
        Assert.Equal(36, summary.SampleCount);
        Assert.Equal(24, summary.PricedBetCount); // 12 synthetic excluded
        Assert.Equal(12, summary.StakeableBetCount); // 12 negative-EV excluded
        Assert.Equal(12, summary.RealClvSampleCount); // 12 cross-source close pairs excluded
        Assert.Equal(12, summary.MovedClvSampleCount);
        Assert.Equal(5.0, summary.AverageClvPercent, 2); // (2.10 / 2.00 - 1) * 100 = +5.0%
    }
}
