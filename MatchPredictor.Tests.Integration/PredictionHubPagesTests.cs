using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Repositories;
using MatchPredictor.Infrastructure.Utils;
using MatchPredictor.Web.Pages.Predictions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class PredictionHubPagesTests
{
    [Fact]
    public async Task MatchResult_LoadsStraightWinAndDraw_AndFiltersByOutcome()
    {
        var queries = new StubPredictionQueries
        {
            StraightWin =
            [
                CreatePrediction(1, "StraightWin", "Home Win", 0.78m, 2),
                CreatePrediction(2, "StraightWin", "Away Win", 0.72m, 4)
            ],
            Draw =
            [
                CreatePrediction(3, "Draw", "Draw", 0.42m, 1)
            ]
        };

        var page = ConfigurePage(new MatchResult(queries));
        await page.OnGet();

        Assert.Equal(3, page.TotalMatchCount);
        Assert.Equal(3, page.VisibleMatchCount);
        Assert.Equal(1, page.CountByOutcome("home"));
        Assert.Equal(1, page.CountByOutcome("away"));
        Assert.Equal(1, page.CountByOutcome("draw"));
        // Kickoff ascending ensures Draw (earliest kickoff) is not buried below higher-confidence Straight Win.
        Assert.Equal("Draw", page.FilteredMatches[0].PredictionCategory);

        page.OutcomeFilter = "home";
        await page.OnGet();
        Assert.Equal("Home Win", Assert.Single(page.FilteredMatches).PredictedOutcome);

        page.OutcomeFilter = "away";
        await page.OnGet();
        Assert.Equal("Away Win", Assert.Single(page.FilteredMatches).PredictedOutcome);

        page.OutcomeFilter = "draw";
        await page.OnGet();
        Assert.Equal("Draw", Assert.Single(page.FilteredMatches).PredictionCategory);
    }

    [Fact]
    public async Task Goals_LoadsAllFourGoalMarkets_AndFiltersByOutcome()
    {
        var queries = new StubPredictionQueries
        {
            Over25 = [CreatePrediction(10, "Over2.5Goals", "Over 2.5", 0.68m, 3)],
            Under25 = [CreatePrediction(11, "Under2.5Goals", "Under 2.5", 0.66m, 2)],
            Over15 = [CreatePrediction(12, "Over1.5Goals", "Over 1.5", 0.85m, 4)],
            Over05Ht = [CreatePrediction(13, "Over0.5HT", "Over 0.5 HT", 0.76m, 1)]
        };

        var page = ConfigurePage(new Goals(queries));
        await page.OnGet();

        Assert.Equal(4, page.TotalMatchCount);
        Assert.Equal(1, page.CountByOutcome("over25"));
        Assert.Equal(1, page.CountByOutcome("under25"));
        Assert.Equal(1, page.CountByOutcome("over15"));
        Assert.Equal(1, page.CountByOutcome("over05ht"));

        page.OutcomeFilter = "over25";
        await page.OnGet();
        Assert.Equal("Over2.5Goals", Assert.Single(page.FilteredMatches).PredictionCategory);

        page.OutcomeFilter = "under25";
        await page.OnGet();
        Assert.Equal("Under2.5Goals", Assert.Single(page.FilteredMatches).PredictionCategory);

        page.OutcomeFilter = "over15";
        await page.OnGet();
        Assert.Equal("Over1.5Goals", Assert.Single(page.FilteredMatches).PredictionCategory);

        page.OutcomeFilter = "over05ht";
        await page.OnGet();
        Assert.Equal("Over0.5HT", Assert.Single(page.FilteredMatches).PredictionCategory);
    }

    [Fact]
    public async Task DoubleChance_FiltersBy1XAndX2Outcome()
    {
        var queries = new StubPredictionQueries
        {
            DoubleChance =
            [
                CreatePrediction(20, "DoubleChance", "1X", 0.84m, 2),
                CreatePrediction(21, "DoubleChance", "X2", 0.81m, 3)
            ]
        };

        var page = ConfigurePage(new DoubleChance(queries));
        await page.OnGet();

        Assert.Equal(2, page.TotalMatchCount);
        Assert.Equal(1, page.CountByOutcome("1x"));
        Assert.Equal(1, page.CountByOutcome("x2"));

        page.OutcomeFilter = "1x";
        await page.OnGet();
        Assert.Equal("1X", Assert.Single(page.FilteredMatches).PredictedOutcome);

        page.OutcomeFilter = "x2";
        await page.OnGet();
        Assert.Equal("X2", Assert.Single(page.FilteredMatches).PredictedOutcome);
    }

    [Fact]
    public async Task MatchResultAndGoals_WithRealEfCorePredictionQueries_DoNotTriggerConcurrentDbContextError()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var todayLocal = DateTimeProvider.GetLocalDate();
        var kickoffUtc = DateTime.UtcNow.AddHours(2);
        var runId = Guid.NewGuid();

        context.Predictions.AddRange(
            CreatePublishedDbPrediction(101, todayLocal, kickoffUtc, runId, "StraightWin", "Home Win", 0.76m),
            CreatePublishedDbPrediction(102, todayLocal, kickoffUtc, runId, "Draw", "Draw", 0.41m),
            CreatePublishedDbPrediction(103, todayLocal, kickoffUtc, runId, "Over2.5Goals", "Over 2.5", 0.67m),
            CreatePublishedDbPrediction(104, todayLocal, kickoffUtc, runId, "Under2.5Goals", "Under 2.5", 0.65m),
            CreatePublishedDbPrediction(105, todayLocal, kickoffUtc, runId, "Over1.5Goals", "Over 1.5", 0.84m),
            CreatePublishedDbPrediction(106, todayLocal, kickoffUtc, runId, "Over0.5HT", "Over 0.5 HT", 0.78m));
        await context.SaveChangesAsync();

        var realQueries = new PredictionQueries(context);

        var matchResultPage = ConfigurePage(new MatchResult(realQueries));
        await matchResultPage.OnGet();
        Assert.Equal(2, matchResultPage.TotalMatchCount);

        var goalsPage = ConfigurePage(new Goals(realQueries));
        await goalsPage.OnGet();
        Assert.Equal(4, goalsPage.TotalMatchCount);
    }

    private static Prediction CreatePublishedDbPrediction(
        int id,
        DateOnly localDate,
        DateTime kickoffUtc,
        Guid runId,
        string category,
        string outcome,
        decimal confidence)
    {
        return new Prediction
        {
            Id = id,
            Date = localDate.ToString("dd-MM-yyyy"),
            Time = DateTimeProvider.ConvertUtcToLocal(kickoffUtc).ToString("HH:mm"),
            MatchLocalDate = localDate,
            MatchDateTime = kickoffUtc,
            League = "Premier League",
            HomeTeam = $"EfHome{id}",
            AwayTeam = $"EfAway{id}",
            FixtureKey = $"ef-fx-{id}",
            PredictionCategory = category,
            PredictedOutcome = outcome,
            ConfidenceScore = confidence,
            WasPublished = true,
            IsCurrentRevision = true,
            PredictionRunId = runId,
            CreatedAt = DateTime.UtcNow
        };
    }

    private static TPage ConfigurePage<TPage>(TPage page) where TPage : PageModel
    {
        var metadataProvider = new EmptyModelMetadataProvider();
        page.PageContext = new PageContext
        {
            HttpContext = new DefaultHttpContext(),
            ViewData = new ViewDataDictionary(metadataProvider, new ModelStateDictionary())
        };
        return page;
    }

    private static Prediction CreatePrediction(int id, string category, string outcome, decimal confidence, int kickoffOffsetHours)
    {
        var kickoffUtc = DateTime.UtcNow.AddHours(kickoffOffsetHours);
        return new Prediction
        {
            Id = id,
            HomeTeam = $"Home{id}",
            AwayTeam = $"Away{id}",
            League = "Premier League",
            PredictionCategory = category,
            PredictedOutcome = outcome,
            ConfidenceScore = confidence,
            MatchDateTime = kickoffUtc,
            MatchLocalTime = TimeOnly.FromDateTime(kickoffUtc),
            CreatedAt = DateTime.UtcNow
        };
    }

    private sealed class StubPredictionQueries : IPredictionQueries
    {
        public IReadOnlyList<Prediction> Btts { get; init; } = [];
        public IReadOnlyList<Prediction> Over25 { get; init; } = [];
        public IReadOnlyList<Prediction> Under25 { get; init; } = [];
        public IReadOnlyList<Prediction> StraightWin { get; init; } = [];
        public IReadOnlyList<Prediction> Draw { get; init; } = [];
        public IReadOnlyList<Prediction> Over15 { get; init; } = [];
        public IReadOnlyList<Prediction> DoubleChance { get; init; } = [];
        public IReadOnlyList<Prediction> Over05Ht { get; init; } = [];

        public Task<IReadOnlyList<Prediction>> GetBTTSAsync(DateTime date) => Task.FromResult(Btts);
        public Task<IReadOnlyList<Prediction>> GetOver25Async(DateTime date) => Task.FromResult(Over25);
        public Task<IReadOnlyList<Prediction>> GetUnder25Async(DateTime date) => Task.FromResult(Under25);
        public Task<IReadOnlyList<Prediction>> GetStraightWinAsync(DateTime date) => Task.FromResult(StraightWin);
        public Task<IReadOnlyList<Prediction>> GetDrawAsync(DateTime date) => Task.FromResult(Draw);
        public Task<IReadOnlyList<Prediction>> GetOver15Async(DateTime date) => Task.FromResult(Over15);
        public Task<IReadOnlyList<Prediction>> GetDoubleChanceAsync(DateTime date) => Task.FromResult(DoubleChance);
        public Task<IReadOnlyList<Prediction>> GetOver05HalfTimeAsync(DateTime date) => Task.FromResult(Over05Ht);
        public Task<IReadOnlyList<Prediction>> GetRecentSettledPublishedAsync(int days = 30) => Task.FromResult<IReadOnlyList<Prediction>>([]);
    }
}
