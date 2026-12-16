using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Models;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class MarketQuoteResolverDoubleChanceTests
{
    [Fact]
    public void TryResolve_DoubleChanceX2_UsesX2OddsAndRealisticDeViggedProbability()
    {
        var match = new MatchData
        {
            HomeTeam = "Oud-Heverlee Leuven",
            AwayTeam = "Chelsea",
            League = "UEFA - Champions League Women",
            HomeWin = 0.05,
            Draw = 0.11,
            AwayWin = 0.84
        };

        // Heavy away favorite: 1X is 5.60, X2 is 1.02, 12 is 1.06
        var sourceFixture = new SourceMarketFixture
        {
            HomeTeam = "Oud-Heverlee Leuven",
            AwayTeam = "Chelsea",
            League = "UEFA - Champions League Women",
            HomeWinOdds = 18.0,
            DrawOdds = 8.0,
            AwayWinOdds = 1.12,
            DoubleChance1XOdds = 5.60,
            DoubleChance1XProbability = 1d / 5.60,
            DoubleChanceX2Odds = 1.02,
            DoubleChanceX2Probability = 1d / 1.02,
            DoubleChance12Odds = 1.06,
            DoubleChance12Probability = 1d / 1.06
        };

        var resolvedX2 = MarketQuoteResolver.TryResolve(
            match,
            sourceFixture,
            PredictionMarket.DoubleChance,
            "X2",
            out var quoteX2);

        Assert.True(resolvedX2);
        Assert.Equal(1.02, quoteX2.DecimalOdds, 4);
        Assert.InRange(quoteX2.MarketProbability, 0.90, 0.99);

        var resolved1X = MarketQuoteResolver.TryResolve(
            match,
            sourceFixture,
            PredictionMarket.DoubleChance,
            "1X",
            out var quote1X);

        Assert.True(resolved1X);
        Assert.Equal(5.60, quote1X.DecimalOdds, 4);
        // Fair probability of 1X (complement of Away 1.12) must be ~14-18%, NEVER crushed to ~1.7%.
        Assert.InRange(quote1X.MarketProbability, 0.12, 0.20);

        var resolved12 = MarketQuoteResolver.TryResolve(
            match,
            sourceFixture,
            PredictionMarket.DoubleChance,
            "12",
            out var quote12);

        Assert.True(resolved12);
        Assert.Equal(1.06, quote12.DecimalOdds, 4);
        Assert.InRange(quote12.MarketProbability, 0.84, 0.95);
    }

    [Fact]
    public void TryResolve_DoubleChance_Without1X2Odds_ScalesThreeDcOddsToSumTwoNotOne()
    {
        var match = new MatchData();
        var sourceFixture = new SourceMarketFixture
        {
            DoubleChance1XOdds = 1.30,
            DoubleChanceX2Odds = 1.72,
            DoubleChance12Odds = 1.32
        };

        var resolved = MarketQuoteResolver.TryResolve(
            match,
            sourceFixture,
            PredictionMarket.DoubleChance,
            "1X",
            out var quote);

        Assert.True(resolved);
        Assert.Equal(1.30, quote.DecimalOdds, 4);
        // Implied probs sum to ~2.108 (5.4% vig over 2.0); fair 1X should be ~0.73, NOT ~0.36.
        Assert.InRange(quote.MarketProbability, 0.70, 0.77);
    }

    [Fact]
    public void TryResolve_NoBttsOutcome_UsesBttsNoOddsNotBttsYesOdds()
    {
        var match = new MatchData { BttsYes = 0.35, BttsNo = 0.65 };
        var sourceFixture = new SourceMarketFixture
        {
            BttsYesOdds = 2.50,
            BttsYesProbability = 0.40,
            BttsNoOdds = 1.50,
            BttsNoProbability = 0.6667
        };

        var resolved = MarketQuoteResolver.TryResolve(
            match,
            sourceFixture,
            PredictionMarket.BothTeamsScore,
            "No BTTS",
            out var quote);

        Assert.True(resolved);
        Assert.Equal(1.50, quote.DecimalOdds, 4);
        Assert.InRange(quote.MarketProbability, 0.60, 0.67);
    }
}
