using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Models;

namespace MatchPredictor.Infrastructure.Statistics;

public sealed record InPlayModelOutput(
    double RemainingLambdaHome,
    double RemainingLambdaAway,
    double RemainingTimeFraction,
    double HomeWin,
    double Draw,
    double AwayWin,
    double Dc1X,
    double DcX2,
    double Dc12,
    double BttsYes,
    double BttsNo,
    IReadOnlyDictionary<decimal, double> OverLines,
    IReadOnlyDictionary<decimal, double> UnderLines);

/// <summary>
/// Pure time-decayed bivariate Poisson in-play probability model.
/// Adjusts remaining goal intensity for half-split intensity, score-state game effects,
/// and red cards, then integrates over the remaining-goals score matrix (0..10 x 0..10).
/// </summary>
public static class InPlayProbabilityModel
{
    public const string CurrentModelVersion = "inplay-poisson-v1";
    public const double DefaultFirstHalfShare = 0.44;
    private const double AddedTimeFirstHalf = 2.0;
    private const double AddedTimeSecondHalf = 4.0;
    private const double MinRemainingFraction = 0.005;
    private const int MaxAdditionalGoals = 10;

    // Score-state multipliers (literature-informed priors; logged via ModelVersion)
    private const double TrailingBy1Multiplier = 1.15;
    private const double LeadingBy1Multiplier = 0.92;
    private const double TrailingBy2PlusMultiplier = 1.08;
    private const double LeadingBy2PlusMultiplier = 0.95;

    // Per-red-card multipliers (capped at 2 cards per team)
    private const double PenalizedTeamRedMultiplier = 0.70;
    private const double OpponentRedMultiplier = 1.18;

    public static InPlayModelOutput Compute(
        double preMatchLambdaHome,
        double preMatchLambdaAway,
        LiveMatchStateSnapshot state,
        double firstHalfShare = DefaultFirstHalfShare,
        bool naiveBaseline = false)
    {
        var gH = state.HomeGoals;
        var gA = state.AwayGoals;
        var totalNow = gH + gA;
        var lines = BuildRelevantLines(totalNow);

        // Finished match: deterministic 0 / 1 probabilities matching MarketOutcomeEvaluator
        if (state.Phase == LivePhase.Finished)
        {
            var overMap = new Dictionary<decimal, double>();
            var underMap = new Dictionary<decimal, double>();
            foreach (var line in lines)
            {
                var isOver = totalNow > line ? 1.0 : 0.0;
                overMap[line] = isOver;
                underMap[line] = 1.0 - isOver;
            }

            var bttsYes = gH > 0 && gA > 0 ? 1.0 : 0.0;
            var hWin = gH > gA ? 1.0 : 0.0;
            var draw = gH == gA ? 1.0 : 0.0;
            var aWin = gA > gH ? 1.0 : 0.0;

            return new InPlayModelOutput(
                0.0, 0.0, 0.0,
                hWin, draw, aWin,
                hWin + draw, aWin + draw, hWin + aWin,
                bttsYes, 1.0 - bttsYes,
                overMap, underMap);
        }

        var remFraction = ComputeRemainingTimeFraction(
            state.Phase,
            state.Minute,
            state.StoppageMinute,
            naiveBaseline ? 0.50 : Math.Clamp(firstHalfShare, 0.35, 0.55),
            naiveBaseline);

        var (mH, mA) = naiveBaseline
            ? (1.0, 1.0)
            : ComputeStateAndCardMultipliers(gH, gA, state.HomeRedCards, state.AwayRedCards);

        var muH = Math.Max(0.0, preMatchLambdaHome * remFraction * mH);
        var muA = Math.Max(0.0, preMatchLambdaAway * remFraction * mA);

        var poisH = ImpliedGoalExpectationSolver.PoissonVector(muH);
        var poisA = ImpliedGoalExpectationSolver.PoissonVector(muA);

        var pHome = 0.0;
        var pDraw = 0.0;
        var pAway = 0.0;
        var pBtts = 0.0;
        var overAcc = lines.ToDictionary(l => l, _ => 0.0);
        var totalMass = 0.0;

        for (var i = 0; i <= MaxAdditionalGoals; i++)
        {
            var pi = poisH[i];
            var finalH = gH + i;
            for (var j = 0; j <= MaxAdditionalGoals; j++)
            {
                var cell = pi * poisA[j];
                totalMass += cell;

                var finalA = gA + j;
                if (finalH > finalA) pHome += cell;
                else if (finalH == finalA) pDraw += cell;
                else pAway += cell;

                if (finalH > 0 && finalA > 0)
                {
                    pBtts += cell;
                }

                var finalTotal = finalH + finalA;
                foreach (var line in lines)
                {
                    if (finalTotal > line)
                    {
                        overAcc[line] += cell;
                    }
                }
            }
        }

        if (totalMass <= 0)
        {
            totalMass = 1.0;
        }

        pHome = Math.Clamp(pHome / totalMass, 0.0, 1.0);
        pDraw = Math.Clamp(pDraw / totalMass, 0.0, 1.0);
        pAway = Math.Clamp(pAway / totalMass, 0.0, 1.0);
        var simplex = pHome + pDraw + pAway;
        if (simplex > 0)
        {
            pHome /= simplex;
            pDraw /= simplex;
            pAway /= simplex;
        }

        // Already-landed BTTS is exact 1.0
        var bttsYesProb = gH > 0 && gA > 0 ? 1.0 : Math.Clamp(pBtts / totalMass, 0.0, 1.0);
        var bttsNoProb = Math.Clamp(1.0 - bttsYesProb, 0.0, 1.0);

        var finalOvers = new Dictionary<decimal, double>();
        var finalUnders = new Dictionary<decimal, double>();
        foreach (var line in lines)
        {
            var ov = totalNow > line ? 1.0 : Math.Clamp(overAcc[line] / totalMass, 0.0, 1.0);
            finalOvers[line] = ov;
            finalUnders[line] = Math.Clamp(1.0 - ov, 0.0, 1.0);
        }

        return new InPlayModelOutput(
            Math.Round(muH, 4),
            Math.Round(muA, 4),
            Math.Round(remFraction, 4),
            pHome,
            pDraw,
            pAway,
            Math.Clamp(pHome + pDraw, 0.0, 1.0),
            Math.Clamp(pAway + pDraw, 0.0, 1.0),
            Math.Clamp(pHome + pAway, 0.0, 1.0),
            bttsYesProb,
            bttsNoProb,
            finalOvers,
            finalUnders);
    }

