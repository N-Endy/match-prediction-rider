namespace MatchPredictor.Domain.Models;

/// <summary>
/// Persisted shadow-to-live auto-promotion gate state for newly onboarded markets
/// such as <see cref="PredictionMarket.Over05HalfTime"/>.
/// </summary>
public class MarketPublishGateState
{
    public int Id { get; set; }
    public PredictionMarket Market { get; set; }
    public bool IsPromoted { get; set; }
    public DateTime? PromotedAtUtc { get; set; }
    public DateTime LastEvaluatedAtUtc { get; set; } = DateTime.UtcNow;
    public int SettledSampleCount { get; set; }
    public int DistinctDaysCount { get; set; }
    public double SettlementCoverageRate { get; set; }
    public double Trailing7DayCoverageRate { get; set; }
    public double ShadowBrierScore { get; set; }
    public double BaselineBrierScore { get; set; }
    public double ShadowEce { get; set; }
    public double ShadowThresholdHitRate { get; set; }
    public int ShadowQualifyingSampleCount { get; set; }
    public bool IsPausedForLowCoverage { get; set; }
    public string StatusReason { get; set; } = "Awaiting initial shadow evaluation.";
}
