using System.IO.Compression;
using Hangfire;
using Hangfire.Common;
using Hangfire.PostgreSql;
using MatchPredictor.Application.Services;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Infrastructure;
using MatchPredictor.Infrastructure.Configuration;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Repositories;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Infrastructure.Services.Llm;
using MatchPredictor.Infrastructure.Utils;
using MatchPredictor.Web.Configuration;
using MatchPredictor.Web.Extensions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Polly;
using Polly.Extensions.Http;
using MatchPredictor.Web.Filters;
using MatchPredictor.Web.Middleware;
using MatchPredictor.Web.Services;
using MatchPredictor.Web.Helpers;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container
builder.Services.AddRazorPages();
builder.Services.AddHealthChecks();
builder.Services.AddHttpClient();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<OperationalStartupState>();

builder.Configuration.AddRailwayEnvironmentAliases();

builder.Services.AddHttpClientServices();
builder.Services.AddRedisMemoryCache(builder.Configuration);

var runtimeMode = RuntimeModeOptions.FromConfiguration(builder.Configuration);
if (builder.Environment.IsEnvironment("Testing"))
{
    runtimeMode = runtimeMode with
    {
        RunBackgroundJobs = false,
        BrowserScrapingEnabled = false,
        UserTrackingEnabled = false,
        UseExternalCron = true
    };
}

var skipStartupInitialization =
    builder.Environment.IsEnvironment("Testing") ||
    builder.Configuration.GetBooleanFlag("SKIP_STARTUP_INITIALIZATION", false, "SKIP_STARTUP_INIT");

// Configure database
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString) ||
    connectionString.Contains("Use env var ConnectionStrings__DefaultConnection", StringComparison.OrdinalIgnoreCase))
{
    var rawDbUrl = builder.Configuration["DATABASE_URL"] ??
                   builder.Configuration["POSTGRES_URL"] ??
                   builder.Configuration["DATABASE_PUBLIC_URL"];
    if (!string.IsNullOrWhiteSpace(rawDbUrl))
    {
        connectionString = ConfigurationFlagExtensions.NormalizePostgresConnectionString(rawDbUrl);
    }
}

if (string.IsNullOrWhiteSpace(connectionString))
{
    if (!builder.Environment.IsEnvironment("Testing"))
    {
        throw new InvalidOperationException("Connection string 'DefaultConnection' is not configured.");
    }

    connectionString = "Host=localhost;Database=matchpredictor_test;Username=test;Password=test";
}

builder.Services.AddDbContext<ApplicationDbContext>(options =>
{
    options.UseNpgsql(connectionString);
    options.ConfigureWarnings(w => w.Log(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));
});

// Register application services
builder.Services.AddMemoryCache();
builder.Services.AddScoped<IMatchDataRepository, MatchDataRepository>();
builder.Services.AddScoped<PredictionQueries>();
builder.Services.AddScoped<IPredictionQueries>(provider => new CachedPredictionQueries(
    provider.GetRequiredService<PredictionQueries>(),
    provider.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>()));
builder.Services.AddScoped<BetslipQueries>();
builder.Services.AddScoped<IBetslipQueries>(provider => new CachedBetslipQueries(
    provider.GetRequiredService<BetslipQueries>(),
    provider.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>()));
