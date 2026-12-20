namespace MatchPredictor.Infrastructure.Statistics;

/// <summary>
/// Pool-adjacent-violators isotonic regression for probability calibration.
/// </summary>
public static class IsotonicRegression
{
    public sealed record Knot(double Input, double Output);

    public const double DefaultTailPriorWeight = 5.0;
    public const double DefaultMinOutputProbability = 0.02;
    public const double DefaultMaxOutputProbability = 0.98;

    public static IReadOnlyList<Knot> Fit(IReadOnlyList<(double Input, bool Outcome, double Weight)> samples) =>
        FitRegularized(samples, priorWeight: 0.0, minOutput: 0.0, maxOutput: 1.0);

    /// <summary>
    /// Fits a monotone isotonic step curve with Empirical-Bayes shrinkage on each PAV block toward
    /// the block's weighted mean input probability and clamps extreme tail outputs to prevent
    /// degenerate 0.0/1.0 probabilities on sparse tails.
    /// </summary>
    public static IReadOnlyList<Knot> FitRegularized(
        IReadOnlyList<(double Input, bool Outcome, double Weight)> samples,
        double priorWeight = DefaultTailPriorWeight,
        double minOutput = DefaultMinOutputProbability,
        double maxOutput = DefaultMaxOutputProbability)
    {
        if (samples.Count == 0)
        {
            return [];
        }

        var ordered = samples
            .OrderBy(sample => sample.Input)
            .Select(sample => (Input: Math.Clamp(sample.Input, 0.0, 1.0), Rate: sample.Outcome ? 1.0 : 0.0, Weight: Math.Max(sample.Weight, 1e-6)))
            .ToList();

        var values = ordered.Select(item => item.Rate).ToArray();
        var weights = ordered.Select(item => item.Weight).ToArray();
        var inputs = ordered.Select(item => item.Input).ToArray();

        PoolAdjacentViolators(values, weights);

        if (priorWeight > 0.0)
        {
            var blockStarts = new List<int>();
            var blockEnds = new List<int>();
            var blockShrunkValues = new List<double>();
            var blockTotalWeights = new List<double>();

            var blockStart = 0;
            for (var i = 1; i <= values.Length; i++)
            {
                if (i == values.Length || Math.Abs(values[i] - values[blockStart]) > 1e-9)
                {
                    var end = i - 1;
                    var wSum = 0.0;
                    var xWeightedSum = 0.0;
                    for (var j = blockStart; j <= end; j++)
                    {
                        wSum += weights[j];
                        xWeightedSum += inputs[j] * weights[j];
                    }

                    var meanInput = wSum > 0 ? xWeightedSum / wSum : inputs[blockStart];
                    var shrunk = ((wSum * values[blockStart]) + (priorWeight * meanInput)) / (wSum + priorWeight);
                    blockStarts.Add(blockStart);
                    blockEnds.Add(end);
                    blockShrunkValues.Add(shrunk);
                    blockTotalWeights.Add(wSum + priorWeight);
                    blockStart = i;
                }
            }

            var blockValuesArray = blockShrunkValues.ToArray();
            var blockWeightsArray = blockTotalWeights.ToArray();
            PoolAdjacentViolators(blockValuesArray, blockWeightsArray);

            for (var b = 0; b < blockStarts.Count; b++)
            {
                for (var j = blockStarts[b]; j <= blockEnds[b]; j++)
                {
                    values[j] = blockValuesArray[b];
                }
            }
        }

        var knots = new List<Knot>();
        var start = 0;
        for (var i = 1; i <= values.Length; i++)
        {
            if (i == values.Length || Math.Abs(values[i] - values[start]) > 1e-9)
            {
                var blockVal = Math.Clamp(values[start], minOutput, maxOutput);
                knots.Add(new Knot(inputs[start], blockVal));
                var end = i - 1;
                if (end > start && inputs[end] > inputs[start] + 1e-9)
                {
                    knots.Add(new Knot(inputs[end], blockVal));
                }
                start = i;
            }
        }

        return knots;
    }

    public static double Apply(double input, IReadOnlyList<Knot> knots)
    {
        if (knots.Count == 0)
        {
            return input;
        }

        if (input <= knots[0].Input)
        {
            return knots[0].Output;
        }

        if (input >= knots[^1].Input)
        {
            return knots[^1].Output;
        }

        for (var i = 1; i < knots.Count; i++)
        {
            if (input <= knots[i].Input)
            {
                var left = knots[i - 1];
                var right = knots[i];
                if (Math.Abs(right.Input - left.Input) < 1e-9)
                {
                    return right.Output;
                }

                var t = (input - left.Input) / (right.Input - left.Input);
                return Math.Clamp(left.Output + (t * (right.Output - left.Output)), 0.0, 1.0);
            }
        }

        return knots[^1].Output;
    }

    private static void PoolAdjacentViolators(double[] values, double[] weights)
    {
        var n = values.Length;
        var blockStart = new int[n];
        var blockEnd = new int[n];
        var blockWeight = new double[n];
        var blockValue = new double[n];
        var blockCount = 0;

        for (var i = 0; i < n; i++)
        {
            blockStart[blockCount] = i;
            blockEnd[blockCount] = i;
            blockWeight[blockCount] = weights[i];
            blockValue[blockCount] = values[i];
            blockCount++;

            while (blockCount > 1 && blockValue[blockCount - 2] > blockValue[blockCount - 1])
            {
                var mergedWeight = blockWeight[blockCount - 2] + blockWeight[blockCount - 1];
                var mergedValue = ((blockValue[blockCount - 2] * blockWeight[blockCount - 2]) +
                                   (blockValue[blockCount - 1] * blockWeight[blockCount - 1])) / mergedWeight;
                blockEnd[blockCount - 2] = blockEnd[blockCount - 1];
                blockWeight[blockCount - 2] = mergedWeight;
                blockValue[blockCount - 2] = mergedValue;
                blockCount--;
            }
        }

        var index = 0;
        for (var block = 0; block < blockCount; block++)
        {
            for (var i = blockStart[block]; i <= blockEnd[block]; i++)
            {
                values[index++] = blockValue[block];
            }
        }
    }
}
