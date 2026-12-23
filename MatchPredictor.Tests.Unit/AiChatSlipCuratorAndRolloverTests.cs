using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Infrastructure.Services.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class AiChatSlipCuratorAndRolloverTests
{
    private readonly AiChatSlipCuratorService _curator = new();

    [Fact]
    public void BuildRolloverPlan_N1000ToN100000_ComputesExactPrimaryAndSaferPaceWithCheckpoint()
    {
        var plan = _curator.BuildRolloverPlan(1000m, 100000m, "NGN");

        Assert.Equal(1000m, plan.StartingStake);
        Assert.Equal(100000m, plan.TargetPayout);
        Assert.Equal("₦", plan.CurrencySymbol);
        Assert.Equal(100d, plan.TotalMultiplier);
        Assert.Equal(7, plan.PrimaryDays);
        Assert.InRange(plan.PrimaryDailyOdds, 1.90, 1.96);
        Assert.Equal(7, plan.Steps.Count);
        Assert.Equal(1000m, plan.Steps[0].StartStake);
        Assert.True(plan.Steps[^1].ProjectedReturn >= 100000m);
        Assert.NotNull(plan.SaferAlternativeDays);
        Assert.True(plan.SaferAlternativeDays > plan.PrimaryDays);
        Assert.NotNull(plan.SaferAlternativeDailyOdds);
        Assert.True(plan.SaferAlternativeDailyOdds < plan.PrimaryDailyOdds);
        Assert.Contains("₦1,000", plan.CheckpointAdvice);
    }

    [Fact]
    public void BuildRolloverPlan_HonorsExplicitDaysAndUsdCurrency()
    {
        var plan = _curator.BuildRolloverPlan(50m, 500m, "USD", requestedDays: 5);

        Assert.Equal("$", plan.CurrencySymbol);
        Assert.Equal(5, plan.PrimaryDays);
        Assert.Equal(5, plan.Steps.Count);
        Assert.InRange(plan.PrimaryDailyOdds, 1.55, 1.62);
    }

    [Fact]
    public void CurateSlip_RolloverTier_BlocksHighRiskUnpublishableColdPocketAndDraws()
    {
        var candidates = new List<AiChatContextBuilder.AiChatContextCandidate>
        {
            BuildCandidate(1, "Premier League", "Arsenal", "Burnley", "Over1.5Goals", "Over 1.5", 0.84m, 1.38, riskLevel: "low", recommendPublish: true),
            BuildCandidate(2, "Bundesliga", "Bayern", "Bochum", "DoubleChance", "1X", 0.86m, 1.40, riskLevel: "low", recommendPublish: true),
            BuildCandidate(3, "Serie A", "Inter", "Empoli", "StraightWin", "Home Win", 0.92m, 1.42, riskLevel: "high", recommendPublish: true),
            BuildCandidate(4, "La Liga", "Real Madrid", "Getafe", "Over1.5Goals", "Over 1.5", 0.91m, 1.41, riskLevel: "low", recommendPublish: false),
            BuildCandidate(5, "Cold League", "Team A", "Team B", "Over1.5Goals", "Over 1.5", 0.93m, 1.44, riskLevel: "low", recommendPublish: true),
            BuildCandidate(6, "Ligue 1", "Nice", "Lille", "Draw", "Draw", 0.88m, 1.95, riskLevel: "low", recommendPublish: true)
        };

        var spec = new AiChatSlipCuratorService.SlipCurationSpec(
            "rollover-day-1", "Day 1 Rollover", "rollover", "Low Risk", 1.93, 3, 1000m, "₦");

        var curated = _curator.CurateSlip(candidates, spec, coldPocketTags: ["Cold League"]);

        Assert.Equal(2, curated.Legs.Count);
        Assert.Contains(curated.Legs, l => l.PredictionId == 1);
        Assert.Contains(curated.Legs, l => l.PredictionId == 2);
        Assert.DoesNotContain(curated.Legs, l => l.PredictionId is 3 or 4 or 5 or 6);
        Assert.InRange(curated.CombinedOdds, 1.90, 1.96);
        Assert.Equal(1930m, curated.EstimatedReturn);
    }

    [Fact]
    public void CurateSlip_JointProbabilityOptimizer_PrefersCleanTwoLegOverBloatedFourLegAtSameTargetOdds()
    {
        // Two strong anchors hitting 1.96 odds cleanly vs four mediocre low-odds legs hitting ~1.95
        var candidates = new List<AiChatContextBuilder.AiChatContextCandidate>
        {
            BuildCandidate(1, "Premier League", "Arsenal", "Luton", "Over1.5Goals", "Over 1.5", 0.86m, 1.40),
            BuildCandidate(2, "La Liga", "Barcelona", "Cadiz", "Over1.5Goals", "Over 1.5", 0.85m, 1.40),
            BuildCandidate(3, "Serie A", "Team 3H", "Team 3A", "Over1.5Goals", "Over 1.5", 0.72m, 1.18),
            BuildCandidate(4, "Ligue 1", "Team 4H", "Team 4A", "Over1.5Goals", "Over 1.5", 0.72m, 1.18),
            BuildCandidate(5, "Eredivisie", "Team 5H", "Team 5A", "Over1.5Goals", "Over 1.5", 0.72m, 1.18),
            BuildCandidate(6, "Liga Portugal", "Team 6H", "Team 6A", "Over1.5Goals", "Over 1.5", 0.72m, 1.19)
        };

        var spec = new AiChatSlipCuratorService.SlipCurationSpec(
            "rollover-day-1", "Day 1 Rollover", "rollover", "Low Risk", 1.95, 4);

        var curated = _curator.CurateSlip(candidates, spec);

        Assert.Equal(2, curated.Legs.Count);
        Assert.Contains(curated.Legs, l => l.PredictionId == 1);
        Assert.Contains(curated.Legs, l => l.PredictionId == 2);
    }

    [Fact]
    public void CurateSlip_LargePool40Candidates_DoesNotOverflowBitmask()
    {
        var candidates = Enumerable.Range(1, 40)
            .Select(i => BuildCandidate(i, $"League {i % 6}", $"Home {i}", $"Away {i}", "Over1.5Goals", "Over 1.5", 0.82m, 1.38))
            .ToList();

        var spec = new AiChatSlipCuratorService.SlipCurationSpec(
            "large-test", "Rollover", "rollover", "Low Risk", 2.0, 4);

        var curated = _curator.CurateSlip(candidates, spec);

        Assert.NotEmpty(curated.Legs);
        Assert.True(curated.CombinedOdds > 1.5);
    }

    [Fact]
    public void CurateMultiTierSlips_ProducesThreeDisjointCuratedTiers()
    {
        var candidates = Enumerable.Range(1, 15)
            .Select(i => BuildCandidate(
                i,
                $"League {i % 5}",
                $"Home {i}",
                $"Away {i}",
                i <= 6 ? "Over1.5Goals" : i <= 11 ? "StraightWin" : "BothTeamsScore",
                i <= 6 ? "Over 1.5" : i <= 11 ? "Home Win" : "Yes",
                0.80m - (i * 0.005m),
                1.35 + (i * 0.06),
                edgePoints: i >= 7 ? 4.5 : 1.5))
            .ToList();

        var request = new AiChatNormalizedRequest
        {
            RawPrompt = "Give me 3 different slips today: safe, balanced, and value",
            SlipArchetype = "multi_tier_bundle",
            RequestedSlipCount = 3,
            StartingStake = 1000m,
            Currency = "NGN"
        };

        var slips = _curator.CurateMultiTierSlips(candidates, request);

        Assert.Equal(3, slips.Count);
        var allIds = slips.SelectMany(s => s.Legs.Select(l => l.PredictionId)).ToList();
        Assert.Equal(allIds.Count, allIds.Distinct().Count());
    }

    [Fact]
    public void AiLlmRouter_ProviderAwareResolution_HandlesGeminiOpenAiAndGroq()
    {
        var router = new AiLlmRouter(NullLogger<AiLlmRouter>.Instance);

        Assert.Equal(ModelTier.DeepReasoning, router.DetermineTier("Build a rollover from N1000 to N100000", "rollover_plan"));
        Assert.Equal(ModelTier.DeepReasoning, router.DetermineTier("Give me 3 different slips", "curated_slips"));
        Assert.Equal(ModelTier.Fast, router.DetermineTier("What does reliability mean?", "app_help"));

        Assert.Equal("gemini-3.8-pro", router.ResolveModelForTier(ModelTier.DeepReasoning, AiLlmSettingsResolver.GeminiProvider, "gemini-3.8-flash"));
        Assert.Equal("gemini-3.8-flash", router.ResolveModelForTier(ModelTier.Fast, AiLlmSettingsResolver.GeminiProvider, "gemini-3.8-pro"));
        Assert.Equal("gpt-6.1-sol", router.ResolveModelForTier(ModelTier.DeepReasoning, AiLlmSettingsResolver.OpenAiProvider, "gpt-6.1-sol"));
        Assert.Equal("openai/gpt-oss-120b", router.ResolveModelForTier(ModelTier.Fast, AiLlmSettingsResolver.GroqProvider, "openai/gpt-oss-120b"));
    }

    [Fact]
    public void RequestParser_Deterministic_ExtractsBankrollRolloverMultiSlipAndTomorrowScope()
    {
        var rollover = AiChatRequestParser.ParseDeterministic(
            "Build a rollover from N1000 to N100000 for tomorrow",
            sessionState: null,
            hasWorkingSlip: false,
            hasContextCandidates: false).Request;

        Assert.Equal(1000m, rollover.StartingStake);
        Assert.Equal(100000m, rollover.TargetPayout);
        Assert.Equal("NGN", rollover.Currency);
        Assert.Equal("rollover_plan", rollover.SlipArchetype);
        Assert.Equal("rollover_plan", rollover.ActionDirective);
        Assert.Equal("tomorrow", rollover.Scope);
        Assert.Equal("safer", rollover.SafetyBias);

        var multiSlip = AiChatRequestParser.ParseDeterministic(
            "Give me 3 different slips today: safe, balanced, and high odds",
            sessionState: null,
            hasWorkingSlip: false,
            hasContextCandidates: false).Request;

        Assert.Equal("multi_tier_bundle", multiSlip.SlipArchetype);
        Assert.Equal(3, multiSlip.RequestedSlipCount);
        Assert.Equal("curated_slips", multiSlip.ActionDirective);
    }

    private static AiChatContextBuilder.AiChatContextCandidate BuildCandidate(
        int id,
        string league,
        string home,
        string away,
        string category,
        string outcome,
        decimal confidence,
        double odds,
        double? edgePoints = 2.5,
        string riskLevel = "low",
        bool recommendPublish = true)
    {
        return new AiChatContextBuilder.AiChatContextCandidate
        {
            ActionKey = $"P{id}",
            PredictionId = id,
            MatchLocalDate = DateOnly.FromDateTime(DateTime.UtcNow),
            League = league,
            KickoffTime = "18:00",
            HomeTeam = home,
            AwayTeam = away,
            PredictionCategory = category,
            PredictedOutcome = outcome,
            ConfidenceScore = confidence,
            RawConfidenceScore = confidence,
            ThresholdUsed = 0.65,
            MarginAboveThreshold = (double)confidence - 0.65,
            EstimatedOdds = odds,
            MarketProbability = Math.Round(1d / odds, 3),
            EdgePoints = edgePoints,
            WasPublished = true,
            MatchState = "Upcoming",
            CanBook = true,
            RiskLevel = riskLevel,
            RecommendPublish = recommendPublish,
            FixtureKey = $"{home.ToLowerInvariant()}|{away.ToLowerInvariant()}"
        };
    }
}
