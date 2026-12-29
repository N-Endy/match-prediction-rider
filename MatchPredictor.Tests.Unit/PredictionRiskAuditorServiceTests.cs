using System.Text.Json;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Infrastructure.Services.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class PredictionRiskAuditorServiceTests
{
    private sealed class StubChatClient : IChatCompletionsClient
    {
        public bool IsConfigured { get; set; } = true;
        public string Provider => "test";
        public string Model => "test-model";
        public ChatCompletionsResult ResultToReturn { get; set; } = new() { Success = true, Content = "{}" };
        public ChatCompletionsRequest? LastRequest { get; private set; }

        public Task<ChatCompletionsResult> CompleteAsync(ChatCompletionsRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            return Task.FromResult(ResultToReturn);
        }

        public async IAsyncEnumerable<string> StreamAsync(
            ChatCompletionsRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            LastRequest = request;
            await Task.CompletedTask;
            yield return ResultToReturn.Content;
        }
    }

    private sealed class StubErrorAttributionService : IErrorAttributionService
    {
        public SelfAwarenessSummaryDto Summary { get; init; } = new(
            WindowDays: 30,
            TotalAttributedCount: 50,
            TotalMissCount: 15,
            LastUpdatedUtc: DateTime.UtcNow,
            FailureTaxonomy: [new FailureTaxonomyItem("EdgeOverconfidence", 8, 53.3, 0.28)],
            SignalLeaderboard: [new SubModelLeaderboardRow("Calibrated", 50, 0.20, 0.70)],
            ColdPockets:
            [
                new BiasSliceReport
                {
                    WindowDays = 30,
                    SliceDimension = "MarketLeague",
                    SliceKey = "BothTeamsScore|Premier League",
                    SampleCount = 24,
                    HitRate = 0.46,
                    ExpectedProbability = 0.64,
                    CalibrationBias = -0.18,
                    BrierScore = 0.27,
                    FlatStakeRoiPercent = -12.4,
                    IsColdPocket = true
                }
            ],
            ConfidenceBands: [],
            DisagreementBuckets: [],
            RiskAuditorLevels:
            [
                new BiasSliceReport
                {
                    WindowDays = 30,
                    SliceDimension = "RiskAuditor",
                    SliceKey = "Blocked (RecommendPublish=false)",
                    SampleCount = 25,
                    HitRate = 0.72,
                    ExpectedProbability = 0.62,
                    CalibrationBias = 0.10,
                    BrierScore = 0.21
                }
            ],
            LineupEffectiveness: null);

        public Task<int> RunNightlyAttributionAsync(CancellationToken ct = default) => Task.FromResult(0);

        public Task<SelfAwarenessSummaryDto> GetSelfAwarenessSummaryAsync(int windowDays = 30, CancellationToken ct = default)
            => Task.FromResult(Summary);
    }

    private sealed class StubTipsterMemoryService : ITipsterEpisodicMemoryService
    {
        public Task<int> SettlePendingOperationsTicketsAsync(CancellationToken ct = default) => Task.FromResult(0);

        public Task<TipsterEpisodicMemoryDto> BuildEpisodicMemoryAsync(int windowDays = 30, CancellationToken ct = default)
            => Task.FromResult(new TipsterEpisodicMemoryDto(
                windowDays,
                10,
                6,
                10m,
                1.5m,
                15.0,
                [],
                [],
                [],
                [],
                true,
                "Max PSI 0.29 on HomeXgRolling5"));
    }

    [Fact]
    public async Task AuditPublishedCandidatesAsync_AttachesRiskFlagsAndRecommendPublishOntoCandidates()
    {
        var candidates = new List<PredictionCandidate>
        {
            new()
            {
                HomeTeam = "Arsenal",
                AwayTeam = "Chelsea",
                League = "Premier League",
                PredictionCategory = "BothTeamsScore",
                PredictedOutcome = "BTTS",
                CalibratedProbability = 0.62,
                ThresholdUsed = 0.58,
                ThresholdSource = "Configured",
                FeatureContributionsJson = "{}"
            },
            new()
            {
                HomeTeam = "PSG",
                AwayTeam = "Lyon",
                League = "Ligue 1",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                CalibratedProbability = 0.68,
                ThresholdUsed = 0.58,
                ThresholdSource = "Tuned",
                FeatureContributionsJson = "{}"
            }
        };

        var llmPayload = JsonSerializer.Serialize(new
        {
            audits = new object[]
            {
                new
                {
                    candidateId = 0,
                    fixture = "Arsenal vs Chelsea",
                    market = "BothTeamsScore",
                    riskLevel = "high",
                    flags = new[] { "signal_disagreement", "thin_margin" },
                    recommendPublish = false,
                    reason = "Strong disagreement near threshold."
                },
                new
                {
                    candidateId = 1,
                    fixture = "PSG vs Lyon",
                    market = "Over2.5Goals",
                    riskLevel = "low",
                    flags = Array.Empty<string>(),
                    recommendPublish = true,
                    reason = "All signals aligned."
                }
            }
        });

        var chatClient = new StubChatClient
        {
            IsConfigured = true,
            ResultToReturn = new ChatCompletionsResult { Success = true, Content = llmPayload }
        };

        var auditor = new PredictionRiskAuditorService(chatClient, NullLogger<PredictionRiskAuditorService>.Instance);
        await auditor.AuditPublishedCandidatesAsync(candidates);

        Assert.Equal("high", candidates[0].RiskLevel);
        Assert.False(candidates[0].RecommendPublish);
        Assert.Contains("signal_disagreement", candidates[0].RiskFlagsJson);
        Assert.Equal("Strong disagreement near threshold.", candidates[0].RiskReason);

        Assert.Equal("low", candidates[1].RiskLevel);
        Assert.True(candidates[1].RecommendPublish);
        Assert.Equal("All signals aligned.", candidates[1].RiskReason);
    }

    [Fact]
    public async Task AuditPublishedCandidatesAsync_IncludesSelfAwarenessContext_WhenServicesProvided()
    {
        var candidates = new List<PredictionCandidate>
        {
            new()
            {
                HomeTeam = "Arsenal",
                AwayTeam = "Chelsea",
                League = "Premier League",
                PredictionCategory = "BothTeamsScore",
                PredictedOutcome = "BTTS",
                CalibratedProbability = 0.65,
                ThresholdUsed = 0.58,
                ThresholdSource = "Tuned",
                FeatureContributionsJson = "{}"
            }
        };

        var chatClient = new StubChatClient
        {
            IsConfigured = true,
            ResultToReturn = new ChatCompletionsResult
            {
                Success = true,
                Content = JsonSerializer.Serialize(new
                {
                    audits = new[]
                    {
                        new
                        {
                            candidateId = 0,
                            riskLevel = "medium",
                            flags = new[] { "cold_pocket" },
                            recommendPublish = true,
                            reason = "Flagged cold pocket but calibrated against overly aggressive blocks."
                        }
                    }
                })
            }
        };

        var auditor = new PredictionRiskAuditorService(
            chatClient,
            NullLogger<PredictionRiskAuditorService>.Instance,
            new StubErrorAttributionService(),
            new StubTipsterMemoryService());

        await auditor.AuditPublishedCandidatesAsync(candidates);

        Assert.NotNull(chatClient.LastRequest);
        var userPrompt = chatClient.LastRequest!.Messages.Last().Content;
        Assert.Contains("selfAwarenessContext", userPrompt);
        Assert.Contains("Blocked (RecommendPublish=false)", userPrompt);
        Assert.Contains("BothTeamsScore|Premier League", userPrompt);
        Assert.Contains("EdgeOverconfidence", userPrompt);
        Assert.Contains("hasSignificantFeatureDrift\":true", userPrompt);
        Assert.Contains("Max PSI 0.29 on HomeXgRolling5", userPrompt);
    }

    [Fact]
    public async Task AuditPublishedCandidatesAsync_DeterministicallyAutoUnblocks_WhenBlockedSliceWinsOver65Percent()
    {
        var candidates = new List<PredictionCandidate>
        {
            new()
            {
                HomeTeam = "Arsenal",
                AwayTeam = "Chelsea",
                League = "Premier League",
                PredictionCategory = "BothTeamsScore",
                PredictedOutcome = "BTTS",
                CalibratedProbability = 0.65,
                ThresholdUsed = 0.58,
                ThresholdSource = "Tuned",
                FeatureContributionsJson = "{}"
            }
        };

        var chatClient = new StubChatClient
        {
            IsConfigured = true,
            ResultToReturn = new ChatCompletionsResult
            {
                Success = true,
                Content = JsonSerializer.Serialize(new
                {
                    audits = new[]
                    {
                        new
                        {
                            candidateId = 0,
                            fixture = "Arsenal vs Chelsea",
                            market = "BothTeamsScore",
                            riskLevel = "high",
                            flags = new[] { "signal_disagreement" },
                            recommendPublish = false,
                            reason = "LLM attempted to block despite over-aggressive history."
                        }
                    }
                })
            }
        };

        // Default StubErrorAttributionService has Blocked slice: n=25, HitRate=0.72 (> 0.65).
        var auditor = new PredictionRiskAuditorService(
            chatClient,
            NullLogger<PredictionRiskAuditorService>.Instance,
            new StubErrorAttributionService(),
            new StubTipsterMemoryService());

        await auditor.AuditPublishedCandidatesAsync(candidates);

        Assert.True(candidates[0].RecommendPublish);
        Assert.Equal("medium", candidates[0].RiskLevel);
        Assert.Contains("auditor_auto_unblocked", candidates[0].RiskFlagsJson);
        Assert.Contains("Auto-unblocked", candidates[0].RiskReason);
    }

    [Fact]
    public async Task AuditPublishedCandidatesAsync_PreservesBlock_WhenBlockedSliceIsWellCalibrated()
    {
        var candidates = new List<PredictionCandidate>
        {
            new()
            {
                HomeTeam = "Arsenal",
                AwayTeam = "Chelsea",
                League = "Premier League",
                PredictionCategory = "BothTeamsScore",
                PredictedOutcome = "BTTS",
                CalibratedProbability = 0.65,
                ThresholdUsed = 0.58,
                ThresholdSource = "Tuned",
                FeatureContributionsJson = "{}"
            }
        };

        var chatClient = new StubChatClient
        {
            IsConfigured = true,
            ResultToReturn = new ChatCompletionsResult
            {
                Success = true,
                Content = JsonSerializer.Serialize(new
                {
                    audits = new[]
                    {
                        new
                        {
                            candidateId = 0,
                            fixture = "Arsenal vs Chelsea",
                            market = "BothTeamsScore",
                            riskLevel = "high",
                            flags = new[] { "signal_disagreement" },
                            recommendPublish = false,
                            reason = "Genuine trap fixture."
                        }
                    }
                })
            }
        };

        var wellCalibratedAttribution = new StubErrorAttributionService
        {
            Summary = new SelfAwarenessSummaryDto(
                WindowDays: 30,
                TotalAttributedCount: 50,
                TotalMissCount: 20,
                LastUpdatedUtc: DateTime.UtcNow,
                FailureTaxonomy: [],
                SignalLeaderboard: [],
                ColdPockets: [],
                ConfidenceBands: [],
                DisagreementBuckets: [],
                RiskAuditorLevels:
                [
                    new BiasSliceReport
                    {
                        WindowDays = 30,
                        SliceDimension = "RiskAuditor",
                        SliceKey = "Blocked (RecommendPublish=false)",
                        SampleCount = 25,
                        HitRate = 0.44,
                        ExpectedProbability = 0.62,
                        CalibrationBias = -0.18,
                        BrierScore = 0.30
                    }
                ],
                LineupEffectiveness: null)
        };

        var auditor = new PredictionRiskAuditorService(
            chatClient,
            NullLogger<PredictionRiskAuditorService>.Instance,
            wellCalibratedAttribution,
            new StubTipsterMemoryService());

        await auditor.AuditPublishedCandidatesAsync(candidates);

        Assert.False(candidates[0].RecommendPublish);
        Assert.Equal("high", candidates[0].RiskLevel);
        Assert.DoesNotContain("auditor_auto_unblocked", candidates[0].RiskFlagsJson);
    }

    [Fact]
    public void SelectStratifiedCandidates_DistributesCapEvenlyAcrossAllMarkets()
    {
        var candidates = new List<PredictionCandidate>();
        var markets = new[] { "BothTeamsScore", "Draw", "Over2.5Goals", "Under2.5Goals", "StraightWin", "Over1.5Goals", "DoubleChance", "Over0.5HT" };
        foreach (var market in markets)
        {
            for (var i = 0; i < 25; i++)
            {
                candidates.Add(new PredictionCandidate
                {
                    HomeTeam = $"{market}Home{i}",
                    AwayTeam = $"{market}Away{i}",
                    PredictionCategory = market,
                    CalibratedProbability = 0.60 + (i * 0.01),
                    ThresholdUsed = 0.58
                });
            }
        }

        var selected = PredictionRiskAuditorService.SelectStratifiedCandidates(candidates, maxCount: 48);

        Assert.Equal(48, selected.Count);
        foreach (var market in markets)
        {
            Assert.Equal(6, selected.Count(c => c.PredictionCategory == market));
        }
    }
}