builder.Services.AddSingleton<IBetslipCacheInvalidator, BetslipCacheInvalidator>();
builder.Services.AddScoped<IHealthQueryService, HealthQueryService>();
builder.Services.AddSingleton<IGuideContentService, GuideContentService>();
builder.Services.AddScoped<IEditorialContentService, EditorialContentService>();
builder.Services.AddScoped<IScrapeStatusQueries, ScrapeStatusQueries>();
builder.Services.AddScoped<IAnalyticsQueries, AnalyticsQueries>();
builder.Services.AddScoped<IDataAnalyzerService, DataAnalyzerService>();
builder.Services.AddScoped<ISportsAiExcelScraper, SportsAiExcelScraper>();
builder.Services.AddScoped<IWebScraperService, WebScraperService>();
builder.Services.AddScoped<IExtractFromExcel, ExtractFromExcel>();
builder.Services.AddScoped<IProbabilityCalculator, ProbabilityCalculator>();
builder.Services.AddScoped<ICalibrationService, CalibrationService>();
builder.Services.AddScoped<IHistoricalBacktestService, HistoricalBacktestService>();
builder.Services.AddScoped<ITeamResolutionService, TeamResolutionService>();
builder.Services.AddScoped<IFixtureFeatureService, FixtureFeatureService>();
builder.Services.AddScoped<ITeamMatchStatsSyncService, TeamMatchStatsSyncService>();
builder.Services.AddScoped<IStatisticalCoverageDiagnostics, StatisticalCoverageDiagnostics>();
builder.Services.AddScoped<IMlXgFeatureReadiness, MlXgFeatureReadiness>();
builder.Services.AddScoped<IMarketPublishReadinessService, MarketPublishReadinessService>();
builder.Services.AddScoped<IMarketPredictionModelService, MarketPredictionModelService>();
builder.Services.AddScoped<IProbabilityCorrectionService, ProbabilityCorrectionService>();
builder.Services.AddScoped<IThresholdTuningService, ThresholdTuningService>();
builder.Services.AddScoped<EnsembleWeightTuningService>();
builder.Services.AddScoped<IEnsembleWeightTuningService>(provider => provider.GetRequiredService<EnsembleWeightTuningService>());
builder.Services.AddScoped<IEnsembleWeightProvider>(provider => provider.GetRequiredService<EnsembleWeightTuningService>());
builder.Services.AddScoped<ILearningLoopService, LearningLoopService>();
builder.Services.AddScoped<IForecastEvaluationService, ForecastEvaluationService>();
builder.Services.AddScoped<IAnalyzerService, AnalyzerService>();
builder.Services.AddScoped<IRegressionPredictorService, RegressionPredictorService>();
builder.Services.AddScoped<IStatisticalSignalProvider, StatisticalSignalProvider>();
builder.Services.AddSingleton<AiScoreSourceHealthTracker>();
builder.Services.AddSingleton<SofaScoreSourceHealthTracker>();
builder.Services.AddSingleton<FlashScoreSourceHealthTracker>();
builder.Services.AddScoped<IHistoricalDatasetService, HistoricalDatasetService>();
builder.Services.AddScoped<SportyBetBookingService>();
builder.Services.AddScoped<ISportyBetBookingService>(provider => provider.GetRequiredService<SportyBetBookingService>());
builder.Services.AddScoped<ISourceMarketPricingService>(provider => provider.GetRequiredService<SportyBetBookingService>());
builder.Services.AddSingleton<IAiAppKnowledgeBase, AiAppKnowledgeBase>();
builder.Services.AddScoped<AiChatKnowledgeService>();
builder.Services.AddScoped<IAiChatSessionStore, AiChatSessionStore>();
builder.Services.AddSingleton<IAiLlmSettingsResolver, AiLlmSettingsResolver>();
builder.Services.AddSingleton<IChatCompletionsClient, OpenAiCompatibleChatCompletionsClient>();
builder.Services.AddScoped<IAiChatSchemaFallbackService, AiChatSchemaFallbackService>();
builder.Services.AddScoped<AiChatRequestParser>();
builder.Services.AddScoped<IAiChatFootballInsightService, AiChatFootballInsightService>();
builder.Services.AddSingleton<IAiSecurityGuardrailService, AiSecurityGuardrailService>();
builder.Services.AddScoped<IDeepMatchResearchService, DeepMatchResearchService>();
builder.Services.AddSingleton<IAiLlmRouter, AiLlmRouter>();
builder.Services.AddSingleton<AiChatSlipCuratorService>();
builder.Services.AddScoped<ILiveInPlayResearchEngine, LiveInPlayResearchEngine>();
builder.Services.AddScoped<IAiAdvisorService, AiAdvisorService>();
builder.Services.AddScoped<IQuickSlipService, QuickSlipService>();
builder.Services.AddScoped<IPredictionRiskAuditorService, PredictionRiskAuditorService>();
builder.Services.AddScoped<IValueBetsService, ValueBetsService>();
builder.Services.AddScoped<ILineupAvailabilityService, LineupAvailabilityService>();
builder.Services.AddScoped<IMarketTimingService, MarketTimingService>();
builder.Services.AddScoped<IFeatureDriftMonitorService, FeatureDriftMonitorService>();
builder.Services.AddScoped<IBookmakerShrinkageTuningService, BookmakerShrinkageTuningService>();
builder.Services.AddScoped<ITipsterEpisodicMemoryService, TipsterEpisodicMemoryService>();
builder.Services.AddScoped<IErrorAttributionService, ErrorAttributionService>();
builder.Services.AddScoped<ISameGameMultiService, SameGameMultiService>();
builder.Services.AddScoped<IBetslipGenerationService, BetslipGenerationService>();
builder.Services.AddScoped<IAutonomousTipsterAgentService, AutonomousTipsterAgentService>();
builder.Services.AddScoped<IOperationsTipsterService, OperationsTipsterService>();
builder.Services.AddScoped<ITwitterSlipCurationService, TwitterSlipCurationService>();
builder.Services.AddScoped<IManualScoreLinkService, ManualScoreLinkService>();
builder.Services.Configure<MatchPredictor.Application.Helpers.SourceComparisonThresholds>(
    builder.Configuration.GetSection(MatchPredictor.Application.Helpers.SourceComparisonThresholds.SectionName));
