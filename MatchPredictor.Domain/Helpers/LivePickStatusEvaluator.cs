using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Helpers;

/// <summary>
/// Evaluates the live status of a pre-match published prediction against the current game state.
/// </summary>
public static class LivePickStatusEvaluator
{
    public static LivePickStatus Evaluate(
        PredictionMarket market,
        string predictedOutcome,
        LiveMatchStateSnapshot state,
        string homeTeam = "Home",
        string awayTeam = "Away")
    {
        if (state.Phase == LivePhase.Void)
        {
            return new LivePickStatus(LivePickStatusKind.Void, "Match void / postponed");
        }

        if (state.Phase == LivePhase.Scheduled)
        {
            return new LivePickStatus(LivePickStatusKind.Pending, "Waiting for kickoff");
        }

        var scoreStr = $"{state.HomeGoals}:{state.AwayGoals}";
        var htScoreStr = state.HtHomeGoals.HasValue && state.HtAwayGoals.HasValue
            ? $"{state.HtHomeGoals.Value}:{state.HtAwayGoals.Value}"
            : null;

        if (state.Phase == LivePhase.Finished)
        {
            var won = MarketOutcomeEvaluator.EvaluateForecastOutcome(
                market, scoreStr, false, predictedOutcome, htScoreStr);
            return won switch
            {
                true => new LivePickStatus(LivePickStatusKind.SettledWon, "Won at FT"),
                false => new LivePickStatus(LivePickStatusKind.SettledLost, "Lost at FT"),
                null => new LivePickStatus(LivePickStatusKind.Pending, "Awaiting score confirmation")
            };
        }

        var total = state.HomeGoals + state.AwayGoals;
        var remainingMin = state.Minute.HasValue ? Math.Max(0, 90 - state.Minute.Value) : (int?)null;
        var remainingSuffix = remainingMin.HasValue ? $" · ~{remainingMin}' left" : string.Empty;

        switch (market)
        {
            case PredictionMarket.Over25Goals:
                if (total >= 3)
                {
                    return new LivePickStatus(LivePickStatusKind.LockedWon, "Landed (3+ goals)");
                }
                var needO25 = 3 - total;
                return new LivePickStatus(
                    LivePickStatusKind.Pending,
                    $"Needs {needO25} more goal{(needO25 == 1 ? "" : "s")}{remainingSuffix}",
                    needO25);

            case PredictionMarket.Under25Goals:
                if (total >= 3)
                {
                    return new LivePickStatus(LivePickStatusKind.LockedLost, "Lost (3+ goals scored)");
                }
                var roomU25 = 2 - total;
                return new LivePickStatus(
                    LivePickStatusKind.Winning,
                    $"Safe while ≤ 2 goals · {roomU25} goal{(roomU25 == 1 ? "" : "s")} of room{remainingSuffix}");

            case PredictionMarket.Over15Goals:
                if (total >= 2)
                {
                    return new LivePickStatus(LivePickStatusKind.LockedWon, "Landed (2+ goals)");
                }
                var needO15 = 2 - total;
                return new LivePickStatus(
                    LivePickStatusKind.Pending,
                    $"Needs {needO15} more goal{(needO15 == 1 ? "" : "s")}{remainingSuffix}",
                    needO15);

            case PredictionMarket.BothTeamsScore:
            {
                var isNoBtts = predictedOutcome.Trim().Equals("No BTTS", StringComparison.OrdinalIgnoreCase) ||
                               predictedOutcome.Trim().Equals("BTTS No", StringComparison.OrdinalIgnoreCase);
                var bothScored = state.HomeGoals > 0 && state.AwayGoals > 0;

                if (!isNoBtts)
                {
                    if (bothScored)
                    {
                        return new LivePickStatus(LivePickStatusKind.LockedWon, "BTTS landed");
                    }
                    if (state.HomeGoals > 0)
                    {
                        return new LivePickStatus(LivePickStatusKind.Pending, $"Needs {awayTeam} to score{remainingSuffix}", 1);
                    }
                    if (state.AwayGoals > 0)
                    {
                        return new LivePickStatus(LivePickStatusKind.Pending, $"Needs {homeTeam} to score{remainingSuffix}", 1);
                    }
                    return new LivePickStatus(LivePickStatusKind.Pending, $"Needs both teams to score{remainingSuffix}", 2);
                }

                if (bothScored)
                {
                    return new LivePickStatus(LivePickStatusKind.LockedLost, "Lost (both teams scored)");
                }
                if (state.HomeGoals > 0)
                {
                    return new LivePickStatus(LivePickStatusKind.Winning, $"Holding · {awayTeam} scoreless so far{remainingSuffix}");
                }
                if (state.AwayGoals > 0)
                {
                    return new LivePickStatus(LivePickStatusKind.Winning, $"Holding · {homeTeam} scoreless so far{remainingSuffix}");
                }
                return new LivePickStatus(LivePickStatusKind.Winning, $"Holding · 0-0 so far{remainingSuffix}");
            }

            case PredictionMarket.Over05HalfTime:
            {
                var htGoals = state.HtHomeGoals.HasValue && state.HtAwayGoals.HasValue
                    ? state.HtHomeGoals.Value + state.HtAwayGoals.Value
                    : (state.Phase == LivePhase.FirstHalf ? total : (int?)null);

                if (htGoals is >= 1)
                {
                    return new LivePickStatus(LivePickStatusKind.LockedWon, "First-half goal landed");
                }
                if (state.Phase is LivePhase.HalfTime or LivePhase.SecondHalf or LivePhase.ExtraTime)
                {
                    return htGoals == 0
                        ? new LivePickStatus(LivePickStatusKind.LockedLost, "Lost (0-0 at HT)")
                        : new LivePickStatus(LivePickStatusKind.Pending, "Awaiting HT score");
                }
                var htRem = state.Minute.HasValue ? Math.Max(0, 45 - state.Minute.Value) : (int?)null;
                var htSuffix = htRem.HasValue ? $" ({htRem}' left in 1H)" : string.Empty;
                return new LivePickStatus(LivePickStatusKind.Pending, $"Needs a first-half goal{htSuffix}", 1);
            }

            case PredictionMarket.HomeWin:
                return EvaluateOneX2(state.HomeGoals, state.AwayGoals, "Home", remainingSuffix);

            case PredictionMarket.AwayWin:
                return EvaluateOneX2(state.HomeGoals, state.AwayGoals, "Away", remainingSuffix);

            case PredictionMarket.Draw:
                return EvaluateOneX2(state.HomeGoals, state.AwayGoals, "Draw", remainingSuffix);

            case PredictionMarket.StraightWin:
            {
                var target = predictedOutcome.Contains("Away", StringComparison.OrdinalIgnoreCase) || predictedOutcome == "2"
                    ? "Away"
                    : "Home";
                return EvaluateOneX2(state.HomeGoals, state.AwayGoals, target, remainingSuffix);
            }

            case PredictionMarket.DoubleChance:
            {
                var norm = (predictedOutcome ?? string.Empty).Trim().ToLowerInvariant();
                var covered = norm switch
                {
                    "x2" or "x/2" or "draw or away" or "draw/away" => state.AwayGoals >= state.HomeGoals,
                    "12" or "1/2" or "home or away" or "home/away" => state.HomeGoals != state.AwayGoals,
                    _ => state.HomeGoals >= state.AwayGoals
                };
                return covered
                    ? new LivePickStatus(LivePickStatusKind.Winning, $"Covered ({predictedOutcome}){remainingSuffix}")
                    : new LivePickStatus(LivePickStatusKind.Losing, $"Not covered ({predictedOutcome}){remainingSuffix}");
            }

            default:
                return new LivePickStatus(LivePickStatusKind.Pending, $"In play{remainingSuffix}");
        }
    }

