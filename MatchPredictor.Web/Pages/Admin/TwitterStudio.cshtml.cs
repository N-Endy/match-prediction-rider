using System.Globalization;
using System.Text.Json;
using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Utils;
using MatchPredictor.Web.Filters;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatchPredictor.Web.Pages.Admin;

[PrivateSelectionsAuth]
public class TwitterStudioModel : PageModel
{
    private static readonly JsonSerializerOptions ReceiptJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions CardPayloadJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ITwitterSlipCurationService _curationService;
    private readonly ILogger<TwitterStudioModel> _logger;

    public TwitterStudioModel(
        ITwitterSlipCurationService curationService,
        ILogger<TwitterStudioModel> logger)
    {
        _curationService = curationService;
        _logger = logger;
    }

    public TwitterStudioViewDto Studio { get; private set; } = new();
    public DateOnly SelectedDate { get; private set; }

    [TempData]
    public string? StatusAlertMessage { get; set; }

    [TempData]
    public bool StatusAlertSuccess { get; set; }

    public async Task OnGetAsync(string? date = null, CancellationToken ct = default)
    {
        SelectedDate = ResolveDate(date);
        Studio = await _curationService.GetStudioViewAsync(SelectedDate, ct);
    }

    public async Task<IActionResult> OnPostGenerateAsync(string? date = null, CancellationToken ct = default)
    {
        var targetDate = ResolveDate(date);
        try
        {
            var view = await _curationService.GenerateOrRefreshSlateAsync(targetDate, onlySlotKind: null, forceUnlock: false, ct);
            var activeCount = view.TodayTickets.Count(t => t.Status != "Skipped");
            var bookedCount = view.TodayTickets.Count(t => !string.IsNullOrWhiteSpace(t.BookingCode));
            StatusAlertMessage = $"Diagnostics slate generated for {targetDate:dd MMM yyyy}: {activeCount}/3 active ticket(s), {bookedCount} SportyBet code(s) booked.";
            StatusAlertSuccess = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Twitter Studio slate generation failed for {SlateDate}.", targetDate);
            StatusAlertMessage = $"Generation failed: {ex.Message}";
            StatusAlertSuccess = false;
        }

        return RedirectToPage("/Admin/TwitterStudio", new { date = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
    }

    public async Task<IActionResult> OnPostRegenerateSlotAsync(
        string slotKind,
        string? date = null,
        bool forceUnlock = false,
        CancellationToken ct = default)
    {
        var targetDate = ResolveDate(date);
        try
        {
            await _curationService.GenerateOrRefreshSlateAsync(targetDate, onlySlotKind: slotKind, forceUnlock: forceUnlock, ct);
            StatusAlertMessage = $"{TwitterPromoSlotKinds.ToDisplayName(slotKind)} regenerated and re-booked.";
            StatusAlertSuccess = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Twitter Studio slot regeneration failed for {SlotKind} on {SlateDate}.", slotKind, targetDate);
            StatusAlertMessage = $"Slot refresh failed: {ex.Message}";
            StatusAlertSuccess = false;
        }

        return RedirectToPage("/Admin/TwitterStudio", new { date = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
    }

    public async Task<IActionResult> OnPostTogglePostedAsync(int ticketId, string? date = null, CancellationToken ct = default)
    {
        var targetDate = ResolveDate(date);
        var updated = await _curationService.TogglePostedAsync(ticketId, ct);
        if (updated is null)
        {
            StatusAlertMessage = "Ticket could not be updated.";
            StatusAlertSuccess = false;
        }
        else
        {
            StatusAlertMessage = updated.IsPostedToTwitter
                ? $"{updated.Title} marked as Posted to Twitter and locked against overwrite."
                : $"{updated.Title} unmarked and unlocked for regeneration.";
            StatusAlertSuccess = true;
        }

        return RedirectToPage("/Admin/TwitterStudio", new { date = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
    }

    public async Task<IActionResult> OnPostSettleAsync(string? date = null, CancellationToken ct = default)
    {
        var targetDate = ResolveDate(date);
        try
        {
            var settled = await _curationService.SettlePendingTicketsAsync(ct);
            StatusAlertMessage = settled > 0
                ? $"Settled {settled} Twitter promo ticket(s) against latest final/HT scores."
                : "Checked all pending Twitter tickets — no newly completed slips to settle yet.";
            StatusAlertSuccess = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "On-demand Twitter promo settlement failed.");
            StatusAlertMessage = $"Settlement failed: {ex.Message}";
            StatusAlertSuccess = false;
        }

        return RedirectToPage("/Admin/TwitterStudio", new { date = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
    }

    public async Task<IActionResult> OnPostSettleLegAsync(
        int legId,
        string legStatus,
        string? settledScore = null,
        string? date = null,
        CancellationToken ct = default)
    {
        var targetDate = ResolveDate(date);
        try
        {
            var updated = await _curationService.SettleLegManuallyAsync(legId, legStatus, settledScore, ct);
            if (updated is null)
            {
                StatusAlertMessage = "Could not update leg settlement status.";
                StatusAlertSuccess = false;
            }
            else
            {
                StatusAlertMessage = $"Updated leg to {legStatus}. Ticket is now {updated.Status} ({updated.CombinedOdds.ToString("0.00", CultureInfo.InvariantCulture)}x).";
                StatusAlertSuccess = true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Manual leg settlement failed for leg {LegId}.", legId);
            StatusAlertMessage = $"Manual settlement failed: {ex.Message}";
            StatusAlertSuccess = false;
        }

        return RedirectToPage("/Admin/TwitterStudio", new { date = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
    }

    public static TwitterDiagnosticsReceipt ParseReceipt(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new TwitterDiagnosticsReceipt();
        }

        try
        {
            return JsonSerializer.Deserialize<TwitterDiagnosticsReceipt>(json, ReceiptJsonOptions)
                ?? new TwitterDiagnosticsReceipt();
        }
        catch
        {
            return new TwitterDiagnosticsReceipt();
        }
    }

    public string BuildWonRecapTweet(TwitterPromoTicketRecord ticket) =>
        TwitterTweetFormatter.BuildSettledWinTweet(
            ticket,
            Studio.Ledger30d,
            Studio.DefaultBrandUrl,
            Studio.ConfiguredHandle);

    public string SerializeCardPayload(TwitterPromoTicketRecord ticket)
    {
        var receipt = ParseReceipt(ticket.DiagnosticsReceiptJson);
        var payload = new
        {
            id = ticket.Id,
            slotKind = ticket.SlotKind,
            slotName = TwitterPromoSlotKinds.ToDisplayName(ticket.SlotKind),
            targetBand = TwitterPromoSlotKinds.ToTargetOddsBand(ticket.SlotKind),
            slateDate = ticket.SlateDate.ToString("dd MMM yyyy", CultureInfo.InvariantCulture),
            slateIso = ticket.SlateDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            status = ticket.Status,
            combinedOdds = ticket.CombinedOdds,
            estimatedHitPct = Math.Round(ticket.EstimatedHitProbability * 100m, 1),
            bookingCode = ticket.BookingCode ?? string.Empty,
            brandUrl = Studio.DefaultBrandUrl,
            realizedUnitsPnl = ticket.RealizedUnitsPnl ?? 0m,
            receiptSummary = receipt.SummaryLine,
            statBackedLegs = receipt.StatBackedLegCount,
            hotSliceLegs = receipt.HotSliceLegCount,
            maxBookmakerGapPct = receipt.MaxBookmakerGapPercent,
            ledgerRecord = Studio.Ledger30d.TotalSettled > 0
                ? $"{Studio.Ledger30d.WonCount}/{Studio.Ledger30d.TotalSettled} WON ({Studio.Ledger30d.WinRatePercent:0.0}%)"
                : "VERIFIED LIVE MODEL",
            legs = ticket.Legs
                .OrderBy(l => l.KickoffUtc ?? DateTime.MaxValue)
                .Select(l => new
                {
                    home = l.HomeTeam,
                    away = l.AwayTeam,
                    league = l.League,
                    kickoff = l.KickoffLocalLabel,
                    pick = TwitterTweetFormatter.FormatShortPick(l.MarketCategory, l.PredictedOutcome),
                    odds = l.DecimalOdds,
                    calPct = Math.Round(l.CalibratedProbability * 100m, 1),
                    hasStat = l.HasStatisticalSignal,
                    isHot = l.IsHotLeagueSlice,
                    status = l.Status,
                    score = l.SettledScore ?? string.Empty
                })
                .ToList()
        };

        return JsonSerializer.Serialize(payload, CardPayloadJsonOptions);
    }

    private static DateOnly ResolveDate(string? rawDate)
    {
        if (!string.IsNullOrWhiteSpace(rawDate) &&
            DateOnly.TryParseExact(rawDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        return DateTimeProvider.GetLocalDate();
    }
}
