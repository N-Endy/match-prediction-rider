using System.Globalization;
using MatchPredictor.Domain.Models;

namespace MatchPredictor.Infrastructure.Services;

/// <summary>
/// Deterministic slip-curation & bankroll-rollover math engine for AI Chat.
/// Owns exact compounding math, archetype safety gates, joint-probability combo optimization,
/// and multi-tier disjoint slip allocation so the Advisor LLM never has to guess odds math.
/// </summary>
public sealed class AiChatSlipCuratorService
{
    private const int MaxBitmaskPoolSize = 16;

    private static readonly HashSet<string> LowVarianceMarkets = new(StringComparer.OrdinalIgnoreCase)
    {
        "Over1.5Goals",
        "DoubleChance",
        "Over0.5HT",
        "StraightWin"
    };

    public sealed record SlipCurationSpec(
        string SlipId,
        string Title,
        string Archetype,
        string RiskLabel,
        double TargetOdds,
        int MaxLegs,
        decimal? SuggestedStake = null,
        string? CurrencySymbol = null,
        string DefaultStrategyNote = "");

    public sealed record CuratedSlipCandidate(
        SlipCurationSpec Spec,
        IReadOnlyList<AiChatContextBuilder.AiChatContextCandidate> Legs,
        double CombinedOdds,
        decimal? EstimatedReturn,
        IReadOnlyList<string> Warnings);

    public static string ResolveCurrencySymbol(string? currencyCode)
    {
        return (currencyCode ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "USD" or "$" => "$",
            "GBP" or "£" => "£",
            "EUR" or "€" => "€",
            "GHS" or "₵" => "₵",
            "KES" or "KSH" => "KSh ",
            "ZAR" => "R",
            "NGN" or "₦" or "N" or "" => "₦",
            var other => other + " "
        };
    }