    public static double? EvaluatePreMatchPickProbability(
        PredictionMarket market,
        string predictedOutcome,
        InPlayModelOutput output,
        LiveMatchStateSnapshot state)
    {
        switch (market)
        {
            case PredictionMarket.HomeWin:
                return output.HomeWin;
            case PredictionMarket.Draw:
                return output.Draw;
            case PredictionMarket.AwayWin:
                return output.AwayWin;
            case PredictionMarket.StraightWin:
                return predictedOutcome.Contains("Away", StringComparison.OrdinalIgnoreCase) || predictedOutcome == "2"
                    ? output.AwayWin
                    : output.HomeWin;
            case PredictionMarket.Over25Goals:
                return output.OverLines.TryGetValue(2.5m, out var o25) ? o25 : null;
            case PredictionMarket.Under25Goals:
                return output.UnderLines.TryGetValue(2.5m, out var u25) ? u25 : null;
            case PredictionMarket.Over15Goals:
                if (state.HomeGoals + state.AwayGoals >= 2) return 1.0;
                return output.OverLines.TryGetValue(1.5m, out var o15) ? o15 : null;
            case PredictionMarket.BothTeamsScore:
            {
                var isNo = predictedOutcome.Trim().Equals("No BTTS", StringComparison.OrdinalIgnoreCase) ||
                           predictedOutcome.Trim().Equals("BTTS No", StringComparison.OrdinalIgnoreCase);
                return isNo ? output.BttsNo : output.BttsYes;
            }
            case PredictionMarket.DoubleChance:
                return (predictedOutcome ?? string.Empty).Trim().ToLowerInvariant() switch
                {
                    "x2" or "x/2" or "draw or away" or "draw/away" => output.DcX2,
                    "12" or "1/2" or "home or away" or "home/away" => output.Dc12,
                    _ => output.Dc1X
                };
            case PredictionMarket.Over05HalfTime:
                if (state.HtHomeGoals.HasValue && state.HtAwayGoals.HasValue)
                {
                    return state.HtHomeGoals.Value + state.HtAwayGoals.Value >= 1 ? 1.0 : 0.0;
                }
                if (state.Phase == LivePhase.FirstHalf && state.HomeGoals + state.AwayGoals >= 1)
                {
                    return 1.0;
                }
                if (state.Phase is LivePhase.HalfTime or LivePhase.SecondHalf or LivePhase.ExtraTime or LivePhase.Finished)
                {
                    return null;
                }
                return null;
            default:
                return null;
        }
    }

