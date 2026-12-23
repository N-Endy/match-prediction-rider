using MatchPredictor.Domain.Interfaces;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Infrastructure.Services.Llm;

public class AiLlmRouter : IAiLlmRouter
{
    private readonly ILogger<AiLlmRouter> _logger;

    public AiLlmRouter(ILogger<AiLlmRouter> logger)
    {
        _logger = logger;
    }

    public ModelTier DetermineTier(string userPrompt, string? intent = null)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
        {
            return ModelTier.Fast;
        }

        var normalized = userPrompt.ToLowerInvariant();

        // Complex intents require Deep Reasoning
        if (intent != null)
        {
            if (intent.Equals("match_discussion", StringComparison.OrdinalIgnoreCase) ||
                intent.Equals("mixed_market_recommendation", StringComparison.OrdinalIgnoreCase) ||
                intent.Equals("working_slip_refinement", StringComparison.OrdinalIgnoreCase) ||
                intent.Equals("rollover_plan", StringComparison.OrdinalIgnoreCase) ||
                intent.Equals("curated_slips", StringComparison.OrdinalIgnoreCase) ||
                intent.Equals("value_bet_request", StringComparison.OrdinalIgnoreCase))
            {
                return ModelTier.DeepReasoning;
            }
        }

        // Tactical comparisons, rollovers & multi-slip curation
        if (normalized.Contains(" vs ", StringComparison.Ordinal) ||
            normalized.Contains("versus", StringComparison.Ordinal) ||
            normalized.Contains("compare", StringComparison.Ordinal) ||
            normalized.Contains("analyze", StringComparison.Ordinal) ||
            normalized.Contains("tactical", StringComparison.Ordinal) ||
            normalized.Contains("lineup", StringComparison.Ordinal) ||
            normalized.Contains("injury", StringComparison.Ordinal) ||
            normalized.Contains("odds movement", StringComparison.Ordinal) ||
            normalized.Contains("betslip", StringComparison.Ordinal) ||
            normalized.Contains("accumulator", StringComparison.Ordinal) ||
            normalized.Contains("rollover", StringComparison.Ordinal) ||
            normalized.Contains("roll over", StringComparison.Ordinal) ||
            normalized.Contains("slips", StringComparison.Ordinal) ||
            normalized.Contains("banker", StringComparison.Ordinal) ||
            normalized.Contains("curate", StringComparison.Ordinal))
        {
            return ModelTier.DeepReasoning;
        }

        // Short questions, navigation, glossary definitions default to Fast tier
        return ModelTier.Fast;
    }

    public string ResolveModelForTier(ModelTier tier, string defaultModel) =>
        ResolveModelForTier(tier, AiLlmSettingsResolver.GeminiProvider, defaultModel);

    public string ResolveModelForTier(ModelTier tier, string provider, string defaultModel)
    {
        var normalizedProvider = string.IsNullOrWhiteSpace(provider)
            ? AiLlmSettingsResolver.GeminiProvider
            : provider.Trim().ToLowerInvariant();

        if (string.IsNullOrWhiteSpace(defaultModel))
        {
            return normalizedProvider switch
            {
                AiLlmSettingsResolver.OpenAiProvider => AiLlmSettingsResolver.DefaultOpenAiModel,
                AiLlmSettingsResolver.GroqProvider => AiLlmSettingsResolver.DefaultGroqModel,
                _ => tier == ModelTier.Fast ? "gemini-3.8-flash" : "gemini-3.8-pro"
            };
        }

        var normalizedDefault = AiLlmSettingsResolver.NormalizeDeprecatedModel(normalizedProvider, defaultModel);
        var lower = normalizedDefault.ToLowerInvariant();

        if (string.Equals(normalizedProvider, AiLlmSettingsResolver.OpenAiProvider, StringComparison.Ordinal) ||
            string.Equals(normalizedProvider, AiLlmSettingsResolver.GroqProvider, StringComparison.Ordinal))
        {
            // Keep configured provider model intact so we never emit an invalid cross-provider or non-existent model ID.
            return normalizedDefault;
        }

        if (tier == ModelTier.Fast)
        {
            // If already on flash/mini, keep it (use "-mini" so "gemini" is not mistaken for "mini")
            if (lower.Contains("flash") || lower.Contains("-mini") || lower.Contains("8b"))
            {
                return normalizedDefault;
            }

            // Downshift pro to flash if fast tier requested
            if (lower.Contains("pro"))
            {
                return normalizedDefault.Replace("pro", "flash", StringComparison.OrdinalIgnoreCase);
            }

            return normalizedDefault;
        }
        else // DeepReasoning
        {
            // If on flash, upshift to pro for deep reasoning
            if (lower.Contains("flash"))
            {
                return normalizedDefault.Replace("flash", "pro", StringComparison.OrdinalIgnoreCase);
            }

            return normalizedDefault;
        }
    }
}
