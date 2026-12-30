namespace MatchPredictor.Application.Helpers;

public sealed class SourceComparisonThresholds
{
    public const string SectionName = "SourceComparison";

    public bool Enabled { get; set; } = true;

    /// <summary>Minimum calibrated probability margin over the source pick for a Result disagreement to count as a Flip.</summary>
    public double FlipMarginResult { get; set; } = 0.05;

    /// <summary>Minimum calibrated probability for the app's binary pick (Goals25 / BTTS) to count as a Flip.</summary>
    public double FlipMinBinaryProbability { get; set; } = 0.55;

    /// <summary>Minimum percentage-point gap when both sides agree to classify as Weaker or Stronger.</summary>
    public double ConvictionDeltaThresholdPp { get; set; } = 12.0;

    /// <summary>Minimum settled sample count before hiding the low-sample warning.</summary>
    public int MinSampleWarningThreshold { get; set; } = 30;
}
