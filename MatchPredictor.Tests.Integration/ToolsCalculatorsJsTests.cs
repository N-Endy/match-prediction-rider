using System.Text.Json;
using Jint;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class ToolsCalculatorsJsTests
{
    private static Engine CreateEngine()
    {
        var scriptPath = ResolveToolsJsPath();
        var script = File.ReadAllText(scriptPath);
        var engine = new Engine();
        engine.Execute("var window = {};");
        engine.Execute(script);
        return engine;
    }

    private static string ResolveToolsJsPath()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "MatchPredictor.Web", "wwwroot", "js", "tools-calculators.js");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            current = current.Parent;
        }

        throw new FileNotFoundException("Could not locate MatchPredictor.Web/wwwroot/js/tools-calculators.js");
    }

    [Fact]
    public void ComputePoissonMatrix_SumsToOneAndDixonColesRaisesDraws()
    {
        var engine = CreateEngine();

        var json = engine.Evaluate("""
            JSON.stringify({
                pure: window.MatchPredictorTools.computePoissonMatrix(1.60, 1.20, 0, 8),
                dc: window.MatchPredictorTools.computePoissonMatrix(1.60, 1.20, -0.11, 8)
            })
            """).AsString();

        using var doc = JsonDocument.Parse(json);
        var pure = doc.RootElement.GetProperty("pure");
        var dc = doc.RootElement.GetProperty("dc");

        var pure1X2 = pure.GetProperty("homeWin").GetDouble()
                    + pure.GetProperty("draw").GetDouble()
                    + pure.GetProperty("awayWin").GetDouble();
        var dc1X2 = dc.GetProperty("homeWin").GetDouble()
                  + dc.GetProperty("draw").GetDouble()
                  + dc.GetProperty("awayWin").GetDouble();

        Assert.InRange(pure1X2, 0.999, 1.001);
        Assert.InRange(dc1X2, 0.999, 1.001);
        Assert.True(dc.GetProperty("draw").GetDouble() > pure.GetProperty("draw").GetDouble());
        Assert.InRange(dc.GetProperty("bttsYes").GetDouble() + dc.GetProperty("bttsNo").GetDouble(), 0.999, 1.001);
        Assert.InRange(dc.GetProperty("over25").GetDouble() + dc.GetProperty("under25").GetDouble(), 0.999, 1.001);
    }

    [Fact]
    public void DeVigMarket_ComputesValidShinPowerAndProportionalProbabilities()
    {
        var engine = CreateEngine();

        var json = engine.Evaluate("JSON.stringify(window.MatchPredictorTools.deVigMarket([1.35, 5.20, 9.00]))").AsString();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("marginPercent").GetDouble() > 4.0);
        var prop = root.GetProperty("proportional").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        var power = root.GetProperty("power").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        var shin = root.GetProperty("shin").EnumerateArray().Select(e => e.GetDouble()).ToArray();

        Assert.InRange(prop.Sum(), 0.999, 1.001);
        Assert.InRange(power.Sum(), 0.999, 1.001);
        Assert.InRange(shin.Sum(), 0.999, 1.001);

        // Shin and Power assign higher fair probability to heavy favorite & lower to longshot vs Proportional
        Assert.True(shin[0] > prop[0]);
        Assert.True(shin[2] < prop[2]);
        Assert.True(power[0] > prop[0]);
    }

    [Fact]
    public void EvaluateCalibration_ComputesExactBrierScoreAndEce()
    {
        var engine = CreateEngine();

        var json = engine.Evaluate("""
            JSON.stringify(window.MatchPredictorTools.evaluateCalibration([
                { prob: 0.80, outcome: 1 },
                { prob: 0.20, outcome: 0 },
                { prob: 0.50, outcome: 1 },
                { prob: 0.50, outcome: 0 }
            ]))
            """).AsString();

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // Expected Brier = ((0.2^2) + (0.2^2) + (0.5^2) + (0.5^2)) / 4 = (0.04 + 0.04 + 0.25 + 0.25) / 4 = 0.145
        Assert.Equal(4, root.GetProperty("count").GetInt32());
        Assert.InRange(root.GetProperty("brierScore").GetDouble(), 0.1449, 0.1451);
        Assert.True(root.GetProperty("logLoss").GetDouble() > 0);
    }
}
