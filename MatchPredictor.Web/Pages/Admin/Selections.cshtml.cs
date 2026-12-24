using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Utils;
using MatchPredictor.Web.Filters;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Web.Pages.Admin;

[PrivateSelectionsAuth]
public class SelectionsModel : PageModel
{
    private readonly IBetslipQueries _betslipQueries;
    private readonly IBetslipGenerationService _betslipGenerationService;
    private readonly BetslipSettings _settings;
    private readonly ILogger<SelectionsModel> _logger;
    private readonly IMemoryCache? _memoryCache;
    private readonly ISportyBetBookingService? _bookingService;

    public SelectionsModel(
        IBetslipQueries betslipQueries,
        IBetslipGenerationService betslipGenerationService,
        IOptions<BetslipSettings> betslipOptions,
        ILogger<SelectionsModel> logger,
        IMemoryCache? memoryCache = null,
        ISportyBetBookingService? bookingService = null)
    {
        _betslipQueries = betslipQueries;
        _betslipGenerationService = betslipGenerationService;
        _settings = betslipOptions.Value;
        _logger = logger;
        _memoryCache = memoryCache;
        _bookingService = bookingService;
    }

    public BetslipSet? CurrentSet { get; private set; }
    public IReadOnlyList<Betslip> SynergySlips { get; private set; } = [];
    public SynergySlipSettings SynergySettings => _settings.Synergy ?? new SynergySlipSettings();
    public string GeneratedLocalLabel { get; private set; } = string.Empty;
    public decimal ReferenceStakeNaira { get; private set; } = 100m;
    public IReadOnlyList<string> AvailableTodayRuns { get; private set; } = [];
    public IReadOnlyList<DateOnly> AvailableDates { get; private set; } = [];
    public DateOnly? SelectedDate { get; private set; }
    public string SelectedRun { get; private set; } = string.Empty;
    public bool IsShowingFallbackPreviousDay { get; private set; }

    public IReadOnlyDictionary<int, BetslipSelectionHitStatus> HitStatusBySelectionId { get; private set; } =
        new Dictionary<int, BetslipSelectionHitStatus>();
    public IReadOnlyDictionary<int, string?> ScoreBySelectionId { get; private set; } =
        new Dictionary<int, string?>();
    public IReadOnlyDictionary<int, BetslipHitStatus> SlipHitStatusBySlipId { get; private set; } =
        new Dictionary<int, BetslipHitStatus>();
    public IReadOnlyDictionary<int, SynergyStrategyPerformanceDto> StrategyPerformanceBySlipNumber { get; private set; } =
        new Dictionary<int, SynergyStrategyPerformanceDto>();

    [TempData]
    public string? StatusAlertMessage { get; set; }

    [TempData]
    public bool StatusAlertSuccess { get; set; }

    public async Task OnGetAsync(string? run = null, DateOnly? date = null, CancellationToken ct = default)
    {
        ApplyStake();
        await LoadDataAsync(run, date, ct);
    }

    public async Task<IActionResult> OnPostRefreshAsync(CancellationToken ct = default)
    {
        try
        {
            _logger.LogInformation("Admin requested fast private-only regeneration of synergy betslips.");
            await _betslipGenerationService.GeneratePrivateSynergySlipsOnlyAsync(ct);
            if (_memoryCache is not null)
            {
                CachedBetslipQueries.InvalidateToday(_memoryCache);
            }
            StatusAlertMessage = "Private synergy slips refreshed and booked without altering public slips!";
            StatusAlertSuccess = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh private synergy betslips on demand.");
            StatusAlertMessage = $"Refresh failed: {ex.Message}";
            StatusAlertSuccess = false;
        }

        return RedirectToPage("/Admin/Selections");
    }