    public AiChatRolloverPlan BuildRolloverPlan(
        decimal startingStake,
        decimal targetPayout,
        string? currencyCode = null,
        int? requestedDays = null,
        double? requestedDailyOdds = null)
    {
        var safeStart = Math.Max(1m, Math.Round(startingStake, 2));
        var safeTarget = Math.Max(safeStart * 1.5m, Math.Round(targetPayout, 2));
        var normalizedCode = string.IsNullOrWhiteSpace(currencyCode) ? "NGN" : currencyCode.Trim().ToUpperInvariant();
        var symbol = ResolveCurrencySymbol(normalizedCode);
        var multiplier = (double)(safeTarget / safeStart);

        int primaryDays;
        double primaryDailyOdds;

        if (requestedDays is >= 2)
        {
            primaryDays = Math.Clamp(requestedDays.Value, 2, 30);
            primaryDailyOdds = Math.Round(Math.Pow(multiplier, 1d / primaryDays), 2);
            primaryDailyOdds = Math.Max(1.15, primaryDailyOdds);
        }
        else if (requestedDailyOdds is >= 1.15 and <= 15.0)
        {
            primaryDailyOdds = Math.Round(requestedDailyOdds.Value, 2);
            primaryDays = Math.Clamp((int)Math.Ceiling(Math.Log(multiplier) / Math.Log(primaryDailyOdds)), 2, 30);
            primaryDailyOdds = Math.Round(Math.Pow(multiplier, 1d / primaryDays), 2);
        }
        else
        {
            // Sweet-spot balanced rollover pace (~1.85–2.00 odds/day; e.g. 100x -> 7 days @ 1.93 odds/day)
            primaryDays = Math.Clamp((int)Math.Ceiling(Math.Log(multiplier) / Math.Log(1.95)), 3, 14);
            primaryDailyOdds = Math.Round(Math.Pow(multiplier, 1d / primaryDays), 2);
        }

        // Safer alternative pace (~1.55–1.65 odds/day; e.g. 100x -> 10 days @ 1.59 odds/day)
        int? saferDays = null;
        double? saferDailyOdds = null;
        if (primaryDailyOdds > 1.65 && primaryDays < 20)
        {
            var computedSaferDays = Math.Clamp((int)Math.Ceiling(Math.Log(multiplier) / Math.Log(1.60)), primaryDays + 2, 20);
            var computedSaferOdds = Math.Round(Math.Pow(multiplier, 1d / computedSaferDays), 2);
            if (computedSaferOdds < primaryDailyOdds - 0.08 && computedSaferOdds >= 1.25)
            {
                saferDays = computedSaferDays;
                saferDailyOdds = computedSaferOdds;
            }
        }

        var checkpointDay = Math.Clamp((primaryDays / 2) + 1, 2, Math.Max(2, primaryDays - 1));
        var steps = new List<AiChatRolloverStep>(primaryDays);
        var runningStake = safeStart;
        decimal checkpointReturn = safeStart;

        for (var day = 1; day <= primaryDays; day++)
        {
            var projected = day == primaryDays
                ? Math.Max(safeTarget, Math.Round(runningStake * (decimal)primaryDailyOdds, 0))
                : Math.Round(runningStake * (decimal)primaryDailyOdds, 0);

            var note = day switch
            {
                1 => "Start with highest-conviction low-variance anchors",
                var d when d == checkpointDay => $"Checkpoint: consider banking original {symbol}{safeStart:N0} stake",
                var d when d == primaryDays => $"Target {symbol}{safeTarget:N0} reached",
                _ => "Roll full return into next banker slip"
            };

            if (day == checkpointDay)
            {
                checkpointReturn = projected;
            }

            steps.Add(new AiChatRolloverStep
            {
                Day = day,
                StartStake = runningStake,
                TargetOdds = primaryDailyOdds,
                ProjectedReturn = projected,
                Note = note
            });

            runningStake = projected;
        }

        var checkpointAdvice =
            $"At Day {checkpointDay} (~{symbol}{checkpointReturn:N0}), consider banking your original {symbol}{safeStart:N0} stake (or locking 25% profit) so the rest of the challenge runs risk-free.";

        if (primaryDailyOdds > 2.60)
        {
            checkpointAdvice += $" Note: {primaryDailyOdds:0.00} daily odds over {primaryDays} days carries elevated variance — extending to {(saferDays ?? primaryDays + 3)} days significantly improves survival odds.";
        }

        return new AiChatRolloverPlan
        {
            StartingStake = safeStart,
            TargetPayout = safeTarget,
            CurrencyCode = normalizedCode,
            CurrencySymbol = symbol,
            TotalMultiplier = Math.Round(multiplier, 2),
            PrimaryDays = primaryDays,
            PrimaryDailyOdds = primaryDailyOdds,
            CurrentDay = 1,
            SaferAlternativeDays = saferDays,
            SaferAlternativeDailyOdds = saferDailyOdds,
            CheckpointAdvice = checkpointAdvice,
            Steps = steps
        };
    }

