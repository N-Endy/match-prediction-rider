using System.Text.Json;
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

        public Task<ChatCompletionsResult> CompleteAsync(ChatCompletionsRequest request, CancellationToken ct = default)
        {
            return Task.FromResult(ResultToReturn);
        }

        public async IAsyncEnumerable<string> StreamAsync(ChatCompletionsRequest request, CancellationToken ct = default)
        {
            yield return ResultToReturn.Content;
        }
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
}