builder.Services.AddScoped<ISourceComparisonService, SourceComparisonService>();
builder.Services.AddScoped<ISourceComparisonQueries, SourceComparisonQueries>();

builder.Services.Configure<MatchPredictor.Domain.Models.LiveTrackerSettings>(
    builder.Configuration.GetSection(MatchPredictor.Domain.Models.LiveTrackerSettings.SectionName));
builder.Services.AddSingleton<ILiveScoreLiveClient, LiveScoreLiveClient>();
builder.Services.AddScoped<IPreMatchGoalExpectationResolver, PreMatchGoalExpectationResolver>();
builder.Services.AddScoped<LiveRecommendationService>();
builder.Services.AddScoped<ILiveModelOrchestrator, LiveModelOrchestrator>();
builder.Services.AddScoped<ILiveSettlementService, LiveSettlementService>();
builder.Services.AddScoped<ILiveModelEvaluationService, LiveModelEvaluationService>();
builder.Services.AddScoped<ILiveTrackerQueries, LiveTrackerQueries>();

var liveTrackerSettings = builder.Configuration
    .GetSection(MatchPredictor.Domain.Models.LiveTrackerSettings.SectionName)
    .Get<MatchPredictor.Domain.Models.LiveTrackerSettings>() ?? new MatchPredictor.Domain.Models.LiveTrackerSettings();
if (runtimeMode.RunBackgroundJobs && liveTrackerSettings.Enabled)
{
    builder.Services.AddHostedService<LiveMatchPollingService>();
}
builder.Services.AddScoped<IUserTrackingService, UserTrackingService>();
builder.Services.AddScoped<IAiChatAuthTicketService, AiChatAuthTicketService>();
// Singleton: cookie ticket protector has no request state; middleware resolves from root.
builder.Services.AddSingleton<IAdminUiTicketService, AdminUiTicketService>();

// Controllers for API endpoints (booking, AI chat)
builder.Services.AddControllers();
builder.Services.AddMatchPredictorRateLimiting();

// Brotli + Gzip compression shrinks HTML/JSON/CSS/JS payloads by ~65-80% (lowering Railway egress
// and speeding up mobile page loads). text/event-stream is intentionally omitted so SSE stays unbuffered.
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
    [
        "image/svg+xml",
        "application/manifest+json"
    ]);
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
{
    options.Level = CompressionLevel.Fastest;
});
builder.Services.Configure<GzipCompressionProviderOptions>(options =>
{
    options.Level = CompressionLevel.Fastest;
});

// Bounded in-memory output cache for public read-only pages & sitemap (skips admin & Set-Cookie responses).
builder.Services.AddOutputCache(options =>
{
    options.SizeLimit = 32 * 1024 * 1024;
    options.MaximumBodySize = 2 * 1024 * 1024;
    options.AddPolicy(
        PublicPageOutputCachePolicy.PolicyName,
        new PublicPageOutputCachePolicy(TimeSpan.FromSeconds(90)));
    options.AddPolicy(
        PublicPageOutputCachePolicy.SitemapPolicyName,
        new PublicPageOutputCachePolicy(TimeSpan.FromMinutes(30)));
});