    public CuratedSlipCandidate CurateSlip(
        IReadOnlyList<AiChatContextBuilder.AiChatContextCandidate> candidates,
        SlipCurationSpec spec,
        IReadOnlyCollection<string>? coldPocketTags = null,
        ISet<string>? excludedFixtureKeys = null)
    {
        var coldTags = coldPocketTags ?? [];
        var warnings = new List<string>();
        var isSafeTier = spec.Archetype is "rollover" or "rollover_plan" or "banker" or "safe_banker";
        var isValueTier = spec.Archetype is "value" or "value_slip";
        var isHighOddsTier = spec.Archetype is "high_odds" or "aggressive";

        var bookablePriced = candidates
            .Where(candidate => candidate.CanBook && candidate.EstimatedOdds is > 1.02)
            .Where(candidate => excludedFixtureKeys is null || !excludedFixtureKeys.Contains(AiChatContextBuilder.BuildSameFixtureGroupKey(candidate)))
            .ToList();

        if (bookablePriced.Count == 0)
        {
            return new CuratedSlipCandidate(spec, [], 0d, null, ["No bookable fixtures with stored odds are available for this slip."]);
        }

        // Strict tier filter first
        var strictFiltered = FilterForArchetype(bookablePriced, spec.Archetype, coldTags, strict: true);
        var effectivePool = strictFiltered;

        if (effectivePool.Count < 2 && isSafeTier)
        {
            // Relax single-leg odds ceiling & market whitelist slightly, while STILL blocking high-risk, unpublishable, cold-pocket & Draw legs
            effectivePool = FilterForArchetype(bookablePriced, spec.Archetype, coldTags, strict: false);
        }
        else if (effectivePool.Count == 0)
        {
            effectivePool = FilterForArchetype(bookablePriced, spec.Archetype, coldTags, strict: false);
        }

        // Deduplicate to one best market per fixture
        var uniqueFixturePool = effectivePool
            .GroupBy(AiChatContextBuilder.BuildSameFixtureGroupKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(candidate => ScoreSingleLeg(candidate, spec.Archetype)).First())
            .OrderByDescending(candidate => ScoreSingleLeg(candidate, spec.Archetype))
            .ToList();

        if (uniqueFixturePool.Count == 0)
        {
            warnings.Add($"Today's card does not have enough low-risk fixtures to safely build {spec.Title} without violating safety filters.");
            return new CuratedSlipCandidate(spec, [], 0d, null, warnings);
        }

        var maxLegs = Math.Clamp(spec.MaxLegs, 1, 8);
        var selectedLegs = (maxLegs <= 5 && !isHighOddsTier)
            ? SolveExactJointProbabilityCombo(uniqueFixturePool.Take(MaxBitmaskPoolSize).ToList(), spec.TargetOdds, maxLegs, spec.Archetype)
            : SolveGreedyBeamCombo(uniqueFixturePool.Take(24).ToList(), spec.TargetOdds, maxLegs, spec.Archetype);

        if (selectedLegs.Count == 0)
        {
            selectedLegs = uniqueFixturePool.Take(Math.Min(2, maxLegs)).ToList();
        }

        var combinedOdds = Math.Round(
            selectedLegs.Aggregate(1d, (running, leg) => running * leg.EstimatedOdds!.Value),
            2);

        if (combinedOdds < spec.TargetOdds * 0.85)
        {
            warnings.Add(
                $"{spec.Title} landed at ~{combinedOdds:0.00} odds (under the {spec.TargetOdds:0.00} target) to avoid padding weak or high-risk legs.");
        }
        else if (isValueTier && selectedLegs.Any(leg => (leg.EdgePoints ?? 0d) <= 0d))
        {
            warnings.Add("Some legs were filled from highest-confidence anchors because pure positive-edge supply was limited.");
        }

        decimal? estimatedReturn = spec.SuggestedStake.HasValue && combinedOdds > 1.0
            ? Math.Round(spec.SuggestedStake.Value * (decimal)combinedOdds, 0)
            : null;

        return new CuratedSlipCandidate(spec, selectedLegs, combinedOdds, estimatedReturn, warnings);
    }

