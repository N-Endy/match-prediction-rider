using System.Text.Json;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Services.Llm;
using MatchPredictor.Infrastructure.Statistics;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Infrastructure.Services;

public sealed class PredictionRiskAuditorService : IPredictionRiskAuditorService
{
    private const int MaxCandidatesPerBatch = 12;
    private const int MaxCandidatesPerRun = 48;

    private readonly IChatCompletionsClient _chatClient;
    private readonly ILogger<PredictionRiskAuditorService> _logger;

    public PredictionRiskAuditorService(
        IChatCompletionsClient chatClient,
        ILogger<PredictionRiskAuditorService> logger)
    {
        _chatClient = chatClient;
        _logger = logger;
    }

    public async Task AuditPublishedCandidatesAsync(
        IReadOnlyCollection<PredictionCandidate> publishedCandidates,
        CancellationToken cancellationToken = default)
    {
        if (publishedCandidates.Count == 0)
        {
            return;
        }

        if (!_chatClient.IsConfigured)
        {
            _logger.LogDebug("Skipping prediction risk audit because AI API key is not configured.");
            return;
        }

        var batches = publishedCandidates
            .Take(MaxCandidatesPerRun)
            .Chunk(MaxCandidatesPerBatch);

        foreach (var batch in batches)
        {
            var payload = BuildBatchPayload(batch);

            try
            {
                var response = await CallRiskAuditAsync(payload, cancellationToken);
                ApplyAndLogAuditResults(batch, response);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Prediction risk audit batch failed; publish flow was not affected.");
            }
        }
    }

    private static string BuildBatchPayload(PredictionCandidate[] batch)
    {
        return JsonSerializer.Serialize(new
        {
            candidates = batch.Select((candidate, index) =>
            {
                var signalBreakdown = SignalBreakdownParser.TryParse(
                    candidate.FeatureContributionsJson,
                    candidate.PredictionCategory,
                    candidate.PredictedOutcome,
                    candidate.CalibratedProbability);

                return new
                {
                    candidateId = index,
                    fixture = $"{candidate.HomeTeam} vs {candidate.AwayTeam}",
                    candidate.League,
                    market = candidate.PredictionCategory,
                    candidate.PredictedOutcome,
                    calibratedConfidencePct = Math.Round(candidate.CalibratedProbability * 100, 1),
                    thresholdPct = Math.Round(candidate.ThresholdUsed * 100, 1),
                    candidate.ThresholdSource,
                    modelSignals = SignalBreakdownParser.ToPayloadObject(signalBreakdown),
                    signalAgreement = SignalBreakdownParser.ToAgreementPayloadObject(signalBreakdown)
                };
            })
        });
    }

    private void ApplyAndLogAuditResults(PredictionCandidate[] batch, string rawResponse)
    {
        if (!TryParseAuditResponse(rawResponse, out var audits))
        {
            _logger.LogInformation(
                "Prediction risk audit completed for {BatchCount} published candidate(s) but returned non-JSON output.",
                batch.Length);
            return;
        }

        foreach (var audit in audits)
        {
            var matched = MatchCandidate(batch, audit);
            if (matched is not null)
            {
                matched.RiskLevel = audit.RiskLevel;
                matched.RecommendPublish = audit.RecommendPublish;
                matched.RiskFlagsJson = Truncate(JsonSerializer.Serialize(audit.Flags), 1024);
                matched.RiskReason = Truncate(audit.Reason, 512);
            }

            _logger.LogInformation(
                "Prediction risk audit: fixture={Fixture} market={Market} risk={RiskLevel} recommendPublish={RecommendPublish} flags={Flags} reason={Reason}",
                audit.Fixture,
                audit.Market,
                audit.RiskLevel,
                audit.RecommendPublish,
                string.Join(", ", audit.Flags),
                audit.Reason);
        }
    }

