using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class CalibrationServiceTests
{
    [Fact]
    public async Task RebuildProfilesAsync_CreatesBetaProfile_WhenSettledHistoryIsSufficient()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var now = DateTime.UtcNow;

        for (var index = 0; index < 60; index++)
        {
            var occurred = index % 4 != 0;
            var rawProbability = occurred ? 0.74 : 0.38;
            var calibratedProbability = occurred ? 0.70 : 0.41;

            context.ForecastObservations.Add(new ForecastObservation
            {
                Date = now.AddDays(-index).ToString("dd-MM-yyyy"),
                Time = "18:00",
                League = "League",
                HomeTeam = $"Home{index}",
                AwayTeam = $"Away{index}",
                Market = PredictionMarket.Over25Goals,
                PredictedOutcome = "Over2.5Goals",
                RawProbability = rawProbability,
                CalibratedProbability = calibratedProbability,
                OutcomeOccurred = occurred,
                IsSettled = true,
                CreatedAt = now.AddDays(-index).Date.AddHours(12),
                SettledAt = now.AddDays(-index).Date.AddHours(20)
            });
        }

        await context.SaveChangesAsync();

        var service = new CalibrationService(context);

        await service.RebuildProfilesAsync();

        var bucketProfiles = await context.MarketCalibrationProfiles
            .Where(profile => profile.Market == PredictionMarket.Over25Goals)
            .ToListAsync();
        var betaProfile = await context.BetaCalibrationProfiles
            .SingleAsync(profile => profile.Market == PredictionMarket.Over25Goals);

        Assert.NotEmpty(bucketProfiles);
        Assert.True(betaProfile.TrainingSampleCount >= 20);
        Assert.True(betaProfile.ValidationSampleCount >= 15);
        Assert.True(betaProfile.Alpha > 0);
        Assert.True(betaProfile.Beta > 0);
    }

    [Fact]
    public async Task Calibrate_UsesPromotedBetaProfile_WhenOneExistsForTheMarket()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);

        context.MarketCalibrationProfiles.Add(new MarketCalibrationProfile
        {
            Market = PredictionMarket.BothTeamsScore,
            BucketStart = 0.60,
            BucketEnd = 0.65,
            ObservationCount = 40,
            SuccessCount = 24,
            CalibratedProbability = 0.62,
            LastUpdated = DateTime.UtcNow
        });

        context.BetaCalibrationProfiles.Add(new BetaCalibrationProfile
        {
            Market = PredictionMarket.BothTeamsScore,
            Alpha = 1.8,
            Beta = 0.9,
            Gamma = 0.1,
            TrainingSampleCount = 50,
            ValidationSampleCount = 20,
            BaselineBrierScore = 0.210,
            ValidationBrierScore = 0.195,
            Improvement = 0.015,
            IsRecommended = true,
            LastUpdated = DateTime.UtcNow
        });

        await context.SaveChangesAsync();

        var service = new CalibrationService(context);
        var rawProbability = 0.62;

        var calibrated = service.Calibrate(PredictionMarket.BothTeamsScore, rawProbability);
        var expected = 1.0 / (1.0 + Math.Exp(-((1.8 * Math.Log(rawProbability)) - (0.9 * Math.Log(1.0 - rawProbability)) + 0.1)));

        Assert.Equal(expected, calibrated, 6);
    }

    [Fact]
    public async Task RebuildProfilesAsync_RecordsPromotionHistory_WhenBetaDemotesToBucket()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        context.BetaCalibrationProfiles.Add(new BetaCalibrationProfile
        {
            Market = PredictionMarket.BothTeamsScore,
            Alpha = 1.4,
            Beta = 0.8,
            Gamma = 0.2,
            TrainingSampleCount = 50,
            ValidationSampleCount = 20,
            BaselineBrierScore = 0.220,
            ValidationBrierScore = 0.201,
            Improvement = 0.019,
            IsRecommended = true,
            LastUpdated = DateTime.UtcNow
        });

        await context.SaveChangesAsync();

        var service = new CalibrationService(context);

        await service.RebuildProfilesAsync();

        var history = await context.PromotionHistories.SingleAsync();

        Assert.Equal(PredictionMarket.BothTeamsScore, history.Market);
        Assert.Equal("Calibrator", history.ChangeType);
        Assert.Equal("Beta", history.PreviousValue);
        Assert.Equal("Bucket", history.NewValue);
    }

    [Fact]
    public async Task RebuildProfilesAsync_IncludesDrawMarket_WhenRebuildingActiveCalibrationProfiles()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var now = DateTime.UtcNow;

        context.BetaCalibrationProfiles.Add(new BetaCalibrationProfile
        {
            Market = PredictionMarket.Draw,
            Alpha = 1.5,
            Beta = 0.9,
            Gamma = 0.1,
            TrainingSampleCount = 50,
            ValidationSampleCount = 20,
            BaselineBrierScore = 0.230,
            ValidationBrierScore = 0.210,
            Improvement = 0.020,
            IsRecommended = true,
            LastUpdated = now
        });

        for (var index = 0; index < 60; index++)
        {
            var occurred = index % 3 == 0;
            context.ForecastObservations.Add(new ForecastObservation
            {
                Date = now.AddDays(-index).ToString("dd-MM-yyyy"),
                Time = "18:00",
                League = "League",
                HomeTeam = $"DrawHome{index}",
                AwayTeam = $"DrawAway{index}",
                Market = PredictionMarket.Draw,
                PredictedOutcome = "Draw",
                RawProbability = occurred ? 0.36 : 0.28,
                CalibratedProbability = occurred ? 0.34 : 0.26,
                OutcomeOccurred = occurred,
                IsSettled = true,
                CreatedAt = now.AddDays(-index).Date.AddHours(12),
                SettledAt = now.AddDays(-index).Date.AddHours(20)
            });
        }

        await context.SaveChangesAsync();

        var service = new CalibrationService(context);

        await service.RebuildProfilesAsync();

        var drawBucketProfiles = await context.MarketCalibrationProfiles
            .Where(profile => profile.Market == PredictionMarket.Draw)
            .ToListAsync();
        var drawBetaProfiles = await context.BetaCalibrationProfiles
            .Where(profile => profile.Market == PredictionMarket.Draw)
            .ToListAsync();
        var drawHistory = await context.PromotionHistories
            .Where(history => history.Market == PredictionMarket.Draw)
            .ToListAsync();

        Assert.NotEmpty(drawBucketProfiles);
        Assert.Single(drawBetaProfiles);
        Assert.NotEmpty(drawHistory);
        Assert.All(drawHistory, h => Assert.Equal(PredictionMarket.Draw, h.Market));
        Assert.NotEqual(0.34, service.Calibrate(PredictionMarket.Draw, 0.34));
    }

    [Fact]
    public async Task RebuildProfilesAsync_UsesPointInTimeForecastRevisionPerFixture()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var kickoff = DateTime.UtcNow.Date.AddHours(18);

        for (var index = 0; index < 40; index++)
        {
            var fixtureKickoff = kickoff.AddDays(-index);
            context.ForecastObservations.Add(new ForecastObservation
            {
                Date = fixtureKickoff.ToString("dd-MM-yyyy"),
                Time = "18:00",
                MatchLocalDate = DateOnly.FromDateTime(fixtureKickoff),
                MatchLocalTime = new TimeOnly(18, 0),
                MatchDateTime = fixtureKickoff,
                FixtureKey = $"league|fixture-{index}",
                League = "League",
                HomeTeam = $"Home{index}",
                AwayTeam = $"Away{index}",
                Market = PredictionMarket.Over25Goals,
                PredictedOutcome = "Over2.5Goals",
                RawProbability = 0.62,
                CalibratedProbability = 0.60,
                OutcomeOccurred = true,
                IsSettled = true,
                RevisionNumber = 1,
                CreatedAt = fixtureKickoff.AddHours(-2),
                SettledAt = fixtureKickoff.AddHours(2)
            });
        }

        context.ForecastObservations.Add(new ForecastObservation
        {
            Date = kickoff.ToString("dd-MM-yyyy"),
            Time = "18:00",
            MatchLocalDate = DateOnly.FromDateTime(kickoff),
            MatchLocalTime = new TimeOnly(18, 0),
            MatchDateTime = kickoff,
            FixtureKey = "league|fixture-0",
            League = "League",
            HomeTeam = "Home0",
            AwayTeam = "Away0",
            Market = PredictionMarket.Over25Goals,
            PredictedOutcome = "Over2.5Goals",
            RawProbability = 0.18,
            CalibratedProbability = 0.22,
            OutcomeOccurred = false,
            IsSettled = true,
            RevisionNumber = 2,
            CreatedAt = kickoff.AddHours(1),
            SettledAt = kickoff.AddHours(2)
        });

        await context.SaveChangesAsync();

        var service = new CalibrationService(context);

        await service.RebuildProfilesAsync();

        var observationCount = await context.MarketCalibrationProfiles
            .Where(profile => profile.Market == PredictionMarket.Over25Goals)
            .SumAsync(profile => profile.ObservationCount);

        Assert.Equal(40, observationCount);
    }

    [Fact]
    public async Task RebuildProfilesAsync_WeightsRecentObservationsMoreHeavilyInBuckets()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var now = DateTime.UtcNow;

        for (var index = 0; index < 50; index++)
        {
            context.ForecastObservations.Add(CreateForecast(
                now.AddDays(-80 + index),
                rawProbability: 0.62,
                outcomeOccurred: true,
                index));
        }

        for (var index = 0; index < 5; index++)
        {
            context.ForecastObservations.Add(CreateForecast(
                now.AddHours(-index),
                rawProbability: 0.62,
                outcomeOccurred: false,
                index + 100));
        }

        await context.SaveChangesAsync();

        var service = new CalibrationService(context);

        await service.RebuildProfilesAsync();

        var bucketProfiles = await context.MarketCalibrationProfiles
            .Where(profile => profile.Market == PredictionMarket.Over25Goals)
            .ToListAsync();

        Assert.NotEmpty(bucketProfiles);
        var bucketProfile = Assert.Single(bucketProfiles);

        Assert.True(bucketProfile.ObservationWeight > 0);
        var weightedHitRate = bucketProfile.SuccessWeight / bucketProfile.ObservationWeight;
        Assert.True(weightedHitRate < 0.85);
        Assert.True(weightedHitRate > 0.55);
    }

    [Fact]
    public async Task RebuildProfilesAsync_BenchmarksIsotonicAgainstBucketCalibration_WhenBetaIsNotRecommended()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var now = DateTime.UtcNow;

        // Constant raw probability (0.35) where true outcome rate is ~0.70.
        // Beta calibration stays non-recommended (no probability spread), while Bucket
        // calibration adapts the 0.35 bucket toward ~0.70 — so Isotonic should NOT claim
        // huge improvement over an uncalibrated 0.35 baseline.
        for (var index = 0; index < 80; index++)
        {
            context.ForecastObservations.Add(CreateForecast(
                now.AddDays(-80 + index),
                rawProbability: 0.35,
                outcomeOccurred: index % 10 < 7,
                index));
        }

        await context.SaveChangesAsync();

        var service = new CalibrationService(context);
        await service.RebuildProfilesAsync();

        var betaProfile = await context.BetaCalibrationProfiles
            .SingleAsync(profile => profile.Market == PredictionMarket.Over25Goals);
        var isotonicProfile = await context.IsotonicCalibrationProfiles
            .SingleAsync(profile => profile.Market == PredictionMarket.Over25Goals);

        Assert.False(betaProfile.IsRecommended);
        Assert.False(isotonicProfile.IsRecommended);
        // Baseline Brier against Bucket calibration (~0.21) must not reflect raw 0.35 Brier (~0.33).
        Assert.True(isotonicProfile.BaselineBrierScore < 0.24);
    }

    [Fact]
    public async Task CalibrateWithDecision_ReturnsDerivedLabel_AndSkipsIndependentProfiles_ForDoubleChance()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var now = DateTime.UtcNow;

        for (var index = 0; index < 50; index++)
        {
            var forecast = CreateForecast(
                now.AddDays(-50 + index),
                rawProbability: 0.76,
                outcomeOccurred: index % 5 != 0,
                index);
            forecast.Market = PredictionMarket.DoubleChance;
            forecast.PredictedOutcome = "1X";
            context.ForecastObservations.Add(forecast);
        }

        await context.SaveChangesAsync();

        var service = new CalibrationService(context);
        await service.RebuildProfilesAsync();

        Assert.False(await context.BetaCalibrationProfiles.AnyAsync(p => p.Market == PredictionMarket.DoubleChance));
        Assert.False(await context.IsotonicCalibrationProfiles.AnyAsync(p => p.Market == PredictionMarket.DoubleChance));

        var decision = service.CalibrateWithDecision(PredictionMarket.DoubleChance, 0.78);
        Assert.Equal("1X2-Derived", decision.CalibratorUsed);
        Assert.Equal(0.78, decision.Probability, 6);
    }

    private static ForecastObservation CreateForecast(
        DateTime settledAt,
        double rawProbability,
        bool outcomeOccurred,
        int index)
    {
        return new ForecastObservation
        {
            Date = settledAt.ToString("dd-MM-yyyy"),
            Time = "18:00",
            MatchLocalDate = DateOnly.FromDateTime(settledAt),
            MatchLocalTime = new TimeOnly(18, 0),
            MatchDateTime = settledAt,
            FixtureKey = $"league|fixture-{index}",
            League = "League",
            HomeTeam = $"Home{index}",
            AwayTeam = $"Away{index}",
            Market = PredictionMarket.Over25Goals,
            PredictedOutcome = "Over2.5Goals",
            RawProbability = rawProbability,
            CorrectedProbability = rawProbability,
            CalibratedProbability = rawProbability,
            OutcomeOccurred = outcomeOccurred,
            IsSettled = true,
            CreatedAt = settledAt.AddHours(-1),
            SettledAt = settledAt
        };
    }
}
