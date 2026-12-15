using System.Text.Json;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Infrastructure.Services;

public sealed class LineupAvailabilityService : ILineupAvailabilityService
{
    private const double MaxAttackAdjustment = 0.25;
    private const double MaxDefenseAdjustment = 0.25;
    private const double PerMissingStarPenalty = 0.08;
    private const double PerMissingStarterDefensePenalty = 0.06;

    private readonly ApplicationDbContext _db;
    private readonly ILogger<LineupAvailabilityService> _logger;

    public LineupAvailabilityService(
        ApplicationDbContext db,
        ILogger<LineupAvailabilityService> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task<MatchLineupSnapshot?> GetLatestLineupSnapshotAsync(string fixtureKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(fixtureKey))
        {
            return null;
        }

        return await _db.MatchLineupSnapshots
            .AsNoTracking()
            .Where(s => s.FixtureKey == fixtureKey)
            .OrderByDescending(s => s.CapturedAtUtc)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<MatchLineupSnapshot> RecordLineupSnapshotAsync(MatchLineupSnapshot snapshot, CancellationToken ct = default)
    {
        _db.MatchLineupSnapshots.Add(snapshot);
        await _db.SaveChangesAsync(ct);
        return snapshot;
    }

    public LineupImpactAdjustment CalculateLineupAdjustment(
        IReadOnlyList<string> confirmedStarters,
        IReadOnlyList<string> expectedStarters,
        IReadOnlyList<string> missingKeyPlayers)
    {
        var detectedMissing = new List<string>();

        if (missingKeyPlayers != null && missingKeyPlayers.Count > 0)
        {
            detectedMissing.AddRange(missingKeyPlayers);
        }

        if (confirmedStarters != null && confirmedStarters.Count > 0 &&
            expectedStarters != null && expectedStarters.Count > 0)
        {
            var confirmedSet = confirmedStarters
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim().ToLowerInvariant())
                .ToHashSet();

            foreach (var expected in expectedStarters)
            {
                if (string.IsNullOrWhiteSpace(expected))
                {
                    continue;
                }

                var normalized = expected.Trim().ToLowerInvariant();
                if (!confirmedSet.Contains(normalized) &&
                    !detectedMissing.Any(m => m.Equals(expected, StringComparison.OrdinalIgnoreCase)))
                {
                    detectedMissing.Add(expected.Trim());
                }
            }
        }

        if (detectedMissing.Count == 0)
        {
            return new LineupImpactAdjustment(0.0, 0.0, [], "Full regular starting lineup confirmed.");
        }

        var rawAttackDelta = -(detectedMissing.Count * PerMissingStarPenalty);
        var rawDefenseDelta = +(detectedMissing.Count * PerMissingStarterDefensePenalty);

        var clampedAttack = Math.Clamp(rawAttackDelta, -MaxAttackAdjustment, MaxAttackAdjustment);
        var clampedDefense = Math.Clamp(rawDefenseDelta, -MaxDefenseAdjustment, MaxDefenseAdjustment);

        var missingList = string.Join(", ", detectedMissing.Take(3));
        var explanation = $"{detectedMissing.Count} key starter(s) missing ({missingList}). Net attack adjusted by {clampedAttack:P1}.";

        return new LineupImpactAdjustment(
            clampedAttack,
            clampedDefense,
            detectedMissing,
            explanation);
    }

