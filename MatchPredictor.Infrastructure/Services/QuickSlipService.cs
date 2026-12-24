using System.Globalization;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Domain.Services;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services.Llm;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Infrastructure.Services;

public sealed class QuickSlipService : IQuickSlipService
{
    private const int DefaultStagedLegCount = 3;
    private const int MaxBitmaskPool = 16;

    private readonly ApplicationDbContext _dbContext;
    private readonly IChatCompletionsClient _chatClient;
    private readonly IAiSecurityGuardrailService _guardrails;
    private readonly ILogger<QuickSlipService> _logger;
    private readonly IAiLlmRouter? _llmRouter;

    public QuickSlipService(
        ApplicationDbContext dbContext,
        IChatCompletionsClient chatClient,
        IAiSecurityGuardrailService guardrails,
        ILogger<QuickSlipService> logger,
        IAiLlmRouter? llmRouter = null)
    {
        _dbContext = dbContext;
        _chatClient = chatClient;
        _guardrails = guardrails;
        _logger = logger;
        _llmRouter = llmRouter;
    }

    public async Task<QuickSlipParseResultDto> ParseAndStageAsync(QuickSlipParseRequest request, CancellationToken ct = default)
    {
        var rawInput = request.Input?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return new QuickSlipParseResultDto
            {
                Success = false,
                Summary = "Please enter what type of picks you want (e.g. '3 safe EPL home wins' or '4 GG matches tonight').",
                ClarificationQuestions = ["What market and how many games do you want to build into your slip?"]
            };
        }

        // Security Guardrail Pre-Check
        var guardrailResult = _guardrails.ValidateInboundPrompt(rawInput);
        if (!guardrailResult.IsAllowed)
        {
            _logger.LogWarning("QuickSlip input blocked by security guardrails: {Reason}", guardrailResult.Reason);
            return new QuickSlipParseResultDto
            {
                Success = false,
                Summary = guardrailResult.RefusalResponse?.Message ?? "Your input contains unsupported or restricted queries.",
                ClarificationQuestions = ["Please ask a question relating strictly to match predictions and betslips."]
            };
        }

        var refDate = request.ReferenceDate.HasValue
            ? DateOnly.FromDateTime(request.ReferenceDate.Value)
            : DateTimeProvider.GetLocalDate();

        // Tier 1: Deterministic Parse
        var parsedIntent = QuickSlipParser.Parse(rawInput, refDate);
        var usedFallback = false;

        // If completely ambiguous, check if LLM can help disambiguate
        if (parsedIntent.IsAmbiguous && _chatClient.IsConfigured)
        {
            parsedIntent = await TryLlmDisambiguationAsync(rawInput, parsedIntent, ct);
            usedFallback = true;
        }

        if (parsedIntent.IsAmbiguous && parsedIntent.ClarificationQuestions.Count > 0)
        {
            return new QuickSlipParseResultDto
            {
                Success = false,
                Summary = "We need a bit more detail to assemble your slip.",
                ClarificationQuestions = parsedIntent.ClarificationQuestions.ToList(),
                UsedFallback = usedFallback
            };
        }

        // Tier 2: Candidate Matching from Database
        var stagedPicks = await MatchCandidatesAsync(parsedIntent, request.CurrentSlipPredictionIds, request.MaxLegs, ct);

        if (stagedPicks.Count == 0)
        {
            var noMatchMsg = BuildNoMatchExplanation(parsedIntent);
            return new QuickSlipParseResultDto
            {
                Success = false,
                Summary = noMatchMsg,
                ClarificationQuestions = ["Try broadening your odds criteria or choosing another league/market."],
                UsedFallback = usedFallback
            };
        }

        // Calculate Totals & EV
        decimal combinedOdds = 1.0m;
        decimal totalProb = 0m;
        decimal? totalEdge = 0m;
        var oddsCount = 0;

        foreach (var leg in stagedPicks)
        {
            if (leg.Odds.HasValue && leg.Odds.Value > 1.0m)
            {
                combinedOdds *= leg.Odds.Value;
                oddsCount++;
            }
            if (leg.ModelProbability.HasValue)
            {
                totalProb += leg.ModelProbability.Value;
            }
            if (leg.ExpectedValue.HasValue)
            {
                totalEdge += leg.ExpectedValue.Value;
            }
        }

