using System.Text.Json;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.ML;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class MarketPredictionModelServiceIntegrationTests
{
    private static readonly string ExpectedBaseFeatureSchemaJson =
        JsonSerializer.Serialize(MarketPredictionModelService.BaseFeatureColumns);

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
        context.MarketMlModelProfiles.Add(new MarketMlModelProfile
        {
            Market = PredictionMarket.BothTeamsScore,
            ModelBytes = [4, 5, 6],
            TrainingSampleCount = 200,
            HoldoutSampleCount = 60,
            BaselineBrierScore = 0.23,
            CandidateBrierScore = 0.22,
            Improvement = 0.01,
            IsPromoted = false,
            IsShadow = true,
            ShadowSampleCount = 25,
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

    [Fact]
    public async Task BuildMarketTrainingRowsAsync_JoinsMatchDataCurvesAndConcatenates35MlNetFeaturesCleanly()
    {
        await using var context = CreateContext();
        var now = DateTime.UtcNow;

        for (var i = 0; i < 10; i++)
        {
            var kickoff = now.AddDays(-10).AddHours(i * 4);
            var fixtureKey = $"o25-rich-{i}";
            var occurred = i % 2 == 0;

            // Add duplicate MatchData rows to verify latest-Id deduplication
            context.MatchDatas.Add(new MatchData
            {
                FixtureKey = fixtureKey,
                MatchLocalDate = DateOnly.FromDateTime(kickoff),
                League = "England - Premier League",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                OverOnePointFive = 0.50,
                OverThreeGoals = 0.10,
                AhZeroHome = 0.40
            });
            context.MatchDatas.Add(new MatchData
            {
                FixtureKey = fixtureKey,
                MatchLocalDate = DateOnly.FromDateTime(kickoff),
                League = "England - Premier League",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                HomeWin = occurred ? 0.55 : 0.38,
                Draw = 0.25,
                AwayWin = occurred ? 0.20 : 0.37,
                OverTwoGoals = occurred ? 0.62 : 0.44,
                UnderTwoGoals = occurred ? 0.38 : 0.56,
                BttsYes = occurred ? 0.60 : 0.45,
                BttsNo = occurred ? 0.40 : 0.55,
                OverOnePointFive = occurred ? 0.84 : 0.70,
                OverThreeGoals = occurred ? 0.36 : 0.21,
                AhZeroHome = occurred ? 0.70 : 0.51,
                AhMinusHalfHome = occurred ? 0.55 : 0.38,
                AhMinusOneHome = occurred ? 0.35 : 0.18
            });

            context.FixtureFeatureSnapshots.Add(new FixtureFeatureSnapshot
            {
                FixtureKey = fixtureKey,
                CapturedAtUtc = kickoff.AddHours(-2),
                HomeRestDays = 5,
                AwayRestDays = 4,
                HomeFormPointsPerMatch = occurred ? 2.1 : 1.3,
                AwayFormPointsPerMatch = 1.4,
                HomeFormGoalsForPerMatch = occurred ? 2.2 : 1.1,
                HomeFormGoalsAgainstPerMatch = 1.0,
                AwayFormGoalsForPerMatch = occurred ? 1.5 : 0.9,
                AwayFormGoalsAgainstPerMatch = 1.3
            });

            context.ForecastObservations.Add(new ForecastObservation
            {
                Date = kickoff.ToString("dd-MM-yyyy"),
                Time = "18:00",
                MatchLocalDate = DateOnly.FromDateTime(kickoff),
                MatchLocalTime = new TimeOnly(18, 0),
                MatchDateTime = kickoff,
                FixtureKey = fixtureKey,
                League = "England - Premier League",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                Market = PredictionMarket.Over25Goals,
                PredictedOutcome = "Over 2.5",
                RawProbability = occurred ? 0.62 : 0.44,
                CalibratedProbability = occurred ? 0.62 : 0.44,
                OutcomeOccurred = occurred,
                IsSettled = true,
                CreatedAt = kickoff.AddHours(-2),
                SettledAt = kickoff.AddHours(3),
                FeatureContributionsJson = JsonSerializer.Serialize(new
                {
                    market = "Over25Goals",
                    calculatorSignal = new { over25 = occurred ? 0.62 : 0.44 },
                    bookmakerSignal = new { over25 = occurred ? 0.60 : 0.46 },
                    statisticalSignal = new { over25 = occurred ? 0.58 : 0.45 }
                })
            });
        }

        await context.SaveChangesAsync();

        var service = new MarketPredictionModelService(context, NullLogger<MarketPredictionModelService>.Instance);
        var cutoff = now.AddDays(-180);
        var snapshots = MarketPredictionModelService.IndexFeatureSnapshots(await context.FixtureFeatureSnapshots.ToListAsync());
        var matchContexts = await service.LoadMatchMarketContextLookupAsync(cutoff, CancellationToken.None);
        var rows = await service.BuildMarketTrainingRowsAsync(
            PredictionMarket.Over25Goals,
            cutoff,
            snapshots,
            matchContexts,
            CancellationToken.None);

        Assert.Equal(10, rows.Count);
        Assert.Equal(43, MarketPredictionModelService.BaseFeatureColumns.Length);

        var first = rows[0];
        Assert.Equal(0.84f, first.Over15CurveProb, 4);
        Assert.Equal(0.36f, first.Over35CurveProb, 4);
        Assert.Equal(0.70f, first.AhHomeWinLineProb, 4);
        Assert.Equal(0.35f, first.AhHomeBlowoutProb, 4);
        Assert.Equal(2f, first.LeagueEfficiencyTierCode);

        // Verify ML.NET transforms all 43 base columns (including 6 HT form features + 2 derived HT signals) cleanly
        var mlContext = new Microsoft.ML.MLContext(seed: 42);
        var dataView = mlContext.Data.LoadFromEnumerable(rows);
        var pipeline = mlContext.Transforms.Concatenate("Features", MarketPredictionModelService.BaseFeatureColumns);
        var transformed = pipeline.Fit(dataView).Transform(dataView);
        var featuresColumn = transformed.Schema["Features"];
        var vectorType = Assert.IsType<Microsoft.ML.Data.VectorDataViewType>(featuresColumn.Type);
        Assert.Equal(43, vectorType.Size);
    }

    [Fact]
    public async Task LoadFeatureSnapshotLookupAsync_ProjectsAllSixHalfTimeFormFeaturesIntoTrainingRows()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var now = DateTime.UtcNow;

        context.FixtureFeatureSnapshots.Add(new FixtureFeatureSnapshot
        {
            FixtureKey = "2026-12-15|premier-league|liverpool|brighton",
            CapturedAtUtc = now.AddHours(-2),
            HomeHtGoalsForPerMatch = 0.90,
            AwayHtGoalsForPerMatch = 0.50,
            HomeHtGoalsAgainstPerMatch = 0.30,
            AwayHtGoalsAgainstPerMatch = 0.70,
            HomeOver05HtRate = 0.80,
            AwayOver05HtRate = 0.60
        });

        context.ForecastObservations.Add(new ForecastObservation
        {
            FixtureKey = "2026-12-15|premier-league|liverpool|brighton",
            League = "England - Premier League",
            HomeTeam = "Liverpool",
            AwayTeam = "Brighton",
            Market = PredictionMarket.Over05HalfTime,
            PredictedOutcome = "Over 0.5 HT",
            RawProbability = 0.76,
            CorrectedProbability = 0.76,
            CalibratedProbability = 0.76,
            IsSettled = true,
            OutcomeOccurred = true,
            IsCurrentRevision = true,
            CreatedAt = now.AddHours(-1),
            MatchDateTime = now.AddHours(1),
            SettledAt = now.AddHours(3),
            FeatureContributionsJson = JsonSerializer.Serialize(new
            {
                market = "Over05HalfTime",
                calculatorSignal = new { over05Ht = 0.75 },
                bookmakerSignal = new { over05Ht = 0.77 },
                statisticalSignal = new { over05Ht = 0.74 }
            })
        });

        await context.SaveChangesAsync();

        var service = new MarketPredictionModelService(context, NullLogger<MarketPredictionModelService>.Instance);
        var cutoff = now.AddDays(-7);
        var snapshots = await service.LoadFeatureSnapshotLookupAsync(cutoff, CancellationToken.None);
        var rows = await service.BuildMarketTrainingRowsAsync(
            PredictionMarket.Over05HalfTime,
            cutoff,
            snapshots,
            matchContextsByFixture: null,
            CancellationToken.None);

        var row = Assert.Single(rows);
        Assert.Equal(0.90f, row.HomeHtGoalsForPerMatch, 4);
        Assert.Equal(0.50f, row.AwayHtGoalsForPerMatch, 4);
        Assert.Equal(0.30f, row.HomeHtGoalsAgainstPerMatch, 4);
        Assert.Equal(0.70f, row.AwayHtGoalsAgainstPerMatch, 4);
        Assert.Equal(0.80f, row.HomeOver05HtRate, 4);
        Assert.Equal(0.60f, row.AwayOver05HtRate, 4);
        // 0.5*(0.90+0.70) + 0.5*(0.50+0.30) = 0.80 + 0.40 = 1.20
        Assert.Equal(1.20f, row.ExpectedFirstHalfGoalsProxy, 4);
        Assert.Equal(1f, row.HasHalfTimeForm);
    }

    [Fact]
    public async Task RebuildProfilesAsync_RetiresStaleSchemaShadow_AndTriggersChallengerRetrainForMissingMarkets()
    {
        await using var context = CreateContext();
        var now = DateTime.UtcNow;

        // Seed a valid champion + stale-schema shadow challenger for BTTS.
        context.MarketMlModelProfiles.AddRange(
            new MarketMlModelProfile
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
                FeatureSchemaJson = ExpectedBaseFeatureSchemaJson,
                UpdatedAtUtc = now.AddDays(-1)
            },
            new MarketMlModelProfile
            {
                Market = PredictionMarket.BothTeamsScore,
                ModelBytes = [1, 2, 3],
                TrainingSampleCount = 160,
                HoldoutSampleCount = 50,
                BaselineBrierScore = 0.24,
                CandidateBrierScore = 0.24,
                Improvement = 0.0,
                IsPromoted = false,
                IsShadow = true,
                FeatureSchemaJson = "[\"OldSchemaColumn\"]",
                UpdatedAtUtc = now.AddDays(-3)
            });

        await context.SaveChangesAsync();

        IReadOnlyCollection<PredictionMarket>? retrainedMarkets = null;
        var service = new MarketPredictionModelService(
            context,
            NullLogger<MarketPredictionModelService>.Instance,
            xgFeatureReadiness: null,
            challengerRetrainOverride: (markets, _) =>
            {
                retrainedMarkets = markets;
                return Task.CompletedTask;
            });

        await service.RebuildProfilesAsync();

        // Stale-schema shadow must be retired and challenger retraining must be triggered including BTTS & Over05HalfTime.
        Assert.DoesNotContain(await context.MarketMlModelProfiles.ToListAsync(), p => p.IsShadow && p.FeatureSchemaJson == "[\"OldSchemaColumn\"]");
        Assert.NotNull(retrainedMarkets);
        Assert.Contains(PredictionMarket.BothTeamsScore, retrainedMarkets!);
        Assert.Contains(PredictionMarket.Over05HalfTime, retrainedMarkets!);
    }
}
