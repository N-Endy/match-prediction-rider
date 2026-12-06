using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Configuration;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

namespace MatchPredictor.Infrastructure.Services;

/// <summary>
/// SportyBet booking service using the internal HTTP API (no Selenium/Chrome needed).
/// 
/// Flow:
///   1. Fetch today's fixtures from SportyBet to map team names → SportyBet event/outcome IDs
///   2. POST the collected outcome IDs to /api/ng/orders/share → get booking code
/// 
/// This is ~100x faster than Selenium and uses no additional RAM.
/// No login required for booking code generation.
/// </summary>
public class SportyBetBookingService : ISportyBetBookingService, ISourceMarketPricingService
{
    private const string PricingClientName = "SportyBetPricing";
    private const string BookingClientName = "SportyBetBooking";
    private const int DefaultPricingPageSize = 100;
    private const int DefaultBookingPageSize = 100;
    private const int DefaultPricingMaxPages = 10;
    private const int DefaultPricingMaxLivePagesPerCall = 1;
    private const int DefaultBookingMaxPages = 10;
    private const int DefaultPageRetryAttempts = 2;
    private const int DefaultPageDelayMs = 450;
    private const int DefaultRetryDelayMs = 600;
    private const int DefaultRateLimitCooldownSeconds = 90;
    private const int SportyBetRateLimitBizCode = 19411;
    private const string RateLimitCooldownCacheKey = "sportybet_ratelimit_until";
    private const double MinimumDirectionalTeamScore = 0.72;
    private const double MinimumConfidentMatchScore = 1.48;
    private const double AmbiguousScoreGap = 0.12;
    private static readonly TimeSpan TightKickoffWindow = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan LooseKickoffWindow = TimeSpan.FromMinutes(90);
    private static readonly TimeSpan MaximumKickoffWindow = TimeSpan.FromHours(6);
    private static readonly TimeSpan FullFixtureCacheTtl = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan PageFixtureCacheTtl = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan SportListCacheTtl = TimeSpan.FromMinutes(45);
    private static readonly TimeSpan BackupFixtureCacheTtl = TimeSpan.FromHours(6);
    private const string SportListCacheKey = "sportybet_sportlist_v1";
    private static readonly Regex NonWordRegex = new("[^a-z0-9]+", RegexOptions.Compiled);
    private static readonly HashSet<string> TeamNoiseWords =
    [
        "fc", "cf", "sc", "afc", "club", "the", "de", "da", "do", "cd", "ud", "ac", "as", "fk", "sk", "nk", "if", "bk"
    ];
    private static readonly HashSet<string> LeagueNoiseWords =
    [
        "league", "division", "group", "round", "stage", "play", "offs"
    ];
    private static readonly Dictionary<string, string> TokenSynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["psg"] = "paris saint germain",
        ["utd"] = "united",
        ["st"] = "saint",
        ["ii"] = "reserve",
        ["iii"] = "reserve3",
        ["b"] = "reserve",
        ["res"] = "reserve",
        ["reserves"] = "reserve",
        ["ladies"] = "women",
        ["fem"] = "women"
    };

    private readonly IConfiguration _configuration;
    private readonly ILogger<SportyBetBookingService> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IDistributedCache _cache;
    private readonly ApplicationDbContext _dbContext;

    // Values read from appsettings SportyBet section

    public SportyBetBookingService(
        IConfiguration configuration,
        ILogger<SportyBetBookingService> logger,
        IHttpClientFactory httpClientFactory,
        IDistributedCache cache,
        ApplicationDbContext dbContext)
    {
        _configuration = configuration;
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _dbContext = dbContext;
    }

    public async Task<BookingResult> BookGamesAsync(List<BookingSelection> selections)
    {
        if (selections.Count == 0)
            return new BookingResult { Success = false, Message = "No games selected." };

        var enableBooking = _configuration.IsBookingEnabled(defaultValue: true);
        if (!enableBooking)
        {
            _logger.LogInformation("SportyBet booking is disabled via configuration (SportyBet:EnableBooking=false). Set ENABLE_BOOKING=true to enable.");
            return new BookingResult
            {
                Success = false,
                Message = "Booking code generation is currently disabled."
            };
        }

        var baseUrl = _configuration["SportyBet:BaseUrl"] ?? "https://www.sportybet.com";
        var soccerSportId = _configuration["SportyBet:SoccerSportId"] ?? "sr:sport:1";
        var market1X2 = _configuration["SportyBet:Market1X2"] ?? "1";
        var todayLocalDate = DateTimeProvider.GetLocalDate();

        try
        {
            _logger.LogInformation("Searching SportyBet API for {Count} selections...", selections.Count);
            var canonicalSelections = await BuildCanonicalSelectionsAsync(selections, CancellationToken.None);
            var matchableSelections = canonicalSelections
                .Where(selection => !selection.MatchLocalDate.HasValue || selection.MatchLocalDate.Value == todayLocalDate)
                .ToList();
            var warnings = canonicalSelections
                .Where(selection => selection.MatchLocalDate.HasValue && selection.MatchLocalDate.Value != todayLocalDate)
                .Select(selection => BuildSelectionWarning(selection, BookingSelectionMatchStatus.OutsideTodayWindow))
                .ToList();

            foreach (var skippedSelection in canonicalSelections.Except(matchableSelections))
            {
                _logger.LogInformation(
                    "Skipping SportyBet booking for {SelectionLabel} because it falls outside today's SportyBet card.",
                    skippedSelection.SelectionLabel);
            }

            if (matchableSelections.Count == 0)
            {
                return BuildBookingFailureResult(
                    "All selected matches fall outside today's SportyBet card.",
                    bookedCount: 0,
                    totalSelections: selections.Count,
                    warnings);
            }

            // Step 1: Fetch today's fixtures from SportyBet to get outcome IDs
            var fixtureMap = await FetchTodayFixturesAsync(
                baseUrl,
                soccerSportId,
                market1X2,
                CancellationToken.None,
                useBookingClient: true,
                targetedSelections: matchableSelections);
            if (fixtureMap.Count == 0)
            {
                _logger.LogWarning("Could not fetch fixtures from SportyBet API.");
                var cooldownRemaining = await GetRateLimitCooldownRemainingAsync(CancellationToken.None);
                var errorMessage = cooldownRemaining.HasValue
                    ? "SportyBet is temporarily rate-limiting fixture lookups. Please try again in about a minute."
                    : "Could not fetch today's fixtures from SportyBet.";
                return BuildBookingFailureResult(
                    errorMessage,
                    bookedCount: 0,
                    totalSelections: selections.Count,
                    warnings);
            }

            _logger.LogInformation("Fetched {Count} fixtures from SportyBet.", fixtureMap.Count);

            // Step 2: Match each selection to a SportyBet fixture and get the right outcome
            var selectedOutcomes = new List<SportyBetOutcome>();
            var unresolvedSelections = new List<BookingUnresolvedSelection>();

            foreach (var selection in matchableSelections)
            {
                var resolution = ResolveSelection(fixtureMap, selection);
                if (resolution.Outcome is not null)
                {
                    selectedOutcomes.Add(resolution.Outcome);
                    _logger.LogInformation("Matched: {Home} vs {Away} → outcomeId={OutcomeId}",
                        selection.HomeTeam, selection.AwayTeam, resolution.Outcome.OutcomeId);
                }
                else
                {
                    var warning = BuildSelectionWarning(selection, resolution.Status, resolution.MatchedFixture);
                    warnings.Add(warning);
                    var unresolved = BuildUnresolvedSelection(selection, resolution, warning);
                    if (unresolved is not null)
                    {
                        unresolvedSelections.Add(unresolved);
                    }
                    if (resolution.MatchedFixture is not null)
                    {
                        _logger.LogWarning(
                            "SportyBet booking skipped for {SelectionLabel}. Reason: {Reason}. Closest candidate: {FixtureHome} vs {FixtureAway} ({League}, {KickoffUtc}).",
                            selection.SelectionLabel,
                            resolution.Status,
                            resolution.MatchedFixture.HomeTeam,
                            resolution.MatchedFixture.AwayTeam,
                            resolution.MatchedFixture.League,
                            resolution.MatchedFixture.MatchTimeUtc);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "SportyBet booking skipped for {SelectionLabel}. Reason: {Reason}",
                            selection.SelectionLabel,
                            resolution.Status);
                    }
                }
            }

            if (selectedOutcomes.Count == 0)
            {
                return BuildBookingFailureResult(
                    "None of the selected matches could be booked on SportyBet today.",
                    bookedCount: 0,
                    totalSelections: selections.Count,
                    warnings,
                    unresolvedSelections);
            }

            // Step 3: Create booking code via API
            var (bookingCode, bookingUrl) = await CreateBookingCodeAsync(selectedOutcomes, baseUrl);
            var skippedCount = selections.Count - selectedOutcomes.Count;

            if (!string.IsNullOrEmpty(bookingCode))
            {
                return new BookingResult
                {
                    Success = true,
                    BookingCode = bookingCode,
                    BookingUrl = !string.IsNullOrWhiteSpace(bookingUrl)
                        ? bookingUrl
                        : $"{baseUrl.TrimEnd('/')}/ng/?shareCode={bookingCode}",
                    Message = skippedCount > 0
                        ? $"Booked {selectedOutcomes.Count}/{selections.Count} games. The skipped picks are listed below."
                        : $"Booked {selectedOutcomes.Count}/{selections.Count} games.",
                    BookedCount = selectedOutcomes.Count,
                    SkippedCount = skippedCount,
                    Warnings = warnings,
                    UnresolvedSelections = unresolvedSelections
                };
            }

            return BuildBookingFailureResult(
                $"Found {selectedOutcomes.Count} matches but could not generate a SportyBet booking code.",
                bookedCount: selectedOutcomes.Count,
                totalSelections: selections.Count,
                warnings,
                unresolvedSelections);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during SportyBet booking via API.");
            return new BookingResult
            {
                Success = false,
                Message = "Booking failed due to an internal error. Please try again later.",
                BookedCount = 0,
                SkippedCount = selections.Count
            };
        }
    }

    public Task<IReadOnlyList<SourceMarketFixture>> GetTodaySourceMarketFixturesAsync(CancellationToken ct = default)
    {
        return GetSourceMarketFixturesForDateAsync(DateTimeProvider.GetLocalDate(), ct);
    }

    public async Task<int> WarmUpTodayFixturesCacheAsync(CancellationToken ct = default)
    {
        var fixtures = await GetTodaySourceMarketFixturesAsync(ct);
        _logger.LogInformation(
            "SportyBet cache warm-up cycle complete: {FixtureCount} fixture(s) currently cached for today.",
            fixtures.Count);
        return fixtures.Count;
    }

    public async Task<IReadOnlyList<SourceMarketFixture>> GetSourceMarketFixturesForDateAsync(
        DateOnly targetLocalDate,
        CancellationToken ct = default)
    {
        var baseUrl = _configuration["SportyBet:BaseUrl"] ?? "https://www.sportybet.com";
        var soccerSportId = _configuration["SportyBet:SoccerSportId"] ?? "sr:sport:1";
        var market1X2 = _configuration["SportyBet:Market1X2"] ?? "1";

        var todayLocalDate = DateTimeProvider.GetLocalDate();
        if (targetLocalDate < todayLocalDate)
        {
            return [];
        }

        var fixtures = targetLocalDate == todayLocalDate
            ? await FetchTodayFixturesAsync(baseUrl, soccerSportId, market1X2, ct, useBookingClient: false)
            : await FetchUpcomingFixturesForDateAsync(baseUrl, soccerSportId, market1X2, targetLocalDate, ct);

        return fixtures.Select(fixture =>
        {
            var dc1XOdds = fixture.DoubleChance1XOdds ??
                (fixture.HomeOdds > 1 && fixture.DrawOdds > 1 ? Math.Round(1.0 / (1.0 / fixture.HomeOdds.Value + 1.0 / fixture.DrawOdds.Value), 2) : (double?)null);
            var dcX2Odds = fixture.DoubleChanceX2Odds ??
                (fixture.DrawOdds > 1 && fixture.AwayOdds > 1 ? Math.Round(1.0 / (1.0 / fixture.DrawOdds.Value + 1.0 / fixture.AwayOdds.Value), 2) : (double?)null);
            var dc12Odds = fixture.DoubleChance12Odds ??
                (fixture.HomeOdds > 1 && fixture.AwayOdds > 1 ? Math.Round(1.0 / (1.0 / fixture.HomeOdds.Value + 1.0 / fixture.AwayOdds.Value), 2) : (double?)null);

            return new SourceMarketFixture
            {
                EventId = fixture.EventId,
                League = fixture.League,
                HomeTeam = fixture.HomeTeam,
                AwayTeam = fixture.AwayTeam,
                MatchTimeUtc = fixture.MatchTimeUtc,
                HomeWinProbability = fixture.HomeProbability,
                HomeWinOdds = fixture.HomeOdds,
                DrawProbability = fixture.DrawProbability,
                DrawOdds = fixture.DrawOdds,
                AwayWinProbability = fixture.AwayProbability,
                AwayWinOdds = fixture.AwayOdds,
                Over25Probability = fixture.Over25Probability,
                Over25Odds = fixture.Over25Odds,
                Under25Probability = fixture.Under25Probability,
                Under25Odds = fixture.Under25Odds,
                BttsYesProbability = fixture.BttsYesProbability,
                BttsYesOdds = fixture.BttsYesOdds,
                BttsNoProbability = fixture.BttsNoProbability,
                BttsNoOdds = fixture.BttsNoOdds,
                Over15Probability = fixture.Over15Probability,
                Over15Odds = fixture.Over15Odds,
                Under15Probability = fixture.Under15Probability,
                Under15Odds = fixture.Under15Odds,
                DoubleChance1XProbability = fixture.DoubleChance1XProbability,
                DoubleChance1XOdds = dc1XOdds,
                DoubleChanceX2Probability = fixture.DoubleChanceX2Probability,
                DoubleChanceX2Odds = dcX2Odds,
                DoubleChance12Probability = fixture.DoubleChance12Probability,
                DoubleChance12Odds = dc12Odds,
                Over05HtProbability = fixture.Over05HtProbability,
                Over05HtOdds = fixture.Over05HtOdds,
                Under05HtProbability = fixture.Under05HtProbability,
                Under05HtOdds = fixture.Under05HtOdds
            };
        }).ToList();
    }

    /// <summary>
    /// Fetches football fixtures for a future local date. SportyBet's upcoming-events API
    /// returns multi-day cards when <c>todayGames</c> is omitted, so we page through and
    /// filter to the requested local date.
    /// </summary>
    private async Task<List<SportyBetFixture>> FetchUpcomingFixturesForDateAsync(
        string baseUrl,
        string soccerSportId,
        string market1X2,
        DateOnly targetLocalDate,
        CancellationToken ct)
    {
        var fixtures = await FetchTodayFixturesAsync(
            baseUrl,
            soccerSportId,
            market1X2,
            ct,
            useBookingClient: false,
            targetedSelections: null,
            todayGamesOnly: false,
            cacheKeySuffix: targetLocalDate.ToString("yyyyMMdd"));

        return fixtures
            .Where(fixture => fixture.MatchTimeUtc.HasValue &&
                              DateTimeProvider.ConvertUtcToLocalDate(fixture.MatchTimeUtc.Value) == targetLocalDate)
            .ToList();
    }

    /// <summary>
    /// Fetches today's football fixtures from SportyBet and returns a flat list indexed by fixture.
    /// </summary>
    private async Task<List<SportyBetFixture>> FetchTodayFixturesAsync(
        string baseUrl,
        string soccerSportId,
        string market1X2,
        CancellationToken ct,
        bool useBookingClient,
        IReadOnlyCollection<ResolvedBookingSelection>? targetedSelections = null,
        bool todayGamesOnly = true,
        string? cacheKeySuffix = null)
    {
        var cacheKey = $"sportybet_fixtures_v2_{cacheKeySuffix ?? DateTime.UtcNow.ToString("yyyyMMdd")}";
        var backupCacheKey = $"{cacheKey}_backup";
        var cachedData = await ReadCacheAsync(cacheKey, FullFixtureCacheTtl, ct, usePersistentFallback: true);

        if (!string.IsNullOrEmpty(cachedData))
        {
            var cachedFixtures = JsonSerializer.Deserialize<List<SportyBetFixture>>(cachedData) ?? new List<SportyBetFixture>();
            var deduplicatedCachedFixtures = DeduplicateFixturesByEventId(cachedFixtures);
            if (targetedSelections is null || CanResolveSelections(deduplicatedCachedFixtures, targetedSelections))
            {
                _logger.LogInformation("Returning SportyBet fixtures from cache ({Count} fixtures).", deduplicatedCachedFixtures.Count);
                return deduplicatedCachedFixtures;
            }

            _logger.LogInformation("Cache did not cover all targeted SportyBet booking selections. Continuing with live fetch.");
        }

        var fixturesByEventId = new Dictionary<string, SportyBetFixture>(StringComparer.Ordinal);
        var client = CreateHttpClient(useBookingClient ? BookingClientName : PricingClientName);
        var pageSize = ResolvePageSize(useBookingClient);
        var maxPages = ResolveMaxPages(useBookingClient);
        var pricingMaxLivePagesPerCall = ResolvePricingMaxLivePagesPerCall();
        var pageRetryAttempts = ResolvePageRetryAttempts();
        var pageDelayMs = ResolvePageDelayMs();
        var retryDelayMs = ResolveRetryDelayMs();
        var rateLimitCooldownSeconds = ResolveRateLimitCooldownSeconds();
        var paginationAbortedByMissingData = false;
        var paginationStoppedAtBudget = false;
        var hitRateLimit = false;
        int? reportedTotalNum = null;
        var cachedPageNumbers = new HashSet<int>();
        var totalNumCacheKey = $"{cacheKey}_total";

        // Rehydrate any individually cached pages so a subsequent call after a 19411 rate limit
        // or a 1-page pricing budget skips already-fetched pages (e.g. Page 1) and resumes at Page 2+.
        try
        {
            var cachedTotalRaw = await ReadCacheAsync(totalNumCacheKey, PageFixtureCacheTtl, ct, usePersistentFallback: true);
            if (int.TryParse(cachedTotalRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cachedTotal) && cachedTotal > 0)
            {
                reportedTotalNum = cachedTotal;
            }

            for (var p = 1; p <= maxPages; p++)
            {
                var pageCacheRaw = await ReadCacheAsync($"{cacheKey}_p{p}", PageFixtureCacheTtl, ct, usePersistentFallback: true);
                if (string.IsNullOrWhiteSpace(pageCacheRaw))
                {
                    continue;
                }

                var pageFixtures = JsonSerializer.Deserialize<List<SportyBetFixture>>(pageCacheRaw) ?? [];
                foreach (var fixture in pageFixtures)
                {
                    fixturesByEventId[fixture.EventId] = fixture;
                }

                cachedPageNumbers.Add(p);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read per-page SportyBet cache. Proceeding with live fetch.");
        }

        List<SportyBetFixture> backupFixtures = [];
        try
        {
            var backupCachedData = await ReadCacheAsync(backupCacheKey, BackupFixtureCacheTtl, ct, usePersistentFallback: true);
            if (!string.IsNullOrWhiteSpace(backupCachedData))
            {
                backupFixtures = DeduplicateFixturesByEventId(
                    JsonSerializer.Deserialize<List<SportyBetFixture>>(backupCachedData) ?? []);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read SportyBet fixture backup cache.");
        }

        var cachedLookupByEventId = new Dictionary<string, SportyBetFixture>(StringComparer.Ordinal);
        foreach (var backup in backupFixtures)
        {
            cachedLookupByEventId[backup.EventId] = backup;
        }
        foreach (var liveCached in fixturesByEventId.Values)
        {
            cachedLookupByEventId[liveCached.EventId] = liveCached;
        }

        if (targetedSelections is { Count: > 0 } && cachedLookupByEventId.Count > 0)
        {
            var preloaded = cachedLookupByEventId.Values.ToList();
            if (CanResolveSelections(preloaded, targetedSelections))
            {
                _logger.LogInformation("Resolved all {SelectionCount} booking selections from cached SportyBet fixtures ({FixtureCount} fixtures, {PageCount} cached page(s)).",
                    targetedSelections.Count, preloaded.Count, cachedPageNumbers.Count);
                return preloaded;
            }
        }

        if (cachedPageNumbers.Count > 0)
        {
            var preloaded = fixturesByEventId.Values.ToList();
            if (reportedTotalNum.HasValue && preloaded.Count >= reportedTotalNum.Value)
            {
                _logger.LogInformation("Returning complete SportyBet card from {PageCount} cached page(s) ({FixtureCount}/{TotalNum} fixtures).",
                    cachedPageNumbers.Count, preloaded.Count, reportedTotalNum.Value);
                return preloaded;
            }
        }

        // Honor shared 19411 rate-limit cooldown so we do not extend SportyBet's timeout window.
        var inRateLimitCooldown = false;
        var remainingCooldown = await GetRateLimitCooldownRemainingAsync(ct);
        if (remainingCooldown.HasValue)
        {
            inRateLimitCooldown = true;
            paginationAbortedByMissingData = true;
            _logger.LogWarning(
                "Skipping live SportyBet fixture fetch while rate-limit cooldown is active ({RemainingSeconds:F0}s remaining).",
                remainingCooldown.Value.TotalSeconds);
        }

        // Booking-first targeted lookup: SportyBet's factsCenter enforces tight burst rate limits
        // (bizCode 19411) on datacenter IPs, rejecting a 2nd consecutive pcUpcomingEvents page.
        // Calling sportList (not rate-limited) + a single targeted POST pcEvents for the exact
        // selected tournaments resolves Page 1..N matches in 1 compact (~20-90 KB) request instead
        // of burning the single allowed request on a 1 MB Page 1 dump.
        var shouldRunUpcomingPagination = true;
        if (useBookingClient && targetedSelections is { Count: > 0 } && !inRateLimitCooldown)
        {
            var unresolvedBeforeLive = targetedSelections
                .Where(selection => ResolveSelectionCore(cachedLookupByEventId.Values.ToList(), selection).Status != BookingSelectionMatchStatus.Matched)
                .ToList();
            if (unresolvedBeforeLive.Count > 0)
            {
                var targetedResult = await FetchTargetedTournamentFixturesAsync(
                    client,
                    baseUrl,
                    soccerSportId,
                    market1X2,
                    unresolvedBeforeLive,
                    rateLimitCooldownSeconds,
                    ct);

                if (targetedResult.HitRateLimit)
                {
                    hitRateLimit = true;
                    inRateLimitCooldown = true;
                    paginationAbortedByMissingData = true;
                    shouldRunUpcomingPagination = false;
                }
                else
                {
                    if (targetedResult.Fixtures.Count > 0)
                    {
                        foreach (var fixture in targetedResult.Fixtures)
                        {
                            fixturesByEventId[fixture.EventId] = fixture;
                            cachedLookupByEventId[fixture.EventId] = fixture;
                        }

                        await WriteCacheAsync(
                            backupCacheKey,
                            JsonSerializer.Serialize(cachedLookupByEventId.Values.ToList()),
                            BackupFixtureCacheTtl,
                            ct,
                            persistToDb: true);
                    }

                    var stillUnresolved = targetedSelections
                        .Where(selection => ResolveSelectionCore(cachedLookupByEventId.Values.ToList(), selection).Status != BookingSelectionMatchStatus.Matched)
                        .ToList();

                    if (stillUnresolved.Count == 0)
                    {
                        shouldRunUpcomingPagination = false;
                        _logger.LogInformation(
                            "Resolved all {SelectionCount} booking selections via targeted SportyBet pcEvents lookup without pcUpcomingEvents pagination.",
                            targetedSelections.Count);
                    }
                    else if (targetedResult.MadePcEventsRequest &&
                             stillUnresolved.All(selection => targetedResult.CoveredSelections.Contains(selection)))
                    {
                        shouldRunUpcomingPagination = false;
                        _logger.LogInformation(
                            "Skipping pcUpcomingEvents after targeted pcEvents already queried all matched tournament(s) for {UnresolvedCount} remaining selection(s).",
                            stillUnresolved.Count);
                    }
                }
            }
        }

        var liveRequestsMade = 0;
        var livePagesSucceededThisCall = 0;

        // Paginate — SportyBet uses pageNum (not pageIndex), todayGames=true, timeline=2.9
        for (int page = 1; page <= maxPages && !inRateLimitCooldown && shouldRunUpcomingPagination; page++)
        {
            if (cachedPageNumbers.Contains(page))
            {
                continue;
            }

            if (liveRequestsMade > 0 && pageDelayMs > 0)
            {
                await Task.Delay(pageDelayMs, ct);
            }

            try
            {
                JsonDocument? doc = null;
                var pageFetched = false;

                for (var attempt = 1; attempt <= pageRetryAttempts; attempt++)
                {
                    liveRequestsMade++;
                    var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    // Request multiple markets: 1 (1X2), 10 (Double Chance), 18 (Over/Under), 29 (GG/NG / BTTS), 68 (1st Half Over/Under)
                    var marketFirstHalfTotal = _configuration["SportyBet:MarketFirstHalfTotal"] ?? "68";
                    var url = $"{baseUrl}/api/ng/factsCenter/pcUpcomingEvents" +
                               $"?sportId={Uri.EscapeDataString(soccerSportId)}" +
                               $"&marketId={Uri.EscapeDataString(market1X2)},10,18,29,{Uri.EscapeDataString(marketFirstHalfTotal)}" +
                               $"&pageSize={pageSize}&pageNum={page}" +
                               (todayGamesOnly ? "&todayGames=true&timeline=2.9" : string.Empty) +
                               $"&_t={timestamp}";

                    _logger.LogInformation("SportyBet API GET: {Url}", url);

                    var response = await client.GetAsync(url, ct);
                    var responseBody = await response.Content.ReadAsStringAsync(ct);

                    if (!response.IsSuccessStatusCode)
                    {
                        _logger.LogWarning("SportyBet page {Page} (attempt {Attempt}/{MaxAttempts}) returned {Status}. Body: {Body}",
                            page, attempt, pageRetryAttempts, response.StatusCode, responseBody[..Math.Min(500, responseBody.Length)]);
                        if (attempt < pageRetryAttempts && retryDelayMs > 0)
                        {
                            await Task.Delay(retryDelayMs * attempt, ct);
                        }
                        continue;
                    }

                    _logger.LogInformation("SportyBet response: {Length} chars", responseBody.Length);

                    doc?.Dispose();
                    doc = JsonDocument.Parse(responseBody);
                    if (doc.RootElement.TryGetProperty("data", out _))
                    {
                        pageFetched = true;
                        break;
                    }

                    if (IsSportyBetRateLimitResponse(doc.RootElement, responseBody))
                    {
                        hitRateLimit = true;
                        _logger.LogWarning(
                            "SportyBet page {Page} hit rate limit (bizCode 19411). Stopping immediately without retrying to avoid extending cooldown. Body: {Body}",
                            page,
                            responseBody[..Math.Min(300, responseBody.Length)]);
                        await RecordRateLimitCooldownAsync(rateLimitCooldownSeconds, ct);
                        break;
                    }

                    _logger.LogWarning(
                        "SportyBet page {Page} (attempt {Attempt}/{MaxAttempts}) response has no 'data' property. Body: {Body}",
                        page,
                        attempt,
                        pageRetryAttempts,
                        responseBody[..Math.Min(300, responseBody.Length)]);

                    if (attempt < pageRetryAttempts && retryDelayMs > 0)
                    {
                        await Task.Delay(retryDelayMs * attempt, ct);
                    }
                }

                if (!pageFetched || doc is null)
                {
                    paginationAbortedByMissingData = true;
                    doc?.Dispose();
                    break;
                }

                using var pageDoc = doc;
                var data = pageDoc.RootElement.GetProperty("data");

                if (data.TryGetProperty("totalNum", out var totalNumElement) && totalNumElement.TryGetInt32(out var totalNum) && totalNum >= 0)
                {
                    reportedTotalNum = totalNum;
                    if (totalNum > 0)
                    {
                        await WriteCacheAsync(
                            totalNumCacheKey,
                            totalNum.ToString(CultureInfo.InvariantCulture),
                            PageFixtureCacheTtl,
                            ct,
                            persistToDb: true);
                    }
                }

                // SportyBet nests events inside data.tournaments[].events[]
                if (!data.TryGetProperty("tournaments", out var tournaments))
                {
                    _logger.LogWarning("SportyBet 'data' has no 'tournaments' property.");
                    break;
                }

                var tournamentCount = 0;
                var pageFixturesParsed = new List<SportyBetFixture>();
                foreach (var tournament in tournaments.EnumerateArray())
                {
                    tournamentCount++;
                    if (!tournament.TryGetProperty("events", out var events)) continue;

                    foreach (var ev in events.EnumerateArray())
                    {
                        var parsedFixture = TryParseFixtureEvent(ev, market1X2);
                        if (parsedFixture is not null && !string.IsNullOrWhiteSpace(parsedFixture.EventId))
                        {
                            fixturesByEventId[parsedFixture.EventId] = parsedFixture;
                            cachedLookupByEventId[parsedFixture.EventId] = parsedFixture;
                            pageFixturesParsed.Add(parsedFixture);
                        }
                    }
                }

                livePagesSucceededThisCall++;

                if (pageFixturesParsed.Count > 0)
                {
                    await WriteCacheAsync(
                        $"{cacheKey}_p{page}",
                        JsonSerializer.Serialize(pageFixturesParsed),
                        PageFixtureCacheTtl,
                        ct,
                        persistToDb: true);
                }

                var fixtures = cachedLookupByEventId.Values.ToList();
                _logger.LogInformation("SportyBet page {Page}: {Tournaments} tournaments, {Fixtures} fixtures parsed.",
                    page, tournamentCount, fixturesByEventId.Count);

                if (targetedSelections is { Count: > 0 } && CanResolveSelections(fixtures, targetedSelections))
                {
                    _logger.LogInformation(
                        "Resolved all {SelectionCount} booking selections from SportyBet after page {Page}.",
                        targetedSelections.Count,
                        page);
                    break;
                }

                // If no tournaments or we already reached the reported total, we're done
                if (tournamentCount == 0) break;
                if (reportedTotalNum.HasValue && reportedTotalNum.Value > 0 && fixturesByEventId.Count >= reportedTotalNum.Value) break;

                // Background pricing jobs fetch at most N uncached pages per cycle (default 1)
                // so they assemble the full card across scheduled ticks without triggering 19411
                // rate limits on Railway's shared egress IP.
                if (!useBookingClient && page < maxPages && livePagesSucceededThisCall >= pricingMaxLivePagesPerCall)
                {
                    paginationStoppedAtBudget = true;
                    _logger.LogInformation(
                        "Paused background SportyBet pagination after {LivePages} live page(s) ({Fixtures} cached fixtures) to avoid 19411 rate limits; next cycle will resume at page {NextPage}.",
                        livePagesSucceededThisCall,
                        fixturesByEventId.Count,
                        page + 1);
                    break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error fetching SportyBet fixtures page {Page}", page);
                paginationAbortedByMissingData = true;
                break;
            }
        }

        var deduplicatedFixtures = fixturesByEventId.Values.ToList();
        if (deduplicatedFixtures.Count > 0)
        {
            // If pagination was cut short or we used targeted booking lookups, preserve any
            // additional cached pages/tournaments from the backup cache while letting fresh fixtures win.
            if ((paginationAbortedByMissingData || paginationStoppedAtBudget || useBookingClient) &&
                backupFixtures.Count > 0)
            {
                var merged = new Dictionary<string, SportyBetFixture>(StringComparer.Ordinal);
                foreach (var backup in backupFixtures)
                {
                    merged[backup.EventId] = backup;
                }

                foreach (var live in deduplicatedFixtures)
                {
                    merged[live.EventId] = live;
                }

                if (merged.Count > deduplicatedFixtures.Count)
                {
                    deduplicatedFixtures = merged.Values.ToList();
                    _logger.LogInformation(
                        "Merged {LiveCount} live SportyBet fixtures with backup cache ({MergedCount} total).",
                        fixturesByEventId.Count,
                        deduplicatedFixtures.Count);
                }
            }

            try
            {
                // Only write the full-card cacheKey when pagination completed cleanly (so partial
                // 100-fixture cards do not prevent the next call from resuming at Page 2+).
                var isCompleteCard = shouldRunUpcomingPagination && !paginationAbortedByMissingData &&
                                     !paginationStoppedAtBudget && !hitRateLimit &&
                                     (!reportedTotalNum.HasValue || deduplicatedFixtures.Count >= reportedTotalNum.Value);
                var serialized = JsonSerializer.Serialize(deduplicatedFixtures);
                if (isCompleteCard && (!useBookingClient || targetedSelections is null || deduplicatedFixtures.Count >= backupFixtures.Count))
                {
                    await WriteCacheAsync(
                        cacheKey,
                        serialized,
                        FullFixtureCacheTtl,
                        ct,
                        persistToDb: true);
                    _logger.LogInformation("Cached complete SportyBet card ({Count} fixtures).", deduplicatedFixtures.Count);
                }

                if (deduplicatedFixtures.Count >= backupFixtures.Count)
                {
                    await WriteCacheAsync(
                        backupCacheKey,
                        serialized,
                        BackupFixtureCacheTtl,
                        ct,
                        persistToDb: true);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to write to Redis cache. Continuing without caching.");
            }
        }
        else if (backupFixtures.Count > 0)
        {
            _logger.LogWarning("Using stale SportyBet fixture backup cache after live fetch returned no fixtures.");
            deduplicatedFixtures = backupFixtures;
        }

        return deduplicatedFixtures;
    }

    private async Task<TargetedTournamentFetchResult> FetchTargetedTournamentFixturesAsync(
        HttpClient client,
        string baseUrl,
        string soccerSportId,
        string market1X2,
        IReadOnlyCollection<ResolvedBookingSelection> unresolvedSelections,
        int rateLimitCooldownSeconds,
        CancellationToken ct)
    {
        try
        {
            var (tournaments, sportListRateLimited) = await LoadSportListTournamentsAsync(
                client,
                baseUrl,
                soccerSportId,
                rateLimitCooldownSeconds,
                ct);
            if (sportListRateLimited)
            {
                return new TargetedTournamentFetchResult([], [], HitRateLimit: true, MadePcEventsRequest: false);
            }

            if (tournaments.Count == 0)
            {
                return TargetedTournamentFetchResult.Empty;
            }

            var (matchedTournamentIds, coveredSelections) = MatchTournamentIdsForSelections(tournaments, unresolvedSelections);
            if (matchedTournamentIds.Count == 0)
            {
                return TargetedTournamentFetchResult.Empty;
            }

            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var marketFirstHalfTotal = _configuration["SportyBet:MarketFirstHalfTotal"] ?? "68";
            var payload = new[]
            {
                new
                {
                    sportId = soccerSportId,
                    marketId = $"{market1X2},10,18,29,{marketFirstHalfTotal}",
                    tournamentId = new[] { matchedTournamentIds.ToArray() }
                }
            };
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            var url = $"{baseUrl}/api/ng/factsCenter/pcEvents?_t={timestamp}";
            _logger.LogInformation(
                "Fetching targeted SportyBet fixtures via pcEvents for {TournamentCount} tournament(s): {TournamentIds}",
                matchedTournamentIds.Count,
                string.Join(", ", matchedTournamentIds));

            var response = await client.PostAsync(url, content, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("SportyBet pcEvents returned {Status}.", response.StatusCode);
                return new TargetedTournamentFetchResult([], coveredSelections, HitRateLimit: false, MadePcEventsRequest: true);
            }

            var responseBody = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(responseBody);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                if (IsSportyBetRateLimitResponse(doc.RootElement, responseBody))
                {
                    _logger.LogWarning(
                        "SportyBet pcEvents hit rate limit (bizCode 19411). Stopping immediately without retrying to avoid extending cooldown. Body: {Body}",
                        responseBody[..Math.Min(300, responseBody.Length)]);
                    await RecordRateLimitCooldownAsync(rateLimitCooldownSeconds, ct);
                    return new TargetedTournamentFetchResult([], coveredSelections, HitRateLimit: true, MadePcEventsRequest: true);
                }

                _logger.LogWarning(
                    "SportyBet pcEvents response has no 'data' array. Body: {Body}",
                    responseBody[..Math.Min(300, responseBody.Length)]);
                return new TargetedTournamentFetchResult([], coveredSelections, HitRateLimit: false, MadePcEventsRequest: true);
            }

            var fixtures = new List<SportyBetFixture>();
            foreach (var tournamentElement in data.EnumerateArray())
            {
                if (!tournamentElement.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var ev in events.EnumerateArray())
                {
                    var parsed = TryParseFixtureEvent(ev, market1X2);
                    if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.EventId))
                    {
                        fixtures.Add(parsed);
                    }
                }
            }

            _logger.LogInformation(
                "Resolved {FixtureCount} SportyBet fixture(s) via targeted pcEvents lookup across {TournamentCount} tournament(s).",
                fixtures.Count,
                matchedTournamentIds.Count);
            return new TargetedTournamentFetchResult(fixtures, coveredSelections, HitRateLimit: false, MadePcEventsRequest: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Targeted SportyBet pcEvents lookup failed.");
            return TargetedTournamentFetchResult.Empty;
        }
    }

    private async Task<(List<SportyBetTournamentEntry> Entries, bool HitRateLimit)> LoadSportListTournamentsAsync(
        HttpClient client,
        string baseUrl,
        string soccerSportId,
        int rateLimitCooldownSeconds,
        CancellationToken ct)
    {
        try
        {
            var cached = await ReadCacheAsync(SportListCacheKey, SportListCacheTtl, ct, usePersistentFallback: true);
            if (!string.IsNullOrWhiteSpace(cached))
            {
                var deserialized = JsonSerializer.Deserialize<List<SportyBetTournamentEntry>>(cached);
                if (deserialized is { Count: > 0 })
                {
                    return (deserialized, false);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read cached SportyBet sportList.");
        }

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var url = $"{baseUrl}/api/ng/factsCenter/sportList?sportId={Uri.EscapeDataString(soccerSportId)}&timeline=24&productId=3&_t={timestamp}";
        var response = await client.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
        {
            _logger.LogDebug("SportyBet sportList returned {Status}.", response.StatusCode);
            return ([], false);
        }

        var body = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            if (IsSportyBetRateLimitResponse(doc.RootElement, body))
            {
                _logger.LogWarning(
                    "SportyBet sportList hit rate limit (bizCode 19411). Stopping immediately without retrying to avoid extending cooldown. Body: {Body}",
                    body[..Math.Min(300, body.Length)]);
                await RecordRateLimitCooldownAsync(rateLimitCooldownSeconds, ct);
                return ([], true);
            }

            _logger.LogWarning(
                "SportyBet sportList response has no 'data' array. Body: {Body}",
                body[..Math.Min(300, body.Length)]);
            return ([], false);
        }

        var entries = new List<SportyBetTournamentEntry>();
        foreach (var sport in data.EnumerateArray())
        {
            if (!sport.TryGetProperty("categories", out var categories) || categories.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var category in categories.EnumerateArray())
            {
                var categoryName = category.TryGetProperty("name", out var cn) ? cn.GetString() ?? string.Empty : string.Empty;
                if (!category.TryGetProperty("tournaments", out var tournaments) || tournaments.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var tournament in tournaments.EnumerateArray())
                {
                    var id = tournament.TryGetProperty("id", out var tid) ? tid.GetString() ?? string.Empty : string.Empty;
                    var name = tournament.TryGetProperty("name", out var tn) ? tn.GetString() ?? string.Empty : string.Empty;
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        entries.Add(new SportyBetTournamentEntry(id, categoryName, name));
                    }
                }
            }
        }

        if (entries.Count > 0)
        {
            await WriteCacheAsync(
                SportListCacheKey,
                JsonSerializer.Serialize(entries),
                SportListCacheTtl,
                ct,
                persistToDb: true);
        }

        return (entries, false);
    }

    private static (List<string> TournamentIds, HashSet<ResolvedBookingSelection> CoveredSelections) MatchTournamentIdsForSelections(
        IReadOnlyCollection<SportyBetTournamentEntry> tournaments,
        IReadOnlyCollection<ResolvedBookingSelection> selections)
    {
        const int maxTotalTournaments = 25;
        var matchedIds = new List<string>();
        var coveredSelections = new HashSet<ResolvedBookingSelection>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var selection in selections)
        {
            if (string.IsNullOrWhiteSpace(selection.League))
            {
                continue;
            }

            var parts = selection.League.Split(" - ", 2, StringSplitOptions.TrimEntries);
            var expectedCountry = parts.Length == 2 ? parts[0] : string.Empty;
            var expectedTournament = parts.Length == 2 ? parts[1] : selection.League;

            var scored = tournaments
                .Select(entry =>
                {
                    var fullLeague = string.IsNullOrWhiteSpace(entry.CategoryName)
                        ? entry.TournamentName
                        : $"{entry.CategoryName} - {entry.TournamentName}";
                    var fullScore = ComputeLeagueMatchScore(selection.League, fullLeague);
                    var countryScore = string.IsNullOrWhiteSpace(expectedCountry)
                        ? 0d
                        : ComputeTokenSimilarity(expectedCountry, entry.CategoryName, []);
                    var tournamentScore = ComputeLeagueMatchScore(expectedTournament, entry.TournamentName);
                    var combinedScore = string.IsNullOrWhiteSpace(expectedCountry)
                        ? Math.Max(fullScore, tournamentScore)
                        : countryScore >= 0.85d
                            ? 0.55d + (tournamentScore * 0.45d)
                            : fullScore * 0.6d;
                    return (Entry: entry, Score: combinedScore, CountryScore: countryScore, TournamentScore: tournamentScore);
                })
                .Where(item => item.Score >= 0.55d)
                .OrderByDescending(item => item.Score)
                .ThenByDescending(item => item.CountryScore)
                .ThenByDescending(item => item.TournamentScore)
                .ToList();

            if (scored.Count == 0)
            {
                continue;
            }

            // When both country and tournament names are a near-exact match, fetch only that single
            // tournament instead of pulling an unrelated 2nd league from the same country.
            var takeCount = !string.IsNullOrWhiteSpace(expectedCountry) &&
                            scored[0].CountryScore >= 0.85d &&
                            scored[0].TournamentScore >= 0.85d
                ? 1
                : 2;

            var selectionMatched = false;
            foreach (var match in scored.Take(takeCount))
            {
                selectionMatched = true;
                if (seen.Add(match.Entry.TournamentId))
                {
                    matchedIds.Add(match.Entry.TournamentId);
                    if (matchedIds.Count >= maxTotalTournaments)
                    {
                        coveredSelections.Add(selection);
                        return (matchedIds, coveredSelections);
                    }
                }
            }

            if (selectionMatched)
            {
                coveredSelections.Add(selection);
            }
        }

        return (matchedIds, coveredSelections);
    }

    private SportyBetFixture? TryParseFixtureEvent(JsonElement ev, string market1X2)
    {
        try
        {
            var homeTeam = ev.GetProperty("homeTeamName").GetString() ?? "";
            var awayTeam = ev.GetProperty("awayTeamName").GetString() ?? "";
            var eventId = ev.GetProperty("eventId").GetString() ?? "";
            var kickoffTimeUtc = ev.TryGetProperty("estimateStartTime", out var estimateStartTimeElement) &&
                                 estimateStartTimeElement.TryGetInt64(out var estimateStartTime)
                ? DateTimeOffset.FromUnixTimeMilliseconds(estimateStartTime).UtcDateTime
                : (DateTime?)null;
            var league = ExtractLeagueName(ev);

            var homeOutcomeId = "";
            var drawOutcomeId = "";
            var awayOutcomeId = "";
            var bttsYesOutcomeId = "";
            var bttsNoOutcomeId = "";
            var over25OutcomeId = "";
            var under25OutcomeId = "";
            var doubleChance1XOutcomeId = "";
            var doubleChanceX2OutcomeId = "";
            var doubleChance12OutcomeId = "";
            var over15OutcomeId = "";
            var under15OutcomeId = "";
            var over05HtOutcomeId = "";
            var under05HtOutcomeId = "";
            double? homeProbability = null;
            double? drawProbability = null;
            double? awayProbability = null;
            double? bttsYesProbability = null;
            double? bttsNoProbability = null;
            double? over25Probability = null;
            double? under25Probability = null;
            double? doubleChance1XProbability = null;
            double? doubleChance1XOdds = null;
            double? doubleChanceX2Probability = null;
            double? doubleChanceX2Odds = null;
            double? doubleChance12Probability = null;
            double? doubleChance12Odds = null;
            double? over15Probability = null;
            double? over15Odds = null;
            double? under15Probability = null;
            double? under15Odds = null;
            double? over05HtProbability = null;
            double? over05HtOdds = null;
            double? under05HtProbability = null;
            double? under05HtOdds = null;
            double? homeOdds = null;
            double? drawOdds = null;
            double? awayOdds = null;
            double? bttsYesOdds = null;
            double? bttsNoOdds = null;
            double? over25Odds = null;
            double? under25Odds = null;

            if (ev.TryGetProperty("markets", out var markets))
            {
                foreach (var market in markets.EnumerateArray())
                {
                    var marketId = market.GetProperty("id").GetString() ?? "";

                    if (marketId == market1X2)
                    {
                        if (market.TryGetProperty("outcomes", out var outcomes))
                        {
                            foreach (var o in outcomes.EnumerateArray())
                            {
                                var oid = o.GetProperty("id").GetString() ?? "";
                                var desc = o.TryGetProperty("desc", out var d) ? d.GetString() ?? "" : "";
                                var probability = TryParseProbability(o);
                                var decimalOdds = TryParseDecimalOdds(o);

                                if (oid == "1" || desc.Contains("Home", StringComparison.OrdinalIgnoreCase))
                                {
                                    homeOutcomeId = oid;
                                    homeProbability = probability;
                                    homeOdds = decimalOdds;
                                }
                                else if (oid == "2" || desc.Contains("Draw", StringComparison.OrdinalIgnoreCase))
                                {
                                    drawOutcomeId = oid;
                                    drawProbability = probability;
                                    drawOdds = decimalOdds;
                                }
                                else if (oid == "3" || desc.Contains("Away", StringComparison.OrdinalIgnoreCase))
                                {
                                    awayOutcomeId = oid;
                                    awayProbability = probability;
                                    awayOdds = decimalOdds;
                                }
                            }
                        }
                    }
                    else if (marketId == "10")
                    {
                        if (market.TryGetProperty("outcomes", out var outcomes))
                        {
                            foreach (var o in outcomes.EnumerateArray())
                            {
                                var oid = o.GetProperty("id").GetString() ?? "";
                                var desc = o.TryGetProperty("desc", out var d) ? d.GetString() ?? "" : "";
                                var probability = TryParseProbability(o);
                                var decimalOdds = TryParseDecimalOdds(o);
                                if (oid == "9" || desc.Contains("1X", StringComparison.OrdinalIgnoreCase) ||
                                    (desc.Contains("Home", StringComparison.OrdinalIgnoreCase) && desc.Contains("Draw", StringComparison.OrdinalIgnoreCase)))
                                {
                                    doubleChance1XOutcomeId = oid;
                                    doubleChance1XProbability = probability;
                                    doubleChance1XOdds = decimalOdds;
                                }
                                else if (oid == "11" || desc.Contains("X2", StringComparison.OrdinalIgnoreCase) ||
                                         (desc.Contains("Draw", StringComparison.OrdinalIgnoreCase) && desc.Contains("Away", StringComparison.OrdinalIgnoreCase)))
                                {
                                    doubleChanceX2OutcomeId = oid;
                                    doubleChanceX2Probability = probability;
                                    doubleChanceX2Odds = decimalOdds;
                                }
                                else if (oid == "10" || desc.Contains("12", StringComparison.OrdinalIgnoreCase) ||
                                         (desc.Contains("Home", StringComparison.OrdinalIgnoreCase) && desc.Contains("Away", StringComparison.OrdinalIgnoreCase)))
                                {
                                    doubleChance12OutcomeId = oid;
                                    doubleChance12Probability = probability;
                                    doubleChance12Odds = decimalOdds;
                                }
                            }
                        }
                    }
                    else if (marketId == "18")
                    {
                        var specifier = market.TryGetProperty("specifier", out var spec) ? spec.GetString() ?? "" : "";
                        if (IsOverUnder25Specifier(specifier))
                        {
                            if (market.TryGetProperty("outcomes", out var outcomes))
                            {
                                foreach (var o in outcomes.EnumerateArray())
                                {
                                    var oid = o.GetProperty("id").GetString() ?? "";
                                    var desc = o.TryGetProperty("desc", out var d) ? d.GetString() ?? "" : "";
                                    var probability = TryParseProbability(o);
                                    var decimalOdds = TryParseDecimalOdds(o);
                                    if (oid == "12" || desc.Contains("Over", StringComparison.OrdinalIgnoreCase))
                                    {
                                        over25OutcomeId = oid;
                                        over25Probability = probability;
                                        over25Odds = decimalOdds;
                                    }
                                    else if (oid == "13" || desc.Contains("Under", StringComparison.OrdinalIgnoreCase))
                                    {
                                        under25OutcomeId = oid;
                                        under25Probability = probability;
                                        under25Odds = decimalOdds;
                                    }
                                }
                            }
                        }
                        else if (specifier.Contains("total=1.5", StringComparison.OrdinalIgnoreCase))
                        {
                            if (market.TryGetProperty("outcomes", out var outcomes))
                            {
                                foreach (var o in outcomes.EnumerateArray())
                                {
                                    var oid = o.GetProperty("id").GetString() ?? "";
                                    var desc = o.TryGetProperty("desc", out var d) ? d.GetString() ?? "" : "";
                                    var probability = TryParseProbability(o);
                                    var decimalOdds = TryParseDecimalOdds(o);
                                    if (oid == "12" || desc.Contains("Over", StringComparison.OrdinalIgnoreCase))
                                    {
                                        over15OutcomeId = oid;
                                        over15Probability = probability;
                                        over15Odds = decimalOdds;
                                    }
                                    else if (oid == "13" || desc.Contains("Under", StringComparison.OrdinalIgnoreCase))
                                    {
                                        under15OutcomeId = oid;
                                        under15Probability = probability;
                                        under15Odds = decimalOdds;
                                    }
                                }
                            }
                        }
                    }
                    else if (marketId == "29")
                    {
                        if (market.TryGetProperty("outcomes", out var outcomes))
                        {
                            foreach (var o in outcomes.EnumerateArray())
                            {
                                var oid = o.GetProperty("id").GetString() ?? "";
                                var desc = o.TryGetProperty("desc", out var d) ? d.GetString() ?? "" : "";
                                var probability = TryParseProbability(o);
                                var decimalOdds = TryParseDecimalOdds(o);
                                if (oid == "74" || desc.Equals("Yes", StringComparison.OrdinalIgnoreCase))
                                {
                                    bttsYesOutcomeId = oid;
                                    bttsYesProbability = probability;
                                    bttsYesOdds = decimalOdds;
                                }
                                else if (oid == "76" || desc.Equals("No", StringComparison.OrdinalIgnoreCase))
                                {
                                    bttsNoOutcomeId = oid;
                                    bttsNoProbability = probability;
                                    bttsNoOdds = decimalOdds;
                                }
                            }
                        }
                    }
                    else if (marketId == "68")
                    {
                        var specifier = market.TryGetProperty("specifier", out var spec) ? spec.GetString() ?? "" : "";
                        if (IsOverUnder05Specifier(specifier) && market.TryGetProperty("outcomes", out var outcomes))
                        {
                            foreach (var o in outcomes.EnumerateArray())
                            {
                                var oid = o.GetProperty("id").GetString() ?? "";
                                var desc = o.TryGetProperty("desc", out var d) ? d.GetString() ?? "" : "";
                                var probability = TryParseProbability(o);
                                var decimalOdds = TryParseDecimalOdds(o);
                                if (oid == "12" || desc.Contains("Over", StringComparison.OrdinalIgnoreCase))
                                {
                                    over05HtOutcomeId = oid;
                                    over05HtProbability = probability;
                                    over05HtOdds = decimalOdds;
                                }
                                else if (oid == "13" || desc.Contains("Under", StringComparison.OrdinalIgnoreCase))
                                {
                                    under05HtOutcomeId = oid;
                                    under05HtProbability = probability;
                                    under05HtOdds = decimalOdds;
                                }
                            }
                        }
                    }
                }
            }

            return new SportyBetFixture
            {
                EventId = eventId,
                League = league,
                HomeTeam = homeTeam,
                AwayTeam = awayTeam,
                MatchTimeUtc = kickoffTimeUtc,
                HomeOutcomeId = homeOutcomeId,
                DrawOutcomeId = drawOutcomeId,
                AwayOutcomeId = awayOutcomeId,
                BttsYesOutcomeId = bttsYesOutcomeId,
                BttsNoOutcomeId = bttsNoOutcomeId,
                Over25OutcomeId = over25OutcomeId,
                Under25OutcomeId = under25OutcomeId,
                DoubleChance1XOutcomeId = doubleChance1XOutcomeId,
                DoubleChanceX2OutcomeId = doubleChanceX2OutcomeId,
                DoubleChance12OutcomeId = doubleChance12OutcomeId,
                Over15OutcomeId = over15OutcomeId,
                Under15OutcomeId = under15OutcomeId,
                Over05HtOutcomeId = over05HtOutcomeId,
                Under05HtOutcomeId = under05HtOutcomeId,
                HomeProbability = homeProbability,
                HomeOdds = homeOdds,
                DrawProbability = drawProbability,
                DrawOdds = drawOdds,
                AwayProbability = awayProbability,
                AwayOdds = awayOdds,
                Over25Probability = over25Probability,
                Over25Odds = over25Odds,
                Under25Probability = under25Probability,
                Under25Odds = under25Odds,
                BttsYesProbability = bttsYesProbability,
                BttsYesOdds = bttsYesOdds,
                BttsNoProbability = bttsNoProbability,
                BttsNoOdds = bttsNoOdds,
                DoubleChance1XProbability = doubleChance1XProbability,
                DoubleChance1XOdds = doubleChance1XOdds,
                DoubleChanceX2Probability = doubleChanceX2Probability,
                DoubleChanceX2Odds = doubleChanceX2Odds,
                DoubleChance12Probability = doubleChance12Probability,
                DoubleChance12Odds = doubleChance12Odds,
                Over15Probability = over15Probability,
                Over15Odds = over15Odds,
                Under15Probability = under15Probability,
                Under15Odds = under15Odds,
                Over05HtProbability = over05HtProbability,
                Over05HtOdds = over05HtOdds,
                Under05HtProbability = under05HtProbability,
                Under05HtOdds = under05HtOdds
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Skipping fixture due to parse error");
            return null;
        }
    }

    private async Task<List<ResolvedBookingSelection>> BuildCanonicalSelectionsAsync(
        IReadOnlyCollection<BookingSelection> selections,
        CancellationToken ct)
    {
        var predictionIds = selections
            .Where(selection => selection.PredictionId.HasValue && selection.PredictionId.Value > 0)
            .Select(selection => selection.PredictionId!.Value)
            .Distinct()
            .ToList();

        var predictionsById = predictionIds.Count == 0
            ? new Dictionary<int, Prediction>()
            : await _dbContext.Predictions
                .AsNoTracking()
                .Where(prediction => predictionIds.Contains(prediction.Id))
                .ToDictionaryAsync(prediction => prediction.Id, ct);

        return selections.Select(selection =>
        {
            predictionsById.TryGetValue(selection.PredictionId ?? 0, out var linkedPrediction);
            var homeTeam = linkedPrediction?.HomeTeam ?? selection.HomeTeam;
            var awayTeam = linkedPrediction?.AwayTeam ?? selection.AwayTeam;
            var league = linkedPrediction?.League ?? selection.League;
            var predictionText = !string.IsNullOrWhiteSpace(selection.Prediction)
                ? selection.Prediction
                : linkedPrediction?.PredictedOutcome ?? string.Empty;
            var market = !string.IsNullOrWhiteSpace(selection.Market)
                ? selection.Market
                : linkedPrediction is not null ? ToCartMarket(linkedPrediction) : string.Empty;
            var kickoffUtc = linkedPrediction?.MatchDateTime ?? selection.MatchDateTimeUtc;
            var localDate = linkedPrediction is not null
                ? linkedPrediction.MatchLocalDate != default
                    ? linkedPrediction.MatchLocalDate
                    : kickoffUtc.HasValue
                        ? DateTimeProvider.ConvertUtcToLocalDate(kickoffUtc.Value)
                        : (DateOnly?)null
                : kickoffUtc.HasValue
                    ? DateTimeProvider.ConvertUtcToLocalDate(kickoffUtc.Value)
                    : (DateOnly?)null;
            var requestedOutcome = ResolveRequestedOutcome(market, predictionText);

            return new ResolvedBookingSelection(
                selection,
                linkedPrediction?.Id,
                homeTeam,
                awayTeam,
                league,
                market,
                predictionText,
                kickoffUtc,
                localDate,
                requestedOutcome);
        }).ToList();
    }

    private BookingSelectionResolution ResolveSelection(
        IReadOnlyCollection<SportyBetFixture> fixtures,
        ResolvedBookingSelection selection)
    {
        return ResolveSelectionCore(fixtures, selection);
    }

    private static FixtureMatchCandidate EvaluateFixtureCandidate(
        SportyBetFixture fixture,
        ResolvedBookingSelection selection)
    {
        var homeScore = ComputeTeamMatchScore(selection.HomeTeam, fixture.HomeTeam);
        var awayScore = ComputeTeamMatchScore(selection.AwayTeam, fixture.AwayTeam);
        if (homeScore < MinimumDirectionalTeamScore || awayScore < MinimumDirectionalTeamScore)
        {
            return FixtureMatchCandidate.NotCandidate(fixture);
        }

        var forwardScore = homeScore + awayScore;
        var reverseHomeScore = ComputeTeamMatchScore(selection.HomeTeam, fixture.AwayTeam);
        var reverseAwayScore = ComputeTeamMatchScore(selection.AwayTeam, fixture.HomeTeam);
        var reverseLooksValid = reverseHomeScore >= MinimumDirectionalTeamScore && reverseAwayScore >= MinimumDirectionalTeamScore;
        if (reverseLooksValid && (reverseHomeScore + reverseAwayScore) >= forwardScore - 0.04d)
        {
            return FixtureMatchCandidate.NotCandidate(fixture);
        }

        TimeSpan? kickoffDelta = null;
        var score = forwardScore;

        if (selection.MatchDateTimeUtc.HasValue)
        {
            if (!fixture.MatchTimeUtc.HasValue)
            {
                return FixtureMatchCandidate.NotCandidate(fixture);
            }

            var selectionLocalDate = DateTimeProvider.ConvertUtcToLocalDate(selection.MatchDateTimeUtc.Value);
            var fixtureLocalDate = DateTimeProvider.ConvertUtcToLocalDate(fixture.MatchTimeUtc.Value);
            if (fixtureLocalDate != selectionLocalDate)
            {
                return FixtureMatchCandidate.NotCandidate(fixture);
            }

            kickoffDelta = (fixture.MatchTimeUtc.Value - selection.MatchDateTimeUtc.Value).Duration();
            if (kickoffDelta > MaximumKickoffWindow)
            {
                return FixtureMatchCandidate.NotCandidate(fixture);
            }

            score += kickoffDelta <= TightKickoffWindow
                ? 0.35d
                : kickoffDelta <= LooseKickoffWindow
                    ? 0.2d
                    : 0.08d;
        }

        if (!string.IsNullOrWhiteSpace(selection.League) && !string.IsNullOrWhiteSpace(fixture.League))
        {
            score += ComputeLeagueMatchScore(selection.League, fixture.League) * 0.18d;
        }

        return new FixtureMatchCandidate(fixture, score, kickoffDelta, true);
    }

    /// <summary>
    /// Calls POST /api/ng/orders/share to generate a booking code.
    /// Payload format reverse-engineered from SportyBet network traffic.
    /// </summary>
    private async Task<(string? Code, string? Url)> CreateBookingCodeAsync(List<SportyBetOutcome> outcomes, string baseUrl)
    {
        var client = CreateHttpClient(BookingClientName);

        // Build payload exactly as SportyBet expects — each selection needs eventId, marketId, specifier, outcomeId
        var selections = outcomes.Select(o => new
        {
            eventId = o.EventId,
            marketId = o.MarketId,
            specifier = o.Specifier,
            outcomeId = o.OutcomeId
        }).ToArray();

        var payload = new { selections };

        var body = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        _logger.LogInformation("SportyBet booking POST with {Count} selections: {Payload}",
            selections.Length, JsonSerializer.Serialize(payload));

        var response = await client.PostAsync($"{baseUrl}/api/ng/orders/share", body);
        var responseBody = await response.Content.ReadAsStringAsync();

        _logger.LogInformation("BookCode response: {Status} {Body}", response.StatusCode,
            responseBody[..Math.Min(500, responseBody.Length)]);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogWarning("BookCode API returned {Status}", response.StatusCode);
            return (null, null);
        }

        var doc = JsonDocument.Parse(responseBody);
        var root = doc.RootElement;

        // SportyBet returns { bizCode: 10000, data: { shareCode: "ABCDE", shareURL: "..." } }
        if (root.TryGetProperty("data", out var data))
        {
            string? code = null;
            string? url = null;

            if (data.TryGetProperty("shareCode", out var share)) code = share.GetString();
            else if (data.TryGetProperty("bookCode", out var bc)) code = bc.GetString();
            else if (data.TryGetProperty("code", out var c)) code = c.GetString();
            else if (data.ValueKind == JsonValueKind.String) code = data.GetString();

            if (data.TryGetProperty("shareURL", out var su)) url = su.GetString();

            return (code, url);
        }

        return (null, null);
    }

    private HttpClient CreateHttpClient(string clientName)
    {
        var client = _httpClientFactory.CreateClient(clientName);
        var baseUrl = _configuration["SportyBet:BaseUrl"] ?? "https://www.sportybet.com";
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", $"{baseUrl}/ng/");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", baseUrl);
        client.DefaultRequestHeaders.TryAddWithoutValidation("clientid", "web");
        client.DefaultRequestHeaders.TryAddWithoutValidation("platform", "web");
        client.DefaultRequestHeaders.TryAddWithoutValidation("operid", "2");
        client.Timeout = ResolveClientTimeout(clientName);
        return client;
    }

    private TimeSpan ResolveClientTimeout(string clientName)
    {
        var configKey = string.Equals(clientName, BookingClientName, StringComparison.Ordinal)
            ? "SportyBet:BookingTimeoutSeconds"
            : "SportyBet:PricingTimeoutSeconds";
        var defaultSeconds = string.Equals(clientName, BookingClientName, StringComparison.Ordinal) ? 60 : 30;
        var configuredSeconds = _configuration.GetValue<int?>(configKey);
        return TimeSpan.FromSeconds(Math.Max(10, configuredSeconds ?? defaultSeconds));
    }

    internal static bool IsOverUnder25Specifier(string? specifier)
    {
        if (string.IsNullOrWhiteSpace(specifier))
        {
            return false;
        }

        const string prefix = "total=";
        var trimmed = specifier.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return double.TryParse(
                   trimmed[prefix.Length..],
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out var total)
               && Math.Abs(total - 2.5d) < 0.001d;
    }

    internal static bool IsOverUnder05Specifier(string? specifier)
    {
        if (string.IsNullOrWhiteSpace(specifier))
        {
            return false;
        }

        const string prefix = "total=";
        var trimmed = specifier.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return double.TryParse(
                   trimmed[prefix.Length..],
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out var total)
               && Math.Abs(total - 0.5d) < 0.001d;
    }

    private int ResolvePageSize(bool useBookingClient)
    {
        var configKey = useBookingClient ? "SportyBet:BookingPageSize" : "SportyBet:PricingPageSize";
        var defaultSize = useBookingClient ? DefaultBookingPageSize : DefaultPricingPageSize;
        return Math.Clamp(_configuration.GetValue<int?>(configKey) ?? defaultSize, 10, 100);
    }

    private int ResolveMaxPages(bool useBookingClient)
    {
        var configKey = useBookingClient ? "SportyBet:BookingMaxPages" : "SportyBet:PricingMaxPages";
        var defaultPages = useBookingClient ? DefaultBookingMaxPages : DefaultPricingMaxPages;
        return Math.Clamp(_configuration.GetValue<int?>(configKey) ?? defaultPages, 1, 20);
    }

    private int ResolvePageRetryAttempts()
    {
        return Math.Clamp(_configuration.GetValue<int?>("SportyBet:PageRetryAttempts") ?? DefaultPageRetryAttempts, 1, 5);
    }

    private int ResolvePageDelayMs()
    {
        return Math.Clamp(_configuration.GetValue<int?>("SportyBet:PageDelayMs") ?? DefaultPageDelayMs, 0, 5000);
    }

    private int ResolveRetryDelayMs()
    {
        return Math.Clamp(_configuration.GetValue<int?>("SportyBet:RetryDelayMs") ?? DefaultRetryDelayMs, 0, 5000);
    }

    private int ResolveRateLimitCooldownSeconds()
    {
        return Math.Clamp(_configuration.GetValue<int?>("SportyBet:RateLimitCooldownSeconds") ?? DefaultRateLimitCooldownSeconds, 0, 300);
    }

    private int ResolvePricingMaxLivePagesPerCall()
    {
        return Math.Clamp(_configuration.GetValue<int?>("SportyBet:PricingMaxLivePagesPerCall") ?? DefaultPricingMaxLivePagesPerCall, 1, 20);
    }

    private async Task<TimeSpan?> GetRateLimitCooldownRemainingAsync(CancellationToken ct)
    {
        try
        {
            var cooldownRaw = await _cache.GetStringAsync(RateLimitCooldownCacheKey, ct);
            if (!string.IsNullOrWhiteSpace(cooldownRaw) &&
                DateTime.TryParse(cooldownRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var cooldownUntilUtc) &&
                cooldownUntilUtc > DateTime.UtcNow)
            {
                return cooldownUntilUtc - DateTime.UtcNow;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read SportyBet rate-limit cooldown state.");
        }

        return null;
    }

    private async Task RecordRateLimitCooldownAsync(int rateLimitCooldownSeconds, CancellationToken ct)
    {
        if (rateLimitCooldownSeconds <= 0)
        {
            return;
        }

        try
        {
            var cooldownUntil = DateTime.UtcNow.AddSeconds(rateLimitCooldownSeconds);
            await _cache.SetStringAsync(
                RateLimitCooldownCacheKey,
                cooldownUntil.ToString("O", CultureInfo.InvariantCulture),
                new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(rateLimitCooldownSeconds) },
                ct);
        }
        catch (Exception cacheEx)
        {
            _logger.LogDebug(cacheEx, "Failed to persist SportyBet rate-limit cooldown.");
        }
    }

    private async Task<string?> ReadCacheAsync(
        string key,
        TimeSpan memoryBackfillTtl,
        CancellationToken ct,
        bool usePersistentFallback = false)
    {
        try
        {
            var memoryValue = await _cache.GetStringAsync(key, ct);
            if (!string.IsNullOrEmpty(memoryValue))
            {
                return memoryValue;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read SportyBet cache key {CacheKey} from memory/Redis.", key);
        }

        if (!usePersistentFallback)
        {
            return null;
        }

        try
        {
            var nowUtc = DateTime.UtcNow;
            var entry = await _dbContext.SportyBetCacheEntries
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.CacheKey == key && e.ExpiresAtUtc > nowUtc, ct);
            if (entry is null || string.IsNullOrEmpty(entry.PayloadJson))
            {
                return null;
            }

            var remaining = entry.ExpiresAtUtc - nowUtc;
            var backfillTtl = remaining < memoryBackfillTtl ? remaining : memoryBackfillTtl;
            if (backfillTtl > TimeSpan.FromSeconds(5))
            {
                try
                {
                    await _cache.SetStringAsync(
                        key,
                        entry.PayloadJson,
                        new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = backfillTtl },
                        ct);
                }
                catch (Exception cacheEx)
                {
                    _logger.LogDebug(cacheEx, "Failed to backfill SportyBet cache key {CacheKey} into memory.", key);
                }
            }

            return entry.PayloadJson;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read SportyBet cache key {CacheKey} from PostgreSQL fallback.", key);
            return null;
        }
    }

    private async Task WriteCacheAsync(
        string key,
        string payload,
        TimeSpan ttl,
        CancellationToken ct,
        bool persistToDb = false)
    {
        try
        {
            await _cache.SetStringAsync(
                key,
                payload,
                new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl },
                ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to write SportyBet cache key {CacheKey} to memory/Redis.", key);
        }

        if (!persistToDb)
        {
            return;
        }

        try
        {
            var nowUtc = DateTime.UtcNow;
            var expiresAtUtc = nowUtc.Add(ttl);
            if (_dbContext.Database.IsRelational())
            {
                // Atomic PostgreSQL upsert so we never touch unrelated tracked entities on the
                // scoped DbContext or race with concurrent Hangfire jobs/web requests.
                await _dbContext.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                     INSERT INTO "SportyBetCacheEntries" ("CacheKey", "PayloadJson", "UpdatedAtUtc", "ExpiresAtUtc")
                     VALUES ({key}, {payload}, {nowUtc}, {expiresAtUtc})
                     ON CONFLICT ("CacheKey") DO UPDATE SET
                         "PayloadJson" = EXCLUDED."PayloadJson",
                         "UpdatedAtUtc" = EXCLUDED."UpdatedAtUtc",
                         "ExpiresAtUtc" = EXCLUDED."ExpiresAtUtc"
                     """,
                    ct);
            }
            else
            {
                var existing = await _dbContext.SportyBetCacheEntries.FindAsync([key], ct);
                if (existing is null)
                {
                    _dbContext.SportyBetCacheEntries.Add(new SportyBetCacheEntry
                    {
                        CacheKey = key,
                        PayloadJson = payload,
                        UpdatedAtUtc = nowUtc,
                        ExpiresAtUtc = expiresAtUtc
                    });
                }
                else
                {
                    existing.PayloadJson = payload;
                    existing.UpdatedAtUtc = nowUtc;
                    existing.ExpiresAtUtc = expiresAtUtc;
                }

                await _dbContext.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to persist SportyBet cache key {CacheKey} to PostgreSQL.", key);
        }
    }

    private static bool IsSportyBetRateLimitResponse(JsonElement root, string rawBody)
    {
        if (root.TryGetProperty("bizCode", out var bizCodeElement) &&
            bizCodeElement.TryGetInt32(out var bizCode) &&
            bizCode == SportyBetRateLimitBizCode)
        {
            return true;
        }

        return rawBody.Contains("Rate Limit Exceeded", StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanResolveSelections(
        IReadOnlyCollection<SportyBetFixture> fixtures,
        IReadOnlyCollection<ResolvedBookingSelection> selections)
    {
        var fixtureList = fixtures.ToList();
        return selections.All(selection => ResolveSelectionCore(fixtureList, selection).Status == BookingSelectionMatchStatus.Matched);
    }

    private static BookingSelectionResolution ResolveSelectionCore(
        IReadOnlyCollection<SportyBetFixture> fixtures,
        ResolvedBookingSelection selection)
    {
        if (selection.RequestedOutcome is null)
        {
            return new BookingSelectionResolution(BookingSelectionMatchStatus.MarketUnavailable, null, null);
        }

        var confirmedEventId = selection.OriginalSelection.ConfirmedSportyBetEventId?.Trim();
        if (!string.IsNullOrWhiteSpace(confirmedEventId))
        {
            var confirmedFixture = fixtures.FirstOrDefault(fixture =>
                string.Equals(fixture.EventId, confirmedEventId, StringComparison.OrdinalIgnoreCase));
            if (confirmedFixture is null)
            {
                return new BookingSelectionResolution(BookingSelectionMatchStatus.NoFixtureFound, null, null);
            }

            return TryCreateOutcome(confirmedFixture, selection.RequestedOutcome.Value, out var confirmedOutcome)
                ? new BookingSelectionResolution(BookingSelectionMatchStatus.Matched, confirmedOutcome, confirmedFixture)
                : new BookingSelectionResolution(BookingSelectionMatchStatus.MarketUnavailable, null, confirmedFixture);
        }

        var evaluatedCandidates = fixtures
            .Select(fixture => EvaluateFixtureCandidate(fixture, selection))
            .Where(candidate => candidate.IsCandidate)
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.KickoffDelta ?? TimeSpan.MaxValue)
            .ToList();

        if (evaluatedCandidates.Count == 0)
        {
            return new BookingSelectionResolution(
                BookingSelectionMatchStatus.NoFixtureFound,
                null,
                FindClosestFixturePreview(fixtures, selection));
        }

        var bestCandidate = evaluatedCandidates[0];
        var runnerUp = evaluatedCandidates.Count > 1 ? evaluatedCandidates[1] : null;
        var isWeak = bestCandidate.Score < MinimumConfidentMatchScore;
        var isTooClose = runnerUp is not null && bestCandidate.Score - runnerUp.Score < AmbiguousScoreGap;
        if (isWeak || isTooClose)
        {
            return new BookingSelectionResolution(BookingSelectionMatchStatus.AmbiguousFixture, null, bestCandidate.Fixture);
        }

        return TryCreateOutcome(bestCandidate.Fixture, selection.RequestedOutcome.Value, out var outcome)
            ? new BookingSelectionResolution(BookingSelectionMatchStatus.Matched, outcome, bestCandidate.Fixture)
            : new BookingSelectionResolution(BookingSelectionMatchStatus.MarketUnavailable, null, bestCandidate.Fixture);
    }

    private static SportyBetFixture? FindClosestFixturePreview(
        IReadOnlyCollection<SportyBetFixture> fixtures,
        ResolvedBookingSelection selection)
    {
        return fixtures
            .Select(fixture =>
            {
                var homeScore = ComputeTeamMatchScore(selection.HomeTeam, fixture.HomeTeam);
                var awayScore = ComputeTeamMatchScore(selection.AwayTeam, fixture.AwayTeam);
                var forwardScore = homeScore + awayScore;

                var reverseHomeScore = ComputeTeamMatchScore(selection.HomeTeam, fixture.AwayTeam);
                var reverseAwayScore = ComputeTeamMatchScore(selection.AwayTeam, fixture.HomeTeam);
                var reverseScore = reverseHomeScore + reverseAwayScore;
                if (reverseScore >= forwardScore - 0.04d)
                {
                    forwardScore -= 0.5d;
                }

                if (selection.MatchDateTimeUtc.HasValue && fixture.MatchTimeUtc.HasValue)
                {
                    var selectionLocalDate = DateTimeProvider.ConvertUtcToLocalDate(selection.MatchDateTimeUtc.Value);
                    var fixtureLocalDate = DateTimeProvider.ConvertUtcToLocalDate(fixture.MatchTimeUtc.Value);
                    if (selectionLocalDate == fixtureLocalDate)
                    {
                        forwardScore += 0.15d;
                    }

                    var kickoffDelta = (fixture.MatchTimeUtc.Value - selection.MatchDateTimeUtc.Value).Duration();
                    if (kickoffDelta <= LooseKickoffWindow)
                    {
                        forwardScore += 0.08d;
                    }
                }

                if (!string.IsNullOrWhiteSpace(selection.League) && !string.IsNullOrWhiteSpace(fixture.League))
                {
                    forwardScore += ComputeLeagueMatchScore(selection.League, fixture.League) * 0.08d;
                }

                return new FixtureMatchCandidate(fixture, forwardScore, null, forwardScore > 0d);
            })
            .OrderByDescending(candidate => candidate.Score)
            .Select(candidate => candidate.Fixture)
            .FirstOrDefault();
    }

    private static BookingResult BuildBookingFailureResult(
        string message,
        int bookedCount,
        int totalSelections,
        List<string> warnings,
        List<BookingUnresolvedSelection>? unresolvedSelections = null)
    {
        return new BookingResult
        {
            Success = false,
            Message = message,
            BookedCount = bookedCount,
            SkippedCount = Math.Max(0, totalSelections - bookedCount),
            Warnings = warnings,
            UnresolvedSelections = unresolvedSelections ?? []
        };
    }

    private static BookingUnresolvedSelection? BuildUnresolvedSelection(
        ResolvedBookingSelection selection,
        BookingSelectionResolution resolution,
        string warning)
    {
        if (resolution.MatchedFixture is null ||
            string.IsNullOrWhiteSpace(resolution.MatchedFixture.EventId) ||
            resolution.Status is not (
                BookingSelectionMatchStatus.NoFixtureFound or
                BookingSelectionMatchStatus.AmbiguousFixture))
        {
            return null;
        }

        var original = selection.OriginalSelection;
        return new BookingUnresolvedSelection
        {
            HomeTeam = original.HomeTeam,
            AwayTeam = original.AwayTeam,
            League = original.League,
            Market = original.Market,
            Prediction = original.Prediction,
            PredictionId = original.PredictionId,
            MatchDateTimeUtc = original.MatchDateTimeUtc,
            ClosestEventId = resolution.MatchedFixture.EventId,
            ClosestHomeTeam = resolution.MatchedFixture.HomeTeam,
            ClosestAwayTeam = resolution.MatchedFixture.AwayTeam,
            Message = warning
        };
    }

    private static string BuildSelectionWarning(
        ResolvedBookingSelection selection,
        BookingSelectionMatchStatus status,
        SportyBetFixture? matchedFixture = null)
    {
        var label = selection.SelectionLabel;
        return status switch
        {
            BookingSelectionMatchStatus.OutsideTodayWindow => $"{label}: outside today's SportyBet card.",
            BookingSelectionMatchStatus.NoFixtureFound => matchedFixture is not null
                ? $"{label}: no confident SportyBet fixture match found for today's card. Closest candidate was {matchedFixture.HomeTeam} vs {matchedFixture.AwayTeam}."
                : $"{label}: no confident SportyBet fixture match found for today's card.",
            BookingSelectionMatchStatus.AmbiguousFixture => matchedFixture is not null
                ? $"{label}: fixture match was ambiguous, so it was skipped. Closest candidate was {matchedFixture.HomeTeam} vs {matchedFixture.AwayTeam}."
                : $"{label}: fixture match was ambiguous, so it was skipped.",
            BookingSelectionMatchStatus.MarketUnavailable => matchedFixture is not null
                ? $"{label}: SportyBet found {matchedFixture.HomeTeam} vs {matchedFixture.AwayTeam}, but the requested market was unavailable."
                : $"{label}: requested market unavailable on SportyBet.",
            _ => $"{label}: skipped."
        };
    }

    private static bool TryCreateOutcome(
        SportyBetFixture fixture,
        RequestedSportyBetOutcome requestedOutcome,
        out SportyBetOutcome outcome)
    {
        outcome = new SportyBetOutcome
        {
            EventId = fixture.EventId,
            HomeTeam = fixture.HomeTeam,
            AwayTeam = fixture.AwayTeam
        };

        switch (requestedOutcome)
        {
            case RequestedSportyBetOutcome.HomeWin when !string.IsNullOrWhiteSpace(fixture.HomeOutcomeId):
                outcome = outcome with { OutcomeId = fixture.HomeOutcomeId, MarketId = "1" };
                return true;
            case RequestedSportyBetOutcome.Draw when !string.IsNullOrWhiteSpace(fixture.DrawOutcomeId):
                outcome = outcome with { OutcomeId = fixture.DrawOutcomeId, MarketId = "1" };
                return true;
            case RequestedSportyBetOutcome.AwayWin when !string.IsNullOrWhiteSpace(fixture.AwayOutcomeId):
                outcome = outcome with { OutcomeId = fixture.AwayOutcomeId, MarketId = "1" };
                return true;
            case RequestedSportyBetOutcome.DoubleChance1X when !string.IsNullOrWhiteSpace(fixture.DoubleChance1XOutcomeId):
                outcome = outcome with { OutcomeId = fixture.DoubleChance1XOutcomeId, MarketId = "10" };
                return true;
            case RequestedSportyBetOutcome.DoubleChanceX2 when !string.IsNullOrWhiteSpace(fixture.DoubleChanceX2OutcomeId):
                outcome = outcome with { OutcomeId = fixture.DoubleChanceX2OutcomeId, MarketId = "10" };
                return true;
            case RequestedSportyBetOutcome.DoubleChance12 when !string.IsNullOrWhiteSpace(fixture.DoubleChance12OutcomeId):
                outcome = outcome with { OutcomeId = fixture.DoubleChance12OutcomeId, MarketId = "10" };
                return true;
            case RequestedSportyBetOutcome.BttsYes when !string.IsNullOrWhiteSpace(fixture.BttsYesOutcomeId):
                outcome = outcome with { OutcomeId = fixture.BttsYesOutcomeId, MarketId = "29" };
                return true;
            case RequestedSportyBetOutcome.BttsNo when !string.IsNullOrWhiteSpace(fixture.BttsNoOutcomeId):
                outcome = outcome with { OutcomeId = fixture.BttsNoOutcomeId, MarketId = "29" };
                return true;
            case RequestedSportyBetOutcome.Over15 when !string.IsNullOrWhiteSpace(fixture.Over15OutcomeId):
                outcome = outcome with { OutcomeId = fixture.Over15OutcomeId, MarketId = "18", Specifier = "total=1.5" };
                return true;
            case RequestedSportyBetOutcome.Under15 when !string.IsNullOrWhiteSpace(fixture.Under15OutcomeId):
                outcome = outcome with { OutcomeId = fixture.Under15OutcomeId, MarketId = "18", Specifier = "total=1.5" };
                return true;
            case RequestedSportyBetOutcome.Over25 when !string.IsNullOrWhiteSpace(fixture.Over25OutcomeId):
                outcome = outcome with { OutcomeId = fixture.Over25OutcomeId, MarketId = "18", Specifier = "total=2.5" };
                return true;
            case RequestedSportyBetOutcome.Under25 when !string.IsNullOrWhiteSpace(fixture.Under25OutcomeId):
                outcome = outcome with { OutcomeId = fixture.Under25OutcomeId, MarketId = "18", Specifier = "total=2.5" };
                return true;
            case RequestedSportyBetOutcome.Over05HalfTime when !string.IsNullOrWhiteSpace(fixture.Over05HtOutcomeId):
                outcome = outcome with { OutcomeId = fixture.Over05HtOutcomeId, MarketId = "68", Specifier = "total=0.5" };
                return true;
            case RequestedSportyBetOutcome.Under05HalfTime when !string.IsNullOrWhiteSpace(fixture.Under05HtOutcomeId):
                outcome = outcome with { OutcomeId = fixture.Under05HtOutcomeId, MarketId = "68", Specifier = "total=0.5" };
                return true;
            default:
                return false;
        }
    }

    private static RequestedSportyBetOutcome? ResolveRequestedOutcome(string market, string prediction)
    {
        var normalizedMarket = market?.Trim().ToLowerInvariant() ?? string.Empty;
        var normalizedPrediction = prediction?.Trim().ToLowerInvariant() ?? string.Empty;

        // 1st Half Over / Under 0.5 check (must run before generic 1.5/2.5/1X2 checks)
        if (normalizedMarket.Contains("0.5ht") ||
            normalizedMarket.Contains("0.5 ht") ||
            normalizedMarket.Contains("1st half") ||
            normalizedMarket.Contains("first half") ||
            normalizedMarket.Contains("halftime") ||
            normalizedMarket.Contains("half time") ||
            normalizedMarket == "68" ||
            normalizedPrediction.Contains("0.5 ht") ||
            normalizedPrediction.Contains("0.5ht") ||
            normalizedPrediction.Contains("1st half") ||
            normalizedPrediction.Contains("first half"))
        {
            return (normalizedPrediction.Contains("under") || normalizedMarket.Contains("under"))
                ? RequestedSportyBetOutcome.Under05HalfTime
                : RequestedSportyBetOutcome.Over05HalfTime;
        }

        // Double Chance check
        if (normalizedMarket.Contains("doublechance") ||
            normalizedMarket.Contains("double chance") ||
            normalizedMarket.Contains("double") ||
            normalizedMarket == "dc" ||
            normalizedMarket == "10" ||
            normalizedPrediction is "1x" or "x2" or "12" or "1/x" or "x/2" or "1/2" ||
            normalizedPrediction.Contains("home or draw") || normalizedPrediction.Contains("home/draw") ||
            normalizedPrediction.Contains("draw or away") || normalizedPrediction.Contains("draw/away") ||
            normalizedPrediction.Contains("away or draw") || normalizedPrediction.Contains("away/draw") ||
            normalizedPrediction.Contains("home or away") || normalizedPrediction.Contains("home/away"))
        {
            var compactPred = normalizedPrediction.Replace(" ", "").Replace("/", "").Replace("-", "");
            if (compactPred.Contains("1x") || (normalizedPrediction.Contains("home") && normalizedPrediction.Contains("draw")) || normalizedPrediction.Contains("1 or x"))
                return RequestedSportyBetOutcome.DoubleChance1X;
            if (compactPred.Contains("x2") || (normalizedPrediction.Contains("away") && normalizedPrediction.Contains("draw")) || normalizedPrediction.Contains("x or 2"))
                return RequestedSportyBetOutcome.DoubleChanceX2;
            if (compactPred.Contains("12") || (normalizedPrediction.Contains("home") && normalizedPrediction.Contains("away")) || normalizedPrediction.Contains("1 or 2"))
                return RequestedSportyBetOutcome.DoubleChance12;
        }

        // Over / Under 1.5 check
        if (normalizedMarket.Contains("1.5") || normalizedMarket.Contains("15") || normalizedPrediction.Contains("1.5") || normalizedPrediction.Contains("15"))
        {
            return (normalizedPrediction.Contains("under") || normalizedMarket.Contains("under"))
                ? RequestedSportyBetOutcome.Under15
                : RequestedSportyBetOutcome.Over15;
        }

        // BTTS check (handles "BTTS", "BothTeamsScore", "GG/NG", "No BTTS", etc.)
        if (normalizedMarket.Contains("btts") ||
            normalizedMarket.Contains("both teams") ||
            normalizedMarket.Contains("bothteamsscore") ||
            normalizedMarket.Contains("gg") ||
            normalizedPrediction.Contains("btts") ||
            normalizedPrediction.Contains("both teams") ||
            normalizedPrediction is "yes" or "no" or "gg" or "ng")
        {
            var isNo = normalizedPrediction.Contains("no", StringComparison.OrdinalIgnoreCase) ||
                       normalizedPrediction.Contains("ng", StringComparison.OrdinalIgnoreCase) ||
                       normalizedPrediction.Contains("clean sheet", StringComparison.OrdinalIgnoreCase);
            return isNo
                ? RequestedSportyBetOutcome.BttsNo
                : RequestedSportyBetOutcome.BttsYes;
        }

        if (normalizedMarket.Contains("under2.5") || normalizedPrediction.Contains("under 2.5") || normalizedPrediction.Contains("under2.5"))
        {
            return RequestedSportyBetOutcome.Under25;
        }

        if (normalizedMarket.Contains("over2.5") || normalizedPrediction.Contains("over 2.5") || normalizedPrediction.Contains("over2.5"))
        {
            return RequestedSportyBetOutcome.Over25;
        }

        if (normalizedPrediction == "x" || normalizedPrediction.Contains("draw"))
        {
            return RequestedSportyBetOutcome.Draw;
        }

        if (normalizedPrediction.Contains("away") || normalizedPrediction == "2")
        {
            return RequestedSportyBetOutcome.AwayWin;
        }

        if (normalizedPrediction.Contains("home") || normalizedPrediction == "1")
        {
            return RequestedSportyBetOutcome.HomeWin;
        }

        return normalizedMarket.Contains("1x2") ? RequestedSportyBetOutcome.HomeWin : null;
    }

    private static string ToCartMarket(Prediction prediction)
    {
        return prediction.PredictionCategory switch
        {
            "BothTeamsScore" => "BTTS",
            "Over2.5Goals" => "Over2.5",
            "Under2.5Goals" => "Under2.5",
            "Over1.5Goals" => "Over1.5",
            "DoubleChance" => "DoubleChance",
            "Over0.5HT" => "Over0.5HT",
            _ => "1X2"
        };
    }

    private static double ComputeTeamMatchScore(string expectedTeam, string actualTeam)
    {
        return ComputeTokenSimilarity(expectedTeam, actualTeam, TeamNoiseWords);
    }

    private static double ComputeLeagueMatchScore(string expectedLeague, string actualLeague)
    {
        return ComputeTokenSimilarity(expectedLeague, actualLeague, LeagueNoiseWords);
    }

    private static double ComputeTokenSimilarity(
        string? expected,
        string? actual,
        HashSet<string> noiseWords)
    {
        var normalizedExpected = NormalizeValue(expected);
        var normalizedActual = NormalizeValue(actual);
        if (string.IsNullOrWhiteSpace(normalizedExpected) || string.IsNullOrWhiteSpace(normalizedActual))
        {
            return 0d;
        }

        if (string.Equals(normalizedExpected, normalizedActual, StringComparison.Ordinal))
        {
            return 1d;
        }

        var compactExpected = normalizedExpected.Replace(" ", string.Empty, StringComparison.Ordinal);
        var compactActual = normalizedActual.Replace(" ", string.Empty, StringComparison.Ordinal);

        var expectedTokens = Tokenize(normalizedExpected, noiseWords);
        var actualTokens = Tokenize(normalizedActual, noiseWords);
        if (expectedTokens.Count == 0 || actualTokens.Count == 0)
        {
            return 0d;
        }

        var matchedScore = ComputeTokenOverlapScore(expectedTokens, actualTokens);
        var shorterCount = Math.Min(expectedTokens.Count, actualTokens.Count);
        var ratio = shorterCount == 0 ? 0d : matchedScore / shorterCount;

        if (compactExpected.Contains(compactActual, StringComparison.Ordinal) ||
            compactActual.Contains(compactExpected, StringComparison.Ordinal))
        {
            ratio = Math.Max(ratio, 0.88d);
        }

        if (expectedTokens[0] == actualTokens[0] && matchedScore > 0d)
        {
            ratio = Math.Max(ratio, 0.78d);
        }

        return Math.Min(1d, ratio);
    }

    private static double ComputeTokenOverlapScore(List<string> expectedTokens, List<string> actualTokens)
    {
        var usedActual = new bool[actualTokens.Count];
        var score = 0d;

        // Pass 1: exact token matches
        var unmatchedExpected = new List<string>();
        foreach (var expected in expectedTokens)
        {
            var matchedIndex = -1;
            for (var i = 0; i < actualTokens.Count; i++)
            {
                if (!usedActual[i] && string.Equals(expected, actualTokens[i], StringComparison.Ordinal))
                {
                    matchedIndex = i;
                    break;
                }
            }

            if (matchedIndex >= 0)
            {
                usedActual[matchedIndex] = true;
                score += 1.0d;
            }
            else
            {
                unmatchedExpected.Add(expected);
            }
        }

        // Pass 2: 1-character transliteration tolerance for tokens >= 5 chars (e.g. Nicosia / Nikosia)
        foreach (var expected in unmatchedExpected)
        {
            if (expected.Length < 5)
            {
                continue;
            }

            for (var i = 0; i < actualTokens.Count; i++)
            {
                if (usedActual[i] || actualTokens[i].Length < 5)
                {
                    continue;
                }

                if (IsWithinSingleEdit(expected, actualTokens[i]))
                {
                    usedActual[i] = true;
                    score += 0.90d;
                    break;
                }
            }
        }

        return score;
    }

    private static bool IsWithinSingleEdit(string left, string right)
    {
        var lengthDiff = Math.Abs(left.Length - right.Length);
        if (lengthDiff > 1)
        {
            return false;
        }

        int i = 0, j = 0, edits = 0;
        while (i < left.Length && j < right.Length)
        {
            if (left[i] == right[j])
            {
                i++;
                j++;
                continue;
            }

            if (++edits > 1)
            {
                return false;
            }

            if (left.Length > right.Length)
            {
                i++;
            }
            else if (right.Length > left.Length)
            {
                j++;
            }
            else
            {
                i++;
                j++;
            }
        }

        if (i < left.Length || j < right.Length)
        {
            edits++;
        }

        return edits <= 1;
    }

    private static string NormalizeValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = NonWordRegex.Replace(value.ToLowerInvariant(), " ");
        var words = normalized
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => TokenSynonyms.TryGetValue(word, out var replacement) ? replacement : word)
            .ToArray();

        return string.Join(' ', words).Trim();
    }

    private static List<string> Tokenize(string normalizedValue, HashSet<string> noiseWords)
    {
        return normalizedValue
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(word => !noiseWords.Contains(word))
            .ToList();
    }

    private static List<SportyBetFixture> DeduplicateFixturesByEventId(IEnumerable<SportyBetFixture> fixtures)
    {
        return fixtures
            .GroupBy(fixture => fixture.EventId, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
    }

    private static string ExtractLeagueName(JsonElement fixtureElement)
    {
        if (!fixtureElement.TryGetProperty("sport", out var sport) ||
            !sport.TryGetProperty("category", out var category))
        {
            return string.Empty;
        }

        var country = category.TryGetProperty("name", out var categoryName) ? categoryName.GetString() ?? string.Empty : string.Empty;
        var tournament = category.TryGetProperty("tournament", out var tournamentElement) &&
                         tournamentElement.TryGetProperty("name", out var tournamentName)
            ? tournamentName.GetString() ?? string.Empty
            : string.Empty;

        if (string.IsNullOrWhiteSpace(country))
            return tournament;
        if (string.IsNullOrWhiteSpace(tournament))
            return country;

        return $"{country} - {tournament}";
    }

    private static double? TryParseProbability(JsonElement outcomeElement)
    {
        if (!outcomeElement.TryGetProperty("probability", out var probabilityElement))
            return null;

        if (probabilityElement.ValueKind == JsonValueKind.Number && probabilityElement.TryGetDouble(out var numericProbability))
            return numericProbability;

        if (probabilityElement.ValueKind == JsonValueKind.String &&
            double.TryParse(probabilityElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var stringProbability))
            return stringProbability;

        return null;
    }

    private static double? TryParseDecimalOdds(JsonElement outcomeElement)
    {
        foreach (var propertyName in new[] { "odds", "oddValue", "oddsValue", "price", "decimalOdds", "marketOdds" })
        {
            if (!outcomeElement.TryGetProperty(propertyName, out var oddsElement))
            {
                continue;
            }

            if (oddsElement.ValueKind == JsonValueKind.Number && oddsElement.TryGetDouble(out var numericOdds) && numericOdds > 1d)
            {
                return numericOdds;
            }

            if (oddsElement.ValueKind == JsonValueKind.String &&
                double.TryParse(oddsElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var stringOdds) &&
                stringOdds > 1d)
            {
                return stringOdds;
            }
        }

        return null;
    }
}

// ── Internal Models ──

public record SportyBetFixture
{
    public string EventId { get; init; } = "";
    public string League { get; init; } = "";
    public string HomeTeam { get; init; } = "";
    public string AwayTeam { get; init; } = "";
    public DateTime? MatchTimeUtc { get; init; }
    public string HomeOutcomeId { get; init; } = "";
    public string DrawOutcomeId { get; init; } = "";
    public string AwayOutcomeId { get; init; } = "";
    public string BttsYesOutcomeId { get; init; } = "";
    public string BttsNoOutcomeId { get; init; } = "";
    public string Over25OutcomeId { get; init; } = "";
    public string Under25OutcomeId { get; init; } = "";
    public string DoubleChance1XOutcomeId { get; init; } = "";
    public string DoubleChanceX2OutcomeId { get; init; } = "";
    public string DoubleChance12OutcomeId { get; init; } = "";
    public string Over15OutcomeId { get; init; } = "";
    public string Under15OutcomeId { get; init; } = "";
    public string Over05HtOutcomeId { get; init; } = "";
    public string Under05HtOutcomeId { get; init; } = "";
    public double? HomeProbability { get; init; }
    public double? HomeOdds { get; init; }
    public double? DrawProbability { get; init; }
    public double? DrawOdds { get; init; }
    public double? AwayProbability { get; init; }
    public double? AwayOdds { get; init; }
    public double? Over25Probability { get; init; }
    public double? Over25Odds { get; init; }
    public double? Under25Probability { get; init; }
    public double? Under25Odds { get; init; }
    public double? BttsYesProbability { get; init; }
    public double? BttsYesOdds { get; init; }
    public double? BttsNoProbability { get; init; }
    public double? BttsNoOdds { get; init; }
    public double? DoubleChance1XProbability { get; init; }
    public double? DoubleChance1XOdds { get; init; }
    public double? DoubleChanceX2Probability { get; init; }
    public double? DoubleChanceX2Odds { get; init; }
    public double? DoubleChance12Probability { get; init; }
    public double? DoubleChance12Odds { get; init; }
    public double? Over15Probability { get; init; }
    public double? Over15Odds { get; init; }
    public double? Under15Probability { get; init; }
    public double? Under15Odds { get; init; }
    public double? Over05HtProbability { get; init; }
    public double? Over05HtOdds { get; init; }
    public double? Under05HtProbability { get; init; }
    public double? Under05HtOdds { get; init; }
}

public record SportyBetOutcome
{
    public string EventId { get; init; } = "";
    public string OutcomeId { get; init; } = "";
    public string MarketId { get; init; } = "1";
    public string? Specifier { get; init; }
    public string HomeTeam { get; init; } = "";
    public string AwayTeam { get; init; } = "";
}

internal sealed record SportyBetTournamentEntry(
    string TournamentId,
    string CategoryName,
    string TournamentName);

internal sealed record TargetedTournamentFetchResult(
    List<SportyBetFixture> Fixtures,
    HashSet<ResolvedBookingSelection> CoveredSelections,
    bool HitRateLimit,
    bool MadePcEventsRequest)
{
    public static readonly TargetedTournamentFetchResult Empty = new([], [], HitRateLimit: false, MadePcEventsRequest: false);
}

internal sealed record ResolvedBookingSelection(
    BookingSelection OriginalSelection,
    int? PredictionId,
    string HomeTeam,
    string AwayTeam,
    string League,
    string Market,
    string Prediction,
    DateTime? MatchDateTimeUtc,
    DateOnly? MatchLocalDate,
    RequestedSportyBetOutcome? RequestedOutcome)
{
    public string SelectionLabel => $"{HomeTeam} vs {AwayTeam} ({Prediction})";
}

internal sealed record BookingSelectionResolution(
    BookingSelectionMatchStatus Status,
    SportyBetOutcome? Outcome,
    SportyBetFixture? MatchedFixture);

internal sealed record FixtureMatchCandidate(
    SportyBetFixture Fixture,
    double Score,
    TimeSpan? KickoffDelta,
    bool IsCandidate)
{
    public static FixtureMatchCandidate NotCandidate(SportyBetFixture fixture) => new(fixture, 0d, null, false);
}

internal enum BookingSelectionMatchStatus
{
    Matched,
    OutsideTodayWindow,
    NoFixtureFound,
    AmbiguousFixture,
    MarketUnavailable
}

internal enum RequestedSportyBetOutcome
{
    HomeWin,
    Draw,
    AwayWin,
    DoubleChance1X,
    DoubleChanceX2,
    DoubleChance12,
    BttsYes,
    BttsNo,
    Over15,
    Over25,
    Under15,
    Under25,
    Over05HalfTime,
    Under05HalfTime
}
