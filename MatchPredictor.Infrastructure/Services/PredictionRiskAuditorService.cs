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
    private const int MinBlockedSamplesForAutoUnblock = 20;
    private const double OverAggressiveBlockedHitRateThreshold = 0.65;

    private readonly IChatCompletionsClient _chatClient;
    private readonly ILogger<PredictionRiskAuditorService> _logger;
    private readonly IErrorAttributionService? _errorAttributionService;
    private readonly ITipsterEpisodicMemoryService? _tipsterEpisodicMemoryService;

    public PredictionRiskAuditorService(
        IChatCompletionsClient chatClient,
        ILogger<PredictionRiskAuditorService> logger,
        IErrorAttributionService? errorAttributionService = null,
        ITipsterEpisodicMemoryService? tipsterEpisodicMemoryService = null)
    {
        _chatClient = chatClient;
        _logger = logger;
        _errorAttributionService = errorAttributionService;
        _tipsterEpisodicMemoryService = tipsterEpisodicMemoryService;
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

        var (awareness, memory) = await LoadSelfAwarenessContextAsync(cancellationToken);

        var selectedCandidates = SelectStratifiedCandidates(publishedCandidates, MaxCandidatesPerRun);
        var batches = selectedCandidates.Chunk(MaxCandidatesPerBatch);

        foreach (var batch in batches)
        {
            var payload = BuildBatchPayload(batch, awareness, memory);

            try
            {
                var response = await CallRiskAuditAsync(payload, cancellationToken);
                ApplyAndLogAuditResults(batch, response, awareness);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Prediction risk audit batch failed; publish flow was not affected.");
            }
        }
    }

    /// <summary>
    /// Selects up to <paramref name="maxCount"/> candidates evenly across all active markets using
    /// round-robin stratification (prioritizing borderline picks closest to each market's threshold
    /// first) so later-generated markets (Over 1.5, Double Chance, Over 0.5 HT) are not starved.
    /// </summary>
    internal static IReadOnlyList<PredictionCandidate> SelectStratifiedCandidates(
        IReadOnlyCollection<PredictionCandidate> publishedCandidates,
        int maxCount)
    {
        if (publishedCandidates.Count <= maxCount)
        {
            return publishedCandidates.ToList();
        }

        var queues = publishedCandidates
            .GroupBy(c => c.PredictionCategory ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(group => new Queue<PredictionCandidate>(
                group.OrderBy(c => c.CalibratedProbability - c.ThresholdUsed)))
            .ToList();

        var selected = new List<PredictionCandidate>(maxCount);
        while (selected.Count < maxCount)
        {
            var addedThisRound = false;
            foreach (var queue in queues)
            {
                if (queue.Count == 0)
                {
                    continue;
                }

                selected.Add(queue.Dequeue());
                addedThisRound = true;
                if (selected.Count >= maxCount)
                {
                    break;
                }
            }

            if (!addedThisRound)
            {
                break;
            }
        }

        return selected;
    }

    private async Task<(SelfAwarenessSummaryDto? Awareness, TipsterEpisodicMemoryDto? Memory)> LoadSelfAwarenessContextAsync(
        CancellationToken cancellationToken)
    {
        SelfAwarenessSummaryDto? awareness = null;
        TipsterEpisodicMemoryDto? memory = null;

        if (_errorAttributionService is not null)
        {
            try
            {
                awareness = await _errorAttributionService.GetSelfAwarenessSummaryAsync(30, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load self-awareness summary for prediction risk auditor.");
            }
        }

        if (_tipsterEpisodicMemoryService is not null)
        {
            try
            {
                memory = await _tipsterEpisodicMemoryService.BuildEpisodicMemoryAsync(30, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to load episodic memory for prediction risk auditor.");
            }
        }

        return (awareness, memory);
    }

    private static string BuildBatchPayload(
        PredictionCandidate[] batch,
        SelfAwarenessSummaryDto? awareness,
        TipsterEpisodicMemoryDto? memory)
    {
        var payload = new Dictionary<string, object?>
        {
            ["candidates"] = batch.Select((candidate, index) =>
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
        };

        var selfAwarenessContext = BuildSelfAwarenessPayload(batch, awareness, memory);
        if (selfAwarenessContext is not null)
        {
            payload["selfAwarenessContext"] = selfAwarenessContext;
        }

        return JsonSerializer.Serialize(payload);
    }

    private static object? BuildSelfAwarenessPayload(
        PredictionCandidate[] batch,
        SelfAwarenessSummaryDto? awareness,
        TipsterEpisodicMemoryDto? memory)
    {
        if (awareness is null && memory is null)
        {
            return null;
        }

        var batchLeagues = batch
            .Select(c => c.League?.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var matchingColdPockets = awareness?.ColdPockets
            .Where(pocket =>
                batchLeagues.Count == 0 ||
                batchLeagues.Any(league => pocket.SliceKey.Contains(league!, StringComparison.OrdinalIgnoreCase)))
            .Take(8)
            .Select(pocket => new
            {
                slice = pocket.SliceKey,
                sampleCount = pocket.SampleCount,
                hitRatePct = Math.Round(pocket.HitRate * 100, 1),
                calibrationBiasPct = Math.Round(pocket.CalibrationBias * 100, 1),
                roiPct = pocket.FlatStakeRoiPercent.HasValue ? Math.Round(pocket.FlatStakeRoiPercent.Value, 1) : (double?)null
            })
            .Cast<object>()
            .ToList() ?? [];

        var riskScorecard = awareness?.RiskAuditorLevels
            .Select(level => new
            {
                level = level.SliceKey,
                sampleCount = level.SampleCount,
                hitRatePct = Math.Round(level.HitRate * 100, 1),
                brier = Math.Round(level.BrierScore, 4),
                roiPct = level.FlatStakeRoiPercent.HasValue ? Math.Round(level.FlatStakeRoiPercent.Value, 1) : (double?)null
            })
            .ToList() ?? [];

        var topFailureTags = awareness?.FailureTaxonomy
            .Take(3)
            .Select(item => $"{item.FailureTag} ({item.SharePercent:F1}%, n={item.Count})")
            .ToList();

        if (topFailureTags is null or { Count: 0 } && memory?.TopFailureTags is { Count: > 0 })
        {
            topFailureTags = memory.TopFailureTags.Take(3).ToList();
        }

        return new
        {
            riskScorecard,
            matchingColdPockets,
            activeColdPocketCount = awareness?.ColdPockets.Count ?? memory?.ActiveColdPockets.Count ?? 0,
            topFailureTags = topFailureTags ?? [],
            hasSignificantFeatureDrift = memory?.HasSignificantFeatureDrift ?? false,
            driftSummary = memory?.DriftSummary
        };
    }

    private void ApplyAndLogAuditResults(
        PredictionCandidate[] batch,
        string rawResponse,
        SelfAwarenessSummaryDto? awareness)
    {
        if (!TryParseAuditResponse(rawResponse, out var audits))
        {
            _logger.LogInformation(
                "Prediction risk audit completed for {BatchCount} published candidate(s) but returned non-JSON output.",
                batch.Length);
            return;
        }

        var overAggressiveBlockedSlice = FindOverAggressiveBlockedSlice(awareness);

        foreach (var audit in audits)
        {
            var effectiveRiskLevel = audit.RiskLevel;
            var effectiveRecommendPublish = audit.RecommendPublish;
            var effectiveFlags = audit.Flags.ToList();
            var effectiveReason = audit.Reason;

            if (!effectiveRecommendPublish && overAggressiveBlockedSlice is not null)
            {
                effectiveRecommendPublish = true;
                if (string.Equals(effectiveRiskLevel, "high", StringComparison.OrdinalIgnoreCase))
                {
                    effectiveRiskLevel = "medium";
                }
                if (!effectiveFlags.Any(f => string.Equals(f, "auditor_auto_unblocked", StringComparison.OrdinalIgnoreCase)))
                {
                    effectiveFlags.Add("auditor_auto_unblocked");
                }
                effectiveReason =
                    $"[Auto-unblocked: 30d Blocked hit rate {overAggressiveBlockedSlice.HitRate:P1} over n={overAggressiveBlockedSlice.SampleCount}] {effectiveReason}".Trim();
            }

            var matched = MatchCandidate(batch, audit);
            if (matched is not null)
            {
                matched.RiskLevel = effectiveRiskLevel;
                matched.RecommendPublish = effectiveRecommendPublish;
                matched.RiskFlagsJson = Truncate(JsonSerializer.Serialize(effectiveFlags), 1024);
                matched.RiskReason = Truncate(effectiveReason, 512);
            }

            _logger.LogInformation(
                "Prediction risk audit: fixture={Fixture} market={Market} risk={RiskLevel} recommendPublish={RecommendPublish} flags={Flags} reason={Reason}",
                audit.Fixture,
                audit.Market,
                effectiveRiskLevel,
                effectiveRecommendPublish,
                string.Join(", ", effectiveFlags),
                effectiveReason);
        }
    }

    internal static BiasSliceReport? FindOverAggressiveBlockedSlice(SelfAwarenessSummaryDto? awareness)
    {
        return awareness?.RiskAuditorLevels.FirstOrDefault(level =>
            level.SliceKey.Contains("Blocked", StringComparison.OrdinalIgnoreCase) &&
            level.SampleCount >= MinBlockedSamplesForAutoUnblock &&
            level.HitRate > OverAggressiveBlockedHitRateThreshold);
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
            - Use selfAwarenessContext when provided: apply extra scrutiny to candidates in matchingColdPockets, recurring topFailureTags, or active feature drift.
            - Check riskScorecard for self-calibration: if your Blocked slice shows >65% hit rate over >=20 samples, be stricter before setting recommendPublish=false.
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
