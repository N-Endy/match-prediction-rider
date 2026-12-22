using System.Globalization;
using System.Text.Json;
using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Application.Services;

/// <summary>
/// Diagnostics-gated curation, SportyBet booking, and settlement service for
/// owner-only promotional Twitter slips (/Admin/TwitterStudio).
/// </summary>
public sealed class TwitterSlipCurationService : ITwitterSlipCurationService
{
    private const int KickoffBufferMinutes = 45;
    private const int LedgerWindowDays = 30;
    private const int HotSliceMinimumSamples = 15;
    private const double MaxAccumulatorOverconfidenceGap = 0.075;
    private const double MinAccumulatorBookmakerGap = -0.04;
    private const double MinValueSingleEdge = 0.02;
    private const double MaxValueSingleEdge = 0.095;
    private const double NegativeSteamDriftCeiling = 0.08;
    private const double LogOddsStep = 0.005;

    private static readonly HashSet<string> SafeAnchorCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "DoubleChance",
        "Over1.5Goals",
        "StraightWin",
        "Over0.5HT"
    };

    private static readonly HashSet<string> SmartAccaBaseCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "DoubleChance",
        "Over1.5Goals",
        "StraightWin",
        "Over0.5HT",
        "Under2.5Goals"
    };

    private static readonly HashSet<string> SmartAccaHotOnlyCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Over2.5Goals",
        "BothTeamsScore"
    };

    private static readonly HashSet<string> ValueSingleCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Draw",
        "StraightWin",
        "Under2.5Goals",
        "BothTeamsScore",
        "Over2.5Goals"
    };

    private static readonly JsonSerializerOptions ReceiptJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ApplicationDbContext _dbContext;
    private readonly ISportyBetBookingService _bookingService;
    private readonly IConfiguration? _configuration;
    private readonly ILogger<TwitterSlipCurationService> _logger;

    public TwitterSlipCurationService(
        ApplicationDbContext dbContext,
        ISportyBetBookingService bookingService,
        ILogger<TwitterSlipCurationService> logger,
        IConfiguration? configuration = null)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _bookingService = bookingService ?? throw new ArgumentNullException(nameof(bookingService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _configuration = configuration;
    }

    public async Task<TwitterStudioViewDto> GetStudioViewAsync(DateOnly? targetDate = null, CancellationToken ct = default)
    {
        var date = targetDate ?? DateTimeProvider.GetLocalDate();
        var brandUrl = ResolveBrandUrl();
        var configuredHandle = ResolveConfiguredHandle();

        var todayTickets = await _dbContext.TwitterPromoTickets
            .AsNoTracking()
            .Include(t => t.Legs)
            .Where(t => t.SlateDate == date)
            .ToListAsync(ct);

        todayTickets = OrderTicketsBySlot(todayTickets);

        var cutoffDate = date.AddDays(-LedgerWindowDays);
        var windowTickets = await _dbContext.TwitterPromoTickets
            .AsNoTracking()
            .Include(t => t.Legs)
            .Where(t => t.SlateDate >= cutoffDate)
            .OrderByDescending(t => t.SlateDate)
            .ThenByDescending(t => t.CreatedAtUtc)
            .ToListAsync(ct);

        var ledger = BuildLedgerSummary(windowTickets);
        var last7dCutoff = date.AddDays(-7);
        var last7dTickets = windowTickets.Where(t => t.SlateDate >= last7dCutoff).ToList();

        TwitterDiagnosticsReceipt? latestFunnel = null;
        foreach (var ticket in todayTickets)
        {
            var parsed = TryParseReceipt(ticket.DiagnosticsReceiptJson);
            if (parsed is not null && parsed.TotalUpcomingPublished > 0)
            {
                latestFunnel = parsed;
                break;
            }
        }

        return new TwitterStudioViewDto
        {
            SlateDate = date,
            SlateDateLabel = date.ToString("dddd, d MMMM yyyy", CultureInfo.InvariantCulture),
            DefaultBrandUrl = brandUrl,
            ConfiguredHandle = configuredHandle,
            TodayTickets = todayTickets,
            RecentHistory = windowTickets.Where(t => t.Status != "Skipped").Take(30).ToList(),
            Ledger30d = ledger,
            LatestFunnel = latestFunnel,
            WeeklyRecapTweetText = TwitterTweetFormatter.BuildWeeklyRecapTweet(ledger, last7dTickets, brandUrl, configuredHandle)
        };
    }

    public async Task<TwitterStudioViewDto> GenerateOrRefreshSlateAsync(
        DateOnly? targetDate = null,
        string? onlySlotKind = null,
        bool forceUnlock = false,
        CancellationToken ct = default)
    {
        var date = targetDate ?? DateTimeProvider.GetLocalDate();
        var nowUtc = DateTime.UtcNow;
        var brandUrl = ResolveBrandUrl();
        var configuredHandle = ResolveConfiguredHandle();

        var existingToday = await _dbContext.TwitterPromoTickets
            .Include(t => t.Legs)
            .Where(t => t.SlateDate == date)
            .ToListAsync(ct);

        var existingBySlot = existingToday.ToDictionary(t => t.SlotKind, StringComparer.OrdinalIgnoreCase);

        var slotsToRun = string.IsNullOrWhiteSpace(onlySlotKind)
            ? TwitterPromoSlotKinds.Ordered
            : TwitterPromoSlotKinds.Ordered
                .Where(s => string.Equals(s, onlySlotKind, StringComparison.OrdinalIgnoreCase))
                .ToArray();

        if (slotsToRun.Length == 0)
        {
            return await GetStudioViewAsync(date, ct);
        }

        // Load clean diagnostics-gated candidates once for this slate
        var (candidates, baseFunnel) = await LoadAndFilterCandidatesAsync(date, nowUtc, ct);

        // Track DailySafe fixture keys so SmartAcca minimizes overlap where possible
        var safeFixtureKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existingBySlot.TryGetValue(TwitterPromoSlotKinds.DailySafe, out var existingSafe) &&
            IsTicketLocked(existingSafe, forceUnlock))
        {
            foreach (var leg in existingSafe.Legs)
            {
                safeFixtureKeys.Add(leg.FixtureKey);
            }
        }

        foreach (var slotKind in slotsToRun)
        {
            if (existingBySlot.TryGetValue(slotKind, out var existing) && IsTicketLocked(existing, forceUnlock))
            {
                _logger.LogInformation(
                    "Twitter Studio skipped regeneration for locked/posted slot {SlotKind} on {SlateDate}.",
                    slotKind,
                    date);
                continue;
            }

            var (selectedLegs, skipReason) = slotKind switch
            {
                TwitterPromoSlotKinds.DailySafe => SelectDailySafe(candidates),
                TwitterPromoSlotKinds.SmartAcca => SelectSmartAcca(candidates, safeFixtureKeys),
                TwitterPromoSlotKinds.ValueSingle => SelectValueSingle(candidates),
                _ => (new List<CuratedCandidate>(), "Unknown slot.")
            };

            if (slotKind == TwitterPromoSlotKinds.DailySafe)
            {
                safeFixtureKeys.Clear();
                foreach (var c in selectedLegs)
                {
                    safeFixtureKeys.Add(c.FixtureKey);
                }
            }

            var receipt = CloneFunnelForTicket(baseFunnel, selectedLegs);
            var booking = selectedLegs.Count > 0
                ? await BookWithAliasRetryAsync(selectedLegs, ct)
                : new BookingOutcome(null, null, 0);

            var ticketRecord = existing ?? new TwitterPromoTicketRecord
            {
                SlateDate = date,
                SlotKind = slotKind
            };

            if (existing is null)
            {
                await _dbContext.TwitterPromoTickets.AddAsync(ticketRecord, ct);
            }
            else
            {
                _dbContext.TwitterPromoTicketLegs.RemoveRange(existing.Legs);
                existing.Legs.Clear();
            }

            ticketRecord.CreatedAtUtc = nowUtc;
            ticketRecord.SettledAtUtc = null;
            ticketRecord.RealizedUnitsPnl = null;
            if (forceUnlock)
            {
                ticketRecord.IsPostedToTwitter = false;
                ticketRecord.PostedAtUtc = null;
            }

            if (selectedLegs.Count == 0)
            {
                ticketRecord.Status = "Skipped";
                ticketRecord.Title = $"{TwitterPromoSlotKinds.ToDisplayName(slotKind)} · No Clean Play";
                ticketRecord.CombinedOdds = 0m;
                ticketRecord.EstimatedHitProbability = 0m;
                ticketRecord.LegCount = 0;
                ticketRecord.BookingCode = null;
                ticketRecord.BookingUrl = null;
                ticketRecord.BookedCount = 0;
                ticketRecord.SkipReason = skipReason;
                receipt.SummaryLine = skipReason ?? "No clean candidates cleared diagnostics gates.";
                ticketRecord.DiagnosticsReceiptJson = JsonSerializer.Serialize(receipt, ReceiptJsonOptions);
                ticketRecord.PreMatchTweetText = TwitterTweetFormatter.BuildPreMatchTweet(ticketRecord, receipt, brandUrl, configuredHandle);
            }
            else
            {
                var combinedOdds = Math.Round(
                    selectedLegs.Aggregate(1.0m, (acc, c) => acc * c.Odds),
                    2);
                var jointProb = Math.Round(
                    selectedLegs.Aggregate(1.0m, (acc, c) => acc * (decimal)c.EffectiveProbability),
                    4);

                ticketRecord.Status = "Pending";
                ticketRecord.Title = $"{TwitterPromoSlotKinds.ToDisplayName(slotKind)} · {combinedOdds.ToString("0.00", CultureInfo.InvariantCulture)}x";
                ticketRecord.CombinedOdds = combinedOdds;
                ticketRecord.EstimatedHitProbability = jointProb;
                ticketRecord.LegCount = selectedLegs.Count;
                ticketRecord.BookingCode = booking.BookingCode;
                ticketRecord.BookingUrl = booking.BookingUrl;
                ticketRecord.BookedCount = booking.BookedCount;
                ticketRecord.SkipReason = null;

                foreach (var leg in selectedLegs.OrderBy(c => c.Prediction.MatchDateTime ?? DateTime.MaxValue))
                {
                    ticketRecord.Legs.Add(new TwitterPromoTicketLegRecord
                    {
                        PredictionId = leg.Prediction.Id,
                        FixtureKey = Bound(leg.FixtureKey, 200),
                        HomeTeam = Bound(leg.Prediction.HomeTeam, 120),
                        AwayTeam = Bound(leg.Prediction.AwayTeam, 120),
                        League = Bound(leg.Prediction.League, 160),
                        KickoffUtc = leg.Prediction.MatchDateTime,
                        KickoffLocalLabel = ResolveKickoffLabel(leg.Prediction),
                        MarketCategory = Bound(leg.Prediction.PredictionCategory, 48),
                        PredictedOutcome = Bound(leg.Prediction.PredictedOutcome ?? string.Empty, 64),
                        DecimalOdds = leg.Odds,
                        CalibratedProbability = Math.Round((decimal)leg.CalibratedProbability, 4),
                        BookmakerProbability = leg.BookmakerProbability.HasValue
                            ? Math.Round((decimal)leg.BookmakerProbability.Value, 4)
                            : null,
                        HasStatisticalSignal = leg.HasStatisticalSignal,
                        IsHotLeagueSlice = leg.IsHotLeagueSlice,
                        Status = "Pending"
                    });
                }

                receipt.SummaryLine =
                    $"0 cold pockets · Max BK gap {receipt.MaxBookmakerGapPercent:+0.0;-0.0;0.0}% · {receipt.StatBackedLegCount}/{selectedLegs.Count} stat-backed" +
                    (receipt.HotSliceLegCount > 0 ? $" · {receipt.HotSliceLegCount} hot-league" : string.Empty);

                ticketRecord.DiagnosticsReceiptJson = JsonSerializer.Serialize(receipt, ReceiptJsonOptions);
                ticketRecord.PreMatchTweetText = TwitterTweetFormatter.BuildPreMatchTweet(ticketRecord, receipt, brandUrl, configuredHandle);
            }
        }

        await _dbContext.SaveChangesAsync(ct);
        return await GetStudioViewAsync(date, ct);
    }

    public async Task<TwitterPromoTicketRecord?> TogglePostedAsync(int ticketId, CancellationToken ct = default)
    {
        var ticket = await _dbContext.TwitterPromoTickets
            .Include(t => t.Legs)
            .FirstOrDefaultAsync(t => t.Id == ticketId, ct);

        if (ticket is null || string.Equals(ticket.Status, "Skipped", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        ticket.IsPostedToTwitter = !ticket.IsPostedToTwitter;
        ticket.PostedAtUtc = ticket.IsPostedToTwitter ? DateTime.UtcNow : null;
        await _dbContext.SaveChangesAsync(ct);
        return ticket;
    }

    public async Task<TwitterPromoTicketRecord?> SettleLegManuallyAsync(
        int legId,
        string status,
        string? settledScore = null,
        CancellationToken ct = default)
    {
        var normalizedStatus = NormalizeManualLegStatus(status);
        if (normalizedStatus is null)
        {
            return null;
        }

        var ticket = await _dbContext.TwitterPromoTickets
            .Include(t => t.Legs)
            .FirstOrDefaultAsync(t => t.Legs.Any(l => l.Id == legId), ct);

        if (ticket is null || string.Equals(ticket.Status, "Skipped", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var leg = ticket.Legs.FirstOrDefault(l => l.Id == legId);
        if (leg is null)
        {
            return null;
        }

        var nowUtc = DateTime.UtcNow;
        leg.Status = normalizedStatus;
        if (normalizedStatus == "Pending")
        {
            leg.SettledScore = null;
            leg.SettledAtUtc = null;
        }
        else if (normalizedStatus == "Void")
        {
            leg.SettledScore = string.IsNullOrWhiteSpace(settledScore) ? "VOID" : Bound(settledScore, 32);
            leg.SettledAtUtc = nowUtc;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(settledScore))
            {
                leg.SettledScore = Bound(settledScore, 32);
            }
            leg.SettledAtUtc = nowUtc;
        }

        RecomputeTicketSettlement(ticket, nowUtc);
        await _dbContext.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Twitter Studio manual leg settlement: ticket {TicketId} leg {LegId} -> {LegStatus} (ticket now {TicketStatus}, odds {Odds:0.00}x).",
            ticket.Id,
            leg.Id,
            leg.Status,
            ticket.Status,
            ticket.CombinedOdds);

        return ticket;
    }

    public async Task<int> SettlePendingTicketsAsync(CancellationToken ct = default)
    {
        var pendingTickets = await _dbContext.TwitterPromoTickets
            .Include(t => t.Legs)
            .Where(t => t.Status == "Pending")
            .ToListAsync(ct);

        if (pendingTickets.Count == 0)
        {
            return 0;
        }

        var nowUtc = DateTime.UtcNow;
        var staleVoidCutoffDate = DateTimeProvider.GetLocalDate().AddDays(-2);

        var predictionIds = pendingTickets
            .SelectMany(t => t.Legs)
            .Select(l => l.PredictionId)
            .Distinct()
            .ToList();

        var predictionsById = predictionIds.Count == 0
            ? new Dictionary<int, Prediction>()
            : await _dbContext.Predictions
                .AsNoTracking()
                .Where(p => predictionIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, ct);

        var unresolvedFixtureKeys = pendingTickets
            .SelectMany(t => t.Legs)
            .Where(l =>
            {
                if (!predictionsById.TryGetValue(l.PredictionId, out var p))
                {
                    return !string.IsNullOrWhiteSpace(l.FixtureKey);
                }

                return !IsVoidOrPostponed(p) && !ForecastEvaluationService.IsPredictionCompletedForAnalytics(p);
            })
            .Select(l => l.FixtureKey)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var siblingLookup = new Dictionary<string, Prediction>(StringComparer.OrdinalIgnoreCase);
        if (unresolvedFixtureKeys.Count > 0)
        {
            var siblings = await _dbContext.Predictions
                .AsNoTracking()
                .Where(p => unresolvedFixtureKeys.Contains(p.FixtureKey))
                .ToListAsync(ct);

            foreach (var group in siblings.GroupBy(
                         p => BuildSiblingKey(p.FixtureKey, p.PredictionCategory, p.PredictedOutcome),
                         StringComparer.OrdinalIgnoreCase))
            {
                siblingLookup[group.Key] = group
                    .OrderByDescending(p => ForecastEvaluationService.IsPredictionCompletedForAnalytics(p) || IsVoidOrPostponed(p))
                    .ThenByDescending(p => p.IsCurrentRevision)
                    .ThenByDescending(p => p.Id)
                    .First();
            }
        }

        var settledTicketsCount = 0;
        var anyLegChanged = false;

        foreach (var ticket in pendingTickets)
        {
            if (ticket.Legs.Count == 0)
            {
                ticket.Status = "Skipped";
                ticket.RealizedUnitsPnl = 0m;
                ticket.SettledAtUtc = nowUtc;
                settledTicketsCount++;
                continue;
            }

            foreach (var leg in ticket.Legs.Where(l => l.Status == "Pending"))
            {
                predictionsById.TryGetValue(leg.PredictionId, out var prediction);
                if (prediction is null ||
                    (!IsVoidOrPostponed(prediction) && !ForecastEvaluationService.IsPredictionCompletedForAnalytics(prediction)))
                {
                    var key = BuildSiblingKey(leg.FixtureKey, leg.MarketCategory, leg.PredictedOutcome);
                    if (siblingLookup.TryGetValue(key, out var sibling) &&
                        (ForecastEvaluationService.IsPredictionCompletedForAnalytics(sibling) || IsVoidOrPostponed(sibling)))
                    {
                        prediction = sibling;
                    }
                }

                if (prediction is not null && IsVoidOrPostponed(prediction))
                {
                    leg.Status = "Void";
                    leg.SettledScore = "VOID";
                    leg.SettledAtUtc = nowUtc;
                    anyLegChanged = true;
                }
                else if (prediction is not null && ForecastEvaluationService.IsPredictionCompletedForAnalytics(prediction))
                {
                    leg.Status = ForecastEvaluationService.IsPredictionCorrectForAnalytics(prediction)
                        ? "Won"
                        : "Lost";
                    leg.SettledScore = FormatSettledScore(prediction);
                    leg.SettledAtUtc = nowUtc;
                    anyLegChanged = true;
                }
                else if (ticket.SlateDate <= staleVoidCutoffDate)
                {
                    leg.Status = "Void";
                    leg.SettledScore = "VOID";
                    leg.SettledAtUtc = nowUtc;
                    anyLegChanged = true;
                }
            }

            if (RecomputeTicketSettlement(ticket, nowUtc))
            {
                settledTicketsCount++;
            }
        }

        if (settledTicketsCount > 0 || anyLegChanged)
        {
            await _dbContext.SaveChangesAsync(ct);
            _logger.LogInformation(
                "Twitter Promo settlement updated {SettledCount} ticket(s).",
                settledTicketsCount);
        }

        return settledTicketsCount;
    }

    private async Task<(List<CuratedCandidate> Candidates, TwitterDiagnosticsReceipt Funnel)> LoadAndFilterCandidatesAsync(
        DateOnly date,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var predictions = await _dbContext.Predictions
            .AsNoTracking()
            .Where(p =>
                p.MatchLocalDate == date &&
                p.IsCurrentRevision &&
                p.WasPublished &&
                (p.ActualScore == null || p.ActualScore == ""))
            .ToListAsync(ct);

        var funnel = new TwitterDiagnosticsReceipt
        {
            TotalUpcomingPublished = predictions.Count
        };

        if (predictions.Count == 0)
        {
            return ([], funnel);
        }

        // Load cold pockets from both suppression profiles and 30d BiasSliceReports
        var suppressedColdPockets = await PublishedMarketSuppressor.EvaluateColdPocketsAsync(_dbContext, ct);
        var biasSlices30d = await _dbContext.BiasSliceReports
            .AsNoTracking()
            .Where(s => s.WindowDays == LedgerWindowDays && s.SliceDimension == ErrorAttributionService.SliceDimensionMarketLeague)
            .ToListAsync(ct);

        var coldSliceKeys = new HashSet<(string Category, string League)>();
        var hotSliceRoi = new Dictionary<(string Category, string League), double>();

        foreach (var kvp in suppressedColdPockets)
        {
            coldSliceKeys.Add(kvp.Key);
        }

        foreach (var slice in biasSlices30d)
        {
            var parsed = ParseMarketLeagueSliceKey(slice.SliceKey);
            if (!parsed.HasValue)
            {
                continue;
            }

            if (slice.IsColdPocket)
            {
                coldSliceKeys.Add(parsed.Value);
            }
            else if (slice.SampleCount >= HotSliceMinimumSamples &&
                     slice.FlatStakeRoiPercent.HasValue &&
                     slice.FlatStakeRoiPercent.Value > 0.0)
            {
                hotSliceRoi[parsed.Value] = slice.FlatStakeRoiPercent.Value;
            }
        }

        // Load odds snapshots across all revisions of today's predictions so midday revisions keep SportyBet quotes
        var allDayPredictionsWithOdds = await (
            from p in _dbContext.Predictions.AsNoTracking()
            join s in _dbContext.PredictionOddsSnapshots.AsNoTracking()
                on p.Id equals s.PredictionId
            where p.MatchLocalDate == date && s.DecimalOdds > 1.0
            select new
            {
                p.FixtureKey,
                p.PredictionCategory,
                p.PredictedOutcome,
                s.DecimalOdds,
                s.ImpliedProbability,
                s.CapturedAtUtc
            }).ToListAsync(ct);

        var oddsBySiblingKey = allDayPredictionsWithOdds
            .GroupBy(x => BuildSiblingKey(x.FixtureKey, x.PredictionCategory, x.PredictedOutcome), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var ordered = g.OrderBy(r => r.CapturedAtUtc).ToList();
                    var earliest = ordered.First();
                    var latest = ordered.Last();
                    return (
                        LatestOdds: latest.DecimalOdds,
                        LatestImplied: latest.ImpliedProbability,
                        EarliestOdds: earliest.DecimalOdds);
                },
                StringComparer.OrdinalIgnoreCase);

        // Load ForecastObservations for Bookmaker de-vigged signal + Statistical signal coverage
        var forecasts = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(f => f.MatchLocalDate == date && f.IsCurrentRevision)
            .ToListAsync(ct);

        var forecastByKey = forecasts
            .GroupBy(f => BuildSiblingKey(f.FixtureKey, f.Market.ToCategory(), f.PredictedOutcome), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(f => f.Id).First(), StringComparer.OrdinalIgnoreCase);

        var kickoffCutoff = nowUtc.AddMinutes(KickoffBufferMinutes);
        var clean = new List<CuratedCandidate>();

        foreach (var pred in predictions)
        {
            // 1. Kickoff buffer (give the user at least 45m to copy & tweet)
            if (pred.MatchDateTime.HasValue && pred.MatchDateTime.Value <= kickoffCutoff)
            {
                funnel.ExcludedKickoffSoon++;
                continue;
            }

            // 2. Risk Auditor hard gate
            if (pred.RecommendPublish == false ||
                string.Equals(pred.RiskLevel, "High", StringComparison.OrdinalIgnoreCase))
            {
                funnel.ExcludedRiskBlocked++;
                continue;
            }

            // 3. Cold pocket hard gate
            var leagueNorm = (pred.League ?? string.Empty).Trim().ToLowerInvariant();
            var sliceKey = (pred.PredictionCategory, leagueNorm);
            if (coldSliceKeys.Contains(sliceKey))
            {
                funnel.ExcludedColdPocket++;
                continue;
            }

            // 4. Real SportyBet odds + negative CLV steam check
            var siblingKey = BuildSiblingKey(pred.FixtureKey, pred.PredictionCategory, pred.PredictedOutcome);
            if (!oddsBySiblingKey.TryGetValue(siblingKey, out var oddsInfo) || oddsInfo.LatestOdds <= 1.02)
            {
                funnel.ExcludedUnpriced++;
                continue;
            }

            if (oddsInfo.EarliestOdds > 1.0 &&
                (oddsInfo.LatestOdds - oddsInfo.EarliestOdds) / oddsInfo.EarliestOdds > NegativeSteamDriftCeiling)
            {
                funnel.ExcludedNegativeSteam++;
                continue;
            }

            // 5. Extract Bookmaker de-vigged probability & Statistical signal backing
            forecastByKey.TryGetValue(siblingKey, out var forecast);
            var (bkSignalProb, statSignalProb) = ExtractSignals(
                forecast?.FeatureContributionsJson,
                pred.PredictionCategory,
                pred.PredictedOutcome);

            var calProb = Math.Clamp((double)(pred.ConfidenceScore ?? 0.50m), 0.05, 0.99);
            var bookmakerProb = bkSignalProb ?? (oddsInfo.LatestImplied is > 0.01 and < 0.995
                ? oddsInfo.LatestImplied
                : Math.Clamp(1.0 / oddsInfo.LatestOdds, 0.05, 0.98));
            var gap = calProb - bookmakerProb;

            // Hard ban HighDivergence (> +9.5%) everywhere — live 30d shows -13.6pp overconfidence
            if (gap > MaxValueSingleEdge)
            {
                funnel.ExcludedBookmakerDivergence++;
                continue;
            }

            var isHot = hotSliceRoi.TryGetValue(sliceKey, out var hotRoi);
            var effectiveProb = Math.Clamp((0.65 * calProb) + (0.35 * bookmakerProb), 0.05, 0.99);

            clean.Add(new CuratedCandidate
            {
                Prediction = pred,
                FixtureKey = string.IsNullOrWhiteSpace(pred.FixtureKey)
                    ? $"{pred.MatchLocalDate:yyyy-MM-dd}|{pred.HomeTeam}|{pred.AwayTeam}"
                    : pred.FixtureKey,
                Odds = Math.Round((decimal)oddsInfo.LatestOdds, 2),
                CalibratedProbability = calProb,
                BookmakerProbability = bookmakerProb,
                EffectiveProbability = effectiveProb,
                BookmakerGap = gap,
                HasStatisticalSignal = statSignalProb.HasValue,
                IsHotLeagueSlice = isHot,
                HotSliceRoiPercent = hotRoi
            });
        }

        funnel.CleanCandidatesAvailable = clean.Count;
        return (clean, funnel);
    }

    private static (List<CuratedCandidate> Legs, string? SkipReason) SelectDailySafe(
        IReadOnlyList<CuratedCandidate> candidates)
    {
        var accaPool = candidates
            .Where(c =>
                SafeAnchorCategories.Contains(c.Prediction.PredictionCategory) &&
                c.BookmakerGap >= MinAccumulatorBookmakerGap &&
                c.BookmakerGap <= MaxAccumulatorOverconfidenceGap &&
                c.Odds >= 1.05m && c.Odds <= 1.85m)
            .ToList();

        // Tier 1: strict >= 78% calibrated probability
        var tier1 = accaPool.Where(c => c.CalibratedProbability >= 0.78).ToList();
        var best = OptimizeAccumulator(
            tier1,
            minOdds: 2.00,
            maxOdds: 3.00,
            minLegs: 3,
            maxLegs: 5,
            maxOver05HtLegs: 1,
            discouragedFixtureKeys: null);

        if (best.Count > 0)
        {
            return (best, null);
        }

        // Tier 2: still strict BANKER floor (>= 75%), zero diagnostics gate compromises
        var tier2 = accaPool.Where(c => c.CalibratedProbability >= 0.75).ToList();
        best = OptimizeAccumulator(
            tier2,
            minOdds: 1.95,
            maxOdds: 3.10,
            minLegs: 3,
            maxLegs: 5,
            maxOver05HtLegs: 1,
            discouragedFixtureKeys: null);

        if (best.Count > 0)
        {
            return (best, null);
        }

        return ([], "Quiet slate: not enough clean ≥75% anchor fixtures to build a diagnostics-safe 2.0x–3.0x Daily Safe slip.");
    }

    private static (List<CuratedCandidate> Legs, string? SkipReason) SelectSmartAcca(
        IReadOnlyList<CuratedCandidate> candidates,
        HashSet<string> safeFixtureKeys)
    {
        var accaPool = candidates
            .Where(c =>
                (SmartAccaBaseCategories.Contains(c.Prediction.PredictionCategory) ||
                 (SmartAccaHotOnlyCategories.Contains(c.Prediction.PredictionCategory) && c.IsHotLeagueSlice)) &&
                c.BookmakerGap >= MinAccumulatorBookmakerGap &&
                c.BookmakerGap <= MaxAccumulatorOverconfidenceGap &&
                c.Odds >= 1.12m && c.Odds <= 2.10m)
            .ToList();

        var tier1 = accaPool.Where(c => c.CalibratedProbability >= 0.72).ToList();
        var best = OptimizeAccumulator(
            tier1,
            minOdds: 5.00,
            maxOdds: 10.00,
            minLegs: 5,
            maxLegs: 8,
            maxOver05HtLegs: 2,
            discouragedFixtureKeys: safeFixtureKeys);

        if (best.Count > 0)
        {
            return (best, null);
        }

        var tier2 = accaPool.Where(c => c.CalibratedProbability >= 0.68).ToList();
        best = OptimizeAccumulator(
            tier2,
            minOdds: 4.80,
            maxOdds: 10.50,
            minLegs: 5,
            maxLegs: 8,
            maxOver05HtLegs: 2,
            discouragedFixtureKeys: safeFixtureKeys);

        if (best.Count > 0)
        {
            return (best, null);
        }

        return ([], "Quiet slate: not enough clean ≥68% diagnostics-cleared fixtures to compose a 5.0x–10.0x Smart Acca.");
    }

    private static (List<CuratedCandidate> Legs, string? SkipReason) SelectValueSingle(
        IReadOnlyList<CuratedCandidate> candidates)
    {
        var eligible = candidates
            .Where(c =>
                ValueSingleCategories.Contains(c.Prediction.PredictionCategory) &&
                c.Odds >= 2.20m && c.Odds <= 3.80m &&
                c.BookmakerGap >= MinValueSingleEdge &&
                c.BookmakerGap <= MaxValueSingleEdge &&
                (string.Equals(c.Prediction.PredictionCategory, "Draw", StringComparison.OrdinalIgnoreCase)
                    ? c.CalibratedProbability >= 0.30
                    : c.CalibratedProbability >= 0.45))
            .OrderByDescending(c =>
                (c.BookmakerGap * 2.5) +
                (c.IsHotLeagueSlice ? 0.12 : 0.0) +
                (c.HasStatisticalSignal ? 0.08 : 0.0) +
                (string.Equals(c.Prediction.PredictionCategory, "Draw", StringComparison.OrdinalIgnoreCase) && c.IsHotLeagueSlice ? 0.06 : 0.0) +
                (Math.Min(c.HotSliceRoiPercent, 40.0) / 400.0))
            .FirstOrDefault();

        if (eligible is not null)
        {
            return ([eligible], null);
        }

        return ([], "No clean 2.2x–3.8x Value Single with +2%..+9.5% bookmaker edge cleared diagnostics gates today.");
    }

    /// <summary>
    /// Exact dynamic programming in discretized log-odds space enforcing strict 1-leg-per-fixture,
    /// HT-goal leg cap, and maximum true joint hit probability inside [minOdds, maxOdds].
    /// </summary>
    internal static List<CuratedCandidate> OptimizeAccumulator(
        IReadOnlyList<CuratedCandidate> pool,
        double minOdds,
        double maxOdds,
        int minLegs,
        int maxLegs,
        int maxOver05HtLegs,
        HashSet<string>? discouragedFixtureKeys)
    {
        if (pool.Count < minLegs)
        {
            return [];
        }

        // Group options by FixtureKey so at most 1 market per fixture can ever be selected
        var fixtureGroups = pool
            .GroupBy(c => c.FixtureKey, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Max(c => ScoreSingleLeg(c, discouragedFixtureKeys)))
            .Take(32)
            .Select(g => g
                .OrderByDescending(c => ScoreSingleLeg(c, discouragedFixtureKeys))
                .Take(3)
                .ToList())
            .ToList();

        if (fixtureGroups.Count < minLegs)
        {
            return [];
        }

        var maxLog = Math.Log(maxOdds * 1.02);
        var maxBin = (int)Math.Ceiling(maxLog / LogOddsStep) + 1;

        // State keyed by (oddsBin, legCount, htCount) -> (bestScore, picks)
        var dp = new Dictionary<(int Bin, int Legs, int Ht), (double Score, List<CuratedCandidate> Picks)>
        {
            [(0, 0, 0)] = (0.0, [])
        };

        foreach (var group in fixtureGroups)
        {
            var next = new Dictionary<(int Bin, int Legs, int Ht), (double Score, List<CuratedCandidate> Picks)>(dp);

            foreach (var (state, current) in dp)
            {
                if (state.Legs >= maxLegs)
                {
                    continue;
                }

                foreach (var option in group)
                {
                    var isHt = string.Equals(option.Prediction.PredictionCategory, "Over0.5HT", StringComparison.OrdinalIgnoreCase);
                    var nextHt = state.Ht + (isHt ? 1 : 0);
                    if (nextHt > maxOver05HtLegs)
                    {
                        continue;
                    }

                    var deltaBin = (int)Math.Round(Math.Log((double)option.Odds) / LogOddsStep);
                    var nextBin = state.Bin + deltaBin;
                    if (nextBin <= 0 || nextBin > maxBin)
                    {
                        continue;
                    }

                    var nextLegs = state.Legs + 1;
                    var legScore = ScoreSingleLeg(option, discouragedFixtureKeys);
                    var nextScore = current.Score + legScore;

                    var nextState = (nextBin, nextLegs, nextHt);
                    if (!next.TryGetValue(nextState, out var existing) || nextScore > existing.Score)
                    {
                        var nextPicks = new List<CuratedCandidate>(current.Picks.Count + 1);
                        nextPicks.AddRange(current.Picks);
                        nextPicks.Add(option);
                        next[nextState] = (nextScore, nextPicks);
                    }
                }
            }

            dp = next;
        }

        List<CuratedCandidate>? bestPicks = null;
        var bestFinalScore = double.NegativeInfinity;

        foreach (var (state, entry) in dp)
        {
            if (state.Legs < minLegs || state.Legs > maxLegs)
            {
                continue;
            }

            var actualOdds = (double)entry.Picks.Aggregate(1.0m, (acc, c) => acc * c.Odds);
            if (actualOdds < minOdds || actualOdds > maxOdds)
            {
                continue;
            }

            // Slight preference for tighter leg count (less vig/variance)
            var finalScore = entry.Score - (0.008 * state.Legs);
            if (finalScore > bestFinalScore)
            {
                bestFinalScore = finalScore;
                bestPicks = entry.Picks;
            }
        }

        return bestPicks ?? [];
    }

    private static double ScoreSingleLeg(CuratedCandidate c, HashSet<string>? discouragedFixtureKeys)
    {
        var score = Math.Log(Math.Clamp(c.EffectiveProbability, 0.05, 0.99));
        if (c.HasStatisticalSignal)
        {
            score += 0.015;
        }

        if (c.IsHotLeagueSlice)
        {
            score += 0.020;
        }

        if (discouragedFixtureKeys is not null && discouragedFixtureKeys.Contains(c.FixtureKey))
        {
            score -= 0.035;
        }

        return score;
    }

    private async Task<BookingOutcome> BookWithAliasRetryAsync(
        IReadOnlyList<CuratedCandidate> legs,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            var initialSelections = legs.Select(leg => ToBookingSelection(leg, null)).ToList();
            var result = await _bookingService.BookGamesAsync(initialSelections);

            if (result.UnresolvedSelections.Count > 0)
            {
                var overrides = new Dictionary<int, string>();
                foreach (var unresolved in result.UnresolvedSelections)
                {
                    if (unresolved.PredictionId.HasValue &&
                        !string.IsNullOrWhiteSpace(unresolved.ClosestEventId) &&
                        HasSafeAliasTokenOverlap(
                            unresolved.HomeTeam,
                            unresolved.AwayTeam,
                            unresolved.ClosestHomeTeam,
                            unresolved.ClosestAwayTeam))
                    {
                        overrides[unresolved.PredictionId.Value] = unresolved.ClosestEventId;
                    }
                }

                if (overrides.Count > 0)
                {
                    var retrySelections = legs
                        .Select(leg => ToBookingSelection(
                            leg,
                            overrides.TryGetValue(leg.Prediction.Id, out var eid) ? eid : null))
                        .ToList();
                    var retryResult = await _bookingService.BookGamesAsync(retrySelections);
                    if (retryResult.BookedCount >= result.BookedCount)
                    {
                        result = retryResult;
                    }
                }
            }

            if (result.Success && !string.IsNullOrWhiteSpace(result.BookingCode))
            {
                return new BookingOutcome(result.BookingCode, result.BookingUrl, result.BookedCount);
            }

            return new BookingOutcome(null, null, result.BookedCount);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SportyBet booking failed during Twitter Studio curation.");
            return new BookingOutcome(null, null, 0);
        }
    }

    internal static bool HasSafeAliasTokenOverlap(
        string? homeTeam,
        string? awayTeam,
        string? closestHomeTeam,
        string? closestAwayTeam)
    {
        var ch = (closestHomeTeam ?? string.Empty).ToLowerInvariant();
        var ca = (closestAwayTeam ?? string.Empty).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(ch) || string.IsNullOrWhiteSpace(ca))
        {
            return false;
        }

        var homeMatched = ExtractTokens(homeTeam).Any(t => ch.Contains(t, StringComparison.OrdinalIgnoreCase));
        var awayMatched = ExtractTokens(awayTeam).Any(t => ca.Contains(t, StringComparison.OrdinalIgnoreCase));
        return homeMatched && awayMatched;
    }

    private static IEnumerable<string> ExtractTokens(string? teamName)
    {
        if (string.IsNullOrWhiteSpace(teamName))
        {
            return [];
        }

        return teamName
            .Replace("-", " ", StringComparison.Ordinal)
            .Replace(".", " ", StringComparison.Ordinal)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length >= 3 && !t.Equals("fc", StringComparison.OrdinalIgnoreCase) && !t.Equals("sc", StringComparison.OrdinalIgnoreCase));
    }

    private static BookingSelection ToBookingSelection(CuratedCandidate leg, string? confirmedEventId) => new()
    {
        HomeTeam = leg.Prediction.HomeTeam,
        AwayTeam = leg.Prediction.AwayTeam,
        League = leg.Prediction.League,
        Market = leg.Prediction.PredictionCategory,
        Prediction = leg.Prediction.PredictedOutcome ?? string.Empty,
        PredictionId = leg.Prediction.Id,
        MatchDateTimeUtc = leg.Prediction.MatchDateTime,
        ConfirmedSportyBetEventId = confirmedEventId
    };

    private static (double? BookmakerProb, double? StatisticalProb) ExtractSignals(
        string? featureContributionsJson,
        string category,
        string? outcome)
    {
        if (string.IsNullOrWhiteSpace(featureContributionsJson))
        {
            return (null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(featureContributionsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            var bk = ExtractSectionProbability(root, "bookmaker", category, outcome);
            var stat = ExtractSectionProbability(root, "statistical", category, outcome);
            return (bk, stat);
        }
        catch
        {
            return (null, null);
        }
    }

    private static double? ExtractSectionProbability(
        JsonElement root,
        string sectionName,
        string category,
        string? outcome)
    {
        if (!TryGetPropertyCaseInsensitive(root, sectionName, out var section) ||
            section.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var normOutcome = (outcome ?? string.Empty).Trim().ToLowerInvariant();
        var isNoBtts = string.Equals(category, "BothTeamsScore", StringComparison.OrdinalIgnoreCase) &&
                       (normOutcome is "no btts" or "btts no" or "no");

        string? key = category switch
        {
            "DoubleChance" => normOutcome switch
            {
                "1x" => "doubleChance1X",
                "x2" => "doubleChanceX2",
                "12" => "doubleChance12",
                _ => null
            },
            "StraightWin" => normOutcome.Contains("home", StringComparison.Ordinal) ? "homeWin"
                : normOutcome.Contains("away", StringComparison.Ordinal) ? "awayWin"
                : null,
            "BothTeamsScore" => "btts",
            "Over2.5Goals" => "over25",
            "Under2.5Goals" => "under25",
            "Over1.5Goals" => "over15",
            "Over0.5HT" => "over05Ht",
            "Draw" => "draw",
            _ => null
        };

        double? value = null;
        if (!string.IsNullOrWhiteSpace(key) &&
            TryGetPropertyCaseInsensitive(section, key, out var prop) &&
            prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetDouble(out var parsed))
        {
            value = parsed;
        }
        else if (string.Equals(category, "Under2.5Goals", StringComparison.OrdinalIgnoreCase) &&
                 TryGetPropertyCaseInsensitive(section, "over25", out var overProp) &&
                 overProp.ValueKind == JsonValueKind.Number &&
                 overProp.TryGetDouble(out var overVal))
        {
            value = 1.0 - overVal;
        }

        if (!value.HasValue || value.Value <= 0.0001 || value.Value >= 0.9999)
        {
            return null;
        }

        return isNoBtts ? 1.0 - value.Value : value.Value;
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static TwitterLedgerSummaryDto BuildLedgerSummary(IReadOnlyList<TwitterPromoTicketRecord> windowTickets)
    {
        var nonSkipped = windowTickets.Where(t => !string.Equals(t.Status, "Skipped", StringComparison.OrdinalIgnoreCase)).ToList();
        var settled = nonSkipped.Where(t => t.Status is "Won" or "Lost" or "Void").ToList();
        var decided = settled.Where(t => t.Status is "Won" or "Lost").ToList();
        var won = decided.Count(t => t.Status == "Won");
        var lost = decided.Count(t => t.Status == "Lost");
        var voidCount = settled.Count(t => t.Status == "Void");
        var pending = nonSkipped.Count(t => t.Status == "Pending");

        var postedDecided = decided.Where(t => t.IsPostedToTwitter).ToList();
        var postedWon = postedDecided.Count(t => t.Status == "Won");

        var netUnits = settled.Sum(t => t.RealizedUnitsPnl ?? 0m);
        var roi = decided.Count > 0 ? Math.Round((netUnits / decided.Count) * 100m, 1) : 0m;

        var streak = 0;
        foreach (var ticket in decided.OrderByDescending(t => t.SettledAtUtc ?? t.CreatedAtUtc))
        {
            if (ticket.Status == "Won")
            {
                streak++;
            }
            else
            {
                break;
            }
        }

        var slotBreakdown = TwitterPromoSlotKinds.Ordered.Select(slot =>
        {
            var slotSettled = settled.Where(t => string.Equals(t.SlotKind, slot, StringComparison.OrdinalIgnoreCase)).ToList();
            var slotDecided = slotSettled.Where(t => t.Status is "Won" or "Lost").ToList();
            var slotWon = slotDecided.Count(t => t.Status == "Won");
            var slotLost = slotDecided.Count(t => t.Status == "Lost");
            var slotVoid = slotSettled.Count(t => t.Status == "Void");
            var slotNet = slotSettled.Sum(t => t.RealizedUnitsPnl ?? 0m);
            return new TwitterSlotLedgerStatDto
            {
                SlotKind = slot,
                DisplayName = TwitterPromoSlotKinds.ToDisplayName(slot),
                SettledCount = slotDecided.Count,
                WonCount = slotWon,
                LostCount = slotLost,
                VoidCount = slotVoid,
                WinRatePercent = slotDecided.Count > 0 ? Math.Round(slotWon * 100m / slotDecided.Count, 1) : 0m,
                NetUnitsPnl = Math.Round(slotNet, 2),
                RoiPercent = slotDecided.Count > 0 ? Math.Round((slotNet / slotDecided.Count) * 100m, 1) : 0m
            };
        }).ToList();

        return new TwitterLedgerSummaryDto
        {
            WindowDays = LedgerWindowDays,
            TotalSettled = decided.Count,
            WonCount = won,
            LostCount = lost,
            VoidCount = voidCount,
            PendingCount = pending,
            PostedSettledCount = postedDecided.Count,
            PostedWonCount = postedWon,
            WinRatePercent = decided.Count > 0 ? Math.Round(won * 100m / decided.Count, 1) : 0m,
            PostedWinRatePercent = postedDecided.Count > 0 ? Math.Round(postedWon * 100m / postedDecided.Count, 1) : 0m,
            NetUnitsPnl = Math.Round(netUnits, 2),
            RoiPercent = roi,
            CurrentWinStreak = streak,
            SlotBreakdown = slotBreakdown
        };
    }

    private static bool IsTicketLocked(TwitterPromoTicketRecord ticket, bool forceUnlock)
    {
        if (forceUnlock)
        {
            return false;
        }

        return ticket.IsPostedToTwitter || ticket.Status is "Won" or "Lost" or "Void";
    }

    private static List<TwitterPromoTicketRecord> OrderTicketsBySlot(List<TwitterPromoTicketRecord> tickets)
    {
        var orderMap = TwitterPromoSlotKinds.Ordered
            .Select((slot, idx) => (slot, idx))
            .ToDictionary(x => x.slot, x => x.idx, StringComparer.OrdinalIgnoreCase);

        return tickets
            .OrderBy(t => orderMap.TryGetValue(t.SlotKind, out var idx) ? idx : 99)
            .ToList();
    }

    private static TwitterDiagnosticsReceipt CloneFunnelForTicket(
        TwitterDiagnosticsReceipt baseFunnel,
        IReadOnlyList<CuratedCandidate> legs) => new()
        {
            TotalUpcomingPublished = baseFunnel.TotalUpcomingPublished,
            ExcludedKickoffSoon = baseFunnel.ExcludedKickoffSoon,
            ExcludedRiskBlocked = baseFunnel.ExcludedRiskBlocked,
            ExcludedColdPocket = baseFunnel.ExcludedColdPocket,
            ExcludedBookmakerDivergence = baseFunnel.ExcludedBookmakerDivergence,
            ExcludedNegativeSteam = baseFunnel.ExcludedNegativeSteam,
            ExcludedUnpriced = baseFunnel.ExcludedUnpriced,
            CleanCandidatesAvailable = baseFunnel.CleanCandidatesAvailable,
            StatBackedLegCount = legs.Count(l => l.HasStatisticalSignal),
            HotSliceLegCount = legs.Count(l => l.IsHotLeagueSlice),
            MaxBookmakerGapPercent = legs.Count > 0
                ? Math.Round((decimal)(legs.Max(l => l.BookmakerGap) * 100.0), 1)
                : 0m,
            AverageCalibratedPercent = legs.Count > 0
                ? Math.Round((decimal)(legs.Average(l => l.CalibratedProbability) * 100.0), 1)
                : 0m
        };

    private static TwitterDiagnosticsReceipt? TryParseReceipt(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<TwitterDiagnosticsReceipt>(json, ReceiptJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static (string Category, string League)? ParseMarketLeagueSliceKey(string? sliceKey)
    {
        if (string.IsNullOrWhiteSpace(sliceKey))
        {
            return null;
        }

        var parts = sliceKey.Split('|', 2);
        if (parts.Length != 2)
        {
            return null;
        }

        if (!Enum.TryParse<PredictionMarket>(parts[0].Trim(), ignoreCase: true, out var market))
        {
            return null;
        }

        var league = parts[1].Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(league))
        {
            return null;
        }

        return (market.ToCategory(), league);
    }

    private static string BuildSiblingKey(string? fixtureKey, string? category, string? outcome) =>
        $"{(fixtureKey ?? string.Empty).Trim()}|{(category ?? string.Empty).Trim()}|{(outcome ?? string.Empty).Trim()}";

    private static bool RecomputeTicketSettlement(TwitterPromoTicketRecord ticket, DateTime nowUtc)
    {
        if (ticket.Legs.Count == 0)
        {
            ticket.Status = "Skipped";
            ticket.RealizedUnitsPnl = 0m;
            ticket.SettledAtUtc = nowUtc;
            return true;
        }

        if (ticket.Legs.Any(l => l.Status == "Lost"))
        {
            var fullOdds = ticket.Legs
                .Where(l => l.Status != "Void" && l.DecimalOdds > 1.0m)
                .Aggregate(1.0m, (acc, l) => acc * l.DecimalOdds);
            if (fullOdds > 1.0m)
            {
                ticket.CombinedOdds = Math.Round(fullOdds, 2);
                ticket.Title = $"{TwitterPromoSlotKinds.ToDisplayName(ticket.SlotKind)} · {ticket.CombinedOdds.ToString("0.00", CultureInfo.InvariantCulture)}x";
            }

            ticket.Status = "Lost";
            ticket.RealizedUnitsPnl = -1.00m;
            ticket.SettledAtUtc = nowUtc;
            return true;
        }

        if (ticket.Legs.All(l => l.Status == "Void"))
        {
            ticket.CombinedOdds = 1.00m;
            ticket.Title = $"{TwitterPromoSlotKinds.ToDisplayName(ticket.SlotKind)} · 1.00x (Void)";
            ticket.Status = "Void";
            ticket.RealizedUnitsPnl = 0.00m;
            ticket.SettledAtUtc = nowUtc;
            return true;
        }

        if (ticket.Legs.All(l => l.Status is "Won" or "Void"))
        {
            var hasVoidLeg = ticket.Legs.Any(l => l.Status == "Void");
            var effectiveOdds = ticket.Legs
                .Where(l => l.Status == "Won" && l.DecimalOdds > 1.0m)
                .Aggregate(1.0m, (acc, l) => acc * l.DecimalOdds);

            if (effectiveOdds <= 1.0m)
            {
                effectiveOdds = ticket.CombinedOdds;
            }
            else if (hasVoidLeg)
            {
                ticket.CombinedOdds = Math.Round(effectiveOdds, 2);
                ticket.Title = $"{TwitterPromoSlotKinds.ToDisplayName(ticket.SlotKind)} · {ticket.CombinedOdds.ToString("0.00", CultureInfo.InvariantCulture)}x";
            }

            ticket.Status = "Won";
            ticket.RealizedUnitsPnl = Math.Round(Math.Max(0m, effectiveOdds - 1.0m), 2);
            ticket.SettledAtUtc = nowUtc;
            return true;
        }

        // Still pending (e.g. if a leg was manually reset to Pending)
        var pendingOdds = ticket.Legs
            .Where(l => l.Status != "Void" && l.DecimalOdds > 1.0m)
            .Aggregate(1.0m, (acc, l) => acc * l.DecimalOdds);
        if (pendingOdds > 1.0m)
        {
            ticket.CombinedOdds = Math.Round(pendingOdds, 2);
            ticket.Title = $"{TwitterPromoSlotKinds.ToDisplayName(ticket.SlotKind)} · {ticket.CombinedOdds.ToString("0.00", CultureInfo.InvariantCulture)}x";
        }

        ticket.Status = "Pending";
        ticket.RealizedUnitsPnl = null;
        ticket.SettledAtUtc = null;
        return false;
    }

    private static string? NormalizeManualLegStatus(string? status)
    {
        var trimmed = (status ?? string.Empty).Trim();
        if (string.Equals(trimmed, "Won", StringComparison.OrdinalIgnoreCase)) return "Won";
        if (string.Equals(trimmed, "Lost", StringComparison.OrdinalIgnoreCase)) return "Lost";
        if (string.Equals(trimmed, "Void", StringComparison.OrdinalIgnoreCase)) return "Void";
        if (string.Equals(trimmed, "Pending", StringComparison.OrdinalIgnoreCase)) return "Pending";
        return null;
    }

    private static bool IsVoidOrPostponed(Prediction prediction)
    {
        var score = (prediction.ActualScore ?? string.Empty).Trim().ToLowerInvariant();
        return score is "postp." or "postp" or "postponed" or "pst"
            or "canc." or "canc" or "cancelled" or "canceled"
            or "susp." or "susp" or "suspended"
            or "int." or "int" or "interrupted"
            or "abandoned" or "abd" or "abd."
            or "void" or "awd";
    }

    private static string FormatSettledScore(Prediction prediction)
    {
        var ft = (prediction.ActualScore ?? string.Empty).Trim();
        if (string.Equals(prediction.PredictionCategory, "Over0.5HT", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(prediction.HalfTimeScore))
        {
            return string.IsNullOrWhiteSpace(ft)
                ? $"HT {prediction.HalfTimeScore.Trim()}"
                : $"HT {prediction.HalfTimeScore.Trim()} (FT {ft})";
        }

        return Bound(ft, 32);
    }

    private static string ResolveKickoffLabel(Prediction prediction)
    {
        if (prediction.MatchLocalTime.HasValue)
        {
            return prediction.MatchLocalTime.Value.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        return Bound((prediction.Time ?? string.Empty).Trim(), 16);
    }

    private string ResolveBrandUrl() =>
        TwitterTweetFormatter.NormalizeBrandUrl(_configuration?["TwitterStudio:BrandUrl"] ?? "matchpredictor.dev");

    private string ResolveConfiguredHandle() =>
        TwitterTweetFormatter.NormalizeHandle(_configuration?["TwitterStudio:Handle"]);

    private static string Bound(string? value, int maxLength)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    internal sealed class CuratedCandidate
    {
        public Prediction Prediction { get; init; } = null!;
        public string FixtureKey { get; init; } = string.Empty;
        public decimal Odds { get; init; }
        public double CalibratedProbability { get; init; }
        public double? BookmakerProbability { get; init; }
        public double EffectiveProbability { get; init; }
        public double BookmakerGap { get; init; }
        public bool HasStatisticalSignal { get; init; }
        public bool IsHotLeagueSlice { get; init; }
        public double HotSliceRoiPercent { get; init; }
    }

    private sealed record BookingOutcome(string? BookingCode, string? BookingUrl, int BookedCount);
}