    private static PredictionCandidate? MatchCandidate(PredictionCandidate[] batch, PredictionRiskAuditItem audit)
    {
        if (audit.CandidateId is int id && id >= 0 && id < batch.Length)
        {
            return batch[id];
        }

        return batch.FirstOrDefault(candidate =>
            string.Equals($"{candidate.HomeTeam} vs {candidate.AwayTeam}", audit.Fixture, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.PredictionCategory, audit.Market, StringComparison.OrdinalIgnoreCase));
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength];
    }

    private static string NormalizeRiskLevel(string? riskLevel)
    {
        return (riskLevel ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "high" => "high",
            "medium" => "medium",
            _ => "low"
        };
    }

    private static bool TryParseAuditResponse(string rawResponse, out List<PredictionRiskAuditItem> audits)
    {
        audits = [];
        if (string.IsNullOrWhiteSpace(rawResponse))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(rawResponse);
            if (document.RootElement.TryGetProperty("audits", out var auditsElement) &&
                auditsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in auditsElement.EnumerateArray())
                {
                    int? candidateId = item.TryGetProperty("candidateId", out var idElement) && idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt32(out var parsedId)
                        ? parsedId
                        : null;

                    audits.Add(new PredictionRiskAuditItem
                    {
                        CandidateId = candidateId,
                        Fixture = item.TryGetProperty("fixture", out var fixture) ? fixture.GetString() ?? string.Empty : string.Empty,
                        Market = item.TryGetProperty("market", out var market) ? market.GetString() ?? string.Empty : string.Empty,
                        RiskLevel = NormalizeRiskLevel(item.TryGetProperty("riskLevel", out var risk) ? risk.GetString() : null),
                        RecommendPublish = !item.TryGetProperty("recommendPublish", out var recommend) || recommend.GetBoolean(),
                        Reason = item.TryGetProperty("reason", out var reason) ? reason.GetString() ?? string.Empty : string.Empty,
                        Flags = item.TryGetProperty("flags", out var flags) && flags.ValueKind == JsonValueKind.Array
                            ? flags.EnumerateArray().Select(flag => flag.GetString() ?? string.Empty).Where(flag => flag.Length > 0).ToList()
                            : []
                    });
                }

                return audits.Count > 0;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private async Task<string> CallRiskAuditAsync(string userPayload, CancellationToken cancellationToken)
    {
        var result = await _chatClient.CompleteAsync(
            new ChatCompletionsRequest
            {
                Temperature = 0.1,
                MaxTokens = 8000,
                TimeoutSeconds = 120,
                JsonMode = true,
                Messages =
                [
                    new ChatCompletionsMessage { Role = "system", Content = BuildRiskAuditorSystemPrompt() },
                    new ChatCompletionsMessage { Role = "user", Content = userPayload }
                ]
            },
            cancellationToken);

        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"AI risk audit failed with status {result.StatusCode}: {result.ErrorBody ?? result.ExceptionMessage}");
        }

        return result.Content;
    }

    private static string BuildRiskAuditorSystemPrompt()
    {
        return """
            You are a football forecasting auditor. You receive candidates that already passed statistical thresholds.

            Your job: identify whether each pick has hidden risk NOT captured in the numeric signals.

            OUTPUT JSON:
            {
              "audits": [
                {
                  "candidateId": 0,
                  "fixture": "Home vs Away",
                  "market": "BothTeamsScore",
                  "riskLevel": "low|medium|high",
                  "flags": ["optional short flag"],
                  "recommendPublish": true,
                  "reason": "one sentence"
                }
              ]
            }

            RULES:
            - Echo each candidate's candidateId, fixture, and market exactly.
            - recommendPublish=false only when signalAgreement indicates thin history or strong disagreement AND calibrated confidence is only slightly above threshold.
            - Never change probabilities. Never invent injuries or lineups.
            - Default to recommendPublish=true when uncertain.
            - Flags are persisted and used to filter or down-rank risky picks in automated betslips and the AI tipster; be conservative with false recommendations.
            - Return one audit item per input candidate.
            """;
    }

    private sealed class PredictionRiskAuditItem
    {
        public int? CandidateId { get; init; }
        public string Fixture { get; init; } = string.Empty;
        public string Market { get; init; } = string.Empty;
        public string RiskLevel { get; init; } = "low";
        public bool RecommendPublish { get; init; } = true;
        public string Reason { get; init; } = string.Empty;
        public List<string> Flags { get; init; } = [];
    }
}
