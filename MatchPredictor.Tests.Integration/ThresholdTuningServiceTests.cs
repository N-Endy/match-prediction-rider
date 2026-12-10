using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class ThresholdTuningServiceTests
{
    [Fact]
    public async Task RebuildProfilesAsync_PromotesThreshold_WhenValidationBeatsConfiguredBaseline()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var now = DateTime.UtcNow;

        SeedForecasts(
            context,
            now,
            PredictionMarket.BothTeamsScore,
            30,
            0.74,
            true,
            "High");
        SeedForecasts(
            context,
            now.AddMinutes(-1),
            PredictionMarket.BothTeamsScore,
            30,
            0.56,
            false,
            "Mid");
        SeedForecasts(
            context,
            now.AddMinutes(-2),
            PredictionMarket.BothTeamsScore,
            30,
            0.44,
            false,
            "Low");

        await context.SaveChangesAsync();

        var service = CreateService(context);

        await service.RebuildProfilesAsync();

        var profile = await context.ThresholdProfiles.SingleAsync(p => p.Market == PredictionMarket.BothTeamsScore);
        var decision = service.GetThresholdDecision(PredictionMarket.BothTeamsScore, 0.55);

        Assert.True(profile.IsPromoted);
        Assert.True(profile.Threshold > 0.56);
        Assert.True(profile.Improvement > 0);
        Assert.Equal("Tuned", decision.ThresholdSource);
        Assert.Equal(profile.Threshold, decision.Threshold, 3);
    }

    [Fact]
    public async Task RebuildProfilesAsync_PromotesDrawThreshold_WhenValidationBeatsConfiguredBaseline()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var now = DateTime.UtcNow;

        SeedForecasts(
            context,
            now,
            PredictionMarket.Draw,
            45,
            0.74,
            true,
            "High");
        SeedForecasts(
            context,
            now.AddMinutes(-1),
            PredictionMarket.Draw,
            45,
            0.56,
            false,
            "Mid");
        SeedForecasts(
            context,
            now.AddMinutes(-2),
            PredictionMarket.Draw,
            45,
            0.44,
            false,
            "Low");

        await context.SaveChangesAsync();

        var service = CreateService(context);

        await service.RebuildProfilesAsync();

        var profile = await context.ThresholdProfiles.SingleAsync(p => p.Market == PredictionMarket.Draw);
        var decision = service.GetThresholdDecision(PredictionMarket.Draw, 0.30);

        Assert.True(profile.IsPromoted);
        Assert.True(profile.Threshold > 0.56);
        Assert.Equal("Tuned", decision.ThresholdSource);
    }

    [Fact]
    public async Task RebuildProfilesAsync_RecordsPromotionHistory_WhenThresholdFallsBackToConfigured()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        context.ThresholdProfiles.Add(new ThresholdProfile
        {
            Market = PredictionMarket.Over25Goals,
            BaselineThreshold = 0.58,
            Threshold = 0.64,
            SampleCount = 24,
            HitRate = 0.72,
            PublishedPerWeek = 2.5,
            AverageCalibratedProbability = 0.69,
            ObservedFrequency = 0.72,
            BrierScore = 0.180,
            TrainingSampleCount = 50,
            ValidationSampleCount = 18,
            BaselineHitRate = 0.62,
            BaselineBrierScore = 0.220,
            Improvement = 0.015,
            IsPromoted = true,
            LastUpdated = DateTime.UtcNow
        });

        await context.SaveChangesAsync();

        var service = CreateService(context);

        await service.RebuildProfilesAsync();

        var history = await context.PromotionHistories.SingleAsync();

        Assert.Equal(PredictionMarket.Over25Goals, history.Market);
        Assert.Equal("Threshold", history.ChangeType);
        Assert.Equal("Tuned", history.PreviousValue);
        Assert.Equal("Configured", history.NewValue);
        Assert.Equal(0.64, history.PreviousNumericValue.GetValueOrDefault(), 3);
        Assert.Equal(0.58, history.NewNumericValue.GetValueOrDefault(), 3);
    }

    [Fact]
    public async Task RebuildProfilesAsync_UsesPointInTimeForecastRevisionPerFixture()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var kickoff = DateTime.UtcNow.Date.AddHours(18);

        for (var index = 0; index < 50; index++)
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
                Market = PredictionMarket.BothTeamsScore,
                PredictedOutcome = "BTTS",
                RawProbability = 0.70,
                CalibratedProbability = 0.72,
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
            Market = PredictionMarket.BothTeamsScore,
            PredictedOutcome = "BTTS",
            RawProbability = 0.22,
            CalibratedProbability = 0.24,
            OutcomeOccurred = false,
            IsSettled = true,
            RevisionNumber = 2,
            CreatedAt = kickoff.AddHours(1),
            SettledAt = kickoff.AddHours(2)
        });

        await context.SaveChangesAsync();

        var service = CreateService(context);

        await service.RebuildProfilesAsync();

        var profile = await context.ThresholdProfiles.SingleAsync(p => p.Market == PredictionMarket.BothTeamsScore);

        Assert.Equal(50, profile.TrainingSampleCount + profile.ValidationSampleCount);
    }

    [Fact]
    public async Task GetThresholdDecision_DoesNotRaiseDrawGateToSharedFloor_WhenLeagueAdjustmentApplies()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var now = DateTime.UtcNow;

        SeedForecasts(
            context,
            now,
            PredictionMarket.Draw,
            35,
            0.50,
            false,
            "Overconfident");

        await context.SaveChangesAsync();

        var service = new ThresholdTuningService(
            context,
            Options.Create(new PredictionSettings
            {
                DrawStrongThreshold = 0.45
            }));

        await service.RebuildProfilesAsync();

        var decision = service.GetThresholdDecision(PredictionMarket.Draw, 0.45, "League");
        var unclamped = 0.45 + 0.03;

        Assert.Equal("Configured+League", decision.ThresholdSource);
        Assert.Equal(unclamped, decision.Threshold, 3);
        Assert.True(decision.Threshold < 0.50);
    }

    [Fact]
    public async Task RebuildProfilesAsync_PersistsLeagueThresholdAdjustmentsAcrossScopes()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        await using (var writeContext = new ApplicationDbContext(options))
        {
            var now = DateTime.UtcNow;
            SeedForecasts(
                writeContext,
                now,
                PredictionMarket.Draw,
                35,
                0.50,
                false,
                "PersistedOverconfident");
            await writeContext.SaveChangesAsync();

            var writerService = new ThresholdTuningService(
                writeContext,
                Options.Create(new PredictionSettings { DrawStrongThreshold = 0.45 }));

            await writerService.RebuildProfilesAsync();
        }

        await using var readContext = new ApplicationDbContext(options);
        var persisted = await readContext.LeagueThresholdProfiles
            .SingleAsync(p => p.Market == PredictionMarket.Draw && p.League == "league");

        var freshScopeService = new ThresholdTuningService(
            readContext,
            Options.Create(new PredictionSettings { DrawStrongThreshold = 0.45 }));

        var decision = freshScopeService.GetThresholdDecision(PredictionMarket.Draw, 0.45, "League");

        Assert.True(persisted.ThresholdAdjustment > 0);
        Assert.Equal("Configured+League", decision.ThresholdSource);
        Assert.Equal(0.45 + persisted.ThresholdAdjustment, decision.Threshold, 3);
    }

    [Fact]
    public async Task GetThresholdDecision_AddsColdPocketBoost_ForSuppressedMarketLeagueOnly()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        context.ColdPocketSuppressionProfiles.Add(new ColdPocketSuppressionProfile
        {
            Market = PredictionMarket.Over25Goals,
            League = "serie a",
            IsSuppressed = true,
            ThresholdBoost = 0.04,
            BetslipPenalty = 15.0,
            TriggeredAtUtc = DateTime.UtcNow.AddDays(-1),
            CooldownUntilUtc = DateTime.UtcNow.AddDays(6)
        });
        await context.SaveChangesAsync();

        var service = CreateService(context);

        var coldDecision = service.GetThresholdDecision(PredictionMarket.Over25Goals, 0.58, "Serie A");
        var healthyDecision = service.GetThresholdDecision(PredictionMarket.Over25Goals, 0.58, "Premier League");

        Assert.Equal("Configured+ColdPocket", coldDecision.ThresholdSource);
        Assert.Equal(0.62, coldDecision.Threshold, 3);
        Assert.Equal("Configured", healthyDecision.ThresholdSource);
        Assert.Equal(0.58, healthyDecision.Threshold, 3);
    }

    [Fact]
    public async Task RebuildProfilesAsync_BuildsProfilesForOver15AndDoubleChance_WithBankerMinimumFloor()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        await using var context = new ApplicationDbContext(options);
        var now = DateTime.UtcNow;

        SeedForecasts(context, now, PredictionMarket.Over15Goals, 40, 0.78, true, "Over15High");
        SeedForecasts(context, now, PredictionMarket.Over15Goals, 20, 0.56, true, "Over15Low");
        SeedForecasts(context, now, PredictionMarket.DoubleChance, 40, 0.79, true, "DcHigh");
        SeedForecasts(context, now, PredictionMarket.DoubleChance, 20, 0.58, true, "DcLow");
        await context.SaveChangesAsync();

        var service = CreateService(context);
        await service.RebuildProfilesAsync();

        var over15Profile = await context.ThresholdProfiles
            .SingleAsync(p => p.Market == PredictionMarket.Over15Goals);
        var dcProfile = await context.ThresholdProfiles
            .SingleAsync(p => p.Market == PredictionMarket.DoubleChance);

        Assert.True(over15Profile.Threshold >= 0.65);
        Assert.True(dcProfile.Threshold >= 0.65);
        Assert.True(over15Profile.SampleCount > 0);
        Assert.True(dcProfile.SampleCount > 0);
    }

    [Fact]
    public async Task RebuildProfilesAsync_BlocksThresholdPromotion_WhenValidationRoiDegradesBeyondGuardrail()
    {
        var now = DateTime.UtcNow;
        var runId = Guid.NewGuid();

        static ApplicationDbContext BuildSeededContext(DateTime nowUtc, Guid predictionRunId, bool includeDegradingOdds)
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
                .Options;
            var context = new ApplicationDbContext(options);

            var predId = 1;
            void AddRow(DateTime kickoff, double prob, bool occurred, double publishOdds, double closeOdds, string tag)
            {
                var fixtureKey = $"guard|{tag}|{predId}";
                context.ForecastObservations.Add(new ForecastObservation
                {
                    PredictionRunId = predictionRunId,
                    Date = kickoff.ToString("dd-MM-yyyy"),
                    Time = "18:00",
                    MatchLocalDate = DateOnly.FromDateTime(kickoff),
                    MatchLocalTime = new TimeOnly(18, 0),
                    MatchDateTime = kickoff,
                    FixtureKey = fixtureKey,
                    League = "Premier League",
                    HomeTeam = $"H{predId}",
                    AwayTeam = $"A{predId}",
                    Market = PredictionMarket.BothTeamsScore,
                    PredictedOutcome = "BTTS",
                    RawProbability = prob,
                    CalibratedProbability = prob,
                    OutcomeOccurred = occurred,
                    IsSettled = true,
                    CreatedAt = kickoff.AddHours(-2),
                    SettledAt = kickoff.AddHours(2)
                });

                if (includeDegradingOdds)
                {
                    context.Predictions.Add(new Prediction
                    {
                        Id = predId,
                        PredictionRunId = predictionRunId,
                        FixtureKey = fixtureKey,
                        HomeTeam = $"H{predId}",
                        AwayTeam = $"A{predId}",
                        League = "Premier League",
                        Date = kickoff.ToString("dd-MM-yyyy"),
                        Time = "18:00",
                        PredictionCategory = "BothTeamsScore",
                        PredictedOutcome = "BTTS",
                        ConfidenceScore = (decimal)prob,
                        WasPublished = true,
                        IsCurrentRevision = true
                    });

                    context.PredictionOddsSnapshots.AddRange(
                        new PredictionOddsSnapshot
                        {
                            PredictionId = predId,
                            PredictionRunId = predictionRunId,
                            Market = "BothTeamsScore",
                            Outcome = "BTTS",
                            DecimalOdds = publishOdds,
                            ImpliedProbability = 1.0 / publishOdds,
                            SnapshotKind = PredictionOddsSnapshotKind.Publish,
                            CapturedAtUtc = kickoff.AddHours(-2)
                        },
                        new PredictionOddsSnapshot
                        {
                            PredictionId = predId,
                            PredictionRunId = predictionRunId,
                            Market = "BothTeamsScore",
                            Outcome = "BTTS",
                            DecimalOdds = closeOdds,
                            ImpliedProbability = 1.0 / closeOdds,
                            SnapshotKind = PredictionOddsSnapshotKind.Close,
                            CapturedAtUtc = kickoff.AddMinutes(-10)
                        });
                }

                predId++;
            }

            // Training window (days -55..-25): high prob wins, mid/low prob lose -> training selects ~0.74
            for (var i = 0; i < 30; i++)
            {
                var day = nowUtc.AddDays(-55 + (i * 0.8));
                AddRow(day, 0.74, true, 1.80, 1.75, "trH");
                AddRow(day.AddMinutes(10), 0.56, false, 1.90, 1.95, "trM");
                AddRow(day.AddMinutes(20), 0.44, false, 2.20, 2.25, "trL");
            }

            // Validation window (days -18..-1):
            // High prob (0.74) wins 17/18 (great Brier/hit rate) at poor odds 1.06 (ROI ~0%, negative CLV vs 1.20 close)
            // Mid prob (0.58) wins 9/18 (worse Brier/hit rate, so Brier/bootstrap gate passes!) at huge odds 3.20 (ROI +60%, positive CLV)
            for (var i = 0; i < 18; i++)
            {
                var day = nowUtc.AddDays(-18 + i);
                AddRow(day, 0.74, i < 17, 1.06, 1.20, "vaH");
                AddRow(day.AddMinutes(10), 0.58, i < 9, 3.20, 2.80, "vaM");
            }

            context.SaveChanges();
            return context;
        }

        // Paired control: identical forecasts WITHOUT degrading odds MUST promote (proves Brier + bootstrap gates pass).
        await using var controlContext = BuildSeededContext(now, runId, includeDegradingOdds: false);
        var controlService = CreateService(controlContext);
        await controlService.RebuildProfilesAsync();
        var controlProfile = await controlContext.ThresholdProfiles.SingleAsync(p => p.Market == PredictionMarket.BothTeamsScore);
        Assert.True(controlProfile.IsPromoted);

        // Guarded run: identical forecasts WITH degrading odds MUST be blocked exclusively by the ROI/CLV guardrail.
        await using var guardedContext = BuildSeededContext(now, runId, includeDegradingOdds: true);
        var guardedService = CreateService(guardedContext);
        await guardedService.RebuildProfilesAsync();
        var guardedProfile = await guardedContext.ThresholdProfiles.SingleAsync(p => p.Market == PredictionMarket.BothTeamsScore);
        Assert.False(guardedProfile.IsPromoted);
    }

    [Fact]
    public void PassesEconomicNonDegradationGuardrail_RejectsClvDegradation_WhenCloseOddsAvailable()
    {
        var runId = Guid.NewGuid();
        var forecasts = new List<ForecastObservation>();
        var oddsLookup = new Dictionary<string, ThresholdTuningService.ForecastOddsPair>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < 16; i++)
        {
            // High threshold picks: fair ROI (0%), bad CLV (-5% -> publish 1.90 vs close 2.00)
            var highKey = $"clv|h|{i}";
            forecasts.Add(new ForecastObservation
            {
                PredictionRunId = runId,
                FixtureKey = highKey,
                Market = PredictionMarket.Over25Goals,
                PredictedOutcome = "Over 2.5",
                CalibratedProbability = 0.75,
                OutcomeOccurred = i % 2 == 0
            });
            oddsLookup[ThresholdTuningService.BuildForecastOddsKey(runId, highKey, "Over2.5Goals", "Over 2.5")] =
                new ThresholdTuningService.ForecastOddsPair(PublishDecimalOdds: 1.90, CloseDecimalOdds: 2.00);

            // Mid threshold picks: identical ROI (0%), great CLV (+10% -> publish 2.20 vs close 2.00)
            var midKey = $"clv|m|{i}";
            forecasts.Add(new ForecastObservation
            {
                PredictionRunId = runId,
                FixtureKey = midKey,
                Market = PredictionMarket.Over25Goals,
                PredictedOutcome = "Over 2.5",
                CalibratedProbability = 0.60,
                OutcomeOccurred = i % 2 == 0
            });
            oddsLookup[ThresholdTuningService.BuildForecastOddsKey(runId, midKey, "Over2.5Goals", "Over 2.5")] =
                new ThresholdTuningService.ForecastOddsPair(PublishDecimalOdds: 2.00, CloseDecimalOdds: 1.80);
        }

        var passed = ThresholdTuningService.PassesEconomicNonDegradationGuardrail(
            forecasts,
            fallbackThreshold: 0.58,
            candidateThreshold: 0.70,
            oddsLookup);

        Assert.False(passed);
    }

    private static ThresholdTuningService CreateService(ApplicationDbContext context)
    {
        return new ThresholdTuningService(
            context,
            Options.Create(new PredictionSettings
            {
                BttsScoreThreshold = 0.55,
                OverTwoGoalsStrongThreshold = 0.58,
                UnderTwoGoalsStrongThreshold = 0.58,
                DrawStrongThreshold = 0.30,
                HomeWinStrong = 0.68,
                AwayWinStrong = 0.70
            }));
    }

    private static void SeedForecasts(
        ApplicationDbContext context,
        DateTime now,
        PredictionMarket market,
        int count,
        double calibratedProbability,
        bool occurred,
        string prefix)
    {
        for (var index = 0; index < count; index++)
        {
            var fixtureKickoff = now.AddDays(-index).Date.AddHours(18);
            context.ForecastObservations.Add(new ForecastObservation
            {
                Date = fixtureKickoff.ToString("dd-MM-yyyy"),
                Time = "18:00",
                MatchLocalDate = DateOnly.FromDateTime(fixtureKickoff),
                MatchLocalTime = new TimeOnly(18, 0),
                MatchDateTime = fixtureKickoff,
                FixtureKey = $"league|{prefix.ToLowerInvariant()}|{index}",
                League = "League",
                HomeTeam = $"{prefix}Home{index}",
                AwayTeam = $"{prefix}Away{index}",
                Market = market,
                PredictedOutcome = market switch
                {
                    PredictionMarket.BothTeamsScore => "BTTS",
                    PredictionMarket.Draw => "Draw",
                    _ => "Outcome"
                },
                RawProbability = Math.Max(0.05, calibratedProbability - 0.02),
                CalibratedProbability = calibratedProbability,
                OutcomeOccurred = occurred,
                IsSettled = true,
                CreatedAt = fixtureKickoff.AddHours(-2),
                SettledAt = fixtureKickoff.AddHours(2)
            });
        }
    }
}
