using System.Text.Json;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class MarketPredictionModelServiceIntegrationTests
{
    private static readonly string ExpectedBaseFeatureSchemaJson = JsonSerializer.Serialize(new[]
    {
        nameof(MarketPredictionModelService.MarketModelInput.CalculatorProbability),
        nameof(MarketPredictionModelService.MarketModelInput.StatisticalProbability),
        nameof(MarketPredictionModelService.MarketModelInput.BookmakerProbability),
        nameof(MarketPredictionModelService.MarketModelInput.HomeRestDays),
        nameof(MarketPredictionModelService.MarketModelInput.AwayRestDays),
        nameof(MarketPredictionModelService.MarketModelInput.RestDayDifferential),
        nameof(MarketPredictionModelService.MarketModelInput.HomeFormPoints),
        nameof(MarketPredictionModelService.MarketModelInput.AwayFormPoints),
        nameof(MarketPredictionModelService.MarketModelInput.HomeGoalsForPerMatch),
        nameof(MarketPredictionModelService.MarketModelInput.AwayGoalsForPerMatch),
        nameof(MarketPredictionModelService.MarketModelInput.HomeGoalsAgainstPerMatch),
        nameof(MarketPredictionModelService.MarketModelInput.AwayGoalsAgainstPerMatch),
        nameof(MarketPredictionModelService.MarketModelInput.HeadToHeadHomeWins),
        nameof(MarketPredictionModelService.MarketModelInput.HeadToHeadDraws),
        nameof(MarketPredictionModelService.MarketModelInput.HeadToHeadAwayWins),
        nameof(MarketPredictionModelService.MarketModelInput.HasSnapshot),
        nameof(MarketPredictionModelService.MarketModelInput.HasStatistical),
        nameof(MarketPredictionModelService.MarketModelInput.HasBookmaker),
        nameof(MarketPredictionModelService.MarketModelInput.HasRestDays)
    });

    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        return new ApplicationDbContext(options);
    }

    [Fact]
    public async Task EvaluateAndSettleShadowPredictionsAsync_ScopesToActiveChallenger_AndUpdatesProgressBelow100()
    {
        await using var context = CreateContext();
        var challengerTrainedAt = new DateTime(2026, 11, 20, 3, 0, 0, DateTimeKind.Utc);

        context.MarketMlModelProfiles.Add(new MarketMlModelProfile
        {
            Market = PredictionMarket.BothTeamsScore,
            ModelBytes = [1, 2, 3],
            TrainingSampleCount = 160,
            HoldoutSampleCount = 50,
            BaselineBrierScore = 0.22,
            CandidateBrierScore = 0.20,
            Improvement = 0.02,
            IsPromoted = false,
            IsShadow = true,
            FeatureSchemaJson = ExpectedBaseFeatureSchemaJson,
            UpdatedAtUtc = challengerTrainedAt
        });

        // 120 older settled evaluations from a prior challenger generation must be ignored.
        for (var i = 0; i < 120; i++)
        {
            context.ModelShadowEvaluations.Add(new ModelShadowEvaluation
            {
                PredictionId = 1000 + i,
                FixtureKey = $"old-{i}",
                Market = PredictionMarket.BothTeamsScore,
                PredictedOutcome = "BTTS",
                ChampionCalibratedProbability = 0.55,
                ChallengerCalibratedProbability = 0.85,
                OutcomeOccurred = true,
                ChampionBrierLoss = 0.2025,
                ChallengerBrierLoss = 0.0225,
                IsSettled = true,
                CapturedAtUtc = challengerTrainedAt.AddDays(-2),
                SettledAtUtc = challengerTrainedAt.AddDays(-1)
            });
        }

        // 2 unsettled evaluations captured under the active challenger with settled Predictions.
        for (var i = 0; i < 2; i++)
        {
            var prediction = new Prediction
            {
                Id = 5000 + i,
                Date = "21-11-2026",
                Time = "18:00",
                MatchLocalDate = new DateOnly(2026, 11, 21),
                MatchLocalTime = new TimeOnly(18, 0),
                MatchDateTime = new DateTime(2026, 11, 21, 17, 0, 0, DateTimeKind.Utc),
                FixtureKey = $"cur-{i}",
                League = "League",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                PredictionCategory = "BTTS",
                PredictedOutcome = "BTTS",
                ActualOutcome = "BTTS",
                IsLive = false,
                WasPublished = true
            };
            context.Predictions.Add(prediction);
            context.ModelShadowEvaluations.Add(new ModelShadowEvaluation
            {
                PredictionId = prediction.Id,
                FixtureKey = prediction.FixtureKey,
                Market = PredictionMarket.BothTeamsScore,
                PredictedOutcome = "BTTS",
                ChampionCalibratedProbability = 0.55,
                ChallengerCalibratedProbability = 0.70,
                IsSettled = false,
                CapturedAtUtc = challengerTrainedAt.AddHours(2 + i)
            });
        }

        await context.SaveChangesAsync();

        var service = new MarketPredictionModelService(context, NullLogger<MarketPredictionModelService>.Instance);
        await service.EvaluateAndSettleShadowPredictionsAsync();

        var shadow = await context.MarketMlModelProfiles.SingleAsync(p => p.Market == PredictionMarket.BothTeamsScore);

        Assert.True(shadow.IsShadow);
        Assert.False(shadow.IsPromoted);
        Assert.Equal(2, shadow.ShadowSampleCount);
        Assert.Equal(0.09, shadow.ShadowBrierScore.GetValueOrDefault(), 6);
        Assert.Equal(1.0, shadow.PromotionPValue.GetValueOrDefault(), 6);
    }

    [Fact]
    public async Task RebuildProfilesAsync_PreservesExistingChampion_WhenFeatureSchemaMatches()
    {
        await using var context = CreateContext();
        var promotedAt = new DateTime(2026, 11, 15, 4, 0, 0, DateTimeKind.Utc);

        context.MarketMlModelProfiles.Add(new MarketMlModelProfile
        {
            Market = PredictionMarket.BothTeamsScore,
            ModelBytes = [9, 8, 7],
            TrainingSampleCount = 200,
            HoldoutSampleCount = 60,
            BaselineBrierScore = 0.23,
            CandidateBrierScore = 0.21,
            Improvement = 0.02,
            IsPromoted = true,
            IsShadow = false,
            ShadowSampleCount = 140,
            ShadowBrierScore = 0.19,
            PromotionPValue = 0.008,
            FeatureSchemaJson = ExpectedBaseFeatureSchemaJson,
            UpdatedAtUtc = promotedAt
        });

        var now = DateTime.UtcNow;
        for (var i = 0; i < 220; i++)
        {
            var kickoff = now.AddDays(-170).AddHours(i * 12);
            var occurred = i % 2 == 0;
            context.ForecastObservations.Add(new ForecastObservation
            {
                Date = kickoff.ToString("dd-MM-yyyy"),
                Time = "18:00",
                MatchLocalDate = DateOnly.FromDateTime(kickoff),
                MatchLocalTime = new TimeOnly(18, 0),
                MatchDateTime = kickoff,
                FixtureKey = $"btts-{i}",
                League = "League",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                Market = PredictionMarket.BothTeamsScore,
                PredictedOutcome = "BTTS",
                // Deliberately miscalibrated raw calculator signal so LightGBM would beat baseline if retrained.
                RawProbability = occurred ? 0.25 : 0.75,
                CalibratedProbability = 0.50,
                OutcomeOccurred = occurred,
                IsSettled = true,
                CreatedAt = kickoff.AddHours(-2),
                SettledAt = kickoff.AddHours(3),
                FeatureContributionsJson = JsonSerializer.Serialize(new
                {
                    market = "BothTeamsScore",
                    calculatorSignal = new { btts = occurred ? 0.25 : 0.75 }
                })
            });
        }

        await context.SaveChangesAsync();

        var service = new MarketPredictionModelService(context, NullLogger<MarketPredictionModelService>.Instance);
        await service.RebuildProfilesAsync();

        var champion = await context.MarketMlModelProfiles.SingleAsync(p => p.Market == PredictionMarket.BothTeamsScore && p.IsPromoted);
        Assert.Equal(new byte[] { 9, 8, 7 }, champion.ModelBytes);
        Assert.Equal(140, champion.ShadowSampleCount);
        Assert.Equal(0.008, champion.PromotionPValue);
        Assert.Equal(promotedAt, champion.UpdatedAtUtc);
    }
}
