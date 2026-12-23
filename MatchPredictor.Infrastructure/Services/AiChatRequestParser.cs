using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Infrastructure.Services;

public partial class AiChatRequestParser
{
    private const int MaxRequestedCandidates = 60;

    private static readonly Dictionary<string, int> QuantityWordCounts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["couple"] = 2,
        ["few"] = 3,
        ["several"] = 4,
        ["handful"] = 5
    };

    private static readonly HashSet<string> QuantityWords = new(QuantityWordCounts.Keys, StringComparer.OrdinalIgnoreCase);

    private readonly IAiChatSchemaFallbackService _schemaFallbackService;
    private readonly ILogger<AiChatRequestParser> _logger;
    private readonly bool _useLlmFirstIntentRouter;

    public AiChatRequestParser(
        IAiChatSchemaFallbackService schemaFallbackService,
        ILogger<AiChatRequestParser> logger,
        IConfiguration? configuration = null)
    {
        _schemaFallbackService = schemaFallbackService;
        _logger = logger;
        _useLlmFirstIntentRouter = configuration?.GetValue<bool?>("AiChat:UseLlmFirstIntentRouter") ?? true;
    }

    public Task<AiChatParseResult> ParseAsync(
        string userPrompt,
        AiChatSessionState? sessionState,
        bool hasWorkingSlip,
        bool hasContextCandidates,
        CancellationToken ct = default)
        => ParseAsync(userPrompt, sessionState, hasWorkingSlip, hasContextCandidates, routerContext: null, ct);

    public async Task<AiChatParseResult> ParseAsync(
        string userPrompt,
        AiChatSessionState? sessionState,
        bool hasWorkingSlip,
        bool hasContextCandidates,
        AiChatIntentRouterContext? routerContext,
        CancellationToken ct = default)
    {
        var deterministic = ParseDeterministic(userPrompt, sessionState, hasWorkingSlip, hasContextCandidates);

        // Zero-latency pre-gate: reject empty prompts, security-sensitive prompts, and trivial pure booking follow-ups
        // deterministically without invoking the LLM router.
        if (string.IsNullOrWhiteSpace(userPrompt) ||
            deterministic.Request.Intent == AiChatIntent.SecurityRefusal ||
            IsTrivialBookingFollowUp(deterministic.Request, hasWorkingSlip))
        {
            return deterministic;
        }

        if (!_useLlmFirstIntentRouter && !deterministic.Request.NeedsSemanticFallback)
        {
            return deterministic;
        }

        try
        {
            var effectiveContext = routerContext ?? BuildDefaultRouterContext(sessionState, hasWorkingSlip, hasContextCandidates);
            var routedRequest = await _schemaFallbackService.TryParseAsync(
                userPrompt,
                deterministic.Request,
                effectiveContext,
                ct);
            if (routedRequest is null)
            {
                return deterministic;
            }

            var sanitized = SanitizeRequest(routedRequest, userPrompt, sessionState, deterministic.Request.Intent);
            var usedSemanticFallback = deterministic.Request.NeedsSemanticFallback;
            sanitized.ParsedByLlmRouter = true;
            sanitized.UsedSemanticFallback = usedSemanticFallback;
            sanitized.NeedsSemanticFallback = false;

            return new AiChatParseResult
            {
                Request = sanitized,
                UsedSemanticFallback = usedSemanticFallback,
                ParsedByLlmRouter = true
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "AI chat LLM intent router failed. Falling back to deterministic parse.");
            return deterministic;
        }
    }

    private static bool IsTrivialBookingFollowUp(AiChatNormalizedRequest request, bool hasWorkingSlip)
    {
        return hasWorkingSlip &&
               request.WantsBooking &&
               request.RequestedMarkets.Count == 0 &&
               !request.RequestedTotalCount.HasValue &&
               !request.TargetCombinedOdds.HasValue &&
               request.IncludeLeagues.Count == 0 &&
               request.ExcludeLeagues.Count == 0 &&
               !request.KickoffAfterLocal.HasValue &&
               !request.KickoffBeforeLocal.HasValue &&
               !request.MinOdds.HasValue &&
               !request.MaxOdds.HasValue &&
               !request.MinConfidence.HasValue &&
               request.RawPrompt.Length <= 40;
    }

    private static AiChatIntentRouterContext BuildDefaultRouterContext(
        AiChatSessionState? sessionState,
        bool hasWorkingSlip,
        bool hasContextCandidates)
    {
        return new AiChatIntentRouterContext
        {
            HasWorkingSlip = hasWorkingSlip,
            HasContextCandidates = hasContextCandidates,
            LastIntent = sessionState?.LastIntent,
            LastRequestedMarkets = (sessionState?.LastNormalizedRequest?.RequestedMarkets ?? sessionState?.LastResolvedMarketMix ?? [])
                .Select(market => market.PredictionCategory)
                .Where(category => !string.IsNullOrWhiteSpace(category))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            ActiveRolloverPlan = sessionState?.ActiveRolloverPlan,
            ActiveSlipTitles = (sessionState?.ActiveSlips ?? [])
                .Select(slip => slip.Title)
                .Where(title => !string.IsNullOrWhiteSpace(title))
                .ToList()
        };
    }

    public static AiChatParseResult ParseDeterministic(
        string userPrompt,
        AiChatSessionState? sessionState,
        bool hasWorkingSlip,
        bool hasContextCandidates)
    {
        var prompt = (userPrompt ?? string.Empty).Trim();
        var promptLower = prompt.ToLowerInvariant();
        var referencedContextMode = ResolveReferencedContextMode(promptLower, sessionState);
        var tokens = AiChatContextBuilder.TokenizeForParsing(prompt);
        var marketMentions = DetectMarketMentions(promptLower);
        var requestedMarkets = ExtractRequestedMarkets(prompt);
        if (requestedMarkets.Count == 0 && marketMentions.Count >= 2)
        {
            var eachCount = ExtractEachMarketCount(prompt);
            if (eachCount.HasValue)
            {
                requestedMarkets = marketMentions
                    .Select(category => new AiChatRequestedMarket
                    {
                        PredictionCategory = category,
                        Count = Math.Min(eachCount.Value, MaxRequestedCandidates),
                        ExplicitCount = true
                    })
                    .ToList();
            }
        }
        var hasExplicitMarketCounts = requestedMarkets.Any(market => market.ExplicitCount && market.Count > 0);
        var requestedTotalCount = hasExplicitMarketCounts
            ? null
            : ExtractRequestedTotalCount(prompt);
        var intent = DetectIntent(prompt, promptLower, tokens, requestedMarkets, hasWorkingSlip, hasContextCandidates);
        var wantsBooking = MentionsBookingIntent(promptLower);
        var valueBias = DetectValueBias(promptLower, intent);
        var safetyBias = DetectSafetyBias(promptLower);
        var randomSelection = DetectRandomSelection(promptLower);
        double? targetCombinedOdds = AiChatContextBuilder.TryExtractRolloverTargetOdds(prompt, out var parsedTargetOdds)
            ? parsedTargetOdds
            : null;
        var (startingStake, targetPayout, currency) = ExtractBankrollGoal(prompt, sessionState);
        var rolloverDays = ExtractRolloverDays(prompt);
        var requestedSlipCount = ExtractRequestedSlipCount(promptLower);
        var isBankrollRollover = startingStake.HasValue && targetPayout.HasValue && targetPayout.Value > startingStake.Value;
        var isRolloverIntent = AiChatContextBuilder.MentionsRolloverIntent(prompt) || isBankrollRollover;
        var slipArchetype = DetectSlipArchetype(promptLower, isBankrollRollover, isRolloverIntent, requestedSlipCount, safetyBias, valueBias, targetCombinedOdds);
        if (isBankrollRollover && string.IsNullOrWhiteSpace(safetyBias))
        {
            safetyBias = "safer";
        }
        var isCatalogListing = DetectCatalogListing(
            promptLower,
            tokens,
            wantsBooking,
            isRolloverIntent,
            marketMentions.Count + requestedMarkets.Count);
        var requireSameFixtureMarkets = DetectRequireSameFixtureMarkets(
            promptLower,
            requestedMarkets,
            marketMentions,
            hasExplicitMarketCounts,
            isCatalogListing);
        ApplyCountFollowUpFromSession(
            promptLower,
            sessionState,
            ref requestedTotalCount,
            ref requestedMarkets,
            ref intent,
            ref isCatalogListing,
            ref requireSameFixtureMarkets);
        var scope = DetermineScope(promptLower, tokens, intent, isRolloverIntent, isCatalogListing);
        var bookableOnly = DetermineBookableOnly(intent, scope, isCatalogListing, wantsBooking);
        var actionDirective = DetectActionDirective(promptLower, wantsBooking, isRolloverIntent, targetCombinedOdds, isBankrollRollover, slipArchetype);
        if (!hasExplicitMarketCounts &&
            requestedMarkets.Count == 0 &&
            marketMentions.Count > 0 &&
            (intent is AiChatIntent.MixedMarketRecommendation or AiChatIntent.RecommendPicks ||
             requireSameFixtureMarkets ||
             isCatalogListing))
        {
            requestedMarkets = marketMentions
                .Select(category => new AiChatRequestedMarket
                {
                    PredictionCategory = category,
                    Count = null,
                    ExplicitCount = false
                })
                .ToList();
        }

        if (!requestedTotalCount.HasValue && hasExplicitMarketCounts)
        {
            requestedTotalCount = requestedMarkets
                .Where(market => market.Count.HasValue)
                .Sum(market => market.Count!.Value);
        }

        var flexibleMix = !requireSameFixtureMarkets && DetectFlexibleMix(promptLower, requestedMarkets);
        var requestedFilters = BuildRequestedFilters(scope, bookableOnly, safetyBias, valueBias, wantsBooking);
        var interpretationNotes = BuildInterpretationNotes(
            promptLower,
            requestedMarkets,
            requestedTotalCount,
            targetCombinedOdds,
            scope,
            randomSelection,
            requireSameFixtureMarkets,
            isCatalogListing);
        var entityTerms = ExtractEntityTerms(
            prompt,
            requestedMarkets,
            intent,
            requireSameFixtureMarkets,
            isCatalogListing);
        var needsSemanticFallback = DetermineNeedsSemanticFallback(
            promptLower,
            intent,
            requestedMarkets,
            requestedTotalCount,
            entityTerms,
            targetCombinedOdds,
            hasWorkingSlip,
            hasContextCandidates,
            requireSameFixtureMarkets,
            isCatalogListing);

        var uniqueFixtures = DetectUniqueFixtures(promptLower, requireSameFixtureMarkets);
        var excludeLeagues = ExtractExcludedLeagues(prompt);
        var (minOdds, maxOdds) = ExtractDeterministicOddsBounds(prompt, isRolloverIntent || targetCombinedOdds.HasValue);
        var minConfidence = ExtractDeterministicMinConfidence(prompt);

        var request = new AiChatNormalizedRequest
        {
            RawPrompt = prompt,
            Intent = intent,
            RequestedMarkets = requestedMarkets,
            RequestedFilters = requestedFilters,
            RequestedTotalCount = requestedTotalCount,
            Scope = scope,
            BookableOnly = bookableOnly,
            WantsBooking = wantsBooking,
            TargetCombinedOdds = targetCombinedOdds,
            SafetyBias = safetyBias,
            ValueBias = valueBias,
            ReferencedContextMode = referencedContextMode,
            ActionDirective = actionDirective,
            EntityTerms = entityTerms,
            InterpretationNotes = interpretationNotes,
            NeedsSemanticFallback = needsSemanticFallback,
            FlexibleMix = flexibleMix,
            RandomSelection = randomSelection,
            RequireSameFixtureMarkets = requireSameFixtureMarkets,
            IsCatalogListing = isCatalogListing,
            UniqueFixtures = uniqueFixtures,
            ExcludeLeagues = excludeLeagues,
            MinOdds = minOdds,
            MaxOdds = maxOdds,
            MinConfidence = minConfidence,
            StartingStake = startingStake,
            TargetPayout = targetPayout,
            Currency = currency,
            RolloverDays = rolloverDays,
            SlipArchetype = slipArchetype,
            RequestedSlipCount = requestedSlipCount
        };

        return new AiChatParseResult
        {
            Request = SanitizeRequest(request, prompt, sessionState, intent)
        };
    }

    public static AiChatNormalizedRequest SanitizeRequest(
        AiChatNormalizedRequest request,
        string userPrompt,
        AiChatSessionState? sessionState,
        AiChatIntent defaultIntent)
    {
        var normalized = new AiChatNormalizedRequest
        {
            RawPrompt = string.IsNullOrWhiteSpace(request.RawPrompt) ? userPrompt.Trim() : request.RawPrompt.Trim(),
            Intent = request.Intent == default ? defaultIntent : request.Intent,
            RequestedTotalCount = ClampCount(request.RequestedTotalCount),
            Scope = NormalizeScope(request.Scope),
            BookableOnly = request.BookableOnly,
            WantsBooking = request.WantsBooking,
            TargetCombinedOdds = ClampTargetOdds(request.TargetCombinedOdds),
            SafetyBias = NormalizeSafetyBias(request.SafetyBias),
            ValueBias = request.ValueBias,
            ReferencedContextMode = string.IsNullOrWhiteSpace(request.ReferencedContextMode)
                ? ResolveReferencedContextMode(userPrompt.ToLowerInvariant(), sessionState)
                : request.ReferencedContextMode.Trim(),
            ActionDirective = NormalizeActionDirective(request.ActionDirective),
            InterpretationNotes = request.InterpretationNotes
                .Where(note => !string.IsNullOrWhiteSpace(note))
                .Select(note => note.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            NeedsSemanticFallback = request.NeedsSemanticFallback,
            FlexibleMix = request.FlexibleMix,
            RandomSelection = request.RandomSelection,
            UsedSemanticFallback = request.UsedSemanticFallback,
            ParsedByLlmRouter = request.ParsedByLlmRouter,
            RequireSameFixtureMarkets = request.RequireSameFixtureMarkets,
            IsCatalogListing = request.IsCatalogListing,
            UniqueFixtures = request.UniqueFixtures,
            IncludeLeagues = SanitizeLeagueFilters(request.IncludeLeagues),
            ExcludeLeagues = SanitizeLeagueFilters(request.ExcludeLeagues),
            KickoffAfterLocal = request.KickoffAfterLocal,
            KickoffBeforeLocal = request.KickoffBeforeLocal,
            MinOdds = ClampSingleLegOdds(request.MinOdds),
            MaxOdds = ClampSingleLegOdds(request.MaxOdds),
            MinConfidence = ClampMinConfidence(request.MinConfidence),
            StartingStake = ClampStake(request.StartingStake),
            TargetPayout = ClampStake(request.TargetPayout),
            Currency = NormalizeCurrency(request.Currency),
            RolloverDays = ClampRolloverDays(request.RolloverDays),
            SlipArchetype = NormalizeSlipArchetype(request.SlipArchetype),
            RequestedSlipCount = ClampSlipCount(request.RequestedSlipCount)
        };

        if (normalized.StartingStake.HasValue &&
            normalized.TargetPayout.HasValue &&
            normalized.TargetPayout.Value <= normalized.StartingStake.Value)
        {
            normalized.TargetPayout = null;
        }

        if (normalized.StartingStake.HasValue && normalized.TargetPayout.HasValue)
        {
            if (string.IsNullOrWhiteSpace(normalized.SlipArchetype))
            {
                normalized.SlipArchetype = "rollover_plan";
            }

            if (string.IsNullOrWhiteSpace(normalized.ActionDirective) ||
                string.Equals(normalized.ActionDirective, "target_odds", StringComparison.OrdinalIgnoreCase))
            {
                normalized.ActionDirective = "rollover_plan";
            }
        }

        if (string.Equals(normalized.SlipArchetype, "multi_tier_bundle", StringComparison.OrdinalIgnoreCase) &&
            !normalized.RequestedSlipCount.HasValue)
        {
            normalized.RequestedSlipCount = 3;
        }

        if (normalized.KickoffAfterLocal.HasValue &&
            normalized.KickoffBeforeLocal.HasValue &&
            normalized.KickoffAfterLocal.Value > normalized.KickoffBeforeLocal.Value)
        {
            normalized.KickoffBeforeLocal = null;
        }

        if (normalized.MinOdds.HasValue &&
            normalized.MaxOdds.HasValue &&
            normalized.MinOdds.Value > normalized.MaxOdds.Value)
        {
            (normalized.MinOdds, normalized.MaxOdds) = (normalized.MaxOdds, normalized.MinOdds);
        }

        normalized.RequestedMarkets = request.RequestedMarkets
            .Select(market => new AiChatRequestedMarket
            {
                PredictionCategory = NormalizeMarketCategory(market.PredictionCategory) ?? string.Empty,
                Count = ClampCount(market.Count),
                ExplicitCount = market.ExplicitCount
            })
            .Where(market => !string.IsNullOrWhiteSpace(market.PredictionCategory))
            .GroupBy(market => market.PredictionCategory, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var explicitCount = group.Any(item => item.ExplicitCount);
                var summedCount = group
                    .Where(item => item.Count.HasValue)
                    .Sum(item => item.Count!.Value);

                return new AiChatRequestedMarket
                {
                    PredictionCategory = group.Key,
                    Count = summedCount > 0 ? Math.Min(summedCount, MaxRequestedCandidates) : null,
                    ExplicitCount = explicitCount
                };
            })
            .ToList();

        normalized.RequestedFilters = request.RequestedFilters
            .Where(filter => !string.IsNullOrWhiteSpace(filter.Name) && !string.IsNullOrWhiteSpace(filter.Value))
            .Select(filter => new AiChatRequestedFilter
            {
                Name = filter.Name.Trim(),
                Value = filter.Value.Trim()
            })
            .ToList();

        normalized.EntityTerms = request.EntityTerms
            .Where(term => !string.IsNullOrWhiteSpace(term))
            .Select(term => term.Trim().ToLowerInvariant())
            .Where(term => !AiChatContextBuilder.IsGenericOrNearGenericToken(term))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalized.Intent is AiChatIntent.RecommendPicks or AiChatIntent.MixedMarketRecommendation ||
            normalized.RequireSameFixtureMarkets ||
            normalized.IsCatalogListing)
        {
            // Pick-list prompts talk about today's published card, not team lookups.
            // Leftover English (select, choose, winnable) must not become fixture filters.
            normalized.EntityTerms = [];
        }

        if (normalized.RequireSameFixtureMarkets && normalized.RequestedMarkets.Count < 2)
        {
            normalized.RequireSameFixtureMarkets = false;
        }

        if (normalized.RequireSameFixtureMarkets)
        {
            normalized.FlexibleMix = false;
            normalized.UniqueFixtures = false;
            foreach (var market in normalized.RequestedMarkets)
            {
                market.Count = null;
                market.ExplicitCount = false;
            }
        }
        else if (normalized.RequestedMarkets.Any(market => market.ExplicitCount && market.Count > 0))
        {
            var explicitSum = normalized.RequestedMarkets
                .Where(market => market.Count.HasValue)
                .Sum(market => market.Count!.Value);
            if (explicitSum > 0 && (!normalized.RequestedTotalCount.HasValue || normalized.RequestedTotalCount.Value < explicitSum))
            {
                normalized.RequestedTotalCount = Math.Min(explicitSum, MaxRequestedCandidates);
            }
        }

        if (normalized.Intent == AiChatIntent.RecommendPicks &&
            normalized.RequestedMarkets.Count > 1)
        {
            normalized.Intent = AiChatIntent.MixedMarketRecommendation;
        }

        if (normalized.Intent == AiChatIntent.MixedMarketRecommendation &&
            !normalized.RequireSameFixtureMarkets)
        {
            normalized.FlexibleMix = true;
        }

        if (normalized.Intent == AiChatIntent.ValueBetRequest)
        {
            normalized.ValueBias = true;
        }

        if (normalized.WantsBooking)
        {
            normalized.BookableOnly = true;
        }

        if (normalized.Intent is AiChatIntent.RecommendPicks or AiChatIntent.MixedMarketRecommendation &&
            string.Equals(normalized.Scope, "today", StringComparison.OrdinalIgnoreCase) &&
            !normalized.IsCatalogListing &&
            !request.RequestedFilters.Any(filter => filter.Name.Equals("bookableOnly", StringComparison.OrdinalIgnoreCase)))
        {
            normalized.BookableOnly = true;
        }

        if (normalized.IsCatalogListing &&
            !normalized.WantsBooking &&
            !request.RequestedFilters.Any(filter => filter.Name.Equals("bookableOnly", StringComparison.OrdinalIgnoreCase)))
        {
            normalized.BookableOnly = false;
            normalized.RequestedFilters = normalized.RequestedFilters
                .Where(filter => !filter.Name.Equals("bookableOnly", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        return normalized;
    }

    private static List<AiChatRequestedMarket> ExtractRequestedMarkets(string userPrompt)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
        {
            return [];
        }

        var requestedMarkets = new List<AiChatRequestedMarket>();
        foreach (Match match in ExplicitMarketCountRegex().Matches(userPrompt))
        {
            var rawMarket = match.Groups["market"].Success
                ? match.Groups["market"].Value
                : match.Groups["marketAfter"].Value;
            var category = NormalizeMarketCategory(rawMarket);
            if (category is null)
            {
                continue;
            }

            var rawCount = match.Groups["count"].Success
                ? match.Groups["count"].Value
                : match.Groups["countAfter"].Value;
            var resolvedCount = ResolveCount(rawCount);
            if (!resolvedCount.HasValue || resolvedCount <= 0)
            {
                continue;
            }

            var existing = requestedMarkets.FirstOrDefault(market =>
                string.Equals(market.PredictionCategory, category, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                requestedMarkets.Add(new AiChatRequestedMarket
                {
                    PredictionCategory = category,
                    Count = Math.Min(resolvedCount.Value, MaxRequestedCandidates),
                    ExplicitCount = true
                });
                continue;
            }

            existing.Count = Math.Min((existing.Count ?? 0) + resolvedCount.Value, MaxRequestedCandidates);
            existing.ExplicitCount = true;
        }

        return requestedMarkets;
    }

    private static int? ExtractRequestedTotalCount(string userPrompt)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
        {
            return null;
        }

        var totalMatch = TotalCountRegex().Match(userPrompt);
        if (totalMatch.Success)
        {
            return ClampCount(ResolveCount(totalMatch.Groups["count"].Value));
        }

        var pickMatch = GenericPickCountRegex().Match(userPrompt);
        if (pickMatch.Success)
        {
            return ClampCount(ResolveCount(pickMatch.Groups["count"].Value));
        }

        var ofTheBestMatch = OfTheBestCountRegex().Match(userPrompt);
        if (ofTheBestMatch.Success)
        {
            return ClampCount(ResolveCount(ofTheBestMatch.Groups["count"].Value));
        }

        var followUpMatch = CountFollowUpRegex().Match(userPrompt);
        if (followUpMatch.Success)
        {
            return ClampCount(ResolveCount(followUpMatch.Groups["count"].Value));
        }

        return null;
    }

    private static void ApplyCountFollowUpFromSession(
        string promptLower,
        AiChatSessionState? sessionState,
        ref int? requestedTotalCount,
        ref List<AiChatRequestedMarket> requestedMarkets,
        ref AiChatIntent intent,
        ref bool isCatalogListing,
        ref bool requireSameFixtureMarkets)
    {
        var lastRequest = sessionState?.LastNormalizedRequest;
        if (lastRequest is null)
        {
            return;
        }

        if (!CountFollowUpRegex().IsMatch(promptLower))
        {
            return;
        }

        // Pure count pushback ("I asked for 10") should refine the last market ask, not search teams.
        if (DetectMarketMentions(promptLower).Count > 0 || ExtractRequestedMarkets(promptLower).Count > 0)
        {
            return;
        }

        if (!requestedTotalCount.HasValue)
        {
            var match = CountFollowUpRegex().Match(promptLower);
            if (match.Success)
            {
                requestedTotalCount = ClampCount(ResolveCount(match.Groups["count"].Value));
            }
        }

        if (requestedMarkets.Count == 0 && lastRequest.RequestedMarkets.Count > 0)
        {
            requestedMarkets = lastRequest.RequestedMarkets
                .Select(market => new AiChatRequestedMarket
                {
                    PredictionCategory = market.PredictionCategory,
                    Count = null,
                    ExplicitCount = false
                })
                .ToList();
        }

        if (intent is AiChatIntent.RecommendPicks or AiChatIntent.MixedMarketRecommendation)
        {
            intent = lastRequest.Intent is AiChatIntent.MixedMarketRecommendation or AiChatIntent.RecommendPicks
                ? lastRequest.Intent
                : AiChatIntent.RecommendPicks;
        }

        // Count follow-ups want more selections from the last ask, not a fresh catalog listing.
        isCatalogListing = false;
        requireSameFixtureMarkets = lastRequest.RequireSameFixtureMarkets && requestedMarkets.Count >= 2;
    }

    private static AiChatIntent DetectIntent(
        string prompt,
        string promptLower,
        HashSet<string> tokens,
        IReadOnlyList<AiChatRequestedMarket> requestedMarkets,
        bool hasWorkingSlip,
        bool hasContextCandidates)
    {
        var mentionedMarketCount = requestedMarkets
            .Select(market => market.PredictionCategory)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        if (mentionedMarketCount == 0)
        {
            mentionedMarketCount = DetectMarketMentions(promptLower).Count;
        }

        if (AiChatContextBuilder.ContainsSecuritySensitiveTopic(promptLower))
        {
            return AiChatIntent.SecurityRefusal;
        }

        if (AiChatContextBuilder.IsWorkingSlipRefinementPrompt(promptLower, hasWorkingSlip))
        {
            return AiChatIntent.WorkingSlipRefinement;
        }

        if (AiChatContextBuilder.IsSettlementPrompt(promptLower, hasContextCandidates))
        {
            return AiChatIntent.SettlementExplanation;
        }

        if (IsLiveInPlayPrompt(promptLower))
        {
            return AiChatIntent.LiveInPlayRecommendation;
        }

        if (AiChatContextBuilder.IsAppHelpPrompt(promptLower, tokens))
        {
            return AiChatIntent.AppHelp;
        }

        if (IsValueBetRequestPrompt(promptLower))
        {
            return AiChatIntent.ValueBetRequest;
        }

        if (AiChatContextBuilder.IsMatchDiscussionPrompt(promptLower, hasWorkingSlip, hasContextCandidates))
        {
            return AiChatIntent.MatchDiscussion;
        }

        if (mentionedMarketCount > 1 ||
            ((promptLower.Contains("mixture", StringComparison.Ordinal) ||
              promptLower.Contains("across", StringComparison.Ordinal)) &&
             mentionedMarketCount != 1))
        {
            return AiChatIntent.MixedMarketRecommendation;
        }

        return AiChatIntent.RecommendPicks;
    }

    private static bool IsValueBetRequestPrompt(string promptLower)
    {
        if (string.IsNullOrWhiteSpace(promptLower))
        {
            return false;
        }

        if (promptLower.Contains("what is expected value", StringComparison.Ordinal) ||
            promptLower.Contains("what is ev", StringComparison.Ordinal) ||
            promptLower.Contains("explain ev", StringComparison.Ordinal) ||
            promptLower.Contains("what is clv", StringComparison.Ordinal) ||
            promptLower.Contains("what does clv mean", StringComparison.Ordinal))
        {
            return false;
        }

        return promptLower.Contains("highest ev", StringComparison.Ordinal) ||
               promptLower.Contains("best ev", StringComparison.Ordinal) ||
               promptLower.Contains("top ev", StringComparison.Ordinal) ||
               promptLower.Contains("highest expected value", StringComparison.Ordinal) ||
               promptLower.Contains("best value bets", StringComparison.Ordinal) ||
               promptLower.Contains("strong value picks", StringComparison.Ordinal) ||
               promptLower.Contains("most mispriced", StringComparison.Ordinal) ||
               promptLower.Contains("mispriced picks", StringComparison.Ordinal) ||
               promptLower.Contains("value-positive", StringComparison.Ordinal) ||
               promptLower.Contains("statistical edge", StringComparison.Ordinal) ||
               promptLower.Contains("highest edge", StringComparison.Ordinal);
    }

    private static bool IsLiveInPlayPrompt(string promptLower)
    {
        if (string.IsNullOrWhiteSpace(promptLower))
        {
            return false;
        }

        if (promptLower.Contains("what does live mean", StringComparison.Ordinal) ||
            promptLower.Contains("what is live", StringComparison.Ordinal) ||
            promptLower.Contains("explain live", StringComparison.Ordinal) ||
            promptLower.Contains("how does live work", StringComparison.Ordinal))
        {
            return false;
        }

        if (promptLower.Contains("inplay", StringComparison.Ordinal) ||
            promptLower.Contains("in-play", StringComparison.Ordinal) ||
            promptLower.Contains("in play", StringComparison.Ordinal) ||
            promptLower.Contains("inplays", StringComparison.Ordinal))
        {
            return true;
        }

        if (promptLower.Contains("playing now", StringComparison.Ordinal) ||
            promptLower.Contains("currently playing", StringComparison.Ordinal) ||
            promptLower.Contains("ongoing match", StringComparison.Ordinal) ||
            promptLower.Contains("ongoing game", StringComparison.Ordinal) ||
            promptLower.Contains("ongoing fixture", StringComparison.Ordinal))
        {
            return true;
        }

        if (promptLower.Contains("live", StringComparison.Ordinal))
        {
            if (promptLower.Contains("game", StringComparison.Ordinal) ||
                promptLower.Contains("match", StringComparison.Ordinal) ||
                promptLower.Contains("fixture", StringComparison.Ordinal) ||
                promptLower.Contains("pick", StringComparison.Ordinal) ||
                promptLower.Contains("bet", StringComparison.Ordinal) ||
                promptLower.Contains("score", StringComparison.Ordinal) ||
                promptLower.Contains("now", StringComparison.Ordinal) ||
                promptLower.Contains("today", StringComparison.Ordinal) ||
                promptLower.Contains("predict", StringComparison.Ordinal) ||
                promptLower.Contains("look", StringComparison.Ordinal) ||
                promptLower.Contains("what", StringComparison.Ordinal) ||
                promptLower.Contains("which", StringComparison.Ordinal) ||
                promptLower.Contains("any", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string DetermineScope(
        string promptLower,
        HashSet<string> tokens,
        AiChatIntent intent,
        bool isRolloverIntent,
        bool isCatalogListing)
    {
        if (intent == AiChatIntent.LiveInPlayRecommendation)
        {
            return "live";
        }

        if (promptLower.Contains("yesterday", StringComparison.Ordinal))
        {
            return "yesterday";
        }

        if (promptLower.Contains("tomorrow", StringComparison.Ordinal))
        {
            return "tomorrow";
        }

        if (promptLower.Contains("weekend", StringComparison.Ordinal))
        {
            return "weekend";
        }

        if (intent == AiChatIntent.SettlementExplanation)
        {
            return "recent_finished";
        }

        if (intent is AiChatIntent.RecommendPicks or AiChatIntent.MixedMarketRecommendation or AiChatIntent.ValueBetRequest ||
            isRolloverIntent ||
            isCatalogListing)
        {
            return "today";
        }

        if (tokens.Contains("today"))
        {
            return "today";
        }

        return "recent_window";
    }

    private static bool DetermineBookableOnly(
        AiChatIntent intent,
        string scope,
        bool isCatalogListing,
        bool wantsBooking)
    {
        if (wantsBooking)
        {
            return true;
        }

        if (isCatalogListing)
        {
            return false;
        }

        return intent is AiChatIntent.RecommendPicks or AiChatIntent.MixedMarketRecommendation or AiChatIntent.ValueBetRequest &&
               (string.Equals(scope, "today", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(scope, "tomorrow", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(scope, "weekend", StringComparison.OrdinalIgnoreCase));
    }

    private static string DetectActionDirective(
        string promptLower,
        bool wantsBooking,
        bool isRolloverIntent,
        double? targetCombinedOdds,
        bool isBankrollRollover = false,
        string slipArchetype = "")
    {
        if (promptLower.Contains("swap", StringComparison.Ordinal) && promptLower.Contains("draw", StringComparison.Ordinal))
        {
            return "swap_draw_out";
        }

        if (promptLower.Contains("remove", StringComparison.Ordinal) || promptLower.Contains("weakest", StringComparison.Ordinal))
        {
            return "remove_weakest";
        }

        if (promptLower.Contains("riskiest", StringComparison.Ordinal))
        {
            return "show_riskiest";
        }

        if (promptLower.Contains("safer", StringComparison.Ordinal))
        {
            return "make_safer";
        }

        if (isBankrollRollover || string.Equals(slipArchetype, "rollover_plan", StringComparison.OrdinalIgnoreCase))
        {
            return "rollover_plan";
        }

        if (string.Equals(slipArchetype, "multi_tier_bundle", StringComparison.OrdinalIgnoreCase))
        {
            return "curated_slips";
        }

        if (targetCombinedOdds.HasValue || isRolloverIntent || promptLower.Contains("odds", StringComparison.Ordinal))
        {
            return "target_odds";
        }

        if (wantsBooking)
        {
            return "book";
        }

        return string.Empty;
    }

    private static List<AiChatRequestedFilter> BuildRequestedFilters(
        string scope,
        bool bookableOnly,
        string safetyBias,
        bool valueBias,
        bool wantsBooking)
    {
        var filters = new List<AiChatRequestedFilter>
        {
            new() { Name = "scope", Value = scope }
        };

        if (bookableOnly)
        {
            filters.Add(new AiChatRequestedFilter { Name = "bookableOnly", Value = "true" });
        }

        if (!string.IsNullOrWhiteSpace(safetyBias))
        {
            filters.Add(new AiChatRequestedFilter { Name = "safetyBias", Value = safetyBias });
        }

        if (valueBias)
        {
            filters.Add(new AiChatRequestedFilter { Name = "valueBias", Value = "true" });
        }

        if (wantsBooking)
        {
            filters.Add(new AiChatRequestedFilter { Name = "wantsBooking", Value = "true" });
        }

        return filters;
    }

    private static List<string> BuildInterpretationNotes(
        string promptLower,
        IReadOnlyList<AiChatRequestedMarket> requestedMarkets,
        int? requestedTotalCount,
        double? targetCombinedOdds,
        string scope,
        bool randomSelection,
        bool requireSameFixtureMarkets,
        bool isCatalogListing)
    {
        var notes = new List<string>();

        foreach (var quantityWord in QuantityWordCounts.Keys)
        {
            if (promptLower.Contains(quantityWord, StringComparison.Ordinal))
            {
                notes.Add($"Interpreted '{quantityWord}' as {QuantityWordCounts[quantityWord]}.");
            }
        }

        if (requireSameFixtureMarkets && requestedMarkets.Count > 1)
        {
            var marketNames = string.Join(" + ", requestedMarkets.Select(market => market.DisplayName));
            notes.Add($"Interpreted this as same-fixture doubles: fixtures published under {marketNames}.");
        }
        else if (requestedMarkets.Count > 1 && requestedTotalCount.HasValue && !requestedMarkets.Any(market => market.ExplicitCount))
        {
            notes.Add($"Interpreted this as a mixed-market request for {requestedTotalCount.Value} total picks across the named markets.");
        }

        if (isCatalogListing)
        {
            notes.Add("Interpreted this as a catalog listing question about published predictions.");
        }

        if (targetCombinedOdds.HasValue)
        {
            notes.Add($"Interpreted the target combined odds as {targetCombinedOdds.Value:0.##}.");
        }

        if (randomSelection)
        {
            notes.Add("Interpreted this as a random pick request, so selections should come from the eligible pool instead of only the top-ranked picks.");
        }

        if (requestedMarkets.Count > 0 && !requireSameFixtureMarkets)
        {
            var scopeLabel = string.Equals(scope, "today", StringComparison.OrdinalIgnoreCase)
                ? "today's published card"
                : scope.Replace('_', ' ');

            if (requestedMarkets.Any(market => market.Count.HasValue))
            {
                var summary = string.Join(
                    ", ",
                    requestedMarkets.Select(market => $"{market.Count ?? 0} {market.DisplayName}"));
                if (!string.IsNullOrWhiteSpace(summary))
                {
                    notes.Add($"Interpreted request as: {summary} picks from {scopeLabel}.");
                }
            }
            else if (requestedTotalCount.HasValue)
            {
                var summary = string.Join(", ", requestedMarkets.Select(market => market.DisplayName));
                notes.Add($"Interpreted request as a {requestedTotalCount.Value}-pick mix across {summary} from {scopeLabel}.");
            }
        }

        return notes;
    }

    private static List<string> ExtractEntityTerms(
        string prompt,
        IReadOnlyList<AiChatRequestedMarket> requestedMarkets,
        AiChatIntent intent,
        bool requireSameFixtureMarkets,
        bool isCatalogListing)
    {
        if (intent is AiChatIntent.SecurityRefusal or
            AiChatIntent.AppHelp or
            AiChatIntent.SettlementExplanation or
            AiChatIntent.ValueBetRequest or
            AiChatIntent.RecommendPicks or
            AiChatIntent.MixedMarketRecommendation or
            AiChatIntent.WorkingSlipRefinement)
        {
            return [];
        }

        if (requireSameFixtureMarkets || isCatalogListing || AiChatContextBuilder.MentionsBookingIntent(prompt))
        {
            return [];
        }

        var tokens = AiChatContextBuilder.ExtractSpecificTokens(prompt)
            .Where(token => !QuantityWords.Contains(token))
            .Where(token => !AiChatContextBuilder.IsGenericOrNearGenericToken(token))
            .Where(token => !requestedMarkets.Any(market =>
                string.Equals(market.PredictionCategory, NormalizeMarketCategory(token), StringComparison.OrdinalIgnoreCase)))
            .ToList();

        return tokens;
    }

    private static bool DetectFlexibleMix(string promptLower, IReadOnlyList<AiChatRequestedMarket> requestedMarkets)
    {
        return requestedMarkets.Count > 1 &&
               (promptLower.Contains("mix", StringComparison.Ordinal) ||
                promptLower.Contains("mixture", StringComparison.Ordinal) ||
                promptLower.Contains("across", StringComparison.Ordinal) ||
                promptLower.Contains("combination", StringComparison.Ordinal) ||
                promptLower.Contains("combo", StringComparison.Ordinal));
    }

    private static bool DetectRandomSelection(string promptLower)
    {
        return !string.IsNullOrWhiteSpace(promptLower) &&
               (promptLower.Contains("random", StringComparison.Ordinal) ||
                promptLower.Contains("randomly", StringComparison.Ordinal) ||
                promptLower.Contains("at random", StringComparison.Ordinal));
    }

    private static bool DetermineNeedsSemanticFallback(
        string promptLower,
        AiChatIntent intent,
        IReadOnlyList<AiChatRequestedMarket> requestedMarkets,
        int? requestedTotalCount,
        IReadOnlyList<string> entityTerms,
        double? targetCombinedOdds,
        bool hasWorkingSlip,
        bool hasContextCandidates,
        bool requireSameFixtureMarkets,
        bool isCatalogListing)
    {
        if (intent is AiChatIntent.SecurityRefusal or AiChatIntent.AppHelp or AiChatIntent.SettlementExplanation or AiChatIntent.LiveInPlayRecommendation)
        {
            return false;
        }

        if (intent == AiChatIntent.WorkingSlipRefinement && hasWorkingSlip)
        {
            return false;
        }

        if (intent == AiChatIntent.MatchDiscussion && (entityTerms.Count > 0 || hasContextCandidates))
        {
            return false;
        }

        if (requireSameFixtureMarkets && requestedMarkets.Count >= 2)
        {
            return false;
        }

        var ambiguousCapabilityWording =
            promptLower.Contains("across", StringComparison.Ordinal) ||
            promptLower.Contains("banker", StringComparison.Ordinal) ||
            promptLower.Contains("coupon", StringComparison.Ordinal) ||
            promptLower.Contains("sort me", StringComparison.Ordinal) ||
            promptLower.Contains("line me up", StringComparison.Ordinal) ||
            promptLower.Contains("marked as", StringComparison.Ordinal) ||
            promptLower.Contains("listed as", StringComparison.Ordinal) ||
            promptLower.Contains("also listed", StringComparison.Ordinal) ||
            promptLower.Contains("under both", StringComparison.Ordinal);

        if (ambiguousCapabilityWording &&
            intent is AiChatIntent.RecommendPicks or AiChatIntent.MixedMarketRecommendation or AiChatIntent.ValueBetRequest)
        {
            // Same-fixture cues without resolved markets still need semantic help.
            if (requestedMarkets.Count < 2)
            {
                return true;
            }
        }

        if (isCatalogListing && requestedMarkets.Count == 0 && !requestedTotalCount.HasValue)
        {
            return true;
        }

        if (requestedMarkets.Count > 0 || requestedTotalCount.HasValue || targetCombinedOdds.HasValue)
        {
            return false;
        }

        return ambiguousCapabilityWording ||
               QuantityWords.Any(quantityWord => promptLower.Contains(quantityWord, StringComparison.Ordinal));
    }

    private static bool DetectCatalogListing(
        string promptLower,
        HashSet<string> tokens,
        bool wantsBooking,
        bool isRolloverIntent,
        int mentionedMarketCount)
    {
        if (isRolloverIntent)
        {
            return false;
        }

        var recommendAdvice =
            promptLower.Contains("should i pick", StringComparison.Ordinal) ||
            promptLower.Contains("i should pick", StringComparison.Ordinal) ||
            promptLower.Contains("should i go", StringComparison.Ordinal) ||
            promptLower.Contains("what do you think", StringComparison.Ordinal) ||
            promptLower.Contains("do you think i should", StringComparison.Ordinal) ||
            promptLower.Contains("recommend", StringComparison.Ordinal) ||
            promptLower.Contains("suggest", StringComparison.Ordinal) ||
            (promptLower.Contains("give me", StringComparison.Ordinal) &&
             (tokens.Contains("pick") || tokens.Contains("picks") || tokens.Contains("strong")));

        if (recommendAdvice &&
            !promptLower.Contains("marked as", StringComparison.Ordinal) &&
            !promptLower.Contains("listed as", StringComparison.Ordinal))
        {
            return false;
        }

        if (promptLower.Contains("marked as", StringComparison.Ordinal) ||
            promptLower.Contains("listed as", StringComparison.Ordinal) ||
            promptLower.Contains("are listed", StringComparison.Ordinal) ||
            promptLower.Contains("which predictions", StringComparison.Ordinal) ||
            promptLower.Contains("which matches", StringComparison.Ordinal) ||
            promptLower.Contains("which fixtures", StringComparison.Ordinal) ||
            promptLower.Contains("are there", StringComparison.Ordinal) ||
            promptLower.Contains("also listed", StringComparison.Ordinal) ||
            promptLower.Contains("under both", StringComparison.Ordinal) ||
            (promptLower.Contains("which ", StringComparison.Ordinal) &&
             mentionedMarketCount >= 2 &&
             (promptLower.Contains("both", StringComparison.Ordinal) ||
              promptLower.Contains("listed", StringComparison.Ordinal) ||
              promptLower.Contains("marked", StringComparison.Ordinal))))
        {
            return true;
        }

        var hasListingVerb =
            promptLower.Contains("show me", StringComparison.Ordinal) ||
            promptLower.Contains("list ", StringComparison.Ordinal) ||
            promptLower.Contains("listed ", StringComparison.Ordinal) ||
            promptLower.StartsWith("list", StringComparison.Ordinal) ||
            promptLower.Contains("find ", StringComparison.Ordinal) ||
            promptLower.Contains("any ", StringComparison.Ordinal) ||
            promptLower.StartsWith("any ", StringComparison.Ordinal);

        if (hasListingVerb && mentionedMarketCount > 0)
        {
            return true;
        }

        return wantsBooking &&
               (promptLower.Contains("both", StringComparison.Ordinal) ||
                promptLower.Contains("marked", StringComparison.Ordinal));
    }

    private static bool DetectRequireSameFixtureMarkets(
        string promptLower,
        IReadOnlyList<AiChatRequestedMarket> requestedMarkets,
        IReadOnlyList<string> marketMentions,
        bool hasExplicitMarketCounts,
        bool isCatalogListing)
    {
        var marketCount = requestedMarkets
            .Select(market => market.PredictionCategory)
            .Concat(marketMentions)
            .Where(category => !string.IsNullOrWhiteSpace(category))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        if (marketCount < 2)
        {
            return false;
        }

        if (hasExplicitMarketCounts)
        {
            return false;
        }

        if (promptLower.Contains("mixture", StringComparison.Ordinal) ||
            promptLower.Contains("mix of", StringComparison.Ordinal) ||
            promptLower.Contains("across", StringComparison.Ordinal) ||
            promptLower.Contains("combination", StringComparison.Ordinal) ||
            promptLower.Contains("combo", StringComparison.Ordinal))
        {
            return false;
        }

        var hasIntersectionCue =
            promptLower.Contains("marked as", StringComparison.Ordinal) ||
            promptLower.Contains("listed as", StringComparison.Ordinal) ||
            promptLower.Contains("are listed", StringComparison.Ordinal) ||
            promptLower.Contains("both", StringComparison.Ordinal) ||
            promptLower.Contains("also listed", StringComparison.Ordinal) ||
            promptLower.Contains("under both", StringComparison.Ordinal) ||
            promptLower.Contains("as well", StringComparison.Ordinal) ||
            promptLower.Contains("same match", StringComparison.Ordinal) ||
            promptLower.Contains("same fixture", StringComparison.Ordinal) ||
            promptLower.Contains("same game", StringComparison.Ordinal);

        if (hasIntersectionCue)
        {
            return true;
        }

        return isCatalogListing && SameFixtureMarketPairRegex().IsMatch(promptLower);
    }

    private static List<string> DetectMarketMentions(string promptLower)
    {
        var markets = new List<string>();
        foreach (Match match in MarketMentionRegex().Matches(promptLower))
        {
            var category = NormalizeMarketCategory(match.Value);
            if (category is not null && !markets.Contains(category, StringComparer.OrdinalIgnoreCase))
            {
                markets.Add(category);
            }
        }

        return markets;
    }

    private static string ResolveReferencedContextMode(string promptLower, AiChatSessionState? sessionState)
    {
        if (string.IsNullOrWhiteSpace(promptLower))
        {
            return sessionState?.LastIntent ?? string.Empty;
        }

        var mentionsContext = promptLower.Contains("this", StringComparison.Ordinal) ||
                              promptLower.Contains("that", StringComparison.Ordinal) ||
                              promptLower.Contains("these", StringComparison.Ordinal) ||
                              promptLower.Contains("them", StringComparison.Ordinal) ||
                              promptLower.Contains("those", StringComparison.Ordinal) ||
                              promptLower.Contains("last", StringComparison.Ordinal) ||
                              promptLower.Contains("previous", StringComparison.Ordinal);

        return mentionsContext ? sessionState?.LastIntent ?? string.Empty : string.Empty;
    }

    private static string DetectSafetyBias(string promptLower)
    {
        if (promptLower.Contains("safe", StringComparison.Ordinal) ||
            promptLower.Contains("safer", StringComparison.Ordinal) ||
            promptLower.Contains("banker", StringComparison.Ordinal) ||
            promptLower.Contains("bankers", StringComparison.Ordinal))
        {
            return "safer";
        }

        if (promptLower.Contains("strong", StringComparison.Ordinal) ||
            promptLower.Contains("stronger", StringComparison.Ordinal) ||
            promptLower.Contains("best", StringComparison.Ordinal) ||
            promptLower.Contains("top", StringComparison.Ordinal))
        {
            return "strong";
        }

        return string.Empty;
    }

    private static bool DetectValueBias(string promptLower, AiChatIntent intent)
    {
        return intent == AiChatIntent.ValueBetRequest ||
               promptLower.Contains("value", StringComparison.Ordinal) ||
               promptLower.Contains("mispriced", StringComparison.Ordinal) ||
               promptLower.Contains("ev", StringComparison.Ordinal);
    }

    private static bool MentionsBookingIntent(string promptLower) =>
        AiChatContextBuilder.MentionsBookingIntent(promptLower);

    private static string NormalizeScope(string scope)
    {
        var normalized = (scope ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "live" => "live",
            "today" => "today",
            "tomorrow" => "tomorrow",
            "weekend" => "weekend",
            "yesterday" => "yesterday",
            "recent_finished" => "recent_finished",
            "recent" => "recent_window",
            "recent_window" => "recent_window",
            _ => "today"
        };
    }

    private static string NormalizeSafetyBias(string safetyBias)
    {
        var normalized = (safetyBias ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "safe" => "safer",
            "safer" => "safer",
            "strong" => "strong",
            "stronger" => "strong",
            "best" => "strong",
            "top" => "strong",
            _ => string.Empty
        };
    }

    private static string NormalizeActionDirective(string actionDirective)
    {
        var normalized = (actionDirective ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "swap_draw_out" => normalized,
            "remove_weakest" => normalized,
            "show_riskiest" => normalized,
            "make_safer" => normalized,
            "target_odds" => normalized,
            "rollover_plan" => normalized,
            "curated_slips" => normalized,
            "book" => normalized,
            _ => string.Empty
        };
    }

    private static string? NormalizeMarketCategory(string rawMarket)
    {
        var normalized = (rawMarket ?? string.Empty).Trim().ToLowerInvariant().Replace(" ", string.Empty);

        if (normalized.Contains("btts") ||
            normalized.Contains("bothteamstoscore") ||
            normalized.Contains("bothteamsscore") ||
            normalized.Contains("goalgoal") ||
            normalized == "bts" ||
            normalized == "gg")
        {
            return "BothTeamsScore";
        }

        if (normalized.Contains("over0.5ht") ||
            normalized.Contains("over05ht") ||
            normalized.Contains("o0.5ht") ||
            normalized.Contains("1sthalf") ||
            normalized.Contains("firsthalf") ||
            normalized.Contains("halftimegoal") ||
            normalized.Contains("1hover0.5") ||
            normalized.Contains("htover0.5"))
        {
            return "Over0.5HT";
        }

        if (normalized.Contains("over1") || normalized.Contains("o1.5") || normalized == "o15")
        {
            return "Over1.5Goals";
        }

        if (normalized.Contains("over2") || normalized == "overs" || normalized == "over")
        {
            return "Over2.5Goals";
        }

        if (normalized.Contains("under2") || normalized == "unders" || normalized == "under")
        {
            return "Under2.5Goals";
        }

        if (normalized.Contains("doublechance") ||
            normalized == "1x" ||
            normalized == "x2" ||
            normalized == "12" ||
            normalized == "dc")
        {
            return "DoubleChance";
        }

        if (normalized.Contains("draw"))
        {
            return "Draw";
        }

        if (normalized.Contains("straightwin") ||
            normalized.Contains("straightwins") ||
            normalized.Contains("1x2") ||
            normalized.Contains("homewin") ||
            normalized.Contains("awaywin") ||
            normalized == "win" ||
            normalized == "wins" ||
            normalized == "straights")
        {
            return "StraightWin";
        }

        return null;
    }

    private static int? ResolveCount(string rawCount)
    {
        if (string.IsNullOrWhiteSpace(rawCount))
        {
            return null;
        }

        var normalized = rawCount.Trim().ToLowerInvariant();
        if (QuantityWordCounts.TryGetValue(normalized, out var quantityWordCount))
        {
            return quantityWordCount;
        }

        return int.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out var numericCount)
            ? numericCount
            : null;
    }

    private static int? ClampCount(int? count)
    {
        if (!count.HasValue || count.Value <= 0)
        {
            return null;
        }

        return Math.Min(count.Value, MaxRequestedCandidates);
    }

    private static double? ClampTargetOdds(double? targetCombinedOdds)
    {
        if (!targetCombinedOdds.HasValue || targetCombinedOdds < 1.05 || targetCombinedOdds > 100d)
        {
            return null;
        }

        return Math.Round(targetCombinedOdds.Value, 2);
    }

    private static double? ClampSingleLegOdds(double? odds)
    {
        if (!odds.HasValue || double.IsNaN(odds.Value) || double.IsInfinity(odds.Value) || odds.Value < 1.01 || odds.Value > 100d)
        {
            return null;
        }

        return Math.Round(odds.Value, 2);
    }

    private static double? ClampMinConfidence(double? confidence)
    {
        if (!confidence.HasValue || double.IsNaN(confidence.Value) || double.IsInfinity(confidence.Value) || confidence.Value <= 0d)
        {
            return null;
        }

        var normalized = confidence.Value > 1d && confidence.Value <= 100d
            ? confidence.Value / 100d
            : confidence.Value;
        if (normalized < 0.05 || normalized > 0.99)
        {
            return null;
        }

        return Math.Round(normalized, 4);
    }

    private static List<string> SanitizeLeagueFilters(IEnumerable<string>? leagues)
    {
        if (leagues is null)
        {
            return [];
        }

        return leagues
            .Where(league => !string.IsNullOrWhiteSpace(league))
            .Select(league => league.Trim())
            .Where(league => league.Length is >= 2 and <= 80)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();
    }

    private static int? ExtractEachMarketCount(string userPrompt)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
        {
            return null;
        }

        var match = EachMarketCountRegex().Match(userPrompt);
        if (!match.Success)
        {
            return null;
        }

        return ClampCount(ResolveCount(match.Groups["count"].Value));
    }

    private static bool DetectUniqueFixtures(string promptLower, bool requireSameFixtureMarkets)
    {
        if (requireSameFixtureMarkets)
        {
            return false;
        }

        if (promptLower.Contains("allow duplicate", StringComparison.Ordinal) ||
            promptLower.Contains("duplicates allowed", StringComparison.Ordinal) ||
            promptLower.Contains("allow repeat", StringComparison.Ordinal) ||
            promptLower.Contains("can repeat matches", StringComparison.Ordinal) ||
            promptLower.Contains("same match twice", StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }

    private static List<string> ExtractExcludedLeagues(string userPrompt)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
        {
            return [];
        }

        var excluded = new List<string>();
        foreach (Match match in ExcludeLeagueRegex().Matches(userPrompt))
        {
            var league = match.Groups["league"].Value.Trim().TrimEnd(',', '.', ';', '!', '?');
            if (league.Length >= 3 && !excluded.Contains(league, StringComparer.OrdinalIgnoreCase))
            {
                excluded.Add(league);
            }
        }

        return excluded;
    }

    private static (double? MinOdds, double? MaxOdds) ExtractDeterministicOddsBounds(string userPrompt, bool hasRolloverTarget)
    {
        if (string.IsNullOrWhiteSpace(userPrompt) || hasRolloverTarget)
        {
            return (null, null);
        }

        double? minOdds = null;
        double? maxOdds = null;

        var maxMatch = MaxOddsRegex().Match(userPrompt);
        if (maxMatch.Success &&
            double.TryParse(maxMatch.Groups["odds"].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsedMax))
        {
            maxOdds = ClampSingleLegOdds(parsedMax);
        }

        var minMatch = MinOddsRegex().Match(userPrompt);
        if (minMatch.Success &&
            double.TryParse(minMatch.Groups["odds"].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsedMin))
        {
            minOdds = ClampSingleLegOdds(parsedMin);
        }

        return (minOdds, maxOdds);
    }

    private static double? ExtractDeterministicMinConfidence(string userPrompt)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
        {
            return null;
        }

        var match = MinConfidenceRegex().Match(userPrompt);
        if (!match.Success)
        {
            return null;
        }

        return double.TryParse(match.Groups["pct"].Value.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
            ? ClampMinConfidence(parsed)
            : null;
    }

    private static decimal? ClampStake(decimal? value)
    {
        if (!value.HasValue || value.Value <= 0m || value.Value > 1_000_000_000m)
        {
            return null;
        }

        return Math.Round(value.Value, 2);
    }

    private static int? ClampRolloverDays(int? days)
    {
        if (!days.HasValue || days.Value < 2)
        {
            return null;
        }

        return Math.Clamp(days.Value, 2, 30);
    }

    private static int? ClampSlipCount(int? count)
    {
        if (!count.HasValue || count.Value <= 0)
        {
            return null;
        }

        return Math.Clamp(count.Value, 1, 4);
    }

    private static string NormalizeCurrency(string? currency)
    {
        var normalized = (currency ?? string.Empty).Trim().ToUpperInvariant();
        return normalized switch
        {
            "N" or "₦" or "NGN" or "NAIRA" => "NGN",
            "$" or "USD" or "DOLLAR" or "DOLLARS" => "USD",
            "£" or "GBP" or "POUND" or "POUNDS" => "GBP",
            "€" or "EUR" or "EURO" or "EUROS" => "EUR",
            "GHS" or "₵" => "GHS",
            "KES" or "KSH" => "KES",
            "ZAR" => "ZAR",
            _ => string.Empty
        };
    }

    private static string NormalizeSlipArchetype(string? archetype)
    {
        var normalized = (archetype ?? string.Empty).Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');
        return normalized switch
        {
            "rollover" or "rollover_plan" or "rollover_challenge" => "rollover_plan",
            "banker" or "safe" or "safe_banker" => "safe_banker",
            "balanced" or "balanced_acca" or "acca" or "accumulator" => "balanced_acca",
            "value" or "value_slip" or "ev" => "value_slip",
            "high_odds" or "highodds" or "longshot" or "aggressive" or "risky" => "high_odds",
            "multi_tier" or "multi_tier_bundle" or "multi_slip" or "multiple_slips" or "bundle" => "multi_tier_bundle",
            _ => string.Empty
        };
    }

    private static (decimal? StartingStake, decimal? TargetPayout, string Currency) ExtractBankrollGoal(
        string userPrompt,
        AiChatSessionState? sessionState)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
        {
            return (null, null, string.Empty);
        }

        var match = BankrollGoalRegex().Match(userPrompt);
        if (match.Success)
        {
            var startVal = ParseMoneyAmount(match.Groups["start"].Value, match.Groups["startSuffix"].Value);
            var targetVal = ParseMoneyAmount(match.Groups["target"].Value, match.Groups["targetSuffix"].Value);
            var rawCurrency = !string.IsNullOrWhiteSpace(match.Groups["cur1"].Value)
                ? match.Groups["cur1"].Value
                : match.Groups["cur2"].Value;
            var hasExplicitCurrency = !string.IsNullOrWhiteSpace(rawCurrency) ||
                                      userPrompt.Contains("naira", StringComparison.OrdinalIgnoreCase);
            var hasBankrollCue = userPrompt.Contains("rollover", StringComparison.OrdinalIgnoreCase) ||
                                 userPrompt.Contains("roll over", StringComparison.OrdinalIgnoreCase) ||
                                 userPrompt.Contains("bankroll", StringComparison.OrdinalIgnoreCase) ||
                                 userPrompt.Contains("turn", StringComparison.OrdinalIgnoreCase) ||
                                 userPrompt.Contains("stake", StringComparison.OrdinalIgnoreCase);

            if (startVal.HasValue && targetVal.HasValue && targetVal.Value > startVal.Value &&
                (hasExplicitCurrency || (hasBankrollCue && targetVal.Value >= 50m)))
            {
                var currency = NormalizeCurrency(rawCurrency);
                if (string.IsNullOrWhiteSpace(currency) && userPrompt.Contains("naira", StringComparison.OrdinalIgnoreCase))
                {
                    currency = "NGN";
                }

                return (startVal, targetVal, string.IsNullOrWhiteSpace(currency) ? "NGN" : currency);
            }
        }

        if (sessionState?.ActiveRolloverPlan is { } activePlan &&
            (userPrompt.Contains("day", StringComparison.OrdinalIgnoreCase) ||
             userPrompt.Contains("rollover", StringComparison.OrdinalIgnoreCase) ||
             userPrompt.Contains("safer version", StringComparison.OrdinalIgnoreCase) ||
             userPrompt.Contains("safer pace", StringComparison.OrdinalIgnoreCase)))
        {
            var days = ExtractRolloverDays(userPrompt);
            if (days.HasValue || userPrompt.Contains("safer pace", StringComparison.OrdinalIgnoreCase) || userPrompt.Contains("safer version", StringComparison.OrdinalIgnoreCase))
            {
                return (activePlan.StartingStake, activePlan.TargetPayout, activePlan.CurrencyCode);
            }
        }

        return (null, null, string.Empty);
    }

    private static decimal? ParseMoneyAmount(string rawNumber, string suffix)
    {
        if (string.IsNullOrWhiteSpace(rawNumber))
        {
            return null;
        }

        var cleaned = rawNumber.Replace(",", string.Empty).Trim();
        if (!decimal.TryParse(cleaned, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0m)
        {
            return null;
        }

        var multiplier = suffix.Trim().ToLowerInvariant() switch
        {
            "k" => 1_000m,
            "m" => 1_000_000m,
            _ => 1m
        };

        return ClampStake(parsed * multiplier);
    }

    private static int? ExtractRolloverDays(string userPrompt)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
        {
            return null;
        }

        var match = RolloverDaysRegex().Match(userPrompt);
        if (!match.Success)
        {
            return null;
        }

        return int.TryParse(match.Groups["days"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var days)
            ? ClampRolloverDays(days)
            : null;
    }

    private static int? ExtractRequestedSlipCount(string promptLower)
    {
        if (string.IsNullOrWhiteSpace(promptLower))
        {
            return null;
        }

        var match = MultiSlipCountRegex().Match(promptLower);
        if (match.Success &&
            int.TryParse(match.Groups["count"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) &&
            count >= 2)
        {
            return ClampSlipCount(count);
        }

        if (promptLower.Contains("different slips", StringComparison.Ordinal) ||
            promptLower.Contains("multiple slips", StringComparison.Ordinal) ||
            promptLower.Contains("types of slips", StringComparison.Ordinal) ||
            promptLower.Contains("type of slips", StringComparison.Ordinal) ||
            (promptLower.Contains("safe", StringComparison.Ordinal) &&
             promptLower.Contains("balanced", StringComparison.Ordinal) &&
             (promptLower.Contains("risky", StringComparison.Ordinal) || promptLower.Contains("high", StringComparison.Ordinal) || promptLower.Contains("value", StringComparison.Ordinal))))
        {
            return 3;
        }

        return null;
    }

    private static string DetectSlipArchetype(
        string promptLower,
        bool isBankrollRollover,
        bool isRolloverIntent,
        int? requestedSlipCount,
        string safetyBias,
        bool valueBias,
        double? targetCombinedOdds)
    {
        if (isBankrollRollover)
        {
            return "rollover_plan";
        }

        if (requestedSlipCount is >= 2)
        {
            return "multi_tier_bundle";
        }

        if (isRolloverIntent && targetCombinedOdds.HasValue)
        {
            return "safe_banker";
        }

        if (promptLower.Contains("longshot", StringComparison.Ordinal) ||
            promptLower.Contains("high odds", StringComparison.Ordinal) ||
            promptLower.Contains("high-odds", StringComparison.Ordinal) ||
            promptLower.Contains("aggressive", StringComparison.Ordinal) ||
            targetCombinedOdds is >= 8.0)
        {
            return "high_odds";
        }

        if (valueBias && (promptLower.Contains("slip", StringComparison.Ordinal) || promptLower.Contains("acca", StringComparison.Ordinal)))
        {
            return "value_slip";
        }

        if (string.Equals(safetyBias, "safer", StringComparison.OrdinalIgnoreCase) &&
            (promptLower.Contains("slip", StringComparison.Ordinal) || promptLower.Contains("banker", StringComparison.Ordinal)))
        {
            return "safe_banker";
        }

        if (promptLower.Contains("accumulator", StringComparison.Ordinal) ||
            promptLower.Contains("acca", StringComparison.Ordinal) ||
            promptLower.Contains("balanced", StringComparison.Ordinal))
        {
            return "balanced_acca";
        }

        return string.Empty;
    }

    [GeneratedRegex(
        @"(?<cur1>₦|NGN|\$|USD|£|GBP|€|EUR|N(?=\s*\d))?\s*(?<start>\d[\d,]*(?:\.\d{1,2})?)\s*(?<startSuffix>[km])?\s*(?:to|->|→|into)\s*(?<cur2>₦|NGN|\$|USD|£|GBP|€|EUR|N(?=\s*\d))?\s*(?<target>\d[\d,]*(?:\.\d{1,2})?)\s*(?<targetSuffix>[km])?(?!\s*(?:goals?|odds?))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BankrollGoalRegex();

    [GeneratedRegex(@"\b(?<days>\d{1,2})\s*-?\s*days?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex RolloverDaysRegex();

    [GeneratedRegex(@"\b(?<count>[2-4])\s+(?:different\s+|separate\s+|distinct\s+|curated\s+)?(?:bet)?slips\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MultiSlipCountRegex();

    [GeneratedRegex(
        @"(?:(?:\b(?:a\s+)?(?<count>\d{1,3}|couple|few|several|handful)\b)\s*(?:of\s+)?(?:(?:random(?:ly)?|strong|safe|safer|best|top|banker|bankers)\s+)*(?<market>\b(?:both teams to score|both teams score|goal\s*goal|goalgoal|btts|bts|gg|over\s*0(?:\.|,)?5\s*(?:ht|1h|first\s*half|1st\s*half|half\s*time)|over0(?:\.|,)?5ht|o0(?:\.|,)?5\s*ht|first\s*half\s*goals?|1st\s*half\s*goals?|ht\s*over\s*0(?:\.|,)?5|1h\s*over\s*0(?:\.|,)?5|over\s*1(?:\.|,)?5|over1(?:\.|,)?5|o1(?:\.|,)?5|o15|over\s*2(?:\.|,)?5|over2(?:\.|,)?5|under\s*2(?:\.|,)?5|under2(?:\.|,)?5|double\s*chances?|doublechance|1x|x2|12|dc|straight wins?|straightwins?|straightwin|straights|1x2|home wins?|away wins?|wins?|draws?|draw|overs?(?!\s*[012](?:\.|,)?5)|unders?(?!\s*(?:2(?:\.|,)?5|both\b|the\b|a\b|\d)))\b))|(?:(?<marketAfter>\b(?:both teams to score|both teams score|goal\s*goal|goalgoal|btts|bts|gg|over\s*0(?:\.|,)?5\s*(?:ht|1h|first\s*half|1st\s*half|half\s*time)|over0(?:\.|,)?5ht|o0(?:\.|,)?5\s*ht|first\s*half\s*goals?|1st\s*half\s*goals?|ht\s*over\s*0(?:\.|,)?5|1h\s*over\s*0(?:\.|,)?5|over\s*1(?:\.|,)?5|over1(?:\.|,)?5|o1(?:\.|,)?5|o15|over\s*2(?:\.|,)?5|over2(?:\.|,)?5|under\s*2(?:\.|,)?5|under2(?:\.|,)?5|double\s*chances?|doublechance|1x|x2|12|dc|straight wins?|straightwins?|straightwin|straights|1x2|home wins?|away wins?|wins?|draws?|draw|overs?(?!\s*[012](?:\.|,)?5)|unders?(?!\s*(?:2(?:\.|,)?5|both\b|the\b|a\b|\d)))\b)\s*(?:(?:random(?:ly)?|strong|safe|safer|best|top|banker|bankers)\s+)*(?<countAfter>\d{1,3}|couple|few|several|handful)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ExplicitMarketCountRegex();

    [GeneratedRegex(@"\b(?<count>\d{1,3}|couple|few|several|handful)\b(?:\s+[a-z0-9.\-]+){0,4}\s+each\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EachMarketCountRegex();

    [GeneratedRegex(@"\b(?:skip|exclude|without|no)\s+(?<league>premier\s+league|epl|la\s+liga|serie\s+a|bundesliga|ligue\s+1|champions\s+league|europa\s+league|eredivisie|championship|mls|copa\s+libertadores|cup\s+games?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ExcludeLeagueRegex();

    [GeneratedRegex(@"\b(?:odds\s+(?:under|below|at\s+most|<=?)|max(?:imum)?\s+odds(?:\s+of)?)\s*(?<odds>\d{1,2}(?:[.,]\d{1,2})?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MaxOddsRegex();

    [GeneratedRegex(@"\b(?:odds\s+(?:over|above|at\s+least|>=?)|min(?:imum)?\s+odds(?:\s+of)?)\s*(?<odds>\d{1,2}(?:[.,]\d{1,2})?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MinOddsRegex();

    [GeneratedRegex(@"\b(?:(?:at\s+least|min(?:imum)?|over|above|>=?)\s*(?<pct>\d{2}(?:[.,]\d)?)\s*%?\s*(?:confidence|prob(?:ability)?)|(?<pct>\d{2}(?:[.,]\d)?)\s*%\+?\s*(?:confidence|prob(?:ability)?)|confidence\s*(?:at\s+least|over|above|>=?)\s*(?<pct>\d{2}(?:[.,]\d)?)\s*%?)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MinConfidenceRegex();

    [GeneratedRegex(@"\b(?:total(?:\s+of)?\s*(?<count>\d{1,3}|couple|few|several|handful)|(?<count>\d{1,3}|couple|few|several|handful)\s*total)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TotalCountRegex();

    [GeneratedRegex(@"\b(?<count>\d{1,3}|couple|few|several|handful)\s*(?:of\s+(?:the\s+)?)?(?:(?!(?:pick|picks|prediction|predictions|recommendation|recommendations|tip|tips|game|games|match|matches|leg|legs)\b)\w+\s+){0,3}(?:pick|picks|prediction|predictions|recommendation|recommendations|tip|tips|game|games|match|matches|leg|legs)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex GenericPickCountRegex();

    [GeneratedRegex(@"\b(?<count>\d{1,3}|couple|few|several|handful)\s+of\s+the\s+best\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex OfTheBestCountRegex();

    [GeneratedRegex(@"\b(?:(?:i\s+)?(?:asked|wanted|needed|said)\s+for|(?:make\s+it)|(?:give\s+me)|(?:need))\s+(?<count>\d{1,3}|couple|few|several|handful)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex CountFollowUpRegex();

    [GeneratedRegex(@"\b(?:both teams to score|both teams score|goal\s*goal|goalgoal|btts|bts|gg|over\s*0(?:\.|,)?5\s*(?:ht|1h|first\s*half|1st\s*half|half\s*time)|over0(?:\.|,)?5ht|o0(?:\.|,)?5\s*ht|first\s*half\s*goals?|1st\s*half\s*goals?|ht\s*over\s*0(?:\.|,)?5|1h\s*over\s*0(?:\.|,)?5|over\s*1(?:\.|,)?5|over1(?:\.|,)?5|o1(?:\.|,)?5|o15|over\s*2(?:\.|,)?5|over2(?:\.|,)?5|under\s*2(?:\.|,)?5|under2(?:\.|,)?5|double\s*chances?|doublechance|1x|x2|12|dc|draws?|draw|straight wins?|straightwins?|straightwin|straights|1x2|wins?|overs?(?!\s*[012](?:\.|,)?5)|unders?(?!\s*(?:2(?:\.|,)?5|both\b|the\b|a\b|\d)))\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex MarketMentionRegex();

    [GeneratedRegex(
        @"\b(?:both teams to score|both teams score|goal\s*goal|goalgoal|btts|bts|gg|over\s*0(?:\.|,)?5\s*(?:ht|1h|first\s*half|1st\s*half|half\s*time)|over0(?:\.|,)?5ht|o0(?:\.|,)?5\s*ht|first\s*half\s*goals?|1st\s*half\s*goals?|ht\s*over\s*0(?:\.|,)?5|1h\s*over\s*0(?:\.|,)?5|over\s*1(?:\.|,)?5|over1(?:\.|,)?5|o1(?:\.|,)?5|o15|over\s*2(?:\.|,)?5|over2(?:\.|,)?5|under\s*2(?:\.|,)?5|under2(?:\.|,)?5|double\s*chances?|doublechance|1x|x2|12|dc|straight wins?|straightwins?|straightwin|straights|1x2|wins?|draws?|draw|overs?(?!\s*[012](?:\.|,)?5)|unders?(?!\s*(?:2(?:\.|,)?5|both\b|the\b|a\b|\d)))\b\s*(?:and|&|/|\+|plus)\s*\b(?:both teams to score|both teams score|goal\s*goal|goalgoal|btts|bts|gg|over\s*0(?:\.|,)?5\s*(?:ht|1h|first\s*half|1st\s*half|half\s*time)|over0(?:\.|,)?5ht|o0(?:\.|,)?5\s*ht|first\s*half\s*goals?|1st\s*half\s*goals?|ht\s*over\s*0(?:\.|,)?5|1h\s*over\s*0(?:\.|,)?5|over\s*1(?:\.|,)?5|over1(?:\.|,)?5|o1(?:\.|,)?5|o15|over\s*2(?:\.|,)?5|over2(?:\.|,)?5|under\s*2(?:\.|,)?5|under2(?:\.|,)?5|double\s*chances?|doublechance|1x|x2|12|dc|straight wins?|straightwins?|straightwin|straights|1x2|wins?|draws?|draw|overs?(?!\s*[012](?:\.|,)?5)|unders?(?!\s*(?:2(?:\.|,)?5|both\b|the\b|a\b|\d)))\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SameFixtureMarketPairRegex();
}
