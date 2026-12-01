namespace MatchPredictor.Domain.Models;

public sealed record TipsterPillarPerformanceRow(
    OperationsPillarKind PillarKind,
    int SettledTickets,
    int WonTickets,
    double HitRate,
    decimal UnitsWagered,
    decimal RealizedUnitsPnl,
    double RoiPercent);

public sealed record TipsterEngineComparisonRow(
    string EngineMode,
    int SettledTickets,
    int WonTickets,
    double HitRate,
    decimal RealizedUnitsPnl,
    double RoiPercent);

public sealed record TipsterEpisodicMemoryDto(
    int WindowDays,
    int TotalSettledTickets,
    int TotalWonTickets,
    decimal TotalUnitsWagered,
    decimal TotalRealizedUnitsPnl,
    double OverallRoiPercent,
    IReadOnlyList<TipsterPillarPerformanceRow> PillarBreakdown,
    IReadOnlyList<TipsterEngineComparisonRow> EngineBreakdown,
    IReadOnlyList<string> TopFailureTags,
    IReadOnlyList<string> ActiveColdPockets,
    bool HasSignificantFeatureDrift,
    string? DriftSummary);
