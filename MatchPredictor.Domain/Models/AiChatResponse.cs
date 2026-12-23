namespace MatchPredictor.Domain.Models;

public class AiChatResponse
{
    public string Message { get; set; } = string.Empty;
    public string ContextMode { get; set; } = string.Empty;
    public List<AiChatAction> Actions { get; set; } = [];
    public List<AiChatCuratedSlip> Slips { get; set; } = [];
    public AiChatRolloverPlan? RolloverPlan { get; set; }
    public bool ShowBookAll { get; set; }
    public bool AutoBook { get; set; }
    public List<string> Warnings { get; set; } = [];
    public List<string> SuggestedPrompts { get; set; } = [];
    public AiChatWorkingSlipSummary? WorkingSlipSummary { get; set; }
    public List<AiChatKnowledgeCard> KnowledgeCards { get; set; } = [];
}
