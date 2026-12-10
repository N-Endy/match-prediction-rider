using MatchPredictor.Domain.Helpers;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class LeagueEfficiencyTierClassifierTests
{
    [Theory]
    [InlineData("Premier League", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("England - Premier League", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("Spain - La Liga", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("1. Bundesliga", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("Germany - Bundesliga", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("Italy - Serie A", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("France - Ligue 1", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("UEFA Champions League", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("UEFA - Champions League - League Stage", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("UEFA - Champions League", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("UEFA - Europa League", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("UEFA Europa League", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("Spain - Primera División", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("EFL Championship", LeagueEfficiencyTierClassifier.TopTier)]
    [InlineData("England - Championship", LeagueEfficiencyTierClassifier.TopTier)]
    public void Classify_MapsEfficientCompetitionsToTopTier(string league, string expected)
    {
        Assert.Equal(expected, LeagueEfficiencyTierClassifier.Classify(league));
    }

    [Theory]
    [InlineData("AFC - Champions League Elite", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("AFC - Champions League 2", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("England - Southern Premier League Central", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("England - Isthmian Premier League", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("England - Northern Premier League", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("England - Premier League Cup U21", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("England - Premier League 2 U21", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("Premier League 2", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("Germany - Bundesliga 2", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("Germany - Bundesliga Women", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("Austria - Bundesliga", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("2. Bundesliga", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("Italy - Serie A Women", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("Brazil - Serie A", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("Ecuador - Serie A", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("Wales - Championship", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("Scotland - Championship", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("USA - USL Championship", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("Algeria - Ligue 1", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("UEFA - Champions League Women", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("UEFA - Europa Cup Women", LeagueEfficiencyTierClassifier.Secondary)]
    [InlineData("Belgium - First Division A", LeagueEfficiencyTierClassifier.Secondary)]
    public void Classify_MapsLowerMinorAndNonUefaCompetitionsToSecondary(string league, string expected)
    {
        Assert.Equal(expected, LeagueEfficiencyTierClassifier.Classify(league));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Classify_ReturnsGlobal_WhenLeagueIsBlank(string? league)
    {
        Assert.Equal(LeagueEfficiencyTierClassifier.Global, LeagueEfficiencyTierClassifier.Classify(league));
    }
}
