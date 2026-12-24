using MatchPredictor.Application.Helpers;
using MatchPredictor.Application.Services;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Utils;
using MatchPredictor.Web.Configuration;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Web.Pages;

[OutputCache(PolicyName = PublicPageOutputCachePolicy.PolicyName)]
public class BetslipsModel : PageModel
{
    private const string ValueSinglesCacheKey = CachedBetslipQueries.ValueSinglesCacheKey;
    private static readonly TimeSpan ValueSinglesCacheTtl = TimeSpan.FromMinutes(3);
    private static readonly SemaphoreSlim ValueSinglesLock = new(1, 1);

    private readonly IBetslipQueries _betslipQueries;
    private readonly BetslipSettings _settings;
    private readonly IValueBetsService? _valueBetsService;
    private readonly IMemoryCache? _memoryCache;
    private readonly ILogger<BetslipsModel>? _logger;

    public BetslipsModel(
        IBetslipQueries betslipQueries,
        IOptions<BetslipSettings> betslipOptions,
        IValueBetsService? valueBetsService = null,
        IMemoryCache? memoryCache = null,
        ILogger<BetslipsModel>? logger = null)
    {
        _betslipQueries = betslipQueries;
        _settings = betslipOptions.Value;
        _valueBetsService = valueBetsService;
        _memoryCache = memoryCache;
        _logger = logger;
    }

    public BetslipSet? CurrentSet { get; private set; }
    public string GeneratedLocalLabel { get; private set; } = string.Empty;
    public Betslip? RolloverSlip { get; private set; }
    public Betslip? BankerSlip { get; private set; }
    public Betslip? SmartAccaSlip { get; private set; }
    public Betslip? BetBuilderSlip { get; private set; }
    public Betslip? AiDrawsSlip { get; private set; }
    public IReadOnlyList<Betslip> OtherSlips { get; private set; } = [];
    public IReadOnlyList<ValueBetDto> ValueSingles { get; private set; } = [];
    public decimal ReferenceStakeNaira { get; private set; } = 100m;
    public IReadOnlyList<string> AvailableTodayRuns { get; private set; } = [];
    public string SelectedRun { get; private set; } = string.Empty;
    public bool IsShowingFallbackPreviousDay { get; private set; }

    public BetslipRecordSection RecordSection { get; private set; } = BetslipRecordSection.Banker;
    public DateOnly RecordDate { get; private set; }
    public DateOnly CalendarMonth { get; private set; }
    public BetslipCalendarViewModel Calendar { get; private set; } = new();
    public BetslipRecordResultsViewModel Results { get; private set; } = new();
    public bool HasRecordDateSelection { get; private set; }

    public string RecordSectionSlug => BetslipKinds.ToSlug(RecordSection);

    public async Task OnGetAsync(
        string? record = null,
        DateOnly? date = null,
        string? month = null,
        string? run = null,
        CancellationToken ct = default)
    {
        ApplyStake();
        await LoadCurrentSetAsync(run, ct);
        await LoadValueSinglesAsync(ct);
        await LoadRecordsAsync(record, date, month, loadResults: true, autoSelectLatest: date is null, ct);
    }

    public async Task<IActionResult> OnGetRecordDayAsync(string? record, DateOnly date, CancellationToken ct)
    {
        SetNoCacheHeaders();
        ApplyStake();
        await LoadRecordsAsync(record, date, month: null, loadResults: true, autoSelectLatest: false, ct);
        return Partial("_BetslipRecordResults", Results);
    }

    public async Task<IActionResult> OnGetRecordCalendarAsync(
        string? record,
        string? month,
        DateOnly? date,
        CancellationToken ct)
    {
        SetNoCacheHeaders();
        ApplyStake();
        await LoadRecordsAsync(record, date, month, loadResults: false, autoSelectLatest: false, ct);
        return Partial("_BetslipCalendar", Calendar);
    }

    public async Task<IActionResult> OnGetLatestRecordDateAsync(string? record, CancellationToken ct)
    {
        SetNoCacheHeaders();
        var section = BetslipKinds.ParseSectionOrDefault(record);
        var latest = await _betslipQueries.GetLatestSlipDateAsync(section, ct);
        return new JsonResult(new { date = latest?.ToString("yyyy-MM-dd") });
    }

    private void SetNoCacheHeaders()
    {
        Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        Response.Headers.Pragma = "no-cache";
        Response.Headers.Expires = "0";
    }

