namespace MatchPredictor.Domain.Models;

public sealed record FailureTaxonomyItem(
    string FailureTag,
    int Count,
    double SharePercent,
    double AverageBrierLoss);

public sealed record SubModelLeaderboardRow(
    string SignalName,
    int SampleCount,
    double AverageBrierLoss,
    double HitRate,
    double? MatchedBlendedBrierDelta = null);

public sealed record PipelineLayerBrierRow(
    string StageName,
    int SampleCount,
    double AverageBrier,
    double? DeltaFromPrevious = null);

public sealed record LeagueTierCoverageItem(
    string TierName,
    int SampleCount,
    double SharePercent);

public sealed record SelfAwarenessSummaryDto(
    int WindowDays,
    int TotalAttributedCount,
    int TotalMissCount,
    DateTime? LastUpdatedUtc,
    IReadOnlyList<FailureTaxonomyItem> FailureTaxonomy,
    IReadOnlyList<SubModelLeaderboardRow> SignalLeaderboard,
    IReadOnlyList<BiasSliceReport> ColdPockets,
    IReadOnlyList<BiasSliceReport> ConfidenceBands,
    IReadOnlyList<BiasSliceReport> DisagreementBuckets,
    IReadOnlyList<BiasSliceReport> RiskAuditorLevels,
    BiasSliceReport? LineupEffectiveness = null,
    IReadOnlyList<PipelineLayerBrierRow>? LayerProgression = null,
    IReadOnlyList<LeagueTierCoverageItem>? LeagueTierCoverage = null);
