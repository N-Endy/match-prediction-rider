using MatchPredictor.Infrastructure.Statistics;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class IsotonicRegressionTests
{
    [Fact]
    public void Fit_MonotoneIncreasingSamples_ProducesMonotoneKnots()
    {
        var samples = Enumerable.Range(1, 20)
            .Select(i => (Input: i / 20.0, Outcome: i >= 10, Weight: 1.0))
            .ToList();

        var knots = IsotonicRegression.Fit(samples);

        Assert.NotEmpty(knots);
        for (var i = 1; i < knots.Count; i++)
        {
            Assert.True(knots[i].Output >= knots[i - 1].Output);
            Assert.True(knots[i].Input >= knots[i - 1].Input);
        }
    }

    [Fact]
    public void Apply_InterpolatesBetweenKnots()
    {
        var knots = new[]
        {
            new IsotonicRegression.Knot(0.2, 0.1),
            new IsotonicRegression.Knot(0.8, 0.9)
        };

        var midpoint = IsotonicRegression.Apply(0.5, knots);

        Assert.InRange(midpoint, 0.45, 0.55);
    }

    [Fact]
    public void Apply_ClampsOutsideKnotRange()
    {
        var knots = new[]
        {
            new IsotonicRegression.Knot(0.3, 0.25),
            new IsotonicRegression.Knot(0.7, 0.75)
        };

        Assert.Equal(0.25, IsotonicRegression.Apply(0.0, knots));
        Assert.Equal(0.75, IsotonicRegression.Apply(1.0, knots));
    }

    [Fact]
    public void FitRegularized_ShrinksThinTailsAndClampsOutputsWithinSafeBounds()
    {
        var samples = new List<(double Input, bool Outcome, double Weight)>();
        // Simulate Draw market: probabilities between 0.05 and 0.45 with a single extreme-tail hit at 0.451
        for (var i = 0; i < 60; i++)
        {
            var p = 0.05 + (i * 0.006);
            samples.Add((p, i % 4 == 0, 1.0));
        }
        samples.Add((0.451, true, 1.0)); // Single tail hit that unregularized PAV maps to 1.0

        var knots = IsotonicRegression.FitRegularized(samples);

        Assert.NotEmpty(knots);
        Assert.All(knots, k => Assert.InRange(k.Output, IsotonicRegression.DefaultMinOutputProbability, IsotonicRegression.DefaultMaxOutputProbability));
        Assert.True(knots[^1].Output < 0.70, $"Expected regularized Draw tail < 0.70 instead of degenerate 1.0, got {knots[^1].Output:F3}");
        for (var i = 1; i < knots.Count; i++)
        {
            Assert.True(knots[i].Output >= knots[i - 1].Output - 1e-9);
            Assert.True(knots[i].Input >= knots[i - 1].Input - 1e-9);
        }
    }
}
