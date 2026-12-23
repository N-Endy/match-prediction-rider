namespace MatchPredictor.Domain.Models;

public class AiChatNormalizedRequest
{
    public string RawPrompt { get; set; } = string.Empty;
    public AiChatIntent Intent { get; set; } = AiChatIntent.RecommendPicks;
    public List<AiChatRequestedMarket> RequestedMarkets { get; set; } = [];
    public List<AiChatRequestedFilter> RequestedFilters { get; set; } = [];
    public int? RequestedTotalCount { get; set; }
    public string Scope { get; set; } = "today";
    public bool BookableOnly { get; set; }
    public bool WantsBooking { get; set; }
    public double? TargetCombinedOdds { get; set; }
    public string SafetyBias { get; set; } = string.Empty;
    public bool ValueBias { get; set; }
    public string ReferencedContextMode { get; set; } = string.Empty;
    public string ActionDirective { get; set; } = string.Empty;
    public List<string> EntityTerms { get; set; } = [];
    public List<string> InterpretationNotes { get; set; } = [];
    public bool NeedsSemanticFallback { get; set; }
    public bool FlexibleMix { get; set; }
    public bool RandomSelection { get; set; }
    public bool UsedSemanticFallback { get; set; }
    public bool ParsedByLlmRouter { get; set; }
    public bool RequireSameFixtureMarkets { get; set; }
    public bool IsCatalogListing { get; set; }
    public bool UniqueFixtures { get; set; } = true;
    public List<string> IncludeLeagues { get; set; } = [];
    public List<string> ExcludeLeagues { get; set; } = [];
    public TimeOnly? KickoffAfterLocal { get; set; }
    public TimeOnly? KickoffBeforeLocal { get; set; }
    public double? MinOdds { get; set; }
    public double? MaxOdds { get; set; }
    public double? MinConfidence { get; set; }
    public decimal? StartingStake { get; set; }
    public decimal? TargetPayout { get; set; }
    public string Currency { get; set; } = string.Empty;
    public int? RolloverDays { get; set; }
    public string SlipArchetype { get; set; } = string.Empty;
    public int? RequestedSlipCount { get; set; }
}
