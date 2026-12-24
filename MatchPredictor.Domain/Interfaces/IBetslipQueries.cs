using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Interfaces;

public interface IBetslipQueries
{
    Task<BetslipSet?> GetCurrentSetAsync(CancellationToken ct = default);

    Task<IReadOnlyList<BetslipSet>> GetTodaySetsAsync(CancellationToken ct = default);

    Task<IReadOnlyList<DateOnly>> GetSlipDatesAsync(
        BetslipRecordSection section,
        int year,
        int month,
        CancellationToken ct = default);

    Task<DateOnly?> GetLatestSlipDateAsync(
        BetslipRecordSection section,
        CancellationToken ct = default);

    Task<BetslipRecordsForDate> GetSlipsForDateAsync(
        BetslipRecordSection section,
        DateOnly date,
        CancellationToken ct = default);

    Task<IReadOnlyList<BetslipRecordsForDate>> GetRecentSlipsForSectionAsync(
        BetslipRecordSection section,
        int days = 30,
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<BetslipRecordsForDate>>([]);

    Task<(IReadOnlyDictionary<int, Prediction> PredictionsById, IReadOnlyList<Prediction> FallbackPredictions)> GetPredictionsForSlipsAsync(
        DateOnly slipDate,
        IReadOnlyCollection<Betslip> slips,
        CancellationToken ct = default)
        => Task.FromResult<(IReadOnlyDictionary<int, Prediction>, IReadOnlyList<Prediction>)>(
            (new Dictionary<int, Prediction>(), []));

    Task<IReadOnlyList<DateOnly>> GetPrivateSynergyDatesAsync(
        int maxDays = 60,
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DateOnly>>([]);

    Task<PrivateSynergyRecordsForDate> GetPrivateSynergyForDateAsync(
        DateOnly date,
        CancellationToken ct = default)
        => Task.FromResult(new PrivateSynergyRecordsForDate { Date = date });

    Task<IReadOnlyList<PrivateSynergyRecordsForDate>> GetRecentPrivateSynergyAsync(
        int days = 30,
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<PrivateSynergyRecordsForDate>>([]);
}
