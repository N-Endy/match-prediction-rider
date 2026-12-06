using MatchPredictor.Application.Helpers;
using MatchPredictor.Application.Services;
using MatchPredictor.Infrastructure.Services;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class ErrorAttributionAndSportyBetMatchRateTests
{
    [Fact]
    public void BuildProbabilitySignalMap_SanitizesZeroAndOneDefaults_AndDerivesDoubleChanceFrom1X2()
    {
        var map = DataAnalyzerService.BuildProbabilitySignalMap(
            btts: 0.58,
            over25: 0.52,
            homeWin: 0.55,
            awayWin: 0.20,
            draw: 0.25,
            over15: 0.0,
            under25: 0.0,
            dc1X: 0.0,
            dcX2: 0.0,
            dc12: 0.0,
            over05Ht: 1.0);

        Assert.Equal(0.58, map["btts"]);
        Assert.Equal(0.52, map["over25"]);
        Assert.Equal(0.48, map["under25"]!.Value, 6);
        Assert.Null(map["over15"]);
        Assert.Null(map["over05Ht"]);
        Assert.Equal(0.80, map["doubleChance1X"]!.Value, 6);
        Assert.Equal(0.45, map["doubleChanceX2"]!.Value, 6);
        Assert.Equal(0.75, map["doubleChance12"]!.Value, 6);
    }

    [Fact]
    public void BuildProbabilitySignalMap_LeavesDerivedMarketsNull_WhenSourceSignalsAreUninitialized()
    {
        var map = DataAnalyzerService.BuildProbabilitySignalMap(
            btts: 0.0,
            over25: 0.0,
            homeWin: 0.0,
            awayWin: 0.0,
            draw: 0.0,
            over15: 0.0,
            under25: 0.0,
            dc1X: 0.0,
            dcX2: 0.0,
            dc12: 0.0,
            over05Ht: 0.0);

        Assert.All(map.Values, value => Assert.Null(value));
    }

    [Theory]
    [InlineData("England - Premier League", true)]
    [InlineData("Spain - La Liga", true)]
    [InlineData("Italy - Serie A", true)]
    [InlineData("Maldives - Premier League", false)]
    [InlineData("Spain - U19 Division de Honor", false)]
    [InlineData("Indonesia - Championship", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void HasLeagueCoverage_SeparatesCoveredLeaguesFromUnlistedYouthOrMinorLeagues(
        string? predictionLeague,
        bool expectedCovered)
    {
        var sportyBetLeagues = new[]
        {
            "England - Premier League",
            "Spain - La Liga",
            "Italy - Serie A",
            "Germany - Bundesliga"
        };

        var actual = SourceMarketFixtureMatcher.HasLeagueCoverage(sportyBetLeagues, predictionLeague);

        Assert.Equal(expectedCovered, actual);
    }

    [Theory]
    [InlineData(0, 100, 0.90, "Failed")]
    [InlineData(25, 10, 1.00, "Degraded")]
    [InlineData(49, 40, 0.95, "Degraded")]
    [InlineData(120, 0, 0.00, "Degraded")]
    [InlineData(120, 100, 0.70, "Success")]
    [InlineData(300, 150, 0.88, "Success")]
    [InlineData(300, 150, 0.69, "Degraded")]
    [InlineData(300, 150, 0.40, "Degraded")]
    [InlineData(300, 150, 0.39, "Failed")]
    public void ResolveBetslipMatchRateStatus_EnforcesOutageGuardAndQuotableThresholds(
        int sportyBetFixtureCount,
        int quotableCount,
        double quotableMatchRate,
        string expectedStatus)
    {
        var actual = BetslipGenerationService.ResolveBetslipMatchRateStatus(
            sportyBetFixtureCount,
            quotableCount,
            quotableMatchRate);

        Assert.Equal(expectedStatus, actual);
    }
}
