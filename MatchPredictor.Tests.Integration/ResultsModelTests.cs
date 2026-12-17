using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Web.Pages;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class ResultsModelTests
{
    private sealed class FakePredictionQueries(IReadOnlyList<Prediction> predictions) : IPredictionQueries
    {
        public Task<IReadOnlyList<Prediction>> GetBTTSAsync(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetOver25Async(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetUnder25Async(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetStraightWinAsync(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetDrawAsync(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetRecentSettledPublishedAsync(int days = 30) => Task.FromResult(predictions);
    }

    [Fact]
    public async Task OnGetAsync_GroupsMultiMarketPredictionsForSameFixture_IntoSingleSettledFixtureGroup()
    {
        var matchDate = new DateOnly(2026, 10, 9);
        var predictions = new List<Prediction>
        {
            new()
            {
                Id = 1,
                HomeTeam = "FC Osaka",
                AwayTeam = "Zweigen Kanazawa",
                League = "Japan - J3 League",
                MatchLocalDate = matchDate,
                MatchLocalTime = new TimeOnly(11, 0),
                Time = "11:00",
                PredictionCategory = "BothTeamsScore",
                PredictedOutcome = "BTTS",
                ActualScore = "1:1",
                FixtureKey = "fixture-osaka-kanazawa",
                WasPublished = true,
                IsCurrentRevision = true
            },
            new()
            {
                Id = 2,
                HomeTeam = "FC Osaka",
                AwayTeam = "Zweigen Kanazawa",
                League = "Japan - J3 League",
                MatchLocalDate = matchDate,
                MatchLocalTime = new TimeOnly(11, 0),
                Time = "11:00",
                PredictionCategory = "Draw",
                PredictedOutcome = "Draw",
                ActualScore = "1:1",
                FixtureKey = "fixture-osaka-kanazawa",
                WasPublished = true,
                IsCurrentRevision = true
            },
            new()
            {
                Id = 3,
                HomeTeam = "FC Osaka",
                AwayTeam = "Zweigen Kanazawa",
                League = "Japan - J3 League",
                MatchLocalDate = matchDate,
                MatchLocalTime = new TimeOnly(11, 0),
                Time = "11:00",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                ActualScore = "1:1",
                FixtureKey = "fixture-osaka-kanazawa",
                WasPublished = true,
                IsCurrentRevision = true
            },
            new()
            {
                Id = 4,
                HomeTeam = "Arsenal",
                AwayTeam = "Chelsea",
                League = "England - Premier League",
                MatchLocalDate = matchDate,
                MatchLocalTime = new TimeOnly(15, 0),
                Time = "15:00",
                PredictionCategory = "StraightWin",
                PredictedOutcome = "Home Win",
                ActualScore = "2:1",
                FixtureKey = "fixture-arsenal-chelsea",
                WasPublished = true,
                IsCurrentRevision = true
            }
        };

        var fakeQueries = new FakePredictionQueries(predictions);
        var model = new ResultsModel(fakeQueries);
        await model.OnGetAsync();

        Assert.Equal(4, model.TotalCount);
        Assert.Single(model.DayGroups);

        var day = model.DayGroups[0];
        Assert.Equal(4, day.TotalCount);
        Assert.Equal(2, day.Fixtures.Count); // Exactly 2 unique fixtures, no duplicated match rows!

        var osakaFixture = day.Fixtures.FirstOrDefault(f => f.HomeTeam == "FC Osaka");
        Assert.NotNull(osakaFixture);
        Assert.Equal("1:1", osakaFixture.ActualScore);
        Assert.Equal(3, osakaFixture.Picks.Count);
        Assert.Contains(osakaFixture.Picks, p => p.MarketLabel == "BTTS" && p.IsWin);
        Assert.Contains(osakaFixture.Picks, p => p.MarketLabel == "Draw" && p.IsWin);
        Assert.Contains(osakaFixture.Picks, p => p.MarketLabel == "Over 2.5" && !p.IsWin);

        var arsenalFixture = day.Fixtures.FirstOrDefault(f => f.HomeTeam == "Arsenal");
        Assert.NotNull(arsenalFixture);
        Assert.Single(arsenalFixture.Picks);
        Assert.Equal("Straight Win", arsenalFixture.Picks[0].MarketLabel);
        Assert.True(arsenalFixture.Picks[0].IsWin);
    }

    [Fact]
    public async Task OnGetAsync_GradesAndDisplaysOver05HalfTimePicks_WithHalfTimeScoreAndMarketSummary()
    {
        var matchDate = new DateOnly(2026, 12, 16);
        var predictions = new List<Prediction>
        {
            new()
            {
                Id = 10,
                HomeTeam = "Bayern Munich",
                AwayTeam = "Augsburg",
                League = "Germany - Bundesliga",
                MatchLocalDate = matchDate,
                MatchLocalTime = new TimeOnly(15, 30),
                Time = "15:30",
                PredictionCategory = "Over0.5HT",
                PredictedOutcome = "Over 0.5 HT",
                ActualScore = "3:1",
                HalfTimeScore = "1:0",
                ActualOutcome = "Over 0.5 HT",
                FixtureKey = "fixture-bayern-augsburg",
                WasPublished = true,
                IsCurrentRevision = true
            },
            new()
            {
                Id = 11,
                HomeTeam = "Inter Milan",
                AwayTeam = "Como",
                League = "Italy - Serie A",
                MatchLocalDate = matchDate,
                MatchLocalTime = new TimeOnly(18, 0),
                Time = "18:00",
                PredictionCategory = "Over0.5HT",
                PredictedOutcome = "Over 0.5 HT",
                ActualScore = "2:0",
                HalfTimeScore = "0:0",
                ActualOutcome = "Under 0.5 HT",
                FixtureKey = "fixture-inter-como",
                WasPublished = true,
                IsCurrentRevision = true
            }
        };

        var model = new ResultsModel(new FakePredictionQueries(predictions));
        await model.OnGetAsync();

        Assert.Equal(2, model.TotalCount);
        Assert.Equal(1, model.WinCount);
        Assert.Equal(1, model.LossCount);

        var summary = Assert.Single(model.MarketSummaries, m => m.MarketLabel == "Over 0.5 HT");
        Assert.Equal(2, summary.Total);
        Assert.Equal(1, summary.Wins);
        Assert.Equal(1, summary.Losses);

        var day = Assert.Single(model.DayGroups);
        Assert.Equal(2, day.Fixtures.Count);

        var bayern = Assert.Single(day.Fixtures, f => f.HomeTeam == "Bayern Munich");
        Assert.Equal("1:0", bayern.HalfTimeScore);
        Assert.True(Assert.Single(bayern.Picks).IsWin);
        Assert.Equal("Over 0.5 HT", bayern.Picks[0].MarketLabel);

        var inter = Assert.Single(day.Fixtures, f => f.HomeTeam == "Inter Milan");
        Assert.Equal("0:0", inter.HalfTimeScore);
        Assert.False(Assert.Single(inter.Picks).IsWin);
    }
}
