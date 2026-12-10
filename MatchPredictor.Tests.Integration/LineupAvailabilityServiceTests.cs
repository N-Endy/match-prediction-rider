using System.Text.Json;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class LineupAvailabilityServiceTests
{
    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new ApplicationDbContext(options);
    }

    [Fact]
    public async Task ProcessUpcomingConfirmedLineupsAsync_ThrottlesToZero_WhenLineupEffectivenessSeverelyDegraded()
    {
        await using var db = CreateContext();
        var kickoff = DateTime.UtcNow.AddMinutes(40);
        const string fixtureKey = "epl|arsenal|chelsea|19:00";

        db.BiasSliceReports.Add(new BiasSliceReport
        {
            WindowDays = 30,
            SliceDimension = ErrorAttributionService.SliceDimensionLineupEffectiveness,
            SliceKey = "LineupAdjusted",
            SampleCount = 25,
            ExpectedProbability = 0.190,
            BrierScore = 0.205,
            CalibrationBias = -0.015,
            UpdatedAtUtc = DateTime.UtcNow
        });

        db.MatchLineupSnapshots.Add(new MatchLineupSnapshot
        {
            FixtureKey = fixtureKey,
            IsConfirmed = true,
            HomeAttackAdjustment = -0.20,
            HomeDefenseAdjustment = 0.12,
            AwayAttackAdjustment = 0.0,
            AwayDefenseAdjustment = 0.0,
            CapturedAtUtc = DateTime.UtcNow
        });

        db.ForecastObservations.Add(new ForecastObservation
        {
            FixtureKey = fixtureKey,
            Market = PredictionMarket.HomeWin,
            PredictedOutcome = "Home Win",
            RawProbability = 0.62,
            CorrectedProbability = 0.62,
            CalibratedProbability = 0.62,
            IsCurrentRevision = true,
            IsPublished = true,
            MatchDateTime = kickoff,
            FeatureContributionsJson = "{}"
        });

        db.Predictions.Add(new Prediction
        {
            FixtureKey = fixtureKey,
            HomeTeam = "Arsenal",
            AwayTeam = "Chelsea",
            League = "Premier League",
            Date = kickoff.ToString("dd-MM-yyyy"),
            Time = "19:00",
            PredictionCategory = "StraightWin",
            PredictedOutcome = "Home Win",
            ConfidenceScore = 0.62m,
            RawConfidenceScore = 0.62m,
            IsCurrentRevision = true,
            WasPublished = true
        });

        await db.SaveChangesAsync();

        var service = new LineupAvailabilityService(db, NullLogger<LineupAvailabilityService>.Instance);
        await service.ProcessUpcomingConfirmedLineupsAsync(75);

        var obs = await db.ForecastObservations.SingleAsync();
        var pred = await db.Predictions.SingleAsync();

        Assert.Equal(0.62, obs.CalibratedProbability, 6);
        Assert.Equal(0.62m, pred.ConfidenceScore);

        using var doc = JsonDocument.Parse(obs.FeatureContributionsJson);
        Assert.True(doc.RootElement.GetProperty("lineupThrottled").GetBoolean());
        Assert.Equal(0.0, doc.RootElement.GetProperty("lineupThrottleMultiplier").GetDouble(), 6);
        Assert.False(doc.RootElement.GetProperty("lineupAdjusted").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("proposedLineupShift").GetDouble() < 0.0);
    }

    [Fact]
    public async Task ProcessUpcomingConfirmedLineupsAsync_DampensShiftByHalf_WhenMildDegradationDetected()
    {
        await using var db = CreateContext();
        var kickoff = DateTime.UtcNow.AddMinutes(40);
        const string fixtureKey = "epl|liverpool|everton|19:00";

        db.BiasSliceReports.Add(new BiasSliceReport
        {
            WindowDays = 30,
            SliceDimension = ErrorAttributionService.SliceDimensionLineupEffectiveness,
            SliceKey = "LineupAdjusted",
            SampleCount = 24,
            ExpectedProbability = 0.200,
            BrierScore = 0.204,
            CalibrationBias = -0.004,
            UpdatedAtUtc = DateTime.UtcNow
        });

        db.MatchLineupSnapshots.Add(new MatchLineupSnapshot
        {
            FixtureKey = fixtureKey,
            IsConfirmed = true,
            HomeAttackAdjustment = -0.20,
            HomeDefenseAdjustment = 0.0,
            AwayAttackAdjustment = 0.0,
            AwayDefenseAdjustment = 0.0,
            CapturedAtUtc = DateTime.UtcNow
        });

        db.ForecastObservations.Add(new ForecastObservation
        {
            FixtureKey = fixtureKey,
            Market = PredictionMarket.Over25Goals,
            PredictedOutcome = "Over 2.5",
            RawProbability = 0.65,
            CorrectedProbability = 0.65,
            CalibratedProbability = 0.65,
            IsCurrentRevision = true,
            IsPublished = true,
            MatchDateTime = kickoff,
            FeatureContributionsJson = "{}"
        });

        await db.SaveChangesAsync();

        var service = new LineupAvailabilityService(db, NullLogger<LineupAvailabilityService>.Instance);
        await service.ProcessUpcomingConfirmedLineupsAsync(75);

        var obs = await db.ForecastObservations.SingleAsync();
        // Raw shift = -0.20 * 0.10 = -0.020; dampened at 0.5x = -0.010 -> 0.64
        Assert.Equal(0.64, obs.CalibratedProbability, 4);

        using var doc = JsonDocument.Parse(obs.FeatureContributionsJson);
        Assert.Equal(0.5, doc.RootElement.GetProperty("lineupThrottleMultiplier").GetDouble(), 6);
        Assert.False(doc.RootElement.GetProperty("lineupThrottled").GetBoolean());
    }

    [Fact]
    public async Task ProcessUpcomingConfirmedLineupsAsync_SynchronizesDoubleChanceWithNormalized1X2Simplex()
    {
        await using var db = CreateContext();
        var kickoff = DateTime.UtcNow.AddMinutes(35);
        const string fixtureKey = "epl|city|spurs|20:00";

        db.MatchLineupSnapshots.Add(new MatchLineupSnapshot
        {
            FixtureKey = fixtureKey,
            IsConfirmed = true,
            HomeAttackAdjustment = -0.24,
            HomeDefenseAdjustment = 0.12,
            AwayAttackAdjustment = 0.0,
            AwayDefenseAdjustment = 0.0,
            CapturedAtUtc = DateTime.UtcNow
        });

        db.ForecastObservations.AddRange(
            new ForecastObservation
            {
                FixtureKey = fixtureKey,
                Market = PredictionMarket.HomeWin,
                PredictedOutcome = "Home Win",
                RawProbability = 0.55,
                CorrectedProbability = 0.55,
                CalibratedProbability = 0.55,
                IsCurrentRevision = true,
                IsPublished = true,
                MatchDateTime = kickoff,
                FeatureContributionsJson = "{}"
            },
            new ForecastObservation
            {
                FixtureKey = fixtureKey,
                Market = PredictionMarket.Draw,
                PredictedOutcome = "Draw",
                RawProbability = 0.25,
                CorrectedProbability = 0.25,
                CalibratedProbability = 0.25,
                IsCurrentRevision = true,
                IsPublished = true,
                MatchDateTime = kickoff,
                FeatureContributionsJson = "{}"
            },
            new ForecastObservation
            {
                FixtureKey = fixtureKey,
                Market = PredictionMarket.AwayWin,
                PredictedOutcome = "Away Win",
                RawProbability = 0.20,
                CorrectedProbability = 0.20,
                CalibratedProbability = 0.20,
                IsCurrentRevision = true,
                IsPublished = true,
                MatchDateTime = kickoff,
                FeatureContributionsJson = "{}"
            },
            new ForecastObservation
            {
                FixtureKey = fixtureKey,
                Market = PredictionMarket.DoubleChance,
                PredictedOutcome = "1X",
                RawProbability = 0.80,
                CorrectedProbability = 0.80,
                CalibratedProbability = 0.80,
                IsCurrentRevision = true,
                IsPublished = true,
                MatchDateTime = kickoff,
                FeatureContributionsJson = "{}"
            },
            new ForecastObservation
            {
                FixtureKey = fixtureKey,
                Market = PredictionMarket.DoubleChance,
                PredictedOutcome = "X2",
                RawProbability = 0.45,
                CorrectedProbability = 0.45,
                CalibratedProbability = 0.45,
                IsCurrentRevision = true,
                IsPublished = true,
                MatchDateTime = kickoff,
                FeatureContributionsJson = "{}"
            });

        db.Predictions.AddRange(
            new Prediction
            {
                FixtureKey = fixtureKey,
                HomeTeam = "Man City",
                AwayTeam = "Spurs",
                League = "Premier League",
                Date = kickoff.ToString("dd-MM-yyyy"),
                Time = "20:00",
                PredictionCategory = "DoubleChance",
                PredictedOutcome = "1X",
                ConfidenceScore = 0.80m,
                RawConfidenceScore = 0.80m,
                IsCurrentRevision = true,
                WasPublished = true
            },
            new Prediction
            {
                FixtureKey = fixtureKey,
                HomeTeam = "Man City",
                AwayTeam = "Spurs",
                League = "Premier League",
                Date = kickoff.ToString("dd-MM-yyyy"),
                Time = "20:00",
                PredictionCategory = "DoubleChance",
                PredictedOutcome = "X2",
                ConfidenceScore = 0.45m,
                RawConfidenceScore = 0.45m,
                IsCurrentRevision = true,
                WasPublished = true
            });

        await db.SaveChangesAsync();

        var service = new LineupAvailabilityService(db, NullLogger<LineupAvailabilityService>.Instance);
        await service.ProcessUpcomingConfirmedLineupsAsync(75);

        var observations = await db.ForecastObservations.ToListAsync();
        var home = observations.Single(o => o.Market == PredictionMarket.HomeWin);
        var draw = observations.Single(o => o.Market == PredictionMarket.Draw);
        var away = observations.Single(o => o.Market == PredictionMarket.AwayWin);
        var dc1X = observations.Single(o => o.Market == PredictionMarket.DoubleChance && o.PredictedOutcome == "1X");
        var dcX2 = observations.Single(o => o.Market == PredictionMarket.DoubleChance && o.PredictedOutcome == "X2");

        Assert.Equal(1.0, home.CalibratedProbability + draw.CalibratedProbability + away.CalibratedProbability, 4);
        Assert.Equal(home.CalibratedProbability + draw.CalibratedProbability, dc1X.CalibratedProbability, 4);
        Assert.Equal(away.CalibratedProbability + draw.CalibratedProbability, dcX2.CalibratedProbability, 4);

        var pred1X = await db.Predictions.SingleAsync(p => p.PredictedOutcome == "1X");
        var predX2 = await db.Predictions.SingleAsync(p => p.PredictedOutcome == "X2");
        Assert.Equal((decimal)dc1X.CalibratedProbability, pred1X.ConfidenceScore);
        Assert.Equal((decimal)dcX2.CalibratedProbability, predX2.ConfidenceScore);
    }

    [Fact]
    public async Task ProcessUpcomingConfirmedLineupsAsync_IsIdempotentAcrossRepeatedRuns_AndRebasesOnNewerSnapshot()
    {
        await using var db = CreateContext();
        var kickoff = DateTime.UtcNow.AddMinutes(45);
        const string fixtureKey = "epl|arsenal|brighton|17:30";

        db.MatchLineupSnapshots.Add(new MatchLineupSnapshot
        {
            Id = 101,
            FixtureKey = fixtureKey,
            IsConfirmed = true,
            HomeAttackAdjustment = -0.20,
            HomeDefenseAdjustment = 0.0,
            AwayAttackAdjustment = 0.0,
            AwayDefenseAdjustment = 0.0,
            CapturedAtUtc = DateTime.UtcNow.AddMinutes(-10)
        });

        db.ForecastObservations.Add(new ForecastObservation
        {
            FixtureKey = fixtureKey,
            Market = PredictionMarket.Over25Goals,
            PredictedOutcome = "Over 2.5",
            RawProbability = 0.65,
            CorrectedProbability = 0.65,
            CalibratedProbability = 0.65,
            IsCurrentRevision = true,
            IsPublished = true,
            MatchDateTime = kickoff,
            FeatureContributionsJson = "{}"
        });

        db.Predictions.Add(new Prediction
        {
            FixtureKey = fixtureKey,
            HomeTeam = "Arsenal",
            AwayTeam = "Brighton",
            League = "Premier League",
            Date = kickoff.ToString("dd-MM-yyyy"),
            Time = "17:30",
            PredictionCategory = "Over2.5Goals",
            PredictedOutcome = "Over 2.5",
            ConfidenceScore = 0.65m,
            RawConfidenceScore = 0.65m,
            IsCurrentRevision = true,
            WasPublished = true
        });

        await db.SaveChangesAsync();

        var service = new LineupAvailabilityService(db, NullLogger<LineupAvailabilityService>.Instance);

        // Run 1: applies -0.02 shift -> 0.63
        await service.ProcessUpcomingConfirmedLineupsAsync(75);
        var afterRun1 = (await db.ForecastObservations.SingleAsync()).CalibratedProbability;
        Assert.Equal(0.63, afterRun1, 4);

        // Runs 2 & 3 with the same snapshot: must NOT stack shifts (would drop to 0.61 -> 0.59 without idempotency).
        await service.ProcessUpcomingConfirmedLineupsAsync(75);
        await service.ProcessUpcomingConfirmedLineupsAsync(75);
        var afterRun3 = (await db.ForecastObservations.SingleAsync()).CalibratedProbability;
        Assert.Equal(afterRun1, afterRun3, 6);

        // Run 4 with a newer confirmed lineup snapshot (-0.10 attack -> -0.01 shift):
        // must rebase from original 0.65 -> 0.64 (NOT 0.63 - 0.01 = 0.62).
        db.MatchLineupSnapshots.Add(new MatchLineupSnapshot
        {
            Id = 102,
            FixtureKey = fixtureKey,
            IsConfirmed = true,
            HomeAttackAdjustment = -0.10,
            HomeDefenseAdjustment = 0.0,
            AwayAttackAdjustment = 0.0,
            AwayDefenseAdjustment = 0.0,
            CapturedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        await service.ProcessUpcomingConfirmedLineupsAsync(75);
        var afterRun4 = (await db.ForecastObservations.SingleAsync()).CalibratedProbability;
        var predAfterRun4 = await db.Predictions.SingleAsync();
        Assert.Equal(0.64, afterRun4, 4);
        Assert.Equal((decimal)afterRun4, predAfterRun4.ConfidenceScore);
    }
}
