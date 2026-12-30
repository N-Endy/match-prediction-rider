using System.Text.Json;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Statistics;
using Microsoft.EntityFrameworkCore;

namespace MatchPredictor.Infrastructure.Services;

/// <summary>
/// Resolves pre-match expected goals (lambda_home, lambda_away) in priority order:
/// 1. ImpliedFromApp (current calibrated ForecastObservations H/D/A + O2.5)
/// 2. DixonColes (statisticalSignal captured in FeatureContributionsJson)
/// 3. ImpliedFromSource (raw sports-ai.dev Excel normalized probabilities)
/// </summary>
public sealed class PreMatchGoalExpectationResolver : IPreMatchGoalExpectationResolver
{
    private readonly ApplicationDbContext _dbContext;

    public PreMatchGoalExpectationResolver(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<(double LambdaHome, double LambdaAway, string Source)?> ResolveAsync(
        string fixtureKey,
        DateOnly matchLocalDate,
        string homeTeam,
        string awayTeam,
        string league,
        CancellationToken cancellationToken = default)
    {
        var observations = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(f =>
                f.FixtureKey == fixtureKey &&
                f.MatchLocalDate == matchLocalDate &&
                f.IsCurrentRevision)
            .Select(f => new
            {
                f.Market,
                f.CalibratedProbability,
                f.FeatureContributionsJson
            })
            .ToListAsync(cancellationToken);

        // 1. Implied from app's calibrated H/D/A + O2.5
        var pH = observations.FirstOrDefault(o => o.Market == PredictionMarket.HomeWin)?.CalibratedProbability;
        var pD = observations.FirstOrDefault(o => o.Market == PredictionMarket.Draw)?.CalibratedProbability;
        var pA = observations.FirstOrDefault(o => o.Market == PredictionMarket.AwayWin)?.CalibratedProbability;
        var pO = observations.FirstOrDefault(o => o.Market == PredictionMarket.Over25Goals)?.CalibratedProbability;

        if (pH.HasValue && pD.HasValue && pA.HasValue && pO.HasValue)
        {
            var solved = ImpliedGoalExpectationSolver.Solve(pH.Value, pD.Value, pA.Value, pO.Value);
            if (solved.HasValue)
            {
                return (solved.Value.Home, solved.Value.Away, "ImpliedFromApp");
            }
        }

        // 2. Statistical Dixon-Coles signal embedded in FeatureContributionsJson
        var json = observations
            .Select(o => o.FeatureContributionsJson)
            .FirstOrDefault(j => !string.IsNullOrWhiteSpace(j) && j.Contains("statisticalSignal", StringComparison.Ordinal));

        if (!string.IsNullOrWhiteSpace(json) && TryReadStatisticalSignal(json, out var statH, out var statD, out var statA, out var statO))
        {
            var solved = ImpliedGoalExpectationSolver.Solve(statH, statD, statA, statO);
            if (solved.HasValue)
            {
                return (solved.Value.Home, solved.Value.Away, "DixonColes");
            }
        }

        // 3. Fallback: implied from raw Excel source probabilities
        var matchData = await _dbContext.MatchDatas
            .AsNoTracking()
            .Where(m => m.FixtureKey == fixtureKey && m.MatchLocalDate == matchLocalDate)
            .FirstOrDefaultAsync(cancellationToken);

        if (matchData is not null &&
            matchData.TryGetNormalizedOneX2(out var src1X2) &&
            matchData.TryGetNormalizedOver25Pair(out var srcO25))
        {
            var solved = ImpliedGoalExpectationSolver.Solve(src1X2.home, src1X2.draw, src1X2.away, srcO25.over25);
            if (solved.HasValue)
            {
                return (solved.Value.Home, solved.Value.Away, "ImpliedFromSource");
            }
        }

        return null;
    }

    private static bool TryReadStatisticalSignal(
        string json,
        out double h,
        out double d,
        out double a,
        out double o25)
    {
        h = d = a = o25 = 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("statisticalSignal", out var stat) ||
                stat.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (TryGet(stat, "homeWin", out h) &&
                TryGet(stat, "draw", out d) &&
                TryGet(stat, "awayWin", out a) &&
                TryGet(stat, "over25", out o25))
            {
                return true;
            }
        }
        catch
        {
            // Ignore malformed JSON and fall through
        }

        return false;
    }

    private static bool TryGet(JsonElement obj, string propName, out double value)
    {
        value = 0;
        if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.Number)
        {
            value = prop.GetDouble();
            return value > 0;
        }

        return false;
    }
}
