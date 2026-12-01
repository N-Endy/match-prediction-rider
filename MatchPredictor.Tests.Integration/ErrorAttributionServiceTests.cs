using System.Text.Json;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class ErrorAttributionServiceTests
{
    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new ApplicationDbContext(options);
    }

    [Fact]
    public async Task RunNightlyAttributionAsync_ClassifiesFailureTags_AndIsIdempotent()
    {
        await using var context = CreateContext();
        var today = DateTimeProvider.GetLocalDate();
        var runId = Guid.NewGuid();
        var nowUtc = DateTime.UtcNow;

        // 1. Overconfident vs bookmaker miss (and No BTTS inversion check)
        var obs1 = new ForecastObservation
        {
            Id = 1,
            MatchLocalDate = today.AddDays(-1),
            MatchDateTime = nowUtc.AddDays(-1),
            FixtureKey = "fx-overconf",
            League = "Serie A",
            HomeTeam = "Milan",
            AwayTeam = "Roma",
            Market = PredictionMarket.BothTeamsScore,
            PredictedOutcome = "No BTTS",
            RawProbability = 0.72,
            CorrectedProbability = 0.72,
            CalibratedProbability = 0.72,
            OutcomeOccurred = false,
            IsPublished = true,
            IsSettled = true,
            IsCurrentRevision = true,
            PredictionRunId = runId,
            CreatedAt = nowUtc.AddDays(-1),
            SettledAt = nowUtc.AddHours(-12),
            FeatureContributionsJson = JsonSerializer.Serialize(new
            {
                bookmakerSignal = new { btts = 0.55 }, // No BTTS = 0.45 -> gap = +0.27
                calculatorSignal = new { btts = 0.30 },
                statisticalSignal = new { btts = 0.30 },
                mlSignal = 0.30
            })
        };

        // 2. Negative CLV steam against miss
        var obs2 = new ForecastObservation
        {
            Id = 2,
            MatchLocalDate = today.AddDays(-1),
            MatchDateTime = nowUtc.AddDays(-1),
            FixtureKey = "fx-clv",
            League = "Premier League",
            HomeTeam = "Arsenal",
            AwayTeam = "Everton",
            Market = PredictionMarket.Over25Goals,
            PredictedOutcome = "Over 2.5",
            RawProbability = 0.64,
            CorrectedProbability = 0.64,
            CalibratedProbability = 0.64,
            OutcomeOccurred = false,
            IsPublished = true,
            IsSettled = true,
            IsCurrentRevision = true,
            PredictionRunId = runId,
            CreatedAt = nowUtc.AddDays(-1),
            SettledAt = nowUtc.AddHours(-12),
            FeatureContributionsJson = JsonSerializer.Serialize(new
            {
                bookmakerSignal = new { over25 = 0.60 },
                calculatorSignal = new { over25 = 0.65 },
                statisticalSignal = new { over25 = 0.63 }
            })
        };

        // 3. RiskAuditor flagged miss
        var obs3 = new ForecastObservation
        {
            Id = 3,
            MatchLocalDate = today.AddDays(-1),
            MatchDateTime = nowUtc.AddDays(-1),
            FixtureKey = "fx-risk",
            League = "Ligue 1",
            HomeTeam = "Lyon",
            AwayTeam = "Nice",
            Market = PredictionMarket.HomeWin,
            PredictedOutcome = "Home Win",
            RawProbability = 0.70,
            CorrectedProbability = 0.70,
            CalibratedProbability = 0.70,
            OutcomeOccurred = false,
            IsPublished = true,
            IsSettled = true,
            IsCurrentRevision = true,
            PredictionRunId = runId,
            CreatedAt = nowUtc.AddDays(-1),
            SettledAt = nowUtc.AddHours(-12),
            FeatureContributionsJson = "{}"
        };

        context.ForecastObservations.AddRange(obs1, obs2, obs3);
        context.Predictions.AddRange(
            new Prediction
            {
                Id = 10,
                PredictionRunId = runId,
                FixtureKey = "fx-clv",
                MatchLocalDate = today.AddDays(-1),
                Date = today.AddDays(-1).ToString("dd-MM-yyyy"),
                Time = "15:00",
                League = "Premier League",
                HomeTeam = "Arsenal",
                AwayTeam = "Everton",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                WasPublished = true,
                IsCurrentRevision = true
            },
            new Prediction
            {
                Id = 11,
                PredictionRunId = runId,
                FixtureKey = "fx-risk",
                MatchLocalDate = today.AddDays(-1),
                Date = today.AddDays(-1).ToString("dd-MM-yyyy"),
                Time = "15:00",
                League = "Ligue 1",
                HomeTeam = "Lyon",
                AwayTeam = "Nice",
                PredictionCategory = "StraightWin",
                PredictedOutcome = "Home Win",
                WasPublished = true,
                IsCurrentRevision = true,
                RiskLevel = "high",
                RecommendPublish = false
            });
        context.PredictionOddsSnapshots.AddRange(
            new PredictionOddsSnapshot
            {
                PredictionId = 10,
                SnapshotKind = PredictionOddsSnapshotKind.Publish,
                DecimalOdds = 1.80,
                CapturedAtUtc = nowUtc.AddDays(-1)
            },
            new PredictionOddsSnapshot
            {
                PredictionId = 10,
                SnapshotKind = PredictionOddsSnapshotKind.Close,
                DecimalOdds = 2.00, // CLV = (1.80 / 2.00) - 1 = -10%
                CapturedAtUtc = nowUtc.AddDays(-1).AddHours(1)
            });
        await context.SaveChangesAsync();

        var service = new ErrorAttributionService(context, NullLogger<ErrorAttributionService>.Instance);

        var firstCount = await service.RunNightlyAttributionAsync();
        var secondCount = await service.RunNightlyAttributionAsync();

        Assert.Equal(3, firstCount);
        Assert.Equal(0, secondCount);

        var rows = await context.PredictionErrorAttributions
            .OrderBy(r => r.ForecastObservationId)
            .ToListAsync();
        Assert.Equal(3, rows.Count);

        // No BTTS inversion: bookmaker btts=0.55 => No BTTS = 0.45
        Assert.Equal(0.45, rows[0].BookmakerProbability!.Value, 3);
        Assert.Equal("OverconfidentVsBookmaker", rows[0].PrimaryFailureTag);
        Assert.Equal("NegativeClvSteamAgainst", rows[1].PrimaryFailureTag);
        Assert.Equal("RiskAuditorFlaggedMiss", rows[2].PrimaryFailureTag);
    }

    [Fact]
    public async Task RunNightlyAttributionAsync_DetectsColdPockets_AndBuildsSummary()
    {
        await using var context = CreateContext();
        var today = DateTimeProvider.GetLocalDate();
        var runId = Guid.NewGuid();
        var nowUtc = DateTime.UtcNow;

        for (var i = 1; i <= 18; i++)
        {
            var hit = i <= 4; // 4/18 = 22.2% hit rate vs 72% expected => severe negative bias & ROI
            context.ForecastObservations.Add(new ForecastObservation
            {
                Id = 100 + i,
                MatchLocalDate = today.AddDays(-2),
                MatchDateTime = nowUtc.AddDays(-2),
                FixtureKey = $"fx-cold-{i}",
                League = "Serie A",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                Market = PredictionMarket.Over25Goals,
                PredictedOutcome = "Over 2.5",
                RawProbability = 0.72,
                CorrectedProbability = 0.72,
                CalibratedProbability = 0.72,
                OutcomeOccurred = hit,
                IsPublished = true,
                IsSettled = true,
                IsCurrentRevision = true,
                PredictionRunId = runId,
                CreatedAt = nowUtc.AddDays(-2),
                SettledAt = nowUtc.AddDays(-1),
                FeatureContributionsJson = JsonSerializer.Serialize(new
                {
                    bookmakerSignal = new { over25 = 0.55 },
                    calculatorSignal = new { over25 = 0.70 },
                    statisticalSignal = new { over25 = 0.73 }
                })
            });

            context.Predictions.Add(new Prediction
            {
                Id = 200 + i,
                PredictionRunId = runId,
                FixtureKey = $"fx-cold-{i}",
                MatchLocalDate = today.AddDays(-2),
                Date = today.AddDays(-2).ToString("dd-MM-yyyy"),
                Time = "18:00",
                League = "Serie A",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                WasPublished = true,
                IsCurrentRevision = true,
                RiskLevel = "low",
                RecommendPublish = true
            });

            context.PredictionOddsSnapshots.Add(new PredictionOddsSnapshot
            {
                PredictionId = 200 + i,
                SnapshotKind = PredictionOddsSnapshotKind.Publish,
                DecimalOdds = 1.90,
                CapturedAtUtc = nowUtc.AddDays(-2)
            });
        }
        await context.SaveChangesAsync();

        var service = new ErrorAttributionService(context, NullLogger<ErrorAttributionService>.Instance);
        await service.RunNightlyAttributionAsync();

        var summary = await service.GetSelfAwarenessSummaryAsync(30);

        Assert.Equal(18, summary.TotalAttributedCount);
        Assert.Equal(14, summary.TotalMissCount);
        Assert.NotEmpty(summary.ColdPockets);
        Assert.Contains(summary.ColdPockets, p =>
            p.SliceDimension == ErrorAttributionService.SliceDimensionMarketLeague &&
            p.SliceKey == "Over25Goals|serie a" &&
            p.IsColdPocket);
        Assert.Contains(summary.SignalLeaderboard, row => row.SignalName == "Bookmaker");
        Assert.Contains(summary.SignalLeaderboard, row => row.SignalName == "Blended");
        Assert.Contains(summary.RiskAuditorLevels, risk => risk.SliceKey == "Low Risk");

        var suppression = await context.ColdPocketSuppressionProfiles
            .SingleAsync(p => p.Market == PredictionMarket.Over25Goals && p.League == "serie a");
        Assert.True(suppression.IsSuppressed);
        Assert.InRange(suppression.ThresholdBoost, 0.03, 0.05);
        Assert.Equal(15.0, suppression.BetslipPenalty);
    }

    [Fact]
    public async Task RunNightlyAttributionAsync_ClearsColdPocketSuppression_OnlyAfterCooldownAndTwoHealthyRuns()
    {
        await using var context = CreateContext();
        var today = DateTimeProvider.GetLocalDate();
        var nowUtc = DateTime.UtcNow;

        context.ColdPocketSuppressionProfiles.Add(new ColdPocketSuppressionProfile
        {
            Market = PredictionMarket.Over25Goals,
            League = "serie a",
            IsSuppressed = true,
            ThresholdBoost = 0.04,
            BetslipPenalty = 15.0,
            TriggeredAtUtc = nowUtc.AddDays(-10),
            CooldownUntilUtc = nowUtc.AddDays(-1), // Cooldown elapsed
            ConsecutiveHealthyRuns = 0,
            Reason = "Initial cold pocket"
        });

        for (var i = 1; i <= 16; i++)
        {
            var hit = i <= 13; // 13/16 = 81.25% hit rate vs 70% expected => healthy positive bias & ROI
            context.ForecastObservations.Add(new ForecastObservation
            {
                Id = 500 + i,
                MatchLocalDate = today.AddDays(-1),
                MatchDateTime = nowUtc.AddDays(-1),
                FixtureKey = $"fx-healthy-{i}",
                League = "Serie A",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                Market = PredictionMarket.Over25Goals,
                PredictedOutcome = "Over 2.5",
                RawProbability = 0.70,
                CorrectedProbability = 0.70,
                CalibratedProbability = 0.70,
                OutcomeOccurred = hit,
                IsPublished = true,
                IsSettled = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid(),
                CreatedAt = nowUtc.AddDays(-1),
                SettledAt = nowUtc.AddHours(-6),
                FeatureContributionsJson = JsonSerializer.Serialize(new
                {
                    lineupAdjusted = i == 1,
                    preLineupCalibratedProbability = 0.55
                })
            });
        }
        await context.SaveChangesAsync();

        var service = new ErrorAttributionService(context, NullLogger<ErrorAttributionService>.Instance);

        await service.RunNightlyAttributionAsync();
        var afterFirstRun = await context.ColdPocketSuppressionProfiles.SingleAsync();
        Assert.True(afterFirstRun.IsSuppressed);
        Assert.Equal(1, afterFirstRun.ConsecutiveHealthyRuns);

        await service.RunNightlyAttributionAsync();
        var afterSecondRun = await context.ColdPocketSuppressionProfiles.SingleAsync();
        Assert.False(afterSecondRun.IsSuppressed);
        Assert.Equal(0.0, afterSecondRun.ThresholdBoost);
        Assert.Equal(2, afterSecondRun.ConsecutiveHealthyRuns);

        var summary = await service.GetSelfAwarenessSummaryAsync(30);
        Assert.NotNull(summary.LineupEffectiveness);
        Assert.Equal(1, summary.LineupEffectiveness!.SampleCount);
    }
}
