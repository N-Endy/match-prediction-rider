namespace MatchPredictor.Domain.Models;

/// <summary>
/// Persisted snapshot of a scheduled or on-demand covariate drift check.
/// </summary>
public class FeatureDriftSnapshot
{
    public int Id { get; set; }
    public DateTime GeneratedAtUtc { get; set; }
    public int ReferenceWindowDays { get; set; }
    public int CurrentWindowDays { get; set; }
    public int ReferenceSnapshotCount { get; set; }
    public int CurrentSnapshotCount { get; set; }
    public bool HasSignificantDrift { get; set; }
    public bool HasModerateDrift { get; set; }
    public double MaxPsi { get; set; }
    public double MaxWassersteinDistance { get; set; }
    public string TopDriftedFeature { get; set; } = string.Empty;
    public string RecommendedAction { get; set; } = string.Empty;
    public string FeatureResultsJson { get; set; } = "[]";
    public bool TriggeredChallengerRetrain { get; set; }
}
