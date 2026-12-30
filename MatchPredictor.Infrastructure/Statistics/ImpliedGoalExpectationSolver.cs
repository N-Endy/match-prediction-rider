namespace MatchPredictor.Infrastructure.Statistics;

/// <summary>
/// Recovers pre-match expected goals (lambda_home, lambda_away) from 1X2 + Over 2.5
/// probabilities via coarse-to-fine grid search over a bivariate Poisson score matrix
/// with optional Dixon-Coles low-score correlation parameter rho.
/// </summary>
public static class ImpliedGoalExpectationSolver
{
    public const double MaxAcceptedError = 0.01;
    private const int MaxGoals = 10;
    private const double MinLambda = 0.15;
    private const double MaxLambda = 4.00;
    private const double CoarseStep = 0.05;
    private const double FineStep = 0.01;
    private const double FineRadius = 0.10;

    public static (double Home, double Away, double Error)? Solve(
        double pHome,
        double pDraw,
        double pAway,
        double pOver25,
        double rho = 0.0)
    {
        if (pHome <= 0 || pDraw <= 0 || pAway <= 0 || pOver25 <= 0 || pOver25 >= 1)
        {
            return null;
        }

        var sum1X2 = pHome + pDraw + pAway;
        if (sum1X2 <= 0)
        {
            return null;
        }

        var targetH = pHome / sum1X2;
        var targetD = pDraw / sum1X2;
        var targetA = pAway / sum1X2;
        var targetO25 = Math.Clamp(pOver25, 0.01, 0.99);

        var bestH = 1.3;
        var bestA = 1.1;
        var bestErr = double.MaxValue;

        // Coarse grid
        for (var lh = MinLambda; lh <= MaxLambda + 1e-9; lh += CoarseStep)
        {
            var poisH = PoissonVector(lh);
            for (var la = MinLambda; la <= MaxLambda + 1e-9; la += CoarseStep)
            {
                var err = EvaluateError(poisH, PoissonVector(la), lh, la, rho, targetH, targetD, targetA, targetO25);
                if (err < bestErr)
                {
                    bestErr = err;
                    bestH = lh;
                    bestA = la;
                }
            }
        }

        // Fine local refinement
        var hStart = Math.Max(MinLambda, bestH - FineRadius);
        var hEnd = Math.Min(MaxLambda, bestH + FineRadius);
        var aStart = Math.Max(MinLambda, bestA - FineRadius);
        var aEnd = Math.Min(MaxLambda, bestA + FineRadius);

        for (var lh = hStart; lh <= hEnd + 1e-9; lh += FineStep)
        {
            var poisH = PoissonVector(lh);
            for (var la = aStart; la <= aEnd + 1e-9; la += FineStep)
            {
                var err = EvaluateError(poisH, PoissonVector(la), lh, la, rho, targetH, targetD, targetA, targetO25);
                if (err < bestErr)
                {
                    bestErr = err;
                    bestH = lh;
                    bestA = la;
                }
            }
        }

        if (bestErr > MaxAcceptedError)
        {
            return null;
        }

        return (Math.Round(bestH, 3), Math.Round(bestA, 3), bestErr);
    }

    internal static double[] PoissonVector(double lambda)
    {
        var vec = new double[MaxGoals + 1];
        var p = Math.Exp(-lambda);
        vec[0] = p;
        for (var k = 1; k <= MaxGoals; k++)
        {
            p *= lambda / k;
            vec[k] = p;
        }

        return vec;
    }

    private static double EvaluateError(
        double[] poisH,
        double[] poisA,
        double lh,
        double la,
        double rho,
        double targetH,
        double targetD,
        double targetA,
        double targetO25)
    {
        var pH = 0.0;
        var pD = 0.0;
        var pA = 0.0;
        var pO25 = 0.0;
        var totalMass = 0.0;

        for (var h = 0; h <= MaxGoals; h++)
        {
            var ph = poisH[h];
            for (var a = 0; a <= MaxGoals; a++)
            {
                var cell = ph * poisA[a];
                if (rho != 0.0 && h <= 1 && a <= 1)
                {
                    cell *= DixonColesTau(h, a, lh, la, rho);
                }

                if (cell <= 0)
                {
                    continue;
                }

                totalMass += cell;
                if (h > a) pH += cell;
                else if (h == a) pD += cell;
                else pA += cell;

                if (h + a > 2) pO25 += cell;
            }
        }

        if (totalMass <= 0)
        {
            return double.MaxValue;
        }

        pH /= totalMass;
        pD /= totalMass;
        pA /= totalMass;
        pO25 /= totalMass;

        var dH = pH - targetH;
        var dD = pD - targetD;
        var dA = pA - targetA;
        var dO = pO25 - targetO25;
        return dH * dH + dD * dD + dA * dA + dO * dO;
    }

    private static double DixonColesTau(int home, int away, double lh, double la, double rho) =>
        (home, away) switch
        {
            (0, 0) => Math.Max(0.0, 1.0 - lh * la * rho),
            (0, 1) => Math.Max(0.0, 1.0 + lh * rho),
            (1, 0) => Math.Max(0.0, 1.0 + la * rho),
            (1, 1) => Math.Max(0.0, 1.0 - rho),
            _ => 1.0
        };
}
