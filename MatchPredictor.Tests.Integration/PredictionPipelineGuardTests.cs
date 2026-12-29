using System.Net;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using MatchPredictor.Application.Helpers;
using MatchPredictor.Application.Services;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Infrastructure.Services.Llm;
using MatchPredictor.Infrastructure.Statistics;
using MatchPredictor.Web.Api;
using MatchPredictor.Web.Configuration;
using MatchPredictor.Web.Filters;
using MatchPredictor.Web.Middleware;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Integration;

/// <summary>
/// Cross-layer wiring and regression guard tests ensuring critical contracts across
/// Hangfire filters, OpsJobsController parity, 8-market prediction/settlement wiring,
/// security fail-closed gates, LLM settings sanitization, and public routes stay intact.
/// </summary>
public class PredictionPipelineGuardTests
{
    [Fact]
    public void DependencyInjectionFilterProvider_PreservesBuiltInFilters_AndSurfacesConcreteInterfaceAttributes()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<LogFailureAttribute>();
        using var provider = services.BuildServiceProvider();

        var interfaceMap = new Dictionary<Type, Type>
        {
            [typeof(IAnalyzerService)] = typeof(AnalyzerService),
            [typeof(IBetslipGenerationService)] = typeof(BetslipGenerationService)
        };

        var filterProvider = new DependencyInjectionFilterProvider(provider, interfaceMap);
        var analyzerJob = Job.FromExpression<IAnalyzerService>(s => s.ExtractDataAndSyncDatabaseAsync(0, null));
        var betslipJob = Job.FromExpression<IBetslipGenerationService>(s => s.GenerateDailyBetslipsAsync(null));

        var analyzerFilters = filterProvider.GetFilters(analyzerJob).Select(f => f.Instance.GetType()).ToList();
        var betslipFilters = filterProvider.GetFilters(betslipJob).Select(f => f.Instance.GetType()).ToList();

        Assert.Contains(typeof(LogFailureAttribute), analyzerFilters);
        Assert.Contains(typeof(DisableConcurrentExecutionAttribute), analyzerFilters);
        Assert.Contains(typeof(AutomaticRetryAttribute), analyzerFilters);

