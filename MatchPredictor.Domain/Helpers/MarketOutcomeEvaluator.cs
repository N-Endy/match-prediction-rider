using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Helpers;

/// <summary>
/// Single source of truth for parsing regular-time / half-time scores and evaluating
/// pre-match, source-comparison, and in-play market outcomes.
/// </summary>
public static class MarketOutcomeEvaluator
{
    public static bool TryParseScore(string? score, out int home, out int away)
    {
        home = 0;
        away = 0;
        if (string.IsNullOrWhiteSpace(score))
        {
            return false;
        }

        var normalized = score.Replace("–", "-").Replace("—", "-").Trim();
        var parts = normalized.Contains(':')
            ? normalized.Split(':', StringSplitOptions.TrimEntries)
            : normalized.Split('-', StringSplitOptions.TrimEntries);

        if (parts.Length != 2)
        {
            return false;
        }

        return int.TryParse(parts[0], out home) &&
               int.TryParse(parts[1], out away) &&
               home >= 0 &&
               away >= 0;
    }

    public static bool IsVoidOrPostponedScore(string? score)
    {
        var normalized = (score ?? string.Empty).Trim().ToLowerInvariant();
        return normalized is "postp." or "postp" or "postponed" or "pst"
            or "susp." or "susp" or "suspended"
            or "canc." or "canc" or "cancelled" or "canceled"
            or "abandoned" or "abd" or "abd." or "aband."
            or "int." or "int" or "interrupted"
            or "void" or "awd" or "wo";
    }

    public static bool? EvaluateForecastOutcome(
        PredictionMarket market,
        string? score,
        bool bttsLabel = false,
        string? predictedOutcome = null,
        string? halfTimeScore = null)
    {
        switch (market)
        {
            case PredictionMarket.BothTeamsScore:
            {
                var bttsYes = TryParseScore(score, out var homeGoals, out var awayGoals)
                    ? homeGoals > 0 && awayGoals > 0
                    : bttsLabel;
                var normalized = (predictedOutcome ?? string.Empty).Trim();
                var isNoBtts = normalized.Equals("No BTTS", StringComparison.OrdinalIgnoreCase) ||
                               normalized.Equals("BTTS No", StringComparison.OrdinalIgnoreCase) ||
                               normalized.Equals("No", StringComparison.OrdinalIgnoreCase);
                return isNoBtts ? !bttsYes : bttsYes;
            }

            case PredictionMarket.Over25Goals:
                return TryParseScore(score, out var homeOver, out var awayOver)
                    ? homeOver + awayOver > 2
                    : null;

            case PredictionMarket.Under25Goals:
                return TryParseScore(score, out var homeUnder, out var awayUnder)
                    ? homeUnder + awayUnder <= 2
                    : null;

            case PredictionMarket.Draw:
                return TryParseScore(score, out var homeDraw, out var awayDraw)
                    ? homeDraw == awayDraw
                    : null;

            case PredictionMarket.HomeWin:
                return TryParseScore(score, out var homeWin, out var awayWin)
                    ? homeWin > awayWin
                    : null;

            case PredictionMarket.AwayWin:
                return TryParseScore(score, out var homeAway, out var awayAway)
                    ? awayAway > homeAway
                    : null;

            case PredictionMarket.StraightWin:
                if (!TryParseScore(score, out var swHome, out var swAway))
                {
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(predictedOutcome))
                {
                    if (predictedOutcome.Contains("Home", StringComparison.OrdinalIgnoreCase) || predictedOutcome == "1")
                    {
                        return swHome > swAway;
                    }

                    if (predictedOutcome.Contains("Away", StringComparison.OrdinalIgnoreCase) || predictedOutcome == "2")
                    {
                        return swAway > swHome;
                    }
                }

                return swHome != swAway;

            case PredictionMarket.Over15Goals:
                return TryParseScore(score, out var homeO15, out var awayO15)
                    ? homeO15 + awayO15 >= 2
                    : null;

            case PredictionMarket.DoubleChance:
                if (TryParseScore(score, out var homeDc, out var awayDc))
                {
                    var norm = (predictedOutcome ?? string.Empty).Trim().ToLowerInvariant();
                    return norm switch
                    {
                        "1x" or "1/x" or "home or draw" or "home/draw" => homeDc >= awayDc,
                        "x2" or "x/2" or "draw or away" or "draw/away" => awayDc >= homeDc,
                        "12" or "1/2" or "home or away" or "home/away" => homeDc != awayDc,
                        _ => homeDc >= awayDc
                    };
                }
                return null;

            case PredictionMarket.Over05HalfTime:
                return !string.IsNullOrWhiteSpace(halfTimeScore) && TryParseScore(halfTimeScore, out var htHome, out var htAway)
                    ? htHome + htAway >= 1
                    : null;

            default:
                return null;
        }
    }

    public static bool? EvaluatePickOutcome(string? pickLabel, string? score)
    {
        if (string.IsNullOrWhiteSpace(pickLabel) || !TryParseScore(score, out var home, out var away))
        {
            return null;
        }

        return pickLabel.Trim().ToLowerInvariant() switch
        {
            "home win" or "home" or "1" => home > away,
            "draw" or "x" => home == away,
            "away win" or "away" or "2" => away > home,
            "over 2.5" => home + away > 2,
            "under 2.5" => home + away <= 2,
            "over 1.5" => home + away >= 2,
            "under 1.5" => home + away <= 1,
            "btts" or "btts yes" => home > 0 && away > 0,
            "no btts" or "btts no" => home == 0 || away == 0,
            "1x" => home >= away,
            "x2" => away >= home,
            "12" => home != away,
            _ => null
        };
    }

    public static bool? EvaluateLiveMarketOutcome(LiveMarket market, decimal? line, int homeGoals, int awayGoals)
    {
        var total = homeGoals + awayGoals;
        return market switch
        {
            LiveMarket.OverLine => line.HasValue ? total > line.Value : null,
            LiveMarket.UnderLine => line.HasValue ? total < line.Value : null,
            LiveMarket.BttsYes => homeGoals > 0 && awayGoals > 0,
            LiveMarket.BttsNo => homeGoals == 0 || awayGoals == 0,
            LiveMarket.HomeWin => homeGoals > awayGoals,
            LiveMarket.Draw => homeGoals == awayGoals,
            LiveMarket.AwayWin => awayGoals > homeGoals,
            LiveMarket.Dc1X => homeGoals >= awayGoals,
            LiveMarket.DcX2 => awayGoals >= homeGoals,
            LiveMarket.Dc12 => homeGoals != awayGoals,
            _ => null
        };
    }

    public static bool? EvaluateLiveMarketOutcome(LiveMarket market, decimal? line, string? regularTimeScore)
    {
        if (!TryParseScore(regularTimeScore, out var homeGoals, out var awayGoals))
        {
            return null;
        }

        return EvaluateLiveMarketOutcome(market, line, homeGoals, awayGoals);
    }
}