    public async Task ProcessUpcomingConfirmedLineupsAsync(int lookaheadMinutes = 75, CancellationToken ct = default)
    {
        var nowUtc = DateTime.UtcNow;
        var windowEndUtc = nowUtc.AddMinutes(Math.Clamp(lookaheadMinutes, 15, 120));

        var upcomingObservations = await _db.ForecastObservations
            .Where(p => p.IsCurrentRevision && p.IsPublished)
            .Where(p => p.MatchDateTime.HasValue &&
                        p.MatchDateTime.Value >= nowUtc &&
                        p.MatchDateTime.Value <= windowEndUtc)
            .ToListAsync(ct);

        if (upcomingObservations.Count == 0)
        {
            return;
        }

        var fixtureKeys = upcomingObservations.Select(p => p.FixtureKey).Distinct().ToList();
        var lineupSnapshots = await _db.MatchLineupSnapshots
            .AsNoTracking()
            .Where(s => fixtureKeys.Contains(s.FixtureKey) && s.IsConfirmed)
            .OrderByDescending(s => s.CapturedAtUtc)
            .ToListAsync(ct);

        var latestLineups = lineupSnapshots
            .GroupBy(s => s.FixtureKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var throttleMultiplier = await ResolveLineupThrottleMultiplierAsync(ct);
        var mutatedFixtureKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var observation in upcomingObservations)
        {
            if (!latestLineups.TryGetValue(observation.FixtureKey, out var lineup))
            {
                continue;
            }

            try
            {
                var contributions = new Dictionary<string, object>();
                if (!string.IsNullOrWhiteSpace(observation.FeatureContributionsJson) &&
                    observation.FeatureContributionsJson != "{}")
                {
                    try
                    {
                        var parsed = JsonSerializer.Deserialize<Dictionary<string, object>>(observation.FeatureContributionsJson);
                        if (parsed != null)
                        {
                            contributions = parsed;
                        }
                    }
                    catch (JsonException) { }
                }

                // Idempotency guard: lineup-refresh-job runs every 15m over a 75m window.
                // Skip if this exact lineup snapshot and throttle multiplier were already applied.
                var previouslyAppliedSnapshotId = TryReadInt(contributions, "appliedLineupSnapshotId");
                var previouslyAppliedMultiplier = TryReadDouble(contributions, "lineupThrottleMultiplier");
                if (previouslyAppliedSnapshotId.HasValue &&
                    previouslyAppliedSnapshotId.Value == lineup.Id &&
                    previouslyAppliedMultiplier.HasValue &&
                    Math.Abs(previouslyAppliedMultiplier.Value - throttleMultiplier) < 1e-6)
                {
                    continue;
                }

                // Anchor shifts to the original pre-lineup probabilities so repeated runs or
                // updated lineup snapshots never compound shifts on top of prior shifts.
                var baseCalibrated = TryReadDouble(contributions, "preLineupCalibratedProbability")
                    ?? observation.CalibratedProbability;
                var baseCorrected = TryReadDouble(contributions, "preLineupCorrectedProbability")
                    ?? observation.CorrectedProbability;

                var netHomeAdvantage = (lineup.HomeAttackAdjustment - lineup.AwayDefenseAdjustment)
                                     - (lineup.AwayAttackAdjustment - lineup.HomeDefenseAdjustment);
                var netGoalShift = (lineup.HomeAttackAdjustment + lineup.AwayAttackAdjustment)
                                 + (lineup.HomeDefenseAdjustment + lineup.AwayDefenseAdjustment);

                var isNoBtts = observation.Market == PredictionMarket.BothTeamsScore &&
                               string.Equals(observation.PredictedOutcome?.Trim(), "No BTTS", StringComparison.OrdinalIgnoreCase);
                var rawProbShift = observation.Market switch
                {
                    PredictionMarket.HomeWin => netHomeAdvantage * 0.15,
                    PredictionMarket.AwayWin => -netHomeAdvantage * 0.15,
                    PredictionMarket.Over25Goals => netGoalShift * 0.10,
                    PredictionMarket.Under25Goals => -netGoalShift * 0.10,
                    PredictionMarket.Over15Goals => netGoalShift * 0.08,
                    PredictionMarket.Over05HalfTime => netGoalShift * 0.06,
                    PredictionMarket.BothTeamsScore => (isNoBtts ? -1.0 : 1.0) * Math.Min(lineup.HomeAttackAdjustment, lineup.AwayAttackAdjustment) * 0.10,
                    PredictionMarket.Draw => -Math.Abs(netHomeAdvantage) * 0.08,
                    _ => 0.0
                };

                var probShift = rawProbShift * throttleMultiplier;
                var isThrottled = throttleMultiplier <= 0.0;

                contributions["lineupConfirmed"] = true;
                contributions["lineupAdjusted"] = !isThrottled;
                contributions["appliedLineupSnapshotId"] = lineup.Id;
                contributions["lineupThrottleMultiplier"] = throttleMultiplier;
                contributions["lineupThrottled"] = isThrottled;
                contributions["proposedLineupShift"] = Math.Round(rawProbShift, 6);
                if (!contributions.ContainsKey("preLineupCalibratedProbability") && baseCalibrated > 0)
                {
                    contributions["preLineupCalibratedProbability"] = Math.Round(baseCalibrated, 6);
                }
                if (!contributions.ContainsKey("preLineupCorrectedProbability") && baseCorrected > 0)
                {
                    contributions["preLineupCorrectedProbability"] = Math.Round(baseCorrected, 6);
                }
                contributions["homeAttackAdjustment"] = Math.Round(lineup.HomeAttackAdjustment, 4);
                contributions["homeDefenseAdjustment"] = Math.Round(lineup.HomeDefenseAdjustment, 4);
                contributions["awayAttackAdjustment"] = Math.Round(lineup.AwayAttackAdjustment, 4);
                contributions["awayDefenseAdjustment"] = Math.Round(lineup.AwayDefenseAdjustment, 4);

                if (contributions.TryGetValue("isSteamMove", out var steamFlag) &&
                    steamFlag is JsonElement elem && elem.ValueKind == JsonValueKind.True)
                {
                    contributions["isLineupDrivenSteam"] = true;
                }

                observation.FeatureContributionsJson = JsonSerializer.Serialize(contributions);

                if (!isThrottled && Math.Abs(probShift) > 0.0001)
                {
                    if (baseCorrected > 0)
                    {
                        observation.CorrectedProbability = Math.Clamp(baseCorrected + probShift, 0.02, 0.98);
                    }
                    if (baseCalibrated > 0)
                    {
                        observation.CalibratedProbability = Math.Clamp(baseCalibrated + probShift, 0.02, 0.98);
                    }
                    mutatedFixtureKeys.Add(observation.FixtureKey);
                }
                else if (!isThrottled && previouslyAppliedSnapshotId.HasValue)
                {
                    // A newer lineup snapshot cleared the shift back to 0: restore baseline.
                    if (baseCorrected > 0)
                    {
                        observation.CorrectedProbability = baseCorrected;
                    }
                    if (baseCalibrated > 0)
                    {
                        observation.CalibratedProbability = baseCalibrated;
                    }
                    mutatedFixtureKeys.Add(observation.FixtureKey);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to apply lineup adjustment to forecast observation {Id} for fixture {FixtureKey}",
                    observation.Id, observation.FixtureKey);
            }
        }

        if (throttleMultiplier > 0.0 && mutatedFixtureKeys.Count > 0)
        {
            var mutatedObservations = upcomingObservations
                .Where(o => mutatedFixtureKeys.Contains(o.FixtureKey))
                .ToList();

            NormalizeUpcomingObservations(mutatedObservations);

            var matchingPredictions = await _db.Predictions
                .Where(p => mutatedFixtureKeys.Contains(p.FixtureKey) && p.IsCurrentRevision)
                .ToListAsync(ct);

            foreach (var observation in mutatedObservations)
            {
                var matchingPred = matchingPredictions.FirstOrDefault(p =>
                    p.FixtureKey == observation.FixtureKey &&
                    MatchesPredictionMarket(p, observation));

                if (matchingPred != null && observation.CalibratedProbability > 0)
                {
                    matchingPred.ConfidenceScore = (decimal)observation.CalibratedProbability;
                    if (observation.RawProbability > 0)
                    {
                        matchingPred.RawConfidenceScore = (decimal)observation.RawProbability;
                    }
                }
            }
        }

        await _db.SaveChangesAsync(ct);
    }

