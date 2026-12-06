using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Infrastructure.Services;

/// <summary>
/// Converts the upstream AI workbook probabilities into raw market probabilities
/// without applying any historical weighting. Calibration happens separately.
/// </summary>
public class ProbabilityCalculator : IProbabilityCalculator
{
    private readonly ProbabilityCalculatorSettings _settings;

    public ProbabilityCalculator()
        : this(Options.Create(new ProbabilityCalculatorSettings()))
    {
    }

    public ProbabilityCalculator(IOptions<ProbabilityCalculatorSettings> settings)
    {
        _settings = settings.Value;
    }

    public MatchProbabilities CalculateProbabilities(MatchData match)
    {
        return BuildProbabilityModel(match, _settings);
    }

    public double CalculateBttsProbability(MatchData match)
    {
        return CalculateProbabilities(match).Btts;
    }

    public double CalculateOverTwoGoalsProbability(MatchData match)
    {
        return CalculateProbabilities(match).Over25;
    }

    public double CalculateUnderTwoGoalsProbability(MatchData match)
    {
        return CalculateProbabilities(match).Under25;
    }

    public double CalculateHomeWinProbability(MatchData match)
    {
        return CalculateProbabilities(match).HomeWin;
    }

    public double CalculateAwayWinProbability(MatchData match)
    {
        return CalculateProbabilities(match).AwayWin;
    }