    public IReadOnlyList<CuratedSlipCandidate> CurateMultiTierSlips(
        IReadOnlyList<AiChatContextBuilder.AiChatContextCandidate> candidates,
        AiChatNormalizedRequest request,
        IReadOnlyCollection<string>? coldPocketTags = null)
    {
        var requestedCount = Math.Clamp(request.RequestedSlipCount ?? 3, 2, 4);
        var currencySymbol = string.IsNullOrWhiteSpace(request.Currency) ? null : ResolveCurrencySymbol(request.Currency);

        var specs = new List<SlipCurationSpec>
        {
            new(
                SlipId: "slip-safe",
                Title: "Safe Banker Slip (~2.0 Odds)",
                Archetype: "safe_banker",
                RiskLabel: "Low Risk",
                TargetOdds: 2.0,
                MaxLegs: 3,
                SuggestedStake: request.StartingStake,
                CurrencySymbol: currencySymbol,
                DefaultStrategyNote: "Built from low-variance, high-consensus anchors cleared by publish and risk filters."),
            new(
                SlipId: "slip-balanced",
                Title: "Balanced Accumulator (~4.0 Odds)",
                Archetype: "balanced_acca",
                RiskLabel: "Moderate Risk",
                TargetOdds: 4.0,
                MaxLegs: 4,
                SuggestedStake: request.StartingStake,
                CurrencySymbol: currencySymbol,
                DefaultStrategyNote: "Balances strong model conviction with controlled multi-market upside."),
            new(
                SlipId: "slip-value",
                Title: "Value & Edge Slip (~6.0 Odds)",
                Archetype: "value_slip",
                RiskLabel: "Moderate-High Risk",
                TargetOdds: 6.0,
                MaxLegs: 4,
                SuggestedStake: request.StartingStake,
                CurrencySymbol: currencySymbol,
                DefaultStrategyNote: "Prioritizes fixtures where calibrated model probability outprices source market odds."),
            new(
                SlipId: "slip-longshot",
                Title: "High-Odds Acca (~12.0 Odds)",
                Archetype: "high_odds",
                RiskLabel: "High Variance",
                TargetOdds: 12.0,
                MaxLegs: 6,
                SuggestedStake: request.StartingStake,
                CurrencySymbol: currencySymbol,
                DefaultStrategyNote: "Small-stake upside ticket combining higher-return spots across today's published card.")
        };

        var activeSpecs = requestedCount switch
        {
            2 => [specs[0], specs[1]],
            3 => request.RawPrompt.Contains("high", StringComparison.OrdinalIgnoreCase) ||
                 request.RawPrompt.Contains("risky", StringComparison.OrdinalIgnoreCase) ||
                 request.RawPrompt.Contains("longshot", StringComparison.OrdinalIgnoreCase)
                    ? [specs[0], specs[1], specs[3]]
                    : [specs[0], specs[1], specs[2]],
            _ => specs
        };

        var results = new List<CuratedSlipCandidate>(activeSpecs.Count);
        var usedFixtures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var spec in activeSpecs)
        {
            // Prefer disjoint fixtures across slips when supply allows
            var curated = CurateSlip(candidates, spec, coldPocketTags, usedFixtures);

            // If disjoint pool ran dry on a small card, allow overlap with a transparent note
            if (curated.Legs.Count == 0 && usedFixtures.Count > 0)
            {
                curated = CurateSlip(candidates, spec, coldPocketTags, excludedFixtureKeys: null);
                if (curated.Legs.Count > 0)
                {
                    var warningsWithOverlap = curated.Warnings
                        .Append("Some anchor fixtures overlap with earlier slips due to limited card size today.")
                        .ToList();
                    curated = curated with { Warnings = warningsWithOverlap };
                }
            }

            if (curated.Legs.Count > 0)
            {
                foreach (var leg in curated.Legs)
                {
                    usedFixtures.Add(AiChatContextBuilder.BuildSameFixtureGroupKey(leg));
                }

                results.Add(curated);
            }
        }

