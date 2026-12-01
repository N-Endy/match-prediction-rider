namespace MatchPredictor.Domain.Models;

/// <summary>
/// Per-pick post-mortem attribution linking settled forecast outcomes to signal losses,
/// closing-line movement, risk audit flags, and primary failure taxonomy.
/// </summary>
public class PredictionErrorAttribution
{
    public int Id { get; set; }
    public int ForecastObservationId { get; set; }
    public int? PredictionId { get; set; }
    public string FixtureKey { get; set; } = string.Empty;
    public DateOnly MatchLocalDate { get; set; }
    public string League { get; set; } = string.Empty;
    public string HomeTeam { get; set; } = string.Empty;
    public string AwayTeam { get; set; } = string.Empty;
    public PredictionMarket Market { get; set; }
    public string PredictedOutcome { get; set; } = string.Empty;
    public bool OutcomeOccurred { get; set; }
    public double CalibratedProbability { get; set; }
    public double? BookmakerProbability { get; set; }
    public double? CalculatorProbability { get; set; }
    public double? StatisticalProbability { get; set; }
    public double? MlProbability { get; set; }
    public double? PublishDecimalOdds { get; set; }
    public double? CloseDecimalOdds { get; set; }
    public double? ClvPercent { get; set; }
    public double BlendedBrierLoss { get; set; }
    public double? BookmakerBrierLoss { get; set; }
    public double? CalculatorBrierLoss { get; set; }
    public double? StatisticalBrierLoss { get; set; }
    public double? MlBrierLoss { get; set; }
    public double? ModelVsBookmakerGap { get; set; }
    public string BestSignalName { get; set; } = string.Empty;
    public string WorstSignalName { get; set; } = string.Empty;
    public string PrimaryFailureTag { get; set; } = "Hit";
    public string? RiskLevelAtPublish { get; set; }
    public bool? RecommendPublishAtPublish { get; set; }
    public bool LineupAdjustedAtPublish { get; set; }
    public double? PreLineupCalibratedProbability { get; set; }
    public double? PreLineupBrierLoss { get; set; }
    public DateTime AttributedAtUtc { get; set; } = DateTime.UtcNow;
}
