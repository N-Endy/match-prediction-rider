using MatchPredictor.Application.Services;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class TipsterEpisodicMemoryServiceTests
{
    private sealed class StubBookingService : ISportyBetBookingService
    {
        public Task<BookingResult> BookGamesAsync(List<BookingSelection> selections) =>
            Task.FromResult(new BookingResult
            {
                Success = true,
                BookingCode = "MEM123",
                BookingUrl = "https://www.sportybet.com/ng/?shareCode=MEM123",
                BookedCount = selections.Count
            });
    }

    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new ApplicationDbContext(options);
    }

    [Fact]
    public async Task OperationsDossier_PersistsSettlesAndFeedsEpisodicMemory()
    {
        await using var db = CreateContext();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        db.Predictions.AddRange(
            new Prediction
            {
                Id = 901,
                FixtureKey = "fx-mem-1",
                HomeTeam = "Arsenal",
                AwayTeam = "Wolves",
                League = "Premier League",
                MatchLocalDate = today,
                MatchDateTime = DateTime.UtcNow.AddHours(2),
                Date = today.ToString("dd-MM-yyyy"),
                Time = "16:00",
                PredictionCategory = "Over1.5Goals",
                PredictedOutcome = "Over 1.5",
                ConfidenceScore = 0.80m,
                IsCurrentRevision = true,
                WasPublished = true
            },
            new Prediction
            {
                Id = 902,
                FixtureKey = "fx-mem-2",
                HomeTeam = "Real Madrid",
                AwayTeam = "Getafe",
                League = "La Liga",
                MatchLocalDate = today,
                MatchDateTime = DateTime.UtcNow.AddHours(3),
                Date = today.ToString("dd-MM-yyyy"),
                Time = "18:00",
                PredictionCategory = "DoubleChance",
                PredictedOutcome = "1X",
                ConfidenceScore = 0.78m,
                IsCurrentRevision = true,
                WasPublished = true
            });
        db.PredictionOddsSnapshots.AddRange(
            new PredictionOddsSnapshot { PredictionId = 901, SnapshotKind = PredictionOddsSnapshotKind.Publish, DecimalOdds = 1.40, CapturedAtUtc = DateTime.UtcNow },
            new PredictionOddsSnapshot { PredictionId = 902, SnapshotKind = PredictionOddsSnapshotKind.Publish, DecimalOdds = 1.35, CapturedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();

        var memoryService = new TipsterEpisodicMemoryService(db, NullLogger<TipsterEpisodicMemoryService>.Instance);
        var opsService = new OperationsTipsterService(db, new StubBookingService(), NullLogger<OperationsTipsterService>.Instance, agentService: null, episodicMemoryService: memoryService);

        var dossier = await opsService.GetOperationsDossierAsync(today);
        Assert.NotNull(dossier);

        var persistedDossier = await db.OperationsDossierRecords.Include(d => d.Tickets).ThenInclude(t => t.Legs).SingleAsync();
        Assert.Equal(today, persistedDossier.SlateDate);

        // Settle predictions as winning matches
        var p1 = await db.Predictions.FindAsync(901);
        var p2 = await db.Predictions.FindAsync(902);
        p1!.ActualScore = "2:0";
        p1.ActualOutcome = "Over 1.5";
        p2!.ActualScore = "2:1";
        p2.ActualOutcome = "1X, 12";
        await db.SaveChangesAsync();

        var settledCount = await memoryService.SettlePendingOperationsTicketsAsync();
        Assert.True(settledCount >= 1);

        var memory = await memoryService.BuildEpisodicMemoryAsync(30);
        Assert.True(memory.TotalSettledTickets >= 1);
        Assert.True(memory.TotalWonTickets >= 1);
        Assert.True(memory.TotalRealizedUnitsPnl > 0m);
        Assert.NotEmpty(memory.PillarBreakdown);
        Assert.NotEmpty(memory.EngineBreakdown);
    }
}
