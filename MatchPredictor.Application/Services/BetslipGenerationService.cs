using Hangfire;
using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Statistics;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Application.Services;

public sealed class BetslipGenerationService : IBetslipGenerationService
{
    private static readonly SemaphoreSlim PrivateSynergyLock = new(1, 1);
    private const string JobResource = "matchpredictor-betslips";
    public const int BankerSlipNumber = 0;
    public const string BankerTierLabel = "Banker (5-10x)";
    public const int RolloverSlipNumber = 10;
    public const string RolloverTierLabel = "Rollover (1.30-1.50x)";
    public const int SmartAccaSlipNumber = BetslipKinds.SmartAccaSlipNumber;
    public const string SmartAccaTierLabel = "Smart Acca (8-20x)";
    public const string DrawsTierLabel = "AI Draws (5)";
    public const int SgmSlipNumber = 20;
    public const string SgmTierLabel = "Bet Builder (SGM)";
    private const double SuppressedCategoryRankingPenalty = 15d;
    private const double HighRiskRankingPenalty = 20d;
    private const double MediumRiskRankingPenalty = 5d;

    private static readonly string[] MainCategories =
    [
        "StraightWin",
        "BothTeamsScore",
        "Over2.5Goals",
        "Under2.5Goals",
        "Over1.5Goals",
        "Over0.5HT",
        "DoubleChance"
    ];

    private readonly ApplicationDbContext _dbContext;
    private readonly ISportyBetBookingService _bookingService;
    private readonly ISourceMarketPricingService _pricingService;
    private readonly IAiAdvisorService _aiAdvisorService;
    private readonly ITeamResolutionService? _teamResolutionService;
    private readonly ISameGameMultiService? _sameGameMultiService;
    private readonly IBetslipCacheInvalidator? _cacheInvalidator;
    private readonly BetslipSettings _settings;
    private readonly PredictionSettings _predictionSettings;
    private readonly double _minimumEdge;
    private readonly double _ladderMinimumEdge;
    private readonly ILogger<BetslipGenerationService> _logger;

    public BetslipGenerationService(
        ApplicationDbContext dbContext,
        ISportyBetBookingService bookingService,
        ISourceMarketPricingService pricingService,
        IAiAdvisorService aiAdvisorService,
        IOptions<BetslipSettings> options,
        ILogger<BetslipGenerationService> logger,
        IOptions<PredictionSettings>? predictionOptions = null,
        ITeamResolutionService? teamResolutionService = null,
        ISameGameMultiService? sameGameMultiService = null,
        IBetslipCacheInvalidator? cacheInvalidator = null)
    {
        _dbContext = dbContext;
        _bookingService = bookingService;
        _pricingService = pricingService;
        _aiAdvisorService = aiAdvisorService;
        _teamResolutionService = teamResolutionService;
        _sameGameMultiService = sameGameMultiService;
        _cacheInvalidator = cacheInvalidator;
        _settings = options.Value;
        _predictionSettings = predictionOptions?.Value ?? new PredictionSettings();
        _logger = logger;
        _minimumEdge = _predictionSettings.ValueBetMinimumEdge;
        _ladderMinimumEdge = Math.Clamp(_settings.LadderMinimumEdge, 0d, 1d);
    }