        return results;
    }

    private static List<AiChatContextBuilder.AiChatContextCandidate> FilterForArchetype(
        IReadOnlyList<AiChatContextBuilder.AiChatContextCandidate> candidates,
        string archetype,
        IReadOnlyCollection<string> coldPocketTags,
        bool strict)
    {
        bool IsColdPocket(AiChatContextBuilder.AiChatContextCandidate candidate) =>
            !string.IsNullOrWhiteSpace(candidate.League) &&
            coldPocketTags.Any(tag => tag.Contains(candidate.League, StringComparison.OrdinalIgnoreCase));

        bool IsSafePublishable(AiChatContextBuilder.AiChatContextCandidate candidate) =>
            candidate.RecommendPublish != false &&
            !string.Equals(candidate.RiskLevel, "high", StringComparison.OrdinalIgnoreCase) &&
            !IsColdPocket(candidate);

        return archetype switch
        {
            "rollover" or "rollover_plan" or "banker" or "safe_banker" => candidates
                .Where(IsSafePublishable)
                .Where(candidate => !string.Equals(candidate.PredictionCategory, "Draw", StringComparison.OrdinalIgnoreCase))
                .Where(candidate => !strict ||
                    (LowVarianceMarkets.Contains(candidate.PredictionCategory) &&
                     candidate.EstimatedOdds <= 1.85 &&
                     candidate.MarginAboveThreshold >= 0.04))
                .ToList(),

            "value" or "value_slip" => candidates
                .Where(candidate => candidate.RecommendPublish != false)
                .Where(candidate => !strict || ((candidate.EdgePoints ?? 0d) > 0d && !string.Equals(candidate.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)))
                .ToList(),

            "balanced" or "balanced_acca" => candidates
                .Where(candidate => candidate.RecommendPublish != false &&
                                    !string.Equals(candidate.RiskLevel, "high", StringComparison.OrdinalIgnoreCase))
                .Where(candidate => !strict || !string.Equals(candidate.PredictionCategory, "Draw", StringComparison.OrdinalIgnoreCase))
                .ToList(),

            _ => candidates
                .Where(candidate => !strict || candidate.RecommendPublish != false)
                .ToList()
        };
    }

    private static List<AiChatContextBuilder.AiChatContextCandidate> SolveExactJointProbabilityCombo(
        IReadOnlyList<AiChatContextBuilder.AiChatContextCandidate> pool,
        double targetOdds,
        int maxLegs,
        string archetype)
    {
        if (pool.Count == 0 || targetOdds <= 1.0)
        {
            return [];
        }

        var n = Math.Min(pool.Count, MaxBitmaskPoolSize);
        var effectiveMaxLegs = Math.Clamp(maxLegs, 1, Math.Min(5, n));
        var bestScore = double.NegativeInfinity;
        var bestCombo = new List<AiChatContextBuilder.AiChatContextCandidate>();

        var totalMasks = 1 << n;
        for (var mask = 1; mask < totalMasks; mask++)
        {
            var legCount = CountBits(mask);
            if (legCount > effectiveMaxLegs)
            {
                continue;
            }

            var combinedOdds = 1d;
            var jointWinProb = 1d;
            var legQualitySum = 0d;
            var leagues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < n; i++)
            {
                if ((mask & (1 << i)) == 0)
                {
                    continue;
                }

                var candidate = pool[i];
                combinedOdds *= candidate.EstimatedOdds ?? 1d;
                jointWinProb *= Math.Clamp(AiChatContextBuilder.ComputeBlendedCoreStrength(candidate), 0.15, 0.96);
                legQualitySum += ScoreSingleLeg(candidate, archetype);
                if (!string.IsNullOrWhiteSpace(candidate.League))
                {
                    leagues.Add(candidate.League);
                }
            }

            // Skip wildly overpriced combinations early
            if (combinedOdds > targetOdds * 2.15)
            {
                continue;
            }

            var meanLegQuality = legQualitySum / legCount;
            var ratio = combinedOdds / targetOdds;
            var oddsDeviationPenalty = ratio >= 1d
                ? (ratio - 1d) * 95d
                : (1d - ratio) * 140d;

            // Penalize unnecessary leg inflation so a clean 2-leg combo beats a padded 4-leg combo
            var legVariancePenalty = Math.Max(0, legCount - 1) * 7.5d;
            var leagueDiversityBonus = legCount > 1 && leagues.Count == legCount ? 4.0d : 0d;

            var score = (jointWinProb * 100d) + (meanLegQuality * 0.45d) - oddsDeviationPenalty - legVariancePenalty + leagueDiversityBonus;
            if (score <= bestScore)
            {
                continue;
            }

            bestScore = score;
            bestCombo.Clear();
            for (var i = 0; i < n; i++)
            {
                if ((mask & (1 << i)) != 0)
                {
                    bestCombo.Add(pool[i]);
                }
            }
        }

        return bestCombo
            .OrderByDescending(candidate => ScoreSingleLeg(candidate, archetype))
            .ToList();
    }

    private static List<AiChatContextBuilder.AiChatContextCandidate> SolveGreedyBeamCombo(
        IReadOnlyList<AiChatContextBuilder.AiChatContextCandidate> pool,
        double targetOdds,
        int maxLegs,
        string archetype)
    {
        if (pool.Count == 0 || targetOdds <= 1.0)
        {
            return [];
        }

        var selected = new List<AiChatContextBuilder.AiChatContextCandidate>();
        var usedIndices = new HashSet<int>();
        var runningOdds = 1d;

        while (selected.Count < maxLegs && usedIndices.Count < pool.Count)
        {
            var remainingRatio = targetOdds / runningOdds;
            if (remainingRatio <= 1.05 && selected.Count >= 2)
            {
                break;
            }

            var bestIdx = -1;
            var bestStepScore = double.NegativeInfinity;

            for (var i = 0; i < pool.Count; i++)
            {
                if (usedIndices.Contains(i))
                {
                    continue;
                }

                var candidate = pool[i];
                var nextOdds = runningOdds * (candidate.EstimatedOdds ?? 1d);
                if (nextOdds > targetOdds * 1.65 && selected.Count >= 2)
                {
                    continue;
                }

                var quality = ScoreSingleLeg(candidate, archetype);
                var progress = Math.Min(nextOdds / targetOdds, 1.15) * 40d;
                var overshootPenalty = nextOdds > targetOdds ? ((nextOdds / targetOdds) - 1d) * 70d : 0d;
                var stepScore = quality + progress - overshootPenalty;

                if (stepScore > bestStepScore)
                {
                    bestStepScore = stepScore;
                    bestIdx = i;
                }
            }

            if (bestIdx < 0)
            {
                break;
            }

            usedIndices.Add(bestIdx);
            selected.Add(pool[bestIdx]);
            runningOdds *= pool[bestIdx].EstimatedOdds ?? 1d;

            if (runningOdds >= targetOdds * 0.94)
            {
                break;
            }
        }

        return selected
            .OrderByDescending(candidate => ScoreSingleLeg(candidate, archetype))
            .ToList();
    }

    private static double ScoreSingleLeg(AiChatContextBuilder.AiChatContextCandidate candidate, string archetype)
    {
        var blendedProb = AiChatContextBuilder.ComputeBlendedCoreStrength(candidate) * 100d;
        var margin = candidate.MarginAboveThreshold * 120d;
        var edge = (candidate.EdgePoints ?? 0d) * (archetype is "value" or "value_slip" ? 7.5d : 3.0d);

        var marketBonus = archetype is "rollover" or "rollover_plan" or "banker" or "safe_banker"
            ? candidate.PredictionCategory switch
            {
                "Over1.5Goals" => 14d,
                "DoubleChance" => 12d,
                "Over0.5HT" => 11d,
                "StraightWin" => 9d,
                _ => -6d
            }
            : 0d;

        var signalBonus = candidate.SignalBreakdown?.SignalAgreement?.AllSignalsAlign == true
            ? 8d
            : candidate.SignalBreakdown?.SignalAgreement?.ModelDivergesFromBookmaker == true
                ? -6d
                : 0d;

        var riskPenalty = string.Equals(candidate.RiskLevel, "high", StringComparison.OrdinalIgnoreCase)
            ? -35d
            : string.Equals(candidate.RiskLevel, "medium", StringComparison.OrdinalIgnoreCase)
                ? -5d
                : 4d;

        return blendedProb + margin + edge + marketBonus + signalBonus + riskPenalty;
    }

    private static int CountBits(int value)
    {
        var count = 0;
        while (value != 0)
        {
            count += value & 1;
            value >>= 1;
        }

        return count;
    }
}