    private static LivePickStatus EvaluateOneX2(int homeGoals, int awayGoals, string target, string remainingSuffix)
    {
        return target switch
        {
            "Home" => homeGoals > awayGoals
                ? new LivePickStatus(LivePickStatusKind.Winning, $"Leading by {homeGoals - awayGoals}{remainingSuffix}")
                : homeGoals == awayGoals
                    ? new LivePickStatus(LivePickStatusKind.Losing, $"Drawing · needs home goal{remainingSuffix}", 1)
                    : new LivePickStatus(LivePickStatusKind.Losing, $"Trailing by {awayGoals - homeGoals}{remainingSuffix}", awayGoals - homeGoals + 1),

            "Away" => awayGoals > homeGoals
                ? new LivePickStatus(LivePickStatusKind.Winning, $"Leading by {awayGoals - homeGoals}{remainingSuffix}")
                : homeGoals == awayGoals
                    ? new LivePickStatus(LivePickStatusKind.Losing, $"Drawing · needs away goal{remainingSuffix}", 1)
                    : new LivePickStatus(LivePickStatusKind.Losing, $"Trailing by {homeGoals - awayGoals}{remainingSuffix}", homeGoals - awayGoals + 1),

            _ => homeGoals == awayGoals
                ? new LivePickStatus(LivePickStatusKind.Winning, $"Level (Draw holding){remainingSuffix}")
                : new LivePickStatus(LivePickStatusKind.Losing, $"Not level (diff {Math.Abs(homeGoals - awayGoals)}){remainingSuffix}")
        };
    }
}