// Behind a TLS-terminating proxy (Render/containers) the scheme and client IP arrive
// via X-Forwarded-* headers; without this, IsHttps, HSTS, and rate-limit keys are wrong.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // The hosting platform's proxy addresses are not statically known, so clear the
    // defaults and accept the header from the immediate upstream hop only.
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    options.ForwardLimit = 1;
});

// Configure data protection
builder.Services.AddDataProtection()
    .PersistKeysToDbContext<ApplicationDbContext>();

// Configure logging
builder.Host.UseSerilog((context, services, configuration) =>
    configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
);

// Register configuration settings
builder.Services.Configure<MatchPredictor.Domain.Models.PredictionSettings>(
    builder.Configuration.GetSection("PredictionSettings"));
builder.Services.Configure<MatchPredictor.Domain.Models.BetslipSettings>(
    builder.Configuration.GetSection(MatchPredictor.Domain.Models.BetslipSettings.SectionName));
builder.Services.PostConfigure<MatchPredictor.Domain.Models.BetslipSettings>(settings =>
    MatchPredictor.Infrastructure.Configuration.BetslipSettingsResolver.ApplyEnvironmentOverrides(
        settings, builder.Configuration));
builder.Services.Configure<MatchPredictor.Domain.Models.ProbabilityCalculatorSettings>(
    builder.Configuration.GetSection("ProbabilityCalculator"));

// Configure Hangfire
builder.Services.AddLogging();
builder.Services.AddSingleton<LogFailureAttribute>();
var hangfireInterfaceMap = builder.Services
    .Where(d => d.ServiceType.IsInterface && d.ImplementationType is not null)
    .GroupBy(d => d.ServiceType)
    .ToDictionary(g => g.Key, g => g.Last().ImplementationType!);
builder.Services.AddSingleton<IJobFilterProvider>(sp =>
    new DependencyInjectionFilterProvider(sp, hangfireInterfaceMap));

builder.Services.AddHangfire((_, config) =>
{
    config.UseSimpleAssemblyNameTypeSerializer()
        .UseRecommendedSerializerSettings()
        .UsePostgreSqlStorage(
            // ✅ NEW: Wrap the connection string in the bootstrapper action
            c => c.UseNpgsqlConnection(connectionString), 

            // KEEP: Your options remain exactly the same
            new PostgreSqlStorageOptions
            {
                SchemaName = "hangfire",
                QueuePollInterval = TimeSpan.FromSeconds(60),
                PrepareSchemaIfNecessary = true, 
                DistributedLockTimeout = TimeSpan.FromMinutes(1),
                TransactionSynchronisationTimeout = TimeSpan.FromMinutes(1)
            }
        );

    config.UseFilter(new AutomaticRetryAttribute { Attempts = 3 });
});

var hangfireWorkerCount = ResolveHangfireWorkerCount(builder.Configuration);
if (runtimeMode.RunBackgroundJobs && !skipStartupInitialization)
{
    builder.Services.AddHangfireServer(options =>
    {
        options.WorkerCount = hangfireWorkerCount;
    });
}

