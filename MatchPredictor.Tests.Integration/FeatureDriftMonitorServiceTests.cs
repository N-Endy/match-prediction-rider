using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class FeatureDriftMonitorServiceTests
{
    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;

        return new ApplicationDbContext(options);
    }

    [Fact]
    public async Task ComputeDriftReportAsync_EmptyDatabase_ReturnsEmptyResults()
    {
        await using var context = CreateContext();
        var service = new FeatureDriftMonitorService(context, NullLogger<FeatureDriftMonitorService>.Instance);

        var report = await service.ComputeDriftReportAsync(referenceWindowDays: 90, currentWindowDays: 30);

        Assert.NotNull(report);
        Assert.Empty(report.FeatureResults);
        Assert.False(report.HasSignificantDrift);
        Assert.Equal(0, report.ReferenceSnapshotCount);
        Assert.Equal(0, report.CurrentSnapshotCount);
    }

    [Fact]
    public async Task ComputeDriftReportAsync_WithShiftedDistributions_DetectsDrift()
    {
        await using var context = CreateContext();
        var now = DateTime.UtcNow;

        // Seed 30 reference snapshots (45 days ago) with lower xG
        for (var i = 0; i < 30; i++)
        {
            context.FixtureFeatureSnapshots.Add(new FixtureFeatureSnapshot
            {
                FixtureKey = $"fixture-ref-{i}",
                CapturedAtUtc = now.AddDays(-45).AddHours(i),
                HomeExpectedGoalsFor = 1.1 + (i % 3) * 0.1,
                AwayExpectedGoalsFor = 0.9 + (i % 3) * 0.1,
                HomeFormGoalsForPerMatch = 1.0,
                AwayFormGoalsForPerMatch = 0.8,
                HomeFormGoalsAgainstPerMatch = 1.0,
                AwayFormGoalsAgainstPerMatch = 1.1,
                HomeRestDays = 7,
                AwayRestDays = 7
            });
        }

        // Seed 30 current snapshots (5 days ago) with significantly higher xG
        for (var i = 0; i < 30; i++)
        {
            context.FixtureFeatureSnapshots.Add(new FixtureFeatureSnapshot
            {
                FixtureKey = $"fixture-cur-{i}",
                CapturedAtUtc = now.AddDays(-5).AddHours(i),
                HomeExpectedGoalsFor = 2.8 + (i % 3) * 0.2,
                AwayExpectedGoalsFor = 2.5 + (i % 3) * 0.2,
                HomeFormGoalsForPerMatch = 2.5,
                AwayFormGoalsForPerMatch = 2.2,
                HomeFormGoalsAgainstPerMatch = 1.3,
                AwayFormGoalsAgainstPerMatch = 1.4,
                HomeRestDays = 3,
                AwayRestDays = 3
            });
        }

        await context.SaveChangesAsync();

        var service = new FeatureDriftMonitorService(context, NullLogger<FeatureDriftMonitorService>.Instance);
        var report = await service.ComputeDriftReportAsync(referenceWindowDays: 90, currentWindowDays: 30);

        Assert.NotNull(report);
        Assert.NotEmpty(report.FeatureResults);
        Assert.Equal(30, report.ReferenceSnapshotCount);
        Assert.Equal(30, report.CurrentSnapshotCount);

        var homeXgResult = report.FeatureResults.FirstOrDefault(r => r.FeatureName == "HomeExpectedGoalsFor");
        Assert.NotNull(homeXgResult);
        Assert.True(homeXgResult.WassersteinDistance > 0.5);
    }

    [Fact]
    public async Task RunNightlyDriftCheckAsync_PersistsSnapshotAndTriggersChallengerRetrain_WhenSignificantDriftDetected()
    {
        await using var context = CreateContext();
        var now = DateTime.UtcNow;

        for (var i = 0; i < 30; i++)
        {
            context.FixtureFeatureSnapshots.Add(new FixtureFeatureSnapshot
            {
                FixtureKey = $"ref-{i}",
                CapturedAtUtc = now.AddDays(-60).AddHours(i),
                HomeExpectedGoalsFor = 1.0 + (i % 5) * 0.1
            });
            context.FixtureFeatureSnapshots.Add(new FixtureFeatureSnapshot
            {
                FixtureKey = $"cur-{i}",
                CapturedAtUtc = now.AddDays(-3).AddHours(i),
                HomeExpectedGoalsFor = 3.2 + (i % 5) * 0.1
            });
        }
        await context.SaveChangesAsync();

        var stubMlService = new StubMarketPredictionModelService();
        var service = new FeatureDriftMonitorService(
            context,
            NullLogger<FeatureDriftMonitorService>.Instance,
            stubMlService);

        var report = await service.RunNightlyDriftCheckAsync();

        Assert.True(report.HasSignificantDrift);
        Assert.Equal(1, stubMlService.ChallengerTrainCalls);

        var savedSnapshot = await context.FeatureDriftSnapshots.SingleAsync();
        Assert.True(savedSnapshot.HasSignificantDrift);
        Assert.True(savedSnapshot.TriggeredChallengerRetrain);
        Assert.Equal("HomeExpectedGoalsFor", savedSnapshot.TopDriftedFeature);

        var log = await context.ScrapingLogs.SingleAsync(l => l.EventName == ScrapingEventNames.FeatureDrift);
        Assert.Equal("Warning", log.Status);
    }

    private sealed class StubMarketPredictionModelService : IMarketPredictionModelService
    {
        public int ChallengerTrainCalls { get; private set; }

        public double? TryPredict(MatchData match, PredictionMarket market, double calculatorProbability, double? statisticalProbability, double? bookmakerProbability) => null;
        public double? TryPredictChallenger(MatchData match, PredictionMarket market, double calculatorProbability, double? statisticalProbability, double? bookmakerProbability) => null;
        public Task RebuildProfilesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task TrainChallengerProfilesAsync(CancellationToken cancellationToken = default)
        {
            ChallengerTrainCalls++;
            return Task.CompletedTask;
        }
        public Task LogShadowPredictionAsync(int predictionId, string fixtureKey, PredictionMarket market, string predictedOutcome, double championProbability, double challengerProbability, CancellationToken ct = default) => Task.CompletedTask;
        public Task EvaluateAndSettleShadowPredictionsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
