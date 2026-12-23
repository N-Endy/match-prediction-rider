using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Services.Llm;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Infrastructure.Services;

public class AiChatSchemaFallbackService : IAiChatSchemaFallbackService
{
    private const int RouterTimeoutSeconds = 8;
    private const int RouterMaxTokens = 900;

    private static readonly JsonSerializerOptions SerializerOptions = CreateJsonOptions();

    private readonly IChatCompletionsClient _chatClient;
    private readonly ILogger<AiChatSchemaFallbackService> _logger;
    private readonly IAiLlmRouter? _llmRouter;

    public AiChatSchemaFallbackService(
        IChatCompletionsClient chatClient,
        ILogger<AiChatSchemaFallbackService> logger,
        IAiLlmRouter? llmRouter = null)
    {
        _chatClient = chatClient;
        _logger = logger;
        _llmRouter = llmRouter;
    }

    public Task<AiChatNormalizedRequest?> TryParseAsync(
        string userPrompt,
        AiChatNormalizedRequest deterministicRequest,
        CancellationToken ct = default)
        => TryParseAsync(userPrompt, deterministicRequest, routerContext: null, ct);

    public async Task<AiChatNormalizedRequest?> TryParseAsync(
        string userPrompt,
        AiChatNormalizedRequest deterministicRequest,
        AiChatIntentRouterContext? routerContext,
        CancellationToken ct = default)
    {
        if (!_chatClient.IsConfigured || string.IsNullOrWhiteSpace(userPrompt))
        {
            return null;
        }

        var fastModel = _llmRouter?.ResolveModelForTier(ModelTier.Fast, _chatClient.Provider, _chatClient.Model);
        var modelOverride = !string.IsNullOrWhiteSpace(fastModel) &&
                            !string.Equals(fastModel, _chatClient.Model, StringComparison.OrdinalIgnoreCase)
            ? fastModel
            : null;

        var result = await _chatClient.CompleteAsync(
            new ChatCompletionsRequest
            {
                Temperature = 0.0,
                JsonMode = true,
                ReasoningEffort = "none",
                MaxTokens = RouterMaxTokens,
                TimeoutSeconds = RouterTimeoutSeconds,
                ModelOverride = modelOverride,
                Messages =
                [
                    new ChatCompletionsMessage
                    {
                        Role = "system",
                        Content = BuildSystemPrompt()
                    },
                    new ChatCompletionsMessage
                    {
                        Role = "user",
                        Content = JsonSerializer.Serialize(new
                        {
                            prompt = userPrompt,
                            routerContext = routerContext is null
                                ? null
                                : new
                                {
                                    currentLocalTime = routerContext.CurrentLocalTime?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                                    routerContext.HasWorkingSlip,
                                    routerContext.HasContextCandidates,
                                    routerContext.LastIntent,
                                    routerContext.LastRequestedMarkets,
                                    availableLeaguesToday = routerContext.AvailableLeaguesToday.Take(60).ToArray(),
                                    activeRolloverPlan = routerContext.ActiveRolloverPlan is null
                                        ? null
                                        : new
                                        {
                                            routerContext.ActiveRolloverPlan.StartingStake,
                                            routerContext.ActiveRolloverPlan.TargetPayout,
                                            routerContext.ActiveRolloverPlan.CurrencyCode,
                                            routerContext.ActiveRolloverPlan.PrimaryDays,
                                            routerContext.ActiveRolloverPlan.PrimaryDailyOdds,
                                            routerContext.ActiveRolloverPlan.CurrentDay
                                        },
                                    activeSlipTitles = routerContext.ActiveSlipTitles
                                },
                            deterministicBaseline = new
                            {
                                intent = deterministicRequest.Intent.ToString(),
                                deterministicRequest.RequestedMarkets,
                                deterministicRequest.RequestedTotalCount,
                                deterministicRequest.Scope,
                                deterministicRequest.BookableOnly,
                                deterministicRequest.WantsBooking,
                                deterministicRequest.TargetCombinedOdds,
                                deterministicRequest.SafetyBias,
                                deterministicRequest.ValueBias,
                                deterministicRequest.ReferencedContextMode,
                                deterministicRequest.ActionDirective,
                                deterministicRequest.EntityTerms,
                                deterministicRequest.RandomSelection,
                                deterministicRequest.RequireSameFixtureMarkets,
                                deterministicRequest.IsCatalogListing,
                                deterministicRequest.FlexibleMix,
                                deterministicRequest.UniqueFixtures,
                                deterministicRequest.StartingStake,
                                deterministicRequest.TargetPayout,
                                deterministicRequest.Currency,
                                deterministicRequest.RolloverDays,
                                deterministicRequest.SlipArchetype,
                                deterministicRequest.RequestedSlipCount
                            }
                        })
                    }
                ]
            },
            ct);

        if (!result.Success || string.IsNullOrWhiteSpace(result.Content))
        {
            _logger.LogDebug(
                "AI chat intent router failed. Success={Success} Status={StatusCode} Timeout={IsTimeout}",
                result.Success,
                result.StatusCode,
                result.IsTimeout);
            return null;
        }

        try
        {
            var cleanedJson = StripCodeFences(result.Content);
            return JsonSerializer.Deserialize<AiChatNormalizedRequest>(cleanedJson, SerializerOptions);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to deserialize AI chat intent router response.");
            return null;
        }
    }

