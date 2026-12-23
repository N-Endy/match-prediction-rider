namespace MatchPredictor.Domain.Models;

/// <summary>
/// Compact live turn context passed into the LLM-first intent router so it can resolve
/// relative times ("evening"), league aliases ("EPL"), and follow-up references cleanly.
/// </summary>
public sealed class AiChatIntentRouterContext
{
    public DateTime? CurrentLocalTime { get; init; }
    public bool HasWorkingSlip { get; init; }
    public bool HasContextCandidates { get; init; }
    public string? LastIntent { get; init; }
    public IReadOnlyList<string> LastRequestedMarkets { get; init; } = [];
    public IReadOnlyList<string> AvailableLeaguesToday { get; init; } = [];
    public AiChatRolloverPlan? ActiveRolloverPlan { get; init; }
    public IReadOnlyList<string> ActiveSlipTitles { get; init; } = [];
}
