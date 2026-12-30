using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Models;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class SourceComparisonBuilderTests
{
    private static MatchData CreateMatch(
        double home = 0.55, double draw = 0.25, double away = 0.20,
        double over25 = 0.60, double under25 = 0.40,
        double bttsYes = 0.58, double bttsNo = 0.42) => new()
    {
        FixtureKey = "2026-12-30|premier league|arsenal|chelsea",
        MatchLocalDate = new DateOnly(2026, 12, 30),
        MatchDateTime = new DateTime(2026, 12, 30, 19, 0, 0, DateTimeKind.Utc),
        League = "Premier League",
        HomeTeam = "Arsenal",
        AwayTeam = "Chelsea",
        HomeWin = home,
        Draw = draw,
        AwayWin = away,
        OverTwoGoals = over25,
        UnderTwoGoals = under25,
        BttsYes = bttsYes,
        BttsNo = bttsNo
    };

    private static PredictionCandidate Candidate(PredictionMarket market, string outcome, double calibrated) => new()
    {
        FixtureKey = "2026-12-30|premier league|arsenal|chelsea",
        MatchLocalDate = new DateOnly(2026, 12, 30),
        Market = market,
        PredictedOutcome = outcome,
        CalibratedProbability = calibrated
    };

    [Fact]
    public void Build_ClassifiesAgreeWeakerStrongerFlipAndMarginalFlip()
    {
        var match = CreateMatch(
            home: 0.55, draw: 0.25, away: 0.20,
            over25: 0.60, under25: 0.40,
            bttsYes: 0.58, bttsNo: 0.42);

        var candidates = new[]
        {
            // Result: App flips strongly to Away Win (margin 0.50 - 0.30 = 0.20 >= 0.05 => Flip)
            Candidate(PredictionMarket.HomeWin, "Home Win", 0.30),
            Candidate(PredictionMarket.Draw, "Draw", 0.20),
            Candidate(PredictionMarket.AwayWin, "Away Win", 0.50),
            // Goals25: App flips marginally to Under 2.5 (0.549 < 0.55 => MarginalFlip)
            Candidate(PredictionMarket.Over25Goals, "Over 2.5", 0.451),
            Candidate(PredictionMarket.Under25Goals, "Under 2.5", 0.549),
            // BTTS: App agrees on BTTS but stronger by +14pp (0.72 vs 0.58 => Stronger)
            Candidate(PredictionMarket.BothTeamsScore, "BTTS", 0.72)
        };

        var published = new[]
        {
            Candidate(PredictionMarket.BothTeamsScore, "BTTS", 0.72)
        };

        var drafts = SourceComparisonBuilder.Build(match, candidates, published);

        var result = drafts.Single(d => d.MarketGroup == ComparisonMarketGroup.Result);
        Assert.Equal("Home Win", result.SourcePick);
        Assert.Equal("Away Win", result.AppPick);
        Assert.Equal(ComparisonAgreement.Flip, result.AgreementType);
        Assert.Null(result.AppPublishedPick);

        var goals = drafts.Single(d => d.MarketGroup == ComparisonMarketGroup.Goals25);
        Assert.Equal("Over 2.5", goals.SourcePick);
        Assert.Equal("Under 2.5", goals.AppPick);
        Assert.Equal(ComparisonAgreement.MarginalFlip, goals.AgreementType);

        var btts = drafts.Single(d => d.MarketGroup == ComparisonMarketGroup.Btts);
        Assert.Equal("BTTS", btts.SourcePick);
        Assert.Equal("BTTS", btts.AppPick);
        Assert.Equal(ComparisonAgreement.Stronger, btts.AgreementType);
        Assert.Equal("BTTS", btts.AppPublishedPick);
        Assert.Equal(0.28, btts.AppP2!.Value, 3);
    }

    [Theory]
    [InlineData(0.45, 0.25, 0.30, 0.38, 0.19, 0.43, ComparisonAgreement.Flip)]       // margin = 0.05 exactly => Flip
    [InlineData(0.45, 0.25, 0.30, 0.381, 0.19, 0.429, ComparisonAgreement.MarginalFlip)] // margin = 0.048 < 0.05 => MarginalFlip
    public void Build_ResultFlipBoundary_Respects005Margin(
        double sh, double sd, double sa,
        double ah, double ad, double aa,
        ComparisonAgreement expected)
    {
        var match = CreateMatch(home: sh, draw: sd, away: sa);
        var candidates = new[]
        {
            Candidate(PredictionMarket.HomeWin, "Home Win", ah),
            Candidate(PredictionMarket.Draw, "Draw", ad),
            Candidate(PredictionMarket.AwayWin, "Away Win", aa)
        };

        var result = SourceComparisonBuilder.Build(match, candidates, [])
            .Single(d => d.MarketGroup == ComparisonMarketGroup.Result);
        Assert.Equal(expected, result.AgreementType);
    }

    [Theory]
    [InlineData(0.45, 0.55, ComparisonAgreement.Flip)]
    [InlineData(0.451, 0.549, ComparisonAgreement.MarginalFlip)]
    public void Build_BinaryFlipBoundary_Respects055Threshold(double appOver, double appUnder, ComparisonAgreement expected)
    {
        var match = CreateMatch(over25: 0.62, under25: 0.38);
        var candidates = new[]
        {
            Candidate(PredictionMarket.Over25Goals, "Over 2.5", appOver),
            Candidate(PredictionMarket.Under25Goals, "Under 2.5", appUnder)
        };

        var goals = SourceComparisonBuilder.Build(match, candidates, [])
            .Single(d => d.MarketGroup == ComparisonMarketGroup.Goals25);
        Assert.Equal(expected, goals.AgreementType);
    }

    [Fact]
    public void Build_HandlesWeakerMissingSourceMissingAppAndTies()
    {
        var match = CreateMatch(
            home: 0.40, draw: 0.40, away: 0.20, // Tie H=D => Home Win deterministically
            over25: 0.0, under25: 0.0,          // Missing source
            bttsYes: 0.72, bttsNo: 0.28);

        var candidates = new[]
        {
            // Missing Result app candidates => NoApp
            Candidate(PredictionMarket.Over25Goals, "Over 2.5", 0.64),
            Candidate(PredictionMarket.Under25Goals, "Under 2.5", 0.36),
            // BTTS agrees on BTTS but weaker (-15pp => Weaker)
            Candidate(PredictionMarket.BothTeamsScore, "BTTS", 0.57)
        };

        var drafts = SourceComparisonBuilder.Build(match, candidates, []);

        var result = drafts.Single(d => d.MarketGroup == ComparisonMarketGroup.Result);
        Assert.Equal("Home Win", result.SourcePick);
        Assert.Equal(ComparisonAgreement.NoApp, result.AgreementType);

        var goals = drafts.Single(d => d.MarketGroup == ComparisonMarketGroup.Goals25);
        Assert.Equal(ComparisonAgreement.NoSource, goals.AgreementType);
        Assert.Equal("Over 2.5", goals.AppPick);

        var btts = drafts.Single(d => d.MarketGroup == ComparisonMarketGroup.Btts);
        Assert.Equal(ComparisonAgreement.Weaker, btts.AgreementType);
        Assert.True(btts.ConvictionDeltaPp <= -12.0);
    }
}
