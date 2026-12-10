using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Helpers;

/// <summary>
/// Single source of truth for confirmed-lineup adjustment throttling thresholds,
/// shared by LineupAvailabilityService (inference) and Analytics Diagnostics UI.
/// </summary>
public static class LineupThrottlePolicy
{
    public const int MinEvaluationSamples = 20;
    public const double MildDegradationBrierThreshold = -0.002;
    public const double SevereDegradationBrierThreshold = -0.008;

    public static LineupThrottleDecision Evaluate(BiasSliceReport? lineupSlice)
    {
        if (lineupSlice is null || lineupSlice.SampleCount < MinEvaluationSamples)
        {
            return new LineupThrottleDecision(1.0, "Active 1.0x", "mp-read-badge-strong");
        }

        // CalibrationBias on LineupEffectiveness stores (PreLineupBrier - PostLineupBrier).
        // Negative values mean lineup shifts worsened Brier loss.
        if (lineupSlice.CalibrationBias < SevereDegradationBrierThreshold)
        {
            return new LineupThrottleDecision(0.0, "Throttled 0.0x", "mp-read-badge-avoid");
        }

        if (lineupSlice.CalibrationBias < MildDegradationBrierThreshold)
        {
            return new LineupThrottleDecision(0.5, "Dampened 0.5x", "mp-read-badge-caution");
        }

        return new LineupThrottleDecision(1.0, "Active 1.0x", "mp-read-badge-strong");
    }
}

public sealed record LineupThrottleDecision(
    double Multiplier,
    string Label,
    string BadgeCssClass);