    public async Task<IActionResult> OnPostRebookSlipAsync(int slipId, DateOnly? date = null, CancellationToken ct = default)
    {
        try
        {
            var rebooked = await _betslipGenerationService.RebookPrivateSlipAsync(slipId, ct);
            if (_memoryCache is not null)
            {
                CachedBetslipQueries.InvalidateToday(_memoryCache);
            }

            if (rebooked is not null && !string.IsNullOrWhiteSpace(rebooked.BookingCode))
            {
                StatusAlertMessage = $"Re-booked '{rebooked.Title}' — Code: {rebooked.BookingCode}";
                StatusAlertSuccess = true;
            }
            else
            {
                StatusAlertMessage = rebooked is null
                    ? "Could not find that private slip to re-book."
                    : $"Re-booking '{rebooked.Title}' did not return a SportyBet code yet ({rebooked.StatusMessage}).";
                StatusAlertSuccess = false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to re-book private slip {SlipId}.", slipId);
            StatusAlertMessage = $"Re-book failed: {ex.Message}";
            StatusAlertSuccess = false;
        }

        return date.HasValue
            ? RedirectToPage("/Admin/Selections", new { date = date.Value.ToString("yyyy-MM-dd") })
            : RedirectToPage("/Admin/Selections");
    }

    public async Task<IActionResult> OnPostBookCustomSelectionsAsync(
        [FromBody] CustomSynergyBookRequest? request,
        CancellationToken ct = default)
    {
        if (_bookingService is null)
        {
            return new JsonResult(new BookingResult { Success = false, Message = "SportyBet booking service is unavailable." })
            {
                StatusCode = StatusCodes.Status503ServiceUnavailable
            };
        }

        if (request?.Selections is null || request.Selections.Count == 0)
        {
            return new JsonResult(new BookingResult { Success = false, Message = "Select at least one fixture to book." })
            {
                StatusCode = StatusCodes.Status400BadRequest
            };
        }

        if (request.Selections.Count > 50)
        {
            return new JsonResult(new BookingResult { Success = false, Message = "A maximum of 50 selections is allowed." })
            {
                StatusCode = StatusCodes.Status400BadRequest
            };
        }

        try
        {
            var result = await _bookingService.BookGamesAsync(request.Selections);
            return new JsonResult(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Custom synergy booking failed.");
            return new JsonResult(new BookingResult { Success = false, Message = "SportyBet booking failed. Please try again." })
            {
                StatusCode = StatusCodes.Status500InternalServerError
            };
        }
    }

    public IActionResult OnPostLogout()
    {
        PrivateSelectionsAuthAttribute.ClearAuthCookie(HttpContext);
        return Redirect("/");
    }

    private void ApplyStake()
    {
        ReferenceStakeNaira = _settings.ReferenceStakeNaira > 0 ? _settings.ReferenceStakeNaira : 100m;
        ViewData["ReferenceStakeNaira"] = ReferenceStakeNaira;
    }

    private async Task LoadDataAsync(string? requestedRun, DateOnly? requestedDate, CancellationToken ct)
    {
        var today = DateTimeProvider.GetLocalDate();
        AvailableDates = await _betslipQueries.GetPrivateSynergyDatesAsync(60, ct);

        IReadOnlyDictionary<int, Prediction> predictionsById = new Dictionary<int, Prediction>();
        IReadOnlyList<Prediction> fallbackPredictions = [];

        if (requestedDate.HasValue && requestedDate.Value != today)
        {
            SelectedDate = requestedDate.Value;
            var historical = await _betslipQueries.GetPrivateSynergyForDateAsync(requestedDate.Value, ct);
            predictionsById = historical.PredictionsById;
            fallbackPredictions = historical.FallbackPredictions;
            AvailableTodayRuns = historical.Sets
                .Select(s => s.RunLabel.ToLowerInvariant())
                .Distinct()
                .ToList();

            CurrentSet = SelectRunSet(historical.Sets, requestedRun);
        }
        else
        {
            var todaySets = await _betslipQueries.GetTodaySetsAsync(ct);
            AvailableTodayRuns = todaySets
                .Select(s => s.RunLabel.ToLowerInvariant())
                .Distinct()
                .ToList();

            if (todaySets.Count > 0)
            {
                CurrentSet = SelectRunSet(todaySets, requestedRun);
                SelectedDate = CurrentSet?.SlipLocalDate ?? today;
            }
            else
            {
                CurrentSet = await _betslipQueries.GetCurrentSetAsync(ct);
                SelectedDate = CurrentSet?.SlipLocalDate ?? today;
                IsShowingFallbackPreviousDay = CurrentSet is not null && CurrentSet.SlipLocalDate < today;
            }
        }

        // Load 30-day realized performance scoreboard across the 6 synergy strategies
        var recentSynergy = await _betslipQueries.GetRecentPrivateSynergyAsync(30, ct);
        StrategyPerformanceBySlipNumber = ComputeSynergyPerformance(recentSynergy, DateTime.UtcNow);

        if (CurrentSet is null)
        {
            SynergySlips = [];
            return;
        }

        SelectedRun = CurrentSet.RunLabel.ToLowerInvariant();
        var local = DateTimeProvider.ConvertUtcToLocal(CurrentSet.GeneratedAtUtc);
        GeneratedLocalLabel = $"{local:ddd d MMM yyyy, HH:mm} WAT";

        SynergySlips = CurrentSet.Slips
            .Where(s => s.IsPrivate && BetslipKinds.IsSynergySlip(s))
            .OrderBy(s => s.SlipNumber)
            .ToList();

        if (SynergySlips.Count > 0)
        {
            if (predictionsById.Count == 0 && fallbackPredictions.Count == 0)
            {
                (predictionsById, fallbackPredictions) = await _betslipQueries.GetPredictionsForSlipsAsync(
                    CurrentSet.SlipLocalDate, SynergySlips, ct);
            }

            var utcNow = DateTime.UtcNow;
            var hitMap = new Dictionary<int, BetslipSelectionHitStatus>();
            var scoreMap = new Dictionary<int, string?>();
            var slipHitMap = new Dictionary<int, BetslipHitStatus>();

            foreach (var slip in SynergySlips)
            {
                var legStatuses = new List<BetslipSelectionHitStatus>(slip.Selections.Count);
                foreach (var sel in slip.Selections)
                {
                    var resolved = BetslipSelectionHitMapper.Resolve(sel, CurrentSet.SlipLocalDate, predictionsById, fallbackPredictions);
                    var hit = BetslipSelectionHitMapper.Map(resolved, utcNow);
                    hitMap[sel.Id] = hit;
                    scoreMap[sel.Id] = BetslipsModel.FormatSelectionScore(sel, resolved);
                    legStatuses.Add(hit);
                }

                slipHitMap[slip.Id] = BetslipSelectionHitMapper.MapSlip(legStatuses);
            }

            HitStatusBySelectionId = hitMap;
            ScoreBySelectionId = scoreMap;
            SlipHitStatusBySlipId = slipHitMap;
        }
    }

    private static BetslipSet? SelectRunSet(IReadOnlyList<BetslipSet> sets, string? requestedRun)
    {
        if (sets.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(requestedRun))
        {
            return sets.LastOrDefault(s => string.Equals(s.RunLabel, requestedRun, StringComparison.OrdinalIgnoreCase))
                   ?? sets.LastOrDefault(s => s.IsCurrent)
                   ?? sets.Last();
        }

        return sets.LastOrDefault(s => s.IsCurrent) ?? sets.Last();
    }

    private static IReadOnlyDictionary<int, SynergyStrategyPerformanceDto> ComputeSynergyPerformance(
        IReadOnlyList<PrivateSynergyRecordsForDate> recentDays,
        DateTime utcNow)
    {
        var totals = new Dictionary<int, (int SettledLegs, int WonLegs, int SettledSlips, int WonSlips)>();

        foreach (var day in recentDays)
        {
            // Count only the latest set per day so multiple refreshes don't double-count the same day's picks
            var latestSet = day.Sets.LastOrDefault(s => s.IsCurrent) ?? day.Sets.LastOrDefault();
            if (latestSet is null) continue;

            foreach (var slip in latestSet.Slips.Where(s => s.IsPrivate && BetslipKinds.IsSynergySlip(s) && s.Selections.Count > 0))
            {
                totals.TryGetValue(slip.SlipNumber, out var acc);
                var legStatuses = new List<BetslipSelectionHitStatus>(slip.Selections.Count);

                foreach (var sel in slip.Selections)
                {
                    var status = BetslipSelectionHitMapper.MapSelection(
                        sel, day.Date, day.PredictionsById, day.FallbackPredictions, utcNow);
                    legStatuses.Add(status);
                    if (status is BetslipSelectionHitStatus.Won or BetslipSelectionHitStatus.Lost)
                    {
                        acc.SettledLegs++;
                        if (status == BetslipSelectionHitStatus.Won)
                        {
                            acc.WonLegs++;
                        }
                    }
                }

                var slipStatus = BetslipSelectionHitMapper.MapSlip(legStatuses);
                if (slipStatus is BetslipHitStatus.Won or BetslipHitStatus.Lost)
                {
                    acc.SettledSlips++;
                    if (slipStatus == BetslipHitStatus.Won)
                    {
                        acc.WonSlips++;
                    }
                }

                totals[slip.SlipNumber] = acc;
            }
        }

        return totals.ToDictionary(
            kvp => kvp.Key,
            kvp => new SynergyStrategyPerformanceDto
            {
                SlipNumber = kvp.Key,
                WindowDays = 30,
                SettledLegs = kvp.Value.SettledLegs,
                WonLegs = kvp.Value.WonLegs,
                LegHitRatePct = kvp.Value.SettledLegs > 0
                    ? Math.Round((double)kvp.Value.WonLegs / kvp.Value.SettledLegs * 100d, 1)
                    : 0d,
                SettledSlips = kvp.Value.SettledSlips,
                WonSlips = kvp.Value.WonSlips
            });
    }

    public sealed class CustomSynergyBookRequest
    {
        public List<BookingSelection> Selections { get; set; } = [];
    }
}
