using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Services;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class DataAnalyzerServiceTests
{
    [Fact]
    public void StraightWin_UsesHigherCalibratedSideAndRespectsConfiguredThreshold()
    {
        var match = CreateMatch();
        var service = new DataAnalyzerService(
            new FakeProbabilityCalculator
            {
                HomeWin = 0.66,
                AwayWin = 0.62
            },
            new FakeCalibrationService((market, raw) =>
            {
                return (market, raw) switch
                {
                    (PredictionMarket.HomeWin, 0.66) => 0.69,
                    (PredictionMarket.AwayWin, 0.62) => 0.72,
                    _ => raw
                };
            }),
            new FakeThresholdTuningService(),
            new IdentityProbabilityCorrectionService(),
            Options.Create(new PredictionSettings
            {
                HomeWinStrong = 0.68,
                AwayWinStrong = 0.70
            }));

        var candidates = service.StraightWin([match]);
        var candidate = Assert.Single(candidates);

        Assert.Equal("StraightWin", candidate.PredictionCategory);
        Assert.Equal("Away Win", candidate.PredictedOutcome);
        Assert.Equal(0.62, candidate.RawProbability, 3);
        Assert.Equal(0.72, candidate.CalibratedProbability, 3);
        Assert.Equal("Bucket", candidate.CalibratorUsed);
        Assert.Equal(0.70, candidate.ThresholdUsed, 3);
        Assert.Equal("Configured", candidate.ThresholdSource);
        Assert.True(candidate.WasPublished);
    }

    [Fact]
    public void OverTwoGoals_CarriesRawAndCalibratedProbability()
    {
        var match = CreateMatch();
        match.OverTwoGoals = 0.55;
        match.UnderTwoGoals = 0.45;
        match.NormalizeSourceProbabilities();
        var service = new DataAnalyzerService(
            new FakeProbabilityCalculator
            {
                Over25 = 0.57
            },
            new FakeCalibrationService((market, raw) =>
                market == PredictionMarket.Over25Goals ? 0.60 : raw),
            new FakeThresholdTuningService(),
            new IdentityProbabilityCorrectionService(),
            Options.Create(new PredictionSettings
            {
                OverTwoGoalsStrongThreshold = 0.58
            }));

        var candidates = service.OverTwoGoals([match]);
        var candidate = Assert.Single(candidates);

        Assert.Equal("Over2.5Goals", candidate.PredictionCategory);
        Assert.Equal("Over 2.5", candidate.PredictedOutcome);
        Assert.Equal(0.57, candidate.RawProbability, 3);
        Assert.Equal(0.60, candidate.CalibratedProbability, 3);
        Assert.Equal("Bucket", candidate.CalibratorUsed);
        Assert.Equal(0.58, candidate.ThresholdUsed, 3);
        Assert.Equal("Configured", candidate.ThresholdSource);
        Assert.True(candidate.WasPublished);
    }

    [Fact]
    public void OverTwoGoals_PreservesExistingNormalizedWatTime()
    {
        var match = CreateMatch();
        match.OverTwoGoals = 0.55;
        match.UnderTwoGoals = 0.45;
        match.NormalizeSourceProbabilities();
        match.Time = "19:00";
        match.MatchDateTime = new DateTime(2026, 3, 12, 18, 0, 0, DateTimeKind.Utc);

        var service = new DataAnalyzerService(
            new FakeProbabilityCalculator
            {
                Over25 = 0.61
            },
            new FakeCalibrationService((_, raw) => raw),
            new FakeThresholdTuningService(),
            new IdentityProbabilityCorrectionService(),
            Options.Create(new PredictionSettings
            {
                OverTwoGoalsStrongThreshold = 0.58
            }));

        var candidates = service.OverTwoGoals([match]);
        var candidate = Assert.Single(candidates);

        Assert.Equal("19:00", candidate.Time);
        Assert.Equal(match.MatchDateTime, candidate.MatchDateTime);
    }

    [Fact]
    public void BuildForecastCandidates_CapturesCalibrationAndThresholdProvenance()
    {
        var match = CreateMatch();
        match.BttsYes = 0.58;
        match.BttsNo = 0.42;
        match.NormalizeSourceProbabilities();
        var thresholdService = new FakeThresholdTuningService
        {
            Decisions =
            {
                [PredictionMarket.BothTeamsScore] = new ThresholdDecision
                {
                    Threshold = 0.61,
                    ThresholdSource = "Tuned"
                }
            }
        };

        var service = new DataAnalyzerService(
            new FakeProbabilityCalculator
            {
                Btts = 0.64
            },
            new FakeCalibrationService((market, raw) =>
                market == PredictionMarket.BothTeamsScore
                    ? new CalibrationDecision { Probability = 0.67, CalibratorUsed = "Beta" }
                    : new CalibrationDecision { Probability = raw, CalibratorUsed = "Bucket" }),
            thresholdService,
            new IdentityProbabilityCorrectionService(),
            Options.Create(new PredictionSettings
            {
                BttsScoreThreshold = 0.55
            }));

        var candidates = service.SelectPublishedPredictions(service.BuildForecastCandidates([match]));
        var candidate = Assert.Single(candidates, c => c.Market == PredictionMarket.BothTeamsScore);

        Assert.Equal("Beta", candidate.CalibratorUsed);
        Assert.Equal(0.61, candidate.ThresholdUsed, 3);
        Assert.Equal("Tuned", candidate.ThresholdSource);
        Assert.True(candidate.WasPublished);
    }

    [Fact]
    public void BuildForecastCandidates_ComputesProbabilitySnapshotOncePerMatch()
    {
        var match = CreateMatch();
        var probabilityCalculator = new FakeProbabilityCalculator
        {
            Btts = 0.61,
            Over25 = 0.58,
            Under25 = 0.42,
            HomeWin = 0.55,
            AwayWin = 0.23
        };
        var service = new DataAnalyzerService(
            probabilityCalculator,
            new FakeCalibrationService((_, raw) => raw),
            new FakeThresholdTuningService(),
            new IdentityProbabilityCorrectionService(),
            Options.Create(new PredictionSettings()));

        var candidates = service.BuildForecastCandidates([match]);

        Assert.Equal(7, candidates.Count);
        Assert.Contains(candidates, c => c.Market == PredictionMarket.BothTeamsScore && c.PredictedOutcome == "BTTS");
        Assert.Contains(candidates, c => c.Market == PredictionMarket.BothTeamsScore && c.PredictedOutcome == "No BTTS");
        Assert.Equal(1, probabilityCalculator.CalculateProbabilitiesCalls);
        Assert.Equal(0, probabilityCalculator.SingleMarketCalls);
    }

    [Fact]
    public void BuildForecastCandidates_WritesUnder25OnProbabilitySignals()
    {
        var match = CreateMatch();
        var service = new DataAnalyzerService(
            new FakeProbabilityCalculator
            {
                Btts = 0.50,
                Over25 = 0.62,
                Under25 = 0.38,
                HomeWin = 0.44,
                AwayWin = 0.28
            },
            new FakeCalibrationService((_, raw) => raw),
            new FakeThresholdTuningService(),
            new IdentityProbabilityCorrectionService(),
            Options.Create(new PredictionSettings()));

        var under = Assert.Single(
            service.BuildForecastCandidates([match]),
            candidate => candidate.Market == PredictionMarket.Under25Goals);

        using var document = JsonDocument.Parse(under.FeatureContributionsJson);
        var calculator = document.RootElement.GetProperty("calculatorSignal");
        Assert.Equal(0.62, calculator.GetProperty("over25").GetDouble(), 6);
        Assert.Equal(0.38, calculator.GetProperty("under25").GetDouble(), 6);
    }

    [Fact]
    public void SelectPublishedPredictions_PublishesDraw_WhenMatchHasExplicitOneX2()
    {
        var match = CreateMatch();
        match.HomeWin = 0.35;
        match.Draw = 0.32;
        match.AwayWin = 0.33;
        match.NormalizeSourceProbabilities();

        var service = CreateDrawAnalyzer(homeWin: 0.28, awayWin: 0.22);

        var published = service.SelectPublishedPredictions(service.BuildForecastCandidates([match]));
        var draw = Assert.Single(published, candidate => candidate.Market == PredictionMarket.Draw);

        Assert.True(draw.WasPublished);
        Assert.True(draw.CalibratedProbability >= draw.ThresholdUsed);
        Assert.Equal(0.45, draw.ThresholdUsed, 3);
    }

    [Fact]
    public void SelectPublishedPredictions_DoesNotPublishDraw_WhenNeitherOneX2NorBookmakerDrawExists()
    {
        var match = CreateMatch();
        var service = CreateDrawAnalyzer(homeWin: 0.28, awayWin: 0.22);

        var published = service.SelectPublishedPredictions(service.BuildForecastCandidates([match]));

        Assert.DoesNotContain(published, candidate => candidate.Market == PredictionMarket.Draw);
    }

    [Fact]
    public void SelectPublishedPredictions_PublishesDraw_WhenBookmakerSuppliesDrawQuote()
    {
        var match = CreateMatch();
        var bookmakerSignals = new BookmakerSignalSet();
        bookmakerSignals.Add(match, new PartialMatchProbabilities(Draw: 0.48));

        var service = CreateDrawAnalyzer(homeWin: 0.28, awayWin: 0.22);

        var published = service.SelectPublishedPredictions(
            service.BuildForecastCandidates([match], bookmakerSignals));
        var draw = Assert.Single(published, candidate => candidate.Market == PredictionMarket.Draw);

        Assert.True(draw.WasPublished);
        Assert.True(draw.CalibratedProbability >= draw.ThresholdUsed);
    }

    private static DataAnalyzerService CreateDrawAnalyzer(double homeWin, double awayWin)
    {
        return new DataAnalyzerService(
            new FakeProbabilityCalculator
            {
                HomeWin = homeWin,
                AwayWin = awayWin
            },
            new FakeCalibrationService((_, raw) => raw),
            new FakeThresholdTuningService(),
            new IdentityProbabilityCorrectionService(),
            Options.Create(new PredictionSettings
            {
                DrawStrongThreshold = 0.45
            }));
    }

    private static MatchData CreateMatch()
    {
        return new MatchData
        {
            Date = "12-03-2026",
            Time = "18:00",
            League = "Test League",
            HomeTeam = "Alpha",
            AwayTeam = "Beta"
        };
    }

    private sealed class FakeProbabilityCalculator : IProbabilityCalculator
    {
        public double Btts { get; set; }
        public double Over25 { get; set; }
        public double Under25 { get; set; }
        public double HomeWin { get; set; }
        public double AwayWin { get; set; }
        public double DoubleChance1X { get; set; }
        public double DoubleChanceX2 { get; set; }
        public int CalculateProbabilitiesCalls { get; private set; }
        public int SingleMarketCalls { get; private set; }

        public MatchProbabilities CalculateProbabilities(MatchData match)
        {
            CalculateProbabilitiesCalls++;
            return new MatchProbabilities(
                Btts: Btts,
                Over25: Over25,
                Under25: Under25,
                Draw: Math.Clamp(1.0 - (HomeWin + AwayWin), 0.0, 1.0),
                HomeWin: HomeWin,
                AwayWin: AwayWin,
                DoubleChance1X: DoubleChance1X,
                DoubleChanceX2: DoubleChanceX2);
        }

        public double CalculateBttsProbability(MatchData match)
        {
            SingleMarketCalls++;
            return Btts;
        }

        public double CalculateOverTwoGoalsProbability(MatchData match)
        {
            SingleMarketCalls++;
            return Over25;
        }

        public double CalculateUnderTwoGoalsProbability(MatchData match)
        {
            SingleMarketCalls++;
            return Under25;
        }

        public double CalculateHomeWinProbability(MatchData match)
        {
            SingleMarketCalls++;
            return HomeWin;
        }

        public double CalculateAwayWinProbability(MatchData match)
        {
            SingleMarketCalls++;
            return AwayWin;
        }
    }

    private sealed class FakeCalibrationService : ICalibrationService
    {
        private readonly Func<PredictionMarket, double, CalibrationDecision> _calibrate;

        public FakeCalibrationService(Func<PredictionMarket, double, double> calibrate)
            : this((market, raw) => new CalibrationDecision
            {
                Probability = calibrate(market, raw),
                CalibratorUsed = "Bucket"
            })
        {
        }

        public FakeCalibrationService(Func<PredictionMarket, double, CalibrationDecision> calibrate)
        {
            _calibrate = calibrate;
        }

        public double Calibrate(PredictionMarket market, double rawProbability, string? league = null) =>
            _calibrate(market, rawProbability).Probability;

        public CalibrationDecision CalibrateWithDecision(PredictionMarket market, double rawProbability, string? league = null) =>
            _calibrate(market, rawProbability);

        public Task RebuildProfilesAsync() => Task.CompletedTask;
    }

    private sealed class FakeThresholdTuningService : IThresholdTuningService
    {
        public Dictionary<PredictionMarket, ThresholdDecision> Decisions { get; } = new();

        public double GetThreshold(PredictionMarket market, double fallbackThreshold, string? league = null) =>
            GetThresholdDecision(market, fallbackThreshold).Threshold;

        public ThresholdDecision GetThresholdDecision(PredictionMarket market, double fallbackThreshold, string? league = null)
        {
            if (Decisions.TryGetValue(market, out var decision))
            {
                return decision;
            }

            return new ThresholdDecision
            {
                Threshold = fallbackThreshold,
                ThresholdSource = "Configured"
            };
        }

        public Task RebuildProfilesAsync() => Task.CompletedTask;
    }

    private sealed class IdentityProbabilityCorrectionService : IProbabilityCorrectionService
    {
        public double ApplyCorrection(PredictionMarket market, double rawProbability) => rawProbability;

        public Task RebuildProfilesAsync() => Task.CompletedTask;
    }

    private sealed class StubShrinkageService : IBookmakerShrinkageTuningService
    {
        public double ApplyShrinkage(
            PredictionMarket market,
            double calibratedProbability,
            double? bookmakerProbability,
            bool hasSignificantDrift,
            out bool shrinkageApplied)
        {
            if (market == PredictionMarket.Over25Goals && bookmakerProbability.HasValue && calibratedProbability - bookmakerProbability.Value > 0.10)
            {
                shrinkageApplied = true;
                return 0.62;
            }

            shrinkageApplied = false;
            return calibratedProbability;
        }

        public Task RebuildProfilesAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public void BuildForecastCandidates_PreservesBookmakerShrinkageOnBinaryPair_WithoutNormalizationDilution()
    {
        var analyzer = new DataAnalyzerService(
            new FakeProbabilityCalculator
            {
                Over25 = 0.78,
                Under25 = 0.22,
                HomeWin = 0.50,
                AwayWin = 0.25
            },
            new FakeCalibrationService((_, raw) => raw),
            new FakeThresholdTuningService(),
            new IdentityProbabilityCorrectionService(),
            Options.Create(new PredictionSettings()),
            bookmakerShrinkageTuningService: new StubShrinkageService());

        var match = CreateMatch();
        var bookmakerSignals = new BookmakerSignalSet();
        bookmakerSignals.Add(match, new PartialMatchProbabilities(Over25: 0.50, Under25: 0.50));

        var candidates = analyzer.BuildForecastCandidates([match], bookmakerSignals);
        var over25 = candidates.Single(c => c.Market == PredictionMarket.Over25Goals);
        var under25 = candidates.Single(c => c.Market == PredictionMarket.Under25Goals);

        Assert.Equal(0.62, over25.CalibratedProbability, 3);
        Assert.Equal(0.38, under25.CalibratedProbability, 3);
        Assert.Contains("\"shrinkageApplied\":true", over25.FeatureContributionsJson);
    }

    [Fact]
    public void BuildForecastCandidates_IncludesExplicitDoubleChanceBookmakerSignals_InFeatureContributionsJson()
    {
        var analyzer = new DataAnalyzerService(
            new FakeProbabilityCalculator
            {
                Over25 = 0.55,
                Under25 = 0.45,
                HomeWin = 0.52,
                AwayWin = 0.20,
                DoubleChance1X = 0.80,
                DoubleChanceX2 = 0.48
            },
            new FakeCalibrationService((_, raw) => raw),
            new FakeThresholdTuningService(),
            new IdentityProbabilityCorrectionService(),
            Options.Create(new PredictionSettings()));

        var match = CreateMatch();
        var bookmakerSignals = new BookmakerSignalSet();
        bookmakerSignals.Add(match, new PartialMatchProbabilities(
            DoubleChance1X: 0.79,
            DoubleChanceX2: 0.47,
            DoubleChance12: 0.73));

        var candidates = analyzer.BuildForecastCandidates([match], bookmakerSignals);
        var dcCandidate = candidates.First(c => c.Market == PredictionMarket.DoubleChance && c.PredictedOutcome == "1X");

        Assert.Contains("\"doubleChance1X\":0.79", dcCandidate.FeatureContributionsJson);
        Assert.Contains("\"doubleChanceX2\":0.47", dcCandidate.FeatureContributionsJson);
    }
}
