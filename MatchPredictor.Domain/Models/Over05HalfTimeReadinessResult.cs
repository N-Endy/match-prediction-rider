namespace MatchPredictor.Domain.Models;

public sealed record Over05HalfTimeReadinessResult
{
    public const int MinimumSettledSamples = 150;
    public const int MinimumDistinctDays = 10;
    public const double MinimumSettlementCoverage = 0.80;
    public const double MinimumTrailing7DayCoverage = 0.65;
    public const int MinimumTrailing7DayFinishedFixtures = 20;
    public const double MaximumExpectedCalibrationError = 0.05;
    public const double MinimumShadowThresholdHitRate = 0.72;
    public const int MinimumShadowQualifyingSamples = 30;

    public string ConfiguredMode { get; init; } = "Auto";
    public bool IsPromoted { get; init; }
    public bool IsPublishingActive { get; init; }
    public bool IsPausedForLowCoverage { get; init; }
    public DateTime? PromotedAtUtc { get; init; }
    public DateTime? LastEvaluatedAtUtc { get; init; }
    public int SettledSampleCount { get; init; }
    public int DistinctDaysCount { get; init; }
    public double SettlementCoverageRate { get; init; }
    public double Trailing7DayCoverageRate { get; init; }
    public double ShadowBrierScore { get; init; }
    public double BaselineBrierScore { get; init; }
    public double ShadowEce { get; init; }
    public double ShadowThresholdHitRate { get; init; }
    public int ShadowQualifyingSampleCount { get; init; }
    public double CandidateThreshold { get; init; } = 0.74;
    public string EffectiveBadge { get; init; } = "Shadow (Evaluating)";
    public string Reason { get; init; } = "Awaiting initial shadow evaluation.";
}
