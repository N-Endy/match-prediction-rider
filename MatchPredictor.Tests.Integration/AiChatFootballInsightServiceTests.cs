using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class AiChatFootballInsightServiceTests
{
    [Fact]
    public async Task GetInsightsAsync_FiltersByTeamLookupKeysAcrossSources_AndBuildsFormAndHeadToHead()
    {
        await using var context = CreateContext();
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var cutoffUtc = new DateTime(2026, 12, 5, 18, 0, 0, DateTimeKind.Utc);

        context.MatchScores.AddRange(
            CreateScore("England - Premier League", "Arsenal", "Chelsea", "2:1", cutoffUtc.AddDays(-10)),
            CreateScore("England - Premier League", "Arsenal", "Everton", "3:0", cutoffUtc.AddDays(-20)),
            CreateScore("England - Premier League", "Liverpool", "Arsenal", "1:1", cutoffUtc.AddDays(-30)),
            CreateScore("England - Premier League", "Chelsea", "Fulham", "2:0", cutoffUtc.AddDays(-15)),
            // Unrelated matches that must be excluded by the SQL filter
            CreateScore("Spain - LaLiga", "Barcelona", "Sevilla", "4:0", cutoffUtc.AddDays(-5)),
            // Live match that must be excluded
            new MatchScore
            {
                League = "England - Premier League",
                HomeTeam = "Arsenal",
                AwayTeam = "Tottenham",
                HomeTeamKey = TeamIdentityMatcher.CreateTeamLookupKey("Arsenal", "England - Premier League"),
                AwayTeamKey = TeamIdentityMatcher.CreateTeamLookupKey("Tottenham", "England - Premier League"),
                Score = "1:0",
                MatchTime = cutoffUtc.AddHours(-1),
                IsLive = true
            });

        context.AiScoreMatchScores.Add(new AiScoreMatchScore
        {
            League = "England - Premier League",
            HomeTeam = "Brentford",
            AwayTeam = "Chelsea",
            HomeTeamKey = TeamIdentityMatcher.CreateTeamLookupKey("Brentford", "England - Premier League"),
            AwayTeamKey = TeamIdentityMatcher.CreateTeamLookupKey("Chelsea", "England - Premier League"),
            Score = "0:2",
            MatchTime = cutoffUtc.AddDays(-25),
            IsLive = false
        });

        await context.SaveChangesAsync();

        var service = CreateService(context, cache);
        var insights = await service.GetInsightsAsync(
        [
            new AiChatFootballInsightRequest
            {
                ActionKey = "match-1",
                HomeTeam = "Arsenal",
                AwayTeam = "Chelsea",
                League = "England - Premier League",
                PredictionCategory = "StraightWin",
                PredictedOutcome = "Home Win",
                MatchDateTimeUtc = cutoffUtc,
                MatchLocalDate = new DateOnly(2026, 12, 5)
            }
        ]);

        var snapshot = Assert.Single(insights).Value;
        Assert.Equal("InternalHistory", snapshot.InsightSource);
        Assert.Equal(3, snapshot.HomeForm.SampleSize);
        Assert.Equal(2, snapshot.HomeForm.VenueSampleSize);
        Assert.Equal(3, snapshot.AwayForm.SampleSize);
        Assert.Equal(2, snapshot.AwayForm.VenueSampleSize);
        Assert.NotNull(snapshot.HeadToHead);
        Assert.Equal(1, snapshot.HeadToHead!.SampleSize);
        Assert.Equal(1, snapshot.HeadToHead.HomeTeamWins);
    }

    [Fact]
    public async Task GetInsightsAsync_SupportsEmptyKeyTeamNames_LikeAfc()
    {
        await using var context = CreateContext();
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var cutoffUtc = new DateTime(2026, 12, 5, 18, 0, 0, DateTimeKind.Utc);

        context.MatchScores.AddRange(
            new MatchScore
            {
                League = "Netherlands - Tweede Divisie",
                HomeTeam = "AFC",
                AwayTeam = "Kloetinge",
                HomeTeamKey = string.Empty,
                AwayTeamKey = "kloetinge",
                Score = "2:0",
                MatchTime = cutoffUtc.AddDays(-7),
                IsLive = false
            },
            new MatchScore
            {
                League = "Netherlands - Tweede Divisie",
                HomeTeam = "Hardenberg",
                AwayTeam = "AFC",
                HomeTeamKey = "hardenberg",
                AwayTeamKey = string.Empty,
                Score = "1:1",
                MatchTime = cutoffUtc.AddDays(-14),
                IsLive = false
            });
        await context.SaveChangesAsync();

        var service = CreateService(context, cache);
        var insights = await service.GetInsightsAsync(
        [
            new AiChatFootballInsightRequest
            {
                ActionKey = "match-afc",
                HomeTeam = "AFC",
                AwayTeam = "Kloetinge",
                League = "Netherlands - Tweede Divisie",
                PredictionCategory = "StraightWin",
                PredictedOutcome = "Home Win",
                MatchDateTimeUtc = cutoffUtc,
                MatchLocalDate = new DateOnly(2026, 12, 5)
            }
        ]);

        var snapshot = Assert.Single(insights).Value;
        Assert.Equal(2, snapshot.HomeForm.SampleSize);
        Assert.Equal(1, snapshot.AwayForm.SampleSize);
        Assert.NotNull(snapshot.HeadToHead);
        Assert.Equal(1, snapshot.HeadToHead!.HomeTeamWins);
    }

    [Fact]
    public async Task GetInsightsAsync_AcceptsOver05HalfTimeCategory()
    {
        await using var context = CreateContext();
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var cutoffUtc = new DateTime(2026, 12, 16, 18, 0, 0, DateTimeKind.Utc);

        context.MatchScores.AddRange(
            CreateScore("Germany - Bundesliga", "Bayern Munich", "Augsburg", "3:1", cutoffUtc.AddDays(-7)),
            CreateScore("Germany - Bundesliga", "Augsburg", "Mainz", "2:2", cutoffUtc.AddDays(-14)));
        await context.SaveChangesAsync();

        var service = CreateService(context, cache);
        var insights = await service.GetInsightsAsync(
        [
            new AiChatFootballInsightRequest
            {
                ActionKey = "match-ht-1",
                HomeTeam = "Bayern Munich",
                AwayTeam = "Augsburg",
                League = "Germany - Bundesliga",
                PredictionCategory = "Over0.5HT",
                PredictedOutcome = "Over 0.5 HT",
                MatchDateTimeUtc = cutoffUtc,
                MatchLocalDate = new DateOnly(2026, 12, 16)
            }
        ]);

        var snapshot = Assert.Single(insights).Value;
        Assert.Equal("InternalHistory", snapshot.InsightSource);
        Assert.Equal(1, snapshot.HomeForm.SampleSize);
        Assert.Equal(2, snapshot.AwayForm.SampleSize);
    }

    private static MatchScore CreateScore(
        string league,
        string homeTeam,
        string awayTeam,
        string score,
        DateTime matchTimeUtc)
    {
        return new MatchScore
        {
            League = league,
            HomeTeam = homeTeam,
            AwayTeam = awayTeam,
            HomeTeamKey = TeamIdentityMatcher.CreateTeamLookupKey(homeTeam, league),
            AwayTeamKey = TeamIdentityMatcher.CreateTeamLookupKey(awayTeam, league),
            Score = score,
            MatchTime = matchTimeUtc,
            IsLive = false
        };
    }

    private static AiChatFootballInsightService CreateService(ApplicationDbContext context, IDistributedCache cache)
    {
        var config = new ConfigurationBuilder().Build();
        return new AiChatFootballInsightService(
            context,
            cache,
            config,
            new StubHttpClientFactory(),
            NullLogger<AiChatFootballInsightService>.Instance);
    }

    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new ApplicationDbContext(options);
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