    private static MatchProbabilities BuildProbabilityModel(MatchData match, ProbabilityCalculatorSettings settings)
    {
        var (homeWinSource, drawSource, awayWinSource) = GetNormalizedOneX2(match);
        var totalXg = EstimateTotalXg(match, settings);
        if (totalXg <= 0)
        {
            var hasOverUnder = match.TryGetNormalizedOver25Pair(out var overUnder25);
            var sourceOver25 = hasOverUnder ? overUnder25.over25 : 0.0;
            var sourceUnder25 = hasOverUnder ? Math.Clamp(1.0 - sourceOver25, 0.0, 1.0) : 0.0;
            var sourceOver15 = match.OverOnePointFive > 0 ? match.OverOnePointFive : (sourceOver25 > 0 ? Math.Min(sourceOver25 + 0.20, 1.0) : 0.0);
            var fallbackOver05Ht = sourceOver15 > 0
                ? Math.Clamp(sourceOver15 * 0.86, 0.0, 0.92)
                : (sourceOver25 > 0 ? Math.Clamp(sourceOver25 + 0.14, 0.0, 0.92) : 0.0);
            return new MatchProbabilities(
                Btts: match.TryGetNormalizedBttsPair(out var bttsPair) ? bttsPair.yes : 0.0,
                Over25: sourceOver25,
                Under25: sourceUnder25,
                Draw: drawSource,
                HomeWin: homeWinSource,
                AwayWin: awayWinSource,
                Over15: sourceOver15,
                DoubleChance1X: Math.Clamp(homeWinSource + drawSource, 0.0, 1.0),
                DoubleChanceX2: Math.Clamp(awayWinSource + drawSource, 0.0, 1.0),
                DoubleChance12: Math.Clamp(homeWinSource + awayWinSource, 0.0, 1.0),
                Over05HalfTime: fallbackOver05Ht);
        }

        var strengthBias = EstimateStrengthBias(match, homeWinSource, awayWinSource);
        var homeShare = Math.Clamp(0.5 + (strengthBias * (0.33 * (1.0 - (drawSource * 0.35)))), 0.18, 0.82);
        var homeXg = Math.Max(totalXg * homeShare, 0.05);
        var awayXg = Math.Max(totalXg - homeXg, 0.05);
        var poisson = ComputePoissonOutcomeModel(homeXg, awayXg, settings.DixonColesRho);

        var over25 = BlendAvailable(
            (match.TryGetNormalizedOver25Pair(out var overPair) ? overPair.over25 : (double?)null, settings.Over25SourceWeight),
            (poisson.Over25, settings.Over25PoissonWeight));

        var provisionalHomeWin = BlendAvailable(
            (homeWinSource > 0 ? homeWinSource : (double?)null, settings.WinSourceWeight),
            (TryEstimateHandicapWinProbability(match, drawSource, isHome: true), settings.WinHandicapWeight),
            (poisson.HomeWin, settings.WinPoissonWeight));
        var provisionalAwayWin = BlendAvailable(
            (awayWinSource > 0 ? awayWinSource : (double?)null, settings.WinSourceWeight),
            (TryEstimateHandicapWinProbability(match, drawSource, isHome: false), settings.WinHandicapWeight),
            (poisson.AwayWin, settings.WinPoissonWeight));
        var provisionalDraw = BlendAvailable(
            (drawSource > 0 ? drawSource : (double?)null, settings.DrawSourceWeight),
            (poisson.Draw, settings.DrawPoissonWeight));

        var (homeWin, draw, awayWin) = ApplyAnchoredOneX2Blend(
            match,
            homeWinSource,
            drawSource,
            awayWinSource,
            provisionalHomeWin,
            provisionalDraw,
            provisionalAwayWin,
            strengthBias);

        var marginStrength = EstimateMarginStrength(match);
        var competitiveness = Math.Clamp(1.0 - (Math.Abs(strengthBias) * 0.90) - (marginStrength * 0.35), 0.35, 1.0);
        var goalSupport = BlendAvailable(
            (match.OverOnePointFive > 0 ? Math.Clamp(match.OverOnePointFive, 0.0, 1.0) : (double?)null, 0.30),
            (over25, 0.40),
            (poisson.Over25, 0.30));
        var directBtts = match.TryGetNormalizedBttsPair(out var normalizedBtts)
            ? normalizedBtts.yes
            : (double?)null;
        var heuristicBtts = Math.Clamp(
            (poisson.Btts * (0.88 + (0.22 * competitiveness))) +
            ((goalSupport - 0.50) * 0.08),
            0.0,
            1.0);
        var btts = BlendAvailable(
            (directBtts, settings.BttsDirectWeight),
            (heuristicBtts, settings.BttsHeuristicWeight),
            (Math.Clamp(goalSupport * (0.70 + (0.25 * competitiveness)), 0.0, 1.0), settings.BttsGoalSupportWeight));

        // Precision BTTS Gating:
        // 1. Weaker-team scoring floor: BTTS is bottlenecked by the weaker team's offensive expectancy.
        // In lopsided mismatches where minXg < floor, clean sheet risk for the favourite spikes.
        var minXg = Math.Min(homeXg, awayXg);
        if (settings.BttsWeakerTeamFloorXg > 0 && minXg < settings.BttsWeakerTeamFloorXg)
        {
            var asymmetryScale = Math.Clamp(minXg / settings.BttsWeakerTeamFloorXg, 0.60, 1.0);
            btts *= asymmetryScale;
        }

        // 2. Physical Over 1.5 constraint: BTTS requires at least 2 goals (1-1, 2-1, 1-2, etc.).
        // P(BTTS) is mathematically bounded by P(Over 1.5) minus clean-sheet 2-0 / 0-2 mass.
        var effectiveOver15 = match.OverOnePointFive > 0
            ? match.OverOnePointFive
            : (1.0 - (Math.Exp(-totalXg) * (1.0 + totalXg)));
        if (effectiveOver15 > 0)
        {
            btts = Math.Min(btts, effectiveOver15 * 0.92);
        }

        var over15 = BlendAvailable(
            (match.OverOnePointFive > 0 ? match.OverOnePointFive : (double?)null, settings.Over15SourceWeight),
            (poisson.Over15, settings.Over15PoissonWeight));
        if (over15 <= 0 && poisson.Over15 > 0)
        {
            over15 = poisson.Over15;
        }
        if (over25 > 0 && over15 < over25)
        {
            over15 = Math.Min(over25 + 0.15, 0.98);
        }

        var dc1X = Math.Clamp(homeWin + draw, 0.0, 1.0);
        var dcX2 = Math.Clamp(awayWin + draw, 0.0, 1.0);
        var dc12 = Math.Clamp(homeWin + awayWin, 0.0, 1.0);
        var over05HalfTime = ComputeFirstHalfOver05Probability(homeXg, awayXg, settings);

        return new MatchProbabilities(
            Btts: Math.Clamp(btts, 0.0, 1.0),
            Over25: Math.Clamp(over25, 0.0, 1.0),
            Under25: Math.Clamp(1.0 - over25, 0.0, 1.0),
            Draw: Math.Clamp(draw, 0.0, 1.0),
            HomeWin: Math.Clamp(homeWin, 0.0, 1.0),
            AwayWin: Math.Clamp(awayWin, 0.0, 1.0),
            Over15: Math.Clamp(over15, 0.0, 1.0),
            DoubleChance1X: dc1X,
            DoubleChanceX2: dcX2,
            DoubleChance12: dc12,
            Over05HalfTime: over05HalfTime);
    }

