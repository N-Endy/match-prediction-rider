using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Web.Services;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class GuideContentServiceTests
{
    private readonly GuideContentService _service = new();

    [Fact]
    public void GetAllGuides_ReturnsAllFifteenSubstantiveResearchArticles()
    {
        var guides = _service.GetAllGuides();

        Assert.NotNull(guides);
        Assert.Equal(15, guides.Count);

        var distinctSlugs = guides.Select(g => g.Slug).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Assert.Equal(15, distinctSlugs);

        Assert.All(guides, g =>
        {
            Assert.False(string.IsNullOrWhiteSpace(g.Slug));
            Assert.False(string.IsNullOrWhiteSpace(g.Title));
            Assert.False(string.IsNullOrWhiteSpace(g.Summary));
            Assert.False(string.IsNullOrWhiteSpace(g.Category));
            Assert.False(string.IsNullOrWhiteSpace(g.ContentHtml));
            Assert.Equal("Nelson Okafor", g.AuthorName);
            Assert.True(DateOnly.TryParse(g.PublishedIsoDate, out _), $"Invalid PublishedIsoDate on {g.Slug}: {g.PublishedIsoDate}");
            Assert.Contains("<h2", g.ContentHtml);
            Assert.False(
                EditorialContentService.ContainsBannedGamblingPhrases(g.ContentHtml, out var banned),
                $"Guide {g.Slug} contains disallowed gambling phrase: {banned}");
            var words = EditorialContentService.CountWords(g.ContentHtml);
            Assert.True(words >= 380, $"Guide {g.Slug} should be substantive (actual words: {words})");
        });
    }

    [Theory]
    [InlineData("the-math-of-football-predictions-poisson-and-dixon-coles")]
    [InlineData("understanding-market-odds-margin-removal-and-shins-method")]
    [InlineData("probability-calibration-and-brier-score-explained")]
    [InlineData("both-teams-to-score-btts-statistical-modeling")]
    [InlineData("managing-variance-in-sports-analytics")]
    [InlineData("over-1-5-vs-over-2-5-goals-poisson-tail-probabilities")]
    [InlineData("first-half-scoring-dynamics-modeling-over-0-5-half-time")]
    [InlineData("double-chance-1x-x2-simplex-probability-math")]
    [InlineData("closing-line-value-clv-benchmarking-forecast-skill")]
    [InlineData("expected-goals-xg-vs-actual-goals-regression-to-the-mean")]
    [InlineData("cold-pockets-error-attribution-and-model-recalibration")]
    [InlineData("premier-league-vs-bundesliga-goal-tempo-and-variance-profile")]
    [InlineData("serie-a-and-la-liga-tactical-compactness-and-under-2-5-dynamics")]
    [InlineData("home-advantage-decay-travel-load-and-fixture-congestion")]
    [InlineData("ensemble-blending-combining-dixon-coles-market-odds-and-gradient-boosting")]
    public void GetGuideBySlug_ReturnsSpecificGuideWithSubstantiveContent(string slug)
    {
        var guide = _service.GetGuideBySlug(slug);

        Assert.NotNull(guide);
        Assert.Equal(slug, guide.Slug);
        Assert.True(guide.ContentHtml.Length > 1500, $"Guide {slug} should contain deep educational text");
    }

    [Fact]
    public void GetGuideBySlug_CaseInsensitiveMatch()
    {
        var guide = _service.GetGuideBySlug("THE-MATH-OF-FOOTBALL-PREDICTIONS-POISSON-AND-DIXON-COLES");

        Assert.NotNull(guide);
        Assert.Equal("the-math-of-football-predictions-poisson-and-dixon-coles", guide.Slug);
    }

    [Fact]
    public void GetGuideBySlug_ReturnsNullForUnknownSlug()
    {
        var guide = _service.GetGuideBySlug("unknown-non-existent-guide");

        Assert.Null(guide);
    }

    [Fact]
    public void GuideArticle_FromEditorial_MapsPublishedDateAndJournalFlag()
    {
        var dbArticle = new EditorialArticle
        {
            Slug = "weekly-model-review-2026-w50",
            Title = "Weekly Model Ledger Review",
            Category = "Weekly Data Journal",
            Summary = "Auditing settled forecasts.",
            AuthorName = "Nelson Okafor",
            ReadingTime = "5 min read",
            ContentHtml = "<h2>Summary</h2><p>Body</p>",
            PublishedAtUtc = new DateTime(2026, 12, 7, 6, 0, 0, DateTimeKind.Utc)
        };

        var mapped = GuideArticle.FromEditorial(dbArticle);

        Assert.True(mapped.IsDataJournal);
        Assert.Equal("2026-12-07", mapped.PublishedIsoDate);
        Assert.Equal("07 Dec 2026", mapped.PublishedDate);
        Assert.Equal("Nelson Okafor", mapped.AuthorName);
    }
}