    private static string BuildSystemPrompt() => """
        You are the intent & filter router for MatchPredictor AI Chat. Convert any natural-language user prompt into a strict JSON schema so the database selector retrieves the exact grounded picks the user wants.
        Only map requests the app supports. Never invent fixtures, scores, or bookmaker odds.

        Supported intents:
        - RecommendPicks: single-market or open pick recommendations (e.g. "give me 5 banker picks", "best over 1.5 games")
        - MixedMarketRecommendation: picks across 2+ markets (e.g. "10 banker picks each from over 1.5, straight win, btts, and over 2.5", "3 gg and 2 over 2.5")
        - ValueBetRequest: explicit value / EV / mispriced odds requests
        - WorkingSlipRefinement: editing/trimming/making safer an existing working slip when routerContext.hasWorkingSlip is true
        - MatchDiscussion: discussing or analyzing a specific named match/team (e.g. "tell me about Arsenal vs Chelsea")
        - SettlementExplanation: asking why a finished pick won/lost/settled red or green
        - AppHelp: asking how metrics, thresholds, calibrators, EV, CLV, or app features work
        - LiveInPlayRecommendation: live / in-play matches happening right now (set scope="live", bookableOnly=false)

        Supported markets (use exact canonical names):
        BothTeamsScore, Over2.5Goals, Under2.5Goals, Over1.5Goals, Over0.5HT, DoubleChance, StraightWin, Draw.
        Market aliases:
        - "gg", "btts", "goal goal", "both teams to score" -> BothTeamsScore
        - "over 1.5", "o1.5" -> Over1.5Goals
        - "over 2.5", "overs" -> Over2.5Goals
        - "under 2.5", "unders" -> Under2.5Goals
        - "over 0.5 ht", "first half goal", "1st half goal", "1h over 0.5", "ht goal" -> Over0.5HT
        - "double chance", "1x", "x2", "12", "dc" -> DoubleChance
        - "straight win", "1x2", "win", "home win", "away win" -> StraightWin
        - "draw" -> Draw

        Return EXACTLY ONE JSON object with these keys:
        {
          "intent": "MixedMarketRecommendation",
          "requestedMarkets": [{"predictionCategory": "Over1.5Goals", "count": 10, "explicitCount": true}],
          "requestedTotalCount": 40,
          "scope": "today",
          "bookableOnly": true,
          "wantsBooking": false,
          "targetCombinedOdds": null,
          "safetyBias": "safer",
          "valueBias": false,
          "referencedContextMode": "",
          "actionDirective": "",
          "entityTerms": [],
          "interpretationNotes": [],
          "needsSemanticFallback": false,
          "flexibleMix": false,
          "randomSelection": false,
          "requireSameFixtureMarkets": false,
          "isCatalogListing": false,
          "uniqueFixtures": true,
          "includeLeagues": [],
          "excludeLeagues": [],
          "kickoffAfterLocal": null,
          "kickoffBeforeLocal": null,
          "minOdds": null,
          "maxOdds": null,
          "minConfidence": null,
          "startingStake": null,
          "targetPayout": null,
          "currency": "",
          "rolloverDays": null,
          "slipArchetype": "",
          "requestedSlipCount": null
        }

        CRITICAL RULES:
        1. PER-MARKET "EACH" DISTRIBUTION:
           When the user asks for "N picks each from M1, M2, M3..." or "N per market", set count=N and explicitCount=true on EVERY listed market, and set requestedTotalCount = N * number_of_markets (max 60).
           Example: "10 BANKER picks each from over 1.5, straight win, btts, and over 2.5"
           -> intent="MixedMarketRecommendation", safetyBias="safer", uniqueFixtures=true, requestedTotalCount=40,
              requestedMarkets=[{Over1.5Goals,10,true},{StraightWin,10,true},{BothTeamsScore,10,true},{Over2.5Goals,10,true}].
        2. ROLLOVER CHALLENGES & BANKROLL GOALS:
           When the user asks for a bankroll rollover / challenge (e.g., "rollover from N1000 to N100000", "turn ₦5,000 into ₦50,000 in 5 days", "$50 to $500 rollover"):
           - Set intent="RecommendPicks", actionDirective="rollover_plan", slipArchetype="rollover_plan", safetyBias="safer", uniqueFixtures=true.
           - Extract startingStake (1000), targetPayout (100000), currency ("NGN" for N/₦/naira, "USD" for $, "GBP" for £, "EUR" for €), and rolloverDays (only if explicitly stated, else null).
           - If the user already has routerContext.activeRolloverPlan and says "make it 10 days" or "give me the safer 10-day version", preserve startingStake/targetPayout/currency from activeRolloverPlan and update rolloverDays=10.
        3. CURATED SLIP ARCHETYPES & MULTI-SLIP BUNDLES:
           Supported slipArchetype values: "", "rollover_plan", "safe_banker", "balanced_acca", "value_slip", "high_odds", "multi_tier_bundle".
           - "give me 3 different slips: safe, balanced, and high odds" / "curate multiple slips" -> slipArchetype="multi_tier_bundle", requestedSlipCount=3 (clamped 2..4), actionDirective="curated_slips", uniqueFixtures=true.
           - "safe 2 odds banker slip" -> slipArchetype="safe_banker", targetCombinedOdds=2.0, safetyBias="safer", actionDirective="target_odds".
           - "high odds / longshot / 10 odds slip" -> slipArchetype="high_odds", targetCombinedOdds=10.0, actionDirective="target_odds".
        4. DATE SCOPE:
           Supported scope values: "today", "tomorrow", "weekend", "yesterday", "recent_finished", "recent_window", "live".
           Use "tomorrow" or "weekend" ONLY when the user explicitly asks for tomorrow's or weekend fixtures; otherwise default to "today".
        5. REFERENCED CONTEXT (DO NOT OVER-TRIGGER):
           Set referencedContextMode="working_slip" or "last_recommendations" ONLY when the user is genuinely editing, trimming, swapping, or questioning the previous slip (e.g., "swap the second game", "remove the riskiest leg", "make this slip safer").
           NEVER set referencedContextMode or WorkingSlipRefinement for a fresh slip/rollover request just because the prompt contains English words like "this", "that", "them", or "last" (e.g., "give me a rollover that turns N1000 into N100000" is a FRESH request with referencedContextMode="").
        6. UNIQUE FIXTURES:
           Set uniqueFixtures=true by default so no match is repeated across markets on a slip.
           Set uniqueFixtures=false ONLY when requireSameFixtureMarkets=true (e.g. "matches listed under both BTTS and Over 2.5") OR when the user explicitly asks to allow duplicate/repeated matches.
        7. SAFETY & VALUE BIAS:
           "banker", "bankers", "safe", "safer", "sure", "low risk" -> safetyBias="safer".
           "strong", "best", "top" -> safetyBias="strong".
           "value", "mispriced", "ev" -> valueBias=true.
        8. RICH FILTERS:
           - includeLeagues / excludeLeagues: populate ONLY when the user explicitly restricts or excludes leagues (e.g. "only EPL and Bundesliga", "skip Serie A", "no cup games"). Map abbreviations like "EPL", "UCL", "La Liga" to matching names in routerContext.availableLeaguesToday when available.
           - kickoffAfterLocal / kickoffBeforeLocal: 24-hour "HH:mm" strings or null (e.g. "after 5pm" -> kickoffAfterLocal="17:00", "evening" -> kickoffAfterLocal="17:00", "late night" -> kickoffAfterLocal="20:00", "early kickoffs" -> kickoffBeforeLocal="15:00", "between 2pm and 6pm" -> "14:00" and "18:00"). Add a short interpretationNotes entry when inferring a time window from words like "evening".
           - minOdds / maxOdds: single-pick decimal odds bounds (distinct from targetCombinedOdds which is for accumulator/rollover combined odds).
           - minConfidence: decimal probability 0.05..0.99 (convert percentages like "75%+" -> 0.75).
        9. SAME-FIXTURE INTERSECTIONS & CATALOG LISTINGS:
           - "which matches are listed under both BTTS and Over 2.5" -> isCatalogListing=true, requireSameFixtureMarkets=true, uniqueFixtures=false, counts=null.
           - "book / add to slip / open slip" -> wantsBooking=true, bookableOnly=true.
        10. ENTITY TERMS:
           Only put specific team/club names into entityTerms when intent is MatchDiscussion or LiveInPlayRecommendation. NEVER put generic words ("banker", "picks", "tonight", "evening", "safe", "league", "rollover", "naira") into entityTerms.
        """;