        Assert.Contains(typeof(LogFailureAttribute), betslipFilters);
        Assert.Contains(typeof(DisableConcurrentExecutionAttribute), betslipFilters);
        Assert.Contains(typeof(AutomaticRetryAttribute), betslipFilters);
    }

    [Theory]
    [InlineData("prediction-prewarm")]
    [InlineData("prediction-generation")]
    [InlineData("prediction-generation-post-analysis")]
    [InlineData("prediction-generation-refresh")]
    [InlineData("score-update")]
    [InlineData("score-backfill")]
    [InlineData("closing-line-snapshot")]
    [InlineData("daily-analysis")]
    [InlineData("cleanup-old-predictions")]
    [InlineData("betslip-generation")]
    [InlineData("betslip-generation-morning")]
    [InlineData("betslip-generation-midday")]
    [InlineData("sportybet-warmup")]
    [InlineData("team-alias-seed")]
    [InlineData("team-match-stats-sync")]
    [InlineData("statistical-coverage-diagnostics")]
    [InlineData("lineup-refresh")]
    [InlineData("interim-odds-snapshot")]
    [InlineData("feature-drift-check")]
    [InlineData("error-attribution")]
    [InlineData("historical-backtest")]
    [InlineData("challenger-training")]
    [InlineData("shadow-evaluation-settle")]
    [InlineData("bookmaker-shrinkage")]
    [InlineData("editorial-weekly-recap")]
    [InlineData("editorial-weekend-briefing")]
    [InlineData("startup-catchup")]
    public void OpsJobsController_AcceptsEveryRecurringAndOperationalJob(string jobName)
    {
        var backgroundJobs = new RecordingBackgroundJobClient();
        var startupState = new OperationalStartupState();
        var controller = new OpsJobsController(backgroundJobs, startupState);

        var result = controller.Trigger(jobName);

        Assert.IsType<AcceptedResult>(result);
        Assert.NotEmpty(backgroundJobs.EnqueuedJobs);
    }

    [Fact]
    public void MarketQuoteResolver_ResolvesOver05HalfTimeQuoteFromSourceFixture()
    {
        var prediction = new Prediction
        {
            League = "England - Premier League",
            HomeTeam = "Arsenal",
            AwayTeam = "Chelsea",
            PredictionCategory = "Over0.5HT",
            PredictedOutcome = "Over 0.5 HT",
            ConfidenceScore = 0.78m
        };

        var sourceFixture = new SourceMarketFixture
        {
            HomeTeam = "Arsenal",
            AwayTeam = "Chelsea",
            League = "England - Premier League",
            Over05HtOdds = 1.36,
            Under05HtOdds = 3.10
        };

        var resolved = MarketQuoteResolver.TryResolveStakeableQuote(
            prediction,
            sourceFixture,
            storedMatch: null,
            out var quote);

        Assert.True(resolved);
        Assert.Equal(1.36, quote.DecimalOdds, precision: 2);
        Assert.InRange(quote.MarketProbability, 0.65, 0.80);
    }

    [Fact]
    public void BetslipSelectionHitMapper_KeepsUnsettledOver05HtPending_AndNeverMarksLiveNoBttsWon()
    {
        var utcNow = new DateTime(2026, 12, 15, 16, 0, 0, DateTimeKind.Utc);

        var unsettledOver05Ht = new Prediction
        {
            PredictionCategory = "Over0.5HT",
            PredictedOutcome = "Over 0.5 HT",
            ActualScore = "2:1",
            HalfTimeScore = null,
            ActualOutcome = null,
            IsLive = false,
            MatchDateTime = utcNow.AddHours(-3)
        };

        var liveNoBtts = new Prediction
        {
            PredictionCategory = "BothTeamsScore",
            PredictedOutcome = "No BTTS",
            ActualScore = "0:0",
            ActualOutcome = null,
            IsLive = true,
            MatchDateTime = utcNow.AddMinutes(-15)
        };

        Assert.Equal(BetslipSelectionHitStatus.Pending, BetslipSelectionHitMapper.Map(unsettledOver05Ht, utcNow));
        Assert.False(PredictionScoreClassHelper.IsLivePredictionCorrect(liveNoBtts));
        Assert.Equal(BetslipSelectionHitStatus.Live, BetslipSelectionHitMapper.Map(liveNoBtts, utcNow));
    }

    [Fact]
    public void SignalBreakdownParser_InvertsSignalsForNoBttsOutcome()
    {
        const string json = """
            {
              "calculatorSignal": { "btts": 0.30 },
              "bookmakerSignal": { "btts": 0.35 },
              "statisticalSignal": { "btts": 0.32 },
              "mlSignal": 0.28,
              "modelOutputs": { "btts": 0.31 }
            }
            """;

        var breakdown = SignalBreakdownParser.TryParse(json, "BothTeamsScore", "No BTTS", modelProbability: 0.69);

        Assert.NotNull(breakdown);
        Assert.Equal(70.0, breakdown!.ModelSignals.Feed!.Value, precision: 1);
        Assert.Equal(65.0, breakdown.ModelSignals.Bookmaker!.Value, precision: 1);
        Assert.Equal(68.0, breakdown.ModelSignals.Statistical!.Value, precision: 1);
        Assert.Equal(72.0, breakdown.ModelSignals.MachineLearning!.Value, precision: 1);
        Assert.Equal(69.0, breakdown.ModelSignals.Ensemble!.Value, precision: 1);
    }

    [Fact]
    public void AiLlmSettingsResolver_SanitizesCrossProviderModelContamination()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AiLlm:Provider"] = "openai",
                ["AiLlm:ApiKey"] = "(set via environment variable)",
                ["AiLlm:Model"] = "gpt-6.1-sol",
                ["AiLlm:Fallback:Provider"] = "openai",
                ["AiLlm:Fallback:Model"] = "gpt-6-luna",
                ["GEMINI_API_KEY"] = "AIzaSyTestKeyForAudit1234567890"
            })
            .Build();

        var resolver = new AiLlmSettingsResolver(config);
        var resolved = resolver.Resolve();

        Assert.NotNull(resolved.Fallback);
        Assert.Equal(AiLlmSettingsResolver.GeminiProvider, resolved.Fallback!.Provider);
        Assert.DoesNotContain("gpt-", resolved.Fallback.Model, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("gemini-", resolved.Fallback.Model, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AdminUsageBasicAuthMiddleware_RejectsPlaceholderCredentialsWith503_AndAllowsTicketOnScoreLinkApi()
    {
        var placeholderConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Hangfire:Username"] = "(set via environment variable)",
                ["Hangfire:Password"] = "(set via environment variable)"
            })
            .Build();

        var placeholderMiddleware = new AdminUsageBasicAuthMiddleware(
            _ => Task.CompletedTask,
            placeholderConfig,
            new StubAdminUiTicketService(),
            NullLogger<AdminUsageBasicAuthMiddleware>.Instance);

        var placeholderContext = new DefaultHttpContext();
        placeholderContext.Request.Path = "/analytics";
        await placeholderMiddleware.InvokeAsync(placeholderContext);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, placeholderContext.Response.StatusCode);

        var validConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Hangfire:Username"] = "ops-admin",
                ["Hangfire:Password"] = "real-secret"
            })
            .Build();

        var nextCalled = false;
        var ticketMiddleware = new AdminUsageBasicAuthMiddleware(
            _ => { nextCalled = true; return Task.CompletedTask; },
            validConfig,
            new StubAdminUiTicketService { Authenticated = true },
            NullLogger<AdminUsageBasicAuthMiddleware>.Instance);

        var apiContext = new DefaultHttpContext();
        apiContext.Request.Path = "/admin/api/score-link/confirm";
        await ticketMiddleware.InvokeAsync(apiContext);

        Assert.True(nextCalled);
        Assert.True(apiContext.Items[AdminOperatorKeys.HttpContextItem] as bool?);
    }

    [Fact]
    public async Task ManualScoreLinkService_SettlesNoBttsCorrectly_AndRespectsOver05HtRules()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        await using var db = new ApplicationDbContext(options);

        var today = new DateOnly(2026, 12, 15);
        var matchUtc = new DateTime(2026, 12, 15, 14, 0, 0, DateTimeKind.Utc);

        var noBttsPrediction = new Prediction
        {
            Id = 101,
            League = "Premier League",
            HomeTeam = "Arsenal",
            AwayTeam = "Everton",
            Date = today.ToString("yyyy-MM-dd"),
            Time = "15:00",
            MatchLocalDate = today,
            MatchDateTime = matchUtc,
            FixtureKey = "2026-12-15|premier-league|arsenal|everton",
            PredictionCategory = "BothTeamsScore",
            PredictedOutcome = "No BTTS",
            WasPublished = true,
            IsCurrentRevision = true
        };

        var over05HtPrediction = new Prediction
        {
            Id = 102,
            League = "Premier League",
            HomeTeam = "Arsenal",
            AwayTeam = "Everton",
            Date = today.ToString("yyyy-MM-dd"),
            Time = "15:00",
            MatchLocalDate = today,
            MatchDateTime = matchUtc,
            FixtureKey = "2026-12-15|premier-league|arsenal|everton",
            PredictionCategory = "Over0.5HT",
            PredictedOutcome = "Over 0.5 HT",
            WasPublished = true,
            IsCurrentRevision = true
        };

        var noBttsForecast = new ForecastObservation
        {
            League = "Premier League",
            HomeTeam = "Arsenal",
            AwayTeam = "Everton",
            MatchLocalDate = today,
            MatchDateTime = matchUtc,
            FixtureKey = "2026-12-15|premier-league|arsenal|everton",
            Market = PredictionMarket.BothTeamsScore,
            PredictedOutcome = "No BTTS",
            RawProbability = 0.62,
            CalibratedProbability = 0.60,
            IsCurrentRevision = true
        };

        var over05HtForecast = new ForecastObservation
        {
            League = "Premier League",
            HomeTeam = "Arsenal",
            AwayTeam = "Everton",
            MatchLocalDate = today,
            MatchDateTime = matchUtc,
            FixtureKey = "2026-12-15|premier-league|arsenal|everton",
            Market = PredictionMarket.Over05HalfTime,
            PredictedOutcome = "Over 0.5 HT",
            RawProbability = 0.78,
            CalibratedProbability = 0.76,
            IsCurrentRevision = true
        };

        var scrapedWithoutHt = new MatchScore
        {
            Id = 501,
            League = "Premier League",
            HomeTeam = "Arsenal",
            AwayTeam = "Everton",
            Score = "2:0",
            HalfTimeScore = null,
            BTTSLabel = false,
            IsLive = false,
            MatchLocalDate = today,
            MatchTime = matchUtc
        };

        db.Predictions.AddRange(noBttsPrediction, over05HtPrediction);
        db.ForecastObservations.AddRange(noBttsForecast, over05HtForecast);
        db.MatchScores.Add(scrapedWithoutHt);
        await db.SaveChangesAsync();

        var service = new ManualScoreLinkService(
            db,
            new TeamResolutionService(db),
            NullLogger<ManualScoreLinkService>.Instance);

        var result = await service.ConfirmAsync(new ManualScoreConfirmRequest
        {
            PredictionId = 101,
            SourceName = "FlashScore",
            SourceRowId = 501
        });

        Assert.True(result.Success);

        var settledNoBtts = await db.ForecastObservations.SingleAsync(f => f.Market == PredictionMarket.BothTeamsScore);
        Assert.True(settledNoBtts.IsSettled);
        Assert.True(settledNoBtts.OutcomeOccurred);
        Assert.Equal("No BTTS", settledNoBtts.ActualOutcome);

        var unsettledHt = await db.ForecastObservations.SingleAsync(f => f.Market == PredictionMarket.Over05HalfTime);
        Assert.False(unsettledHt.IsSettled);
        Assert.Null(unsettledHt.OutcomeOccurred);
        Assert.Null(unsettledHt.ActualOutcome);
    }

    [Fact]
    public async Task SitemapAndAllEightMarketPages_AreProperlyWired_InTestHost()
    {
        await using var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=matchpredictor_test;Username=test;Password=test",
                        ["RUN_BACKGROUND_JOBS"] = "false",
                        ["ENABLE_USER_TRACKING"] = "false",
                        ["SKIP_STARTUP_INITIALIZATION"] = "true",
                        ["Hangfire:Username"] = "test",
                        ["Hangfire:Password"] = "test"
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IPredictionQueries>();
                    services.AddScoped<IPredictionQueries, EmptyPredictionQueries>();
                    services.RemoveAll<IBetslipQueries>();
                    services.AddScoped<IBetslipQueries, EmptyBetslipQueries>();
                    services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
                });
            });

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

        var sitemap = await client.GetStringAsync("/sitemap.xml");
        Assert.Contains("https://matchpredictor.dev/predictions/btts", sitemap);
        Assert.Contains("https://matchpredictor.dev/predictions/straightwin", sitemap);
        Assert.Contains("https://matchpredictor.dev/predictions/over15", sitemap);
        Assert.Contains("https://matchpredictor.dev/predictions/over05ht", sitemap);
        Assert.Contains("https://matchpredictor.dev/predictions/over2", sitemap);
        Assert.Contains("https://matchpredictor.dev/predictions/under2", sitemap);
        Assert.DoesNotContain("https://matchpredictor.dev/predictions/matchresult", sitemap);
        Assert.DoesNotContain("https://matchpredictor.dev/predictions/goals", sitemap);
        Assert.Contains("https://matchpredictor.dev/predictions/doublechance", sitemap);
        Assert.Contains("https://matchpredictor.dev/predictions/draw", sitemap);
        Assert.Contains("https://matchpredictor.dev/tools", sitemap);
        Assert.Contains("https://matchpredictor.dev/privacy", sitemap);

        string[] routes =
        [
            "/predictions/matchresult",
            "/predictions/goals",
            "/predictions/btts",
            "/predictions/straightwin",
            "/predictions/over15",
            "/predictions/over05ht",
            "/predictions/over2",
            "/predictions/under2",
            "/predictions/doublechance",
            "/predictions/draw",
            "/betslips",
            "/tools",
            "/tools/poisson-calculator",
            "/tools/fair-odds-calculator",
            "/tools/calibration-calculator",
            "/guides",
            "/aichat",
            "/health"
        ];

        foreach (var route in routes)
        {
            var response = await client.GetAsync(route);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            if (route == "/betslips")
            {
                var betslipsHtml = await response.Content.ReadAsStringAsync();
                Assert.Contains("data-record-section=\"smartacca\"", betslipsHtml);
                Assert.DoesNotContain("data-record-section=\"betbuilder\"", betslipsHtml);
                // Desktop Markets dropdown keeps all 8 links while mobile drawer uses the 4 hubs.
                Assert.Contains("href=\"/predictions/matchresult\"", betslipsHtml);
                Assert.Contains("href=\"/predictions/goals\"", betslipsHtml);
                Assert.Contains("role=\"menuitem\" class=\"mp-nav-link\" href=\"/predictions/over2\"", betslipsHtml);
            }
        }
    }

    private sealed class RecordingBackgroundJobClient : IBackgroundJobClient
    {
        public List<Job> EnqueuedJobs { get; } = [];

        public string Create(Job job, IState state)
        {
            EnqueuedJobs.Add(job);
            return $"job-{EnqueuedJobs.Count}";
        }

        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }

    private sealed class StubAdminUiTicketService : IAdminUiTicketService
    {
        public bool Authenticated { get; set; }
        public void SignIn(HttpContext httpContext) { }
        public bool IsAuthenticated(HttpContext httpContext) => Authenticated;
    }

    private sealed class EmptyPredictionQueries : IPredictionQueries
    {
        public Task<IReadOnlyList<Prediction>> GetBTTSAsync(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetOver25Async(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetUnder25Async(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetStraightWinAsync(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetDrawAsync(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetOver15Async(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetDoubleChanceAsync(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetOver05HalfTimeAsync(DateTime date) => Task.FromResult<IReadOnlyList<Prediction>>([]);
        public Task<IReadOnlyList<Prediction>> GetRecentSettledPublishedAsync(int days = 30) => Task.FromResult<IReadOnlyList<Prediction>>([]);
    }

    private sealed class EmptyBetslipQueries : IBetslipQueries
    {
        public Task<BetslipSet?> GetCurrentSetAsync(CancellationToken ct = default) => Task.FromResult<BetslipSet?>(null);
        public Task<IReadOnlyList<BetslipSet>> GetTodaySetsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<BetslipSet>>([]);
        public Task<IReadOnlyList<DateOnly>> GetSlipDatesAsync(BetslipRecordSection section, int year, int month, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DateOnly>>([]);
        public Task<DateOnly?> GetLatestSlipDateAsync(BetslipRecordSection section, CancellationToken ct = default) => Task.FromResult<DateOnly?>(null);
        public Task<BetslipRecordsForDate> GetSlipsForDateAsync(BetslipRecordSection section, DateOnly date, CancellationToken ct = default) => Task.FromResult(new BetslipRecordsForDate { Date = date, Section = section });
    }
}
