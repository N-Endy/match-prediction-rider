using MatchPredictor.Infrastructure.Services;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class EditorialContentAndSeoTests
{
    [Fact]
    public void SanitizeArticleHtml_StripsMarkdownFencesScriptsAndInlineHandlers()
    {
        var raw = """
            ```html
            <h2>1. Summary</h2>
            <p onclick="alert('xss')" onmouseover='steal()'>Valid paragraph.</p>
            <script>window.location='https://evil.test';</script>
            <iframe src="https://evil.test"></iframe>
            <a href="javascript:alert(1)">Link</a>
            ```
            """;

        var sanitized = EditorialContentService.SanitizeArticleHtml(raw);

        Assert.DoesNotContain("```", sanitized);
        Assert.DoesNotContain("<script", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<iframe", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onclick", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onmouseover", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<h2>1. Summary</h2>", sanitized);
        Assert.Contains("Valid paragraph.", sanitized);
    }

    [Theory]
    [InlineData("This match is a guaranteed win for home fans.", true, "guaranteed win")]
    [InlineData("Our sure banker of the weekend cannot lose.", true, "sure banker")]
    [InlineData("Stake now for free money on Saturday.", true, "free money")]
    [InlineData("Calibrated probabilities reflect historical Poisson variance and Brier calibration.", false, null)]
    public void ContainsBannedGamblingPhrases_DetectsPolicyViolations(
        string html,
        bool expectedBanned,
        string? expectedPhrase)
    {
        var result = EditorialContentService.ContainsBannedGamblingPhrases(html, out var matched);

        Assert.Equal(expectedBanned, result);
        if (expectedBanned)
        {
            Assert.NotNull(matched);
            Assert.Equal(expectedPhrase, matched, ignoreCase: true);
        }
        else
        {
            Assert.Null(matched);
        }
    }

    [Fact]
    public void ValidateEditorialHtml_RejectsShortThinArticles()
    {
        var thin = "<h2>1. Intro</h2><p>Too short.</p><h2>2. Data</h2><p>Still short.</p><h2>3. End</h2><p>Done.</p>";

        var isValid = EditorialContentService.ValidateEditorialHtml(
            thin,
            out _,
            out var wordCount,
            out var reason);

        Assert.False(isValid);
        Assert.True(wordCount < EditorialContentService.MinRequiredWords);
        Assert.Contains("below minimum", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateEditorialHtml_RejectsInsufficientHeadings()
    {
        var words = string.Join(' ', Enumerable.Repeat("calibrated", 600));
        var html = $"<h2>1. Only One Heading</h2><p>{words}</p>";

        var isValid = EditorialContentService.ValidateEditorialHtml(
            html,
            out _,
            out var wordCount,
            out var reason);

        Assert.False(isValid);
        Assert.True(wordCount >= EditorialContentService.MinRequiredWords);
        Assert.Contains("Heading count", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateEditorialHtml_AcceptsStructuredSubstantiveCleanHtml()
    {
        var block = string.Join(' ', Enumerable.Repeat("probability calibration poisson variance brier", 45));
        var html = $"""
            <h2>1. Weekly Ledger Summary</h2>
            <p>{block}</p>
            <h2>2. Market Calibration Breakdown</h2>
            <p>{block}</p>
            <h2>3. League Variance Audit</h2>
            <p>{block}</p>
            """;

        var isValid = EditorialContentService.ValidateEditorialHtml(
            html,
            out var sanitized,
            out var wordCount,
            out var reason);

        Assert.True(isValid, reason);
        Assert.Null(reason);
        Assert.True(wordCount >= EditorialContentService.MinRequiredWords);
        Assert.Contains("<h2>1. Weekly Ledger Summary</h2>", sanitized);
    }

    [Fact]
    public void FormatIsoWeekSlug_ProducesDeterministicIsoWeekIdentifier()
    {
        var monday = new DateTime(2026, 12, 7, 6, 0, 0, DateTimeKind.Utc);
        var slug = EditorialContentService.FormatIsoWeekSlug("weekly-model-review", monday);

        Assert.Equal("weekly-model-review-2026-w50", slug);
    }
}