    internal static double ComputeFirstHalfOver05Probability(
        double homeXg,
        double awayXg,
        ProbabilityCalculatorSettings settings)
    {
        var share = Math.Clamp(settings.DefaultFirstHalfGoalShare, 0.30, 0.55);
        var lambda1H = Math.Max(homeXg * share, 0.02);
        var mu1H = Math.Max(awayXg * share, 0.02);
        var rho1H = Math.Clamp(settings.FirstHalfDixonColesRho, -0.20, 0.10);

        // Dixon-Coles zero-zero adjustment tau(0, 0) = 1 - lambda * mu * rho
        var tau00 = Math.Max(0.05, 1.0 - (lambda1H * mu1H * rho1H));
        var p00 = Math.Min(0.99, Math.Exp(-(lambda1H + mu1H)) * tau00);
        return Math.Clamp(1.0 - p00, 0.05, 0.96);
    }

    private static double EstimateTotalXg(MatchData match, ProbabilityCalculatorSettings settings)
    {
        var weightedLambdas = new List<(double Lambda, double Weight)>();

        if (match.TryGetNormalizedOver25Pair(out var overUnder25))
        {
            weightedLambdas.Add((InversePoissonOver(overUnder25.over25, threshold: 2), settings.Over25XgWeight));
        }
        else if (match.Over25() > 0)
        {
            weightedLambdas.Add((InversePoissonOver(match.Over25(), threshold: 2), settings.Over25XgWeight));
        }

        if (match.OverOnePointFive > 0)
        {
            weightedLambdas.Add((InversePoissonOver(match.OverOnePointFive, threshold: 1), settings.Over15XgWeight));
        }

        if (match.Over35() > 0)
        {
            weightedLambdas.Add((InversePoissonOver(match.Over35(), threshold: 3), settings.Over35XgWeight));
        }

        if (weightedLambdas.Count == 0)
        {
            return 0.0;
        }

        var totalWeight = weightedLambdas.Sum(item => item.Weight);
        return totalWeight > 0
            ? weightedLambdas.Sum(item => item.Lambda * item.Weight) / totalWeight
            : 0.0;
    }

    private static (double home, double draw, double away) GetNormalizedOneX2(MatchData match)
    {
        if (match.TryGetNormalizedOneX2(out var normalized))
            return normalized;

        var total = Math.Max(match.HomeWin + match.Draw + match.AwayWin, 0.0);
        if (total > 0)
            return (match.HomeWin / total, match.Draw / total, match.AwayWin / total);

        return (0.0, 0.0, 0.0);
    }

    private static double EstimateStrengthBias(MatchData match, double homeWin, double awayWin)
    {
        var weightedSignals = new List<(double Value, double Weight)>
        {
            (homeWin - awayWin, 1.35),
            // Capture how one-sided the non-draw outcomes are without duplicating the raw 1X2 gap.
            (EstimateDecisiveResultLean(homeWin, awayWin), 0.50)
        };

        if (match.TryGetNormalizedAhZeroPair(out var ahZero))
        {
            weightedSignals.Add((ahZero.home - ahZero.away, 0.70));
        }

        if (match.TryGetNormalizedAhMinusHalfPair(out var ahMinusHalf))
        {
            weightedSignals.Add((ahMinusHalf.home - ahMinusHalf.away, 1.00));
        }

        if (match.TryGetNormalizedAhPlusHalfPair(out var ahPlusHalf))
        {
            weightedSignals.Add((ahPlusHalf.home - ahPlusHalf.away, 0.85));
        }

        if (match.TryGetNormalizedAhMinusOnePair(out var ahMinusOne))
        {
            weightedSignals.Add((ahMinusOne.home - ahMinusOne.away, 1.15));
        }

        var totalWeight = weightedSignals.Sum(item => item.Weight);
        if (totalWeight <= 0)
        {
            return 0.0;
        }

        return Math.Clamp(weightedSignals.Sum(item => item.Value * item.Weight) / totalWeight, -1.0, 1.0);
    }

