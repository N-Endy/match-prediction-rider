using System.Text.Json;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure;
using MatchPredictor.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.ML.Trainers.LightGbm;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class MlCalibrationAndFlashScoreHtTests
{
    [Fact]
    public void BuildTrainingRow_InvertsLabelAndFallback_ForNoBttsObservations()
    {
        var nowUtc = DateTime.UtcNow;
        var json = JsonSerializer.Serialize(new
        {
            market = nameof(PredictionMarket.BothTeamsScore),
            bookmakerSignal = new { btts = 0.35 },
            calculatorSignal = new { btts = 0.32 },
            statisticalSignal = new { btts = 0.30 }
        });

        var bttsYesHit = new ForecastObservation
        {
            Market = PredictionMarket.BothTeamsScore,
            PredictedOutcome = "BTTS",
            RawProbability = 0.65,
            OutcomeOccurred = true,
            CreatedAt = nowUtc.AddDays(-1),
            SettledAt = nowUtc,
            FeatureContributionsJson = json
        };

        var noBttsHit = new ForecastObservation
        {
            Market = PredictionMarket.BothTeamsScore,
            PredictedOutcome = "No BTTS",
            RawProbability = 0.68,
            OutcomeOccurred = true, // No BTTS won => BTTS did NOT occur => P(BTTS=Yes) label must be false
            CreatedAt = nowUtc.AddDays(-1),
            SettledAt = nowUtc,
            FeatureContributionsJson = json
        };

        var noBttsMissNoJson = new ForecastObservation
        {
            Market = PredictionMarket.BothTeamsScore,
            PredictedOutcome = "No BTTS",
            RawProbability = 0.72,
            OutcomeOccurred = false, // No BTTS lost => BTTS DID occur => P(BTTS=Yes) label must be true
            CreatedAt = nowUtc.AddDays(-1),
            SettledAt = nowUtc,
            FeatureContributionsJson = "{}"
        };

        var emptySnapshots = new Dictionary<string, List<FixtureFeatureSnapshot>>();
        var rowYes = MarketPredictionModelService.BuildTrainingRow(bttsYesHit, emptySnapshots)!;
        var rowNoHit = MarketPredictionModelService.BuildTrainingRow(noBttsHit, emptySnapshots)!;
        var rowNoMiss = MarketPredictionModelService.BuildTrainingRow(noBttsMissNoJson, emptySnapshots)!;

        Assert.True(rowYes.Label);
        Assert.False(rowNoHit.Label);
        Assert.Equal(0.35f, rowNoHit.BookmakerProbability, 3);
        Assert.True(rowNoMiss.Label);
        Assert.Equal(0.28f, rowNoMiss.CalculatorProbability, 3);
    }

    [Fact]
    public void ParseSignals_RejectsZeroAndOneUninitializedDefaults()
    {
        var json = JsonSerializer.Serialize(new
        {
            market = nameof(PredictionMarket.Over25Goals),
            bookmakerSignal = new { over25 = 0.56 },
            calculatorSignal = new { over25 = 0.58 },
            statisticalSignal = new { over25 = 0.0 }
        });

        var parsed = MarketPredictionModelService.ParseSignals(json, fallback: 0.50);

        Assert.Equal(0.58, parsed.Calculator, 4);
        Assert.Equal(0.56, parsed.Bookmaker!.Value, 4);
        Assert.Null(parsed.Statistical);

        var features = MarketPredictionModelService.MapFeatures(
            parsed.Calculator,
            parsed.Statistical,
            parsed.Bookmaker,
            featureSnapshot: null);

        Assert.Equal(0f, features.HasStatistical);
        Assert.True(float.IsNaN(features.StatisticalProbability));
        Assert.Equal(1f, features.HasBookmaker);
    }

    [Fact]
    public void BuildLightGbmOptions_EnforcesSingleThreadAndRegularization()
    {
        var options = MarketPredictionModelService.BuildLightGbmOptions();

        Assert.Equal(1, options.NumberOfThreads);
        Assert.Equal(15, options.NumberOfLeaves);
        Assert.Equal(40, options.MinimumExampleCountPerLeaf);
        Assert.Equal(0.03, options.LearningRate);
        Assert.Equal(120, options.NumberOfIterations);

        var booster = Assert.IsType<GradientBooster.Options>(options.Booster);
        Assert.Equal(1.0, booster.L2Regularization);
        Assert.Equal(0.8, booster.SubsampleFraction);
        Assert.Equal(0.8, booster.FeatureFraction);
    }

    [Fact]
    public void ParseScoreDataHtml_CapturesHalfTimeScoreOnHtClock_AndExtractsDetailPath()
    {
        var html = """
            <h4>ENGLAND: Premier League</h4>
            <span class="live">HT</span>Arsenal - Everton<a class="live" href="/match/abc12345/">1-0</a><br/>
            <span>15:00</span>Chelsea - Fulham<a class="fin" href="/match/xyz98765/">2-1</a><br/>
            """;

        var parsed = WebScraperService.ParseScoreDataHtml(html, new DateOnly(2026, 12, 6));

        Assert.Equal(2, parsed.Count);

        var htMatch = parsed[0];
        Assert.Equal("Arsenal", htMatch.HomeTeam);
        Assert.Equal("Everton", htMatch.AwayTeam);
        Assert.True(htMatch.IsLive);
        Assert.Equal("1:0", htMatch.Score);
        Assert.Equal("1:0", htMatch.HalfTimeScore);
        Assert.Equal("/match/abc12345/", htMatch.DetailPath);

        var finMatch = parsed[1];
        Assert.Equal("Chelsea", finMatch.HomeTeam);
        Assert.Equal("Fulham", finMatch.AwayTeam);
        Assert.False(finMatch.IsLive);
        Assert.Equal("2:1", finMatch.Score);
        Assert.Null(finMatch.HalfTimeScore);
        Assert.Equal("/match/xyz98765/", finMatch.DetailPath);
    }

    [Theory]
    [InlineData("<div>Final 2-1</div><div>(1-0, 1-1)</div>", "1:0")]
    [InlineData("<div>Final 1-2</div><div>(0-2, 1-0)</div>", "0:2")]
    [InlineData("<div>1st Half: 2 - 1</div>", "2:1")]
    [InlineData("<div>Half-Time 0:0</div>", "0:0")]
    [InlineData("<div>Scheduled 18:00</div>", null)]
    [InlineData("", null)]
    public void ParseFlashScoreDetailHalfTimeScore_ParsesSupportedFormats(string html, string? expected)
    {
        var actual = WebScraperService.ParseFlashScoreDetailHalfTimeScore(html);

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("true", true)]
    [InlineData(null, true)]
    public void ResolveSofaScoreFallbackEnabled_HonorsConfigFlag(string? configured, bool expected)
    {
        var values = new Dictionary<string, string?>();
        if (configured is not null)
        {
            values["ScrapingValues:EnableSofaScoreFallback"] = configured;
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

        Assert.Equal(expected, WebScraperService.ResolveSofaScoreFallbackEnabled(config));
    }
}