// Configure Kestrel
var port = Environment.GetEnvironmentVariable("PORT") ?? "10000";
builder.WebHost.ConfigureKestrel(serverOptions =>
{
    serverOptions.ListenAnyIP(int.Parse(port));
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var logger = services.GetRequiredService<ILogger<Program>>();
    var startupState = services.GetRequiredService<OperationalStartupState>();
    startupState.ConfigureRuntimeMode(
        runtimeMode.RunBackgroundJobs,
        runtimeMode.BrowserScrapingEnabled,
        runtimeMode.UseExternalCron);

    if (skipStartupInitialization)
    {
        logger.LogWarning("Skipping database and Hangfire initialization because SKIP_STARTUP_INITIALIZATION is enabled.");
        startupState.MarkDatabaseInitialized();
        startupState.MarkHangfireInitialized();
    }
    else
    {
    try
    {
        logger.LogInformation(
            "Runtime mode: background jobs {BackgroundJobsState}; browser scraping {BrowserScrapingState}; user tracking {UserTrackingState}; external cron {ExternalCronState}.",
            runtimeMode.RunBackgroundJobs ? "enabled" : "disabled",
            runtimeMode.BrowserScrapingEnabled ? "enabled" : "disabled",
            runtimeMode.UserTrackingEnabled ? "enabled" : "disabled",
            runtimeMode.UseExternalCron ? "enabled" : "disabled");
        if (runtimeMode.RunBackgroundJobs && !runtimeMode.BrowserScrapingEnabled)
        {
            logger.LogWarning(
                "Background jobs are enabled while browser scraping is disabled. Jobs that require Chrome-based scraping will fail until ENABLE_BROWSER_SCRAPING is turned on.");
        }

        // Step 1: Migrate application database
        var context = services.GetRequiredService<ApplicationDbContext>();
        await context.Database.MigrateAsync();
        logger.LogInformation("Database initialized successfully.");
        startupState.MarkDatabaseInitialized();
        
        // Step 2: Initialize Hangfire storage
        var storage = services.GetRequiredService<JobStorage>();
        
        // Force Hangfire to create its tables by accessing monitoring the API
        var monitoringApi = storage.GetMonitoringApi();
        var stats = monitoringApi.GetStatistics();
        
        logger.LogInformation("✅ Hangfire initialized - Servers: {StatsServers}, Jobs: {StatsRecurring}", stats.Servers, stats.Recurring);
        if (runtimeMode.RunBackgroundJobs)
        {
            logger.LogInformation("Configured Hangfire worker count: {WorkerCount}.", hangfireWorkerCount);
        }
        else
        {
            logger.LogInformation("Hangfire server startup is disabled for this service.");
        }
        startupState.MarkHangfireInitialized();
    }
    catch (Exception ex)
    {
        startupState.MarkInitializationFailed(ex.Message);
        logger.LogCritical(ex, "❌ Startup aborted because database or Hangfire initialization failed.");
        throw new InvalidOperationException("Application startup aborted because database initialization failed.", ex);
    }
    }
}

// Register recurring Hangfire jobs only on the worker service (unless external cron is enabled)
if (runtimeMode.RunBackgroundJobs && !skipStartupInitialization)
{
    using var scope = app.Services.CreateScope();
    var recurringJobs = scope.ServiceProvider.GetRequiredService<IRecurringJobManager>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    var startupState = scope.ServiceProvider.GetRequiredService<OperationalStartupState>();

    try
    {
        if (runtimeMode.UseExternalCron)
        {
            HangfireRecurringJobs.RemoveAll(recurringJobs, logger);
            startupState.MarkExternalCronEnabled();
            logger.LogInformation(
                "External cron mode enabled (USE_EXTERNAL_CRON=true). Hangfire recurring jobs cleared; schedule jobs via cron-job.org HTTP triggers.");
        }
        else
        {
            // Do not RemoveIfExists every active job first: that fights the previous
            // Railway/Render instance for hangfire.lock rows and can crash deploys.
            HangfireRecurringJobs.RemoveLegacy(recurringJobs, logger);
            HangfireRecurringJobs.Register(recurringJobs, logger, app.Configuration);
            startupState.MarkRecurringJobsRegistered();
            logger.LogInformation("Recurring jobs registered successfully (WAT timezone).");
        }
    }
    catch (Exception ex)
    {
        // Lock contention is soft-failed inside HangfireRecurringJobs; other failures still abort.
        startupState.MarkInitializationFailed(ex.Message);
        logger.LogCritical(ex, "Startup aborted because recurring Hangfire job registration failed.");
        throw;
    }
}
else
{
    using var scope = app.Services.CreateScope();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    logger.LogInformation("Skipping recurring Hangfire job registration because RUN_BACKGROUND_JOBS is disabled.");
}

// Auto-trigger initial data scraping only on the worker service
if (runtimeMode.RunBackgroundJobs && !skipStartupInitialization && !runtimeMode.UseExternalCron)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    
    try
    {
        var today = DateOnly.FromDateTime(DateTimeProvider.GetLocalTime());
        var hasTodayPredictions = await db.Predictions.AnyAsync(p => p.MatchLocalDate == today && p.IsCurrentRevision);
        
        if (!hasTodayPredictions)
        {
            var storage = scope.ServiceProvider.GetRequiredService<JobStorage>();
            var monitoringApi = storage.GetMonitoringApi();
            if (HangfireRecurringJobs.HasPendingStartupPipeline(monitoringApi))
            {
                logger.LogInformation("No predictions found for today, but a daily analysis/scrape/prediction job is already queued or processing. Skipping duplicate startup enqueue.");
            }
            else
            {
                logger.LogInformation("No predictions found for today. Queuing daily analysis followed by initial data scraping...");
                var backgroundJobs = scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>();
                var analysisJobId = backgroundJobs.Enqueue<IAnalyzerService>(service => service.RunDailyAnalysisAsync());
                backgroundJobs.ContinueJobWith<IAnalyzerService>(
                    analysisJobId,
                    service => service.ExtractDataAndSyncDatabaseAsync(),
                    JobContinuationOptions.OnlyOnSucceededState);
                logger.LogInformation("✅ Initial daily analysis and scraping jobs queued successfully.");
            }
        }
        else
        {
            logger.LogInformation("Predictions already exist for today. Skipping initial data scraping.");
        }
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "Could not check for existing predictions or trigger initial scraping.");
    }
}
else
{
    using var scope = app.Services.CreateScope();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    logger.LogInformation("Skipping startup analysis/scrape queue because RUN_BACKGROUND_JOBS is disabled.");
}

