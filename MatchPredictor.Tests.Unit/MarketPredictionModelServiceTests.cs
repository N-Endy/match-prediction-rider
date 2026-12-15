using System.Text.Json;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Services;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class MarketPredictionModelServiceTests
{
    [Fact]
    public void ParseSignals_ReadsExplicitUnder25()
    {
        const string json = """
            {
              "market": "Under25Goals",
              "calculatorSignal": { "over25": 0.58, "under25": 0.42 },
              "statisticalSignal": { "over25": 0.61, "under25": 0.39 },
              "bookmakerSignal": { "over25": 0.55, "under25": 0.45 }
            }
            """;

        var signals = MarketPredictionModelService.ParseSignals(json, fallback: 0.5);

        Assert.Equal(0.42, signals.Calculator, 6);
        Assert.Equal(0.39, signals.Statistical.GetValueOrDefault(), 6);
        Assert.Equal(0.45, signals.Bookmaker.GetValueOrDefault(), 6);
    }

    [Fact]
    public void ParseSignals_ComplementsHistoricalOver25ForUnder25Market()
    {
        const string json = """
            {
              "market": "Under25Goals",
              "calculatorSignal": { "btts": 0.50, "over25": 0.62, "homeWin": 0.40, "awayWin": 0.30, "draw": 0.30 },
              "statisticalSignal": { "over25": 0.70 },
              "bookmakerSignal": { "over25": 0.55 }
            }
            """;

        var signals = MarketPredictionModelService.ParseSignals(json, fallback: 0.5);

        Assert.Equal(0.38, signals.Calculator, 6);
        Assert.Equal(0.30, signals.Statistical.GetValueOrDefault(), 6);
        Assert.Equal(0.45, signals.Bookmaker.GetValueOrDefault(), 6);
    }

    [Fact]
    public void MapFeatures_UsesNaNAndFlagsWhenSnapshotAndSignalsAreMissing()
    {
        var input = MarketPredictionModelService.MapFeatures(
            calculatorProbability: 0.58,
            statisticalProbability: null,
            bookmakerProbability: null,
            featureSnapshot: null);

        Assert.Equal(0.58f, input.CalculatorProbability);
        Assert.True(float.IsNaN(input.StatisticalProbability));
        Assert.True(float.IsNaN(input.BookmakerProbability));
        Assert.True(float.IsNaN(input.HomeRestDays));
        Assert.True(float.IsNaN(input.HomeFormPoints));
        Assert.True(float.IsNaN(input.HeadToHeadHomeWins));
        Assert.Equal(0f, input.HasSnapshot);
        Assert.Equal(0f, input.HasStatistical);
        Assert.Equal(0f, input.HasBookmaker);
        Assert.Equal(0f, input.HasRestDays);
        Assert.True(float.IsNaN(input.HomeHtGoalsForPerMatch));
        Assert.True(float.IsNaN(input.AwayHtGoalsForPerMatch));
        Assert.True(float.IsNaN(input.HomeOver05HtRate));
        Assert.True(float.IsNaN(input.ExpectedFirstHalfGoalsProxy));
        Assert.Equal(0f, input.HasHalfTimeForm);
    }

    [Fact]
    public void MapFeatures_PopulatesSixHalfTimeFormFeaturesAndExpectedFirstHalfGoalsProxy()
    {
        var snapshot = new FixtureFeatureSnapshot
        {
            FixtureKey = "fx-ht",
            HomeHtGoalsForPerMatch = 0.80,
            AwayHtGoalsForPerMatch = 0.60,
            HomeHtGoalsAgainstPerMatch = 0.40,
            AwayHtGoalsAgainstPerMatch = 0.70,
            HomeOver05HtRate = 0.75,
            AwayOver05HtRate = 0.65
        };

        var input = MarketPredictionModelService.MapFeatures(
            calculatorProbability: 0.74,
            statisticalProbability: 0.71,
            bookmakerProbability: 0.73,
            featureSnapshot: snapshot);

        Assert.Equal(0.80f, input.HomeHtGoalsForPerMatch, 4);
        Assert.Equal(0.60f, input.AwayHtGoalsForPerMatch, 4);
        Assert.Equal(0.40f, input.HomeHtGoalsAgainstPerMatch, 4);
        Assert.Equal(0.70f, input.AwayHtGoalsAgainstPerMatch, 4);
        Assert.Equal(0.75f, input.HomeOver05HtRate, 4);
        Assert.Equal(0.65f, input.AwayOver05HtRate, 4);
        // 0.5*(0.80+0.70) + 0.5*(0.60+0.40) = 0.75 + 0.50 = 1.25
        Assert.Equal(1.25f, input.ExpectedFirstHalfGoalsProxy, 4);
        Assert.Equal(1f, input.HasHalfTimeForm);
    }

    [Fact]
    public void MapFeatures_KeepsSnapshotValuesAndMarksRestWhenPresent()
    {
        var snapshot = new FixtureFeatureSnapshot
        {
            FixtureKey = "fx-1",
            HomeRestDays = 6,
            AwayRestDays = 3,
            HomeFormPointsPerMatch = 1.4,
            AwayFormPointsPerMatch = 0.8,
            HeadToHeadHomeWins = 2,
            HeadToHeadDraws = 1,
            HeadToHeadAwayWins = 0
        };

        var input = MarketPredictionModelService.MapFeatures(
            calculatorProbability: 0.51,
            statisticalProbability: 0.47,
            bookmakerProbability: 0.49,
            featureSnapshot: snapshot);

        Assert.Equal(6f, input.HomeRestDays);
        Assert.Equal(3f, input.AwayRestDays);
        Assert.Equal(3f, input.RestDayDifferential);
        Assert.Equal(1.4f, input.HomeFormPoints);
        Assert.Equal(2f, input.HeadToHeadHomeWins);
        Assert.Equal(0f, input.HeadToHeadAwayWins);
        Assert.Equal(1f, input.HasSnapshot);
        Assert.Equal(1f, input.HasStatistical);
        Assert.Equal(1f, input.HasBookmaker);
        Assert.Equal(1f, input.HasRestDays);
    }

    [Fact]
    public void BuildTrainingRow_JoinsSnapshotAndDoesNotCopyCalculatorIntoMissingSignals()
    {
        var forecast = new ForecastObservation
        {
            FixtureKey = "fx-kiev",
            Market = PredictionMarket.Under25Goals,
            RawProbability = 0.58,
            OutcomeOccurred = true,
            CreatedAt = new DateTime(2026, 8, 10, 12, 0, 0, DateTimeKind.Utc),
            MatchDateTime = new DateTime(2026, 8, 11, 15, 0, 0, DateTimeKind.Utc),
            FeatureContributionsJson = JsonSerializer.Serialize(new
            {
                market = "Under25Goals",
                calculatorSignal = new { over25 = 0.60 },
                statisticalSignal = (object?)null,
                bookmakerSignal = (object?)null
            })
        };
        var snapshots = new[]
        {
            new FixtureFeatureSnapshot
            {
                FixtureKey = "fx-kiev",
                CapturedAtUtc = new DateTime(2026, 8, 11, 10, 0, 0, DateTimeKind.Utc),
                HomeRestDays = 4
            }
        };

        var row = MarketPredictionModelService.BuildTrainingRow(forecast, snapshots);

        Assert.NotNull(row);
        Assert.Equal(0.40f, row.CalculatorProbability);
        Assert.True(float.IsNaN(row.StatisticalProbability));
        Assert.True(float.IsNaN(row.BookmakerProbability));
        Assert.Equal(1f, row.HasSnapshot);
        Assert.Equal(0f, row.HasRestDays);
        Assert.True(float.IsNaN(row.AwayRestDays));
    }

    [Fact]
    public void IndexFeatureSnapshots_SelectsLatestPreKickoffSnapshotPerFixtureCaseInsensitively()
    {
        var kickoff = new DateTime(2026, 8, 11, 15, 0, 0, DateTimeKind.Utc);
        var snapshots = new[]
        {
            new FixtureFeatureSnapshot
            {
                FixtureKey = "FX-ALPHA",
                CapturedAtUtc = kickoff.AddHours(-6),
                HomeRestDays = 3,
                AwayRestDays = 4
            },
            new FixtureFeatureSnapshot
            {
                FixtureKey = "fx-alpha",
                CapturedAtUtc = kickoff.AddHours(-1),
                HomeRestDays = 5,
                AwayRestDays = 2
            },
            new FixtureFeatureSnapshot
            {
                FixtureKey = "fx-alpha",
                CapturedAtUtc = kickoff.AddHours(1), // Post-kickoff must be ignored (no lookahead leakage)
                HomeRestDays = 9,
                AwayRestDays = 9
            }
        };

        var lookup = MarketPredictionModelService.IndexFeatureSnapshots(snapshots);
        var forecast = new ForecastObservation
        {
            FixtureKey = "fx-ALPHA",
            Market = PredictionMarket.BothTeamsScore,
            RawProbability = 0.55,
            OutcomeOccurred = true,
            CreatedAt = kickoff.AddHours(-2),
            MatchDateTime = kickoff
        };

        var row = MarketPredictionModelService.BuildTrainingRow(forecast, lookup);

        Assert.NotNull(row);
        Assert.Equal(5f, row.HomeRestDays);
        Assert.Equal(2f, row.AwayRestDays);
        Assert.Equal(3f, row.RestDayDifferential);
        Assert.Equal(1f, row.HasRestDays);
    }

    [Fact]
    public void BuildLightGbmOptions_PinsSingleThreadForContainerStability()
    {
        var options = MarketPredictionModelService.BuildLightGbmOptions();

        Assert.Equal(1, options.NumberOfThreads);
        Assert.Equal(nameof(MarketPredictionModelService.MarketModelInput.Label), options.LabelColumnName);
        Assert.Equal("Features", options.FeatureColumnName);
        Assert.Equal(nameof(MarketPredictionModelService.MarketModelInput.Weight), options.ExampleWeightColumnName);
    }

    [Fact]
    public void MapFeatures_ComputesZeroCostInteractionCurveAndLeagueTierFeatures_WithTrainServeParity()
    {
        var kickoff = new DateTime(2026, 12, 6, 15, 0, 0, DateTimeKind.Utc);
        var match = new MatchData
        {
            FixtureKey = "fx-parity",
            League = "England - Premier League",
            HomeWin = 0.55,
            Draw = 0.25,
            AwayWin = 0.20,
            OverTwoGoals = 0.58,
            UnderTwoGoals = 0.42,
            BttsYes = 0.62,
            BttsNo = 0.38,
            OverOnePointFive = 0.81,
            OverThreeGoals = 0.34,
            AhZeroHome = 0.72,
            AhMinusHalfHome = 0.55,
            AhMinusOneHome = 0.38
        };

        var snapshot = new FixtureFeatureSnapshot
        {
            FixtureKey = "fx-parity",
            CapturedAtUtc = kickoff.AddHours(-2),
            HomeRestDays = 6,
            AwayRestDays = 4,
            HomeFormPointsPerMatch = 2.2,
            AwayFormPointsPerMatch = 1.2,
            HomeFormGoalsForPerMatch = 2.0,
            HomeFormGoalsAgainstPerMatch = 0.8,
            AwayFormGoalsForPerMatch = 1.4,
            AwayFormGoalsAgainstPerMatch = 1.6
        };

        var inferenceContext = MarketPredictionModelService.ExtractMarketContext(match);
        var inferenceRow = MarketPredictionModelService.MapFeatures(
            calculatorProbability: 0.60,
            statisticalProbability: 0.54,
            bookmakerProbability: 0.52,
            featureSnapshot: snapshot,
            label: true,
            weight: 1f,
            marketContext: inferenceContext);

        var forecast = new ForecastObservation
        {
            FixtureKey = "fx-parity",
            League = "England - Premier League",
            Market = PredictionMarket.BothTeamsScore,
            PredictedOutcome = "BTTS",
            RawProbability = 0.60,
            OutcomeOccurred = true,
            CreatedAt = kickoff.AddHours(-1),
            MatchDateTime = kickoff,
            SettledAt = kickoff.AddHours(2),
            FeatureContributionsJson = JsonSerializer.Serialize(new
            {
                market = "BothTeamsScore",
                calculatorSignal = new { btts = 0.60 },
                statisticalSignal = new { btts = 0.54 },
                bookmakerSignal = new { btts = 0.52 }
            })
        };

        var trainingRow = MarketPredictionModelService.BuildTrainingRow(
            forecast,
            MarketPredictionModelService.IndexFeatureSnapshots([snapshot]),
            new Dictionary<string, MarketPredictionModelService.MatchMarketContext>(StringComparer.OrdinalIgnoreCase)
            {
                ["fx-parity"] = inferenceContext
            })!;

        // Disagreement features
        Assert.Equal(-0.08f, inferenceRow.BookmakerMinusCalculator, 4);
        Assert.Equal(-0.06f, inferenceRow.StatisticalMinusCalculator, 4);
        Assert.Equal(0.08f, inferenceRow.SignalSpread, 4);

        // Cross-market & AH/O-U curve features
        Assert.Equal(0.35f, inferenceRow.CrossMarketMatchDominance, 4);
        Assert.Equal(0.25f, inferenceRow.CrossMarketDrawProb, 4);
        Assert.Equal(0.58f, inferenceRow.CrossMarketOver25Prob, 4);
        Assert.Equal(0.62f, inferenceRow.CrossMarketBttsProb, 4);
        Assert.Equal(0.81f, inferenceRow.Over15CurveProb, 4);
        Assert.Equal(0.34f, inferenceRow.Over35CurveProb, 4);
        Assert.Equal(0.72f, inferenceRow.AhHomeWinLineProb, 4);
        Assert.Equal(0.38f, inferenceRow.AhHomeBlowoutProb, 4);

        // Team attack/defense & league tier
        // homeExp = 0.5*(2.0+1.6) = 1.8, awayExp = 0.5*(1.4+0.8) = 1.1
        Assert.Equal(1.0f, inferenceRow.FormPointsDifferential, 4);
        Assert.Equal(2.9f, inferenceRow.ExpectedTotalGoalsProxy, 4);
        Assert.Equal(0.7f, inferenceRow.GoalSupremacyProxy, 4);
        Assert.Equal(1.1f, inferenceRow.MinTeamScoringProxy, 4);
        Assert.Equal(2f, inferenceRow.LeagueEfficiencyTierCode);

        // Exact train/serve parity
        Assert.Equal(inferenceRow.BookmakerMinusCalculator, trainingRow.BookmakerMinusCalculator, 5);
        Assert.Equal(inferenceRow.SignalSpread, trainingRow.SignalSpread, 5);
        Assert.Equal(inferenceRow.CrossMarketMatchDominance, trainingRow.CrossMarketMatchDominance, 5);
        Assert.Equal(inferenceRow.Over35CurveProb, trainingRow.Over35CurveProb, 5);
        Assert.Equal(inferenceRow.AhHomeWinLineProb, trainingRow.AhHomeWinLineProb, 5);
        Assert.Equal(inferenceRow.AhHomeBlowoutProb, trainingRow.AhHomeBlowoutProb, 5);
        Assert.Equal(inferenceRow.ExpectedTotalGoalsProxy, trainingRow.ExpectedTotalGoalsProxy, 5);
        Assert.Equal(inferenceRow.MinTeamScoringProxy, trainingRow.MinTeamScoringProxy, 5);
        Assert.Equal(inferenceRow.LeagueEfficiencyTierCode, trainingRow.LeagueEfficiencyTierCode);
    }

    [Fact]
    public void BuildTrainingRow_FallsBackToSourceSignals_WhenMatchDataHasBeenPruned()
    {
        var kickoff = new DateTime(2026, 7, 1, 15, 0, 0, DateTimeKind.Utc);
        var forecast = new ForecastObservation
        {
            FixtureKey = "fx-pruned",
            League = "Maldives - Premier League",
            Market = PredictionMarket.Over25Goals,
            PredictedOutcome = "Over 2.5",
            RawProbability = 0.55,
            OutcomeOccurred = true,
            CreatedAt = kickoff.AddHours(-1),
            MatchDateTime = kickoff,
            SettledAt = kickoff.AddHours(2),
            FeatureContributionsJson = JsonSerializer.Serialize(new
            {
                market = "Over25Goals",
                sourceSignals = new { homeWin = 0.60, draw = 0.22, awayWin = 0.18, over25 = 0.56, bttsYes = 0.51 },
                calculatorSignal = new { over25 = 0.55 },
                bookmakerSignal = new { over25 = 0.53 }
            })
        };

        var row = MarketPredictionModelService.BuildTrainingRow(
            forecast,
            new Dictionary<string, List<FixtureFeatureSnapshot>>(),
            matchContextsByFixture: new Dictionary<string, MarketPredictionModelService.MatchMarketContext>())!;

        Assert.Equal(0.42f, row.CrossMarketMatchDominance, 4);
        Assert.Equal(0.22f, row.CrossMarketDrawProb, 4);
        Assert.Equal(0.56f, row.CrossMarketOver25Prob, 4);
        Assert.Equal(0.51f, row.CrossMarketBttsProb, 4);
        Assert.True(float.IsNaN(row.Over15CurveProb));
        Assert.True(float.IsNaN(row.AhHomeWinLineProb));
        Assert.Equal(1f, row.LeagueEfficiencyTierCode); // Secondary tier
        Assert.Equal(0f, MarketPredictionModelService.EncodeLeagueTier(null)); // Global/unknown tier
    }
}
