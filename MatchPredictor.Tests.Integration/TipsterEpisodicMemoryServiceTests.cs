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

    [Fact]
    public async Task SettlePendingOperationsTicketsAsync_ResolvesSupersededRevisions_AndVoidsStaleLiveLegs()
    {
        await using var db = CreateContext();
        var oldSlateDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-5);

        // Superseded prediction (IsCurrentRevision=false, unsettled) vs settled current sibling
        db.Predictions.AddRange(
            new Prediction
            {
                Id = 950,
                FixtureKey = "fx-superseded",
                HomeTeam = "Rijeka",
                AwayTeam = "Lokomotiva",
                League = "HNL",
                MatchLocalDate = oldSlateDate,
                Date = oldSlateDate.ToString("dd-MM-yyyy"),
                Time = "17:00",
                PredictionCategory = "StraightWin",
                PredictedOutcome = "Home Win",
                IsCurrentRevision = false,
                WasPublished = true
            },
            new Prediction
            {
                Id = 951,
                FixtureKey = "fx-superseded",
                HomeTeam = "Rijeka",
                AwayTeam = "Lokomotiva",
                League = "HNL",
                MatchLocalDate = oldSlateDate,
                Date = oldSlateDate.ToString("dd-MM-yyyy"),
                Time = "17:00",
                PredictionCategory = "StraightWin",
                PredictedOutcome = "Home Win",
                IsCurrentRevision = true,
                WasPublished = true,
                ActualScore = "2:0",
                ActualOutcome = "Home Win"
            },
            new Prediction
            {
                Id = 952,
                FixtureKey = "fx-stale-live",
                HomeTeam = "Al Sulaibikhat",
                AwayTeam = "Al Tadamon",
                League = "Kuwait Premier",
                MatchLocalDate = oldSlateDate,
                Date = oldSlateDate.ToString("dd-MM-yyyy"),
                Time = "17:00",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                IsCurrentRevision = true,
                WasPublished = true,
                IsLive = true,
                ActualScore = "0:0",
                ActualOutcome = null
            });

        var dossier = new OperationsDossierRecord
        {
            SlateDate = oldSlateDate,
            EngineMode = "Autonomous Reasoning Agent",
            GeneratedAtUtc = DateTime.UtcNow.AddDays(-5)
        };
        var ticket = new OperationsTicketRecord
        {
            SlateDate = oldSlateDate,
            PillarKind = OperationsPillarKind.Compounder,
            Title = "Superseded + Stale Leg Ticket",
            EngineMode = "Autonomous Reasoning Agent",
            RecommendedUnits = 2.0m,
            CombinedOdds = 3.20m,
            Status = "Pending",
            Legs =
            [
                new OperationsTicketLegRecord
                {
                    PredictionId = 950,
                    FixtureKey = "fx-superseded",
                    HomeTeam = "Rijeka",
                    AwayTeam = "Lokomotiva",
                    Market = "1X2",
                    PredictedOutcome = "Home Win",
                    Odds = 1.60m,
                    Status = "Pending"
                },
                new OperationsTicketLegRecord
                {
                    PredictionId = 952,
                    FixtureKey = "fx-stale-live",
                    HomeTeam = "Al Sulaibikhat",
                    AwayTeam = "Al Tadamon",
                    Market = "Over 2.5",
                    PredictedOutcome = "Over 2.5",
                    Odds = 2.00m,
                    Status = "Pending"
                }
            ]
        };
        dossier.Tickets.Add(ticket);
        db.OperationsDossierRecords.Add(dossier);
        await db.SaveChangesAsync();

        var service = new TipsterEpisodicMemoryService(db, NullLogger<TipsterEpisodicMemoryService>.Instance);
        var settled = await service.SettlePendingOperationsTicketsAsync();

        Assert.Equal(1, settled);
        var updatedTicket = await db.OperationsTicketRecords.Include(t => t.Legs).SingleAsync();
        Assert.Equal("Won", updatedTicket.Status);
        Assert.Equal("Won", updatedTicket.Legs.Single(l => l.PredictionId == 950).Status);
        Assert.Equal("Void", updatedTicket.Legs.Single(l => l.PredictionId == 952).Status);
        // Effective odds = 1.60 only (void leg excluded), PnL = 2.0 * (1.60 - 1.0) = +1.20u
        Assert.Equal(1.20m, updatedTicket.RealizedUnitsPnl);
    }
}
