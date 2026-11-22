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
}