    public static string RecordUrl(BetslipRecordSection section, DateOnly? date = null, DateOnly? month = null)
    {
        var slug = BetslipKinds.ToSlug(section);
        if (date is not null)
        {
            return $"/betslips?record={slug}&date={date.Value:yyyy-MM-dd}";
        }

        if (month is not null)
        {
            return $"/betslips?record={slug}&month={month.Value:yyyy-MM}";
        }

        return $"/betslips?record={slug}";
    }

    public static string FormatRunLabel(string runLabel) =>
        runLabel.ToLowerInvariant() switch
        {
            BetslipRunLabels.Morning => "Morning",
            BetslipRunLabels.Midday => "Midday",
            _ => string.IsNullOrWhiteSpace(runLabel) ? "Run" : runLabel
        };

    private void ApplyStake()
    {
        ReferenceStakeNaira = _settings.ReferenceStakeNaira > 0 ? _settings.ReferenceStakeNaira : 100m;
        ViewData["ReferenceStakeNaira"] = ReferenceStakeNaira;
    }

    private async Task LoadCurrentSetAsync(string? requestedRun, CancellationToken ct)
    {
        var todaySets = await _betslipQueries.GetTodaySetsAsync(ct);
        AvailableTodayRuns = todaySets
            .Select(s => s.RunLabel.ToLowerInvariant())
            .Distinct()
            .ToList();

        if (todaySets.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(requestedRun))
            {
                CurrentSet = todaySets.LastOrDefault(s =>
                    string.Equals(s.RunLabel, requestedRun, StringComparison.OrdinalIgnoreCase))
                    ?? todaySets.LastOrDefault(s => s.IsCurrent)
                    ?? todaySets.Last();
            }
            else
            {
                CurrentSet = todaySets.LastOrDefault(s => s.IsCurrent) ?? todaySets.Last();
            }
        }
        else
        {
            CurrentSet = await _betslipQueries.GetCurrentSetAsync(ct);
            var todayLocal = DateTimeProvider.GetLocalDate();
            IsShowingFallbackPreviousDay = CurrentSet is not null && CurrentSet.SlipLocalDate < todayLocal;
        }

        if (CurrentSet is null)
        {
            return;
        }

        SelectedRun = CurrentSet.RunLabel.ToLowerInvariant();
        var local = DateTimeProvider.ConvertUtcToLocal(CurrentSet.GeneratedAtUtc);
        GeneratedLocalLabel = $"{local:ddd d MMM yyyy, HH:mm} WAT";

        RolloverSlip = CurrentSet.Slips
            .FirstOrDefault(s => !s.IsPrivate && BetslipKinds.IsRolloverSlip(s));

        BankerSlip = CurrentSet.Slips
            .FirstOrDefault(s => !s.IsPrivate && BetslipKinds.IsBankerSlip(s));

        SmartAccaSlip = CurrentSet.Slips
            .FirstOrDefault(s => !s.IsPrivate && BetslipKinds.IsSmartAccaSlip(s));

        BetBuilderSlip = CurrentSet.Slips
            .FirstOrDefault(s => !s.IsPrivate && BetslipKinds.IsBetBuilderSlip(s));

        AiDrawsSlip = CurrentSet.Slips
            .FirstOrDefault(s => !s.IsPrivate && BetslipKinds.IsDrawSlip(s));

        OtherSlips = CurrentSet.Slips
            .Where(s => !s.IsPrivate && BetslipKinds.IsLadderSlip(s))
            .OrderBy(s => s.SlipNumber)
            .ToList();