// Configure the HTTP request pipeline
app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

// Baseline security headers for all responses.
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    await next();
});

app.UseHttpsRedirection();
app.UseResponseCompression();

var staticFileContentTypes = new FileExtensionContentTypeProvider();
staticFileContentTypes.Mappings[".webmanifest"] = "application/manifest+json";

app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = staticFileContentTypes,
    OnPrepareResponse = ctx =>
    {
        if (string.Equals(ctx.File.Name, "service-worker.js", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            return;
        }

        if (string.Equals(ctx.File.Name, "robots.txt", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.CacheControl = "public, max-age=300";
            return;
        }

        // Cache versioned (?v=...) static assets aggressively at browser & Railway Edge CDN;
        // unversioned assets use 1-day cache with 7-day stale-while-revalidate.
        ctx.Context.Response.Headers.CacheControl = ctx.Context.Request.Query.ContainsKey("v")
            ? "public, max-age=604800, immutable"
            : "public, max-age=86400, stale-while-revalidate=604800";
    }
});
app.UseMiddleware<AdminUsageBasicAuthMiddleware>();
app.UseRouting();
app.UseRateLimiter();
if (runtimeMode.UserTrackingEnabled)
{
    app.UseMiddleware<UserTrackingMiddleware>();
}
else
{
    using var scope = app.Services.CreateScope();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    logger.LogInformation("Skipping user tracking middleware because ENABLE_USER_TRACKING is disabled.");
}

app.UseAuthorization();
app.UseOutputCache();

// Start Hangfire Server and Dashboard
if (!skipStartupInitialization)
{
    app.UseHangfireDashboard("/hangfire", new DashboardOptions
    {
        DashboardTitle = "Match Predictor Jobs",
        StatsPollingInterval = 5000,
        Authorization = app.Environment.IsDevelopment()
            ? new Hangfire.Dashboard.IDashboardAuthorizationFilter[] { new HangfireLocalRequestsOnlyFilter() }
            : new Hangfire.Dashboard.IDashboardAuthorizationFilter[]
            {
                new HangfireBasicAuthFilter(
                    builder.Configuration["Hangfire:Username"],
                    builder.Configuration["Hangfire:Password"])
            }
    });
}

app.MapRazorPages();
app.MapControllers();
app.MapHealthChecks("/health");