    private static double EstimateDecisiveResultLean(double homeWin, double awayWin)
    {
        var totalWinProbability = homeWin + awayWin;
        if (totalWinProbability <= 0)
        {
            return 0.0;
        }

        return Math.Clamp(((homeWin - awayWin) / totalWinProbability), -1.0, 1.0);
    }

    private static double EstimateMarginStrength(MatchData match)
    {
        if (!match.TryGetNormalizedAhMinusOnePair(out var ahMinusOne))
        {
            return 0.0;
        }

        return Math.Abs(ahMinusOne.home - ahMinusOne.away);
    }

    private static double? TryEstimateHandicapWinProbability(MatchData match, double drawProbability, bool isHome)
    {
        var signals = new List<(double Probability, double Weight)>();

        if (match.TryGetNormalizedAhMinusHalfPair(out var ahMinusHalf))
        {
            signals.Add((isHome ? ahMinusHalf.home : ahMinusHalf.away, 1.00));
        }

        if (match.TryGetNormalizedAhPlusHalfPair(out var ahPlusHalf))
        {
            signals.Add((isHome ? 1.0 - ahPlusHalf.away : 1.0 - ahPlusHalf.home, 0.75));
        }

        if (match.TryGetNormalizedAhZeroPair(out var ahZero))
        {
            signals.Add((((isHome ? ahZero.home : ahZero.away) * (1.0 - drawProbability)), 0.65));
        }

        if (match.TryGetNormalizedAhMinusOnePair(out var ahMinusOne))
        {
            var winByMargin = isHome ? ahMinusOne.home : ahMinusOne.away;
            signals.Add((Math.Clamp(winByMargin + 0.15, 0.0, 1.0), 0.35));
        }

        if (signals.Count == 0)
        {
            return null;
        }

        return BlendAvailable(signals.Select(signal => ((double?)signal.Probability, signal.Weight)).ToArray());
    }

    private static (double home, double draw, double away) ApplyAnchoredOneX2Blend(
        MatchData match,
        double homeSource,
        double drawSource,
        double awaySource,
        double blendedHome,
        double blendedDraw,
        double blendedAway,
        double strengthBias)
    {
        var home = homeSource > 0
            ? homeSource + ((blendedHome - homeSource) * DetermineSideAdjustmentScale(match, homeSource, awaySource, strengthBias, isHome: true))
            : blendedHome;

        var away = awaySource > 0
            ? awaySource + ((blendedAway - awaySource) * DetermineSideAdjustmentScale(match, awaySource, homeSource, strengthBias, isHome: false))
            : blendedAway;

        var draw = drawSource > 0
            ? drawSource + ((blendedDraw - drawSource) * DetermineDrawAdjustmentScale(homeSource, drawSource, awaySource))
            : blendedDraw;

        return NormalizeOneX2(home, draw, away);
    }

    private static double DetermineSideAdjustmentScale(
        MatchData match,
        double sideSource,
        double opposingSource,
        double strengthBias,
        bool isHome)
    {
        var sourceGap = Math.Abs(sideSource - opposingSource);
        var handicapSupport = EstimateHandicapSupport(match, isHome);
        var strengthSupport = isHome ? Math.Max(strengthBias, 0.0) : Math.Max(-strengthBias, 0.0);

        var scale = sideSource switch
        {
            >= 0.78 => 0.34,
            >= 0.68 => 0.24,
            >= 0.58 => 0.16,
            >= 0.48 => 0.10,
            _ => 0.06
        };

        if (!isHome && sideSource < 0.60)
        {
            scale *= 0.70;
        }

        if (sourceGap < 0.10)
        {
            scale *= 0.75;
        }

        if (handicapSupport < -0.05)
        {
            scale *= 0.50;
        }
        else if (handicapSupport > 0.15 || strengthSupport > 0.22)
        {
            scale += 0.05;
        }

        return Math.Clamp(scale, 0.03, 0.40);
    }

