using MatchPredictor.Domain.Models;
using MatchPredictor.Domain.Services;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class QuickSlipParserTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Parse_EmptyOrWhitespace_ReturnsAmbiguous(string? input)
    {
        var intent = QuickSlipParser.Parse(input!);

        Assert.True(intent.IsAmbiguous);
        Assert.NotEmpty(intent.ClarificationQuestions);
    }

    [Fact]
    public void Parse_EplHomeWins_ResolvesMarketAndLeagueAndCount()
    {
        var intent = QuickSlipParser.Parse("3 safe EPL home wins with odds > 1.5");

        Assert.False(intent.IsAmbiguous);
        Assert.Equal(3, intent.RequestedCount);
        Assert.Contains(PredictionMarket.StraightWin, intent.RequestedMarkets);
        Assert.Equal("Premier League", intent.LeagueHint);
        Assert.Equal("Safe", intent.Bias);
        Assert.Equal(1.5m, intent.MinOdds);
    }

    [Fact]
    public void Parse_BttsAndGgAliases_ResolvesBothTeamsScore()
    {
        var intent = QuickSlipParser.Parse("4 GG matches tonight");

        Assert.Equal(4, intent.RequestedCount);
        Assert.True(intent.IsTonight);
        Assert.Contains(PredictionMarket.BothTeamsScore, intent.RequestedMarkets);

        var promptIntent = QuickSlipParser.Parse("4 both teams to score tonight");
        Assert.Equal(4, promptIntent.RequestedCount);
        Assert.True(promptIntent.IsTonight);
        Assert.Contains(PredictionMarket.BothTeamsScore, promptIntent.RequestedMarkets);
    }

    [Fact]
    public void Parse_OverAndUnderGoals_ResolvesProperMarkets()
    {
        var overIntent = QuickSlipParser.Parse("treble over 2.5 goals");
        Assert.Equal(3, overIntent.RequestedCount);
        Assert.Contains(PredictionMarket.Over25Goals, overIntent.RequestedMarkets);

        var underIntent = QuickSlipParser.Parse("double under 2.5");
        Assert.Equal(2, underIntent.RequestedCount);
        Assert.Contains(PredictionMarket.Under25Goals, underIntent.RequestedMarkets);
    }

    [Fact]
    public void Parse_Over15Goals_ResolvesProperMarket()
    {
        var intent = QuickSlipParser.Parse("3 safe over 1.5 goals picks");
        Assert.Equal(3, intent.RequestedCount);
        Assert.Equal("Safe", intent.Bias);
        Assert.Contains(PredictionMarket.Over15Goals, intent.RequestedMarkets);

        var o15Intent = QuickSlipParser.Parse("4 o1.5 matches tonight");
        Assert.Equal(4, o15Intent.RequestedCount);
        Assert.True(o15Intent.IsTonight);
        Assert.Contains(PredictionMarket.Over15Goals, o15Intent.RequestedMarkets);
    }

    [Fact]
    public void Parse_DoubleChance_ResolvesProperMarket()
    {
        var intent = QuickSlipParser.Parse("3 double chance picks");
        Assert.Equal(3, intent.RequestedCount);
        Assert.Contains(PredictionMarket.DoubleChance, intent.RequestedMarkets);

        var dcIntent = QuickSlipParser.Parse("double chance bankers in La Liga");
        Assert.Contains(PredictionMarket.DoubleChance, dcIntent.RequestedMarkets);
        Assert.Equal("LaLiga", dcIntent.LeagueHint);
        // "double chance" should not set requested count to 2 from the word "double"
        Assert.Null(dcIntent.RequestedCount);
    }

    [Fact]
    public void Parse_OddsRangeBetween_ExtractsMinAndMax()
    {
        var intent = QuickSlipParser.Parse("3 value bets between 1.70 and 2.30 odds");

        Assert.Equal(3, intent.RequestedCount);
        Assert.Equal("Value", intent.Bias);
        Assert.Equal(1.70m, intent.MinOdds);
        Assert.Equal(2.30m, intent.MaxOdds);
    }

    [Fact]
    public void Parse_TeamMention_ExtractsTeamName()
    {
        var intent = QuickSlipParser.Parse("Arsenal over 2.5 goals");

        Assert.Contains(PredictionMarket.Over25Goals, intent.RequestedMarkets);
        Assert.Contains("Arsenal", intent.TeamHints);
    }

    [Fact]
    public void Parse_NoMarketOrTeamSpecified_ReturnsClarification()
    {
        var intent = QuickSlipParser.Parse("Give me 5 games");

        Assert.True(intent.IsAmbiguous);
        Assert.Contains(intent.ClarificationQuestions, q => q.Contains("Which market", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Parse_MixedStraightWinAndBtts_IncludesBothMarkets()
    {
        var intent = QuickSlipParser.Parse("2 straight wins and 2 BTTS");

        Assert.False(intent.IsAmbiguous);
        Assert.Contains(PredictionMarket.StraightWin, intent.RequestedMarkets);
        Assert.Contains(PredictionMarket.BothTeamsScore, intent.RequestedMarkets);
    }

    [Fact]
    public void Parse_HomeWinsAndAwayWins_SetsOutcomeFilter()
    {
        var homeIntent = QuickSlipParser.Parse("3 safe EPL home wins");
        Assert.Equal("Home Win", homeIntent.OutcomeFilter);
        Assert.Contains(PredictionMarket.StraightWin, homeIntent.RequestedMarkets);

        var awayIntent = QuickSlipParser.Parse("2 away wins tonight");
        Assert.Equal("Away Win", awayIntent.OutcomeFilter);
        Assert.Contains(PredictionMarket.StraightWin, awayIntent.RequestedMarkets);
    }

    [Fact]
    public void Parse_NoBttsAndNg_SetsNoBttsOutcomeFilter()
    {
        var noBttsIntent = QuickSlipParser.Parse("3 no btts picks");
        Assert.False(noBttsIntent.IsAmbiguous);
        Assert.Contains(PredictionMarket.BothTeamsScore, noBttsIntent.RequestedMarkets);
        Assert.Equal("No BTTS", noBttsIntent.OutcomeFilter);

        var ngIntent = QuickSlipParser.Parse("2 NG games tonight");
        Assert.False(ngIntent.IsAmbiguous);
        Assert.Contains(PredictionMarket.BothTeamsScore, ngIntent.RequestedMarkets);
        Assert.Equal("No BTTS", ngIntent.OutcomeFilter);
    }

    [Theory]
    [InlineData("3 safe home wins target 5 odds", 5.0)]
    [InlineData("over 2.5 games for 4.5x odds", 4.5)]
    [InlineData("btts picks around 6 odds", 6.0)]
    public void Parse_TargetCombinedOdds_SupportsMultiplePhrasings(string prompt, double expectedTarget)
    {
        var intent = QuickSlipParser.Parse(prompt);

        Assert.Equal((decimal)expectedTarget, intent.TargetCombinedOdds);
    }
}
