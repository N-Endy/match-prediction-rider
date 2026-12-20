using MatchPredictor.Application.Services;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class BetslipGenerationServiceBankerTests
{
    [Fact]
    public async Task GenerateDailyBetslipsAsync_ProducesBankerSlip_WithValidOddsProduct()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var today = DateTimeProvider.GetLocalDate();
        var kickoff = DateTime.UtcNow.AddHours(5);
        var fixtures = new List<SourceMarketFixture>();
        var predictions = new List<Prediction>();

        for (var i = 1; i <= 6; i++)
        {
            var home = $"BankerHome{i}";
            var away = $"BankerAway{i}";
            var fixtureKey = $"banker-fx-{i}";
            var matchKickoff = kickoff.AddMinutes(i * 10);
            predictions.Add(new Prediction
            {
                Id = i,
                Date = today.ToString("dd-MM-yyyy"),
                Time = DateTimeProvider.ConvertUtcToLocal(matchKickoff).ToString("HH:mm"),
                MatchLocalDate = today,
                MatchDateTime = matchKickoff,
                League = "Test League",
                HomeTeam = home,
                AwayTeam = away,
                FixtureKey = fixtureKey,
                PredictionCategory = i % 2 == 0 ? "BothTeamsScore" : "Over2.5Goals",
                PredictedOutcome = i % 2 == 0 ? "BTTS" : "Over 2.5",
                ConfidenceScore = 0.80m - i * 0.01m,
                WasPublished = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid()
            });

            fixtures.Add(new SourceMarketFixture
            {
                EventId = $"evt-{i}",
                League = "Test League",
                HomeTeam = home,
                AwayTeam = away,
                MatchTimeUtc = matchKickoff,
                BttsYesOdds = 1.55,
                Over25Odds = 1.60,
                Under25Odds = 2.20,
                HomeWinOdds = 1.70,
                AwayWinOdds = 4.50,
                DrawOdds = 3.40
            });
        }

        context.Predictions.AddRange(predictions);
        await context.SaveChangesAsync();

        var booking = new FakeBookingService();
        var pricing = new FakePricingService { Fixtures = fixtures };
        var ai = new FakeBankerAiAdvisor
        {
            ResultFactory = candidates => new BankerPickResult
            {
                Picks = candidates.Take(4).Select(c => new BetslipDrawPickSelection
                {
                    PredictionId = c.PredictionId,
                    Reason = "Solid alignment"
                }).ToList(),
                RiskNote = "High stakes — verify lineups."
            }
        };

        var settings = Options.Create(new BetslipSettings
        {
            BookingDelayMilliseconds = 0,
            BankerMinConfidence = 0.60,
            BankerMinOdds = 5.0,
            BankerMaxOdds = 10.0,
            BankerFallbackMinOdds = 4.0,
            BankerFallbackMaxOdds = 12.0,
            BankerShortlistSize = 20,
            BankerMaxPicks = 8,
            MaxSelectionsPerSlip = 50
        });

        var service = new BetslipGenerationService(
            context,
            booking,
            pricing,
            ai,
            settings,
            NullLogger<BetslipGenerationService>.Instance);

        await service.GenerateDailyBetslipsAsync("morning");

        var set = await context.BetslipSets
            .Include(s => s.Slips)
            .ThenInclude(s => s.Selections)
            .SingleAsync(s => s.IsCurrent);

        var banker = Assert.Single(set.Slips, s => s.SlipNumber == BetslipGenerationService.BankerSlipNumber);
        Assert.Equal("Banker of the Day", banker.Title);
        Assert.True(banker.CombinedDecimalOdds is >= 5.0 and <= 10.0);
        Assert.Equal("High stakes — verify lineups.", banker.AiSummary);
        Assert.NotEmpty(banker.BookingCode);
        Assert.All(banker.Selections, s => Assert.True(s.DecimalOdds is > 1));
    }

    [Fact]
    public async Task GenerateDailyBetslipsAsync_CapsBankerAiShortlist_AndExcludesBelowMinConfidenceCandidates()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var today = DateTimeProvider.GetLocalDate();
        var kickoff = DateTime.UtcNow.AddHours(5);
        var fixtures = new List<SourceMarketFixture>();

        for (var i = 1; i <= 35; i++)
        {
            var home = $"CapHome{i}";
            var away = $"CapAway{i}";
            var matchKickoff = kickoff.AddMinutes(i * 5);
            // First 25 are eligible (>= 0.65), last 10 are ineligible (< 0.65)
            var confidence = i <= 25 ? 0.85m - (i * 0.005m) : 0.55m;
            context.Predictions.Add(new Prediction
            {
                Id = 100 + i,
                Date = today.ToString("dd-MM-yyyy"),
                Time = DateTimeProvider.ConvertUtcToLocal(matchKickoff).ToString("HH:mm"),
                MatchLocalDate = today,
                MatchDateTime = matchKickoff,
                League = "Premier League",
                HomeTeam = home,
                AwayTeam = away,
                FixtureKey = $"cap-fx-{i}",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                ConfidenceScore = confidence,
                WasPublished = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid()
            });

            fixtures.Add(new SourceMarketFixture
            {
                EventId = $"cap-evt-{i}",
                League = "Premier League",
                HomeTeam = home,
                AwayTeam = away,
                MatchTimeUtc = matchKickoff,
                Over25Odds = 1.65
            });
        }

        await context.SaveChangesAsync();

        var ai = new FakeBankerAiAdvisor
        {
            ResultFactory = candidates => new BankerPickResult
            {
                Picks = candidates.Take(2).Select(c => new BetslipDrawPickSelection
                {
                    PredictionId = c.PredictionId,
                    Reason = "Top capped banker leg"
                }).ToList(),
                RiskNote = "AI-vetted capped banker."
            }
        };

        var settings = Options.Create(new BetslipSettings
        {
            BookingDelayMilliseconds = 0,
            BankerMinConfidence = 0.65,
            BankerMinOdds = 2.5,
            BankerMaxOdds = 6.0,
            BankerFallbackMinOdds = 2.0,
            BankerFallbackMaxOdds = 8.0,
            BankerShortlistSize = 12,
            BankerMaxPicks = 4,
            MaxSelectionsPerSlip = 50
        });

        var service = new BetslipGenerationService(
            context,
            new FakeBookingService(),
            new FakePricingService { Fixtures = fixtures },
            ai,
            settings,
            NullLogger<BetslipGenerationService>.Instance);

        await service.GenerateDailyBetslipsAsync("morning");

        Assert.NotNull(ai.LastCandidates);
        Assert.True(ai.LastCandidates!.Count <= 12, $"Expected Banker AI shortlist <= 12, got {ai.LastCandidates.Count}.");
        Assert.All(ai.LastCandidates, c => Assert.True((double)c.Confidence >= 0.65));
    }

    [Fact]
    public async Task GenerateDailyBetslipsAsync_FallsBackToDeterministic_WhenAiReturnsJunk()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var today = DateTimeProvider.GetLocalDate();
        var kickoff = DateTime.UtcNow.AddHours(4);

        for (var i = 1; i <= 5; i++)
        {
            var matchKickoff = kickoff.AddMinutes(i * 15);
            context.Predictions.Add(new Prediction
            {
                Id = 100 + i,
                Date = today.ToString("dd-MM-yyyy"),
                Time = DateTimeProvider.ConvertUtcToLocal(matchKickoff).ToString("HH:mm"),
                MatchLocalDate = today,
                MatchDateTime = matchKickoff,
                League = "Fallback League",
                HomeTeam = $"FbHome{i}",
                AwayTeam = $"FbAway{i}",
                FixtureKey = $"fb-fx-{i}",
                PredictionCategory = "BothTeamsScore",
                PredictedOutcome = "BTTS",
                ConfidenceScore = 0.78m,
                WasPublished = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid()
            });
        }

        await context.SaveChangesAsync();

        var fixtures = Enumerable.Range(1, 5).Select(i => new SourceMarketFixture
        {
            EventId = $"fb-evt-{i}",
            League = "Fallback League",
            HomeTeam = $"FbHome{i}",
            AwayTeam = $"FbAway{i}",
            MatchTimeUtc = kickoff.AddMinutes(i * 15),
            BttsYesOdds = 1.55
        }).ToList();

        var service = new BetslipGenerationService(
            context,
            new FakeBookingService(),
            new FakePricingService { Fixtures = fixtures },
            new FakeBankerAiAdvisor { ResultFactory = _ => new BankerPickResult() },
            Options.Create(new BetslipSettings
            {
                BookingDelayMilliseconds = 0,
                BankerMinConfidence = 0.60,
                BankerMinOdds = 5.0,
                BankerMaxOdds = 10.0,
                BankerFallbackMinOdds = 4.0,
                BankerFallbackMaxOdds = 12.0
            }),
            NullLogger<BetslipGenerationService>.Instance);

        await service.GenerateDailyBetslipsAsync("midday");

        var banker = await context.Betslips
            .Include(s => s.Selections)
            .SingleAsync(s => s.SlipNumber == BetslipGenerationService.BankerSlipNumber);

        Assert.Contains("not AI-vetted", banker.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(banker.CombinedDecimalOdds is >= 4.0 and <= 12.0);
        Assert.NotEmpty(banker.Selections);
    }

    [Fact]
    public async Task GenerateDailyBetslipsAsync_KeepsBankerAiPicks_AfterDroppingUnknownId()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var today = DateTimeProvider.GetLocalDate();
        var kickoff = DateTime.UtcNow.AddHours(5);
        var fixtures = new List<SourceMarketFixture>();
        var predictions = new List<Prediction>();

        for (var i = 1; i <= 6; i++)
        {
            var matchKickoff = kickoff.AddMinutes(i * 10);
            predictions.Add(new Prediction
            {
                Id = i,
                Date = today.ToString("dd-MM-yyyy"),
                Time = DateTimeProvider.ConvertUtcToLocal(matchKickoff).ToString("HH:mm"),
                MatchLocalDate = today,
                MatchDateTime = matchKickoff,
                League = "Test League",
                HomeTeam = $"KeepHome{i}",
                AwayTeam = $"KeepAway{i}",
                FixtureKey = $"keep-fx-{i}",
                PredictionCategory = "BothTeamsScore",
                PredictedOutcome = "BTTS",
                ConfidenceScore = 0.80m,
                WasPublished = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid()
            });
            fixtures.Add(new SourceMarketFixture
            {
                EventId = $"keep-evt-{i}",
                League = "Test League",
                HomeTeam = $"KeepHome{i}",
                AwayTeam = $"KeepAway{i}",
                MatchTimeUtc = matchKickoff,
                BttsYesOdds = 1.55
            });
        }

        context.Predictions.AddRange(predictions);
        await context.SaveChangesAsync();

        var service = new BetslipGenerationService(
            context,
            new FakeBookingService(),
            new FakePricingService { Fixtures = fixtures },
            new FakeBankerAiAdvisor
            {
                ResultFactory = candidates => new BankerPickResult
                {
                    Picks =
                    [
                        new BetslipDrawPickSelection { PredictionId = candidates[0].PredictionId, Reason = "Keep" },
                        new BetslipDrawPickSelection { PredictionId = 999, Reason = "Invented" },
                        new BetslipDrawPickSelection { PredictionId = candidates[1].PredictionId, Reason = "Keep" },
                        new BetslipDrawPickSelection { PredictionId = candidates[2].PredictionId, Reason = "Keep" },
                        new BetslipDrawPickSelection { PredictionId = candidates[3].PredictionId, Reason = "Keep" },
                        new BetslipDrawPickSelection { PredictionId = candidates[4].PredictionId, Reason = "Keep" }
                    ],
                    RiskNote = "Partial accept after dropping an invented id."
                }
            },
            Options.Create(new BetslipSettings
            {
                BookingDelayMilliseconds = 0,
                BankerMinOdds = 5.0,
                BankerMaxOdds = 10.0,
                BankerFallbackMinOdds = 4.0,
                BankerFallbackMaxOdds = 12.0,
                BankerMaxPicks = 8
            }),
            NullLogger<BetslipGenerationService>.Instance);

        await service.GenerateDailyBetslipsAsync("morning");

        var banker = await context.Betslips
            .Include(s => s.Selections)
            .SingleAsync(s => s.SlipNumber == BetslipGenerationService.BankerSlipNumber);

        Assert.Equal(5, banker.Selections.Count);
        Assert.DoesNotContain(banker.Selections, selection => selection.PredictionId == 999);
        Assert.Equal("Partial accept after dropping an invented id.", banker.AiSummary);
        Assert.DoesNotContain("not AI-vetted", banker.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(banker.CombinedDecimalOdds is >= 5.0 and <= 10.0);
    }

    [Fact]
    public async Task GenerateDailyBetslipsAsync_SendsFullEligiblePool_NotConfidenceShortlistOf20()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var today = DateTimeProvider.GetLocalDate();
        var kickoff = DateTime.UtcNow.AddHours(5);
        var fixtures = new List<SourceMarketFixture>();
        var predictions = new List<Prediction>();

        for (var i = 1; i <= 25; i++)
        {
            var matchKickoff = kickoff.AddMinutes(i * 10);
            predictions.Add(new Prediction
            {
                Id = i,
                Date = today.ToString("dd-MM-yyyy"),
                Time = DateTimeProvider.ConvertUtcToLocal(matchKickoff).ToString("HH:mm"),
                MatchLocalDate = today,
                MatchDateTime = matchKickoff,
                League = "Test League",
                HomeTeam = $"PoolHome{i}",
                AwayTeam = $"PoolAway{i}",
                FixtureKey = $"pool-fx-{i}",
                PredictionCategory = "BothTeamsScore",
                PredictedOutcome = "BTTS",
                ConfidenceScore = 0.90m - i * 0.001m,
                WasPublished = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid()
            });
            fixtures.Add(new SourceMarketFixture
            {
                EventId = $"pool-evt-{i}",
                League = "Test League",
                HomeTeam = $"PoolHome{i}",
                AwayTeam = $"PoolAway{i}",
                MatchTimeUtc = matchKickoff,
                BttsYesOdds = 1.55
            });
        }

        context.Predictions.AddRange(predictions);
        await context.SaveChangesAsync();

        var ai = new FakeBankerAiAdvisor
        {
            ResultFactory = candidates => new BankerPickResult
            {
                Picks = candidates.TakeLast(4).Select(c => new BetslipDrawPickSelection
                {
                    PredictionId = c.PredictionId,
                    Reason = "Research promoted"
                }).ToList(),
                RiskNote = "AI picked from capped research shortlist."
            }
        };

        var service = new BetslipGenerationService(
            context,
            new FakeBookingService(),
            new FakePricingService { Fixtures = fixtures },
            ai,
            Options.Create(new BetslipSettings
            {
                BookingDelayMilliseconds = 0,
                BankerMinConfidence = 0.60,
                BankerMinOdds = 5.0,
                BankerMaxOdds = 10.0,
                BankerFallbackMinOdds = 4.0,
                BankerFallbackMaxOdds = 12.0,
                BankerShortlistSize = 20,
                BankerMaxPicks = 8,
                RolloverMinOdds = 1.20,
                RolloverMaxOdds = 1.50,
                RolloverFallbackMinOdds = 1.15,
                RolloverFallbackMaxOdds = 1.20
            }),
            NullLogger<BetslipGenerationService>.Instance);

        await service.GenerateDailyBetslipsAsync("morning");

        Assert.NotNull(ai.LastCandidates);
        Assert.Equal(20, ai.LastCandidates.Count);

        var banker = await context.Betslips
            .Include(s => s.Selections)
            .SingleAsync(s => s.SlipNumber == BetslipGenerationService.BankerSlipNumber);

        Assert.Equal(4, banker.Selections.Count);
        Assert.True(banker.CombinedDecimalOdds is >= 5.0 and <= 10.0);
        Assert.Equal("AI picked from capped research shortlist.", banker.AiSummary);
    }

    [Fact]
    public async Task GenerateDailyBetslipsAsync_SendsAllScreenedLiveQuotedPassersToBanker()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var today = DateTimeProvider.GetLocalDate();
        var kickoff = DateTime.UtcNow.AddHours(5);
        var fixtures = new List<SourceMarketFixture>();

        for (var i = 1; i <= 45; i++)
        {
            var matchKickoff = kickoff.AddMinutes(i * 5);
            context.Predictions.Add(new Prediction
            {
                Id = i,
                Date = today.ToString("dd-MM-yyyy"),
                Time = DateTimeProvider.ConvertUtcToLocal(matchKickoff).ToString("HH:mm"),
                MatchLocalDate = today,
                MatchDateTime = matchKickoff,
                League = "Cap League",
                HomeTeam = $"CapHome{i}",
                AwayTeam = $"CapAway{i}",
                FixtureKey = $"cap-fx-{i}",
                PredictionCategory = "BothTeamsScore",
                PredictedOutcome = "BTTS",
                ConfidenceScore = 0.90m - i * 0.001m,
                WasPublished = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid()
            });
            fixtures.Add(new SourceMarketFixture
            {
                EventId = $"cap-evt-{i}",
                League = "Cap League",
                HomeTeam = $"CapHome{i}",
                AwayTeam = $"CapAway{i}",
                MatchTimeUtc = matchKickoff,
                BttsYesOdds = 1.55
            });
        }

        await context.SaveChangesAsync();

        var ai = new FakeBankerAiAdvisor
        {
            ResultFactory = candidates => new BankerPickResult
            {
                Picks = candidates.Take(4).Select(c => new BetslipDrawPickSelection { PredictionId = c.PredictionId }).ToList(),
                RiskNote = "full-card"
            }
        };

        var service = new BetslipGenerationService(
            context,
            new FakeBookingService(),
            new FakePricingService { Fixtures = fixtures },
            ai,
            Options.Create(new BetslipSettings
            {
                BookingDelayMilliseconds = 0,
                BankerMinConfidence = 0.60,
                BankerMinOdds = 5.0,
                BankerMaxOdds = 10.0,
                BankerFallbackMinOdds = 4.0,
                BankerFallbackMaxOdds = 12.0,
                BankerShortlistSize = 20,
                ScreenBatchSize = 25,
                RolloverMinOdds = 1.20,
                RolloverMaxOdds = 1.50,
                RolloverFallbackMinOdds = 1.15,
                RolloverFallbackMaxOdds = 1.20
            }),
            NullLogger<BetslipGenerationService>.Instance);

        await service.GenerateDailyBetslipsAsync("morning");

        Assert.Equal(2, ai.ScreenedBatches.Count);
        Assert.Equal(25, ai.ScreenedBatches[0].Count);
        Assert.Equal(20, ai.ScreenedBatches[1].Count);
        Assert.Equal(45, ai.ScreenedBatches.SelectMany(b => b.Select(c => c.PredictionId)).Distinct().Count());
        Assert.NotNull(ai.LastCandidates);
        Assert.Equal(20, ai.LastCandidates.Count);
    }

    [Fact]
    public async Task GenerateDailyBetslipsAsync_PacksBankerFromLiveQuotedLeftovers_WhenScreenPassesFewIds()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var today = DateTimeProvider.GetLocalDate();
        var kickoff = DateTime.UtcNow.AddHours(5);
        var fixtures = new List<SourceMarketFixture>();
        var predictions = new List<Prediction>();

        for (var i = 1; i <= 6; i++)
        {
            var matchKickoff = kickoff.AddMinutes(i * 10);
            predictions.Add(new Prediction
            {
                Id = i,
                Date = today.ToString("dd-MM-yyyy"),
                Time = DateTimeProvider.ConvertUtcToLocal(matchKickoff).ToString("HH:mm"),
                MatchLocalDate = today,
                MatchDateTime = matchKickoff,
                League = "Test League",
                HomeTeam = $"LeftoverHome{i}",
                AwayTeam = $"LeftoverAway{i}",
                FixtureKey = $"leftover-fx-{i}",
                PredictionCategory = "BothTeamsScore",
                PredictedOutcome = "BTTS",
                ConfidenceScore = 0.80m,
                WasPublished = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid()
            });
            fixtures.Add(new SourceMarketFixture
            {
                EventId = $"leftover-evt-{i}",
                League = "Test League",
                HomeTeam = $"LeftoverHome{i}",
                AwayTeam = $"LeftoverAway{i}",
                MatchTimeUtc = matchKickoff,
                BttsYesOdds = 1.55
            });
        }

        context.Predictions.AddRange(predictions);
        await context.SaveChangesAsync();

        var ai = new FakeBankerAiAdvisor
        {
            ScreenPassLimit = 1,
            ResultFactory = _ => new BankerPickResult()
        };

        var service = new BetslipGenerationService(
            context,
            new FakeBookingService(),
            new FakePricingService { Fixtures = fixtures },
            ai,
            Options.Create(new BetslipSettings
            {
                BookingDelayMilliseconds = 0,
                BankerMinOdds = 5.0,
                BankerMaxOdds = 10.0,
                BankerFallbackMinOdds = 4.0,
                BankerFallbackMaxOdds = 12.0,
                BankerMaxPicks = 8,
                RolloverMinOdds = 1.20,
                RolloverMaxOdds = 1.50,
                RolloverFallbackMinOdds = 1.15,
                RolloverFallbackMaxOdds = 1.20
            }),
            NullLogger<BetslipGenerationService>.Instance,
            Options.Create(new PredictionSettings { ValueBetMinimumEdge = 0.03 }));

        await service.GenerateDailyBetslipsAsync("morning");

        var banker = await context.Betslips
            .Include(s => s.Selections)
            .SingleAsync(s => s.SlipNumber == BetslipGenerationService.BankerSlipNumber);

        Assert.NotNull(ai.LastCandidates);
        Assert.Equal(6, ai.LastCandidates.Count);
        Assert.True(banker.Selections.Count >= 4);
        Assert.True(banker.CombinedDecimalOdds is >= 4.0 and <= 12.0);
    }

    private sealed class FakeBookingService : ISportyBetBookingService
    {
        public Task<BookingResult> BookGamesAsync(List<BookingSelection> selections) =>
            Task.FromResult(new BookingResult
            {
                Success = true,
                BookingCode = "BANKER1",
                BookingUrl = "https://www.sportybet.com/ng/sport/football?share=" + "BANKER1",
                BookedCount = selections.Count,
                Message = $"Booked {selections.Count}/{selections.Count} games."
            });
    }

    private sealed class FakePricingService : ISourceMarketPricingService
    {
        public IReadOnlyList<SourceMarketFixture> Fixtures { get; init; } = [];

        public Task<IReadOnlyList<SourceMarketFixture>> GetTodaySourceMarketFixturesAsync(CancellationToken ct = default) =>
            Task.FromResult(Fixtures);
    }

    private sealed class FakeBankerAiAdvisor : IAiAdvisorService
    {
        public Func<IReadOnlyList<BankerPickRequest>, BankerPickResult> ResultFactory { get; init; } =
            _ => new BankerPickResult();

        public Task<AiChatResponse> GetAdviceAsync(string userPrompt, string sessionId, CancellationToken ct = default) =>
            Task.FromResult(new AiChatResponse());

        public Task<string> AnalyzeValueBetsAsync(string payload, CancellationToken ct = default) =>
            Task.FromResult(string.Empty);

        public Task<IReadOnlyList<BetslipDrawPickSelection>> SelectBestDrawPicksAsync(
            IReadOnlyList<BetslipDrawPickRequest> candidates,
            int count = 5,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BetslipDrawPickSelection>>([]);

        public IReadOnlyList<BankerPickRequest>? LastCandidates { get; private set; }
        public List<IReadOnlyList<BetslipScreenRequest>> ScreenedBatches { get; } = [];

        public Task<BankerPickResult> SelectBankerPicksAsync(
            IReadOnlyList<BankerPickRequest> candidates,
            double minOdds,
            double maxOdds,
            CancellationToken ct = default)
        {
            LastCandidates = candidates.ToList();
            return Task.FromResult(ResultFactory(candidates));
        }

        public Task<BankerPickResult> SelectRolloverPickAsync(
            IReadOnlyList<BankerPickRequest> candidates,
            double minOdds,
            double maxOdds,
            CancellationToken ct = default) =>
            Task.FromResult(new BankerPickResult());

        public Task<LadderRankResult> RankLadderCandidatesAsync(
            IReadOnlyList<LadderRankRequest> candidates,
            CancellationToken ct = default) =>
            Task.FromResult(new LadderRankResult());

        public int? ScreenPassLimit { get; init; }

        public Task<BetslipScreenResult> ScreenBetslipCandidatesAsync(
            IReadOnlyList<BetslipScreenRequest> candidates,
            CancellationToken ct = default)
        {
            ScreenedBatches.Add(candidates.ToList());
            var passed = ScreenPassLimit is int limit
                ? candidates.Take(limit)
                : candidates;
            return Task.FromResult(new BetslipScreenResult
            {
                Scores = passed.Select(c => new BetslipScreenPick
                {
                    PredictionId = c.PredictionId,
                    Score = (double)c.Confidence * 100d
                }).ToList()
            });
        }

        public Task<LadderComposeResult> ComposeLadderSlipsAsync(
            IReadOnlyList<LadderRankRequest> candidates,
            IReadOnlyList<LadderComposeBandRequest> bands,
            CancellationToken ct = default) =>
            Task.FromResult(new LadderComposeResult());
    }
}
