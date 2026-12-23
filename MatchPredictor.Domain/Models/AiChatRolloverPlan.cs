namespace MatchPredictor.Domain.Models;

/// <summary>
/// Deterministic, C#-verified multi-day bankroll rollover schedule (e.g., ₦1,000 -> ₦100,000).
/// </summary>
public sealed class AiChatRolloverPlan
{
    public decimal StartingStake { get; set; }
    public decimal TargetPayout { get; set; }
    public string CurrencyCode { get; set; } = "NGN";
    public string CurrencySymbol { get; set; } = "₦";
    public double TotalMultiplier { get; set; }
    public int PrimaryDays { get; set; }
    public double PrimaryDailyOdds { get; set; }
    public int CurrentDay { get; set; } = 1;
    public int? SaferAlternativeDays { get; set; }
    public double? SaferAlternativeDailyOdds { get; set; }
    public string CheckpointAdvice { get; set; } = string.Empty;
    public List<AiChatRolloverStep> Steps { get; set; } = [];
}

public sealed class AiChatRolloverStep
{
    public int Day { get; set; }
    public decimal StartStake { get; set; }
    public double TargetOdds { get; set; }
    public decimal ProjectedReturn { get; set; }
    public string Note { get; set; } = string.Empty;
}
