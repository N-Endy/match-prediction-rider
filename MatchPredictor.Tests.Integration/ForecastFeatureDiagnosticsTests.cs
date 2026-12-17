using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Services;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class ForecastFeatureDiagnosticsTests
{
    [Fact]
    public void CalculateStats_ParsesStoredFeatureContributionsIntoDiagnostics()
    {
        var service = new ForecastEvaluationService();

        const string featureJson = """
        {
            "market": "BothTeamsScore",
            "sourceSignals": { "homeWin": 0.45, "draw": 0.27, "awayWin": 0.28, "over25": 0.55, "bttsYes": 0.61 },
            "modelOutputs": { "btts": 0.63, "over25": 0.58, "under25": 0.42, "homeWin": 0.44, "awayWin": 0.29, "draw": 0.27 },
            "statisticalSignal": { "btts": 0.66, "over25": 0.6, "homeWin": 0.43, "awayWin": 0.3, "draw": 0.27 },
            "statisticalSignalApplied": true
        }
        """;

        var forecast = CreateForecast(0.63, 0.66, occurred: true, featureJson);

        var stats = service.CalculateStats(Array.Empty<Prediction>(), [forecast]);

        var diagnostic = Assert.Single(stats.FeatureDiagnostics);
        Assert.Equal("BTTS", diagnostic.PredictedOutcome);
        Assert.True(diagnostic.StatisticalSignalApplied);
        Assert.True(diagnostic.OutcomeOccurred);
        Assert.Equal(0.63, diagnostic.RawProbability, 6);
        Assert.Equal(0.66, diagnostic.CalibratedProbability, 6);

        Assert.Contains(diagnostic.Contributions, item => item.Group == "Market" && item.Label == "bttsYes" && item.Value == 0.61);
        Assert.Contains(diagnostic.Contributions, item => item.Group == "Model" && item.Label == "btts" && item.Value == 0.63);
        Assert.Contains(diagnostic.Contributions, item => item.Group == "Statistical" && item.Label == "btts" && item.Value == 0.66);
    }

    [Fact]
    public void CalculateStats_WithMalformedFeatureJson_YieldsDiagnosticWithoutContributions()
    {
        var service = new ForecastEvaluationService();
        var forecast = CreateForecast(0.6, 0.6, occurred: false, "not-json");

        var stats = service.CalculateStats(Array.Empty<Prediction>(), [forecast]);

        var diagnostic = Assert.Single(stats.FeatureDiagnostics);
        Assert.False(diagnostic.StatisticalSignalApplied);
        Assert.Empty(diagnostic.Contributions);
    }

    [Fact]
    public void CalculateStats_PrioritizesForecastsWithStoredContributions_WhenRecentSettledRowsLackThem()
    {
        var service = new ForecastEvaluationService();
        const string featureJson = """
        {
            "sourceSignals": { "bttsYes": 0.61 },
            "modelOutputs": { "btts": 0.63 }
        }
        """;

        var forecasts = new List<ForecastObservation>
        {
            CreateForecast(0.63, 0.66, occurred: true, featureJson)
        };
        forecasts[0].MatchDateTime = new DateTime(2026, 3, 1, 17, 0, 0, DateTimeKind.Utc);
        forecasts[0].MatchLocalDate = new DateOnly(2026, 3, 1);
        forecasts[0].CreatedAt = new DateTime(2026, 3, 1, 15, 0, 0, DateTimeKind.Utc);
        forecasts[0].HomeTeam = "PopulatedHome";

        for (var i = 0; i < 45; i++)
        {
            var emptyForecast = CreateForecast(0.55, 0.55, occurred: i % 2 == 0, "{}");
            emptyForecast.MatchDateTime = new DateTime(2026, 3, 12, 17, 0, 0, DateTimeKind.Utc).AddMinutes(i);
            forecasts.Add(emptyForecast);
        }

        var stats = service.CalculateStats(Array.Empty<Prediction>(), forecasts);

        Assert.Equal(40, stats.FeatureDiagnostics.Count);
        Assert.Equal(1, stats.FeatureDiagnosticsTotalCount);
        Assert.Contains(stats.FeatureDiagnostics, d => d.HomeTeam == "PopulatedHome" && d.Contributions.Count == 2);
    }

    [Fact]
    public void CalculateStats_TracksFullFeatureDiagnosticsTotalCountBeyondCap_AndSelectsMarketRelevantChips()
    {
        var service = new ForecastEvaluationService();
        const string htJson = """
        {
            "market": "Over05HalfTime",
            "sourceSignals": { "homeWin": 0.41, "draw": 0.31, "awayWin": 0.28, "over25": 0.46, "bttsYes": null },
            "modelOutputs": { "over05Ht": 0.66, "over15": 0.74, "over25": 0.46 },
            "bookmakerSignal": { "over05Ht": 0.68 },
            "mlSignal": 0.69
        }
        """;

        var forecasts = Enumerable.Range(0, 55).Select(i =>
        {
            var f = CreateForecast(0.66, 0.72, occurred: i % 2 == 0, htJson);
            f.Market = PredictionMarket.Over05HalfTime;
            f.PredictedOutcome = "Over 0.5 HT";
            f.MatchDateTime = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc).AddMinutes(i);
            return f;
        }).ToList();

        var stats = service.CalculateStats(Array.Empty<Prediction>(), forecasts);

        Assert.Equal(40, stats.FeatureDiagnostics.Count);
        Assert.Equal(55, stats.FeatureDiagnosticsTotalCount);

        var first = stats.FeatureDiagnostics[0];
        Assert.Equal(PredictionMarket.Over05HalfTime, first.Market);
        Assert.Contains(first.Contributions, c => c.Group == "Bookmaker" && c.Label == "over05Ht" && c.Value == 0.68);
        Assert.Contains(first.Contributions, c => c.Group == "ML" && c.Label == "mlSignal" && c.Value == 0.69);

        var display = MatchPredictor.Web.Pages.AnalyticsModel.SelectDisplayContributions(first, 5);
        Assert.Equal(5, display.Count);
        Assert.Contains(display, c => c.Group == "Model" && c.Label == "over05Ht");
        Assert.Contains(display, c => c.Group == "Bookmaker" && c.Label == "over05Ht");
        Assert.Contains(display, c => c.Group == "ML" && c.Label == "mlSignal");
    }

    private static ForecastObservation CreateForecast(
        double rawProbability,
        double calibratedProbability,
        bool occurred,
        string featureContributionsJson)
    {
        return new ForecastObservation
        {
            Date = "12-03-2026",
            Time = "18:00",
            MatchLocalDate = new DateOnly(2026, 3, 12),
            MatchLocalTime = new TimeOnly(18, 0),
            MatchDateTime = new DateTime(2026, 3, 12, 17, 0, 0, DateTimeKind.Utc),
            FixtureKey = Guid.NewGuid().ToString("N"),
            League = "League",
            HomeTeam = Guid.NewGuid().ToString("N"),
            AwayTeam = Guid.NewGuid().ToString("N"),
            Market = PredictionMarket.BothTeamsScore,
            PredictedOutcome = "BTTS",
            RawProbability = rawProbability,
            CalibratedProbability = calibratedProbability,
            CalibratorUsed = "Bucket",
            ThresholdSource = "Configured",
            ThresholdUsed = 0.55,
            FeatureContributionsJson = featureContributionsJson,
            OutcomeOccurred = occurred,
            IsSettled = true,
            IsPublished = true,
            CreatedAt = new DateTime(2026, 3, 12, 15, 0, 0, DateTimeKind.Utc)
        };
    }
}
