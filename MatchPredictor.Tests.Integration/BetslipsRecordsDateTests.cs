using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Repositories;
using MatchPredictor.Infrastructure.Utils;
using MatchPredictor.Web.Pages;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class BetslipsRecordsDateTests
{
    [Fact]
    public async Task OnGetAsync_SelectsLatestDateForSection_WhenNoDateIsProvided()
    {
        var today = DateTimeProvider.GetLocalDate();
        var threeDaysAgo = today.AddDays(-3);
        await using var context = CreateContext();
        SeedSection(context, today, BetslipKinds.RolloverSlipNumber, "Rollover (1.30-1.50x)");
        SeedSection(context, threeDaysAgo, 1, "Small (2-5)");
        await context.SaveChangesAsync();

        var page = CreatePage(context);
        await page.OnGetAsync("ladder", date: null, month: null, run: null, ct: CancellationToken.None);

        Assert.Equal(BetslipRecordSection.Ladder, page.RecordSection);
        Assert.Equal(threeDaysAgo, page.RecordDate);
        Assert.True(page.HasRecordDateSelection);
    }

    [Fact]
    public async Task OnGetAsync_FallsBackToSectionLatest_WhenInheritedDateHasNoSlips()
    {
        var today = DateTimeProvider.GetLocalDate();
        var threeDaysAgo = today.AddDays(-3);
        await using var context = CreateContext();
        SeedSection(context, today, BetslipKinds.RolloverSlipNumber, "Rollover (1.30-1.50x)");
        SeedSection(context, threeDaysAgo, 1, "Small (2-5)");
        await context.SaveChangesAsync();

        var page = CreatePage(context);
        await page.OnGetAsync("rollover", date: threeDaysAgo, month: null, run: null, ct: CancellationToken.None);

        Assert.Equal(BetslipRecordSection.Rollover, page.RecordSection);
        Assert.Equal(today, page.RecordDate);
        Assert.True(page.HasRecordDateSelection);
        Assert.NotEmpty(page.Results.Runs);
    }

    [Fact]
    public async Task OnGetLatestRecordDateAsync_ReturnsLatestDateAndNoCacheHeaders()
    {
        var today = DateTimeProvider.GetLocalDate();
        var threeDaysAgo = today.AddDays(-3);
        await using var context = CreateContext();
        SeedSection(context, today, BetslipKinds.RolloverSlipNumber, "Rollover (1.30-1.50x)");
        SeedSection(context, threeDaysAgo, 1, "Small (2-5)");
        await context.SaveChangesAsync();

        var page = CreatePage(context);
        var result = await page.OnGetLatestRecordDateAsync("ladder", CancellationToken.None);

        var json = Assert.IsType<JsonResult>(result);
        Assert.NotNull(json.Value);
        var dateProp = json.Value.GetType().GetProperty("date")?.GetValue(json.Value)?.ToString();
        Assert.Equal(threeDaysAgo.ToString("yyyy-MM-dd"), dateProp);

        Assert.Equal("no-cache, no-store, must-revalidate", page.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-cache", page.Response.Headers.Pragma.ToString());
        Assert.Equal("0", page.Response.Headers.Expires.ToString());
    }

    [Fact]
    public async Task OnGetRecordCalendarAsync_And_OnGetRecordDayAsync_SetNoCacheHeaders()
    {
        var today = DateTimeProvider.GetLocalDate();
        await using var context = CreateContext();
        SeedSection(context, today, 1, "Small (2-5)");
        await context.SaveChangesAsync();

        var pageCalendar = CreatePage(context);
        var calendarResult = await pageCalendar.OnGetRecordCalendarAsync("ladder", today.ToString("yyyy-MM"), today, CancellationToken.None);
        Assert.IsType<PartialViewResult>(calendarResult);
        Assert.Equal("no-cache, no-store, must-revalidate", pageCalendar.Response.Headers.CacheControl.ToString());

        var pageDay = CreatePage(context);
        var dayResult = await pageDay.OnGetRecordDayAsync("ladder", today, CancellationToken.None);
        Assert.IsType<PartialViewResult>(dayResult);
        Assert.Equal("no-cache, no-store, must-revalidate", pageDay.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task OnGetAsync_PopulatesSmartAcca_AiDraws_AndTopFiveUpcomingValueSingles()
    {
        var today = DateTimeProvider.GetLocalDate();
        await using var context = CreateContext();
        context.BetslipSets.Add(new BetslipSet
        {
            SlipLocalDate = today,
            GeneratedAtUtc = DateTime.UtcNow,
            RunLabel = BetslipRunLabels.Morning,
            DayKind = BetslipDayKinds.Weekend,
            IsCurrent = true,
            SlipCount = 4,
            Slips =
            [
                new Betslip { SlipNumber = BetslipKinds.BankerSlipNumber, Title = "Banker of the Day", TierLabel = "Banker (2.5-6x)", BookingStatus = BetslipBookingStatuses.Booked, BookingCode = "BNK1" },
                new Betslip { SlipNumber = BetslipKinds.SmartAccaSlipNumber, Title = "Smart Acca", TierLabel = "Smart Acca (8-20x)", BookingStatus = BetslipBookingStatuses.Booked, BookingCode = "SMRT1" },
                new Betslip { SlipNumber = 1, Title = "Daily Acca", TierLabel = "Daily (30-100x)", BookingStatus = BetslipBookingStatuses.Booked, BookingCode = "LDD1" },
                new Betslip { SlipNumber = 7, Title = "AI Draws", TierLabel = BetslipKinds.DrawsTierLabel, BookingStatus = BetslipBookingStatuses.Booked, BookingCode = "DRW1" }
            ]
        });
        await context.SaveChangesAsync();

        var futureUtc = DateTime.UtcNow.AddHours(3);
        var valueBets = new FakeValueBetsService(
        [
            ..Enumerable.Range(1, 6).Select(i => new ValueBetDto
            {
                PredictionId = 500 + i,
                HomeTeam = $"ValueHome{i}",
                AwayTeam = $"ValueAway{i}",
                League = "Premier League",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                DecimalOdds = 1.95,
                MathematicalProbability = 0.65,
                ImpliedProbability = 0.51,
                Edge = 0.14 - i * 0.01,
                ExpectedValuePercent = 0.26 - i * 0.01,
                MatchDateTimeUtc = futureUtc.AddMinutes(i * 10),
                KickoffTime = "18:00",
                ExcludedDueToFixtureExclusivity = false
            }),
            new ValueBetDto
            {
                PredictionId = 998,
                HomeTeam = "NegativeEvHome",
                AwayTeam = "NegativeEvAway",
                League = "Premier League",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                DecimalOdds = 1.50,
                Edge = 0.04,
                ExpectedValuePercent = -0.02,
                MatchDateTimeUtc = futureUtc.AddMinutes(25),
                KickoffTime = "18:30",
                ExcludedDueToFixtureExclusivity = false
            },
            new ValueBetDto
            {
                PredictionId = 999,
                HomeTeam = "StartedHome",
                AwayTeam = "StartedAway",
                League = "Premier League",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                DecimalOdds = 1.95,
                Edge = 0.30,
                ExpectedValuePercent = 0.50,
                MatchDateTimeUtc = DateTime.UtcNow.AddMinutes(-30),
                KickoffTime = "14:00",
                ExcludedDueToFixtureExclusivity = false
            }
        ]);

        var page = CreatePage(context, valueBets);
        await page.OnGetAsync("smartacca", date: null, month: null, run: null, ct: CancellationToken.None);

        Assert.Equal(BetslipRecordSection.SmartAcca, page.RecordSection);
        Assert.NotNull(page.SmartAccaSlip);
        Assert.Equal("SMRT1", page.SmartAccaSlip!.BookingCode);
        Assert.NotNull(page.AiDrawsSlip);
        Assert.Equal("DRW1", page.AiDrawsSlip!.BookingCode);
        var ladder = Assert.Single(page.OtherSlips);
        Assert.Equal("LDD1", ladder.BookingCode);

        Assert.Equal(5, page.ValueSingles.Count);
        Assert.DoesNotContain(page.ValueSingles, v => v.HomeTeam == "StartedHome");
        Assert.DoesNotContain(page.ValueSingles, v => v.HomeTeam == "NegativeEvHome");
    }

    [Fact]
    public async Task OnGetAsync_WhenDuplicateRunLabelsExist_SelectsLatestSetForRun()
    {
        var today = DateTimeProvider.GetLocalDate();
        await using var context = CreateContext();
        context.BetslipSets.AddRange(
            new BetslipSet
            {
                SlipLocalDate = today,
                GeneratedAtUtc = DateTime.UtcNow.AddHours(-3),
                RunLabel = BetslipRunLabels.Midday,
                DayKind = BetslipDayKinds.Weekday,
                IsCurrent = false,
                SlipCount = 1,
                Slips = [new Betslip { SlipNumber = BetslipKinds.BankerSlipNumber, Title = "Banker", TierLabel = "Banker (2.5-6x)", BookingStatus = BetslipBookingStatuses.Booked, BookingCode = "OLDMID" }]
            },
            new BetslipSet
            {
                SlipLocalDate = today,
                GeneratedAtUtc = DateTime.UtcNow,
                RunLabel = BetslipRunLabels.Midday,
                DayKind = BetslipDayKinds.Weekday,
                IsCurrent = true,
                SlipCount = 1,
                Slips = [new Betslip { SlipNumber = BetslipKinds.BankerSlipNumber, Title = "Banker", TierLabel = "Banker (2.5-6x)", BookingStatus = BetslipBookingStatuses.Booked, BookingCode = "NEWMID" }]
            });
        await context.SaveChangesAsync();

        var page = CreatePage(context);
        await page.OnGetAsync(null, date: null, month: null, run: BetslipRunLabels.Midday, ct: CancellationToken.None);

        Assert.NotNull(page.BankerSlip);
        Assert.Equal("NEWMID", page.BankerSlip!.BookingCode);
    }

    [Fact]
    public async Task OnGetAsync_PopulatesBetBuilderSlip_FallbackFlag_VoidAdjustedOdds_AndTrackRecord()
    {
        var yesterday = DateTimeProvider.GetLocalDate().AddDays(-1);
        await using var context = CreateContext();

        context.Predictions.AddRange(
            new Prediction
            {
                Id = 701,
                Date = yesterday.ToString("dd-MM-yyyy"),
                Time = "16:00",
                MatchLocalDate = yesterday,
                League = "Premier League",
                HomeTeam = "Arsenal",
                AwayTeam = "Chelsea",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                ActualScore = "3-1",
                ActualOutcome = "Over 2.5",
                WasPublished = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid()
            },
            new Prediction
            {
                Id = 702,
                Date = yesterday.ToString("dd-MM-yyyy"),
                Time = "18:00",
                MatchLocalDate = yesterday,
                League = "Premier League",
                HomeTeam = "Everton",
                AwayTeam = "Fulham",
                PredictionCategory = "StraightWin",
                PredictedOutcome = "Home Win",
                ActualScore = "PST",
                ActualOutcome = "Postponed",
                WasPublished = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid()
            });

        context.BetslipSets.Add(new BetslipSet
        {
            SlipLocalDate = yesterday,
            GeneratedAtUtc = DateTime.UtcNow.AddDays(-1),
            RunLabel = BetslipRunLabels.Morning,
            DayKind = BetslipDayKinds.Weekday,
            IsCurrent = true,
            SlipCount = 2,
            Slips =
            [
                new Betslip
                {
                    SlipNumber = BetslipKinds.BankerSlipNumber,
                    Title = "Banker of the Day",
                    TierLabel = "Banker (2.5-6x)",
                    BookingStatus = BetslipBookingStatuses.Booked,
                    BookingCode = "BNKYEST",
                    CombinedDecimalOdds = 3.60,
                    SelectionCount = 2,
                    Selections =
                    [
                        new BetslipSelection { PredictionId = 701, HomeTeam = "Arsenal", AwayTeam = "Chelsea", Market = "Over2.5Goals", PredictedOutcome = "Over 2.5", DecimalOdds = 1.80, WasBooked = true },
                        new BetslipSelection { PredictionId = 702, HomeTeam = "Everton", AwayTeam = "Fulham", Market = "StraightWin", PredictedOutcome = "Home Win", DecimalOdds = 2.00, WasBooked = true }
                    ]
                },
                new Betslip
                {
                    SlipNumber = BetslipKinds.SgmSlipNumber,
                    Title = "Bet Builder",
                    TierLabel = "Bet Builder (1 Game)",
                    BookingStatus = BetslipBookingStatuses.Guide,
                    SelectionCount = 1,
                    Selections =
                    [
                        new BetslipSelection { PredictionId = 701, HomeTeam = "Arsenal", AwayTeam = "Chelsea", Market = "Over2.5Goals", PredictedOutcome = "Over 2.5", DecimalOdds = 1.80, WasBooked = false }
                    ]
                }
            ]
        });
        await context.SaveChangesAsync();

        var page = CreatePage(context);
        await page.OnGetAsync("banker", date: yesterday, month: null, run: null, ct: CancellationToken.None);

        Assert.True(page.IsShowingFallbackPreviousDay);
        Assert.NotNull(page.BetBuilderSlip);

        var run = Assert.Single(page.Results.Runs);
        var card = Assert.Single(run.Slips);
        Assert.Equal(BetslipHitStatus.Won, card.SlipHitStatus);
        Assert.True(card.HasVoidAdjustment);
        Assert.Equal(1.80, card.EffectiveCombinedOdds);
        Assert.Contains("3-1", card.ScoreBySelectionId.Values);

        Assert.NotNull(page.Results.TrackRecord);
        Assert.Equal(1, page.Results.TrackRecord!.WonSlips);
        Assert.Equal(100.0, page.Results.TrackRecord.HitRatePct);
    }

    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new ApplicationDbContext(options);
    }

    private static BetslipsModel CreatePage(
        ApplicationDbContext context,
        IValueBetsService? valueBetsService = null)
    {
        var metadataProvider = new EmptyModelMetadataProvider();
        var services = new ServiceCollection();
        services.AddSingleton<IModelMetadataProvider>(metadataProvider);
        var serviceProvider = services.BuildServiceProvider();

        var httpContext = new DefaultHttpContext
        {
            RequestServices = serviceProvider
        };

        var page = new BetslipsModel(
            new BetslipQueries(context),
            Options.Create(new BetslipSettings()),
            valueBetsService,
            new MemoryCache(new MemoryCacheOptions()));
        page.PageContext = new PageContext
        {
            HttpContext = httpContext,
            ViewData = new ViewDataDictionary(metadataProvider, new ModelStateDictionary())
        };
        return page;
    }

    private sealed class FakeValueBetsService(IReadOnlyList<ValueBetDto> bets) : IValueBetsService
    {
        public Task<IEnumerable<ValueBetDto>> GetTopValueBetsAsync(int limit = 60, CancellationToken ct = default) =>
            Task.FromResult<IEnumerable<ValueBetDto>>(bets.Take(limit));

        public Task<ValueBetReportDto> GetValueBetReportAsync(int limit = 60, CancellationToken ct = default) =>
            Task.FromResult(new ValueBetReportDto { Bets = bets.Take(limit).ToList() });

        public Task<ValueBetReportDto> GetValueBetReportAsync(int limit, ValueBetReportOptions? options, CancellationToken ct = default) =>
            Task.FromResult(new ValueBetReportDto { Bets = bets.Take(limit).ToList() });
    }

    private static void SeedSection(
        ApplicationDbContext context,
        DateOnly date,
        int slipNumber,
        string tierLabel)
    {
        context.BetslipSets.Add(new BetslipSet
        {
            SlipLocalDate = date,
            GeneratedAtUtc = DateTime.UtcNow.AddDays((date.DayNumber - DateTimeProvider.GetLocalDate().DayNumber)),
            RunLabel = BetslipRunLabels.Morning,
            DayKind = BetslipDayKinds.Weekday,
            IsCurrent = date == DateTimeProvider.GetLocalDate(),
            SlipCount = 1,
            Slips =
            [
                new Betslip
                {
                    SlipNumber = slipNumber,
                    Title = tierLabel,
                    TierLabel = tierLabel,
                    BookingStatus = BetslipBookingStatuses.Booked,
                    BookingCode = "CODE",
                    SelectionCount = 1,
                    Selections =
                    [
                        new BetslipSelection
                        {
                            PredictionId = slipNumber + date.DayNumber,
                            HomeTeam = "Home",
                            AwayTeam = "Away",
                            Market = "Over2.5",
                            PredictedOutcome = "Over 2.5",
                            WasBooked = true
                        }
                    ]
                }
            ]
        });
    }
}
