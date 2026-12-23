namespace MatchPredictor.Domain.Models;

/// <summary>
/// A distinct, grounded, independently bookable betslip curated by AI Chat
/// (e.g., Day 1 Rollover Slip, Safe Banker, Balanced Accumulator, or Value Slip).
/// </summary>
public sealed class AiChatCuratedSlip
{
    public string SlipId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Archetype { get; set; } = "curated";
    public string RiskLabel { get; set; } = "Moderate Risk";
    public double? TargetOdds { get; set; }
    public double? EstimatedCombinedOdds { get; set; }
    public decimal? SuggestedStake { get; set; }
    public decimal? EstimatedReturn { get; set; }
    public string? CurrencySymbol { get; set; }
    public string StrategyNote { get; set; } = string.Empty;
    public List<AiChatAction> Actions { get; set; } = [];
}

/// <summary>
/// Compact persisted digest of a curated slip stored in session state for follow-up refinements.
/// </summary>
public sealed class AiChatCuratedSlipSummary
{
    public string SlipId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Archetype { get; set; } = string.Empty;
    public double? EstimatedCombinedOdds { get; set; }
    public List<string> ActionKeys { get; set; } = [];
    public List<int> PredictionIds { get; set; } = [];
}