    private static double DetermineDrawAdjustmentScale(double homeSource, double drawSource, double awaySource)
    {
        var sourceGap = Math.Abs(homeSource - awaySource);
        var scale = drawSource switch
        {
            >= 0.30 => 0.16,
            >= 0.24 => 0.13,
            _ => 0.10
        };

        if (sourceGap < 0.10)
        {
            scale += 0.03;
        }
        else if (sourceGap > 0.18)
        {
            scale *= 0.65;
        }

        return Math.Clamp(scale, 0.07, 0.20);
    }

    private static double EstimateHandicapSupport(MatchData match, bool isHome)
    {
        var signals = new List<(double Value, double Weight)>();

        if (match.TryGetNormalizedAhZeroPair(out var ahZero))
        {
            signals.Add((((isHome ? ahZero.home : ahZero.away) - (isHome ? ahZero.away : ahZero.home)), 0.55));
        }

        if (match.TryGetNormalizedAhMinusHalfPair(out var ahMinusHalf))
        {
            signals.Add((((isHome ? ahMinusHalf.home : ahMinusHalf.away) - (isHome ? ahMinusHalf.away : ahMinusHalf.home)), 0.95));
        }

        if (match.TryGetNormalizedAhPlusHalfPair(out var ahPlusHalf))
        {
            signals.Add((((isHome ? ahPlusHalf.home : ahPlusHalf.away) - (isHome ? ahPlusHalf.away : ahPlusHalf.home)), 0.70));
        }

        if (match.TryGetNormalizedAhMinusOnePair(out var ahMinusOne))
        {
            signals.Add((((isHome ? ahMinusOne.home : ahMinusOne.away) - (isHome ? ahMinusOne.away : ahMinusOne.home)), 1.05));
        }

        var totalWeight = signals.Sum(signal => signal.Weight);
        if (totalWeight <= 0)
        {
            return 0.0;
        }

        return signals.Sum(signal => signal.Value * signal.Weight) / totalWeight;
    }

    private static (double home, double draw, double away) NormalizeOneX2(double home, double draw, double away)
    {
        home = Math.Clamp(home, 0.0, 1.0);
        draw = Math.Clamp(draw, 0.0, 1.0);
        away = Math.Clamp(away, 0.0, 1.0);

        var total = home + draw + away;
        if (total <= 0)
        {
            return (0.0, 0.0, 0.0);
        }

        return (home / total, draw / total, away / total);
    }

    private static double PoissonTailProbability(double lambda, int threshold)
    {
        var cdf = 0.0;
        for (var k = 0; k <= threshold; k++)
            cdf += PoissonProb(k, lambda);

        return 1.0 - cdf;
    }

    private static double InversePoissonOver(double targetProb, int threshold)
    {
        if (targetProb <= 0)
            return 0.0;

        var targetCdf = Math.Clamp(1.0 - targetProb, 0.01, 0.99);
        var lambda = Math.Max(threshold + 1.0 - targetCdf * (threshold + 1.0), 0.5);

        for (var i = 0; i < 20; i++)
        {
            var cdf = 0.0;
            for (var k = 0; k <= threshold; k++)
                cdf += PoissonProb(k, lambda);

            var error = cdf - targetCdf;
            if (Math.Abs(error) < 1e-6)
                break;

            var derivative = -PoissonProb(threshold, lambda);
            if (Math.Abs(derivative) < 1e-12)
                break;

            lambda = Math.Clamp(lambda - (error / derivative), 0.1, 8.0);
        }

        return Math.Clamp(lambda, 0.1, 8.0);
    }

    private static double PoissonProb(int k, double lambda)
    {
        if (lambda <= 0)
            return k == 0 ? 1.0 : 0.0;

        double factorial = 1.0;
        for (var i = 2; i <= k; i++)
            factorial *= i;

        return Math.Exp(-lambda) * Math.Pow(lambda, k) / factorial;
    }