        // Resolve live/settled statuses & scores for today's displayed cards
        var publicSlips = CurrentSet.Slips.Where(s => !s.IsPrivate).ToList();
        if (publicSlips.Count > 0)
        {
            var (predsById, fallbackPreds) = await _betslipQueries.GetPredictionsForSlipsAsync(
                CurrentSet.SlipLocalDate, publicSlips, ct);
            var utcNow = DateTime.UtcNow;
            var hitStatuses = new Dictionary<int, BetslipSelectionHitStatus>();
            var scores = new Dictionary<int, string?>();
            foreach (var selection in publicSlips.SelectMany(s => s.Selections))
            {
                var resolved = BetslipSelectionHitMapper.Resolve(selection, CurrentSet.SlipLocalDate, predsById, fallbackPreds);
                hitStatuses[selection.Id] = BetslipSelectionHitMapper.Map(resolved, utcNow);
                scores[selection.Id] = FormatSelectionScore(selection, resolved);
            }

            ViewData["CurrentHitStatuses"] = (IReadOnlyDictionary<int, BetslipSelectionHitStatus>)hitStatuses;
            ViewData["CurrentScores"] = (IReadOnlyDictionary<int, string?>)scores;
        }
    }

    private async Task LoadValueSinglesAsync(CancellationToken ct)
    {
        if (_valueBetsService is null)
        {
            ValueSingles = [];
            return;
        }

        if (_memoryCache is not null &&
            _memoryCache.TryGetValue(ValueSinglesCacheKey, out IReadOnlyList<ValueBetDto>? cached) &&
            cached is not null)
        {
            ValueSingles = cached;
            return;
        }

        var acquired = await ValueSinglesLock.WaitAsync(TimeSpan.FromSeconds(10), ct);
        if (!acquired)
        {
            ValueSingles = [];
            return;
        }

        try
        {
            if (_memoryCache is not null &&
                _memoryCache.TryGetValue(ValueSinglesCacheKey, out cached) &&
                cached is not null)
            {
                ValueSingles = cached;
                return;
            }

            var report = await _valueBetsService.GetValueBetReportAsync(
                limit: 12,
                new ValueBetReportOptions
                {
                    IncludePerformanceSummary = false,
                    IncludeAiJustifications = false
                },
                ct);

            var nowUtc = DateTime.UtcNow;
            var spotlight = report.Bets
                .Where(v =>
                    !v.ExcludedDueToFixtureExclusivity &&
                    v.Edge > 0d &&
                    v.ExpectedValuePercent > 0d &&
                    v.DecimalOdds > 1.05d &&
                    (!v.MatchDateTimeUtc.HasValue || v.MatchDateTimeUtc.Value > nowUtc.AddMinutes(5)))
                .OrderByDescending(v => v.ExpectedValuePercent)
                .ThenByDescending(v => v.Edge)
                .ThenByDescending(v => v.MathematicalProbability)
                .Take(5)
                .ToList();

            ValueSingles = spotlight;
            _memoryCache?.Set(ValueSinglesCacheKey, (IReadOnlyList<ValueBetDto>)spotlight, ValueSinglesCacheTtl);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ValueSingles = [];
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Could not load Value Singles spotlight for /betslips.");
            ValueSingles = [];
        }
        finally
        {
            ValueSinglesLock.Release();
        }
    }

    private async Task LoadRecordsAsync(
        string? record,
        DateOnly? date,
        string? month,
        bool loadResults,
        bool autoSelectLatest,
        CancellationToken ct)
    {
        RecordSection = BetslipKinds.ParseSectionOrDefault(record);
        var today = DateTimeProvider.GetLocalDate();
        var monthStart = ParseMonth(month);

        DateOnly? effectiveDate = date;
        BetslipRecordsForDate? requestedRecords = null;
        if (effectiveDate is null && autoSelectLatest)
        {
            effectiveDate = await _betslipQueries.GetLatestSlipDateAsync(RecordSection, ct);
        }
        else if (effectiveDate is not null)
        {
            requestedRecords = await _betslipQueries.GetSlipsForDateAsync(RecordSection, effectiveDate.Value, ct);
            if (requestedRecords.Runs.Count == 0)
            {
                effectiveDate = await _betslipQueries.GetLatestSlipDateAsync(RecordSection, ct);
                requestedRecords = null;
            }
        }

        HasRecordDateSelection = effectiveDate is not null;
        RecordDate = effectiveDate ?? today;
        CalendarMonth = monthStart
                        ?? (effectiveDate is not null
                            ? new DateOnly(effectiveDate.Value.Year, effectiveDate.Value.Month, 1)
                            : new DateOnly(today.Year, today.Month, 1));

        var datesWithSlips = await _betslipQueries.GetSlipDatesAsync(
            RecordSection,
            CalendarMonth.Year,
            CalendarMonth.Month,
            ct);
        var datesSet = datesWithSlips.ToHashSet();
        var selectedInMonth = HasRecordDateSelection &&
                              RecordDate.Year == CalendarMonth.Year &&
                              RecordDate.Month == CalendarMonth.Month;

        Calendar = BuildCalendar(RecordSection, CalendarMonth, datesSet, RecordDate, today, selectedInMonth);

        if (!loadResults || !HasRecordDateSelection)
        {
            Results = new BetslipRecordResultsViewModel
            {
                Section = RecordSection,
                Date = RecordDate,
                HasDateSelection = false,
                ReferenceStakeNaira = ReferenceStakeNaira
            };
            return;
        }

        var records = requestedRecords
                      ?? await _betslipQueries.GetSlipsForDateAsync(RecordSection, RecordDate, ct);
        var utcNow = DateTime.UtcNow;
        var recentForTrackRecord = await _betslipQueries.GetRecentSlipsForSectionAsync(RecordSection, 30, ct);
        var trackRecord = ComputeSectionTrackRecord(RecordSection, recentForTrackRecord, utcNow);

        Results = new BetslipRecordResultsViewModel
        {
            Section = RecordSection,
            Date = RecordDate,
            HasDateSelection = true,
            ReferenceStakeNaira = ReferenceStakeNaira,
            TrackRecord = trackRecord,
            Runs = MapRuns(records, utcNow)
        };
    }

    private static BetslipSectionTrackRecord? ComputeSectionTrackRecord(
        BetslipRecordSection section,
        IReadOnlyList<BetslipRecordsForDate> recentDays,
        DateTime utcNow)
    {
        if (recentDays.Count == 0)
        {
            return null;
        }

        var settledStatuses = new List<(DateTime GeneratedAtUtc, BetslipHitStatus Status)>();
        foreach (var day in recentDays)
        {
            foreach (var run in day.Runs)
            {
                foreach (var slip in run.Slips)
                {
                    var legStatuses = slip.Selections
                        .Select(sel => BetslipSelectionHitMapper.MapSelection(
                            sel, day.Date, day.PredictionsById, day.FallbackPredictions, utcNow))
                        .ToList();
                    var slipStatus = BetslipSelectionHitMapper.MapSlip(legStatuses);
                    if (slipStatus is BetslipHitStatus.Won or BetslipHitStatus.Lost or BetslipHitStatus.Void)
                    {
                        settledStatuses.Add((run.GeneratedAtUtc, slipStatus));
                    }
                }
            }
        }

        var won = settledStatuses.Count(s => s.Status == BetslipHitStatus.Won);
        var lost = settledStatuses.Count(s => s.Status == BetslipHitStatus.Lost);
        var voided = settledStatuses.Count(s => s.Status == BetslipHitStatus.Void);
        var decided = won + lost;
        if (decided == 0 && voided == 0)
        {
            return null;
        }

        var streak = 0;
        foreach (var item in settledStatuses.OrderByDescending(s => s.GeneratedAtUtc))
        {
            if (item.Status == BetslipHitStatus.Void) continue;
            if (item.Status == BetslipHitStatus.Won) streak++;
            else break;
        }

        return new BetslipSectionTrackRecord
        {
            Section = section,
            WindowDays = 30,
            SettledSlips = decided,
            WonSlips = won,
            LostSlips = lost,
            VoidSlips = voided,
            HitRatePct = decided > 0 ? Math.Round((double)won / decided * 100d, 1) : 0d,
            CurrentWinStreak = streak
        };
    }

    private static IReadOnlyList<BetslipRecordRunViewModel> MapRuns(BetslipRecordsForDate records, DateTime utcNow)
    {
        return records.Runs
            .Select(run => new BetslipRecordRunViewModel
            {
                RunLabel = run.RunLabel,
                GeneratedAtUtc = run.GeneratedAtUtc,
                DayKind = run.DayKind,
                Slips = run.Slips
                    .Select(slip =>
                    {
                        var hitStatusBySelectionId = new Dictionary<int, BetslipSelectionHitStatus>();
                        var scoreBySelectionId = new Dictionary<int, string?>();
                        foreach (var selection in slip.Selections)
                        {
                            var resolved = BetslipSelectionHitMapper.Resolve(
                                selection,
                                records.Date,
                                records.PredictionsById,
                                records.FallbackPredictions);
                            hitStatusBySelectionId[selection.Id] = BetslipSelectionHitMapper.Map(resolved, utcNow);
                            scoreBySelectionId[selection.Id] = FormatSelectionScore(selection, resolved);
                        }

                        var hasVoidLeg = hitStatusBySelectionId.Values.Any(s => s == BetslipSelectionHitStatus.Void);
                        var effectiveOdds = hasVoidLeg
                            ? BetslipSelectionHitMapper.CalculateEffectiveCombinedOdds(slip.Selections, hitStatusBySelectionId)
                            : slip.CombinedDecimalOdds;

                        return new BetslipRecordCardViewModel
                        {
                            Slip = slip,
                            HitStatusBySelectionId = hitStatusBySelectionId,
                            ScoreBySelectionId = scoreBySelectionId,
                            EffectiveCombinedOdds = effectiveOdds,
                            HasVoidAdjustment = hasVoidLeg,
                            SlipHitStatus = BetslipSelectionHitMapper.MapSlip(hitStatusBySelectionId.Values.ToList())
                        };
                    })
                    .ToList()
            })
            .ToList();
    }

    internal static string? FormatSelectionScore(BetslipSelection selection, Prediction? resolved)
    {
        if (resolved is null)
        {
            return null;
        }

        var isHtMarket = string.Equals(resolved.PredictionCategory, "Over0.5HT", StringComparison.OrdinalIgnoreCase) ||
                         (selection.Market?.Contains("0.5", StringComparison.OrdinalIgnoreCase) == true &&
                          selection.Market.Contains("HT", StringComparison.OrdinalIgnoreCase));

        if (isHtMarket && !string.IsNullOrWhiteSpace(resolved.HalfTimeScore))
        {
            return $"{resolved.HalfTimeScore.Trim()} HT";
        }

        return string.IsNullOrWhiteSpace(resolved.ActualScore) ? null : resolved.ActualScore.Trim();
    }

    private static DateOnly? ParseMonth(string? month)
    {
        if (string.IsNullOrWhiteSpace(month))
        {
            return null;
        }

        if (DateOnly.TryParse($"{month.Trim()}-01", out var parsed))
        {
            return new DateOnly(parsed.Year, parsed.Month, 1);
        }

        return null;
    }

    private static BetslipCalendarViewModel BuildCalendar(
        BetslipRecordSection section,
        DateOnly monthStart,
        IReadOnlySet<DateOnly> datesWithSlips,
        DateOnly selectedDate,
        DateOnly today,
        bool hasSelection)
    {
        var startOffset = ((int)monthStart.DayOfWeek + 6) % 7;
        var gridStart = monthStart.AddDays(-startOffset);
        var days = new List<BetslipCalendarDay>(42);
        for (var i = 0; i < 42; i++)
        {
            var day = gridStart.AddDays(i);
            var hasSlips = datesWithSlips.Contains(day);
            days.Add(new BetslipCalendarDay
            {
                Date = day,
                IsInMonth = day.Month == monthStart.Month && day.Year == monthStart.Year,
                HasSlips = hasSlips,
                IsSelected = hasSelection && day == selectedDate,
                IsToday = day == today,
                Href = hasSlips ? RecordUrl(section, day) : null
            });
        }

        var prevMonth = monthStart.AddMonths(-1);
        var nextMonth = monthStart.AddMonths(1);
        return new BetslipCalendarViewModel
        {
            Section = section,
            CalendarMonth = monthStart,
            Days = days,
            PrevMonthHref = RecordUrl(section, month: prevMonth),
            NextMonthHref = RecordUrl(section, month: nextMonth),
            PrevMonthValue = prevMonth.ToString("yyyy-MM"),
            NextMonthValue = nextMonth.ToString("yyyy-MM")
        };
    }
}

