using MatchPredictor.Domain.Models;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class PredictionSettingsExtensionsTests
{
    [Fact]
    public void PredictionSettingsExtensions_ResolvesAllSupportedMarketsWithValidThresholds()
    {
        var settings = new PredictionSettings
        {
            BttsScoreThreshold = 0.55,
            OverTwoGoalsStrongThreshold = 0.58,
            UnderTwoGoalsStrongThreshold = 0.58,
            DrawStrongThreshold = 0.30,
            HomeWinStrong = 0.68,
            AwayWinStrong = 0.70,
            OverOneFiveStrongThreshold = 0.74,
            DoubleChanceStrongThreshold = 0.74
        };

        Assert.Equal(0.55, settings.ResolveFallbackThreshold(PredictionMarket.BothTeamsScore));
        Assert.Equal(0.58, settings.ResolveFallbackThreshold(PredictionMarket.Over25Goals));
        Assert.Equal(0.58, settings.ResolveFallbackThreshold(PredictionMarket.Under25Goals));
        Assert.Equal(0.30, settings.ResolveFallbackThreshold(PredictionMarket.Draw));
        Assert.Equal(0.68, settings.ResolveFallbackThreshold(PredictionMarket.HomeWin));
        Assert.Equal(0.70, settings.ResolveFallbackThreshold(PredictionMarket.AwayWin));
        Assert.Equal(0.68, settings.ResolveFallbackThreshold(PredictionMarket.StraightWin));
        Assert.Equal(0.74, settings.ResolveFallbackThreshold(PredictionMarket.Over15Goals));
        Assert.Equal(0.74, settings.ResolveFallbackThreshold(PredictionMarket.DoubleChance));
    }
}
