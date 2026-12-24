using System.Runtime.CompilerServices;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Infrastructure.Services.Llm;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class QuickSlipServiceTests
{
    [Fact]
    public async Task ParseAndStageAsync_ConvertsMatchDataProbabilitiesToOdds_AndComputesEv()
    {
        await using var db = CreateContext();
        var today = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTime.UtcNow.AddHours(3);

        db.MatchDatas.Add(new MatchData
        {
            Id = 1,
            HomeTeam = "Arsenal",
            AwayTeam = "Brighton",
            League = "Premier League",
            Date = today.ToString("dd-MM-yyyy"),
            Time = "18:00",
            MatchLocalDate = today,
            MatchDateTime = kickoffUtc,
            HomeWin = 0.60, // Stored as probability (0..1), NOT decimal odds
            Draw = 0.22,
            AwayWin = 0.18
        });

        db.Predictions.Add(CreatePrediction(
            id: 10,
            localDate: today,
            kickoffUtc: kickoffUtc,
            league: "Premier League",
            home: "Arsenal",
            away: "Brighton",
            category: "StraightWin",
            outcome: "Home Win",
            confidence: 0.72m));

        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.ParseAndStageAsync(new QuickSlipParseRequest
        {
            Input = "1 safe EPL home win"
        });

        Assert.True(result.Success);
        var leg = Assert.Single(result.StagedPicks);
        Assert.Equal("Arsenal", leg.HomeTeam);
        Assert.NotNull(leg.Odds);
        Assert.True(leg.Odds > 1.30m && leg.Odds < 2.0m, $"Expected probability-converted decimal odds, got {leg.Odds}");
        Assert.True(leg.ExpectedValue > 0m, $"Expected positive EV from 0.72 model prob vs 0.60 market prob, got {leg.ExpectedValue}");
    }

    [Fact]
    public async Task ParseAndStageAsync_OmittedCount_DefaultsToThreeEvenWhenMaxLegsIsTen()
    {
        await using var db = CreateContext();
        var today = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTime.UtcNow.AddHours(4);

        for (var i = 1; i <= 6; i++)
        {
            db.Predictions.Add(CreatePrediction(
                id: 100 + i,
                localDate: today,
                kickoffUtc: kickoffUtc.AddMinutes(i * 5),
                league: "Premier League",
                home: $"HomeTeam{i}",
                away: $"AwayTeam{i}",
                category: "Over2.5Goals",
                outcome: "Over 2.5",
                confidence: 0.70m + i * 0.02m));
        }

        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.ParseAndStageAsync(new QuickSlipParseRequest
        {
            Input = "safe over 2.5 goals picks",
            MaxLegs = 10
        });

        Assert.True(result.Success);
        Assert.Equal(3, result.StagedPicks.Count);
    }

    [Fact]
    public async Task ParseAndStageAsync_EnforcesOutcomeFilter_RiskGuardrails_AndUniqueFixtures()
    {
        await using var db = CreateContext();
        var today = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTime.UtcNow.AddHours(3);

        // Fixture 1: Home Win (low risk) + BTTS Yes (same fixture)
        db.Predictions.Add(CreatePrediction(201, today, kickoffUtc, "Premier League", "Liverpool", "Wolves", "StraightWin", "Home Win", 0.78m, riskLevel: "low", recommendPublish: true));
        db.Predictions.Add(CreatePrediction(202, today, kickoffUtc, "Premier League", "Liverpool", "Wolves", "BothTeamsScore", "BTTS", 0.76m, riskLevel: "low", recommendPublish: true));

        // Fixture 2: Away Win (should be excluded by "home wins")
        db.Predictions.Add(CreatePrediction(203, today, kickoffUtc, "Premier League", "Brentford", "Man City", "StraightWin", "Away Win", 0.80m, riskLevel: "low", recommendPublish: true));

        // Fixture 3: Home Win but RecommendPublish = false (MUST be excluded)
        db.Predictions.Add(CreatePrediction(204, today, kickoffUtc, "Premier League", "Chelsea", "Fulham", "StraightWin", "Home Win", 0.85m, riskLevel: "low", recommendPublish: false));

        // Fixture 4: Home Win but RiskLevel = high (MUST be excluded on Safe bias)
        db.Predictions.Add(CreatePrediction(205, today, kickoffUtc, "Premier League", "Everton", "Burnley", "StraightWin", "Home Win", 0.82m, riskLevel: "high", recommendPublish: true));

        // Fixture 5: No BTTS (for No BTTS filter test)
        db.Predictions.Add(CreatePrediction(206, today, kickoffUtc, "Serie A", "Inter", "Empoli", "BothTeamsScore", "No BTTS", 0.74m, riskLevel: "low", recommendPublish: true));

        // Fixture 6: BTTS Yes on distinct fixture
        db.Predictions.Add(CreatePrediction(207, today, kickoffUtc, "Bundesliga", "Bayern", "Dortmund", "BothTeamsScore", "BTTS", 0.75m, riskLevel: "low", recommendPublish: true));

        await db.SaveChangesAsync();

        var service = CreateService(db);

        // 1) Home Win + Safe guardrail check
        var homeResult = await service.ParseAndStageAsync(new QuickSlipParseRequest { Input = "3 safe EPL home wins" });
        Assert.True(homeResult.Success);
        var onlyHome = Assert.Single(homeResult.StagedPicks);
        Assert.Equal("Liverpool", onlyHome.HomeTeam);

        // 2) No BTTS outcome filter check
        var noBttsResult = await service.ParseAndStageAsync(new QuickSlipParseRequest { Input = "2 no btts picks" });
        Assert.True(noBttsResult.Success);
        var onlyNoBtts = Assert.Single(noBttsResult.StagedPicks);
        Assert.Equal("Inter", onlyNoBtts.HomeTeam);
        Assert.Equal("No BTTS", onlyNoBtts.Prediction);

        // 3) Mixed Straight Win + BTTS enforces unique fixtures (Liverpool shouldn't appear twice)
        var mixedResult = await service.ParseAndStageAsync(new QuickSlipParseRequest { Input = "3 straight wins and BTTS" });
        Assert.True(mixedResult.Success);
        var fixtureKeys = mixedResult.StagedPicks.Select(p => $"{p.HomeTeam}|{p.AwayTeam}").ToList();
        Assert.Equal(fixtureKeys.Count, fixtureKeys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task ParseAndStageAsync_TargetCombinedOdds_SelectsClosestCombination()
    {
        await using var db = CreateContext();
        var today = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTime.UtcNow.AddHours(3);

        // Odds ~2.0, ~2.0, ~1.5, ~1.3 -> 2.0 * 2.0 = 4.0 (closest to target 4.0 odds)
        var fixtures = new (int Id, string Home, double Prob, decimal Conf)[]
        {
            (301, "TeamA", 0.47, 0.72m), // ~2.02x
            (302, "TeamB", 0.47, 0.71m), // ~2.02x
            (303, "TeamC", 0.75, 0.78m), // ~1.27x
            (304, "TeamD", 0.76, 0.79m)  // ~1.25x
        };

        foreach (var f in fixtures)
        {
            db.MatchDatas.Add(new MatchData
            {
                Id = f.Id,
                HomeTeam = f.Home,
                AwayTeam = f.Home + " Opp",
                League = "Premier League",
                Date = today.ToString("dd-MM-yyyy"),
                Time = "18:00",
                MatchLocalDate = today,
                MatchDateTime = kickoffUtc,
                OverTwoGoals = f.Prob
            });
            db.Predictions.Add(CreatePrediction(f.Id, today, kickoffUtc, "Premier League", f.Home, f.Home + " Opp", "Over2.5Goals", "Over 2.5", f.Conf));
        }

        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.ParseAndStageAsync(new QuickSlipParseRequest
        {
            Input = "over 2.5 target 4 odds"
        });

        Assert.True(result.Success);
        Assert.InRange(result.TotalCombinedOdds, 3.0m, 5.2m);
    }

    [Fact]
    public async Task ParseAndStageAsync_TonightFallback_PreservesLeagueAndCurrentSlipExclusions()
    {
        await using var db = CreateContext();
        var today = DateTimeProvider.GetLocalDate();
        // Early afternoon WAT (13:00 WAT = 12:00 UTC) so "tonight" (17:00+ WAT) has 0 matches and triggers fallback
        var localNoonUtc = DateTimeProvider.ConvertLocalToUtc(today.ToDateTime(new TimeOnly(13, 0)));
        if (localNoonUtc <= DateTime.UtcNow.AddMinutes(10))
        {
            // Ensure kickoff is still upcoming relative to current clock while remaining before 17:00 WAT if possible;
            // otherwise place tomorrow's fixture in another league to verify league filter preservation.
            localNoonUtc = DateTime.UtcNow.AddHours(1);
        }

        db.Predictions.Add(CreatePrediction(401, today, localNoonUtc, "Premier League", "Arsenal", "Leeds", "Over2.5Goals", "Over 2.5", 0.74m));
        db.Predictions.Add(CreatePrediction(402, today, localNoonUtc, "Premier League", "Chelsea", "Wolves", "Over2.5Goals", "Over 2.5", 0.76m));
        db.Predictions.Add(CreatePrediction(403, today, localNoonUtc, "LaLiga", "Barcelona", "Getafe", "Over2.5Goals", "Over 2.5", 0.80m));

        await db.SaveChangesAsync();

        var service = CreateService(db);
        var result = await service.ParseAndStageAsync(new QuickSlipParseRequest
        {
            Input = "2 EPL over 2.5 tonight",
            CurrentSlipPredictionIds = [402]
        });

        Assert.True(result.Success);
        Assert.All(result.StagedPicks, p => Assert.Equal("Premier League", p.League));
        Assert.DoesNotContain(result.StagedPicks, p => p.PredictionId == 402);
    }

    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new ApplicationDbContext(options);
    }

    private static QuickSlipService CreateService(ApplicationDbContext db) =>
        new(db, new DisabledChatClient(), new PassThroughGuardrails(), NullLogger<QuickSlipService>.Instance);

    private static Prediction CreatePrediction(
        int id,
        DateOnly localDate,
        DateTime kickoffUtc,
        string league,
        string home,
        string away,
        string category,
        string outcome,
        decimal confidence,
        string? riskLevel = "low",
        bool? recommendPublish = true) =>
        new()
        {
            Id = id,
            Date = localDate.ToString("dd-MM-yyyy"),
            Time = DateTimeProvider.ConvertUtcToLocal(kickoffUtc).ToString("HH:mm"),
            MatchLocalDate = localDate,
            MatchDateTime = kickoffUtc,
            League = league,
            HomeTeam = home,
            AwayTeam = away,
            PredictionCategory = category,
            PredictedOutcome = outcome,
            ConfidenceScore = confidence,
            RiskLevel = riskLevel,
            RecommendPublish = recommendPublish,
            WasPublished = true,
            IsCurrentRevision = true,
            PredictionRunId = Guid.NewGuid()
        };

    private sealed class DisabledChatClient : IChatCompletionsClient
    {
        public bool IsConfigured => false;
        public string Provider => "test";
        public string Model => "test";
        public Task<ChatCompletionsResult> CompleteAsync(ChatCompletionsRequest request, CancellationToken ct = default) =>
            Task.FromResult(new ChatCompletionsResult { Success = false });
        public async IAsyncEnumerable<string> StreamAsync(ChatCompletionsRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class PassThroughGuardrails : IAiSecurityGuardrailService
    {
        public SecurityGuardrailResult ValidateInboundPrompt(string userPrompt) => SecurityGuardrailResult.Allowed();
        public string SanitizeOutboundContent(string content) => content;
        public AiChatResponse SanitizeOutboundResponse(AiChatResponse response) => response;
        public string GetHardenedSystemInstruction() => string.Empty;
    }
}
