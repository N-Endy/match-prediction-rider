using MatchPredictor.Domain.Helpers;

namespace MatchPredictor.Domain.Models;

/// <summary>
/// Walk-forward gated shrinkage toward de-vigged bookmaker odds when model confidence
/// diverges sharply above the market or feature drift is active.
/// </summary>
public class DisagreementShrinkageProfile
{
    public int Id { get; set; }
    public PredictionMarket Market { get; set; }
    public string LeagueTier { get; set; } = LeagueEfficiencyTierClassifier.Global;
    public double ShrinkageAlpha { get; set; }
    public double DivergenceThreshold { get; set; } = 0.10;
    public double DriftBonusAlpha { get; set; } = 0.10;
    public int TrainingSampleCount { get; set; }
    public int HoldoutSampleCount { get; set; }
    public double BaselineHoldoutBrier { get; set; }
    public double CandidateHoldoutBrier { get; set; }
    public bool IsPromoted { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
