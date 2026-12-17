using System.Text.Json;
using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Domain.Services;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Infrastructure.Statistics;
using Microsoft.Extensions.Options;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class Over05HalfTimeMarketTests
{
    [Fact]
    public void PredictionMarket_Over05HalfTime_RoundTripsCategoryAndDisplayName()
    {
        Assert.Equal("Over0.5HT", PredictionMarket.Over05HalfTime.ToCategory());
        Assert.Equal("Over 0.5 HT", PredictionMarket.Over05HalfTime.ToDisplayName());
        Assert.True(PredictionMarketExtensions.TryFromCategory("Over0.5HT", out var parsed));
        Assert.Equal(PredictionMarket.Over05HalfTime, parsed);
    }

    [Fact]
    public void ProbabilityCalculator_Over05HalfTime_IsMonotonicWithTotalXg()
    {
        var calculator = new ProbabilityCalculator();

        var lowScoring = new MatchData
        {
            HomeTeam = "Team A",
            AwayTeam = "Team B",
            League = "League",
            HomeWin = 0.40,
            Draw = 0.35,
            AwayWin = 0.25,
            OverOnePointFive = 0.58,
            OverTwoGoals = 0.34,
            UnderTwoGoals = 0.66
        };

        var highScoring = new MatchData
        {
            HomeTeam = "Team C",
            AwayTeam = "Team D",
            League = "League",
            HomeWin = 0.55,
            Draw = 0.22,
            AwayWin = 0.23,
            OverOnePointFive = 0.88,
            OverTwoGoals = 0.72,
            UnderTwoGoals = 0.28
        };

        var lowProb = calculator.CalculateProbabilities(lowScoring);
        var highProb = calculator.CalculateProbabilities(highScoring);

        Assert.InRange(lowProb.Over05HalfTime, 0.40, 0.72);
        Assert.InRange(highProb.Over05HalfTime, 0.72, 0.94);
        Assert.True(highProb.Over05HalfTime > lowProb.Over05HalfTime);
    }

    [Fact]
    public void SourceMarketDeVig_DeVigsTwoWayFirstHalfTotalsWithPowerMethod()
    {
        var fixture = new SourceMarketFixture
        {
            EventId = "sr:match:123",
            Over05HtOdds = 1.32,
            Under05HtOdds = 3.20
        };

        var fair = SourceMarketDeVig.ToFairProbabilities(fixture);

        Assert.True(fair.Over05HalfTime.HasValue);
        // Raw implied = 1/1.32 = 0.7576, 1/3.20 = 0.3125 (overround 1.070); Power fair should be ~0.72-0.74
        Assert.InRange(fair.Over05HalfTime!.Value, 0.70, 0.75);
        Assert.Equal(SourceMarketDeVig.ShinPowerMethod, SourceMarketDeVig.ResolveMethod(fixture));
    }

    [Theory]
    [InlineData("total=0.5", true)]
    [InlineData("total=0.50", true)]
    [InlineData("total=1.5", false)]
    [InlineData("total=2.5", false)]
    [InlineData("total=10.5", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SportyBetBookingService_IsOverUnder05Specifier_MatchesStrictlyZeroPointFive(string? specifier, bool expected)
    {
        Assert.Equal(expected, SportyBetBookingService.IsOverUnder05Specifier(specifier));
    }

    [Fact]
    public void ApiFootballScoreParser_TryReadHalfTimeScore_IgnoresFirstHalfInPlayAndReadsFinalizedHalftime()
    {
        using var document = JsonDocument.Parse("""
            {
              "score": {
                "halftime": { "home": 1, "away": 0 },
                "fulltime": { "home": 2, "away": 1 }
              }
            }
            """);

        Assert.Null(ApiFootballScoreParser.TryReadHalfTimeScore(document.RootElement, "1H"));
        Assert.Equal("1:0", ApiFootballScoreParser.TryReadHalfTimeScore(document.RootElement, "HT"));
        Assert.Equal("1:0", ApiFootballScoreParser.TryReadHalfTimeScore(document.RootElement, "2H"));
        Assert.Equal("1:0", ApiFootballScoreParser.TryReadHalfTimeScore(document.RootElement, "FT"));
    }

    [Fact]
    public void PredictionScoreClassHelper_EvaluatesOver05HalfTimeStrictlyFromHalfTimeScoreOrZeroZeroFt()
    {
        var nowUtc = DateTime.UtcNow;

        var wonHt = new Prediction
        {
            PredictionCategory = "Over0.5HT",
            PredictedOutcome = "Over 0.5 HT",
            ActualScore = "2:1",
            HalfTimeScore = "1:0",
            ActualOutcome = "Over 0.5 HT",
            IsLive = false
        };
        Assert.True(PredictionScoreClassHelper.IsPredictionCorrect(wonHt));
        Assert.Equal("mp-score-correct", PredictionScoreClassHelper.GetScoreClass(wonHt, nowUtc));
        Assert.True(ForecastEvaluationService.IsPredictionCorrectForAnalytics(wonHt));

        var lostSecondHalfGoalsOnly = new Prediction
        {
            PredictionCategory = "Over0.5HT",
            PredictedOutcome = "Over 0.5 HT",
            ActualScore = "2:1",
            HalfTimeScore = "0:0",
            ActualOutcome = "Under 0.5 HT",
            IsLive = false
        };
        Assert.False(PredictionScoreClassHelper.IsPredictionCorrect(lostSecondHalfGoalsOnly));
        Assert.Equal("mp-score-incorrect", PredictionScoreClassHelper.GetScoreClass(lostSecondHalfGoalsOnly, nowUtc));
        Assert.False(ForecastEvaluationService.IsPredictionCorrectForAnalytics(lostSecondHalfGoalsOnly));

        var lostZeroZeroFtWithoutHt = new Prediction
        {
            PredictionCategory = "Over0.5HT",
            PredictedOutcome = "Over 0.5 HT",
            ActualScore = "0:0",
            HalfTimeScore = null,
            ActualOutcome = null,
            IsLive = false
        };
        Assert.False(PredictionScoreClassHelper.IsPredictionCorrect(lostZeroZeroFtWithoutHt));
        Assert.Equal("mp-score-incorrect", PredictionScoreClassHelper.GetScoreClass(lostZeroZeroFtWithoutHt, nowUtc));
        Assert.True(ForecastEvaluationService.IsPredictionCompletedForAnalytics(lostZeroZeroFtWithoutHt));

        var missingHtWithNonZeroFtRemainsPending = new Prediction
        {
            PredictionCategory = "Over0.5HT",
            PredictedOutcome = "Over 0.5 HT",
            ActualScore = "2:1",
            HalfTimeScore = null,
            ActualOutcome = null,
            IsLive = false
        };
        Assert.Equal("mp-score-live", PredictionScoreClassHelper.GetScoreClass(missingHtWithNonZeroFtRemainsPending, nowUtc));
        Assert.False(ForecastEvaluationService.IsPredictionCompletedForAnalytics(missingHtWithNonZeroFtRemainsPending));
    }

    [Fact]
    public void DataAnalyzerService_ShadowModeRecordsForecastsWithoutPublishing_LiveModePublishesQualifyingPicks()
    {
        var match = new MatchData
        {
            FixtureKey = "2026-12-06|epl|arsenal|brighton",
            MatchLocalDate = new DateOnly(2026, 12, 6),
            MatchLocalTime = new TimeOnly(15, 0),
            MatchDateTime = new DateTime(2026, 12, 6, 14, 0, 0, DateTimeKind.Utc),
            League = "Premier League",
            HomeTeam = "Arsenal",
            AwayTeam = "Brighton",
            HomeWin = 0.58,
            Draw = 0.22,
            AwayWin = 0.20,
            OverOnePointFive = 0.88,
            OverTwoGoals = 0.72,
            UnderTwoGoals = 0.28,
            BttsYes = 0.62,
            BttsNo = 0.38
        };

        var bookmakerSignals = new BookmakerSignalSet();
        bookmakerSignals.Add(match, new PartialMatchProbabilities(
            Over25: 0.70,
            Under25: 0.30,
            Over15: 0.87,
            Over05HalfTime: 0.80));

        var shadowAnalyzer = CreateAnalyzer(new PredictionSettings { Over05HalfTimePublishMode = "Shadow" });
        var shadowForecasts = shadowAnalyzer.BuildForecastCandidates([match], bookmakerSignals);
        var shadowPublished = shadowAnalyzer.SelectPublishedPredictions(shadowForecasts);

        Assert.Contains(shadowForecasts, f => f.Market == PredictionMarket.Over05HalfTime);
        Assert.DoesNotContain(shadowPublished, p => p.Market == PredictionMarket.Over05HalfTime);

        var liveAnalyzer = CreateAnalyzer(new PredictionSettings { Over05HalfTimePublishMode = "Live" });
        var liveForecasts = liveAnalyzer.BuildForecastCandidates([match], bookmakerSignals);
        var livePublished = liveAnalyzer.SelectPublishedPredictions(liveForecasts);

        Assert.Contains(livePublished, p => p.Market == PredictionMarket.Over05HalfTime && p.PredictedOutcome == "Over 0.5 HT");
    }

    [Fact]
    public void DataAnalyzerService_SkipsZeroSignalMarketsAndDoesNotPolluteBookmakerSignalWhenCalculatorIsZero()
    {
        var oneX2OnlyMatch = new MatchData
        {
            FixtureKey = "2026-12-13|cup|bayern|hoffenheim",
            MatchLocalDate = new DateOnly(2026, 12, 13),
            MatchLocalTime = new TimeOnly(11, 0),
            MatchDateTime = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            League = "Germany - Bundesliga U19 Cup",
            HomeTeam = "Bayern Munich",
            AwayTeam = "Hoffenheim",
            HomeWin = 0.367,
            Draw = 0.196,
            AwayWin = 0.437
        };

        // Case 1: Bookmaker also only has 1X2 (no totals, no BTTS, no 1H signals) -> must NOT emit 1e-6 candidates.
        var oneX2Bookmaker = new BookmakerSignalSet();
        oneX2Bookmaker.Add(oneX2OnlyMatch, new PartialMatchProbabilities(
            HomeWin: 0.367,
            Draw: 0.196,
            AwayWin: 0.437));

        var analyzer = CreateAnalyzer(new PredictionSettings { Over05HalfTimePublishMode = "Auto" });
        var noTotalsForecasts = analyzer.BuildForecastCandidates([oneX2OnlyMatch], oneX2Bookmaker);

        Assert.DoesNotContain(noTotalsForecasts, f => f.Market == PredictionMarket.Over05HalfTime);
        Assert.DoesNotContain(noTotalsForecasts, f => f.Market == PredictionMarket.Over15Goals);
        Assert.DoesNotContain(noTotalsForecasts, f => f.Market == PredictionMarket.BothTeamsScore);
        Assert.DoesNotContain(noTotalsForecasts, f => f.Market == PredictionMarket.Over25Goals);
        Assert.DoesNotContain(noTotalsForecasts, f => f.Market == PredictionMarket.Under25Goals);
        Assert.Contains(noTotalsForecasts, f => f.Market == PredictionMarket.HomeWin);

        // Case 2: Calculator has 0.0 for Over 0.5 HT, but bookmaker has 0.78 -> must preserve ~0.78, not drag with 1e-6.
        var htBookmaker = new BookmakerSignalSet();
        htBookmaker.Add(oneX2OnlyMatch, new PartialMatchProbabilities(
            HomeWin: 0.367,
            Draw: 0.196,
            AwayWin: 0.437,
            Over05HalfTime: 0.78));

        var withHtBookmaker = analyzer.BuildForecastCandidates([oneX2OnlyMatch], htBookmaker);
        var htCandidate = Assert.Single(withHtBookmaker, f => f.Market == PredictionMarket.Over05HalfTime);
        Assert.InRange(htCandidate.RawProbability, 0.77, 0.79);
    }

    [Theory]
    [InlineData("3 over 0.5 ht picks")]
    [InlineData("give me 4 first half goal picks")]
    [InlineData("5 1st half over 0.5 picks")]
    [InlineData("3 1h over 0.5 picks")]
    public void QuickSlipParser_DetectsOver05HalfTimeWithoutCollidingWithOtherMarkets(string prompt)
    {
        var parsed = QuickSlipParser.Parse(prompt, new DateOnly(2026, 12, 6));

        Assert.Contains(PredictionMarket.Over05HalfTime, parsed.RequestedMarkets);
        Assert.DoesNotContain(PredictionMarket.Over15Goals, parsed.RequestedMarkets);
        Assert.DoesNotContain(PredictionMarket.StraightWin, parsed.RequestedMarkets);
    }

    private static DataAnalyzerService CreateAnalyzer(PredictionSettings settings)
    {
        return new DataAnalyzerService(
            new ProbabilityCalculator(),
            new PassThroughCalibrationService(),
            new PassThroughThresholdTuningService(),
            new PassThroughCorrectionService(),
            Options.Create(settings));
    }

    private sealed class PassThroughCalibrationService : ICalibrationService
    {
        public double Calibrate(PredictionMarket market, double rawProbability, string? league = null) => rawProbability;
        public CalibrationDecision CalibrateWithDecision(PredictionMarket market, double rawProbability, string? league = null) =>
            new() { Probability = rawProbability, CalibratorUsed = "Identity" };
        public Task RebuildProfilesAsync() => Task.CompletedTask;
    }

    private sealed class PassThroughThresholdTuningService : IThresholdTuningService
    {
        public double GetThreshold(PredictionMarket market, double fallbackThreshold, string? league = null) => fallbackThreshold;
        public ThresholdDecision GetThresholdDecision(PredictionMarket market, double fallbackThreshold, string? league = null) =>
            new() { Threshold = fallbackThreshold, ThresholdSource = "Configured" };
        public Task RebuildProfilesAsync() => Task.CompletedTask;
    }

    private sealed class PassThroughCorrectionService : IProbabilityCorrectionService
    {
        public double ApplyCorrection(PredictionMarket market, double rawProbability) => rawProbability;
        public Task RebuildProfilesAsync() => Task.CompletedTask;
    }
}
