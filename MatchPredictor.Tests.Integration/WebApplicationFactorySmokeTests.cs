using System.Net;
using System.Net.Http.Headers;
using System.Text;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class WebApplicationFactorySmokeTests
{
    [Fact]
    public async Task PublicPredictionPages_ReturnSuccess_InTestHost()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var bttsResponse = await client.GetAsync("/predictions/btts");
        var drawResponse = await client.GetAsync("/predictions/draw");
        var aiTipsterResponse = await client.GetAsync("/aitipster");

        bttsResponse.EnsureSuccessStatusCode();
        drawResponse.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, aiTipsterResponse.StatusCode);
    }

    [Fact]
    public async Task OgPreview_ReturnsPng()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var response = await client.GetAsync("/og-preview.png");

        response.EnsureSuccessStatusCode();
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task HomePage_IncludesOgImageMetaTag()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var html = await client.GetStringAsync("/");

        Assert.Contains("property=\"og:image\" content=\"https://localhost/og-preview.png\"", html);
        Assert.Contains("property=\"og:image:secure_url\" content=\"https://localhost/og-preview.png\"", html);
        Assert.Contains("property=\"og:image:type\" content=\"image/png\"", html);
        Assert.Contains("name=\"twitter:card\" content=\"summary_large_image\"", html);
    }

    [Fact]
    public async Task HomePage_DoesNotIncludeAnalyticsNavLink_ForPublicUsers()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var html = await client.GetStringAsync("/");

        Assert.DoesNotContain("href=\"/analytics\"", html);
        Assert.Contains("href=\"/about\"", html);
        Assert.Contains("href=\"/results\"", html);
    }

    [Fact]
    public async Task TrustAndResultsPages_ReturnSuccess_WithExpectedHeadings()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var about = await client.GetStringAsync("/about");
        var methodology = await client.GetStringAsync("/methodology");
        var faq = await client.GetStringAsync("/faq");
        var terms = await client.GetStringAsync("/terms");
        var contact = await client.GetStringAsync("/contact");
        var results = await client.GetStringAsync("/results");

        Assert.Contains("About MatchPredictor", about);
        Assert.Contains("How MatchPredictor builds the daily card", methodology);
        Assert.Contains("Frequently asked questions", faq);
        Assert.Contains("Terms of Use", terms);
        Assert.Contains("Contact MatchPredictor", contact);
        Assert.Contains("Settled published results", results);
    }

    [Fact]
    public async Task PredictionPages_IncludeUniqueMarketExplainers()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var btts = await client.GetStringAsync("/predictions/btts");
        var over = await client.GetStringAsync("/predictions/over2");
        var under = await client.GetStringAsync("/predictions/under2");
        var win = await client.GetStringAsync("/predictions/straightwin");
        var draw = await client.GetStringAsync("/predictions/draw");
        var over15 = await client.GetStringAsync("/predictions/over15");
        var over05ht = await client.GetStringAsync("/predictions/over05ht");
        var doubleChance = await client.GetStringAsync("/predictions/doublechance");

        Assert.Contains("How Both Teams to Score picks are built", btts);
        Assert.Contains("How Over 2.5 Goals picks are built", over);
        Assert.Contains("How Under 2.5 Goals picks are built", under);
        Assert.Contains("How Straight Win picks are built", win);
        Assert.Contains("How Draw picks are built", draw);
        Assert.Contains("How Over 1.5 Goals picks are built", over15);
        Assert.Contains("How Over 0.5 Half-Time picks are built", over05ht);
        Assert.Contains("How Double Chance picks are built", doubleChance);
    }

    [Fact]
    public async Task InteractiveToolsPages_ReturnSuccess_WithSchemaMarkup()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var hub = await client.GetStringAsync("/tools");
        var poisson = await client.GetStringAsync("/tools/poisson-calculator");
        var fairOdds = await client.GetStringAsync("/tools/fair-odds-calculator");
        var calibration = await client.GetStringAsync("/tools/calibration-calculator");

        Assert.Contains("Football Analytics &amp; Probability Calculators", hub);
        Assert.Contains("Poisson &amp; Dixon-Coles Scoreline Calculator", poisson);
        Assert.Contains("WebApplication", poisson);
        Assert.Contains("No-Vig Fair Odds &amp; Shin Margin Calculator", fairOdds);
        Assert.Contains("Brier Score &amp; Calibration Evaluator", calibration);
    }

    [Fact]
    public async Task AdSensePolicyRemediation_StripsStreamsBankNumbersBetBuilderAndPrematureAds()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var home = await client.GetStringAsync("/");
        var betslips = await client.GetStringAsync("/betslips");
        var privacy = await client.GetStringAsync("/Privacy");
        var aiChat = await client.GetStringAsync("/aichat");

        foreach (var html in new[] { home, betslips, privacy, aiChat })
        {
            Assert.DoesNotContain("sportsrc.org", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("1401602266", html);
            Assert.DoesNotContain("1100979917", html);
            Assert.DoesNotContain("Tip Creator", html);
            Assert.DoesNotContain("help you win today", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("class=\"adsbygoogle", html);
        }

        // Head verification meta and script remain present even when manual ad units are off
        Assert.Contains("name=\"google-adsense-account\"", home);
        Assert.Contains("pagead2.googlesyndication.com/pagead/js/adsbygoogle.js?client=", home);

        // Bet Builder removed and review-safe labels applied on /betslips
        Assert.DoesNotContain("Bet Builder", betslips, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SportyBet", betslips, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SportyBet", privacy, StringComparison.OrdinalIgnoreCase);

        // Open AI Chat sanitized in review-safe mode
        Assert.DoesNotContain("betting analyst", aiChat, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Rollover Plan", aiChat, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SitemapAndRobots_IncludePublicUrls()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var sitemap = await client.GetStringAsync("/sitemap.xml");
        var robots = await client.GetStringAsync("/robots.txt");

        Assert.Contains("https://matchpredictor.dev/about", sitemap);
        Assert.Contains("https://matchpredictor.dev/results", sitemap);
        Assert.Contains("https://matchpredictor.dev/methodology", sitemap);
        Assert.Contains("https://matchpredictor.dev/tools", sitemap);
        Assert.Contains("https://matchpredictor.dev/tools/poisson-calculator", sitemap);
        Assert.Contains("https://matchpredictor.dev/tools/fair-odds-calculator", sitemap);
        Assert.Contains("https://matchpredictor.dev/tools/calibration-calculator", sitemap);
        Assert.Contains("https://matchpredictor.dev/guides/over-1-5-vs-over-2-5-goals-poisson-tail-probabilities", sitemap);
        Assert.DoesNotContain("https://matchpredictor.dev/match/", sitemap);
        Assert.DoesNotContain("https://matchpredictor.dev/predictions/matchresult", sitemap);
        Assert.DoesNotContain("https://matchpredictor.dev/predictions/goals", sitemap);

        Assert.Contains("Sitemap: https://matchpredictor.dev/sitemap.xml", robots);
        Assert.Contains("Allow: /css/", robots);
        Assert.Contains("Disallow: /Admin", robots);
        Assert.DoesNotContain("Disallow: /*?*", robots);
        Assert.DoesNotContain("Disallow: /AiTipster", robots);
        Assert.DoesNotContain("Disallow: /AiChat", robots);
    }

    [Fact]
    public async Task HomePage_UsesNonPersonalizedCookieBannerCopy()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var html = await client.GetStringAsync("/");

        Assert.Contains("non-personalized ads", html);
        Assert.DoesNotContain("serve targeted ads", html);
    }

    [Fact]
    public async Task CanonicalUrl_DoesNotIncludeQueryString()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var html = await client.GetStringAsync("/predictions/btts?league=Test");

        Assert.Contains("rel=\"canonical\" href=\"https://localhost/predictions/btts\"", html);
        Assert.DoesNotContain("rel=\"canonical\" href=\"https://localhost/predictions/btts?league=Test\"", html);
    }

    [Fact]
    public async Task Manifest_ReturnsWebManifestJson()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var response = await client.GetAsync("/manifest.webmanifest");

        response.EnsureSuccessStatusCode();
        Assert.Equal("application/manifest+json", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"name\": \"MatchPredictor\"", body);
        Assert.Contains("\"display\": \"standalone\"", body);
        Assert.Contains("/icon-192.png", body);
    }

    [Fact]
    public async Task ServiceWorker_ReturnsJavaScriptWithNoCache()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var response = await client.GetAsync("/service-worker.js");

        response.EnsureSuccessStatusCode();
        Assert.StartsWith("text/javascript", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-cache", response.Headers.CacheControl?.ToString(), StringComparison.OrdinalIgnoreCase);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("matchpredictor-v3", body);
    }

    [Fact]
    public async Task OfflinePage_ReturnsHtml()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var response = await client.GetAsync("/offline.html");

        response.EnsureSuccessStatusCode();
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("You're offline", body);
    }

    [Fact]
    public async Task HomePage_IncludesPwaMetaTags()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var html = await client.GetStringAsync("/");

        Assert.Contains("rel=\"manifest\"", html);
        Assert.Contains("manifest.webmanifest", html);
        Assert.Contains("name=\"theme-color\" content=\"#0a0e17\"", html);
        Assert.Contains("apple-mobile-web-app-capable", html);
        Assert.Contains("pwaInstallBanner", html);
    }

    [Fact]
    public async Task HomePage_RequestsNonPersonalizedAds()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var html = await client.GetStringAsync("/");

        Assert.Contains("requestNonPersonalizedAds = 1", html);
        Assert.DoesNotContain("class=\"adsbygoogle", html);
    }

    [Fact]
    public async Task AdBanner_RendersNonPersonalizedAttribute_WhenAdUnitsEnabled()
    {
        await using var factory = CreateFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AdSense:EnableAdUnits"] = "true"
                });
            });
        });
        using var client = CreateHttpsClient(factory);

        var html = await client.GetStringAsync("/about");

        Assert.Contains("requestNonPersonalizedAds = 1", html);
        Assert.Contains("data-npa=\"1\"", html);
        Assert.DoesNotContain("mp-ad-fallback", html);
    }

    [Fact]
    public async Task PrivacyPage_DisclosesAdServingAndNonPersonalizedAds()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var html = await client.GetStringAsync("/Privacy");

        Assert.Contains("policies.google.com/technologies/partner-sites", html);
        Assert.Contains("non-personalized", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("web beacons", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IP addresses", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ErrorPage_DoesNotRenderAdBanner()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var html = await client.GetStringAsync("/Error");

        Assert.DoesNotContain("class=\"adsbygoogle", html);
        Assert.DoesNotContain("data-ad-slot=", html);
    }

    [Fact]
    public async Task Analytics_ReturnsUnauthorized_WithoutBasicAuth()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var response = await client.GetAsync("/analytics");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.WwwAuthenticate.Any());
    }

    [Fact]
    public async Task Analytics_WithBasicAuth_RendersDiagnosticsAndEmptyStates()
    {
        await using var factory = CreateFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAnalyticsQueries>();
                services.AddScoped<IAnalyticsQueries, StubAnalyticsQueries>();
            });
        });
        using var client = CreateHttpsClient(factory);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes("test:test")));

        var response = await client.GetAsync("/analytics");
        var html = await response.Content.ReadAsStringAsync();

        response.EnsureSuccessStatusCode();
        Assert.Contains("id=\"diagnostics-view\"", html);
        Assert.Contains("data-mode=\"diagnostics\"", html);
        Assert.Contains("30d Confidence Band Calibration", html);
        Assert.Contains("60-70%", html);
        Assert.Contains("No covariate drift snapshot has been recorded yet.", html);
        Assert.Contains("No bookmaker disagreement shrinkage profiles have been built yet.", html);
        Assert.Contains("No settled Operations Tipster tickets in the 30d window yet.", html);
        Assert.Contains("120 settled live (p = 0.012)", html);
        Assert.Contains("42/100 settled live", html);
        Assert.Contains("Live Champ Brier</span><strong>0.1900</strong>", html);
        Assert.Contains("Live Shadow Brier</span><strong>0.1820</strong>", html);
        Assert.Contains("Cleared paired Brier p &lt; 0.05", html);
        Assert.Contains("Gate: &gt; +0.0003 &amp; p &lt; 0.05", html);
        Assert.Contains("1X2-Derived", html);
        Assert.Contains("Threshold boost &#x2B;0.04, betslip penalty 15 (7d cooldown)", html);
        Assert.Contains("Dampened 0.5x", html);
        Assert.Contains("Pipeline Layer Brier Progression (30d)", html);
        Assert.Contains("Raw Blend</span><strong>0.2210</strong>", html);
        Assert.Contains("League Efficiency Tier Coverage (30d)", html);
        Assert.Contains("TopTier</span><strong>10</strong> (40.0%)", html);
        Assert.Contains("xG Feature Schema Readiness", html);
        Assert.Contains("xG Gated (0.0%, 0/12)", html);
        Assert.Contains("/js/analytics.js", html);
        Assert.True(html.IndexOf("</head>", StringComparison.Ordinal) > html.IndexOf(".mp-analytics-mode-tabs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValueBets_ReturnsTooManyRequests_WhenRateLimitExceeded()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        HttpResponseMessage? lastResponse = null;
        for (var i = 0; i < 11; i++)
        {
            lastResponse = await client.GetAsync("/api/valuebets");
        }

        Assert.NotNull(lastResponse);
        Assert.Equal(HttpStatusCode.TooManyRequests, lastResponse.StatusCode);
    }

    [Fact]
    public async Task AdminSelections_WhenValidPasskeySupplied_RedirectsAndRendersSuccessfully()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var response = await client.GetAsync("/Admin/Selections?key=mp-synergy-owner-2026");
        var html = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"Status: {response.StatusCode}, Head: {(html.Length > 300 ? html[..300] : html)}");
        Assert.Contains("Private Selections Hub", html);
        Assert.Contains("CONFIDENTIAL OWNER PORTAL", html);
        Assert.Contains("Under Fortress", html);
    }

    [Fact]
    public async Task AdminSelections_WhenNoPasskeySupplied_ReturnsNotFound()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var response = await client.GetAsync("/Admin/Selections");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AdminSelections_WhenInvalidPasskeySupplied_ReturnsNotFound()
    {
        await using var factory = CreateFactory();
        using var client = CreateHttpsClient(factory);

        var response = await client.GetAsync("/Admin/Selections?key=wrong-passkey");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static WebApplicationFactory<Program> CreateFactory()
    {
        return new WebApplicationFactory<Program>()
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
                        ["Hangfire:Password"] = "test",
                        ["AdminSettings:SelectionsPasskey"] = "mp-synergy-owner-2026"
                    });
                });
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IPredictionQueries>();
                    services.AddScoped<IPredictionQueries, StubPredictionQueries>();
                    services.RemoveAll<IValueBetsService>();
                    services.AddScoped<IValueBetsService, StubValueBetsService>();
                    services.RemoveAll<IBetslipQueries>();
                    services.AddScoped<IBetslipQueries, StubBetslipQueries>();
                    services.RemoveAll<IBetslipGenerationService>();
                    services.AddScoped<IBetslipGenerationService, StubBetslipGenerationService>();
                    services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
                });
            });
    }

    private static HttpClient CreateHttpsClient(WebApplicationFactory<Program> factory)
    {
        return factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
    }

    private sealed class StubPredictionQueries : IPredictionQueries
    {
        public Task<IReadOnlyList<Prediction>> GetBTTSAsync(DateTime date) => Empty();

        public Task<IReadOnlyList<Prediction>> GetOver25Async(DateTime date) => Empty();

        public Task<IReadOnlyList<Prediction>> GetUnder25Async(DateTime date) => Empty();

        public Task<IReadOnlyList<Prediction>> GetStraightWinAsync(DateTime date) => Empty();

        public Task<IReadOnlyList<Prediction>> GetDrawAsync(DateTime date) => Empty();

        public Task<IReadOnlyList<Prediction>> GetRecentSettledPublishedAsync(int days = 30) => Empty();

        private static Task<IReadOnlyList<Prediction>> Empty()
        {
            return Task.FromResult<IReadOnlyList<Prediction>>([]);
        }
    }

    private sealed class StubValueBetsService : IValueBetsService
    {
        public Task<IEnumerable<ValueBetDto>> GetTopValueBetsAsync(int limit = 60, CancellationToken ct = default)
        {
            return Task.FromResult(Enumerable.Empty<ValueBetDto>());
        }

        public Task<ValueBetReportDto> GetValueBetReportAsync(int limit = 60, CancellationToken ct = default)
        {
            return Task.FromResult(new ValueBetReportDto
            {
                GeneratedAtLocal = DateTime.UtcNow
            });
        }
    }

    private sealed class StubBetslipQueries : IBetslipQueries
    {
        public Task<BetslipSet?> GetCurrentSetAsync(CancellationToken ct = default) =>
            Task.FromResult<BetslipSet?>(new BetslipSet
            {
                Id = 1,
                RunLabel = "Morning",
                IsCurrent = true,
                GeneratedAtUtc = DateTime.UtcNow,
                SlipLocalDate = DateOnly.FromDateTime(DateTime.UtcNow),
                DayKind = BetslipDayKinds.Weekday,
                Slips =
                [
                    new Betslip
                    {
                        Id = 101,
                        SlipNumber = 101,
                        Title = "Under Fortress",
                        IsPrivate = true,
                        BookingStatus = BetslipBookingStatuses.Booked,
                        BookingCode = "SYNERGY1",
                        CombinedDecimalOdds = 3.5,
                        SelectionCount = 1,
                        Selections =
                        [
                            new BetslipSelection
                            {
                                HomeTeam = "Arsenal",
                                AwayTeam = "Chelsea",
                                League = "Premier League",
                                Market = "Under 2.5",
                                PredictedOutcome = "Under 2.5",
                                ConfidenceScore = 0.68m,
                                DecimalOdds = 1.85,
                                WasBooked = true
                            }
                        ]
                    }
                ]
            });

        public Task<IReadOnlyList<BetslipSet>> GetTodaySetsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BetslipSet>>([]);

        public Task<IReadOnlyList<DateOnly>> GetSlipDatesAsync(BetslipRecordSection section, int year, int month, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DateOnly>>([]);

        public Task<DateOnly?> GetLatestSlipDateAsync(BetslipRecordSection section, CancellationToken ct = default) =>
            Task.FromResult<DateOnly?>(null);

        public Task<BetslipRecordsForDate> GetSlipsForDateAsync(BetslipRecordSection section, DateOnly date, CancellationToken ct = default) =>
            Task.FromResult(new BetslipRecordsForDate { Section = section, Date = date, Runs = [] });
    }

    private sealed class StubBetslipGenerationService : IBetslipGenerationService
    {
        public Task GenerateDailyBetslipsAsync(string? runLabel = null) => Task.CompletedTask;
    }

    private sealed class StubAnalyticsQueries : IAnalyticsQueries
    {
        public Task<AnalyticsDataSnapshot> GetSnapshotAsync(
            IReadOnlyCollection<DateOnly> windowDates,
            DateTime promotionCutoffUtc,
            CancellationToken cancellationToken = default)
        {
            var summary = new SelfAwarenessSummaryDto(
                WindowDays: 30,
                TotalAttributedCount: 25,
                TotalMissCount: 7,
                LastUpdatedUtc: DateTime.UtcNow,
                FailureTaxonomy:
                [
                    new FailureTaxonomyItem("EdgeOverconfidence", 4, 57.1, 0.24)
                ],
                SignalLeaderboard:
                [
                    new SubModelLeaderboardRow("Calibrated", 25, 0.19, 0.72)
                ],
                ColdPockets: [],
                ConfidenceBands:
                [
                    new BiasSliceReport
                    {
                        WindowDays = 30,
                        SliceDimension = "ConfidenceBand",
                        SliceKey = "60-70%",
                        SampleCount = 20,
                        HitRate = 0.65,
                        ExpectedProbability = 0.64,
                        CalibrationBias = 0.01,
                        BrierScore = 0.21
                    }
                ],
                DisagreementBuckets: [],
                RiskAuditorLevels: [],
                LineupEffectiveness: new BiasSliceReport
                {
                    WindowDays = 30,
                    SliceDimension = "LineupEffectiveness",
                    SliceKey = "LineupAdjusted",
                    SampleCount = 24,
                    ExpectedProbability = 0.201,
                    BrierScore = 0.205,
                    CalibrationBias = -0.004
                },
                LayerProgression:
                [
                    new PipelineLayerBrierRow("Raw Blend", 100, 0.2210, null),
                    new PipelineLayerBrierRow("Calibrated", 100, 0.2140, -0.0070)
                ],
                LeagueTierCoverage:
                [
                    new LeagueTierCoverageItem("Secondary", 15, 60.0),
                    new LeagueTierCoverageItem("TopTier", 10, 40.0)
                ]);

            return Task.FromResult(new AnalyticsDataSnapshot
            {
                SelfAwarenessSummary = summary,
                TipsterMemory = new TipsterEpisodicMemoryDto(30, 0, 0, 0m, 0m, 0.0, [], [], [], [], false, null),
                XgFeatureReadiness = new MlXgFeatureReadinessResult
                {
                    XgCoverage = 0.0,
                    SampleSize = 12,
                    WithXg = 0,
                    MayBumpFeatureSchema = false,
                    Reason = "SofaScore has no stored xG; wire a licensed source first."
                },
                ThresholdProfiles = new Dictionary<PredictionMarket, ThresholdProfile>
                {
                    [PredictionMarket.Over15Goals] = new ThresholdProfile
                    {
                        Market = PredictionMarket.Over15Goals,
                        BaselineThreshold = 0.74,
                        Threshold = 0.76,
                        IsPromoted = true,
                        SampleCount = 30,
                        HitRate = 0.83,
                        PublishedPerWeek = 7.5,
                        BrierScore = 0.145
                    },
                    [PredictionMarket.DoubleChance] = new ThresholdProfile
                    {
                        Market = PredictionMarket.DoubleChance,
                        BaselineThreshold = 0.74,
                        Threshold = 0.74,
                        IsPromoted = false,
                        SampleCount = 28,
                        HitRate = 0.82,
                        PublishedPerWeek = 7.0,
                        BrierScore = 0.152
                    }
                },
                RecentPromotionHistory =
                [
                    new PromotionHistory
                    {
                        Market = PredictionMarket.BothTeamsScore,
                        ChangeType = "ColdPocket",
                        PreviousValue = "Normal",
                        NewValue = "Suppressed (afc - champions league elite)",
                        PreviousNumericValue = 0.0,
                        NewNumericValue = 0.04,
                        EffectiveAt = DateTime.UtcNow
                    }
                ],
                MarketMlProfiles =
                [
                    new MarketMlModelProfile
                    {
                        Market = PredictionMarket.BothTeamsScore,
                        HoldoutSampleCount = 120,
                        BaselineBrierScore = 0.210,
                        CandidateBrierScore = 0.195,
                        Improvement = 0.015,
                        IsPromoted = true,
                        IsShadow = false,
                        ShadowSampleCount = 120,
                        ShadowChampionBrierScore = 0.190,
                        ShadowBrierScore = 0.182,
                        PromotionPValue = 0.012
                    },
                    new MarketMlModelProfile
                    {
                        Market = PredictionMarket.Over25Goals,
                        HoldoutSampleCount = 110,
                        BaselineBrierScore = 0.220,
                        CandidateBrierScore = 0.215,
                        Improvement = 0.005,
                        IsPromoted = false,
                        IsShadow = true,
                        ShadowSampleCount = 42,
                        ShadowBrierScore = 0.209,
                        PromotionPValue = 1.0
                    }
                ],
                IsotonicProfiles = new Dictionary<PredictionMarket, IsotonicCalibrationProfile>
                {
                    [PredictionMarket.BothTeamsScore] = new IsotonicCalibrationProfile
                    {
                        Market = PredictionMarket.BothTeamsScore,
                        ValidationSampleCount = 60,
                        BaselineBrierScore = 0.210,
                        ValidationBrierScore = 0.205,
                        Improvement = 0.005,
                        IsRecommended = true
                    }
                }
            });
        }
    }
}