    private static string StripCodeFences(string raw)
    {
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            return trimmed;
        }

        var firstNewline = trimmed.IndexOf('\n');
        if (firstNewline < 0)
        {
            return trimmed;
        }

        var withoutOpening = trimmed[(firstNewline + 1)..];
        var closingFence = withoutOpening.LastIndexOf("```", StringComparison.Ordinal);
        return closingFence >= 0 ? withoutOpening[..closingFence].Trim() : withoutOpening.Trim();
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: true));
        options.Converters.Add(new FlexibleNullableTimeOnlyConverter());
        return options;
    }

    private sealed class FlexibleNullableTimeOnlyConverter : JsonConverter<TimeOnly?>
    {
        private static readonly string[] Formats = ["HH:mm", "H:mm", "HH:mm:ss", "H:mm:ss", "h:mm tt", "htt"];

        public override TimeOnly? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType != JsonTokenType.String)
            {
                reader.Skip();
                return null;
            }

            var text = reader.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            if (TimeOnly.TryParseExact(text, Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            {
                return exact;
            }

            return TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed
                : null;
        }

        public override void Write(Utf8JsonWriter writer, TimeOnly? value, JsonSerializerOptions options)
        {
            if (value.HasValue)
            {
                writer.WriteStringValue(value.Value.ToString("HH:mm", CultureInfo.InvariantCulture));
            }
            else
            {
                writer.WriteNullValue();
            }
        }
    }
}
