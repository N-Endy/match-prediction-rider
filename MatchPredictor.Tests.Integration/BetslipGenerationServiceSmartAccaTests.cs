using MatchPredictor.Application.Services;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class BetslipGenerationServiceSmartAccaTests
{
    [Fact]
    public async Task GenerateDailyBetslipsAsync_ProducesSmartAccaSlip_WithoutOverlapOrCuratedSgm()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var today = DateTimeProvider.GetLocalDate();
        var kickoff = DateTime.UtcNow.AddHours(5);
        var fixtures = new List<SourceMarketFixture>();
        var predictions = new List<Prediction>();

        // Provide enough strong, live-quoted fixtures so Rollover, Banker, Ladder, and Smart Acca can all pack cleanly.
        for (var i = 1; i <= 40; i++)
        {
            var home = $"SmartHome{i}";
            var away = $"SmartAway{i}";
            var fixtureKey = $"smart-fx-{i}";
            var matchKickoff = kickoff.AddMinutes(i * 5);
            var league = i <= 15 ? "England: Premier League" : "Spain: La Liga";

            predictions.Add(new Prediction
            {
                Id = i,
                Date = today.ToString("dd-MM-yyyy"),
                Time = DateTimeProvider.ConvertUtcToLocal(matchKickoff).ToString("HH:mm"),
                MatchLocalDate = today,
                MatchDateTime = matchKickoff,
                League = league,
                HomeTeam = home,
                AwayTeam = away,
                FixtureKey = fixtureKey,
                PredictionCategory = i % 2 == 0 ? "BothTeamsScore" : "Over2.5Goals",
                PredictedOutcome = i % 2 == 0 ? "BTTS" : "Over 2.5",
                ConfidenceScore = 0.86m - i * 0.004m,
                WasPublished = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid()
            });

            fixtures.Add(new SourceMarketFixture
            {
                EventId = $"smart-evt-{i}",
                League = league,
                HomeTeam = home,
                AwayTeam = away,
                MatchTimeUtc = matchKickoff,
                BttsYesOdds = 1.72,
                Over25Odds = 1.78,
                Under25Odds = 2.05,
                HomeWinOdds = 1.68,
                AwayWinOdds = 4.20,
                DrawOdds = 3.50
            });
        }

        context.Predictions.AddRange(predictions);
        await context.SaveChangesAsync();

        var fixtureByPredictionId = predictions.ToDictionary(p => p.Id, p => p.FixtureKey);
        var service = new BetslipGenerationService(
            context,
            new FakeBookingService(),
            new FakePricingService { Fixtures = fixtures },
            new FakeAiAdvisor(),
            Options.Create(new BetslipSettings
            {
                BookingDelayMilliseconds = 0
            }),
            NullLogger<BetslipGenerationService>.Instance);

        await service.GenerateDailyBetslipsAsync("morning");

        var set = await context.BetslipSets
            .Include(s => s.Slips)
            .ThenInclude(s => s.Selections)
            .SingleAsync(s => s.IsCurrent);

        var smartAcca = Assert.Single(set.Slips, s => s.SlipNumber == BetslipKinds.SmartAccaSlipNumber);
        Assert.Equal("Smart Acca", smartAcca.Title);
        Assert.StartsWith("Smart Acca", smartAcca.TierLabel, StringComparison.Ordinal);
        Assert.True(smartAcca.CombinedDecimalOdds is >= 6.5 and <= 24.0);
        Assert.True(smartAcca.Selections.Count >= 3);
        Assert.NotEmpty(smartAcca.BookingCode);
        Assert.False(BetslipKinds.IsLadderSlip(smartAcca));
        Assert.DoesNotContain(set.Slips, BetslipKinds.IsBetBuilderSlip);

        // Verify strict fixture exclusivity across all public slips including Smart Acca.
        var seenFixtures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var slip in set.Slips.Where(s => !s.IsPrivate))
        {
            foreach (var sel in slip.Selections)
            {
                if (sel.PredictionId is int pid && fixtureByPredictionId.TryGetValue(pid, out var fx))
                {
                    Assert.True(seenFixtures.Add(fx), $"Fixture '{fx}' duplicated across slips.");
                }
            }
        }
    }

    private sealed class FakeBookingService : ISportyBetBookingService
    {
        public Task<BookingResult> BookGamesAsync(List<BookingSelection> selections) =>
            Task.FromResult(new BookingResult
            {
                Success = true,
                BookingCode = "SMART88",
                BookingUrl = "https://www.sportybet.com/ng/sport/football?share=SMART88",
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

    private sealed class FakeAiAdvisor : IAiAdvisorService
    {
        public Task<AiChatResponse> GetAdviceAsync(string userPrompt, string sessionId, CancellationToken ct = default) =>
            Task.FromResult(new AiChatResponse());

        public Task<string> AnalyzeValueBetsAsync(string payload, CancellationToken ct = default) =>
            Task.FromResult(string.Empty);

        public Task<IReadOnlyList<BetslipDrawPickSelection>> SelectBestDrawPicksAsync(
            IReadOnlyList<BetslipDrawPickRequest> candidates,
            int count = 5,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BetslipDrawPickSelection>>([]);

        public Task<BankerPickResult> SelectBankerPicksAsync(
            IReadOnlyList<BankerPickRequest> candidates,
            double minOdds,
            double maxOdds,
            CancellationToken ct = default) =>
            Task.FromResult(new BankerPickResult
            {
                Picks = candidates.Take(3).Select(c => new BetslipDrawPickSelection { PredictionId = c.PredictionId }).ToList(),
                RiskNote = "ok"
            });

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

        public Task<BetslipScreenResult> ScreenBetslipCandidatesAsync(
            IReadOnlyList<BetslipScreenRequest> candidates,
            CancellationToken ct = default) =>
            Task.FromResult(new BetslipScreenResult
            {
                Scores = candidates.Select(c => new BetslipScreenPick
                {
                    PredictionId = c.PredictionId,
                    Score = (double)c.Confidence * 100d
                }).ToList()
            });

        public Task<LadderComposeResult> ComposeLadderSlipsAsync(
            IReadOnlyList<LadderRankRequest> candidates,
            IReadOnlyList<LadderComposeBandRequest> bands,
            CancellationToken ct = default) =>
            Task.FromResult(new LadderComposeResult());
    }
}
