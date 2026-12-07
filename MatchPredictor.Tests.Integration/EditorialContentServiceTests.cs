using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Infrastructure.Services.Llm;
using MatchPredictor.Infrastructure.Utils;
using MatchPredictor.Web.Pages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class EditorialContentServiceTests
{
    private sealed class StubChatCompletionsClient : IChatCompletionsClient
    {
        private readonly Func<ChatCompletionsRequest, ChatCompletionsResult>? _handler;

        public StubChatCompletionsClient(bool isConfigured = false, Func<ChatCompletionsRequest, ChatCompletionsResult>? handler = null)
        {
            IsConfigured = isConfigured;
            _handler = handler;
        }

        public bool IsConfigured { get; }
        public string Provider => "stub";
        public string Model => "stub-model";

        public Task<ChatCompletionsResult> CompleteAsync(ChatCompletionsRequest request, CancellationToken ct = default)
        {
            if (_handler is null)
            {
                return Task.FromResult(new ChatCompletionsResult { Success = false, ErrorBody = "Disabled" });
            }

            return Task.FromResult(_handler(request));
        }

        public async IAsyncEnumerable<string> StreamAsync(ChatCompletionsRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private static ApplicationDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"editorial-tests-{Guid.NewGuid():N}")
            .Options;
        return new ApplicationDbContext(options);
    }

    [Fact]
    public async Task GenerateWeeklyModelRecapAsync_GroundsInSettledForecastsAndIsIdempotent()
    {
        await using var db = CreateDbContext();
        var yesterday = DateOnly.FromDateTime(DateTimeProvider.ConvertUtcToLocal(DateTime.UtcNow)).AddDays(-1);

        for (var i = 0; i < 12; i++)
        {
            db.ForecastObservations.Add(new ForecastObservation
            {
                MatchLocalDate = yesterday.AddDays(-(i % 5)),
                FixtureKey = $"fix-{i}",
                League = i % 2 == 0 ? "Premier League" : "Bundesliga",
                HomeTeam = $"Home {i}",
                AwayTeam = $"Away {i}",
                Market = i % 3 == 0 ? PredictionMarket.BothTeamsScore : PredictionMarket.Over25Goals,
                PredictedOutcome = "Yes",
                RawProbability = 0.68,
                CorrectedProbability = 0.68,
                CalibratedProbability = 0.68,
                OutcomeOccurred = i % 4 != 0,
                IsPublished = true,
                IsSettled = true,
                IsCurrentRevision = true
            });
        }

        await db.SaveChangesAsync();

        var service = new EditorialContentService(
            db,
            new StubChatCompletionsClient(isConfigured: false),
            NullLogger<EditorialContentService>.Instance);

        var first = await service.GenerateWeeklyModelRecapAsync();
        Assert.NotNull(first);
        Assert.True(first.IsPublished);
        Assert.Equal("WeeklyRecap", first.ArticleKind);
        Assert.Equal("Weekly Data Journal", first.Category);
        Assert.Equal("Nelson Okafor", first.AuthorName);
        Assert.Contains("Premier League", first.ContentHtml);
        Assert.Contains("Bundesliga", first.ContentHtml);
        Assert.Contains("<table class=\"mp-editorial-table\">", first.ContentHtml);
        Assert.True(first.WordCount >= 400);
        Assert.False(EditorialContentService.ContainsBannedGamblingPhrases(first.ContentHtml, out _));

        // Second invocation within same ISO week must be idempotent.
        var second = await service.GenerateWeeklyModelRecapAsync();
        Assert.NotNull(second);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, await db.EditorialArticles.CountAsync());
    }

    [Fact]
    public async Task GenerateWeeklyModelRecapAsync_FallsBackToDeterministicWhenLlmViolatesPolicy()
    {
        await using var db = CreateDbContext();
        var yesterday = DateOnly.FromDateTime(DateTimeProvider.ConvertUtcToLocal(DateTime.UtcNow)).AddDays(-1);

        for (var i = 0; i < 5; i++)
        {
            db.ForecastObservations.Add(new ForecastObservation
            {
                MatchLocalDate = yesterday,
                FixtureKey = $"policy-{i}",
                League = "Serie A",
                HomeTeam = $"Team A{i}",
                AwayTeam = $"Team B{i}",
                Market = PredictionMarket.Over15Goals,
                PredictedOutcome = "Over 1.5",
                CalibratedProbability = 0.78,
                OutcomeOccurred = true,
                IsPublished = true,
                IsSettled = true,
                IsCurrentRevision = true
            });
        }

        await db.SaveChangesAsync();

        var maliciousLlm = new StubChatCompletionsClient(
            isConfigured: true,
            handler: _ => new ChatCompletionsResult
            {
                Success = true,
                Content = "<h2>1. Hype</h2><p>This is a guaranteed win and sure banker for free money!</p>" +
                          "<h2>2. More</h2><p>" + string.Join(' ', Enumerable.Repeat("analysis", 550)) + "</p>" +
                          "<h2>3. End</h2><p>Done.</p>"
            });

        var service = new EditorialContentService(db, maliciousLlm, NullLogger<EditorialContentService>.Instance);
        var article = await service.GenerateWeeklyModelRecapAsync();

        Assert.NotNull(article);
        Assert.False(EditorialContentService.ContainsBannedGamblingPhrases(article.ContentHtml, out _));
        Assert.Contains("Executive Summary of the Seven-Day Settled Ledger", article.ContentHtml);
    }

    [Fact]
    public async Task GenerateWeekendStatisticalBriefingAsync_BuildsSlateTableAndPublishesCleanly()
    {
        await using var db = CreateDbContext();
        var today = DateOnly.FromDateTime(DateTimeProvider.ConvertUtcToLocal(DateTime.UtcNow));

        db.Predictions.AddRange(
            new Prediction
            {
                Date = today.ToString("dd-MM-yyyy"),
                Time = "15:00",
                MatchLocalDate = today,
                FixtureKey = "arsenal-chelsea",
                League = "Premier League",
                HomeTeam = "Arsenal",
                AwayTeam = "Chelsea",
                PredictionCategory = "BothTeamsScore",
                PredictedOutcome = "Yes",
                ConfidenceScore = 0.72m,
                WasPublished = true,
                IsCurrentRevision = true
            },
            new Prediction
            {
                Date = today.AddDays(1).ToString("dd-MM-yyyy"),
                Time = "17:30",
                MatchLocalDate = today.AddDays(1),
                FixtureKey = "bayern-leipzig",
                League = "Bundesliga",
                HomeTeam = "Bayern Munich",
                AwayTeam = "RB Leipzig",
                PredictionCategory = "Over25Goals",
                PredictedOutcome = "Over 2.5",
                ConfidenceScore = 0.79m,
                WasPublished = true,
                IsCurrentRevision = true
            });

        await db.SaveChangesAsync();

        var service = new EditorialContentService(
            db,
            new StubChatCompletionsClient(isConfigured: false),
            NullLogger<EditorialContentService>.Instance);

        var briefing = await service.GenerateWeekendStatisticalBriefingAsync();

        Assert.NotNull(briefing);
        Assert.True(briefing.IsPublished);
        Assert.Equal("WeekendBriefing", briefing.ArticleKind);
        Assert.Contains("Arsenal vs Chelsea", briefing.ContentHtml);
        Assert.Contains("Bayern Munich vs RB Leipzig", briefing.ContentHtml);

        var fetched = await service.GetPublishedBySlugAsync(briefing.Slug);
        Assert.NotNull(fetched);
        Assert.Equal(briefing.Title, fetched.Title);
    }

    [Fact]
    public void ContactModel_OnPost_HoneypotDropsBotSilentlyAndValidInputSucceeds()
    {
        var model = new ContactModel(NullLogger<ContactModel>.Instance)
        {
            Input = new ContactInquiryInput
            {
                Name = "Alex Mensah",
                Email = "alex@example.com",
                Topic = "Score or Settlement Correction",
                Message = "Please check the half-time settlement score for yesterday's Bundesliga match.",
                Website = string.Empty
            }
        };

        model.OnPost();

        Assert.True(model.SubmittedSuccessfully);
        Assert.Contains("Alex Mensah", model.StatusMessage);

        var botModel = new ContactModel(NullLogger<ContactModel>.Instance)
        {
            Input = new ContactInquiryInput
            {
                Name = "Spam",
                Email = "invalid",
                Message = "short",
                Website = "https://spam.example"
            }
        };

        botModel.OnPost();
        Assert.True(botModel.SubmittedSuccessfully);
    }
}
