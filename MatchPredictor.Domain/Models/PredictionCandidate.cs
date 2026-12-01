namespace MatchPredictor.Domain.Models;

public class PredictionCandidate
{
    public PredictionMarket Market { get; set; }
    public string Date { get; set; } = string.Empty;
    public string Time { get; set; } = string.Empty;
    public DateOnly MatchLocalDate { get; set; }
    public TimeOnly? MatchLocalTime { get; set; }
    public DateTime? MatchDateTime { get; set; }
    public string FixtureKey { get; set; } = string.Empty;
    public string League { get; set; } = string.Empty;
    public string HomeTeam { get; set; } = string.Empty;
    public string AwayTeam { get; set; } = string.Empty;
    public string PredictionCategory { get; set; } = string.Empty;
    public string PredictedOutcome { get; set; } = string.Empty;
    public double RawProbability { get; set; }
    public double CorrectedProbability { get; set; }
    public double CalibratedProbability { get; set; }
    public string CalibratorUsed { get; set; } = "Bucket";
    public double ThresholdUsed { get; set; }
    public string ThresholdSource { get; set; } = "Configured";
    public bool WasPublished { get; set; }
    public double? ChallengerCalibratedProbability { get; set; }
    public string FeatureContributionsJson { get; set; } = "{}";
    public string? RiskLevel { get; set; }
    public bool? RecommendPublish { get; set; }
    public string? RiskFlagsJson { get; set; }
    public string? RiskReason { get; set; }
}