    private static bool MatchesPredictionMarket(Prediction prediction, ForecastObservation observation)
    {
        if (!PredictionMarketExtensions.TryFromCategory(prediction.PredictionCategory, out var categoryMarket))
        {
            return false;
        }

        if (categoryMarket == PredictionMarket.StraightWin)
        {
            if (observation.Market == PredictionMarket.HomeWin)
            {
                return string.Equals(prediction.PredictedOutcome, "Home Win", StringComparison.OrdinalIgnoreCase);
            }

            if (observation.Market == PredictionMarket.AwayWin)
            {
                return string.Equals(prediction.PredictedOutcome, "Away Win", StringComparison.OrdinalIgnoreCase);
            }
        }

        if (categoryMarket != observation.Market)
        {
            return false;
        }

        return observation.Market is not (PredictionMarket.DoubleChance or PredictionMarket.BothTeamsScore) ||
               string.Equals(prediction.PredictedOutcome, observation.PredictedOutcome, StringComparison.OrdinalIgnoreCase);
    }

    internal static double CalculateThrottleMultiplier(BiasSliceReport? lineupSlice)
    {
        return LineupThrottlePolicy.Evaluate(lineupSlice).Multiplier;
    }

    private static int? TryReadInt(Dictionary<string, object> contributions, string key)
    {
        if (!contributions.TryGetValue(key, out var raw) || raw is null)
        {
            return null;
        }

        if (raw is int i)
        {
            return i;
        }

        if (raw is long l)
        {
            return (int)l;
        }

        if (raw is JsonElement elem && elem.ValueKind == JsonValueKind.Number && elem.TryGetInt32(out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static double? TryReadDouble(Dictionary<string, object> contributions, string key)
    {
        if (!contributions.TryGetValue(key, out var raw) || raw is null)
        {
            return null;
        }

        if (raw is double d)
        {
            return d;
        }

        if (raw is decimal m)
        {
            return (double)m;
        }

        if (raw is JsonElement elem && elem.ValueKind == JsonValueKind.Number && elem.TryGetDouble(out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private async Task<double> ResolveLineupThrottleMultiplierAsync(CancellationToken ct)
    {
        var lineupSlice = await _db.BiasSliceReports
            .AsNoTracking()
            .Where(s => s.SliceDimension == ErrorAttributionService.SliceDimensionLineupEffectiveness)
            .OrderByDescending(s => s.UpdatedAtUtc)
            .FirstOrDefaultAsync(ct);

        var multiplier = CalculateThrottleMultiplier(lineupSlice);
        if (multiplier < 1.0 && lineupSlice is not null)
        {
            _logger.LogInformation(
                "Lineup adjustment auto-throttled to {Multiplier:0.0}x based on 30d LineupEffectiveness (n={Samples}, Brier delta={Delta:+0.000;-0.000;0.000}).",
                multiplier,
                lineupSlice.SampleCount,
                lineupSlice.CalibrationBias);
        }

        return multiplier;
    }

    private static void NormalizeUpcomingObservations(List<ForecastObservation> observations)
    {
        foreach (var group in observations.GroupBy(o => o.FixtureKey))
        {
            var obsList = group.ToList();
            var home = obsList.FirstOrDefault(o => o.Market == PredictionMarket.HomeWin);
            var draw = obsList.FirstOrDefault(o => o.Market == PredictionMarket.Draw);
            var away = obsList.FirstOrDefault(o => o.Market == PredictionMarket.AwayWin);

            if (home != null && draw != null && away != null)
            {
                var sum = home.CalibratedProbability + draw.CalibratedProbability + away.CalibratedProbability;
                if (sum > 0)
                {
                    home.CalibratedProbability = Math.Clamp(home.CalibratedProbability / sum, 0.01, 0.98);
                    draw.CalibratedProbability = Math.Clamp(draw.CalibratedProbability / sum, 0.01, 0.98);
                    away.CalibratedProbability = Math.Clamp(1.0 - home.CalibratedProbability - draw.CalibratedProbability, 0.01, 0.98);
                }

                foreach (var dc in obsList.Where(o => o.Market == PredictionMarket.DoubleChance))
                {
                    var normOutcome = (dc.PredictedOutcome ?? string.Empty).Trim().ToUpperInvariant();
                    dc.CalibratedProbability = normOutcome switch
                    {
                        "1X" or "1/X" => Math.Clamp(home.CalibratedProbability + draw.CalibratedProbability, 0.01, 0.99),
                        "X2" or "X/2" => Math.Clamp(away.CalibratedProbability + draw.CalibratedProbability, 0.01, 0.99),
                        "12" or "1/2" => Math.Clamp(home.CalibratedProbability + away.CalibratedProbability, 0.01, 0.99),
                        _ => dc.CalibratedProbability
                    };
                }
            }

            var over = obsList.FirstOrDefault(o => o.Market == PredictionMarket.Over25Goals);
            var under = obsList.FirstOrDefault(o => o.Market == PredictionMarket.Under25Goals);
            if (over != null && under != null)
            {
                var sum = over.CalibratedProbability + under.CalibratedProbability;
                if (sum > 0)
                {
                    over.CalibratedProbability = Math.Clamp(over.CalibratedProbability / sum, 0.01, 0.98);
                    under.CalibratedProbability = Math.Clamp(1.0 - over.CalibratedProbability, 0.01, 0.98);
                }
            }
        }
    }
}
