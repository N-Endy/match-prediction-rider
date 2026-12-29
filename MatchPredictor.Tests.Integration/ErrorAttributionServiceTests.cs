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

    [Fact]
    public async Task RunNightlyAttributionAsync_IgnoresZeroDefaultStatisticalSignals_AndRepairsCorruptedRowsIdempotently()
    {
        await using var context = CreateContext();
        var today = DateTimeProvider.GetLocalDate();
        var nowUtc = DateTime.UtcNow;

        // 1. Over1.5 pick where DixonColes wrote uncomputed over15 = 0.0
        var obsOver15 = new ForecastObservation
        {
            Id = 701,
            MatchLocalDate = today.AddDays(-2),
            MatchDateTime = nowUtc.AddDays(-2),
            FixtureKey = "fx-zero-o15",
            League = "Premier League",
            HomeTeam = "Chelsea",
            AwayTeam = "Fulham",
            Market = PredictionMarket.Over15Goals,
            PredictedOutcome = "Over 1.5",
            RawProbability = 0.82,
            CorrectedProbability = 0.82,
            CalibratedProbability = 0.82,
            OutcomeOccurred = true,
            IsPublished = true,
            IsSettled = true,
            IsCurrentRevision = true,
            PredictionRunId = Guid.NewGuid(),
            CreatedAt = nowUtc.AddDays(-2),
            SettledAt = nowUtc.AddDays(-1),
            FeatureContributionsJson = JsonSerializer.Serialize(new
            {
                bookmakerSignal = new { over15 = 0.80 },
                calculatorSignal = new { over15 = 0.83 },
                statisticalSignal = new { over15 = 0.0, homeWin = 0.55, draw = 0.25, awayWin = 0.20 }
            })
        };

        // 2. DoubleChance 1X pick where doubleChance1X = 0.0 but 1X2 simplex has homeWin + draw = 0.80
        var obsDc = new ForecastObservation
        {
            Id = 702,
            MatchLocalDate = today.AddDays(-2),
            MatchDateTime = nowUtc.AddDays(-2),
            FixtureKey = "fx-zero-dc",
            League = "Premier League",
            HomeTeam = "Liverpool",
            AwayTeam = "Brighton",
            Market = PredictionMarket.DoubleChance,
            PredictedOutcome = "1X",
            RawProbability = 0.81,
            CorrectedProbability = 0.81,
            CalibratedProbability = 0.81,
            OutcomeOccurred = true,
            IsPublished = true,
            IsSettled = true,
            IsCurrentRevision = true,
            PredictionRunId = Guid.NewGuid(),
            CreatedAt = nowUtc.AddDays(-2),
            SettledAt = nowUtc.AddDays(-1),
            FeatureContributionsJson = JsonSerializer.Serialize(new
            {
                bookmakerSignal = new { doubleChance1X = 0.79 },
                calculatorSignal = new { doubleChance1X = 0.82 },
                statisticalSignal = new { doubleChance1X = 0.0, homeWin = 0.55, draw = 0.25, awayWin = 0.20 }
            })
        };

        context.ForecastObservations.AddRange(obsOver15, obsDc);

        // Pre-seed corrupted historical attribution rows (as written before the fix)
        context.PredictionErrorAttributions.AddRange(
            new PredictionErrorAttribution
            {
                ForecastObservationId = 701,
                FixtureKey = obsOver15.FixtureKey,
                MatchLocalDate = obsOver15.MatchLocalDate,
                League = obsOver15.League,
                HomeTeam = obsOver15.HomeTeam,
                AwayTeam = obsOver15.AwayTeam,
                Market = PredictionMarket.Over15Goals,
                PredictedOutcome = "Over 1.5",
                OutcomeOccurred = true,
                CalibratedProbability = 0.82,
                BookmakerProbability = 0.80,
                CalculatorProbability = 0.83,
                StatisticalProbability = 0.0,
                BlendedBrierLoss = Math.Pow(0.82 - 1.0, 2),
                BookmakerBrierLoss = Math.Pow(0.80 - 1.0, 2),
                CalculatorBrierLoss = Math.Pow(0.83 - 1.0, 2),
                StatisticalBrierLoss = 1.0,
                BestSignalName = "Calculator",
                WorstSignalName = "DixonColes",
                PrimaryFailureTag = "Hit",
                AttributedAtUtc = nowUtc.AddDays(-1)
            },
            new PredictionErrorAttribution
            {
                ForecastObservationId = 702,
                FixtureKey = obsDc.FixtureKey,
                MatchLocalDate = obsDc.MatchLocalDate,
                League = obsDc.League,
                HomeTeam = obsDc.HomeTeam,
                AwayTeam = obsDc.AwayTeam,
                Market = PredictionMarket.DoubleChance,
                PredictedOutcome = "1X",
                OutcomeOccurred = true,
                CalibratedProbability = 0.81,
                BookmakerProbability = 0.79,
                CalculatorProbability = 0.82,
                StatisticalProbability = 0.0,
                BlendedBrierLoss = Math.Pow(0.81 - 1.0, 2),
                BookmakerBrierLoss = Math.Pow(0.79 - 1.0, 2),
                CalculatorBrierLoss = Math.Pow(0.82 - 1.0, 2),
                StatisticalBrierLoss = 1.0,
                BestSignalName = "Calculator",
                WorstSignalName = "DixonColes",
                PrimaryFailureTag = "Hit",
                AttributedAtUtc = nowUtc.AddDays(-1)
            });
        await context.SaveChangesAsync();

        var service = new ErrorAttributionService(context, NullLogger<ErrorAttributionService>.Instance);

        await service.RunNightlyAttributionAsync();

        var repairedOver15 = await context.PredictionErrorAttributions.SingleAsync(r => r.ForecastObservationId == 701);
        Assert.Null(repairedOver15.StatisticalProbability);
        Assert.Null(repairedOver15.StatisticalBrierLoss);
        Assert.NotEqual("DixonColes", repairedOver15.WorstSignalName);

        var repairedDc = await context.PredictionErrorAttributions.SingleAsync(r => r.ForecastObservationId == 702);
        Assert.NotNull(repairedDc.StatisticalProbability);
        Assert.Equal(0.80, repairedDc.StatisticalProbability!.Value, 3);
        Assert.Equal(0.04, repairedDc.StatisticalBrierLoss!.Value, 3);

        var firstLog = await context.ScrapingLogs.OrderByDescending(l => l.Id).FirstAsync();
        Assert.Contains("repaired 2 corrupted signal row(s)", firstLog.Message);

        // Second run must be idempotent (0 repaired rows)
        await service.RunNightlyAttributionAsync();
        var secondLog = await context.ScrapingLogs.OrderByDescending(l => l.Id).FirstAsync();
        Assert.DoesNotContain("repaired", secondLog.Message);
    }

    [Fact]
    public async Task RunNightlyAttributionAsync_DoesNotFlagHealthySliceWithThinPricedSubset_AsColdPocket()
    {
        await using var context = CreateContext();
        var today = DateTimeProvider.GetLocalDate();
        var runId = Guid.NewGuid();
        var nowUtc = DateTime.UtcNow;

        // Slice A: Healthy 80% hit rate vs 79.1% expected (n=15), only 2 picks have publish odds and both lost => ROI must be omitted and NOT cold pocket
        for (var i = 1; i <= 15; i++)
        {
            var hit = i <= 12; // 12/15 = 80.0%
            context.ForecastObservations.Add(new ForecastObservation
            {
                Id = 800 + i,
                MatchLocalDate = today.AddDays(-2),
                MatchDateTime = nowUtc.AddDays(-2),
                FixtureKey = $"fx-u19-{i}",
                League = "Portugal - U19 Championship",
                HomeTeam = $"U19Home{i}",
                AwayTeam = $"U19Away{i}",
                Market = PredictionMarket.Over15Goals,
                PredictedOutcome = "Over 1.5",
                RawProbability = 0.791,
                CorrectedProbability = 0.791,
                CalibratedProbability = 0.791,
                OutcomeOccurred = hit,
                IsPublished = true,
                IsSettled = true,
                IsCurrentRevision = true,
                PredictionRunId = runId,
                CreatedAt = nowUtc.AddDays(-2),
                SettledAt = nowUtc.AddDays(-1),
                FeatureContributionsJson = "{}"
            });

            if (i >= 14) // Only 2 losing picks have publish odds -> thin priced sample
            {
                context.Predictions.Add(new Prediction
                {
                    Id = 900 + i,
                    PredictionRunId = runId,
                    FixtureKey = $"fx-u19-{i}",
                    MatchLocalDate = today.AddDays(-2),
                    Date = today.AddDays(-2).ToString("dd-MM-yyyy"),
                    Time = "15:00",
                    League = "Portugal - U19 Championship",
                    HomeTeam = $"U19Home{i}",
                    AwayTeam = $"U19Away{i}",
                    PredictionCategory = "Over1.5Goals",
                    PredictedOutcome = "Over 1.5",
                    WasPublished = true,
                    IsCurrentRevision = true
                });
                context.PredictionOddsSnapshots.Add(new PredictionOddsSnapshot
                {
                    PredictionId = 900 + i,
                    SnapshotKind = PredictionOddsSnapshotKind.Publish,
                    DecimalOdds = 1.25,
                    CapturedAtUtc = nowUtc.AddDays(-2)
                });
            }
        }

        // Slice B: Genuine cold pocket (Algeria Ligue 1 BTTS: 4/15 = 26.7% hit vs 62.9% expected => -36.3% bias)
        for (var i = 1; i <= 15; i++)
        {
            var hit = i <= 4;
            context.ForecastObservations.Add(new ForecastObservation
            {
                Id = 850 + i,
                MatchLocalDate = today.AddDays(-2),
                MatchDateTime = nowUtc.AddDays(-2),
                FixtureKey = $"fx-dz-{i}",
                League = "Algeria - Ligue 1",
                HomeTeam = $"DzHome{i}",
                AwayTeam = $"DzAway{i}",
                Market = PredictionMarket.BothTeamsScore,
                PredictedOutcome = "BTTS",
                RawProbability = 0.629,
                CorrectedProbability = 0.629,
                CalibratedProbability = 0.629,
                OutcomeOccurred = hit,
                IsPublished = true,
                IsSettled = true,
                IsCurrentRevision = true,
                PredictionRunId = runId,
                CreatedAt = nowUtc.AddDays(-2),
                SettledAt = nowUtc.AddDays(-1),
                FeatureContributionsJson = "{}"
            });
        }

        await context.SaveChangesAsync();

        var service = new ErrorAttributionService(context, NullLogger<ErrorAttributionService>.Instance);
        await service.RunNightlyAttributionAsync();

        var u19Slice = await context.BiasSliceReports.SingleAsync(s =>
            s.SliceDimension == ErrorAttributionService.SliceDimensionMarketLeague &&
            s.SliceKey == "Over15Goals|portugal - u19 championship");
        Assert.Null(u19Slice.FlatStakeRoiPercent);
        Assert.False(u19Slice.IsColdPocket);

        var algeriaSlice = await context.BiasSliceReports.SingleAsync(s =>
            s.SliceDimension == ErrorAttributionService.SliceDimensionMarketLeague &&
            s.SliceKey == "BothTeamsScore|algeria - ligue 1");
        Assert.True(algeriaSlice.IsColdPocket);

        Assert.False(await context.ColdPocketSuppressionProfiles.AnyAsync(p =>
            p.Market == PredictionMarket.Over15Goals && p.League == "portugal - u19 championship"));
        Assert.True(await context.ColdPocketSuppressionProfiles.AnyAsync(p =>
            p.Market == PredictionMarket.BothTeamsScore && p.League == "algeria - ligue 1" && p.IsSuppressed));
    }

    [Fact]
    public async Task RunNightlyAttributionAsync_UsesSiblingRevisionOdds_AndRanksLeaderboardByMatchedDelta()
    {
        await using var context = CreateContext();
        var today = DateTimeProvider.GetLocalDate();
        var nowUtc = DateTime.UtcNow;
        var run1 = Guid.NewGuid();
        var run2 = Guid.NewGuid();

        // Revision 1 has Publish odds; Revision 2 is the current revision with no Publish snapshot
        context.Predictions.AddRange(
            new Prediction
            {
                Id = 1001,
                PredictionRunId = run1,
                FixtureKey = "fx-sibling-odds",
                MatchLocalDate = today.AddDays(-1),
                Date = today.AddDays(-1).ToString("dd-MM-yyyy"),
                Time = "18:00",
                League = "Premier League",
                HomeTeam = "Arsenal",
                AwayTeam = "Chelsea",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                WasPublished = true,
                IsCurrentRevision = false
            },
            new Prediction
            {
                Id = 1002,
                PredictionRunId = run2,
                FixtureKey = "fx-sibling-odds",
                MatchLocalDate = today.AddDays(-1),
                Date = today.AddDays(-1).ToString("dd-MM-yyyy"),
                Time = "18:00",
                League = "Premier League",
                HomeTeam = "Arsenal",
                AwayTeam = "Chelsea",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                WasPublished = true,
                IsCurrentRevision = true
            });

        context.PredictionOddsSnapshots.AddRange(
            new PredictionOddsSnapshot
            {
                PredictionId = 1001,
                PredictionRunId = run1,
                SnapshotKind = PredictionOddsSnapshotKind.Publish,
                DecimalOdds = 2.00,
                CapturedAtUtc = nowUtc.AddDays(-1).AddHours(-3)
            },
            new PredictionOddsSnapshot
            {
                PredictionId = 1001,
                PredictionRunId = run1,
                SnapshotKind = PredictionOddsSnapshotKind.Close,
                DecimalOdds = 1.90,
                CapturedAtUtc = nowUtc.AddDays(-1).AddHours(-1)
            });

        // Row 1: Bookmaker beats Blended (0.60 vs 0.80 on a miss => bk Brier 0.36 < blended 0.64)
        context.ForecastObservations.Add(new ForecastObservation
        {
            Id = 1010,
            PredictionRunId = run2,
            FixtureKey = "fx-sibling-odds",
            MatchLocalDate = today.AddDays(-1),
            MatchDateTime = nowUtc.AddDays(-1),
            League = "Premier League",
            HomeTeam = "Arsenal",
            AwayTeam = "Chelsea",
            Market = PredictionMarket.Over25Goals,
            PredictedOutcome = "Over 2.5",
            RawProbability = 0.80,
            CorrectedProbability = 0.80,
            CalibratedProbability = 0.80,
            OutcomeOccurred = false,
            IsPublished = true,
            IsSettled = true,
            IsCurrentRevision = true,
            CreatedAt = nowUtc.AddDays(-1),
            SettledAt = nowUtc.AddHours(-12),
            FeatureContributionsJson = JsonSerializer.Serialize(new
            {
                bookmakerSignal = new { over25 = 0.60 },
                calculatorSignal = new { over25 = 0.78 }
            })
        });

        // Rows 2-6: 5 easy Over 1.5 hits with NO Bookmaker signal (drags unmatched Blended Brier way down)
        for (var i = 0; i < 5; i++)
        {
            context.ForecastObservations.Add(new ForecastObservation
            {
                Id = 1020 + i,
                PredictionRunId = run2,
                FixtureKey = $"fx-easy-o15-{i}",
                MatchLocalDate = today.AddDays(-1),
                MatchDateTime = nowUtc.AddDays(-1),
                League = "Premier League",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                Market = PredictionMarket.Over15Goals,
                PredictedOutcome = "Over 1.5",
                RawProbability = 0.90,
                CorrectedProbability = 0.90,
                CalibratedProbability = 0.90,
                OutcomeOccurred = true,
                IsPublished = true,
                IsSettled = true,
                IsCurrentRevision = true,
                CreatedAt = nowUtc.AddDays(-1),
                SettledAt = nowUtc.AddHours(-12),
                FeatureContributionsJson = JsonSerializer.Serialize(new
                {
                    calculatorSignal = new { over15 = 0.90 }
                })
            });
        }

        await context.SaveChangesAsync();

        var service = new ErrorAttributionService(context, NullLogger<ErrorAttributionService>.Instance);
        await service.RunNightlyAttributionAsync();

        var attributed = await context.PredictionErrorAttributions.SingleAsync(r => r.ForecastObservationId == 1010);
        Assert.Equal(2.00, attributed.PublishDecimalOdds!.Value, 3);
        Assert.Equal(1.90, attributed.CloseDecimalOdds!.Value, 3);
        Assert.NotNull(attributed.ClvPercent);

        var summary = await service.GetSelfAwarenessSummaryAsync(30);
        var bookmakerRow = summary.SignalLeaderboard.Single(r => r.SignalName == "Bookmaker");
        var blendedRow = summary.SignalLeaderboard.Single(r => r.SignalName == "Blended");

        Assert.NotNull(bookmakerRow.MatchedBlendedBrierDelta);
        Assert.True(bookmakerRow.MatchedBlendedBrierDelta.Value < 0, "Bookmaker beat Blended on matched rows.");
        Assert.Null(blendedRow.MatchedBlendedBrierDelta);
        // Bookmaker must rank ahead of Blended despite higher unmatched raw Brier
        Assert.True(
            summary.SignalLeaderboard.ToList().IndexOf(bookmakerRow) <
            summary.SignalLeaderboard.ToList().IndexOf(blendedRow));
    }

    [Fact]
    public async Task RunNightlyAttributionAsync_ExpiresZombieColdPockets_SeparatesMarketLeagueColdPockets_AndSortsConfidenceBands()
    {
        await using var context = CreateContext();
        var today = DateTimeProvider.GetLocalDate();
        var nowUtc = DateTime.UtcNow;

        // Zombie suppression for a league with ZERO activity in the last 30 days and elapsed cooldown
        context.ColdPocketSuppressionProfiles.Add(new ColdPocketSuppressionProfile
        {
            Market = PredictionMarket.BothTeamsScore,
            League = "england - fa cup",
            IsSuppressed = true,
            ThresholdBoost = 0.04,
            BetslipPenalty = 15.0,
            SampleCount = 20,
            TriggeredAtUtc = nowUtc.AddDays(-20),
            CooldownUntilUtc = nowUtc.AddDays(-13),
            Reason = "Old cold pocket"
        });

        // 16 losing Draw picks at <50% confidence (creates ConfidenceBand cold pocket too)
        for (var i = 0; i < 16; i++)
        {
            context.ForecastObservations.Add(new ForecastObservation
            {
                Id = 1200 + i,
                MatchLocalDate = today.AddDays(-2),
                MatchDateTime = nowUtc.AddDays(-2),
                FixtureKey = $"fx-band-{i}",
                League = "Premier League",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                Market = PredictionMarket.Draw,
                PredictedOutcome = "Draw",
                RawProbability = 0.35,
                CorrectedProbability = 0.35,
                CalibratedProbability = 0.35,
                OutcomeOccurred = false,
                IsPublished = true,
                IsSettled = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid(),
                CreatedAt = nowUtc.AddDays(-2),
                SettledAt = nowUtc.AddDays(-1),
                FeatureContributionsJson = "{}"
            });
        }

        // 1 high-confidence pick in 80-90% band to verify <50% sorts before 80-90%
        context.ForecastObservations.Add(new ForecastObservation
        {
            Id = 1250,
            MatchLocalDate = today.AddDays(-2),
            MatchDateTime = nowUtc.AddDays(-2),
            FixtureKey = "fx-band-high",
            League = "Premier League",
            HomeTeam = "HighHome",
            AwayTeam = "HighAway",
            Market = PredictionMarket.Over15Goals,
            PredictedOutcome = "Over 1.5",
            RawProbability = 0.85,
            CorrectedProbability = 0.85,
            CalibratedProbability = 0.85,
            OutcomeOccurred = true,
            IsPublished = true,
            IsSettled = true,
            IsCurrentRevision = true,
            PredictionRunId = Guid.NewGuid(),
            CreatedAt = nowUtc.AddDays(-2),
            SettledAt = nowUtc.AddDays(-1),
            FeatureContributionsJson = "{}"
        });

        await context.SaveChangesAsync();

        var service = new ErrorAttributionService(context, NullLogger<ErrorAttributionService>.Instance);
        await service.RunNightlyAttributionAsync();

        var zombie = await context.ColdPocketSuppressionProfiles
            .SingleAsync(p => p.League == "england - fa cup");
        Assert.False(zombie.IsSuppressed);
        Assert.Equal(0.0, zombie.ThresholdBoost);

        var summary = await service.GetSelfAwarenessSummaryAsync(30);
        // Active Cold Pockets must ONLY contain MarketLeague slices (never ConfidenceBand or DisagreementBucket)
        Assert.All(summary.ColdPockets, p => Assert.Equal(ErrorAttributionService.SliceDimensionMarketLeague, p.SliceDimension));
        // Confidence bands must sort numerically: <50% before 80-90%
        Assert.Equal("<50%", summary.ConfidenceBands[0].SliceKey);
        Assert.Equal("80-90%", summary.ConfidenceBands[^1].SliceKey);
    }
}
