using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Statistics;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class InPlayProbabilityModelTests
{
    [Fact]
    public void ImpliedGoalExpectationSolver_RoundTripsKnownLambdasWithin002()
    {
        const double trueH = 1.60;
        const double trueA = 1.10;
        var kickoffState = new LiveMatchStateSnapshot(LivePhase.Scheduled, null, null, 0, 0, null, null, 0, 0);
        var preMatch = InPlayProbabilityModel.Compute(trueH, trueA, kickoffState);

        var solved = ImpliedGoalExpectationSolver.Solve(
            preMatch.HomeWin,
            preMatch.Draw,
            preMatch.AwayWin,
            preMatch.OverLines[2.5m]);

        Assert.NotNull(solved);
        Assert.InRange(Math.Abs(solved.Value.Home - trueH), 0.0, 0.02);
        Assert.InRange(Math.Abs(solved.Value.Away - trueA), 0.0, 0.02);
    }

    [Fact]
    public void Compute_AtKickoffMatchesPreMatchPoissonAndSumsToOne()
    {
        var kickoff = new LiveMatchStateSnapshot(LivePhase.Scheduled, 0, null, 0, 0, null, null, 0, 0);
        var minute0 = new LiveMatchStateSnapshot(LivePhase.FirstHalf, 0, null, 0, 0, null, null, 0, 0);

        var a = InPlayProbabilityModel.Compute(1.5, 1.2, kickoff);
        var b = InPlayProbabilityModel.Compute(1.5, 1.2, minute0);

        Assert.Equal(a.HomeWin, b.HomeWin, 6);
        Assert.Equal(a.Draw, b.Draw, 6);
        Assert.Equal(a.AwayWin, b.AwayWin, 6);
        Assert.Equal(1.0, a.HomeWin + a.Draw + a.AwayWin, 9);
        Assert.Equal(1.0, a.BttsYes + a.BttsNo, 9);
        Assert.Equal(1.0, a.OverLines[2.5m] + a.UnderLines[2.5m], 9);
    }

    [Fact]
    public void Compute_AtFinishedIsDeterministicAndMatchesMarketOutcomeEvaluator()
    {
        var ft = new LiveMatchStateSnapshot(LivePhase.Finished, 90, null, 2, 1, 1, 0, 0, 0);
        var output = InPlayProbabilityModel.Compute(1.4, 1.1, ft);

        Assert.Equal(1.0, output.HomeWin);
        Assert.Equal(0.0, output.Draw);
        Assert.Equal(0.0, output.AwayWin);
        Assert.Equal(1.0, output.BttsYes);
        Assert.Equal(0.0, output.BttsNo);
        Assert.Equal(1.0, output.OverLines[2.5m]);
        Assert.Equal(0.0, output.OverLines[3.5m]);

        Assert.Equal(output.HomeWin == 1.0, MarketOutcomeEvaluator.EvaluateLiveMarketOutcome(LiveMarket.HomeWin, null, 2, 1));
        Assert.Equal(output.OverLines[2.5m] == 1.0, MarketOutcomeEvaluator.EvaluateLiveMarketOutcome(LiveMarket.OverLine, 2.5m, 2, 1));
    }

    [Fact]
    public void Compute_OverNextGoalIsNonIncreasingInTimeAtFixedScore()
    {
        var minutes = new[] { 10, 25, 40, 55, 70, 85 };
        double previous = 1.0;

        foreach (var min in minutes)
        {
            var phase = min < 45 ? LivePhase.FirstHalf : LivePhase.SecondHalf;
            var state = new LiveMatchStateSnapshot(phase, min, null, 1, 0, null, null, 0, 0);
            var outp = InPlayProbabilityModel.Compute(1.5, 1.2, state);
            var pOver15 = outp.OverLines[1.5m];
            Assert.True(pOver15 <= previous + 1e-9, $"Expected P(Over 1.5) to be non-increasing at {min}': {pOver15} vs {previous}");
            previous = pOver15;
        }
    }

    [Fact]
    public void Compute_RedCardOnHomeLowersHomeWinProbability()
    {
        var clean = new LiveMatchStateSnapshot(LivePhase.SecondHalf, 55, null, 0, 0, 0, 0, 0, 0);
        var homeRed = new LiveMatchStateSnapshot(LivePhase.SecondHalf, 55, null, 0, 0, 0, 0, 1, 0);

        var pClean = InPlayProbabilityModel.Compute(1.4, 1.2, clean);
        var pRed = InPlayProbabilityModel.Compute(1.4, 1.2, homeRed);

        Assert.True(pRed.HomeWin < pClean.HomeWin);
        Assert.True(pRed.AwayWin > pClean.AwayWin);
    }

    [Fact]
    public void Compute_AlreadyLandedMarketsReturnExactOne()
    {
        var state = new LiveMatchStateSnapshot(LivePhase.SecondHalf, 60, null, 3, 1, 2, 0, 0, 0);
        var outp = InPlayProbabilityModel.Compute(1.4, 1.0, state);

        Assert.Equal(1.0, outp.OverLines[2.5m]);
        Assert.Equal(0.0, outp.UnderLines[2.5m]);
        Assert.Equal(1.0, outp.BttsYes);
        Assert.Equal(0.0, outp.BttsNo);
    }
}
