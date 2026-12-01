namespace MatchPredictor.Domain.Models;

/// <summary>
/// Persisted per-league threshold adjustment learned from settled forecast hit rates.
/// Loaded lazily by <c>ThresholdTuningService</c> so adjustments survive across DI scopes.
/// </summary>
public class LeagueThresholdProfile
{
    public int Id { get; set; }
    public PredictionMarket Market { get; set; }
    public string League { get; set; } = string.Empty;
    public double ThresholdAdjustment { get; set; }
    public int SampleCount { get; set; }
    public double HitRate { get; set; }
    public double AverageCalibratedProbability { get; set; }
    public DateTime LastUpdated { get; set; }
}