public sealed class BetslipCalendarViewModel
{
    public BetslipRecordSection Section { get; init; }
    public DateOnly CalendarMonth { get; init; }
    public IReadOnlyList<BetslipCalendarDay> Days { get; init; } = [];
    public string PrevMonthHref { get; init; } = string.Empty;
    public string NextMonthHref { get; init; } = string.Empty;
    public string PrevMonthValue { get; init; } = string.Empty;
    public string NextMonthValue { get; init; } = string.Empty;
}

public sealed class BetslipCalendarDay
{
    public DateOnly Date { get; init; }
    public bool IsInMonth { get; init; }
    public bool HasSlips { get; init; }
    public bool IsSelected { get; init; }
    public bool IsToday { get; init; }
    public string? Href { get; init; }
}

public sealed class BetslipRecordResultsViewModel
{
    public BetslipRecordSection Section { get; init; }
    public DateOnly Date { get; init; }
    public bool HasDateSelection { get; init; }
    public decimal ReferenceStakeNaira { get; init; } = 100m;
    public BetslipSectionTrackRecord? TrackRecord { get; init; }
    public IReadOnlyList<BetslipRecordRunViewModel> Runs { get; init; } = [];
}

public sealed class BetslipRecordRunViewModel
{
    public string RunLabel { get; init; } = string.Empty;
    public DateTime GeneratedAtUtc { get; init; }
    public string DayKind { get; init; } = string.Empty;
    public IReadOnlyList<BetslipRecordCardViewModel> Slips { get; init; } = [];
}

public sealed class BetslipRecordCardViewModel
{
    public required Betslip Slip { get; init; }
    public IReadOnlyDictionary<int, BetslipSelectionHitStatus> HitStatusBySelectionId { get; init; } =
        new Dictionary<int, BetslipSelectionHitStatus>();
    public IReadOnlyDictionary<int, string?> ScoreBySelectionId { get; init; } =
        new Dictionary<int, string?>();
    public double? EffectiveCombinedOdds { get; init; }
    public bool HasVoidAdjustment { get; init; }
    public BetslipHitStatus SlipHitStatus { get; init; } = BetslipHitStatus.Pending;
}
