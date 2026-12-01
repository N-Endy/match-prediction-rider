namespace MatchPredictor.Domain.Models;

/// <summary>
/// Rolling aggregated diagnostic slice measuring calibration bias, Brier loss,
/// ROI, and CLV across market/league, confidence band, disagreement, and risk dimensions.
/// </summary>
public class BiasSliceReport
{
    public int Id { get; set; }
    public int WindowDays { get; set; } = 30;
    public string SliceDimension { get; set; } = string.Empty;
    public string SliceKey { get; set; } = string.Empty;
    public PredictionMarket? Market { get; set; }
    public int SampleCount { get; set; }
    public double HitRate { get; set; }
    public double ExpectedProbability { get; set; }
    public double CalibrationBias { get; set; }
    public double BrierScore { get; set; }
    public double? FlatStakeRoiPercent { get; set; }
    public double? AverageClvPercent { get; set; }
    public bool IsColdPocket { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
