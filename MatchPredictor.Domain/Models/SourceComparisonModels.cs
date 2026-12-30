namespace MatchPredictor.Domain.Models;

public sealed record SourceComparisonDraft(
    string FixtureKey,
    DateOnly MatchLocalDate,
    DateTime? MatchDateTimeUtc,
    string League,
    string HomeTeam,
    string AwayTeam,
    ComparisonMarketGroup MarketGroup,
    string SourcePick,
    double? SourceP1,
    double? SourceP2,
    double? SourceP3,
    string AppPick,
    double? AppP1,
    double? AppP2,
    double? AppP3,
    string? AppPublishedPick,
    ComparisonAgreement AgreementType,
    double ConvictionDeltaPp);

public sealed record SourceComparisonFilter(
    DateOnly Date,
    string AgreementFilter = "all",
    ComparisonMarketGroup? Group = null,
    string? League = null);

public sealed record SourceComparisonFixtureView(
    string FixtureKey,
    DateOnly MatchLocalDate,
    DateTime? MatchDateTimeUtc,
    string League,
    string HomeTeam,
    string AwayTeam,
    string? ActualScore,
    bool IsVoid,
    bool HasDisagreement,
    bool HasFlip,
    IReadOnlyList<SourceComparisonRowView> Rows);

public sealed record SourceComparisonRowView(
    int Id,
    ComparisonMarketGroup MarketGroup,
    string SourcePick,
    double? SourcePickProbability,
    double? SourceP1,
    double? SourceP2,
    double? SourceP3,
    string AppPick,
    double? AppPickProbability,
    double? AppP1,
    double? AppP2,
    double? AppP3,
    string? AppPublishedPick,
    ComparisonAgreement AgreementType,
    double ConvictionDeltaPp,
    bool IsFrozen,
    bool IsVoid,
    bool? SourceCorrect,
    bool? AppCorrect,
    double? SourceBrier,
    double? AppBrier,
    string? SignalBreakdownJson);

public sealed record SourceComparisonGroupMetrics(
    string Label,
    ComparisonMarketGroup? Group,
    int TotalSettled,
    int FlipCount,
    int FlipAppCorrect,
    int FlipSourceCorrect,
    int FlipBothWrong,
    double? FlipAppWinRatePct,
    double? FlipSourceWinRatePct,
    double? BrierEdge,
    double? BrierEdgeCiLow,
    double? BrierEdgeCiHigh,
    int WeakerCount,
    double? WeakerSourceHitRatePct,
    int AgreeCount,
    double? AgreeSourceHitRatePct,
    bool InsufficientFlipSample,
    bool InsufficientTotalSample);

public sealed record SourceComparisonScoreboard(
    int WindowDays,
    SourceComparisonGroupMetrics Overall,
    IReadOnlyList<SourceComparisonGroupMetrics> ByGroup,
    IReadOnlyDictionary<ComparisonAgreement, int> AgreementCounts);