        var avgProb = stagedPicks.Count > 0 ? totalProb / stagedPicks.Count : 0m;
        var avgEdge = stagedPicks.Count > 0 && totalEdge.HasValue ? totalEdge.Value / stagedPicks.Count : (decimal?)null;

        var summary = BuildSuccessSummary(stagedPicks.Count, combinedOdds, parsedIntent);

        return new QuickSlipParseResultDto
        {
            Success = true,
            Summary = summary,
            StagedPicks = stagedPicks,
            TotalCombinedOdds = Math.Round(combinedOdds, 2),
            AverageModelProbability = Math.Round(avgProb, 4),
            OverallExpectedEdge = avgEdge.HasValue ? Math.Round(avgEdge.Value, 4) : null,
            UsedFallback = usedFallback,
            ActionDirective = "Stage"
        };
    }

    private async Task<List<StagedSlipLegDto>> MatchCandidatesAsync(
        QuickSlipParsedIntent intent,
        List<int>? excludePredictionIds,
        int? requestedMaxLegs,
        CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var todayLocal = DateTimeProvider.GetLocalDate();
        var targetDate = intent.TargetDate ?? todayLocal;
        var isWeekendTarget = targetDate > todayLocal && targetDate.DayOfWeek == DayOfWeek.Saturday;
        var endDate = isWeekendTarget ? targetDate.AddDays(1) : targetDate;

        var predictions = await QueryPredictionsAsync(
            intent,
            targetDate,
            endDate,
            applyTonightCutoff: intent.IsTonight,
            excludePredictionIds,
            nowUtc,
            ct);

        if (predictions.Count == 0 && intent.IsTonight)
        {
            // Fallback to full targetDate + tomorrow while PRESERVING league, team, outcome, market, and cart exclusions
            predictions = await QueryPredictionsAsync(
                intent,
                targetDate,
                targetDate.AddDays(1),
                applyTonightCutoff: false,
                excludePredictionIds,
                nowUtc,
                ct);
        }

        if (predictions.Count == 0)
        {
            return [];
        }

        // Apply risk guardrails on Safe and Balanced queries (never include RecommendPublish=false)
        var riskFiltered = predictions
            .Where(p => p.RecommendPublish != false)
            .Where(p => !string.Equals(intent.Bias, "Safe", StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(p.RiskLevel, "high", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (riskFiltered.Count > 0)
        {
            predictions = riskFiltered;
        }

        // Tier 1 Odds: Load real captured bookmaker snapshots
        var predIds = predictions.Select(p => p.Id).ToList();
        var oddsSnapshots = await _dbContext.PredictionOddsSnapshots
            .AsNoTracking()
            .Where(s => predIds.Contains(s.PredictionId))
            .OrderByDescending(s => s.CapturedAtUtc)
            .ToListAsync(ct);

        var oddsSnapshotLookup = oddsSnapshots
            .GroupBy(s => s.PredictionId)
            .ToDictionary(g => g.Key, g => g.First());

        // Tier 2 Odds: Load odds/probabilities from MatchDatas
        var dates = predictions.Select(p => p.MatchLocalDate).Distinct().ToList();
        var matchDatas = await _dbContext.MatchDatas
            .AsNoTracking()
            .Where(m => m.MatchLocalDate.HasValue && dates.Contains(m.MatchLocalDate.Value))
            .ToListAsync(ct);

        var matchDataLookup = matchDatas
            .GroupBy(m => $"{m.MatchLocalDate:yyyy-MM-dd}_{m.HomeTeam}_{m.AwayTeam}".ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var candidateRecords = new List<(Prediction Prediction, StagedSlipLegDto Leg)>();

        foreach (var pred in predictions)
        {
            var key = $"{pred.MatchLocalDate:yyyy-MM-dd}_{pred.HomeTeam}_{pred.AwayTeam}".ToLowerInvariant();
            matchDataLookup.TryGetValue(key, out var md);
            oddsSnapshotLookup.TryGetValue(pred.Id, out var snapshot);

            var odds = ResolveOddsForPrediction(pred, snapshot, md);
            var prob = pred.ConfidenceScore;
            decimal? ev = (odds.HasValue && prob.HasValue && odds.Value > 1.0m)
                ? (prob.Value * odds.Value) - 1.0m
                : null;

            // Apply Odds Filter
            if (intent.MinOdds.HasValue && (!odds.HasValue || odds.Value < intent.MinOdds.Value)) continue;
            if (intent.MaxOdds.HasValue && (!odds.HasValue || odds.Value > intent.MaxOdds.Value)) continue;

            candidateRecords.Add((pred, new StagedSlipLegDto
            {
                PredictionId = pred.Id,
                HomeTeam = pred.HomeTeam,
                AwayTeam = pred.AwayTeam,
                League = pred.League,
                Market = AiChatContextBuilder.ToCartMarket(pred),
                Prediction = pred.PredictedOutcome,
                Odds = odds,
                ModelProbability = prob,
                ExpectedValue = ev,
                MatchDateTimeUtc = pred.MatchDateTime,
                FormattedTime = pred.MatchLocalTime.HasValue
                    ? pred.MatchLocalTime.Value.ToString("HH:mm", CultureInfo.InvariantCulture)
                    : pred.Time
            }));
        }

        // Rank by Bias
        var rankedRecords = (intent.Bias switch
        {
            "Safe" => candidateRecords.OrderByDescending(x => x.Leg.ModelProbability ?? 0m).ThenBy(x => x.Leg.Odds ?? 99m),
            "Value" => candidateRecords.OrderByDescending(x => x.Leg.ExpectedValue ?? -1m).ThenByDescending(x => x.Leg.Odds ?? 0m),
            _ => candidateRecords.OrderByDescending(x => (x.Leg.ModelProbability ?? 0m) * (x.Leg.Odds ?? 1m))
        }).ToList();

        // Enforce unique fixtures so one match never appears twice on the same SportyBet slip
        var uniqueLegs = new List<StagedSlipLegDto>();
        var seenFixtures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pred, leg) in rankedRecords)
        {
            var fixtureKey = !string.IsNullOrWhiteSpace(pred.FixtureKey)
                ? pred.FixtureKey
                : $"{pred.MatchLocalDate:yyyy-MM-dd}|{pred.HomeTeam.Trim().ToLowerInvariant()}|{pred.AwayTeam.Trim().ToLowerInvariant()}";
            if (seenFixtures.Add(fixtureKey))
            {
                uniqueLegs.Add(leg);
            }
        }

        var maxAllowed = requestedMaxLegs.HasValue && requestedMaxLegs.Value > 0
            ? Math.Clamp(requestedMaxLegs.Value, 1, 15)
            : 10;

        // If TargetCombinedOdds was specified (e.g. "target 5 odds"), optimize a unique-fixture combo near target
        if (intent.TargetCombinedOdds is >= 1.15m and <= 100m)
        {
            var maxLegsForTarget = intent.RequestedCount.HasValue && intent.RequestedCount.Value > 0
                ? Math.Min(intent.RequestedCount.Value, maxAllowed)
                : Math.Min(intent.TargetCombinedOdds.Value <= 3.0m ? 3 : intent.TargetCombinedOdds.Value <= 6.0m ? 5 : 7, maxAllowed);
            var optimized = SelectTargetOddsCombo(uniqueLegs, (double)intent.TargetCombinedOdds.Value, maxLegsForTarget);
            if (optimized.Count > 0)
            {
                return optimized;
            }
        }

        // Treat request.MaxLegs strictly as an upper cap; omitted prompt count defaults to 3 (not 10!)
        var targetCount = intent.RequestedCount.HasValue && intent.RequestedCount.Value > 0
            ? Math.Min(intent.RequestedCount.Value, maxAllowed)
            : Math.Min(DefaultStagedLegCount, maxAllowed);
        targetCount = Math.Clamp(targetCount, 1, 15);

        return uniqueLegs.Take(targetCount).ToList();
    }

    private async Task<List<Prediction>> QueryPredictionsAsync(
        QuickSlipParsedIntent intent,
        DateOnly startDate,
        DateOnly endDate,
        bool applyTonightCutoff,
        List<int>? excludePredictionIds,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var query = _dbContext.Predictions
            .AsNoTracking()
            .Where(p => p.IsCurrentRevision && p.WasPublished)
            .Where(p => p.MatchLocalDate >= startDate && p.MatchLocalDate <= endDate);

        if (applyTonightCutoff)
        {
            var eveningCutoff = new TimeOnly(17, 0);
            query = query.Where(p =>
                (p.MatchLocalTime.HasValue && p.MatchLocalTime.Value >= eveningCutoff) ||
                (p.MatchDateTime.HasValue && p.MatchDateTime.Value.Hour >= 16));
        }

        if (excludePredictionIds is { Count: > 0 })
        {
            query = query.Where(p => !excludePredictionIds.Contains(p.Id));
        }

        if (!string.IsNullOrWhiteSpace(intent.LeagueHint))
        {
            var leagueLower = intent.LeagueHint.ToLower();
            query = query.Where(p => p.League.ToLower().Contains(leagueLower));
        }

        if (intent.TeamHints.Count > 0)
        {
            query = query.Where(p => intent.TeamHints.Any(t => p.HomeTeam.Contains(t) || p.AwayTeam.Contains(t)));
        }

        if (intent.RequestedMarkets.Count > 0)
        {
            var categories = intent.RequestedMarkets.Select(m => m.ToCategory()).ToList();
            query = query.Where(p => categories.Contains(p.PredictionCategory));
        }

        var predictions = await query.ToListAsync(ct);

        predictions = predictions
            .Where(p => !UnsupportedFixtureFilter.IsBookingsFixture(p.HomeTeam, p.AwayTeam))
            .Where(p => !p.MatchDateTime.HasValue || p.MatchDateTime.Value > nowUtc.AddMinutes(-5))
            .ToList();

        if (!string.IsNullOrWhiteSpace(intent.OutcomeFilter))
        {
            var outcomeFilter = intent.OutcomeFilter.Trim();
            predictions = predictions
                .Where(p => MatchesOutcomeFilter(p, outcomeFilter))
                .ToList();
        }

        return predictions;
    }

    private static bool MatchesOutcomeFilter(Prediction prediction, string outcomeFilter)
    {
        var outcome = (prediction.PredictedOutcome ?? string.Empty).Trim();
        if (string.Equals(outcomeFilter, "No BTTS", StringComparison.OrdinalIgnoreCase))
        {
            return !string.Equals(prediction.PredictionCategory, "BothTeamsScore", StringComparison.OrdinalIgnoreCase) ||
                   outcome.Equals("No BTTS", StringComparison.OrdinalIgnoreCase) ||
                   outcome.Equals("BTTS No", StringComparison.OrdinalIgnoreCase);
        }

        if (string.Equals(outcomeFilter, "BTTS", StringComparison.OrdinalIgnoreCase))
        {
            return !string.Equals(prediction.PredictionCategory, "BothTeamsScore", StringComparison.OrdinalIgnoreCase) ||
                   (!outcome.Equals("No BTTS", StringComparison.OrdinalIgnoreCase) &&
                    !outcome.Equals("BTTS No", StringComparison.OrdinalIgnoreCase));
        }

        if (string.Equals(outcomeFilter, "Home Win", StringComparison.OrdinalIgnoreCase))
        {
            return !string.Equals(prediction.PredictionCategory, "StraightWin", StringComparison.OrdinalIgnoreCase) ||
                   outcome.Contains("Home", StringComparison.OrdinalIgnoreCase) ||
                   outcome.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                   (!string.IsNullOrWhiteSpace(prediction.HomeTeam) &&
                    outcome.Contains(prediction.HomeTeam, StringComparison.OrdinalIgnoreCase));
        }

        if (string.Equals(outcomeFilter, "Away Win", StringComparison.OrdinalIgnoreCase))
        {
            return !string.Equals(prediction.PredictionCategory, "StraightWin", StringComparison.OrdinalIgnoreCase) ||
                   outcome.Contains("Away", StringComparison.OrdinalIgnoreCase) ||
                   outcome.Equals("2", StringComparison.OrdinalIgnoreCase) ||
                   (!string.IsNullOrWhiteSpace(prediction.AwayTeam) &&
                    outcome.Contains(prediction.AwayTeam, StringComparison.OrdinalIgnoreCase));
        }

        return true;
    }

    private static List<StagedSlipLegDto> SelectTargetOddsCombo(
        IReadOnlyList<StagedSlipLegDto> rankedLegs,
        double targetOdds,
        int maxLegs)
    {
        var priced = rankedLegs
            .Where(l => l.Odds is > 1.02m)
            .Take(MaxBitmaskPool)
            .ToList();

        if (priced.Count == 0)
        {
            return [];
        }

        var n = priced.Count;
        var cap = Math.Clamp(maxLegs, 1, Math.Min(6, n));
        var bestScore = double.NegativeInfinity;
        var bestMask = 0;
        var totalMasks = 1 << n;

        for (var mask = 1; mask < totalMasks; mask++)
        {
            var bits = System.Numerics.BitOperations.PopCount((uint)mask);
            if (bits > cap)
            {
                continue;
            }

            var combinedOdds = 1d;
            var jointProb = 1d;
            for (var i = 0; i < n; i++)
            {
                if ((mask & (1 << i)) == 0) continue;
                combinedOdds *= (double)priced[i].Odds!.Value;
                jointProb *= Math.Clamp((double)(priced[i].ModelProbability ?? 0.65m), 0.15, 0.95);
            }

            if (combinedOdds > targetOdds * 2.0)
            {
                continue;
            }

            var ratio = combinedOdds / targetOdds;
            var deviationPenalty = ratio >= 1d ? (ratio - 1d) * 90d : (1d - ratio) * 135d;
            var score = (jointProb * 100d) - deviationPenalty - (Math.Max(0, bits - 1) * 5d);
            if (score > bestScore)
            {
                bestScore = score;
                bestMask = mask;
            }
        }

        if (bestMask == 0)
        {
            return [];
        }

        var result = new List<StagedSlipLegDto>();
        for (var i = 0; i < n; i++)
        {
            if ((bestMask & (1 << i)) != 0)
            {
                result.Add(priced[i]);
            }
        }

        return result;
    }

    private static decimal? ResolveOddsForPrediction(Prediction prediction, PredictionOddsSnapshot? snapshot, MatchData? matchData)
    {
        // Tier 1: Real captured bookmaker odds from SportyBet snapshot
        if (snapshot is not null && snapshot.DecimalOdds > 1.0)
        {
            return (decimal)Math.Round(snapshot.DecimalOdds, 2);
        }

        // Tier 2: Source market pricing from scraped MatchData (supports BOTH 0..1 probabilities and >1.0 decimal odds)
        if (matchData is not null)
        {
            var cat = prediction.PredictionCategory;
            var outcome = prediction.PredictedOutcome ?? string.Empty;

            double rawValue = cat switch
            {
                "BothTeamsScore" => outcome.Equals("No BTTS", StringComparison.OrdinalIgnoreCase) || outcome.Equals("BTTS No", StringComparison.OrdinalIgnoreCase)
                    ? matchData.BttsNo
                    : matchData.BttsYes,
                "Over1.5Goals" => matchData.OverOnePointFive > 0 ? matchData.OverOnePointFive : 0,
                "Over2.5Goals" => matchData.OverTwoGoals,
                "Under2.5Goals" => matchData.UnderTwoGoals,
                "DoubleChance" => ResolveDoubleChanceMarketValue(matchData, outcome),
                "StraightWin" => outcome.Contains("Home", StringComparison.OrdinalIgnoreCase) ||
                                 outcome.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                                 (!string.IsNullOrWhiteSpace(prediction.HomeTeam) && outcome.Contains(prediction.HomeTeam, StringComparison.OrdinalIgnoreCase))
                    ? matchData.HomeWin
                    : matchData.AwayWin,
                "Draw" => matchData.Draw,
                _ => 0
            };

            var converted = ConvertMarketValueToDecimalOdds(rawValue);
            if (converted.HasValue && converted.Value > 1.0m)
            {
                return converted.Value;
            }
        }

        // Tier 3: Model-derived odds based on Calibrated Confidence / Probability
        var prob = (double)(prediction.ConfidenceScore ?? 0.5m);
        if (prob > 0.05 && prob < 0.98)
        {
            var derived = BetPricingMath.ConvertProbabilityToDecimalOdds(prob);
            if (derived.HasValue && derived.Value > 1.0)
            {
                return (decimal)Math.Round(derived.Value, 2);
            }
        }

        return 1.70m;
    }

    private static double ResolveDoubleChanceMarketValue(MatchData matchData, string outcome)
    {
        var isProb = matchData.HomeWin is > 0 and < 1.0 && matchData.Draw is > 0 and < 1.0;
        if (isProb)
        {
            return outcome switch
            {
                "1X" => matchData.HomeWin + matchData.Draw,
                "X2" => matchData.AwayWin + matchData.Draw,
                "12" => matchData.HomeWin + matchData.AwayWin,
                _ => 0
            };
        }

        return outcome switch
        {
            "1X" when matchData.HomeWin > 1.0 && matchData.Draw > 1.0 => Math.Max(1.10, 1.0 / ((1.0 / matchData.HomeWin) + (1.0 / matchData.Draw))),
            "X2" when matchData.AwayWin > 1.0 && matchData.Draw > 1.0 => Math.Max(1.10, 1.0 / ((1.0 / matchData.AwayWin) + (1.0 / matchData.Draw))),
            "12" when matchData.HomeWin > 1.0 && matchData.AwayWin > 1.0 => Math.Max(1.10, 1.0 / ((1.0 / matchData.HomeWin) + (1.0 / matchData.AwayWin))),
            _ => 0
        };
    }

    private static decimal? ConvertMarketValueToDecimalOdds(double rawValue)
    {
        if (double.IsNaN(rawValue) || double.IsInfinity(rawValue) || rawValue <= 0)
        {
            return null;
        }

        // MatchData stores probabilities in (0, 1); convert to decimal odds cleanly.
        if (rawValue is > 0.03 and < 0.99)
        {
            var derived = BetPricingMath.ConvertProbabilityToDecimalOdds(rawValue);
            return derived.HasValue && derived.Value > 1.01
                ? (decimal)Math.Round(derived.Value, 2)
                : null;
        }

        // If already decimal odds (> 1.01 and realistic <= 50), preserve directly.
        if (rawValue is > 1.01 and <= 50.0)
        {
            return (decimal)Math.Round(rawValue, 2);
        }

        return null;
    }

    private static string BuildSuccessSummary(int legCount, decimal combinedOdds, QuickSlipParsedIntent intent)
    {
        var marketLabel = intent.RequestedMarkets.Count switch
        {
            1 => intent.RequestedMarkets[0].ToDisplayName(),
            > 1 => "mixed market",
            _ => "featured"
        };

        var leagueLabel = !string.IsNullOrWhiteSpace(intent.LeagueHint) ? $" in {intent.LeagueHint}" : "";
        var biasLabel = intent.Bias == "Safe" ? " high-confidence" : intent.Bias == "Value" ? " positive-EV value" : "";
        var timeLabel = intent.IsTonight ? " for tonight" : "";

        var shortfallNotice = intent.RequestedCount.HasValue && legCount < intent.RequestedCount.Value
            ? $" (Found {legCount} of {intent.RequestedCount.Value} requested fixtures on the card)"
            : "";

        return $"Staged {legCount}{biasLabel} {marketLabel} picks{leagueLabel}{timeLabel} with {combinedOdds:F2}x total combined odds.{shortfallNotice}";
    }

    private static string BuildNoMatchExplanation(QuickSlipParsedIntent intent)
    {
        var criteria = new List<string>();
        if (intent.RequestedMarkets.Count > 0)
        {
            criteria.Add($"market ({string.Join(", ", intent.RequestedMarkets.Select(m => m.ToDisplayName()))})");
        }
        if (!string.IsNullOrWhiteSpace(intent.LeagueHint))
        {
            criteria.Add($"league '{intent.LeagueHint}'");
        }
        if (intent.MinOdds.HasValue || intent.MaxOdds.HasValue)
        {
            criteria.Add($"odds range [{intent.MinOdds?.ToString("F2") ?? "any"} - {intent.MaxOdds?.ToString("F2") ?? "any"}]");
        }

        var criteriaStr = criteria.Count > 0 ? string.Join(", ", criteria) : "your specific filters";
        return $"No upcoming unstarted matches currently match {criteriaStr}.";
    }

    private async Task<QuickSlipParsedIntent> TryLlmDisambiguationAsync(
        string userPrompt,
        QuickSlipParsedIntent initial,
        CancellationToken ct)
    {
        try
        {
            var system = """
                You are MatchPredictor Slip Assistant. Convert a natural-language football selection prompt into structured JSON.
                Supported Markets: BothTeamsScore, Over25Goals, Under25Goals, Over15Goals, Over05HalfTime, DoubleChance, StraightWin, Draw.
                Output Schema:
                {
                  "markets": ["BothTeamsScore" | "Over25Goals" | "Under25Goals" | "Over15Goals" | "Over05HalfTime" | "DoubleChance" | "StraightWin" | "Draw"],
                  "outcomeFilter": "Home Win" | "Away Win" | "BTTS" | "No BTTS" | null,
                  "count": number or null,
                  "bias": "Safe" | "Value" | "Balanced",
                  "league": string or null,
                  "teams": [string],
                  "minOdds": number or null,
                  "maxOdds": number or null
                }
                """;

            var fastModel = _llmRouter?.ResolveModelForTier(ModelTier.Fast, _chatClient.Provider, _chatClient.Model);
            var modelOverride = !string.IsNullOrWhiteSpace(fastModel) &&
                                !string.Equals(fastModel, _chatClient.Model, StringComparison.OrdinalIgnoreCase)
                ? fastModel
                : null;

            var result = await _chatClient.CompleteAsync(new ChatCompletionsRequest
            {
                Temperature = 0.0,
                JsonMode = true,
                ReasoningEffort = "none",
                MaxTokens = 300,
                TimeoutSeconds = 8,
                ModelOverride = modelOverride,
                Messages =
                [
                    new ChatCompletionsMessage { Role = "system", Content = system },
                    new ChatCompletionsMessage { Role = "user", Content = userPrompt }
                ]
            }, ct);

            if (result.Success && !string.IsNullOrWhiteSpace(result.Content))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(result.Content);
                var root = doc.RootElement;

                var markets = new List<PredictionMarket>();
                if (root.TryGetProperty("markets", out var mArray) && mArray.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var elem in mArray.EnumerateArray())
                    {
                        var mStr = elem.GetString();
                        if (Enum.TryParse<PredictionMarket>(mStr, true, out var pm))
                        {
                            markets.Add(pm);
                        }
                    }
                }

                int? count = root.TryGetProperty("count", out var cProp) && cProp.ValueKind == System.Text.Json.JsonValueKind.Number
                    ? cProp.GetInt32()
                    : initial.RequestedCount;

                var bias = root.TryGetProperty("bias", out var bProp) ? bProp.GetString() ?? initial.Bias : initial.Bias;
                var league = root.TryGetProperty("league", out var lProp) ? lProp.GetString() ?? initial.LeagueHint : initial.LeagueHint;

                var teams = new List<string>(initial.TeamHints);
                if (root.TryGetProperty("teams", out var tArray) && tArray.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var elem in tArray.EnumerateArray())
                    {
                        if (elem.GetString() is { Length: > 0 } t && !teams.Contains(t)) teams.Add(t);
                    }
                }

                decimal? minOdds = root.TryGetProperty("minOdds", out var minProp) && minProp.ValueKind == System.Text.Json.JsonValueKind.Number ? minProp.GetDecimal() : initial.MinOdds;
                decimal? maxOdds = root.TryGetProperty("maxOdds", out var maxProp) && maxProp.ValueKind == System.Text.Json.JsonValueKind.Number ? maxProp.GetDecimal() : initial.MaxOdds;
                var outcomeFilter = root.TryGetProperty("outcomeFilter", out var outProp) && outProp.ValueKind == System.Text.Json.JsonValueKind.String
                    ? outProp.GetString()
                    : initial.OutcomeFilter;

                var isStillAmbiguous = markets.Count == 0 && teams.Count == 0;
                var questions = isStillAmbiguous
                    ? new List<string> { "Which football market or teams would you like to focus on?" }
                    : new List<string>();

                return new QuickSlipParsedIntent(
                    markets.Count > 0 ? markets : initial.RequestedMarkets,
                    count,
                    minOdds,
                    maxOdds,
                    initial.TargetCombinedOdds,
                    bias,
                    league,
                    teams,
                    initial.TargetDate,
                    isStillAmbiguous,
                    questions,
                    initial.IsTonight,
                    outcomeFilter);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Quick slip LLM disambiguation failed. Keeping deterministic intent.");
        }

        return initial;
    }
}
