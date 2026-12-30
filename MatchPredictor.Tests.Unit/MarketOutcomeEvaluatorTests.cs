using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Models;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class MarketOutcomeEvaluatorTests
{
    [Theory]
    [InlineData("2:1", true, 2, 1)]
    [InlineData("0 - 0", true, 0, 0)]
    [InlineData("3–2", true, 3, 2)]
    [InlineData("1—1", true, 1, 1)]
    [InlineData("Postp.", false, 0, 0)]
    [InlineData("", false, 0, 0)]
    [InlineData("-1:2", false, 0, 0)]
    public void TryParseScore_ParsesValidFormatsAndRejectsInvalid(string input, bool expectedOk, int expectedHome, int expectedAway)
    {
        var ok = MarketOutcomeEvaluator.TryParseScore(input, out var home, out var away);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedHome, home);
            Assert.Equal(expectedAway, away);
        }
    }

    [Theory]
    [InlineData("Postp.", true)]
    [InlineData("Canc.", true)]
    [InlineData("Abd.", true)]
    [InlineData("Susp.", true)]
    [InlineData("AWD", true)]
    [InlineData("2:1", false)]
    [InlineData("", false)]
    public void IsVoidOrPostponedScore_ClassifiesExpectedTokens(string input, bool expected)
    {
        Assert.Equal(expected, MarketOutcomeEvaluator.IsVoidOrPostponedScore(input));
    }

    [Theory]
    [InlineData(PredictionMarket.HomeWin, "2:1", null, null, true)]
    [InlineData(PredictionMarket.HomeWin, "1:1", null, null, false)]
    [InlineData(PredictionMarket.AwayWin, "0:2", null, null, true)]
    [InlineData(PredictionMarket.AwayWin, "2:0", null, null, false)]
    [InlineData(PredictionMarket.Draw, "1:1", null, null, true)]
    [InlineData(PredictionMarket.Draw, "2:1", null, null, false)]
    [InlineData(PredictionMarket.Over25Goals, "2:1", null, null, true)]
    [InlineData(PredictionMarket.Over25Goals, "1:1", null, null, false)]
    [InlineData(PredictionMarket.Under25Goals, "1:1", null, null, true)]
    [InlineData(PredictionMarket.Under25Goals, "3:0", null, null, false)]
    [InlineData(PredictionMarket.Over15Goals, "2:0", null, null, true)]
    [InlineData(PredictionMarket.Over15Goals, "1:0", null, null, false)]
    [InlineData(PredictionMarket.BothTeamsScore, "2:1", "BTTS", null, true)]
    [InlineData(PredictionMarket.BothTeamsScore, "2:0", "BTTS", null, false)]
    [InlineData(PredictionMarket.BothTeamsScore, "2:0", "No BTTS", null, true)]
    [InlineData(PredictionMarket.BothTeamsScore, "1:1", "No BTTS", null, false)]
    [InlineData(PredictionMarket.DoubleChance, "1:1", "1X", null, true)]
    [InlineData(PredictionMarket.DoubleChance, "0:1", "1X", null, false)]
    [InlineData(PredictionMarket.DoubleChance, "0:1", "X2", null, true)]
    [InlineData(PredictionMarket.DoubleChance, "2:0", "X2", null, false)]
    [InlineData(PredictionMarket.DoubleChance, "2:1", "12", null, true)]
    [InlineData(PredictionMarket.DoubleChance, "1:1", "12", null, false)]
    [InlineData(PredictionMarket.StraightWin, "2:0", "Home Win", null, true)]
    [InlineData(PredictionMarket.StraightWin, "0:2", "Home Win", null, false)]
    [InlineData(PredictionMarket.StraightWin, "0:2", "Away Win", null, true)]
    [InlineData(PredictionMarket.Over05HalfTime, "2:0", "Over 0.5 HT", "1:0", true)]
    [InlineData(PredictionMarket.Over05HalfTime, "2:0", "Over 0.5 HT", "0:0", false)]
    [InlineData(PredictionMarket.Over05HalfTime, "2:0", "Over 0.5 HT", null, null)]
    public void EvaluateForecastOutcome_MatchesSettlementBehavior(
        PredictionMarket market,
        string score,
        string? predictedOutcome,
        string? halfTimeScore,
        bool? expected)
    {
        var result = MarketOutcomeEvaluator.EvaluateForecastOutcome(market, score, false, predictedOutcome, halfTimeScore);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(LiveMarket.OverLine, 2.5, 2, 1, true)]
    [InlineData(LiveMarket.OverLine, 2.5, 1, 1, false)]
    [InlineData(LiveMarket.OverLine, 3.5, 2, 2, true)]
    [InlineData(LiveMarket.UnderLine, 2.5, 1, 1, true)]
    [InlineData(LiveMarket.UnderLine, 2.5, 2, 1, false)]
    [InlineData(LiveMarket.BttsYes, null, 1, 1, true)]
    [InlineData(LiveMarket.BttsNo, null, 2, 0, true)]
    [InlineData(LiveMarket.HomeWin, null, 1, 0, true)]
    [InlineData(LiveMarket.Draw, null, 0, 0, true)]
    [InlineData(LiveMarket.AwayWin, null, 0, 1, true)]
    [InlineData(LiveMarket.Dc1X, null, 1, 1, true)]
    [InlineData(LiveMarket.DcX2, null, 0, 1, true)]
    [InlineData(LiveMarket.Dc12, null, 1, 1, false)]
    public void EvaluateLiveMarketOutcome_EvaluatesAllLiveMarkets(
        LiveMarket market,
        double? line,
        int homeGoals,
        int awayGoals,
        bool expected)
    {
        decimal? decimalLine = line.HasValue ? (decimal)line.Value : null;
        Assert.Equal(expected, MarketOutcomeEvaluator.EvaluateLiveMarketOutcome(market, decimalLine, homeGoals, awayGoals));
    }
}