    private static PoissonOutcomeModel ComputePoissonOutcomeModel(
        double homeLambda,
        double awayLambda,
        double rho = -0.11)
    {
        const int goalCap = 10;
        var homeGoalProbabilities = BuildPoissonDistribution(homeLambda, goalCap);
        var awayGoalProbabilities = BuildPoissonDistribution(awayLambda, goalCap);

        var homeWin = 0.0;
        var draw = 0.0;
        var awayWin = 0.0;
        var over25 = 0.0;
        var over15 = 0.0;
        var btts = 0.0;
        var includedMass = 0.0;

        for (var homeGoals = 0; homeGoals <= goalCap; homeGoals++)
        {
            for (var awayGoals = 0; awayGoals <= goalCap; awayGoals++)
            {
                var probability = homeGoalProbabilities[homeGoals] * awayGoalProbabilities[awayGoals];

                // Dixon-Coles low-score dependency adjustment:
                // Inflates 0-0 and 1-1 scores and deflates 1-0 and 0-1 scores when rho < 0.
                if (rho != 0.0 && homeGoals <= 1 && awayGoals <= 1)
                {
                    var tau = (homeGoals, awayGoals) switch
                    {
                        (0, 0) => Math.Max(1.0 - (homeLambda * awayLambda * rho), 0.0),
                        (0, 1) => Math.Max(1.0 + (homeLambda * rho), 0.0),
                        (1, 0) => Math.Max(1.0 + (awayLambda * rho), 0.0),
                        (1, 1) => Math.Max(1.0 - rho, 0.0),
                        _ => 1.0
                    };
                    probability *= tau;
                }

                includedMass += probability;

                if (homeGoals > awayGoals)
                {
                    homeWin += probability;
                }
                else if (homeGoals == awayGoals)
                {
                    draw += probability;
                }
                else
                {
                    awayWin += probability;
                }

                if (homeGoals + awayGoals >= 3)
                {
                    over25 += probability;
                }

                if (homeGoals + awayGoals >= 2)
                {
                    over15 += probability;
                }

                if (homeGoals > 0 && awayGoals > 0)
                {
                    btts += probability;
                }
            }
        }

        if (includedMass <= 0)
        {
            return new PoissonOutcomeModel(HomeWin: 0.0, Draw: 0.0, AwayWin: 0.0, Over25: 0.0, Btts: 0.0, Over15: 0.0);
        }

        // Normalize by the grid's included mass so any truncated tail (goals > cap) is
        // distributed proportionally across outcomes instead of being dumped into one.
        return new PoissonOutcomeModel(
            HomeWin: Math.Clamp(homeWin / includedMass, 0.0, 1.0),
            Draw: Math.Clamp(draw / includedMass, 0.0, 1.0),
            AwayWin: Math.Clamp(awayWin / includedMass, 0.0, 1.0),
            Over25: Math.Clamp(over25 / includedMass, 0.0, 1.0),
            Btts: Math.Clamp(btts / includedMass, 0.0, 1.0),
            Over15: Math.Clamp(over15 / includedMass, 0.0, 1.0));
    }

    private static double[] BuildPoissonDistribution(double lambda, int goalCap)
    {
        var distribution = new double[goalCap + 1];
        var runningTotal = 0.0;

        for (var goals = 0; goals < goalCap; goals++)
        {
            distribution[goals] = PoissonProb(goals, lambda);
            runningTotal += distribution[goals];
        }

        distribution[goalCap] = Math.Max(0.0, 1.0 - runningTotal);
        return distribution;
    }

    private static double BlendAvailable(params (double? Probability, double Weight)[] inputs)
    {
        var available = inputs
            .Where(input => input.Probability.HasValue)
            .ToList();

        if (available.Count == 0)
        {
            return 0.0;
        }

        var totalWeight = available.Sum(input => input.Weight);
        if (totalWeight <= 0)
        {
            return available.Average(input => input.Probability!.Value);
        }

        return available.Sum(input => input.Probability!.Value * input.Weight) / totalWeight;
    }

    private sealed record PoissonOutcomeModel(
        double HomeWin,
        double Draw,
        double AwayWin,
        double Over25,
        double Btts,
        double Over15);
}