    [AutomaticRetry(OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    [DisableConcurrentExecution(JobResource, 3600)]
    public async Task GenerateDailyBetslipsAsync(string? runLabel = null)
    {
        var settings = _settings;
        var today = DateTimeProvider.GetLocalDate();
        var nowUtc = DateTime.UtcNow;
        var normalizedRunLabel = NormalizeRunLabel(runLabel, DateTimeProvider.GetLocalTime());
        var dayKind = today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
            ? BetslipDayKinds.Weekend
            : BetslipDayKinds.Weekday;

        try
        {
            var kickoffCutoff = nowUtc.AddMinutes(settings.MinMinutesBeforeKickoff);
            var predictions = await LoadTodayPredictionsAsync(today, kickoffCutoff);
            var suppressedCategories = await LoadSuppressedCategoriesAsync(predictions.Count);
            var coldPockets = await LoadColdPocketsAsync(predictions.Count);

            _logger.LogInformation(
                "Betslip generation started for {Date} ({DayKind}/{RunLabel}): {PredictionCount} published predictions past kickoff cutoff ({CutoffMinutes} min).",
                today,
                dayKind,
                normalizedRunLabel,
                predictions.Count,
                settings.MinMinutesBeforeKickoff);

            var composed = new List<ComposedBetslip>();
            IReadOnlyList<SourceMarketFixture> sourceFixtures = [];
            try
            {
                sourceFixtures = await _pricingService.GetTodaySourceMarketFixturesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Live SportyBet pricing unavailable; banker and ladder slips will be skipped.");
            }

            var universe = await BuildLiveQuotedUniverseAsync(predictions, sourceFixtures);
            var (ranked, aiPassedCount) = await ScreenLiveQuotedUniverseAsync(universe);
            ranked = ApplySuppressedCategoryRankingPenalty(ranked, suppressedCategories);
            ranked = ApplyColdPocketRankingPenalty(ranked, coldPockets);
            ranked = ApplyRiskAuditGuardrails(ranked);
            var mainPool = CollapseOnePerFixture(
                ranked.Where(p => MainCategories.Contains(p.Candidate.PredictionCategory)).ToList());
            var drawPool = ranked
                .Where(p => string.Equals(p.Candidate.PredictionCategory, "Draw", StringComparison.OrdinalIgnoreCase))
                .ToList();

            LogComposeFunnel(universe, mainPool, aiPassedCount);

            var (morningRolloverFixtures, morningBankerFixtures, morningLadderFixtures) =
                await LoadMorningUsedFixturesAsync(today, normalizedRunLabel);

            var rolloverPool = ExcludeUsedFixtures(mainPool, morningRolloverFixtures);
            var rollover = await ComposeRolloverFromPassersAsync(rolloverPool, settings);
            var rolloverSource = rollover is not null ? "fresh" : (string?)null;
            if (rollover is null && morningRolloverFixtures.Count > 0)
            {
                rollover = await ComposeRolloverFromPassersAsync(mainPool, settings);
                if (rollover is not null)
                {
                    rolloverSource = "reuse";
                }
            }
            if (rollover is not null)
            {
                _logger.LogInformation("Rollover composed with source={RolloverSource}.", rolloverSource);
                composed.Add(rollover);
            }

            var usedFixtureKeys = CollectFixtureKeys(composed);
            UnionFixtureKeys(usedFixtureKeys, morningRolloverFixtures);

            var mainPassers = FilterByCategory(mainPool, MainCategories);
            var freshBankerKeys = new HashSet<string>(usedFixtureKeys, StringComparer.OrdinalIgnoreCase);
            UnionFixtureKeys(freshBankerKeys, morningBankerFixtures);
            var banker = await ComposeBankerFromPassersAsync(
                ExcludeUsedFixtures(mainPassers, freshBankerKeys),
                settings);
            var bankerSource = banker is not null ? "fresh" : (string?)null;
            if (banker is null && morningBankerFixtures.Count > 0)
            {
                banker = await ComposeBankerFromPassersAsync(
                    ExcludeUsedFixtures(mainPassers, usedFixtureKeys),
                    settings);
                if (banker is not null)
                {
                    bankerSource = "reuse";
                }
            }
            if (banker is not null)
            {
                _logger.LogInformation("Banker composed with source={BankerSource}.", bankerSource);
                composed.Add(banker);
            }

            AddFixtureKeys(usedFixtureKeys, composed.Where(s => s.IsBanker));

            var freshLadderKeys = new HashSet<string>(usedFixtureKeys, StringComparer.OrdinalIgnoreCase);
            UnionFixtureKeys(freshLadderKeys, morningLadderFixtures);
            var ladderPassers = ExcludeUsedFixtures(
                FilterByCategory(mainPool, MainCategories),
                freshLadderKeys);
            if (_ladderMinimumEdge > 0d)
            {
                ladderPassers = FilterByMinimumEdge(ladderPassers, _ladderMinimumEdge);
            }
            var bands = dayKind == BetslipDayKinds.Weekend
                ? WeekendPayoutSlipComposer.BuildWeekendPlan(settings)
                : WeekendPayoutSlipComposer.BuildWeekdayPlan(settings);

            _logger.LogInformation(
                "Ladder pool after exclusivity and edge gate: {PoolCount} live-quoted picks ({RemovedCount} removed from main).",
                ladderPassers.Count,
                FilterByCategory(mainPool, MainCategories).Count - ladderPassers.Count);

            _logger.LogInformation(
                "Ladder pool ready: {PoolCount} live-quoted picks for {BandCount} band(s).",
                ladderPassers.Count,
                bands.Count);

            var ladderSlips = await ComposeLadderWithResilienceAsync(ladderPassers, bands, settings);
            var ladderSource = ladderSlips.Count > 0 ? "fresh" : (string?)null;
            if (ladderSlips.Count == 0 && morningLadderFixtures.Count > 0)
            {
                var reusePassers = IncludeOnlyFixtures(
                    ExcludeUsedFixtures(FilterByCategory(mainPool, MainCategories), usedFixtureKeys),
                    morningLadderFixtures);
                if (reusePassers.Count == 0)
                {
                    reusePassers = ExcludeUsedFixtures(
                        FilterByCategory(mainPool, MainCategories),
                        usedFixtureKeys);
                }

                if (_ladderMinimumEdge > 0d)
                {
                    reusePassers = FilterByMinimumEdge(reusePassers, _ladderMinimumEdge);
                }

                ladderSlips = await ComposeLadderWithResilienceAsync(reusePassers, bands, settings);
                if (ladderSlips.Count > 0)
                {
                    ladderSource = "reuse";
                }
            }

            if (ladderSlips.Count > 0)
            {
                _logger.LogInformation("Ladder composed with source={LadderSource}.", ladderSource);
            }

            composed.AddRange(ladderSlips);
            AddFixtureKeys(usedFixtureKeys, ladderSlips);

            var omittedBands = bands
                .Where(b => ladderSlips.All(s => s.SlipNumber != b.SlipNumber))
                .Select(b => b.Title)
                .ToList();
            if (ladderSlips.Count > 0)
            {
                var builtSummary = string.Join(
                    "; ",
                    ladderSlips.Select(s =>
                        $"{s.Title} {s.Selections.Count} legs {(s.TargetCombinedOdds is double odds ? $"{odds:0.##}x" : "n/a")}"));
                _logger.LogInformation("Ladder bands composed: {BuiltSummary}.", builtSummary);
            }

            if (omittedBands.Count > 0)
            {
                _logger.LogInformation(
                    "Ladder bands omitted (could not hit odds band): {Omitted}.",
                    string.Join(", ", omittedBands));
            }
            else if (bands.Count > 0 && ladderSlips.Count == 0)
            {
                _logger.LogInformation("Ladder bands omitted: none of the {BandCount} band(s) could be packed.", bands.Count);
            }

            var drawSlip = (ComposedBetslip?)null;
            if (dayKind == BetslipDayKinds.Weekend)
            {
                drawSlip = await ComposeDrawFromPassersAsync(
                    drawPool,
                    settings,
                    usedFixtureKeys);
                if (drawSlip is not null)
                {
                    composed.Add(drawSlip);
                }
            }

            if (settings.EnableSmartAccaSlip)
            {
                var smartAcca = ComposeSmartAccaFromPassers(
                    ExcludeUsedFixtures(mainPassers, usedFixtureKeys),
                    settings);
                if (smartAcca is not null)
                {
                    composed.Add(smartAcca);
                    AddFixtureKeys(usedFixtureKeys, [smartAcca]);
                }
            }

            if (settings.EnableCuratedSgmSlip && _sameGameMultiService != null)
            {
                var sgmSlip = ComposeCuratedSgmSlip(predictions);
                if (sgmSlip is not null)
                {
                    composed.Add(sgmSlip);
                }
            }

            // Compose the 6 private synergy slips (risk-audited bettable pool + full fixture trigger signals)
            try
            {
                var allTriggerSignals = await LoadTodayTriggerSignalsAsync(today, kickoffCutoff);
                var synergyBettable = BuildRiskAuditedSynergyCandidates(universe, predictions, coldPockets);
                var synergySlips = SynergyBetslipComposer.ComposeSynergySlips(
                    synergyBettable,
                    settings.Synergy,
                    allTriggerSignals);
                composed.AddRange(synergySlips);
                _logger.LogInformation(
                    "Composed {Count} private synergy slips from {BettableCount} audited candidates and {SignalCount} trigger signals.",
                    synergySlips.Count,
                    synergyBettable.Count,
                    allTriggerSignals.Count);
            }
            catch (Exception synEx)
            {
                _logger.LogWarning(synEx, "Failed to compose private synergy slips; continuing with main slips.");
            }

            var betslipSet = new BetslipSet
            {
                SlipLocalDate = today,
                GeneratedAtUtc = nowUtc,
                RunLabel = normalizedRunLabel,
                DayKind = dayKind,
                IsCurrent = true,
                SlipCount = 0,
                Slips = []
            };

            foreach (var slip in composed)
            {
                if (slip.Selections.Count == 0)
                {
                    if (slip.IsSynergy)
                    {
                        betslipSet.Slips.Add(BuildEmptySynergySlipEntity(slip));
                    }
                    continue;
                }

                // Avoid 6 doomed sequential SportyBet booking calls when SportyBet pricing feed is completely down
                if (slip.IsSynergy && sourceFixtures.Count == 0)
                {
                    betslipSet.Slips.Add(BuildUnbookedSynergySlipEntity(slip, "SportyBet pricing feed unavailable; retry when live."));
                    continue;
                }

                var entity = await BookAndBuildSlipAsync(slip, settings);
                if (entity is null)
                {
                    _logger.LogInformation(
                        "Dropped slip {SlipNumber} '{Title}' after booking left the advertised odds band.",
                        slip.SlipNumber,
                        slip.Title);
                    continue;
                }

                betslipSet.Slips.Add(entity);

                var bookedCount = entity.Selections.Count(s => s.WasBooked);
                _logger.LogInformation(
                    "Booked slip {SlipNumber} '{Title}': {Status} ({BookedCount}/{SelectionCount}), code={CodePresent}, private={IsPrivate}.",
                    entity.SlipNumber,
                    entity.Title,
                    entity.BookingStatus,
                    bookedCount,
                    entity.SelectionCount,
                    string.IsNullOrWhiteSpace(entity.BookingCode) ? "absent" : "present",
                    entity.IsPrivate);
            }

            betslipSet.SlipCount = betslipSet.Slips.Count(s => !s.IsPrivate);

            var previousSets = await _dbContext.BetslipSets
                .Where(s => s.SlipLocalDate == today && s.IsCurrent)
                .ToListAsync();
            foreach (var previous in previousSets)
            {
                previous.IsCurrent = false;
            }

            await _dbContext.BetslipSets.AddAsync(betslipSet);
            await _dbContext.SaveChangesAsync();
            _cacheInvalidator?.InvalidateAllBetslipCaches();

            var hasRollover = betslipSet.Slips.Any(IsRolloverSlip);
            var hasBanker = betslipSet.Slips.Any(IsBankerSlip);
            var ladderPersisted = betslipSet.Slips.Count(IsLadderSlip);
            var hasDraws = betslipSet.Slips.Any(IsDrawSlip);
            var synergyPersisted = betslipSet.Slips.Count(IsSynergySlip);

            _logger.LogInformation(
                "Betslip generation finished: {SlipCount} public slips persisted (rollover={HasRollover}, banker={HasBanker}, ladder={LadderCount}, draws={HasDraws}, synergy={SynergyCount}).",
                betslipSet.SlipCount,
                hasRollover ? "yes" : "no",
                hasBanker ? "yes" : "no",
                ladderPersisted,
                hasDraws ? "yes" : "no",
                synergyPersisted);

            await LogStatusAsync(
                "Success",
                $"Generated {betslipSet.SlipCount} betslips for {today:yyyy-MM-dd} ({dayKind}/{normalizedRunLabel}).");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Betslip generation failed for {Date}.", today);
            await LogStatusAsync("Failed", ex.Message);
            throw;
        }
    }

    /// <summary>
    /// Fast, concurrency-safe on-demand refresh that regenerates and books ONLY the 6 private Synergy
    /// slips on today's active BetslipSet without touching or overwriting public slips.
    /// </summary>
    public async Task GeneratePrivateSynergySlipsOnlyAsync(CancellationToken ct = default)
    {
        if (!await PrivateSynergyLock.WaitAsync(TimeSpan.FromSeconds(2), ct))
        {
            throw new InvalidOperationException("A private synergy refresh is already in progress. Please wait a few seconds and reload.");
        }

        try
        {
            var settings = _settings;
            var today = DateTimeProvider.GetLocalDate();
            var nowUtc = DateTime.UtcNow;
            var kickoffCutoff = nowUtc.AddMinutes(settings.MinMinutesBeforeKickoff);
            var predictions = await LoadTodayPredictionsAsync(today, kickoffCutoff);
            var coldPockets = await LoadColdPocketsAsync(predictions.Count);
            var allTriggerSignals = await LoadTodayTriggerSignalsAsync(today, kickoffCutoff);

            IReadOnlyList<SourceMarketFixture> sourceFixtures = [];
            try
            {
                sourceFixtures = await _pricingService.GetTodaySourceMarketFixturesAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Live SportyBet pricing unavailable during private synergy refresh.");
            }

            var universe = await BuildLiveQuotedUniverseAsync(predictions, sourceFixtures);
            var synergyBettable = BuildRiskAuditedSynergyCandidates(universe, predictions, coldPockets);
            var composedSynergy = SynergyBetslipComposer.ComposeSynergySlips(
                synergyBettable,
                settings.Synergy,
                allTriggerSignals);

            var bookedEntities = new List<Betslip>(composedSynergy.Count);
            foreach (var slip in composedSynergy)
            {
                if (slip.Selections.Count == 0)
                {
                    bookedEntities.Add(BuildEmptySynergySlipEntity(slip));
                    continue;
                }

                if (sourceFixtures.Count == 0)
                {
                    bookedEntities.Add(BuildUnbookedSynergySlipEntity(slip, "SportyBet pricing feed unavailable; retry when live."));
                    continue;
                }

                var entity = await BookAndBuildSlipAsync(slip, settings);
                if (entity is not null)
                {
                    bookedEntities.Add(entity);
                }
            }

            var targetSet = await _dbContext.BetslipSets
                .Include(s => s.Slips)
                    .ThenInclude(sl => sl.Selections)
                .Where(s => s.SlipLocalDate == today && s.IsCurrent)
                .OrderByDescending(s => s.GeneratedAtUtc)
                .FirstOrDefaultAsync(ct);

            if (targetSet is null)
            {
                var dayKind = today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                    ? BetslipDayKinds.Weekend
                    : BetslipDayKinds.Weekday;
                targetSet = new BetslipSet
                {
                    SlipLocalDate = today,
                    GeneratedAtUtc = nowUtc,
                    RunLabel = NormalizeRunLabel(null, DateTimeProvider.GetLocalTime()),
                    DayKind = dayKind,
                    IsCurrent = true,
                    SlipCount = 0,
                    Slips = bookedEntities
                };
                await _dbContext.BetslipSets.AddAsync(targetSet, ct);
            }
            else
            {
                var existingSynergy = targetSet.Slips
                    .Where(s => s.IsPrivate && BetslipKinds.IsSynergySlip(s))
                    .ToList();
                foreach (var old in existingSynergy)
                {
                    targetSet.Slips.Remove(old);
                    _dbContext.Betslips.Remove(old);
                }

                foreach (var fresh in bookedEntities)
                {
                    fresh.BetslipSetId = targetSet.Id;
                    targetSet.Slips.Add(fresh);
                }
            }

            await _dbContext.SaveChangesAsync(ct);
            _cacheInvalidator?.InvalidateAllBetslipCaches();
            _logger.LogInformation("Private synergy-only refresh persisted {Count} slips on BetslipSet {SetId}.", bookedEntities.Count, targetSet.Id);
        }
        finally
        {
            PrivateSynergyLock.Release();
        }
    }

    /// <summary>
    /// Re-books a single private synergy slip in place without regenerating public or sibling slips.
    /// </summary>
    public async Task<Betslip?> RebookPrivateSlipAsync(int betslipId, CancellationToken ct = default)
    {
        var slip = await _dbContext.Betslips
            .Include(s => s.Selections)
            .FirstOrDefaultAsync(s => s.Id == betslipId && s.IsPrivate, ct);

        if (slip is null || slip.Selections.Count == 0)
        {
            return null;
        }

        var bookingSelections = slip.Selections.Select(s => new BookingSelection
        {
            PredictionId = s.PredictionId,
            HomeTeam = s.HomeTeam,
            AwayTeam = s.AwayTeam,
            League = s.League,
            Market = s.Market,
            Prediction = s.PredictedOutcome,
            MatchDateTimeUtc = s.MatchDateTimeUtc
        }).ToList();

        BookingResult bookingResult;
        try
        {
            bookingResult = await _bookingService.BookGamesAsync(bookingSelections);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Single-slip rebook failed for private Betslip {SlipId}.", betslipId);
            bookingResult = new BookingResult { Success = false, Message = "SportyBet re-booking failed." };
        }

        var unresolvedIds = bookingResult.UnresolvedSelections
            .Where(u => u.PredictionId.HasValue)
            .Select(u => u.PredictionId!.Value)
            .ToHashSet();

        foreach (var selection in slip.Selections)
        {
            if (!bookingResult.Success || string.IsNullOrWhiteSpace(bookingResult.BookingCode))
            {
                selection.WasBooked = false;
            }
            else if (unresolvedIds.Count > 0)
            {
                selection.WasBooked = selection.PredictionId.HasValue && !unresolvedIds.Contains(selection.PredictionId.Value);
            }
            else
            {
                selection.WasBooked = true;
            }
        }

        var bookedCount = slip.Selections.Count(s => s.WasBooked);
        slip.BookingCode = bookingResult.BookingCode ?? string.Empty;
        slip.BookingUrl = !string.IsNullOrWhiteSpace(bookingResult.BookingUrl)
            ? bookingResult.BookingUrl
            : !string.IsNullOrWhiteSpace(slip.BookingCode)
                ? $"https://www.sportybet.com/ng/?shareCode={slip.BookingCode}"
                : string.Empty;
        slip.BookingStatus = bookingResult.Success && !string.IsNullOrWhiteSpace(slip.BookingCode)
            ? (bookedCount < slip.Selections.Count ? BetslipBookingStatuses.Partial : BetslipBookingStatuses.Booked)
            : BetslipBookingStatuses.Failed;
        slip.StatusMessage = bookingResult.Message ?? string.Empty;

        var bookedOdds = slip.Selections
            .Where(s => s.WasBooked && s.DecimalOdds is > 1)
            .Select(s => s.DecimalOdds!.Value)
            .ToList();
        slip.CombinedDecimalOdds = bookedOdds.Count > 0
            ? bookedOdds.Aggregate(1d, (acc, odds) => acc * odds)
            : null;

        await _dbContext.SaveChangesAsync(ct);
        _cacheInvalidator?.InvalidateAllBetslipCaches();
        return slip;
    }

    private async Task<List<BetslipComposerCandidate>> LoadTodayTriggerSignalsAsync(DateOnly today, DateTime kickoffCutoffUtc)
    {
        // Load ALL current-revision predictions for today's upcoming matches (including unpublished trigger signals
        // such as Draw or Over 2.5) so cross-market synergy conditions never suffer false negatives.
        var allPredictions = await _dbContext.Predictions
            .AsNoTracking()
            .Where(p =>
                p.MatchLocalDate == today &&
                p.IsCurrentRevision &&
                (p.MatchDateTime == null || p.MatchDateTime > kickoffCutoffUtc))
            .ToListAsync();

        return allPredictions
            .Where(p => !UnsupportedFixtureFilter.IsBookingsFixture(p.HomeTeam, p.AwayTeam))
            .Select(p => ToCandidate(p, new Dictionary<int, double>()))
            .ToList();
    }

    private static List<BetslipComposerCandidate> BuildRiskAuditedSynergyCandidates(
        IReadOnlyList<LiveQuotedCandidate> universe,
        IReadOnlyList<Prediction> publishedPredictions,
        IReadOnlyDictionary<(string Category, string League), ColdPocketSuppressionProfile> coldPockets)
    {
        bool IsSafeForSynergy(Prediction prediction)
        {
            if (prediction.RecommendPublish == false)
            {
                return false;
            }

            if (string.Equals(prediction.RiskLevel, "high", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var leagueKey = (prediction.League ?? string.Empty).Trim().ToLowerInvariant();
            if (coldPockets.TryGetValue((prediction.PredictionCategory, leagueKey), out var pocket) &&
                pocket.BetslipPenalty >= 15d)
            {
                return false;
            }

            return true;
        }

        if (universe.Count > 0)
        {
            return universe
                .Where(u => IsSafeForSynergy(u.Prediction))
                .Select(u => u.Candidate)
                .ToList();
        }

        return publishedPredictions
            .Where(IsSafeForSynergy)
            .Select(p => ToCandidate(p, new Dictionary<int, double>()))
            .ToList();
    }

    private static Betslip BuildEmptySynergySlipEntity(ComposedBetslip slip) =>
        new()
        {
            SlipNumber = slip.SlipNumber,
            Title = slip.Title,
            TierLabel = slip.TierLabel,
            TargetMinSelections = 1,
            TargetMaxSelections = slip.TargetMaxSelections,
            SelectionCount = 0,
            BookingCode = string.Empty,
            BookingUrl = string.Empty,
            BookingStatus = BetslipBookingStatuses.Failed,
            StatusMessage = slip.ShortfallNote ?? "No qualifying fixtures today",
            CombinedDecimalOdds = null,
            AiSummary = slip.AiSummary,
            Selections = [],
            IsPrivate = true
        };

    private static Betslip BuildUnbookedSynergySlipEntity(ComposedBetslip slip, string reason) =>
        new()
        {
            SlipNumber = slip.SlipNumber,
            Title = slip.Title,
            TierLabel = slip.TierLabel,
            TargetMinSelections = 1,
            TargetMaxSelections = slip.TargetMaxSelections,
            SelectionCount = slip.Selections.Count,
            BookingCode = string.Empty,
            BookingUrl = string.Empty,
            BookingStatus = BetslipBookingStatuses.Failed,
            StatusMessage = reason,
            EarliestKickoffUtc = slip.Selections
                .Where(s => s.MatchDateTimeUtc.HasValue)
                .Select(s => (DateTime?)s.MatchDateTimeUtc!.Value)
                .DefaultIfEmpty(null)
                .Min(),
            CombinedDecimalOdds = null,
            AiSummary = slip.AiSummary,
            IsPrivate = true,
            Selections = slip.Selections.Select(c => new BetslipSelection
            {
                PredictionId = c.PredictionId,
                League = c.League,
                HomeTeam = c.HomeTeam,
                AwayTeam = c.AwayTeam,
                Market = c.Market,
                PredictedOutcome = c.PredictedOutcome,
                ConfidenceScore = c.Confidence,
                MatchDateTimeUtc = c.MatchDateTimeUtc,
                DecimalOdds = c.DecimalOdds,
                AiNote = c.AiNote,
                WasBooked = false
            }).ToList()
        };

    private async Task<IReadOnlyDictionary<string, PublishedMarketSuppressor.SuppressDecision>> LoadSuppressedCategoriesAsync(
        int predictionCount)
    {
        if (predictionCount == 0)
        {
            return new Dictionary<string, PublishedMarketSuppressor.SuppressDecision>(StringComparer.OrdinalIgnoreCase);
        }

        var suppressed = await PublishedMarketSuppressor.EvaluateAsync(_dbContext, _predictionSettings);
        foreach (var entry in suppressed.Values)
        {
            _logger.LogWarning(
                "Betslip soft-suppress for {Category}: {Reason} (settled={Settled}, clvSamples={ClvSamples}). Down-ranking, not removing.",
                entry.Category,
                entry.Reason,
                entry.SettledCount,
                entry.ClvSampleCount);
        }

        return suppressed;
    }

    private static List<LiveQuotedCandidate> ApplySuppressedCategoryRankingPenalty(
        List<LiveQuotedCandidate> ranked,
        IReadOnlyDictionary<string, PublishedMarketSuppressor.SuppressDecision> suppressed)
    {
        if (ranked.Count == 0 || suppressed.Count == 0)
        {
            return ranked;
        }

        return ranked
            .Select(candidate =>
            {
                if (!suppressed.ContainsKey(candidate.Candidate.PredictionCategory))
                {
                    return candidate;
                }

                var current = candidate.Candidate.ResearchScore ?? (double)candidate.Candidate.Confidence * 100d;
                return candidate with
                {
                    Candidate = WithResearchScore(
                        candidate.Candidate,
                        Math.Max(0d, current - SuppressedCategoryRankingPenalty))
                };
            })
            .OrderByDescending(p => p.Candidate.ResearchScore ?? (double)p.Candidate.Confidence)
            .ThenBy(p => p.Prediction.Id)
            .ToList();
    }

    private async Task<IReadOnlyDictionary<(string Category, string League), ColdPocketSuppressionProfile>> LoadColdPocketsAsync(
        int predictionCount)
    {
        if (predictionCount == 0)
        {
            return new Dictionary<(string Category, string League), ColdPocketSuppressionProfile>();
        }

        var coldPockets = await PublishedMarketSuppressor.EvaluateColdPocketsAsync(_dbContext);
        foreach (var entry in coldPockets.Values)
        {
            _logger.LogInformation(
                "Betslip cold-pocket down-ranking active for {Market} in {League}: {Reason}.",
                entry.Market,
                entry.League,
                entry.Reason);
        }

        return coldPockets;
    }

    private static List<LiveQuotedCandidate> ApplyColdPocketRankingPenalty(
        List<LiveQuotedCandidate> ranked,
        IReadOnlyDictionary<(string Category, string League), ColdPocketSuppressionProfile> coldPockets)
    {
        if (ranked.Count == 0 || coldPockets.Count == 0)
        {
            return ranked;
        }

        return ranked
            .Select(item =>
            {
                var leagueKey = (item.Prediction.League ?? string.Empty).Trim().ToLowerInvariant();
                if (!coldPockets.TryGetValue((item.Candidate.PredictionCategory, leagueKey), out var pocket) ||
                    pocket.BetslipPenalty <= 0)
                {
                    return item;
                }

                var current = item.Candidate.ResearchScore ?? (double)item.Candidate.Confidence * 100d;
                return item with
                {
                    Candidate = WithResearchScore(
                        item.Candidate,
                        Math.Max(0d, current - pocket.BetslipPenalty))
                };
            })
            .OrderByDescending(p => p.Candidate.ResearchScore ?? (double)p.Candidate.Confidence)
            .ThenBy(p => p.Prediction.Id)
            .ToList();
    }

    private List<LiveQuotedCandidate> ApplyRiskAuditGuardrails(List<LiveQuotedCandidate> ranked)
    {
        if (ranked.Count == 0)
        {
            return ranked;
        }

        var excludedCount = 0;
        var filtered = new List<LiveQuotedCandidate>(ranked.Count);
        foreach (var item in ranked)
        {
            if (item.Prediction.RecommendPublish == false)
            {
                excludedCount++;
                continue;
            }

            var penalty = item.Prediction.RiskLevel?.ToLowerInvariant() switch
            {
                "high" => HighRiskRankingPenalty,
                "medium" => MediumRiskRankingPenalty,
                _ => 0d
            };

            if (penalty <= 0d)
            {
                filtered.Add(item);
                continue;
            }

            var current = item.Candidate.ResearchScore ?? (double)item.Candidate.Confidence * 100d;
            filtered.Add(item with
            {
                Candidate = WithResearchScore(item.Candidate, Math.Max(0d, current - penalty))
            });
        }

        if (excludedCount > 0)
        {
            _logger.LogInformation(
                "Risk auditor excluded {ExcludedCount} pick(s) with RecommendPublish=false from automated betslip composition.",
                excludedCount);
        }

        return filtered
            .OrderByDescending(p => p.Candidate.ResearchScore ?? (double)p.Candidate.Confidence)
            .ThenBy(p => p.Prediction.Id)
            .ToList();
    }

    private async Task<List<Prediction>> LoadTodayPredictionsAsync(DateOnly today, DateTime kickoffCutoffUtc)
    {
        var predictions = await _dbContext.Predictions
            .AsNoTracking()
            .Where(p =>
                p.MatchLocalDate == today &&
                p.IsCurrentRevision &&
                p.WasPublished &&
                (p.MatchDateTime == null || p.MatchDateTime > kickoffCutoffUtc))
            .ToListAsync();

        return predictions
            .Where(p => !UnsupportedFixtureFilter.IsBookingsFixture(p.HomeTeam, p.AwayTeam))
            .ToList();
    }

    public static bool IsRolloverSlip(Betslip slip) => BetslipKinds.IsRolloverSlip(slip);

    public static bool IsBankerSlip(Betslip slip) => BetslipKinds.IsBankerSlip(slip);

    public static bool IsDrawSlip(Betslip slip) => BetslipKinds.IsDrawSlip(slip);

    public static bool IsLadderSlip(Betslip slip) => BetslipKinds.IsLadderSlip(slip);

    public static bool IsSmartAccaSlip(Betslip slip) => BetslipKinds.IsSmartAccaSlip(slip);

    public static bool IsBetBuilderSlip(Betslip slip) => BetslipKinds.IsBetBuilderSlip(slip);

    public static bool IsSynergySlip(Betslip slip) => BetslipKinds.IsSynergySlip(slip);

    private async Task<ComposedBetslip?> ComposeRolloverFromPassersAsync(
        IReadOnlyList<LiveQuotedCandidate> mainPool,
        BetslipSettings settings)
    {
        var minOdds = settings.RolloverMinOdds;
        var maxOdds = settings.RolloverMaxOdds;
        var pool = FilterByCategory(mainPool, MainCategories)
            .Where(p => p.Candidate.DecimalOdds is double odds &&
                        BankerSlipComposer.IsWithinOddsRange(odds, minOdds, maxOdds))
            .OrderByDescending(p => p.Candidate.ResearchScore ?? (double)p.Candidate.Confidence)
            .ThenBy(p => p.Prediction.Id)
            .ToList();

        var usedFallback = false;
        if (pool.Count == 0)
        {
            minOdds = settings.RolloverFallbackMinOdds;
            maxOdds = settings.RolloverFallbackMaxOdds;
            pool = FilterByCategory(mainPool, MainCategories)
                .Where(p => p.Candidate.DecimalOdds is double odds &&
                            BankerSlipComposer.IsWithinOddsRange(odds, minOdds, maxOdds))
                .OrderBy(p => p.Candidate.DecimalOdds ?? double.MaxValue)
                .ThenByDescending(p => p.Candidate.ResearchScore ?? (double)p.Candidate.Confidence)
                .ThenBy(p => p.Prediction.Id)
                .ToList();
            usedFallback = pool.Count > 0;
        }

        if (pool.Count == 0)
        {
            _logger.LogInformation(
                "Rollover skipped: no live-quoted main-market pick in {MinOdds:0.##}-{MaxOdds:0.##}x (primary {PrimaryMin:0.##}-{PrimaryMax:0.##}x).",
                settings.RolloverFallbackMinOdds,
                settings.RolloverFallbackMaxOdds,
                settings.RolloverMinOdds,
                settings.RolloverMaxOdds);
            return null;
        }

        if (usedFallback)
        {
            _logger.LogInformation(
                "Rollover using fallback band {MinOdds:0.##}-{MaxOdds:0.##}x (primary {PrimaryMin:0.##}-{PrimaryMax:0.##}x empty).",
                minOdds,
                maxOdds,
                settings.RolloverMinOdds,
                settings.RolloverMaxOdds);
        }

        var shortlistSize = Math.Clamp(settings.RolloverShortlistSize, 1, 50);
        var shortlist = pool.Take(shortlistSize).ToList();

        _logger.LogInformation(
            "Rollover compose pool: {PoolCount} live-quoted shorts in {MinOdds:0.##}-{MaxOdds:0.##}x; shortlist={ShortlistCount}.",
            pool.Count,
            minOdds,
            maxOdds,
            shortlist.Count);

        var selected = shortlist[0].Candidate;
        var aiVetted = false;
        var riskNote = string.Empty;
        var shortfallNotes = new List<string>();
        if (usedFallback)
        {
            shortfallNotes.Add($"Widened rollover range to {minOdds:0.##}-{maxOdds:0.##}x.");
        }

        try
        {
            var signalByPredictionId = await LoadSignalSummariesAsync(shortlist.Select(p => p.Prediction).ToList());
            var aiRequests = shortlist.Select(x =>
            {
                signalByPredictionId.TryGetValue(x.Prediction.Id, out var signal);
                return new BankerPickRequest
                {
                    PredictionId = x.Candidate.PredictionId,
                    League = x.Candidate.League,
                    HomeTeam = x.Candidate.HomeTeam,
                    AwayTeam = x.Candidate.AwayTeam,
                    Market = x.Candidate.Market,
                    PredictedOutcome = x.Candidate.PredictedOutcome,
                    PredictionCategory = x.Candidate.PredictionCategory,
                    Confidence = x.Candidate.Confidence,
                    DecimalOdds = x.Candidate.DecimalOdds ?? 0d,
                    MatchDateTimeUtc = x.Candidate.MatchDateTimeUtc,
                    SignalSummary = signal?.Summary,
                    AllSignalsAlign = signal?.AllSignalsAlign,
                    ModelDivergesFromBookmaker = signal?.ModelDivergesFromBookmaker,
                    ResearchScore = x.Candidate.ResearchScore,
                    ScreenReason = x.Candidate.AiNote
                };
            }).ToList();

            var aiResult = await _aiAdvisorService.SelectRolloverPickAsync(aiRequests, minOdds, maxOdds);
            var validated = TryValidateRolloverAiPick(
                aiResult,
                shortlist.Select(p => p.Candidate).ToList(),
                minOdds,
                maxOdds);

            if (validated is not null)
            {
                selected = validated.Value.Selection;
                riskNote = validated.Value.RiskNote;
                aiVetted = true;
            }
            else
            {
                shortfallNotes.Add("AI rollover selection invalid or unavailable; using the top remaining short (not AI-vetted).");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rollover AI selection failed; using the top remaining short.");
            shortfallNotes.Add("AI rollover selection failed; using the top remaining short (not AI-vetted).");
        }

        if (!aiVetted && string.IsNullOrWhiteSpace(riskNote))
        {
            riskNote = "Single stack-it-all rollover. Not AI-vetted.";
        }

        var combined = selected.DecimalOdds ?? 0d;
        _logger.LogInformation(
            "Rollover composed: 1 leg, {CombinedOdds:0.##}x ({MinOdds:0.##}-{MaxOdds:0.##}x), AI vetted={AiVetted}.",
            combined,
            minOdds,
            maxOdds,
            aiVetted);

        var summary = string.IsNullOrWhiteSpace(riskNote)
            ? "Single stack-it-all pick — the whole bankroll rolls into the next bet."
            : $"Single stack-it-all pick. {riskNote}";

        return new ComposedBetslip
        {
            SlipNumber = RolloverSlipNumber,
            Title = "Rollover",
            TierLabel = usedFallback
                ? $"Rollover (wide {minOdds:0.##}-{maxOdds:0.##}x)"
                : RolloverTierLabel,
            TargetMinSelections = 1,
            TargetMaxSelections = 1,
            Selections = [selected],
            ShortfallNote = shortfallNotes.Count > 0 ? string.Join(" ", shortfallNotes) : null,
            AiSummary = summary,
            TargetCombinedOdds = combined,
            IsRollover = true,
            ActiveMinOdds = minOdds,
            ActiveMaxOdds = maxOdds
        };
    }

    private static (BetslipComposerCandidate Selection, string RiskNote)? TryValidateRolloverAiPick(
        BankerPickResult aiResult,
        IReadOnlyList<BetslipComposerCandidate> shortlist,
        double minOdds,
        double maxOdds)
    {
        if (aiResult.Picks.Count == 0)
        {
            return null;
        }

        var byId = shortlist.ToDictionary(c => c.PredictionId);
        if (!byId.TryGetValue(aiResult.Picks[0].PredictionId, out var candidate))
        {
            return null;
        }

        if (candidate.DecimalOdds is not double odds ||
            !BankerSlipComposer.IsWithinOddsRange(odds, minOdds, maxOdds))
        {
            return null;
        }

        return (WithAiNote(candidate, aiResult.Picks[0].Reason), aiResult.RiskNote?.Trim() ?? string.Empty);
    }

    private async Task<ComposedBetslip?> ComposeBankerFromPassersAsync(
        IReadOnlyList<LiveQuotedCandidate> passers,
        BetslipSettings settings)
    {
        if (passers.Count == 0)
        {
            _logger.LogInformation("Banker skipped: no live-quoted main-market picks remaining.");
            return null;
        }

        var eligiblePassers = passers
            .Where(p => (double)p.Candidate.Confidence >= settings.BankerMinConfidence)
            .OrderByDescending(p => p.Candidate.ResearchScore ?? (double)p.Candidate.Confidence)
            .ThenBy(p => p.Candidate.PredictionId)
            .ToList();

        var eligible = eligiblePassers
            .Select(p => p.Candidate)
            .ToList();

        if (eligible.Count == 0)
        {
            _logger.LogInformation(
                "Banker skipped: no live-quoted picks met BankerMinConfidence {MinConfidence:0.##}.",
                settings.BankerMinConfidence);
            return null;
        }

        _logger.LogInformation(
            "Banker compose pool: {PasserCount} live-quoted picks (min confidence {MinConfidence:0.##}).",
            eligible.Count,
            settings.BankerMinConfidence);

        var deterministic = BankerSlipComposer.Compose(
            eligible,
            settings.BankerMinOdds,
            settings.BankerMaxOdds,
            settings.BankerFallbackMinOdds,
            settings.BankerFallbackMaxOdds,
            settings.BankerMaxPicks,
            settings.BankerMinConfidence,
            settings.BankerShortlistSize);

        if (deterministic.IsEmpty)
        {
            _logger.LogInformation(
                "Banker skipped: best achievable product {BestProduct:0.##}x from {EligibleCount} picks (band {MinOdds:0.##}-{MaxOdds:0.##}x, fallback {FallbackMin:0.##}-{FallbackMax:0.##}x).",
                deterministic.BestAchievableProduct,
                eligible.Count,
                settings.BankerMinOdds,
                settings.BankerMaxOdds,
                settings.BankerFallbackMinOdds,
                settings.BankerFallbackMaxOdds);
            return null;
        }

        // Cap Banker AI shortlist (matching Rollover) strictly from eligible candidates so morning
        // boards with 100+ live-quoted picks never blow LLM token/rate limits or leak ineligible IDs.
        var shortlistSize = Math.Clamp(settings.BankerShortlistSize, 1, 30);
        var deterministicIds = deterministic.Selections.Select(s => s.PredictionId).ToHashSet();
        var shortlistPassers = eligiblePassers
            .Where(p => deterministicIds.Contains(p.Candidate.PredictionId))
            .Concat(eligiblePassers.Where(p => !deterministicIds.Contains(p.Candidate.PredictionId)))
            .Take(shortlistSize)
            .ToList();

        var signalByPredictionId = await LoadSignalSummariesAsync(shortlistPassers.Select(p => p.Prediction).ToList());
        var aiRequests = shortlistPassers.Select(x =>
        {
            signalByPredictionId.TryGetValue(x.Prediction.Id, out var signal);
            return new BankerPickRequest
            {
                PredictionId = x.Candidate.PredictionId,
                League = x.Candidate.League,
                HomeTeam = x.Candidate.HomeTeam,
                AwayTeam = x.Candidate.AwayTeam,
                Market = x.Candidate.Market,
                PredictedOutcome = x.Candidate.PredictedOutcome,
                PredictionCategory = x.Candidate.PredictionCategory,
                Confidence = x.Candidate.Confidence,
                DecimalOdds = x.Candidate.DecimalOdds ?? 0d,
                MatchDateTimeUtc = x.Candidate.MatchDateTimeUtc,
                SignalSummary = signal?.Summary,
                AllSignalsAlign = signal?.AllSignalsAlign,
                ModelDivergesFromBookmaker = signal?.ModelDivergesFromBookmaker,
                ResearchScore = x.Candidate.ResearchScore,
                ScreenReason = x.Candidate.AiNote
            };
        }).ToList();

        var activeMin = deterministic.ActiveMinOdds;
        var activeMax = deterministic.ActiveMaxOdds;
        var aiVetted = false;
        var riskNote = string.Empty;
        var selected = deterministic.Selections.ToList();
        var shortfallNotes = new List<string>();

        if (deterministic.UsedFallbackRange)
        {
            shortfallNotes.Add($"Widened banker odds range to {activeMin:0.##}-{activeMax:0.##}x.");
        }

        try
        {
            var aiResult = await _aiAdvisorService.SelectBankerPicksAsync(aiRequests, activeMin, activeMax);
            var validated = TryValidateBankerAiPicks(
                aiResult,
                eligible,
                activeMin,
                activeMax,
                settings.BankerMaxPicks);

            if (validated is not null)
            {
                selected = validated.Value.Selections.ToList();
                riskNote = validated.Value.RiskNote;
                aiVetted = true;
            }
            else if (aiResult.Picks.Count > 0)
            {
                var aiPicksById = aiResult.Picks
                    .Where(p => !string.IsNullOrWhiteSpace(p.Reason))
                    .GroupBy(p => p.PredictionId)
                    .ToDictionary(g => g.Key, g => g.First().Reason);

                var prioritizedEligible = eligible
                    .Select(c => aiPicksById.TryGetValue(c.PredictionId, out var reason)
                        ? new BetslipComposerCandidate
                        {
                            PredictionId = c.PredictionId,
                            FixtureKey = c.FixtureKey,
                            League = c.League,
                            HomeTeam = c.HomeTeam,
                            AwayTeam = c.AwayTeam,
                            Market = c.Market,
                            PredictedOutcome = c.PredictedOutcome,
                            PredictionCategory = c.PredictionCategory,
                            Confidence = c.Confidence,
                            MatchDateTimeUtc = c.MatchDateTimeUtc,
                            DecimalOdds = c.DecimalOdds,
                            AiNote = reason,
                            ResearchScore = (c.ResearchScore ?? 80d) + 200d
                        }
                        : c)
                    .ToList();

                var aiAssisted = BankerSlipComposer.Compose(
                    prioritizedEligible,
                    activeMin,
                    activeMax,
                    settings.BankerFallbackMinOdds,
                    settings.BankerFallbackMaxOdds,
                    settings.BankerMaxPicks,
                    minConfidence: settings.BankerMinConfidence,
                    shortlistSize: settings.BankerShortlistSize);

                if (!aiAssisted.IsEmpty)
                {
                    selected = aiAssisted.Selections.ToList();
                    riskNote = !string.IsNullOrWhiteSpace(aiResult.RiskNote)
                        ? aiResult.RiskNote
                        : "AI-researched banker legs fitted to optimal odds range.";
                    aiVetted = true;
                }
                else
                {
                    shortfallNotes.Add("AI banker selection invalid or unavailable; using deterministic composer (not AI-vetted).");
                }
            }
            else
            {
                shortfallNotes.Add("AI banker selection invalid or unavailable; using deterministic composer (not AI-vetted).");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Banker AI selection failed; using deterministic composer.");
            shortfallNotes.Add("AI banker selection failed; using deterministic composer (not AI-vetted).");
        }

        if (!aiVetted && string.IsNullOrWhiteSpace(riskNote))
        {
            riskNote = "Deterministic high-confidence banker. Not AI-vetted.";
        }

        var combined = BankerSlipComposer.CalculateCombinedOdds(selected);
        _logger.LogInformation(
            "Banker composed: {Legs} legs, {CombinedOdds:0.##}x ({RangeKind} range {MinOdds:0.##}-{MaxOdds:0.##}x), AI vetted={AiVetted}.",
            selected.Count,
            combined,
            deterministic.UsedFallbackRange ? "fallback" : "primary",
            activeMin,
            activeMax,
            aiVetted);

        return new ComposedBetslip
        {
            SlipNumber = BankerSlipNumber,
            Title = "Banker of the Day",
            TierLabel = deterministic.UsedFallbackRange
                ? $"Banker ({activeMin:0.#}-{activeMax:0.#}x)"
                : $"Banker ({settings.BankerMinOdds:0.#}-{settings.BankerMaxOdds:0.#}x)",
            TargetMinSelections = 1,
            TargetMaxSelections = settings.BankerMaxPicks,
            Selections = selected,
            ShortfallNote = shortfallNotes.Count > 0 ? string.Join(" ", shortfallNotes) : null,
            AiSummary = string.IsNullOrWhiteSpace(riskNote)
                ? "High-stakes banker verified against live SportyBet odds."
                : riskNote,
            TargetCombinedOdds = combined,
            IsBanker = true,
            ActiveMinOdds = activeMin,
            ActiveMaxOdds = activeMax
        };
    }

    private static (IReadOnlyList<BetslipComposerCandidate> Selections, string RiskNote)? TryValidateBankerAiPicks(
        BankerPickResult aiResult,
        IReadOnlyList<BetslipComposerCandidate> shortlist,
        double minOdds,
        double maxOdds,
        int maxPicks)
    {
        if (aiResult.Picks.Count == 0)
        {
            return null;
        }

        var byId = shortlist.ToDictionary(c => c.PredictionId);
        var selected = new List<BetslipComposerCandidate>();
        var usedFixtures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pick in aiResult.Picks.Take(Math.Max(1, maxPicks)))
        {
            if (!byId.TryGetValue(pick.PredictionId, out var candidate))
            {
                continue;
            }

            var fixtureKey = string.IsNullOrWhiteSpace(candidate.FixtureKey)
                ? $"{candidate.League}|{candidate.HomeTeam}|{candidate.AwayTeam}"
                : candidate.FixtureKey;

            if (!usedFixtures.Add(fixtureKey))
            {
                continue;
            }

            selected.Add(new BetslipComposerCandidate
            {
                PredictionId = candidate.PredictionId,
                FixtureKey = candidate.FixtureKey,
                League = candidate.League,
                HomeTeam = candidate.HomeTeam,
                AwayTeam = candidate.AwayTeam,
                Market = candidate.Market,
                PredictedOutcome = candidate.PredictedOutcome,
                PredictionCategory = candidate.PredictionCategory,
                Confidence = candidate.Confidence,
                MatchDateTimeUtc = candidate.MatchDateTimeUtc,
                DecimalOdds = candidate.DecimalOdds,
                AiNote = string.IsNullOrWhiteSpace(pick.Reason) ? null : pick.Reason.Trim(),
                ResearchScore = candidate.ResearchScore
            });
        }

        if (selected.Count == 0)
        {
            return null;
        }

        var combined = BankerSlipComposer.CalculateCombinedOdds(selected);
        if (!BankerSlipComposer.IsWithinOddsRange(combined, minOdds, maxOdds))
        {
            return null;
        }

        return (selected, aiResult.RiskNote?.Trim() ?? string.Empty);
    }

    private async Task<Dictionary<int, SignalPayload>> LoadSignalSummariesAsync(IReadOnlyList<Prediction> predictions)
    {
        var result = new Dictionary<int, SignalPayload>();
        if (predictions.Count == 0)
        {
            return result;
        }

        var fixtureKeys = predictions
            .Select(p => p.FixtureKey)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (fixtureKeys.Count == 0)
        {
            return result;
        }

        var observations = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(o => o.IsCurrentRevision && fixtureKeys.Contains(o.FixtureKey))
            .ToListAsync();

        foreach (var prediction in predictions)
        {
            if (!PredictionMarketExtensions.TryFromCategory(prediction.PredictionCategory, out var market))
            {
                continue;
            }

            // StraightWin stores Home/Away as separate enum values on observations.
            var observation = observations.FirstOrDefault(o =>
                string.Equals(o.FixtureKey, prediction.FixtureKey, StringComparison.OrdinalIgnoreCase) &&
                MarketsAlign(o.Market, market, prediction.PredictedOutcome) &&
                string.Equals(o.PredictedOutcome, prediction.PredictedOutcome, StringComparison.OrdinalIgnoreCase));

            if (observation is null)
            {
                continue;
            }

            var breakdown = SignalBreakdownParser.TryParse(
                observation.FeatureContributionsJson,
                prediction.PredictionCategory,
                prediction.PredictedOutcome,
                observation.CalibratedProbability);

            if (breakdown is null)
            {
                continue;
            }

            result[prediction.Id] = new SignalPayload(
                breakdown.SignalAgreement.Summary,
                breakdown.SignalAgreement.AllSignalsAlign,
                breakdown.SignalAgreement.ModelDivergesFromBookmaker);
        }

        return result;
    }

    private static bool MarketsAlign(PredictionMarket observed, PredictionMarket predictedCategory, string predictedOutcome)
    {
        if (observed == predictedCategory)
        {
            return true;
        }

        if (predictedCategory != PredictionMarket.StraightWin)
        {
            return false;
        }

        return observed switch
        {
            PredictionMarket.HomeWin => predictedOutcome.Contains("Home", StringComparison.OrdinalIgnoreCase),
            PredictionMarket.AwayWin => predictedOutcome.Contains("Away", StringComparison.OrdinalIgnoreCase),
            PredictionMarket.StraightWin => true,
            _ => false
        };
    }

    private async Task<ComposedBetslip?> ComposeDrawFromPassersAsync(
        IReadOnlyList<LiveQuotedCandidate> passers,
        BetslipSettings settings,
        IReadOnlySet<string> usedFixtureKeys)
    {
        var drawPassers = ExcludeUsedFixtures(
            FilterByCategory(passers, ["Draw"]),
            usedFixtureKeys);

        if (drawPassers.Count == 0)
        {
            _logger.LogInformation("AI Draws skipped: no live-quoted Draw picks remaining after exclusivity.");
            return null;
        }

        var orderedPassers = drawPassers
            .OrderByDescending(p => p.Candidate.ResearchScore ?? (double)p.Candidate.Confidence)
            .ThenBy(p => p.Prediction.Id)
            .Take(Math.Clamp(settings.DrawCandidatePoolSize, settings.DrawSlipSize, 50))
            .ToList();

        _logger.LogInformation(
            "AI Draws pool trimmed to {CandidateCount} of {AvailableCount} (DrawCandidatePoolSize={PoolSize}); targeting {DrawSlipSize} pick(s).",
            orderedPassers.Count,
            drawPassers.Count,
            settings.DrawCandidatePoolSize,
            settings.DrawSlipSize);

        var requests = orderedPassers.Select(p => new BetslipDrawPickRequest
        {
            PredictionId = p.Prediction.Id,
            League = p.Candidate.League,
            HomeTeam = p.Candidate.HomeTeam,
            AwayTeam = p.Candidate.AwayTeam,
            Confidence = p.Candidate.Confidence,
            MatchDateTimeUtc = p.Candidate.MatchDateTimeUtc,
            PredictionCategory = p.Candidate.PredictionCategory,
            ResearchScore = p.Candidate.ResearchScore,
            ScreenReason = p.Candidate.AiNote
        }).ToList();

        IReadOnlyList<BetslipDrawPickSelection> selected;
        try
        {
            selected = await _aiAdvisorService.SelectBestDrawPicksAsync(requests, settings.DrawSlipSize);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Draw-pick AI selection failed; using confidence ranking.");
            selected = requests
                .Take(settings.DrawSlipSize)
                .Select(r => new BetslipDrawPickSelection { PredictionId = r.PredictionId })
                .ToList();
        }

        var byId = orderedPassers.ToDictionary(p => p.Prediction.Id);
        var picks = new List<BetslipComposerCandidate>();
        foreach (var pick in selected)
        {
            if (!byId.TryGetValue(pick.PredictionId, out var passer))
            {
                continue;
            }

            picks.Add(WithAiNote(passer.Candidate, pick.Reason));
        }

        if (picks.Count == 0)
        {
            picks = orderedPassers.Take(settings.DrawSlipSize).Select(p => p.Candidate).ToList();
        }

        _logger.LogInformation("AI Draws composed: {PickCount} pick(s).", picks.Count);

        return new ComposedBetslip
        {
            SlipNumber = 11,
            Title = "AI Best Draws",
            TierLabel = "AI Draws (5)",
            TargetMinSelections = settings.DrawSlipSize,
            TargetMaxSelections = settings.DrawSlipSize,
            Selections = picks,
            ShortfallNote = picks.Count < settings.DrawSlipSize
                ? $"Only {picks.Count} draw picks available (target {settings.DrawSlipSize})."
                : null,
            AiSummary = "AI-selected best draw games for today."
        };
    }

    private async Task<Betslip?> BookAndBuildSlipAsync(ComposedBetslip composed, BetslipSettings settings)
    {
        var sgmOdds = composed.IsSgm ? Math.Round(composed.TargetCombinedOdds ?? 2.50, 2) : 1.0;
        var selections = composed.Selections.Select(c => new BetslipSelection
        {
            PredictionId = c.PredictionId,
            League = c.League,
            HomeTeam = c.HomeTeam,
            AwayTeam = c.AwayTeam,
            Market = c.Market,
            PredictedOutcome = c.PredictedOutcome,
            ConfidenceScore = c.Confidence,
            MatchDateTimeUtc = c.MatchDateTimeUtc,
            DecimalOdds = composed.IsSgm ? sgmOdds : c.DecimalOdds,
            AiNote = c.AiNote,
            WasBooked = false
        }).ToList();

        BookingResult bookingResult;
        try
        {
            var bookingSelections = selections.Select(s => new BookingSelection
            {
                PredictionId = s.PredictionId,
                HomeTeam = s.HomeTeam,
                AwayTeam = s.AwayTeam,
                League = s.League,
                Market = s.Market,
                Prediction = s.PredictedOutcome,
                MatchDateTimeUtc = s.MatchDateTimeUtc
            }).ToList();

            bookingResult = await _bookingService.BookGamesAsync(bookingSelections);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Booking failed for slip {SlipNumber} ({Title}).", composed.SlipNumber, composed.Title);
            bookingResult = new BookingResult
            {
                Success = false,
                Message = "SportyBet booking failed. Code unavailable until the next run."
            };
        }

        if (settings.BookingDelayMilliseconds > 0)
        {
            await Task.Delay(settings.BookingDelayMilliseconds);
        }

        var unresolvedIds = bookingResult.UnresolvedSelections
            .Where(u => u.PredictionId.HasValue)
            .Select(u => u.PredictionId!.Value)
            .ToHashSet();

        foreach (var selection in selections)
        {
            if (!bookingResult.Success || string.IsNullOrWhiteSpace(bookingResult.BookingCode))
            {
                selection.WasBooked = false;
                continue;
            }

            if (unresolvedIds.Count > 0)
            {
                selection.WasBooked = selection.PredictionId.HasValue &&
                                     !unresolvedIds.Contains(selection.PredictionId.Value);
            }
            else
            {
                selection.WasBooked = true;
            }
        }

        var bookedCount = selections.Count(s => s.WasBooked);
        string bookingStatus;
        if (bookingResult.Success && !string.IsNullOrWhiteSpace(bookingResult.BookingCode))
        {
            bookingStatus = bookingResult.SkippedCount > 0 || unresolvedIds.Count > 0 || bookedCount < selections.Count
                ? BetslipBookingStatuses.Partial
                : BetslipBookingStatuses.Booked;
        }
        else if (composed.IsSgm)
        {
            bookingStatus = BetslipBookingStatuses.Guide;
            foreach (var selection in selections)
            {
                selection.WasBooked = true;
            }
        }
        else
        {
            bookingStatus = BetslipBookingStatuses.Failed;
        }

        var statusParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(composed.ShortfallNote))
        {
            statusParts.Add(composed.ShortfallNote);
        }

        if (!string.IsNullOrWhiteSpace(bookingResult.Message))
        {
            statusParts.Add(bookingResult.Message);
        }

        if (bookingStatus == BetslipBookingStatuses.Failed)
        {
            statusParts.Add("Booking code unavailable; retrying next run.");
        }
        else if (bookingStatus == BetslipBookingStatuses.Guide)
        {
            statusParts.Add("Bet Builder Guide: Combine these correlated selections in your bookmaker's Bet Builder.");
        }

        double? combinedOdds = composed.TargetCombinedOdds;
        if (!composed.IsSgm)
        {
            var oddsValues = selections.Where(s => s.WasBooked && s.DecimalOdds is > 1).Select(s => s.DecimalOdds!.Value).ToList();
            if (oddsValues.Count > 0)
            {
                combinedOdds = oddsValues.Aggregate(1d, (acc, odds) => acc * odds);
            }
            else if (bookedCount == 0 && bookingStatus == BetslipBookingStatuses.Failed && composed.IsSynergy)
            {
                combinedOdds = null;
            }
        }

        if ((composed.IsBanker || composed.IsRollover) &&
            combinedOdds is > 1 &&
            composed.ActiveMinOdds is double featuredMin &&
            composed.ActiveMaxOdds is double featuredMax &&
            !BankerSlipComposer.IsWithinOddsRange(combinedOdds.Value, featuredMin, featuredMax))
        {
            _logger.LogWarning(
                "Dropping {Kind} slip {SlipNumber}: after booking skips, {CombinedOdds:0.00}x left {MinOdds:0.##}-{MaxOdds:0.##}x.",
                composed.IsRollover ? "rollover" : "banker",
                composed.SlipNumber,
                combinedOdds.Value,
                featuredMin,
                featuredMax);
            return null;
        }

        if (composed.IsPayoutBand &&
            combinedOdds is > 1 &&
            composed.ActiveMinOdds is double bandMin &&
            composed.ActiveMaxOdds is double bandMax &&
            !BankerSlipComposer.IsWithinOddsRange(combinedOdds.Value, bandMin, bandMax))
        {
            _logger.LogWarning(
                "Dropping ladder slip {SlipNumber} '{Title}': after booking skips, {CombinedOdds:0.00}x left {MinOdds:0.##}-{MaxOdds:0.##}x.",
                composed.SlipNumber,
                composed.Title,
                combinedOdds.Value,
                bandMin,
                bandMax);
            return null;
        }

        var bookingCode = bookingResult.BookingCode ?? string.Empty;
        var bookingUrl = !string.IsNullOrWhiteSpace(bookingResult.BookingUrl)
            ? bookingResult.BookingUrl
            : !string.IsNullOrWhiteSpace(bookingCode)
                ? $"https://www.sportybet.com/ng/?shareCode={bookingCode}"
                : (composed.IsSgm ? "https://www.sportybet.com/ng/sport/football" : string.Empty);

        return new Betslip
        {
            SlipNumber = composed.SlipNumber,
            Title = composed.Title,
            TierLabel = composed.TierLabel,
            TargetMinSelections = composed.TargetMinSelections,
            TargetMaxSelections = composed.TargetMaxSelections,
            SelectionCount = selections.Count,
            BookingCode = bookingCode,
            BookingUrl = bookingUrl,
            BookingStatus = bookingStatus,
            StatusMessage = string.Join(" ", statusParts).Trim(),
            EarliestKickoffUtc = selections
                .Where(s => s.MatchDateTimeUtc.HasValue)
                .Select(s => (DateTime?)s.MatchDateTimeUtc!.Value)
                .DefaultIfEmpty(null)
                .Min(),
            CombinedDecimalOdds = combinedOdds,
            AiSummary = composed.AiSummary,
            Selections = selections,
            IsPrivate = composed.IsPrivate
        };
    }

    private async Task<List<ComposedBetslip>> ComposeLadderFromPassersAsync(
        IReadOnlyList<LiveQuotedCandidate> passers,
        IReadOnlyList<PayoutBandSpec> bands,
        BetslipSettings settings)
    {
        if (passers.Count == 0 || bands.Count == 0)
        {
            return [];
        }

        var pool = passers
            .Select(p => p.Candidate)
            .OrderByDescending(c => c.ResearchScore ?? (double)c.Confidence)
            .ThenBy(c => c.PredictionId)
            .ToList();

        var aiSlips = new List<ComposedBetslip>();
        var usedFixtures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedPredictionIds = new HashSet<int>();

        try
        {
            var requests = pool.Select(ToLadderRankRequest).ToList();
            var bandRequests = bands.Select(b => new LadderComposeBandRequest
            {
                SlipNumber = b.SlipNumber,
                Title = b.Title,
                BandKey = b.BandKey,
                MinOdds = b.MinOdds,
                MaxOdds = b.MaxOdds,
                FallbackMinOdds = b.FallbackMinOdds,
                FallbackMaxOdds = b.FallbackMaxOdds,
                MaxPicks = b.MaxPicks
            }).ToList();

            var composed = await _aiAdvisorService.ComposeLadderSlipsAsync(requests, bandRequests);
            var bySlipNumber = composed.Slips.ToDictionary(s => s.SlipNumber);
            foreach (var band in bands)
            {
                if (!bySlipNumber.TryGetValue(band.SlipNumber, out var aiSlip))
                {
                    continue;
                }

                var validated = TryValidateAiLadderSlip(aiSlip.PredictionIds, band, pool, usedFixtures, usedPredictionIds);
                if (validated is null)
                {
                    continue;
                }

                aiSlips.Add(validated);
                foreach (var selection in validated.Selections)
                {
                    usedPredictionIds.Add(selection.PredictionId);
                    if (!string.IsNullOrWhiteSpace(selection.FixtureKey))
                    {
                        usedFixtures.Add(selection.FixtureKey);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ladder AI compose failed; packing remaining bands deterministically.");
        }

        var missingBands = bands.Where(b => aiSlips.All(s => s.SlipNumber != b.SlipNumber)).ToList();
        if (missingBands.Count == 0)
        {
            return aiSlips.OrderBy(s => s.SlipNumber).ToList();
        }

        var leftover = pool
            .Where(c => !usedPredictionIds.Contains(c.PredictionId) && !IsFixtureUsed(c.FixtureKey, usedFixtures))
            .ToList();
        var packed = WeekendPayoutSlipComposer.Compose(
            leftover,
            missingBands,
            settings.MaxSlipsPerPrediction,
            settings.MaxSingleMarketShare,
            settings.OverlapPenalty);

        if (packed.Count > 0)
        {
            _logger.LogInformation(
                "Ladder packer filled {PackedCount} band(s) the AI missed: {Titles}.",
                packed.Count,
                string.Join(", ", packed.Select(s => s.Title)));
        }

        return aiSlips.Concat(packed).OrderBy(s => s.SlipNumber).ToList();
    }

    private async Task<List<ComposedBetslip>> ComposeLadderWithResilienceAsync(
        IReadOnlyList<LiveQuotedCandidate> passers,
        IReadOnlyList<PayoutBandSpec> bands,
        BetslipSettings settings)
    {
        var slips = await ComposeLadderFromPassersAsync(passers, bands, settings);
        var missingBands = bands.Where(b => slips.All(s => s.SlipNumber != b.SlipNumber)).ToList();
        if (missingBands.Count == 0 || passers.Count == 0)
        {
            return slips;
        }

        var usedPredictionIds = slips.SelectMany(s => s.Selections).Select(s => s.PredictionId).ToHashSet();
        var usedFixtures = new HashSet<string>(
            slips.SelectMany(s => s.Selections)
                .Select(s => s.FixtureKey)
                .Where(k => !string.IsNullOrWhiteSpace(k))!,
            StringComparer.OrdinalIgnoreCase);

        var leftover = passers
            .Select(p => p.Candidate)
            .Where(c => !usedPredictionIds.Contains(c.PredictionId) && !IsFixtureUsed(c.FixtureKey, usedFixtures))
            .OrderByDescending(c => c.ResearchScore ?? (double)c.Confidence)
            .ThenBy(c => c.PredictionId)
            .ToList();

        if (leftover.Count == 0)
        {
            return slips;
        }

        if (settings.OmitLadderLastResort)
        {
            if (bands.Count > 1)
            {
                _logger.LogInformation(
                    "Ladder omitted {MissingCount} band(s) rather than last-resort packing: {Titles}.",
                    missingBands.Count,
                    string.Join(", ", missingBands.Select(b => b.Title)));
                return slips;
            }
        }

        var lastResortMin = Math.Max(1.01, settings.LadderLastResortMinOdds);
        var lastResortMax = Math.Max(lastResortMin, settings.LadderLastResortMaxOdds);
        var lastResortBands = missingBands
            .Select(band => band with
            {
                MinOdds = lastResortMin,
                MaxOdds = Math.Max(band.MaxOdds, lastResortMax),
                FallbackMinOdds = lastResortMin,
                FallbackMaxOdds = Math.Max(band.FallbackMaxOdds, lastResortMax)
            })
            .ToList();

        var packed = WeekendPayoutSlipComposer.Compose(
            leftover,
            lastResortBands,
            settings.MaxSlipsPerPrediction,
            settings.MaxSingleMarketShare,
            settings.OverlapPenalty);

        if (packed.Count == 0)
        {
            return slips;
        }

        packed = packed
            .Select(slip => new ComposedBetslip
            {
                SlipNumber = slip.SlipNumber,
                Title = slip.Title,
                TierLabel = slip.TierLabel,
                TargetMinSelections = slip.TargetMinSelections,
                TargetMaxSelections = slip.TargetMaxSelections,
                Selections = slip.Selections,
                ShortfallNote = string.IsNullOrWhiteSpace(slip.ShortfallNote)
                    ? $"Last-resort payout range {lastResortMin:0.##}-{lastResortMax:0.##}x."
                    : $"{slip.ShortfallNote} Last-resort payout range {lastResortMin:0.##}-{lastResortMax:0.##}x.",
                AiSummary = slip.AiSummary,
                TargetCombinedOdds = slip.TargetCombinedOdds,
                IsBanker = slip.IsBanker,
                IsRollover = slip.IsRollover,
                IsPayoutBand = slip.IsPayoutBand,
                IsMega = slip.IsMega,
                ActiveMinOdds = slip.ActiveMinOdds,
                ActiveMaxOdds = slip.ActiveMaxOdds
            })
            .ToList();

        _logger.LogInformation(
            "Ladder last-resort packed {PackedCount} band(s) at {MinOdds:0.##}-{MaxOdds:0.##}x: {Titles}.",
            packed.Count,
            lastResortMin,
            lastResortMax,
            string.Join(", ", packed.Select(s => s.Title)));

        return slips.Concat(packed).OrderBy(s => s.SlipNumber).ToList();
    }

    private static ComposedBetslip? TryValidateAiLadderSlip(
        IReadOnlyList<int> predictionIds,
        PayoutBandSpec band,
        IReadOnlyList<BetslipComposerCandidate> pool,
        IReadOnlySet<string> usedFixtures,
        IReadOnlySet<int> usedPredictionIds)
    {
        var byId = pool.ToDictionary(c => c.PredictionId);
        var selected = new List<BetslipComposerCandidate>();
        var slipFixtures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var predictionId in predictionIds)
        {
            if (selected.Count >= Math.Max(1, band.MaxPicks))
            {
                break;
            }

            if (usedPredictionIds.Contains(predictionId) || !byId.TryGetValue(predictionId, out var candidate))
            {
                continue;
            }

            if (candidate.DecimalOdds is not > 1d)
            {
                continue;
            }

            var fixtureKey = string.IsNullOrWhiteSpace(candidate.FixtureKey)
                ? $"{candidate.League}|{candidate.HomeTeam}|{candidate.AwayTeam}"
                : candidate.FixtureKey;
            if (IsFixtureUsed(fixtureKey, usedFixtures) || !slipFixtures.Add(fixtureKey))
            {
                continue;
            }

            selected.Add(candidate);
        }

        if (selected.Count == 0)
        {
            return null;
        }

        var combined = BankerSlipComposer.CalculateCombinedOdds(selected);
        var usedFallback = false;
        var activeMin = band.MinOdds;
        var activeMax = band.MaxOdds;
        if (!BankerSlipComposer.IsWithinOddsRange(combined, band.MinOdds, band.MaxOdds))
        {
            if (!BankerSlipComposer.IsWithinOddsRange(combined, band.FallbackMinOdds, band.FallbackMaxOdds))
            {
                return null;
            }

            usedFallback = true;
            activeMin = band.FallbackMinOdds;
            activeMax = band.FallbackMaxOdds;
        }

        return new ComposedBetslip
        {
            SlipNumber = band.SlipNumber,
            Title = band.Title,
            TierLabel = band.TierLabel,
            TargetMinSelections = 1,
            TargetMaxSelections = band.MaxPicks,
            Selections = selected,
            ShortfallNote = usedFallback
                ? $"Widened payout range to {activeMin:0.##}-{activeMax:0.##}x."
                : null,
            TargetCombinedOdds = combined,
            ActiveMinOdds = activeMin,
            ActiveMaxOdds = activeMax,
            IsPayoutBand = true,
            IsMega = band.IsMega,
            AiSummary = "AI-composed payout band from screened live-priced passers."
        };
    }

    private static LadderRankRequest ToLadderRankRequest(BetslipComposerCandidate candidate) =>
        new()
        {
            PredictionId = candidate.PredictionId,
            League = candidate.League,
            HomeTeam = candidate.HomeTeam,
            AwayTeam = candidate.AwayTeam,
            Market = candidate.Market,
            PredictedOutcome = candidate.PredictedOutcome,
            PredictionCategory = candidate.PredictionCategory,
            Confidence = candidate.Confidence,
            DecimalOdds = candidate.DecimalOdds ?? 0d,
            MatchDateTimeUtc = candidate.MatchDateTimeUtc,
            ResearchScore = candidate.ResearchScore,
            ScreenReason = candidate.AiNote
        };

    private static BetslipComposerCandidate WithResearchScore(
        BetslipComposerCandidate candidate,
        double researchScore) =>
        new()
        {
            PredictionId = candidate.PredictionId,
            FixtureKey = candidate.FixtureKey,
            League = candidate.League,
            HomeTeam = candidate.HomeTeam,
            AwayTeam = candidate.AwayTeam,
            Market = candidate.Market,
            PredictedOutcome = candidate.PredictedOutcome,
            PredictionCategory = candidate.PredictionCategory,
            Confidence = candidate.Confidence,
            MatchDateTimeUtc = candidate.MatchDateTimeUtc,
            DecimalOdds = candidate.DecimalOdds,
            AiNote = candidate.AiNote,
            ResearchScore = researchScore
        };

    private static BetslipComposerCandidate WithAiNote(BetslipComposerCandidate candidate, string? reason) =>
        new()
        {
            PredictionId = candidate.PredictionId,
            FixtureKey = candidate.FixtureKey,
            League = candidate.League,
            HomeTeam = candidate.HomeTeam,
            AwayTeam = candidate.AwayTeam,
            Market = candidate.Market,
            PredictedOutcome = candidate.PredictedOutcome,
            PredictionCategory = candidate.PredictionCategory,
            Confidence = candidate.Confidence,
            MatchDateTimeUtc = candidate.MatchDateTimeUtc,
            DecimalOdds = candidate.DecimalOdds,
            AiNote = string.IsNullOrWhiteSpace(reason) ? candidate.AiNote : reason.Trim(),
            ResearchScore = candidate.ResearchScore
        };

    private async Task<List<LiveQuotedCandidate>> BuildLiveQuotedUniverseAsync(
        IReadOnlyList<Prediction> predictions,
        IReadOnlyList<SourceMarketFixture> fixtures)
    {
        if (fixtures.Count == 0)
        {
            _logger.LogInformation("Live-quoted universe empty: no SportyBet fixtures for today.");
            return [];
        }

        IReadOnlyDictionary<string, int>? aliasLookup = null;
        if (_teamResolutionService is not null)
        {
            try
            {
                aliasLookup = await _teamResolutionService.LoadAliasLookupAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Team alias lookup unavailable for SportyBet matching; continuing without DB aliases.");
            }
        }

        var screenable = predictions
            .Where(p => MainCategories.Contains(p.PredictionCategory) || p.PredictionCategory == "Draw")
            .ToList();
        var liveQuoted = new List<LiveQuotedCandidate>();
        var unmatchedPredictions = new List<Prediction>();
        var matchedLeagues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var noLiveQuote = 0;
        var unmatchedReasons = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var prediction in screenable)
        {
            var fixture = SourceMarketFixtureMatcher.FindBestFixture(
                fixtures,
                prediction.HomeTeam,
                prediction.AwayTeam,
                prediction.League,
                prediction.MatchDateTime,
                aliasLookup);

            if (fixture is null)
            {
                unmatchedPredictions.Add(prediction);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(prediction.League))
            {
                matchedLeagues.Add(prediction.League.Trim());
            }

            if (!TryGetLiveQuote(prediction, fixture, out var liveOdds, out var marketProbability))
            {
                noLiveQuote++;
                unmatchedReasons["NoLiveQuote"] = unmatchedReasons.GetValueOrDefault("NoLiveQuote") + 1;
                continue;
            }

            var baseCandidate = ToCandidate(prediction, new Dictionary<int, double>());
            liveQuoted.Add(new LiveQuotedCandidate
            {
                Prediction = prediction,
                Candidate = new BetslipComposerCandidate
                {
                    PredictionId = baseCandidate.PredictionId,
                    FixtureKey = baseCandidate.FixtureKey,
                    League = baseCandidate.League,
                    HomeTeam = baseCandidate.HomeTeam,
                    AwayTeam = baseCandidate.AwayTeam,
                    Market = baseCandidate.Market,
                    PredictedOutcome = baseCandidate.PredictedOutcome,
                    PredictionCategory = baseCandidate.PredictionCategory,
                    Confidence = baseCandidate.Confidence,
                    MatchDateTimeUtc = baseCandidate.MatchDateTimeUtc,
                    DecimalOdds = liveOdds
                },
                MarketProbability = marketProbability
            });
        }

        var availableFixtureLeagues = fixtures
            .Select(f => f.League)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var unlistedLeague = 0;
        var trueUnmatched = 0;
        var unmatchedSample = new List<string>();
        foreach (var prediction in unmatchedPredictions)
        {
            var isCoveredLeague = (!string.IsNullOrWhiteSpace(prediction.League) &&
                                   matchedLeagues.Contains(prediction.League.Trim())) ||
                                  SourceMarketFixtureMatcher.HasLeagueCoverage(availableFixtureLeagues, prediction.League);

            if (!isCoveredLeague)
            {
                unlistedLeague++;
                unmatchedReasons["UnlistedLeague"] = unmatchedReasons.GetValueOrDefault("UnlistedLeague") + 1;
                continue;
            }

            trueUnmatched++;
            unmatchedReasons["NoTeamMatch"] = unmatchedReasons.GetValueOrDefault("NoTeamMatch") + 1;
            if (unmatchedSample.Count < 8)
            {
                unmatchedSample.Add(
                    $"NoTeamMatch: {prediction.HomeTeam} vs {prediction.AwayTeam} ({prediction.League})");
            }
        }

        var matchedCount = screenable.Count - unmatchedPredictions.Count;
        var quotableCount = screenable.Count - unlistedLeague;
        var quotableMatchRate = quotableCount == 0
            ? 0d
            : matchedCount / (double)quotableCount;
        var overallMatchRate = screenable.Count == 0
            ? 0d
            : matchedCount / (double)screenable.Count;

        _logger.LogInformation(
            "Live-quoted universe: {Published} published main/draw picks ({Quotable} in SportyBet-covered leagues, {UnlistedLeague} unlisted-league), {SportyBetFixtures} SportyBet fixtures; matched={Matched}, trueUnmatched={TrueUnmatched}, noLiveQuote={NoLiveQuote}, liveQuoted={LiveQuoted}, quotableRate={QuotableRate:P0}, overallRate={OverallRate:P0}, aliasKeys={AliasKeys}.",
            screenable.Count,
            quotableCount,
            unlistedLeague,
            fixtures.Count,
            matchedCount,
            trueUnmatched,
            noLiveQuote,
            liveQuoted.Count,
            quotableMatchRate,
            overallMatchRate,
            aliasLookup?.Count ?? 0);

        if (unmatchedSample.Count > 0)
        {
            _logger.LogInformation("Live-quoted covered-league unmatched sample: {UnmatchedSample}.", string.Join("; ", unmatchedSample));
        }

        var status = ResolveBetslipMatchRateStatus(fixtures.Count, quotableCount, quotableMatchRate);
        var reasonSummary = unmatchedReasons.Count == 0
            ? string.Empty
            : $"; reasons={string.Join(',', unmatchedReasons.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key}={pair.Value}"))}";
        _dbContext.ScrapingLogs.Add(new ScrapingLog
        {
            EventName = ScrapingEventNames.BetslipMatchRate,
            Timestamp = DateTime.UtcNow,
            Status = status,
            Message =
                $"quotableRate={quotableMatchRate:P0}; overallRate={overallMatchRate:P0}; quotable={quotableCount}; matched={matchedCount}; unlistedLeague={unlistedLeague}; unmatched={trueUnmatched}; noLiveQuote={noLiveQuote}; sportyBet={fixtures.Count}; liveQuoted={liveQuoted.Count}; aliasKeys={aliasLookup?.Count ?? 0}{reasonSummary}"
        });

        return liveQuoted;
    }

    public static string ResolveBetslipMatchRateStatus(int sportyBetFixtureCount, int quotableCount, double quotableMatchRate)
    {
        if (sportyBetFixtureCount <= 0)
        {
            return "Failed";
        }

        if (sportyBetFixtureCount < 50 || quotableCount <= 0)
        {
            return "Degraded";
        }

        return quotableMatchRate >= 0.7d
            ? "Success"
            : quotableMatchRate >= 0.4d
                ? "Degraded"
                : "Failed";
    }

    private void LogComposeFunnel(
        IReadOnlyList<LiveQuotedCandidate> universe,
        IReadOnlyList<LiveQuotedCandidate> collapsedMain,
        int aiPassedCount)
    {
        var uniqueFixtures = universe
            .Select(c => c.Candidate.FixtureKey)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        _logger.LogInformation(
            "Betslip compose funnel: liveQuoted={LiveQuoted}, uniqueFixtures={UniqueFixtures}, main3pct={Main3}, main1pct={Main1}, aiPassed={AiPassed}, afterCollapse main3pct={Collapsed3}, main1pct={Collapsed1}.",
            universe.Count,
            uniqueFixtures,
            CountMainWithEdge(universe, _minimumEdge),
            CountMainWithEdge(universe, _ladderMinimumEdge),
            aiPassedCount,
            CountMainWithEdge(collapsedMain, _minimumEdge),
            CountMainWithEdge(collapsedMain, _ladderMinimumEdge));
    }

    private static int CountMainWithEdge(IEnumerable<LiveQuotedCandidate> candidates, double minimumEdge) =>
        candidates.Count(p =>
            MainCategories.Contains(p.Candidate.PredictionCategory) &&
            BetPricingMath.MeetsMinimumEdge(
                (double)p.Candidate.Confidence,
                p.MarketProbability,
                minimumEdge));

    private async Task<(List<LiveQuotedCandidate> Ranked, int PassedCount)> ScreenLiveQuotedUniverseAsync(
        List<LiveQuotedCandidate> universe)
    {
        if (universe.Count == 0)
        {
            return ([], 0);
        }

        var batchSize = Math.Clamp(_settings.ScreenBatchSize, 5, 50);
        var scoredById = new Dictionary<int, BetslipScreenPick>();
        var fallbackIds = new HashSet<int>();
        var batchCount = 0;

        foreach (var batch in universe.Chunk(batchSize))
        {
            batchCount++;
            var requests = batch.Select(ToScreenRequest).ToList();
            try
            {
                var result = await _aiAdvisorService.ScreenBetslipCandidatesAsync(requests);
                foreach (var pick in result.Scores)
                {
                    scoredById[pick.PredictionId] = pick;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Betslip screening batch {BatchNumber} failed; keeping {BatchSize} candidates as confidence-ranked packable picks.",
                    batchCount,
                    batch.Length);
                foreach (var candidate in batch)
                {
                    fallbackIds.Add(candidate.Prediction.Id);
                }
            }
        }

        var ranked = new List<LiveQuotedCandidate>(universe.Count);
        var weakSample = new List<string>();
        var excludedWeak = 0;
        var weakScoreThreshold = Math.Clamp(_settings.ScreenMinScore, 0d, 100d);
        foreach (var candidate in universe)
        {
            if (scoredById.TryGetValue(candidate.Prediction.Id, out var pick))
            {
                if (pick.Score < weakScoreThreshold)
                {
                    excludedWeak++;
                    if (weakSample.Count < 8)
                    {
                        weakSample.Add(
                            $"{candidate.Candidate.HomeTeam} vs {candidate.Candidate.AwayTeam} ({candidate.Candidate.Market}, {pick.Score:0})");
                    }

                    continue;
                }

                ranked.Add(candidate with
                {
                    Candidate = WithResearchScore(
                        WithAiNote(candidate.Candidate, pick.Reason),
                        pick.Score)
                });
                continue;
            }

            ranked.Add(candidate with
            {
                Candidate = WithResearchScore(candidate.Candidate, (double)candidate.Candidate.Confidence * 100d)
            });
        }

        ranked = ranked
            .OrderByDescending(p => p.Candidate.ResearchScore ?? (double)p.Candidate.Confidence)
            .ThenBy(p => p.Prediction.Id)
            .ToList();

        _logger.LogInformation(
            "Betslip screening: {BatchCount} batch(es) of {BatchSize}; liveQuoted={LiveQuoted}, scored={Scored}, fallback={Fallback}, weakExcluded={Weak} (floor {Floor:0}).",
            batchCount,
            batchSize,
            universe.Count,
            scoredById.Count,
            fallbackIds.Count,
            excludedWeak,
            weakScoreThreshold);

        if (weakSample.Count > 0)
        {
            _logger.LogInformation("Betslip screening weak sample excluded: {WeakSample}.", string.Join("; ", weakSample));
        }

        return (ranked, scoredById.Count);
    }

    private static List<LiveQuotedCandidate> FilterByMinimumEdge(
        IReadOnlyList<LiveQuotedCandidate> passers,
        double minimumEdge) =>
        passers
            .Where(p => BetPricingMath.MeetsMinimumEdge(
                (double)p.Candidate.Confidence,
                p.MarketProbability,
                minimumEdge))
            .ToList();

    private static List<LiveQuotedCandidate> CollapseOnePerFixture(IReadOnlyList<LiveQuotedCandidate> passers) =>
        passers
            .GroupBy(p => p.Candidate.FixtureKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => g
                .OrderByDescending(p => p.Candidate.ResearchScore ?? (double)p.Candidate.Confidence)
                .ThenBy(p => p.Prediction.Id)
                .First())
            .OrderByDescending(p => p.Candidate.ResearchScore ?? (double)p.Candidate.Confidence)
            .ThenBy(p => p.Prediction.Id)
            .ToList();

    private static List<LiveQuotedCandidate> FilterByCategory(
        IReadOnlyList<LiveQuotedCandidate> passers,
        IReadOnlyCollection<string> categories) =>
        passers
            .Where(p => categories.Contains(p.Candidate.PredictionCategory))
            .ToList();

    private static BetslipScreenRequest ToScreenRequest(LiveQuotedCandidate candidate) =>
        new()
        {
            PredictionId = candidate.Prediction.Id,
            League = candidate.Candidate.League,
            HomeTeam = candidate.Candidate.HomeTeam,
            AwayTeam = candidate.Candidate.AwayTeam,
            Market = candidate.Candidate.Market,
            PredictedOutcome = candidate.Candidate.PredictedOutcome,
            PredictionCategory = candidate.Candidate.PredictionCategory,
            Confidence = candidate.Candidate.Confidence,
            DecimalOdds = candidate.Candidate.DecimalOdds ?? 0d,
            MatchDateTimeUtc = candidate.Candidate.MatchDateTimeUtc
        };

    private sealed record LiveQuotedCandidate
    {
        public required Prediction Prediction { get; init; }
        public required BetslipComposerCandidate Candidate { get; init; }
        public required double MarketProbability { get; init; }
    }

    private bool TryGetLiveQuote(
        Prediction prediction,
        SourceMarketFixture? fixture,
        out double liveOdds,
        out double marketProbability)
    {
        liveOdds = 0d;
        marketProbability = 0d;
        if (!MarketQuoteResolver.TryResolveStakeableQuote(prediction, fixture, storedMatch: null, out var quote) ||
            quote.DecimalOdds <= 1d)
        {
            return false;
        }

        liveOdds = quote.DecimalOdds;
        marketProbability = quote.MarketProbability;
        return true;
    }

    private async Task<(HashSet<string> Rollover, HashSet<string> Banker, HashSet<string> Ladder)> LoadMorningUsedFixturesAsync(
        DateOnly today,
        string currentRunLabel)
    {
        var rollover = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var banker = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ladder = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.Equals(currentRunLabel, BetslipRunLabels.Midday, StringComparison.OrdinalIgnoreCase))
        {
            return (rollover, banker, ladder);
        }

        var morningSets = await _dbContext.BetslipSets
            .AsNoTracking()
            .Include(s => s.Slips)
                .ThenInclude(s => s.Selections)
            .Where(s => s.SlipLocalDate == today && s.RunLabel == BetslipRunLabels.Morning)
            .ToListAsync();

        var morningSelections = morningSets
            .SelectMany(s => s.Slips)
            .SelectMany(s => s.Selections)
            .Where(s => s.PredictionId is > 0)
            .Select(s => s.PredictionId!.Value)
            .Distinct()
            .ToList();

        var fixtureByPredictionId = new Dictionary<int, string>();
        if (morningSelections.Count > 0)
        {
            var rows = await _dbContext.Predictions
                .AsNoTracking()
                .Where(p => morningSelections.Contains(p.Id))
                .Select(p => new { p.Id, p.FixtureKey, p.League, p.HomeTeam, p.AwayTeam, p.MatchLocalDate })
                .ToListAsync();

            foreach (var row in rows)
            {
                fixtureByPredictionId[row.Id] = string.IsNullOrWhiteSpace(row.FixtureKey)
                    ? $"{row.League}|{row.HomeTeam}|{row.AwayTeam}|{row.MatchLocalDate}"
                    : row.FixtureKey;
            }
        }

        foreach (var slip in morningSets.SelectMany(s => s.Slips))
        {
            HashSet<string>? target = null;
            if (IsRolloverSlip(slip))
            {
                target = rollover;
            }
            else if (IsBankerSlip(slip))
            {
                target = banker;
            }
            else if (IsLadderSlip(slip))
            {
                target = ladder;
            }

            if (target is null)
            {
                continue;
            }

            foreach (var selection in slip.Selections)
            {
                if (selection.PredictionId is int predictionId &&
                    fixtureByPredictionId.TryGetValue(predictionId, out var key))
                {
                    target.Add(key);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(selection.HomeTeam) || string.IsNullOrWhiteSpace(selection.AwayTeam))
                {
                    continue;
                }

                var matchDate = selection.MatchDateTimeUtc is DateTime kickoffUtc
                    ? DateTimeProvider.ConvertUtcToLocalDate(kickoffUtc)
                    : today;
                target.Add($"{selection.League}|{selection.HomeTeam}|{selection.AwayTeam}|{matchDate}");
            }
        }

        return (rollover, banker, ladder);
    }

    private static HashSet<string> CollectFixtureKeys(IEnumerable<ComposedBetslip> slips)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddFixtureKeys(keys, slips);
        return keys;
    }

    private static void UnionFixtureKeys(HashSet<string> keys, IEnumerable<string> extra)
    {
        foreach (var key in extra)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                keys.Add(key);
            }
        }
    }

    private static void AddFixtureKeys(HashSet<string> keys, IEnumerable<ComposedBetslip> slips)
    {
        foreach (var slip in slips)
        {
            foreach (var selection in slip.Selections)
            {
                if (!string.IsNullOrWhiteSpace(selection.FixtureKey))
                {
                    keys.Add(selection.FixtureKey);
                }
            }
        }
    }

    private static List<LiveQuotedCandidate> ExcludeUsedFixtures(
        IReadOnlyList<LiveQuotedCandidate> candidates,
        IReadOnlySet<string> usedFixtureKeys)
    {
        if (usedFixtureKeys.Count == 0)
        {
            return candidates.ToList();
        }

        return candidates
            .Where(c => !IsFixtureUsed(c.Candidate.FixtureKey, usedFixtureKeys))
            .ToList();
    }

    private static List<LiveQuotedCandidate> IncludeOnlyFixtures(
        IReadOnlyList<LiveQuotedCandidate> candidates,
        IReadOnlySet<string> fixtureKeys)
    {
        if (fixtureKeys.Count == 0)
        {
            return [];
        }

        return candidates
            .Where(c => !string.IsNullOrWhiteSpace(c.Candidate.FixtureKey) &&
                        fixtureKeys.Contains(c.Candidate.FixtureKey))
            .ToList();
    }

    private static List<BetslipComposerCandidate> ExcludeUsedFixtures(
        IReadOnlyList<BetslipComposerCandidate> candidates,
        IReadOnlySet<string> usedFixtureKeys)
    {
        if (usedFixtureKeys.Count == 0)
        {
            return candidates.ToList();
        }

        return candidates
            .Where(c => !IsFixtureUsed(c.FixtureKey, usedFixtureKeys))
            .ToList();
    }

    private static bool IsFixtureUsed(string? fixtureKey, IReadOnlySet<string> usedFixtureKeys) =>
        !string.IsNullOrWhiteSpace(fixtureKey) && usedFixtureKeys.Contains(fixtureKey);

    private static string ResolveFixtureKey(Prediction prediction) =>
        string.IsNullOrWhiteSpace(prediction.FixtureKey)
            ? $"{prediction.League}|{prediction.HomeTeam}|{prediction.AwayTeam}|{prediction.MatchLocalDate}"
            : prediction.FixtureKey;

    private static BetslipComposerCandidate ToCandidate(
        Prediction prediction,
        IReadOnlyDictionary<int, double> oddsByPredictionId)
    {
        oddsByPredictionId.TryGetValue(prediction.Id, out var odds);
        return new BetslipComposerCandidate
        {
            PredictionId = prediction.Id,
            FixtureKey = ResolveFixtureKey(prediction),
            League = prediction.League,
            HomeTeam = prediction.HomeTeam,
            AwayTeam = prediction.AwayTeam,
            Market = ToBookingMarket(prediction.PredictionCategory),
            PredictedOutcome = prediction.PredictedOutcome,
            PredictionCategory = prediction.PredictionCategory,
            Confidence = prediction.ConfidenceScore ?? prediction.RawConfidenceScore ?? 0m,
            MatchDateTimeUtc = prediction.MatchDateTime,
            DecimalOdds = odds > 1 ? odds : null
        };
    }

    private static string ToBookingMarket(string category) =>
        category switch
        {
            "BothTeamsScore" => "BTTS",
            "Over2.5Goals" => "Over2.5",
            "Under2.5Goals" => "Under2.5",
            "Over1.5Goals" => "Over1.5",
            "DoubleChance" => "DoubleChance",
            "Draw" => "1X2",
            "StraightWin" => "StraightWin",
            _ => category
        };

    private static string NormalizeRunLabel(string? runLabel, DateTime localNow)
    {
        if (!string.IsNullOrWhiteSpace(runLabel))
        {
            var normalized = runLabel.Trim().ToLowerInvariant();
            if (normalized is BetslipRunLabels.Morning or BetslipRunLabels.Midday)
            {
                return normalized;
            }
        }

        return localNow.Hour < 12 ? BetslipRunLabels.Morning : BetslipRunLabels.Midday;
    }

    private async Task LogStatusAsync(string status, string message)
    {
        await _dbContext.ScrapingLogs.AddAsync(new ScrapingLog
        {
            EventName = ScrapingEventNames.BetslipGeneration,
            Timestamp = DateTime.UtcNow,
            Status = status,
            Message = message
        });
        await _dbContext.SaveChangesAsync();
    }

    private ComposedBetslip? ComposeSmartAccaFromPassers(
        IReadOnlyList<LiveQuotedCandidate> freshPassers,
        BetslipSettings settings)
    {
        var result = TryComposeSmartAcca(freshPassers, settings);
        if (result is null)
        {
            _logger.LogInformation(
                "Smart Acca skipped: could not pack an {MinOdds:0.#}-{MaxOdds:0.#}x slip from {PoolCount} unused live-quoted picks.",
                settings.SmartAccaMinOdds,
                settings.SmartAccaMaxOdds,
                freshPassers.Count);
            return null;
        }

        var combined = BankerSlipComposer.CalculateCombinedOdds(result.Selections);
        var tierLabel = result.UsedFallbackRange
            ? $"Smart Acca ({result.ActiveMinOdds:0.#}-{result.ActiveMaxOdds:0.#}x)"
            : $"Smart Acca ({settings.SmartAccaMinOdds:0.#}-{settings.SmartAccaMaxOdds:0.#}x)";

        _logger.LogInformation(
            "Smart Acca composed: {Legs} legs, {CombinedOdds:0.##}x ({RangeKind} range).",
            result.Selections.Count,
            combined,
            result.UsedFallbackRange ? "fallback" : "primary");

        return new ComposedBetslip
        {
            SlipNumber = SmartAccaSlipNumber,
            Title = "Smart Acca",
            TierLabel = tierLabel,
            TargetMinSelections = 3,
            TargetMaxSelections = settings.SmartAccaMaxPicks,
            Selections = result.Selections.ToList(),
            ShortfallNote = result.UsedFallbackRange
                ? $"Widened Smart Acca odds range to {result.ActiveMinOdds:0.#}-{result.ActiveMaxOdds:0.#}x."
                : null,
            AiSummary = "Mid-odds 8x–20x accumulator prioritizing higher-tier leagues and strongest model confidence between Banker and Ladder.",
            TargetCombinedOdds = combined,
            ActiveMinOdds = result.ActiveMinOdds,
            ActiveMaxOdds = result.ActiveMaxOdds
        };
    }

    private static BankerCompositionResult? TryComposeSmartAcca(
        IReadOnlyList<LiveQuotedCandidate> passers,
        BetslipSettings settings)
    {
        if (passers.Count < 2)
        {
            return null;
        }

        // Prioritize higher-tier recognizable leagues first, then model research/confidence score.
        var eligible = passers
            .Select(p => p.Candidate)
            .Where(c => (double)c.Confidence >= settings.SmartAccaMinConfidence)
            .OrderByDescending(c => GetLeagueTierScore(c.League))
            .ThenByDescending(c => c.ResearchScore ?? ((double)c.Confidence * 100d))
            .ThenBy(c => c.PredictionId)
            .ToList();

        if (eligible.Count < 2)
        {
            return null;
        }

        var composed = BankerSlipComposer.Compose(
            eligible,
            settings.SmartAccaMinOdds,
            settings.SmartAccaMaxOdds,
            settings.SmartAccaFallbackMinOdds,
            settings.SmartAccaFallbackMaxOdds,
            settings.SmartAccaMaxPicks,
            settings.SmartAccaMinConfidence,
            settings.SmartAccaShortlistSize);

        return composed.IsEmpty ? null : composed;
    }

    private ComposedBetslip? ComposeCuratedSgmSlip(IReadOnlyList<Prediction> predictions)
    {
        if (predictions.Count == 0 || _sameGameMultiService is null)
        {
            return null;
        }

        // Marquee match hierarchy:
        // Tier 1 (UEFA / Big 5) -> Tier 2 (Eredivisie / Championship / etc.) -> Highest Model Confidence
        var marqueeGroup = predictions
            .GroupBy(p => p.FixtureKey, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => GetLeagueTierScore(g.First().League))
            .ThenByDescending(g => g.Count())
            .ThenByDescending(g => g.Average(p => (double)(p.ConfidenceScore ?? 0.5m)))
            .FirstOrDefault();

        if (marqueeGroup is null)
        {
            return null;
        }

        var marqueeFixture = marqueeGroup.First();
        var straightWinPred = marqueeGroup.FirstOrDefault(p =>
            string.Equals(p.PredictionCategory, "StraightWin", StringComparison.OrdinalIgnoreCase));
        var over25Pred = marqueeGroup.FirstOrDefault(p =>
            string.Equals(p.PredictionCategory, "Over2.5Goals", StringComparison.OrdinalIgnoreCase));

        var over25Prob = over25Pred?.ConfidenceScore != null
            ? (double)(over25Pred.ConfidenceScore.Value > 1m ? over25Pred.ConfidenceScore.Value / 100m : over25Pred.ConfidenceScore.Value)
            : 0.52;

        var predictedDirection = straightWinPred?.PredictedOutcome?.Trim().ToLowerInvariant() ?? string.Empty;
        var straightWinConfidence = straightWinPred?.ConfidenceScore != null
            ? (double)(straightWinPred.ConfidenceScore.Value > 1m ? straightWinPred.ConfidenceScore.Value / 100m : straightWinPred.ConfidenceScore.Value)
            : 0.40;

        double homeProb, awayProb;
        if (predictedDirection.Contains("home") || predictedDirection == "1")
        {
            homeProb = Math.Clamp(straightWinConfidence, 0.40, 0.85);
            awayProb = Math.Clamp(1.0 - homeProb - 0.22, 0.05, 0.40);
        }
        else if (predictedDirection.Contains("away") || predictedDirection == "2")
        {
            awayProb = Math.Clamp(straightWinConfidence, 0.40, 0.85);
            homeProb = Math.Clamp(1.0 - awayProb - 0.22, 0.05, 0.40);
        }
        else
        {
            homeProb = 0.35;
            awayProb = 0.35;
        }

        var totalXg = Math.Clamp(1.8 + (over25Prob - 0.4) * 2.5, 1.2, 3.8);
        var homeShare = Math.Clamp((homeProb + 0.1) / (homeProb + awayProb + 0.2), 0.15, 0.85);
        var homeLambda = Math.Clamp(totalXg * homeShare, 0.4, 3.2);
        var awayMu = Math.Clamp(totalXg * (1.0 - homeShare), 0.4, 3.2);

        var curated = _sameGameMultiService.FindCuratedCombinations(homeLambda, awayMu, -0.11, 2.0, 6.0);
        if (curated.Count == 0)
        {
            return null;
        }

        // Directional alignment: Only accept combinations matching the favored team
        var alignedCombos = curated.Where(c => IsComboAlignedWithDirection(c, predictedDirection)).ToList();
        if (alignedCombos.Count == 0)
        {
            alignedCombos = curated.ToList();
        }

        // Target Balanced Value band (2.2x - 4.5x)
        const double targetMinOdds = 2.2;
        const double targetMaxOdds = 4.5;
        var inBand = alignedCombos
            .Where(c => c.FairDecimalOdds >= targetMinOdds && c.FairDecimalOdds <= targetMaxOdds)
            .ToList();

        var pool = inBand.Count > 0 ? inBand : alignedCombos;
        // Rank by balanced value score: joint probability * sqrt(odds)
        var bestCombo = pool
            .OrderByDescending(c => c.ExactJointProbability * Math.Sqrt(Math.Min(c.FairDecimalOdds, 4.5)))
            .First();

        var jointProb = Math.Clamp(bestCombo.ExactJointProbability, 0.01, 0.99);
        var fairOdds = Math.Round(bestCombo.FairDecimalOdds, 2);

        var candidates = bestCombo.Legs.Select(leg => new BetslipComposerCandidate
        {
            PredictionId = marqueeFixture.Id,
            FixtureKey = marqueeFixture.FixtureKey,
            League = marqueeFixture.League,
            HomeTeam = marqueeFixture.HomeTeam,
            AwayTeam = marqueeFixture.AwayTeam,
            Market = leg.Market.ToString(),
            PredictedOutcome = leg.DisplayName,
            PredictionCategory = "BetBuilder",
            Confidence = (decimal)Math.Round(jointProb, 4),
            DecimalOdds = fairOdds,
            MatchDateTimeUtc = marqueeFixture.MatchDateTime,
            AiNote = $"SGM Leg: {leg.DisplayName}"
        }).ToList();

        return new ComposedBetslip
        {
            SlipNumber = SgmSlipNumber,
            Title = $"Bet Builder: {marqueeFixture.HomeTeam} vs {marqueeFixture.AwayTeam}",
            TierLabel = SgmTierLabel,
            TargetMinSelections = bestCombo.Legs.Count,
            TargetMaxSelections = bestCombo.Legs.Count,
            Selections = candidates,
            IsSgm = true,
            TargetCombinedOdds = fairOdds,
            JointProbability = jointProb,
            AiSummary = $"Same-Game Multi (Dixon-Coles model): {marqueeFixture.HomeTeam} vs {marqueeFixture.AwayTeam} — joint probability {jointProb:P1} (fair odds {fairOdds:0.00}x). Legs: {string.Join(" + ", bestCombo.Legs.Select(l => l.DisplayName))}"
        };
    }

    private static int GetLeagueTierScore(string? league)
    {
        if (string.IsNullOrWhiteSpace(league)) return 0;
        var norm = league.ToLowerInvariant();

        // Tier 1: UEFA Competitions & Top 5 European Leagues
        if (norm.Contains("champions league") ||
            norm.Contains("europa league") ||
            norm.Contains("conference league") ||
            norm.Contains("premier league") ||
            norm.Contains("laliga") || norm.Contains("la liga") || norm.Contains("primera division") ||
            norm.Contains("serie a") ||
            norm.Contains("bundesliga") ||
            norm.Contains("ligue 1") ||
            norm.Contains("world cup") ||
            norm.Contains("euro"))
        {
            return 100;
        }

        // Tier 2: Leading secondary European leagues & domestic cups
        if (norm.Contains("championship") ||
            norm.Contains("eredivisie") ||
            norm.Contains("primeira liga") ||
            norm.Contains("pro league") ||
            norm.Contains("super lig") ||
            norm.Contains("premiership") ||
            norm.Contains("copa libertadores") ||
            norm.Contains("fa cup") ||
            norm.Contains("copa del rey") ||
            norm.Contains("dfb pokal") ||
            norm.Contains("coppa italia") ||
            norm.Contains("coupe de france") ||
            norm.Contains("mls") ||
            norm.Contains("brasileiro") ||
            norm.Contains("serie b") ||
            norm.Contains("2. bundesliga") ||
            norm.Contains("segunda"))
        {
            return 60;
        }

        // Tier 3: Other standard domestic leagues
        if (!norm.Contains("women") && !norm.Contains("u21") && !norm.Contains("u19") && !norm.Contains("reserve") && !norm.Contains("amateur"))
        {
            return 30;
        }

        // Tier 4: Youth, reserve, lower cup
        return 10;
    }

    private static bool IsComboAlignedWithDirection(SameGameMultiResult combo, string predictedDirection)
    {
        var isHome = predictedDirection.Contains("home") || predictedDirection == "1";
        var isAway = predictedDirection.Contains("away") || predictedDirection == "2";

        foreach (var leg in combo.Legs)
        {
            if (isHome)
            {
                if (leg.Market is SameGameMultiMarket.AwayWin or SameGameMultiMarket.DoubleChanceX2 or SameGameMultiMarket.AwayOver15Goals)
                {
                    return false;
                }
            }
            else if (isAway)
            {
                if (leg.Market is SameGameMultiMarket.HomeWin or SameGameMultiMarket.DoubleChance1X or SameGameMultiMarket.HomeOver15Goals)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private sealed record SignalPayload(string? Summary, bool AllSignalsAlign, bool ModelDivergesFromBookmaker);
}