app.MapGet("/sitemap.xml", async (
    ApplicationDbContext dbContext,
    IGuideContentService guideService,
    HttpContext context) =>
{
    var origin = "https://matchpredictor.dev";
    var urls = new List<(string Loc, string ChangeFreq, string Priority, string? LastMod)>
    {
        ($"{origin}/", "daily", "1.0", null),
        ($"{origin}/betslips", "daily", "0.9", null),
        ($"{origin}/results", "daily", "0.9", null),
        ($"{origin}/guides", "weekly", "0.9", "2026-12-29"),
        ($"{origin}/tools", "monthly", "0.9", "2026-12-29"),
        ($"{origin}/tools/poisson-calculator", "monthly", "0.9", "2026-12-29"),
        ($"{origin}/tools/fair-odds-calculator", "monthly", "0.9", "2026-12-29"),
        ($"{origin}/tools/calibration-calculator", "monthly", "0.9", "2026-12-29"),
        ($"{origin}/predictions/btts", "daily", "0.8", null),
        ($"{origin}/predictions/straightwin", "daily", "0.8", null),
        ($"{origin}/predictions/over15", "daily", "0.8", null),
        ($"{origin}/predictions/over05ht", "daily", "0.8", null),
        ($"{origin}/predictions/over2", "daily", "0.8", null),
        ($"{origin}/predictions/under2", "daily", "0.8", null),
        ($"{origin}/predictions/doublechance", "daily", "0.8", null),
        ($"{origin}/predictions/draw", "daily", "0.8", null),
        ($"{origin}/about", "monthly", "0.7", "2026-12-29"),
        ($"{origin}/methodology", "monthly", "0.7", "2026-12-29"),
        ($"{origin}/faq", "monthly", "0.6", "2026-12-29"),
        ($"{origin}/contact", "monthly", "0.5", "2026-12-10"),
        ($"{origin}/terms", "yearly", "0.4", "2026-12-29"),
        ($"{origin}/privacy", "yearly", "0.4", "2026-12-29")
    };

    var seenSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    try
    {
        var publishedEditorial = await dbContext.EditorialArticles
            .AsNoTracking()
            .Where(a => a.IsPublished)
            .OrderByDescending(a => a.PublishedAtUtc)
            .Select(a => new { a.Slug, a.UpdatedAtUtc, a.PublishedAtUtc })
            .ToListAsync();

        if (publishedEditorial.Count > 0)
        {
            var latestEditorialDate = publishedEditorial
                .Max(a => a.UpdatedAtUtc > a.PublishedAtUtc ? a.UpdatedAtUtc : a.PublishedAtUtc)
                .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            urls[3] = ($"{origin}/guides", "weekly", "0.9", latestEditorialDate);
        }

        foreach (var article in publishedEditorial)
        {
            if (seenSlugs.Add(article.Slug))
            {
                var lastMod = (article.UpdatedAtUtc > article.PublishedAtUtc ? article.UpdatedAtUtc : article.PublishedAtUtc)
                    .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                urls.Add(($"{origin}/guides/{article.Slug}", "monthly", "0.8", lastMod));
            }
        }
    }
    catch
    {
        // Graceful fallback to static evergreen guides if editorial table is unavailable.
    }

    foreach (var guide in guideService.GetAllGuides())
    {
        if (seenSlugs.Add(guide.Slug))
        {
            urls.Add(($"{origin}/guides/{guide.Slug}", "monthly", "0.8", guide.PublishedIsoDate));
        }
    }

    var xml = new System.Text.StringBuilder();
    xml.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
    xml.AppendLine("<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">");
    foreach (var (loc, changeFreq, priority, lastMod) in urls)
    {
        xml.AppendLine("  <url>");
        xml.AppendLine($"    <loc>{System.Security.SecurityElement.Escape(loc)}</loc>");
        if (!string.IsNullOrWhiteSpace(lastMod))
        {
            xml.AppendLine($"    <lastmod>{lastMod}</lastmod>");
        }
        xml.AppendLine($"    <changefreq>{changeFreq}</changefreq>");
        xml.AppendLine($"    <priority>{priority}</priority>");
        xml.AppendLine("  </url>");
    }
    xml.AppendLine("</urlset>");

    return Results.Content(xml.ToString(), "application/xml; charset=utf-8");
}).CacheOutput(PublicPageOutputCachePolicy.SitemapPolicyName);

app.Run();

static int ResolveHangfireWorkerCount(IConfiguration configuration)
{
    var configuredWorkerCount = configuration.GetValue<int?>("Hangfire:WorkerCount");
    if (configuredWorkerCount is > 0)
    {
        return configuredWorkerCount.Value;
    }

    var runningOnRailway =
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RAILWAY_ENVIRONMENT")) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RAILWAY_PROJECT_ID")) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RAILWAY_SERVICE_ID"));

    var runningOnRender =
        string.Equals(Environment.GetEnvironmentVariable("RENDER"), "true", StringComparison.OrdinalIgnoreCase) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RENDER_SERVICE_ID"));

    if (runningOnRailway || runningOnRender)
    {
        return 1;
    }

    return Math.Max(1, Math.Min(2, Environment.ProcessorCount));
}
