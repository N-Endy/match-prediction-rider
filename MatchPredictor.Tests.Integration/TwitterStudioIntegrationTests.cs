using System.Reflection;
using MatchPredictor.Application.Services;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Web.Filters;
using MatchPredictor.Web.Middleware;
using MatchPredictor.Web.Pages.Admin;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class TwitterStudioIntegrationTests
{
    private sealed class StubBookingService : ISportyBetBookingService
    {
        public int CallCount { get; private set; }
        public List<List<BookingSelection>> Calls { get; } = [];
        public Func<List<BookingSelection>, int, BookingResult>? Handler { get; set; }

        public Task<BookingResult> BookGamesAsync(List<BookingSelection> selections)
        {
            CallCount++;
            Calls.Add(selections);
            if (Handler is not null)
            {
                return Task.FromResult(Handler(selections, CallCount));
            }

            return Task.FromResult(new BookingResult
            {
                Success = true,
                BookingCode = $"SB{CallCount:D4}",
                BookingUrl = $"https://www.sportybet.com/ng/?shareCode=SB{CallCount:D4}",
                BookedCount = selections.Count,
                SkippedCount = 0
            });
        }
    }

    private sealed class StubAdminUiTicketService : IAdminUiTicketService
    {
        public bool IsAuthenticated(HttpContext context) => false;
        public void SignIn(HttpContext context) { }
    }

    private sealed class DummyTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private static ApplicationDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"twitter-studio-{Guid.NewGuid():N}")
            .Options;
        return new ApplicationDbContext(options);
    }

    [Fact]
    public async Task GenerateOrRefreshSlateAsync_EnforcesDiagnosticsGatesAndBuildsAllThreeSlots()
    {
        await using var db = CreateDbContext();
        var today = new DateOnly(2026, 12, 21);
        var futureKickoff = DateTime.UtcNow.AddHours(3);

        // Cold pocket suppression for Spain Tercera BTTS
        db.ColdPocketSuppressionProfiles.Add(new ColdPocketSuppressionProfile
        {
            Market = PredictionMarket.BothTeamsScore,
            League = "Spain - Tercera Division",
            IsSuppressed = true,
            BetslipPenalty = 0.25,
            UpdatedAtUtc = DateTime.UtcNow
        });

        // 30d BiasSliceReports: 1 cold slice + 2 hot slices
        db.BiasSliceReports.AddRange(
            new BiasSliceReport
            {
                WindowDays = 30,
                SliceDimension = ErrorAttributionService.SliceDimensionMarketLeague,
                SliceKey = "Over15Goals|england - league 2",
                SampleCount = 29,
                HitRate = 0.724,
                ExpectedProbability = 0.767,
                CalibrationBias = -0.043,
                FlatStakeRoiPercent = -9.3,
                IsColdPocket = true
            },
            new BiasSliceReport
            {
                WindowDays = 30,
                SliceDimension = ErrorAttributionService.SliceDimensionMarketLeague,
                SliceKey = "Over15Goals|netherlands - eredivisie",
                SampleCount = 20,
                HitRate = 0.95,
                ExpectedProbability = 0.85,
                CalibrationBias = 0.10,
                FlatStakeRoiPercent = 7.1,
                IsColdPocket = false
            },
            new BiasSliceReport
            {
                WindowDays = 30,
                SliceDimension = ErrorAttributionService.SliceDimensionMarketLeague,
                SliceKey = "Draw|portugal - campeonato de portugal prio",
                SampleCount = 34,
                HitRate = 0.529,
                ExpectedProbability = 0.352,
                CalibrationBias = 0.177,
                FlatStakeRoiPercent = 62.8,
                IsColdPocket = false
            });

        // Trap predictions that MUST be blocked by diagnostics gates
        var nextId = 100;
        void AddFixture(
            string home,
            string away,
            string league,
            string category,
            string outcome,
            decimal conf,
            double odds,
            double bkProb,
            double? statProb = 0.80,
            string? riskLevel = "Low",
            bool? recommendPublish = true,
            DateTime? kickoffUtc = null,
            double? earlierOdds = null)
        {
            var id = nextId++;
            var fk = $"21-12-2026|{league.ToLowerInvariant()}|{home.ToLowerInvariant()}|{away.ToLowerInvariant()}";
            db.Predictions.Add(new Prediction
            {
                Id = id,
                FixtureKey = fk,
                Date = "21-12-2026",
                MatchLocalDate = today,
                MatchDateTime = kickoffUtc ?? futureKickoff,
                Time = "19:00",
                League = league,
                HomeTeam = home,
                AwayTeam = away,
                PredictionCategory = category,
                PredictedOutcome = outcome,
                ConfidenceScore = conf,
                RiskLevel = riskLevel,
                RecommendPublish = recommendPublish,
                WasPublished = true,
                IsCurrentRevision = true
            });

            if (earlierOdds.HasValue)
            {
                db.PredictionOddsSnapshots.Add(new PredictionOddsSnapshot
                {
                    PredictionId = id,
                    SnapshotKind = PredictionOddsSnapshotKind.Publish,
                    DecimalOdds = earlierOdds.Value,
                    ImpliedProbability = 1.0 / earlierOdds.Value,
                    CapturedAtUtc = DateTime.UtcNow.AddHours(-2)
                });
            }

            db.PredictionOddsSnapshots.Add(new PredictionOddsSnapshot
            {
                PredictionId = id,
                SnapshotKind = PredictionOddsSnapshotKind.Publish,
                DecimalOdds = odds,
                ImpliedProbability = 1.0 / odds,
                CapturedAtUtc = DateTime.UtcNow.AddMinutes(-10)
            });

            var key = category switch
            {
                "DoubleChance" => "doubleChance1X",
                "Over1.5Goals" => "over15",
                "StraightWin" => "homeWin",
                "Over0.5HT" => "over05Ht",
                "Draw" => "draw",
                "BothTeamsScore" => "btts",
                _ => "over15"
            };
            var statJson = statProb.HasValue ? $",\"statistical\":{{\"{key}\":{statProb.Value:F4}}}" : string.Empty;
            var market = category switch
            {
                "DoubleChance" => PredictionMarket.DoubleChance,
                "Over1.5Goals" => PredictionMarket.Over15Goals,
                "StraightWin" => PredictionMarket.HomeWin,
                "Over0.5HT" => PredictionMarket.Over05HalfTime,
                "Draw" => PredictionMarket.Draw,
                "BothTeamsScore" => PredictionMarket.BothTeamsScore,
                _ => PredictionMarket.Over15Goals
            };

            db.ForecastObservations.Add(new ForecastObservation
            {
                FixtureKey = fk,
                MatchLocalDate = today,
                Market = market,
                PredictedOutcome = outcome,
                CalibratedProbability = (double)conf,
                RawProbability = (double)conf,
                IsPublished = true,
                IsCurrentRevision = true,
                FeatureContributionsJson = $"{{\"bookmaker\":{{\"{key}\":{bkProb:F4}}}{statJson}}}"
            });
        }

        // Blocked traps:
        AddFixture("KickoffSoonH", "KickoffSoonA", "Test League", "DoubleChance", "1X", 0.90m, 1.15, 0.88, kickoffUtc: DateTime.UtcNow.AddMinutes(10));
        AddFixture("HighRiskH", "HighRiskA", "Test League", "DoubleChance", "1X", 0.90m, 1.15, 0.88, riskLevel: "High");
        AddFixture("ColdProfileH", "ColdProfileA", "Spain - Tercera Division", "BothTeamsScore", "BTTS", 0.72m, 1.50, 0.68);
        AddFixture("ColdSliceH", "ColdSliceA", "England - League 2", "Over1.5Goals", "Over 1.5", 0.84m, 1.25, 0.82);
        AddFixture("HighDivH", "HighDivA", "Test League", "Over1.5Goals", "Over 1.5", 0.88m, 1.40, 0.72); // +16% gap -> blocked
        AddFixture("NegSteamH", "NegSteamA", "Test League", "Over1.5Goals", "Over 1.5", 0.84m, 1.45, 0.80, earlierOdds: 1.20); // +20.8% drift -> blocked

        // Clean high-confidence anchor fixtures (for Daily Safe 2x-3x & Smart Acca 5x-10x)
        AddFixture("PSV", "Zwolle", "Netherlands - Eredivisie", "Over1.5Goals", "Over 1.5", 0.86m, 1.28, 0.83, statProb: 0.87);
        AddFixture("Ajax", "Utrecht", "Netherlands - Eredivisie", "Over1.5Goals", "Over 1.5", 0.85m, 1.32, 0.82, statProb: 0.86);
        AddFixture("Benfica", "Rio Ave", "Portugal - Primeira Liga", "StraightWin", "Home Win", 0.84m, 1.35, 0.82, statProb: 0.85);
        AddFixture("Porto", "Farense", "Portugal - Primeira Liga", "DoubleChance", "1X", 0.90m, 1.16, 0.88, statProb: 0.90);
        AddFixture("Celtic", "Hearts", "Scotland - Premiership", "Over1.5Goals", "Over 1.5", 0.82m, 1.36, 0.79, statProb: 0.83);
        AddFixture("Rangers", "Aberdeen", "Scotland - Premiership", "StraightWin", "Home Win", 0.79m, 1.42, 0.76, statProb: 0.80);
        AddFixture("Feyenoord", "NEC", "Netherlands - Eredivisie", "Over1.5Goals", "Over 1.5", 0.81m, 1.38, 0.78, statProb: 0.82);
        AddFixture("Braga", "Estoril", "Portugal - Primeira Liga", "Over0.5HT", "Over 0.5 HT", 0.80m, 1.34, 0.78, statProb: 0.81);
        AddFixture("Sporting", "Boavista", "Portugal - Primeira Liga", "StraightWin", "Home Win", 0.77m, 1.44, 0.74, statProb: 0.78);

        // Clean Value Single candidate (hot Draw slice, +5% edge, odds 3.05)
        AddFixture("Mortagua", "Marialvas", "Portugal - Campeonato de Portugal Prio", "Draw", "Draw", 0.37m, 3.05, 0.32, statProb: 0.36);

        await db.SaveChangesAsync();

        var booking = new StubBookingService();
        booking.Handler = (sels, callIdx) =>
        {
            // Simulate 1 unresolved alias on the first booking call, resolved on retry via ConfirmedSportyBetEventId
            if (callIdx == 1 && sels.Count > 0)
            {
                var first = sels[0];
                return new BookingResult
                {
                    Success = true,
                    BookingCode = "PARTIAL",
                    BookedCount = sels.Count - 1,
                    SkippedCount = 1,
                    UnresolvedSelections =
                    [
                        new BookingUnresolvedSelection
                        {
                            PredictionId = first.PredictionId,
                            HomeTeam = first.HomeTeam,
                            AwayTeam = first.AwayTeam,
                            ClosestEventId = "sr:match:999999",
                            ClosestHomeTeam = first.HomeTeam + " FC",
                            ClosestAwayTeam = first.AwayTeam + " FC"
                        }
                    ]
                };
            }

            return new BookingResult
            {
                Success = true,
                BookingCode = $"FULL{callIdx:D2}",
                BookingUrl = $"https://www.sportybet.com/ng/?shareCode=FULL{callIdx:D2}",
                BookedCount = sels.Count,
                SkippedCount = 0
            };
        };

        var service = new TwitterSlipCurationService(db, booking, NullLogger<TwitterSlipCurationService>.Instance);

        var studio = await service.GenerateOrRefreshSlateAsync(today);

        Assert.Equal(3, studio.TodayTickets.Count);
        Assert.NotNull(studio.LatestFunnel);
        Assert.Equal(1, studio.LatestFunnel!.ExcludedKickoffSoon);
        Assert.Equal(1, studio.LatestFunnel.ExcludedRiskBlocked);
        Assert.Equal(2, studio.LatestFunnel.ExcludedColdPocket);
        Assert.Equal(1, studio.LatestFunnel.ExcludedBookmakerDivergence);
        Assert.Equal(1, studio.LatestFunnel.ExcludedNegativeSteam);

        var dailySafe = studio.TodayTickets.Single(t => t.SlotKind == TwitterPromoSlotKinds.DailySafe);
        var smartAcca = studio.TodayTickets.Single(t => t.SlotKind == TwitterPromoSlotKinds.SmartAcca);
        var valueSingle = studio.TodayTickets.Single(t => t.SlotKind == TwitterPromoSlotKinds.ValueSingle);

        Assert.Equal("Pending", dailySafe.Status);
        Assert.InRange(dailySafe.CombinedOdds, 2.00m, 3.00m);
        Assert.InRange(dailySafe.LegCount, 3, 5);
        Assert.Equal("FULL02", dailySafe.BookingCode); // Alias retry succeeded!
        Assert.Contains(booking.Calls[1], s => s.ConfirmedSportyBetEventId == "sr:match:999999");

        Assert.Equal("Pending", smartAcca.Status);
        Assert.InRange(smartAcca.CombinedOdds, 5.00m, 10.00m);
        Assert.InRange(smartAcca.LegCount, 5, 8);

        Assert.Equal("Pending", valueSingle.Status);
        Assert.Single(valueSingle.Legs);
        Assert.Equal("Mortagua", valueSingle.Legs[0].HomeTeam);
        Assert.Equal("Draw", valueSingle.Legs[0].PredictedOutcome);

        // Verify none of the blocked traps entered ANY ticket
        var allPickedHomes = studio.TodayTickets.SelectMany(t => t.Legs).Select(l => l.HomeTeam).ToHashSet();
        Assert.DoesNotContain("KickoffSoonH", allPickedHomes);
        Assert.DoesNotContain("HighRiskH", allPickedHomes);
        Assert.DoesNotContain("ColdProfileH", allPickedHomes);
        Assert.DoesNotContain("ColdSliceH", allPickedHomes);
        Assert.DoesNotContain("HighDivH", allPickedHomes);
        Assert.DoesNotContain("NegSteamH", allPickedHomes);
    }

    [Fact]
    public async Task GenerateOrRefreshSlateAsync_QuietSlateSkipsInsteadOfForcingTraps()
    {
        await using var db = CreateDbContext();
        var today = new DateOnly(2026, 12, 22);
        var service = new TwitterSlipCurationService(db, new StubBookingService(), NullLogger<TwitterSlipCurationService>.Instance);

        var studio = await service.GenerateOrRefreshSlateAsync(today);

        Assert.Equal(3, studio.TodayTickets.Count);
        Assert.All(studio.TodayTickets, t =>
        {
            Assert.Equal("Skipped", t.Status);
            Assert.False(string.IsNullOrWhiteSpace(t.SkipReason));
            Assert.Empty(t.Legs);
        });
    }

    [Fact]
    public async Task TogglePostedAsync_LocksTicketAgainstRegenerationAndSettleUpdatesLedger()
    {
        await using var db = CreateDbContext();
        var today = new DateOnly(2026, 12, 21);

        var originalPred = new Prediction
        {
            Id = 500,
            FixtureKey = "21-12-2026|epl|chelsea|aston villa",
            Date = "21-12-2026",
            Time = "19:00",
            MatchLocalDate = today,
            MatchDateTime = DateTime.UtcNow.AddHours(-3),
            League = "England - Premier League",
            HomeTeam = "Chelsea",
            AwayTeam = "Aston Villa",
            PredictionCategory = "Over0.5HT",
            PredictedOutcome = "Over 0.5 HT",
            ConfidenceScore = 0.80m,
            WasPublished = true,
            IsCurrentRevision = false
        };
        // Settled sibling revision
        var settledSibling = new Prediction
        {
            Id = 501,
            FixtureKey = "21-12-2026|epl|chelsea|aston villa",
            Date = "21-12-2026",
            Time = "19:00",
            MatchLocalDate = today,
            MatchDateTime = DateTime.UtcNow.AddHours(-3),
            League = "England - Premier League",
            HomeTeam = "Chelsea",
            AwayTeam = "Aston Villa",
            PredictionCategory = "Over0.5HT",
            PredictedOutcome = "Over 0.5 HT",
            ConfidenceScore = 0.80m,
            HalfTimeScore = "1:0",
            ActualScore = "2:1",
            ActualOutcome = "Over 0.5 HT",
            WasPublished = true,
            IsCurrentRevision = true
        };
        db.Predictions.AddRange(originalPred, settledSibling);

        var ticket = new TwitterPromoTicketRecord
        {
            SlateDate = today,
            SlotKind = TwitterPromoSlotKinds.DailySafe,
            Title = "Daily Safe · 2.50x",
            Status = "Pending",
            CombinedOdds = 2.50m,
            LegCount = 1,
            BookingCode = "LOCKED1",
            CreatedAtUtc = DateTime.UtcNow.AddHours(-4),
            Legs =
            [
                new TwitterPromoTicketLegRecord
                {
                    PredictionId = 500,
                    FixtureKey = "21-12-2026|epl|chelsea|aston villa",
                    HomeTeam = "Chelsea",
                    AwayTeam = "Aston Villa",
                    League = "England - Premier League",
                    MarketCategory = "Over0.5HT",
                    PredictedOutcome = "Over 0.5 HT",
                    DecimalOdds = 2.50m,
                    CalibratedProbability = 0.80m,
                    Status = "Pending"
                }
            ]
        };
        db.TwitterPromoTickets.Add(ticket);
        await db.SaveChangesAsync();

        var service = new TwitterSlipCurationService(db, new StubBookingService(), NullLogger<TwitterSlipCurationService>.Instance);

        // Mark as posted -> locks ticket
        var toggled = await service.TogglePostedAsync(ticket.Id);
        Assert.NotNull(toggled);
        Assert.True(toggled!.IsPostedToTwitter);

        // Regenerating today must NOT overwrite the locked posted ticket
        await service.GenerateOrRefreshSlateAsync(today, onlySlotKind: TwitterPromoSlotKinds.DailySafe);
        var preserved = await db.TwitterPromoTickets.AsNoTracking().SingleAsync(t => t.Id == ticket.Id);
        Assert.Equal("LOCKED1", preserved.BookingCode);

        // Settle via sibling revision -> Won with HT+FT score and +1.50u P&L
        var settledCount = await service.SettlePendingTicketsAsync();
        Assert.Equal(1, settledCount);

        var view = await service.GetStudioViewAsync(today);
        var settledTicket = view.TodayTickets.Single(t => t.Id == ticket.Id);
        Assert.Equal("Won", settledTicket.Status);
        Assert.Equal(1.50m, settledTicket.RealizedUnitsPnl);
        Assert.Equal("HT 1:0 (FT 2:1)", settledTicket.Legs[0].SettledScore);
        Assert.Equal(1, view.Ledger30d.WonCount);
        Assert.Equal(1, view.Ledger30d.PostedWonCount);
        Assert.Equal(1, view.Ledger30d.CurrentWinStreak);
    }

    [Fact]
    public async Task AdminUsageBasicAuthMiddleware_PassesTwitterStudioThroughToPrivateSelectionsAuth()
    {
        var nextCalled = false;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UsageDashboard:Username"] = "admin",
                ["UsageDashboard:Password"] = "secret"
            })
            .Build();

        var middleware = new AdminUsageBasicAuthMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            config,
            new StubAdminUiTicketService(),
            NullLogger<AdminUsageBasicAuthMiddleware>.Instance);

        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/admin/twitterstudio";

        await middleware.InvokeAsync(ctx);

        Assert.True(nextCalled);
        Assert.NotEqual(StatusCodes.Status401Unauthorized, ctx.Response.StatusCode);
        Assert.NotNull(typeof(TwitterStudioModel).GetCustomAttribute<PrivateSelectionsAuthAttribute>());
    }

    [Fact]
    public async Task TwitterStudioModel_HandlersRedirectCleanly()
    {
        await using var db = CreateDbContext();
        var service = new TwitterSlipCurationService(db, new StubBookingService(), NullLogger<TwitterSlipCurationService>.Instance);
        var pageModel = new TwitterStudioModel(service, NullLogger<TwitterStudioModel>.Instance)
        {
            TempData = new TempDataDictionary(new DefaultHttpContext(), new DummyTempDataProvider())
        };

        await pageModel.OnGetAsync("2026-12-21");
        Assert.Equal(new DateOnly(2026, 12, 21), pageModel.SelectedDate);

        var genResult = await pageModel.OnPostGenerateAsync("2026-12-21");
        var redirect = Assert.IsType<RedirectToPageResult>(genResult);
        Assert.Equal("/Admin/TwitterStudio", redirect.PageName);

        var settleResult = await pageModel.OnPostSettleAsync("2026-12-21");
        Assert.IsType<RedirectToPageResult>(settleResult);
    }

    [Fact]
    public async Task SettleLegManuallyAsync_VoidingSuspendedLegRecalculatesOddsAndMarksTicketWon()
    {
        await using var db = CreateDbContext();
        var slateDate = new DateOnly(2026, 12, 21);

        var ticket = new TwitterPromoTicketRecord
        {
            SlateDate = slateDate,
            SlotKind = TwitterPromoSlotKinds.DailySafe,
            Title = "Daily Safe · 2.01x",
            Status = "Pending",
            CombinedOdds = 2.01m,
            LegCount = 4,
            CreatedAtUtc = DateTime.UtcNow.AddHours(-12),
            Legs =
            [
                new TwitterPromoTicketLegRecord
                {
                    PredictionId = 1, HomeTeam = "Craiova", AwayTeam = "Otelul",
                    MarketCategory = "StraightWin", PredictedOutcome = "Home Win",
                    DecimalOdds = 1.23m, Status = "Won", SettledScore = "6:0"
                },
                new TwitterPromoTicketLegRecord
                {
                    PredictionId = 2, HomeTeam = "Newcastle U21", AwayTeam = "Bournemouth U21",
                    MarketCategory = "Over1.5Goals", PredictedOutcome = "Over 1.5",
                    DecimalOdds = 1.11m, Status = "Pending"
                },
                new TwitterPromoTicketLegRecord
                {
                    PredictionId = 3, HomeTeam = "Birmingham U21", AwayTeam = "Reading U21",
                    MarketCategory = "Over1.5Goals", PredictedOutcome = "Over 1.5",
                    DecimalOdds = 1.13m, Status = "Pending"
                },
                new TwitterPromoTicketLegRecord
                {
                    PredictionId = 4, HomeTeam = "Chelsea", AwayTeam = "Aston Villa",
                    MarketCategory = "Over0.5HT", PredictedOutcome = "Over 0.5 HT",
                    DecimalOdds = 1.30m, Status = "Won", SettledScore = "HT 0:2 (FT 0:2)"
                }
            ]
        };
        db.TwitterPromoTickets.Add(ticket);
        await db.SaveChangesAsync();

        var service = new TwitterSlipCurationService(db, new StubBookingService(), NullLogger<TwitterSlipCurationService>.Instance);

        var suspendedLegId = ticket.Legs.Single(l => l.HomeTeam == "Newcastle U21").Id;
        var wonU21LegId = ticket.Legs.Single(l => l.HomeTeam == "Birmingham U21").Id;

        // Void the suspended game -> ticket still pending because Birmingham U21 is still pending, odds drop to 1.23*1.13*1.30 = 1.81
        var afterVoid = await service.SettleLegManuallyAsync(suspendedLegId, "Void", "SUSP");
        Assert.NotNull(afterVoid);
        Assert.Equal("Pending", afterVoid!.Status);
        Assert.Equal(1.81m, afterVoid.CombinedOdds);

        // Mark Birmingham U21 Won -> entire ticket flips to Won at 1.81x (+0.81u)
        var afterWin = await service.SettleLegManuallyAsync(wonU21LegId, "Won", "3:1");
        Assert.NotNull(afterWin);
        Assert.Equal("Won", afterWin!.Status);
        Assert.Equal(1.81m, afterWin.CombinedOdds);
        Assert.Equal(0.81m, afterWin.RealizedUnitsPnl);
        Assert.Equal("SUSP", afterWin.Legs.Single(l => l.Id == suspendedLegId).SettledScore);
        Assert.Equal("3:1", afterWin.Legs.Single(l => l.Id == wonU21LegId).SettledScore);

        // Resetting back to Pending restores original pre-void odds (2.01x) when Void leg is reset
        var afterReset = await service.SettleLegManuallyAsync(suspendedLegId, "Pending");
        Assert.NotNull(afterReset);
        Assert.Equal("Pending", afterReset!.Status);
        Assert.Null(afterReset.RealizedUnitsPnl);
        Assert.Equal(2.01m, afterReset.CombinedOdds);
    }

    [Fact]
    public async Task SettlePendingTicketsAsync_AutoVoidsSuspendedScoreStringsAndRecalculatesOdds()
    {
        await using var db = CreateDbContext();
        var slateDate = new DateOnly(2026, 12, 21);

        db.Predictions.AddRange(
            new Prediction
            {
                Id = 701, FixtureKey = "fk-won", Date = "21-12-2026", Time = "18:00",
                MatchLocalDate = slateDate, League = "Test", HomeTeam = "A", AwayTeam = "B",
                PredictionCategory = "StraightWin", PredictedOutcome = "Home Win",
                ActualScore = "2:0", ActualOutcome = "Home Win", WasPublished = true, IsCurrentRevision = true
            },
            new Prediction
            {
                Id = 702, FixtureKey = "fk-susp", Date = "21-12-2026", Time = "19:00",
                MatchLocalDate = slateDate, League = "Test", HomeTeam = "C", AwayTeam = "D",
                PredictionCategory = "Over1.5Goals", PredictedOutcome = "Over 1.5",
                ActualScore = "Suspended", WasPublished = true, IsCurrentRevision = true
            });

        var ticket = new TwitterPromoTicketRecord
        {
            SlateDate = slateDate,
            SlotKind = TwitterPromoSlotKinds.DailySafe,
            Title = "Daily Safe · 2.10x",
            Status = "Pending",
            CombinedOdds = 2.10m,
            LegCount = 2,
            CreatedAtUtc = DateTime.UtcNow.AddHours(-5),
            Legs =
            [
                new TwitterPromoTicketLegRecord
                {
                    PredictionId = 701, FixtureKey = "fk-won", HomeTeam = "A", AwayTeam = "B",
                    MarketCategory = "StraightWin", PredictedOutcome = "Home Win",
                    DecimalOdds = 1.50m, Status = "Pending"
                },
                new TwitterPromoTicketLegRecord
                {
                    PredictionId = 702, FixtureKey = "fk-susp", HomeTeam = "C", AwayTeam = "D",
                    MarketCategory = "Over1.5Goals", PredictedOutcome = "Over 1.5",
                    DecimalOdds = 1.40m, Status = "Pending"
                }
            ]
        };
        db.TwitterPromoTickets.Add(ticket);
        await db.SaveChangesAsync();

        var service = new TwitterSlipCurationService(db, new StubBookingService(), NullLogger<TwitterSlipCurationService>.Instance);
        var settled = await service.SettlePendingTicketsAsync();

        Assert.Equal(1, settled);
        var updated = await db.TwitterPromoTickets.Include(t => t.Legs).SingleAsync(t => t.Id == ticket.Id);
        Assert.Equal("Won", updated.Status);
        Assert.Equal(1.50m, updated.CombinedOdds);
        Assert.Equal(0.50m, updated.RealizedUnitsPnl);
        Assert.Equal("Void", updated.Legs.Single(l => l.PredictionId == 702).Status);
    }
}