    internal static double ComputeRemainingTimeFraction(
        LivePhase phase,
        int? minute,
        int? stoppageMinute,
        double firstHalfShare,
        bool uniformDecay)
    {
        if (phase == LivePhase.Scheduled)
        {
            return 1.0;
        }

        if (phase == LivePhase.Finished || phase == LivePhase.Void)
        {
            return 0.0;
        }

        if (phase == LivePhase.HalfTime)
        {
            return uniformDecay ? 0.50 : 1.0 - firstHalfShare;
        }

        var t = Math.Max(0, minute ?? (phase == LivePhase.FirstHalf ? 22 : 67));
        var stop = Math.Max(0, stoppageMinute ?? 0);

        if (uniformDecay)
        {
            var effectiveT = Math.Min(90.0, t + (t >= 90 ? stop : 0));
            return Math.Max(MinRemainingFraction, (90.0 - effectiveT) / 90.0);
        }

        if (phase == LivePhase.FirstHalf || t < 45)
        {
            var t1 = Math.Min(45.0 + AddedTimeFirstHalf, t + (t >= 45 ? stop : 0));
            var rem1 = Math.Max(0.0, (45.0 + AddedTimeFirstHalf - t1) / (45.0 + AddedTimeFirstHalf));
            return Math.Max(MinRemainingFraction, firstHalfShare * rem1 + (1.0 - firstHalfShare));
        }

        var t2 = Math.Max(45.0, t + (t >= 90 ? stop : 0));
        var rem2 = Math.Max(0.0, (90.0 + AddedTimeSecondHalf - t2) / (45.0 + AddedTimeSecondHalf));
        return Math.Max(MinRemainingFraction, (1.0 - firstHalfShare) * rem2);
    }

    private static (double HomeMult, double AwayMult) ComputeStateAndCardMultipliers(
        int homeGoals,
        int awayGoals,
        int homeRedCards,
        int awayRedCards)
    {
        var diff = homeGoals - awayGoals;
        var mH = 1.0;
        var mA = 1.0;

        if (diff == 1)
        {
            mH = LeadingBy1Multiplier;
            mA = TrailingBy1Multiplier;
        }
        else if (diff >= 2)
        {
            mH = LeadingBy2PlusMultiplier;
            mA = TrailingBy2PlusMultiplier;
        }
        else if (diff == -1)
        {
            mH = TrailingBy1Multiplier;
            mA = LeadingBy1Multiplier;
        }
        else if (diff <= -2)
        {
            mH = TrailingBy2PlusMultiplier;
            mA = LeadingBy2PlusMultiplier;
        }

        var hCards = Math.Clamp(homeRedCards, 0, 2);
        var aCards = Math.Clamp(awayRedCards, 0, 2);

        if (hCards > 0)
        {
            mH *= Math.Pow(PenalizedTeamRedMultiplier, hCards);
            mA *= Math.Pow(OpponentRedMultiplier, hCards);
        }

        if (aCards > 0)
        {
            mA *= Math.Pow(PenalizedTeamRedMultiplier, aCards);
            mH *= Math.Pow(OpponentRedMultiplier, aCards);
        }

        return (mH, mA);
    }

    private static List<decimal> BuildRelevantLines(int currentTotal)
    {
        var set = new SortedSet<decimal>
        {
            1.5m,
            2.5m,
            currentTotal + 0.5m,
            currentTotal + 1.5m,
            currentTotal + 2.5m
        };
        return set.ToList();
    }
}
