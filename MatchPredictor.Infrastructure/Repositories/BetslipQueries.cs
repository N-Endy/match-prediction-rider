using System.Linq.Expressions;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;

namespace MatchPredictor.Infrastructure.Repositories;

public class BetslipQueries : IBetslipQueries
{
    private readonly ApplicationDbContext _context;

    public BetslipQueries(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<BetslipSet?> GetCurrentSetAsync(CancellationToken ct = default)
    {
        return await _context.BetslipSets
            .AsNoTracking()
            .AsSplitQuery()
            .Include(s => s.Slips)
                .ThenInclude(slip => slip.Selections)
            .Where(s => s.IsCurrent)
            .OrderByDescending(s => s.GeneratedAtUtc)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<BetslipSet>> GetTodaySetsAsync(CancellationToken ct = default)
    {
        var today = DateTimeProvider.GetLocalDate();
        return await _context.BetslipSets
            .AsNoTracking()
            .AsSplitQuery()
            .Include(s => s.Slips)
                .ThenInclude(slip => slip.Selections)
            .Where(s => s.SlipLocalDate == today)
            .OrderBy(s => s.GeneratedAtUtc)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DateOnly>> GetSlipDatesAsync(
        BetslipRecordSection section,
        int year,
        int month,
        CancellationToken ct = default)
    {
        var monthStart = new DateOnly(year, month, 1);
        var monthEnd = monthStart.AddMonths(1);

        var rows = await ProjectSlipDatesAsync(
            slip => slip.BetslipSet!.SlipLocalDate >= monthStart &&
                    slip.BetslipSet.SlipLocalDate < monthEnd,
            ct);

        return rows
            .Where(row => MatchesSection(row, section))
            .Select(row => row.SlipLocalDate)
            .Distinct()
            .OrderBy(date => date)
            .ToList();
    }

    public async Task<DateOnly?> GetLatestSlipDateAsync(
        BetslipRecordSection section,
        CancellationToken ct = default)
    {
        var query = _context.Betslips
            .AsNoTracking()
            .Where(slip => !slip.IsPrivate)
            .Where(BuildSectionPredicate(section));

        var latest = await query
            .OrderByDescending(slip => slip.BetslipSet!.SlipLocalDate)
            .Select(slip => (DateOnly?)slip.BetslipSet!.SlipLocalDate)
            .FirstOrDefaultAsync(ct);

        return latest;
    }

    public async Task<BetslipRecordsForDate> GetSlipsForDateAsync(
        BetslipRecordSection section,
        DateOnly date,
        CancellationToken ct = default)
    {
        var sets = await _context.BetslipSets
            .AsNoTracking()
            .AsSplitQuery()
            .Include(s => s.Slips)
                .ThenInclude(slip => slip.Selections)
            .Where(s => s.SlipLocalDate == date)
            .OrderBy(s => s.GeneratedAtUtc)
            .ToListAsync(ct);

        var runs = new List<BetslipRecordRun>();
        foreach (var set in sets)
        {
            var slips = set.Slips
                .Where(slip => !slip.IsPrivate && BetslipKinds.MatchesSection(slip, section))
                .OrderBy(slip => slip.SlipNumber)
                .ToList();
            if (slips.Count == 0)
            {
                continue;
            }

            runs.Add(new BetslipRecordRun
            {
                RunLabel = set.RunLabel,
                GeneratedAtUtc = set.GeneratedAtUtc,
                IsCurrent = set.IsCurrent,
                DayKind = set.DayKind,
                Slips = slips
            });
        }

        var allSlips = runs.SelectMany(r => r.Slips).ToList();
        var (predictions, fallbackPredictions) = await GetPredictionsForSlipsAsync(date, allSlips, ct);

        return new BetslipRecordsForDate
        {
            Date = date,
            Section = section,
            Runs = runs,
            PredictionsById = predictions,
            FallbackPredictions = fallbackPredictions
        };
    }

    public async Task<IReadOnlyList<BetslipRecordsForDate>> GetRecentSlipsForSectionAsync(
        BetslipRecordSection section,
        int days = 30,
        CancellationToken ct = default)
    {
        var today = DateTimeProvider.GetLocalDate();
        var startDate = today.AddDays(-Math.Clamp(days, 1, 90));

        var sets = await _context.BetslipSets
            .AsNoTracking()
            .AsSplitQuery()
            .Include(s => s.Slips)
                .ThenInclude(slip => slip.Selections)
            .Where(s => s.SlipLocalDate >= startDate && s.SlipLocalDate <= today)
            .OrderByDescending(s => s.SlipLocalDate)
            .ThenBy(s => s.GeneratedAtUtc)
            .ToListAsync(ct);

        var matchedSlips = new List<Betslip>();
        var groupedByDate = new List<(DateOnly Date, List<BetslipRecordRun> Runs)>();

        foreach (var dateGroup in sets.GroupBy(s => s.SlipLocalDate))
        {
            var runs = new List<BetslipRecordRun>();
            foreach (var set in dateGroup.OrderBy(s => s.GeneratedAtUtc))
            {
                var slips = set.Slips
                    .Where(slip => !slip.IsPrivate && BetslipKinds.MatchesSection(slip, section))
                    .OrderBy(slip => slip.SlipNumber)
                    .ToList();
                if (slips.Count == 0)
                {
                    continue;
                }

                matchedSlips.AddRange(slips);
                runs.Add(new BetslipRecordRun
                {
                    RunLabel = set.RunLabel,
                    GeneratedAtUtc = set.GeneratedAtUtc,
                    IsCurrent = set.IsCurrent,
                    DayKind = set.DayKind,
                    Slips = slips
                });
            }

            if (runs.Count > 0)
            {
                groupedByDate.Add((dateGroup.Key, runs));
            }
        }

        if (matchedSlips.Count == 0)
        {
            return [];
        }

        var (predictionsById, fallbackPredictions) = await LoadPredictionsBatchAsync(matchedSlips, startDate, today, ct);
        return groupedByDate
            .Select(entry => new BetslipRecordsForDate
            {
                Date = entry.Date,
                Section = section,
                Runs = entry.Runs,
                PredictionsById = predictionsById,
                FallbackPredictions = fallbackPredictions
            })
            .ToList();
    }

    public async Task<(IReadOnlyDictionary<int, Prediction> PredictionsById, IReadOnlyList<Prediction> FallbackPredictions)> GetPredictionsForSlipsAsync(
        DateOnly slipDate,
        IReadOnlyCollection<Betslip> slips,
        CancellationToken ct = default)
    {
        if (slips.Count == 0)
        {
            return (new Dictionary<int, Prediction>(), []);
        }

        var selections = slips.SelectMany(slip => slip.Selections).ToList();
        var predictionIds = selections
            .Where(selection => selection.PredictionId is > 0)
            .Select(selection => selection.PredictionId!.Value)
            .Distinct()
            .ToList();

        IReadOnlyDictionary<int, Prediction> predictions = new Dictionary<int, Prediction>();
        if (predictionIds.Count > 0)
        {
            predictions = await _context.Predictions
                .AsNoTracking()
                .Where(prediction => predictionIds.Contains(prediction.Id))
                .ToDictionaryAsync(prediction => prediction.Id, ct);
        }

        var matchDates = selections
            .Select(selection => selection.MatchDateTimeUtc is DateTime kickoffUtc
                ? DateTimeProvider.ConvertUtcToLocalDate(kickoffUtc)
                : slipDate)
            .Append(slipDate)
            .Distinct()
            .ToList();

        var fallbackPredictions = await _context.Predictions
            .AsNoTracking()
            .Where(prediction => matchDates.Contains(prediction.MatchLocalDate) && prediction.IsCurrentRevision)
            .ToListAsync(ct);

        return (predictions, fallbackPredictions);
    }

    public async Task<IReadOnlyList<DateOnly>> GetPrivateSynergyDatesAsync(
        int maxDays = 60,
        CancellationToken ct = default)
    {
        var today = DateTimeProvider.GetLocalDate();
        var startDate = today.AddDays(-Math.Clamp(maxDays, 1, 180));

        return await _context.Betslips
            .AsNoTracking()
            .Where(slip => slip.IsPrivate &&
                           slip.SlipNumber >= BetslipKinds.SynergyUnderFortressSlipNumber &&
                           slip.SlipNumber <= BetslipKinds.SynergyDrawBttsStrikeSlipNumber &&
                           slip.BetslipSet!.SlipLocalDate >= startDate)
            .Select(slip => slip.BetslipSet!.SlipLocalDate)
            .Distinct()
            .OrderByDescending(date => date)
            .ToListAsync(ct);
    }

    public async Task<PrivateSynergyRecordsForDate> GetPrivateSynergyForDateAsync(
        DateOnly date,
        CancellationToken ct = default)
    {
        var sets = await _context.BetslipSets
            .AsNoTracking()
            .AsSplitQuery()
            .Include(s => s.Slips)
                .ThenInclude(slip => slip.Selections)
            .Where(s => s.SlipLocalDate == date)
            .OrderBy(s => s.GeneratedAtUtc)
            .ToListAsync(ct);

        var synergySets = sets
            .Where(s => s.Slips.Any(sl => sl.IsPrivate && BetslipKinds.IsSynergySlip(sl)))
            .ToList();

        var allSlips = synergySets
            .SelectMany(s => s.Slips.Where(sl => sl.IsPrivate && BetslipKinds.IsSynergySlip(sl)))
            .ToList();

        var (predictionsById, fallbackPredictions) = await GetPredictionsForSlipsAsync(date, allSlips, ct);

        return new PrivateSynergyRecordsForDate
        {
            Date = date,
            Sets = synergySets,
            PredictionsById = predictionsById,
            FallbackPredictions = fallbackPredictions
        };
    }

    public async Task<IReadOnlyList<PrivateSynergyRecordsForDate>> GetRecentPrivateSynergyAsync(
        int days = 30,
        CancellationToken ct = default)
    {
        var today = DateTimeProvider.GetLocalDate();
        var startDate = today.AddDays(-Math.Clamp(days, 1, 90));

        var sets = await _context.BetslipSets
            .AsNoTracking()
            .AsSplitQuery()
            .Include(s => s.Slips)
                .ThenInclude(slip => slip.Selections)
            .Where(s => s.SlipLocalDate >= startDate && s.SlipLocalDate <= today)
            .OrderByDescending(s => s.SlipLocalDate)
            .ThenBy(s => s.GeneratedAtUtc)
            .ToListAsync(ct);

        var synergySets = sets
            .Where(s => s.Slips.Any(sl => sl.IsPrivate && BetslipKinds.IsSynergySlip(sl)))
            .ToList();

        var allSlips = synergySets
            .SelectMany(s => s.Slips.Where(sl => sl.IsPrivate && BetslipKinds.IsSynergySlip(sl)))
            .ToList();

        if (allSlips.Count == 0)
        {
            return [];
        }

        var (predictionsById, fallbackPredictions) = await LoadPredictionsBatchAsync(allSlips, startDate, today, ct);

        return synergySets
            .GroupBy(s => s.SlipLocalDate)
            .Select(group => new PrivateSynergyRecordsForDate
            {
                Date = group.Key,
                Sets = group.ToList(),
                PredictionsById = predictionsById,
                FallbackPredictions = fallbackPredictions
            })
            .ToList();
    }

    private async Task<(IReadOnlyDictionary<int, Prediction> PredictionsById, IReadOnlyList<Prediction> FallbackPredictions)> LoadPredictionsBatchAsync(
        IReadOnlyCollection<Betslip> slips,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken ct)
    {
        var predictionIds = slips
            .SelectMany(slip => slip.Selections)
            .Where(selection => selection.PredictionId is > 0)
            .Select(selection => selection.PredictionId!.Value)
            .Distinct()
            .ToList();

        IReadOnlyDictionary<int, Prediction> predictions = new Dictionary<int, Prediction>();
        if (predictionIds.Count > 0)
        {
            predictions = await _context.Predictions
                .AsNoTracking()
                .Where(prediction => predictionIds.Contains(prediction.Id))
                .ToDictionaryAsync(prediction => prediction.Id, ct);
        }

        var fallbackPredictions = await _context.Predictions
            .AsNoTracking()
            .Where(prediction => prediction.MatchLocalDate >= startDate.AddDays(-1) &&
                                 prediction.MatchLocalDate <= endDate.AddDays(1) &&
                                 prediction.IsCurrentRevision)
            .ToListAsync(ct);

        return (predictions, fallbackPredictions);
    }

    private static Expression<Func<Betslip, bool>> BuildSectionPredicate(BetslipRecordSection section) =>
        section switch
        {
            BetslipRecordSection.Rollover => slip =>
                slip.SlipNumber == BetslipKinds.RolloverSlipNumber ||
                slip.TierLabel.ToLower().StartsWith("rollover"),
            BetslipRecordSection.Banker => slip =>
                slip.SlipNumber == BetslipKinds.BankerSlipNumber ||
                slip.TierLabel.ToLower().StartsWith("banker"),
            BetslipRecordSection.SmartAcca => slip =>
                slip.SlipNumber == BetslipKinds.SmartAccaSlipNumber ||
                slip.TierLabel.ToLower().StartsWith("smart acca"),
            BetslipRecordSection.AiDraws => slip =>
                slip.TierLabel == BetslipKinds.DrawsTierLabel,
            BetslipRecordSection.BetBuilder => slip =>
                slip.SlipNumber == BetslipKinds.SgmSlipNumber ||
                slip.TierLabel.ToLower().Contains("bet builder") ||
                slip.TierLabel.ToLower().Contains("sgm"),
            BetslipRecordSection.Ladder => slip =>
                slip.SlipNumber != BetslipKinds.RolloverSlipNumber &&
                slip.SlipNumber != BetslipKinds.BankerSlipNumber &&
                slip.SlipNumber != BetslipKinds.SmartAccaSlipNumber &&
                slip.SlipNumber != BetslipKinds.SgmSlipNumber &&
                (slip.SlipNumber < BetslipKinds.SynergyUnderFortressSlipNumber || slip.SlipNumber > BetslipKinds.SynergyDrawBttsStrikeSlipNumber) &&
                slip.TierLabel != BetslipKinds.DrawsTierLabel &&
                !slip.TierLabel.ToLower().StartsWith("rollover") &&
                !slip.TierLabel.ToLower().StartsWith("banker") &&
                !slip.TierLabel.ToLower().StartsWith("smart acca") &&
                !slip.TierLabel.ToLower().StartsWith("synergy:") &&
                !slip.TierLabel.ToLower().Contains("bet builder") &&
                !slip.TierLabel.ToLower().Contains("sgm"),
            _ => _ => false
        };

    private async Task<List<SlipDateRow>> ProjectSlipDatesAsync(
        Expression<Func<Betslip, bool>> predicate,
        CancellationToken ct)
    {
        return await _context.Betslips
            .AsNoTracking()
            .Where(slip => !slip.IsPrivate)
            .Where(predicate)
            .Select(slip => new SlipDateRow(
                slip.SlipNumber,
                slip.TierLabel,
                slip.BetslipSet!.SlipLocalDate))
            .ToListAsync(ct);
    }

    private static bool MatchesSection(SlipDateRow row, BetslipRecordSection section) =>
        BetslipKinds.MatchesSection(
            new Betslip { SlipNumber = row.SlipNumber, TierLabel = row.TierLabel },
            section);

    private readonly record struct SlipDateRow(int SlipNumber, string TierLabel, DateOnly SlipLocalDate);
}
