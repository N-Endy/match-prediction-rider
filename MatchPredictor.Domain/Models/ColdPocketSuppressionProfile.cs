namespace MatchPredictor.Domain.Models;

/// <summary>
/// Persisted (Market, League) cold-pocket suppression state with cooldown & hysteresis.
/// Automatically tightens publishing threshold (+0.03..+0.05) and applies betslip ranking penalty
/// while keeping public prediction pages visible.
/// </summary>
public class ColdPocketSuppressionProfile
{
    public int Id { get; set; }
    public PredictionMarket Market { get; set; }
    public string League { get; set; } = string.Empty;
    public bool IsSuppressed { get; set; }
    public double ThresholdBoost { get; set; }
    public double BetslipPenalty { get; set; }
    public int SampleCount { get; set; }
    public double? RecentRoiPercent { get; set; }
    public double RecentCalibrationBias { get; set; }
    public DateTime TriggeredAtUtc { get; set; }
    public DateTime CooldownUntilUtc { get; set; }
    public int ConsecutiveHealthyRuns { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
