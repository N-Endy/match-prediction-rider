namespace MatchPredictor.Domain.Interfaces;

public enum ModelTier
{
    Fast,
    DeepReasoning
}

public interface IAiLlmRouter
{
    ModelTier DetermineTier(string userPrompt, string? intent = null);
    string ResolveModelForTier(ModelTier tier, string defaultModel);
    string ResolveModelForTier(ModelTier tier, string provider, string defaultModel)
        => ResolveModelForTier(tier, defaultModel);
}
