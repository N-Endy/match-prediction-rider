using System.Text.Json;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class BookmakerShrinkageTuningServiceTests
{
    private static ApplicationDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options;
        return new ApplicationDbContext(options);
    }

    [Fact]
    public async Task RebuildProfilesAsync_PromotesShrinkage_WhenHighDivergenceIsOverconfidentVsBookmaker()
    {
        await using var context = CreateContext();
        var random = new Random(20261201);

        for (var i = 0; i < 160; i++)
        {
            var bookmakerProb = 0.45;
            // Model diverges +25pp above sharp bookmaker, but true probability matches bookmaker
            var modelProb = 0.70;
            var outcome = random.NextDouble() < bookmakerProb;

            context.ForecastObservations.Add(new ForecastObservation
            {
                Market = PredictionMarket.Over25Goals,
                FixtureKey = $"shrink-{i}",
                MatchLocalDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-60).AddHours(i * 4)),
                PredictedOutcome = "Over 2.5",
                RawProbability = modelProb,
                CorrectedProbability = modelProb,
                CalibratedProbability = modelProb,
                OutcomeOccurred = outcome,
                IsSettled = true,
                IsCurrentRevision = true,
                SettledAt = DateTime.UtcNow.AddDays(-60).AddHours(i * 4),
                CreatedAt = DateTime.UtcNow.AddDays(-60).AddHours(i * 4 - 2),
                FeatureContributionsJson = JsonSerializer.Serialize(new
                {
                    bookmakerSignal = new { over25 = bookmakerProb }
                })
            });
        }

        await context.SaveChangesAsync();

        var service = new BookmakerShrinkageTuningService(context, NullLogger<BookmakerShrinkageTuningService>.Instance);
        await service.RebuildProfilesAsync();

        var profile = await context.DisagreementShrinkageProfiles
            .SingleAsync(p => p.Market == PredictionMarket.Over25Goals);

        Assert.True(profile.IsPromoted);
        Assert.True(profile.ShrinkageAlpha > 0.0);
        Assert.True(profile.CandidateHoldoutBrier < profile.BaselineHoldoutBrier);

        var shrunk = service.ApplyShrinkage(
            PredictionMarket.Over25Goals,
            calibratedProbability: 0.70,
            bookmakerProbability: 0.45,
            hasSignificantDrift: false,
            out var applied);

        Assert.True(applied);
        Assert.InRange(shrunk, 0.45, 0.70);

        // Aligned pick within 10pp should NOT be shrunk when drift is inactive
        var unshrunk = service.ApplyShrinkage(
            PredictionMarket.Over25Goals,
            calibratedProbability: 0.52,
            bookmakerProbability: 0.48,
            hasSignificantDrift: false,
            out var alignedApplied);

        Assert.False(alignedApplied);
        Assert.Equal(0.52, unshrunk, 6);
    }

    [Fact]
    public async Task ApplyShrinkage_PrefersLeagueTierProfile_AndFallsBackToGlobal()
    {
        await using var context = CreateContext();
        context.DisagreementShrinkageProfiles.AddRange(
            new DisagreementShrinkageProfile
            {
                Market = PredictionMarket.Over25Goals,
                LeagueTier = "Global",
                ShrinkageAlpha = 0.10,
                DivergenceThreshold = 0.10,
                DriftBonusAlpha = 0.0,
                IsPromoted = true
            },
            new DisagreementShrinkageProfile
            {
                Market = PredictionMarket.Over25Goals,
                LeagueTier = "TopTier",
                ShrinkageAlpha = 0.35,
                DivergenceThreshold = 0.10,
                DriftBonusAlpha = 0.0,
                IsPromoted = true
            });
        await context.SaveChangesAsync();

        var service = new BookmakerShrinkageTuningService(context, NullLogger<BookmakerShrinkageTuningService>.Instance);

        var topTierProb = service.ApplyShrinkage(
            PredictionMarket.Over25Goals,
            calibratedProbability: 0.72,
            bookmakerProbability: 0.45,
            hasSignificantDrift: false,
            out var topTierApplied,
            league: "England - Premier League");

        var secondaryProb = service.ApplyShrinkage(
            PredictionMarket.Over25Goals,
            calibratedProbability: 0.72,
            bookmakerProbability: 0.45,
            hasSignificantDrift: false,
            out var secondaryApplied,
            league: "Belgium - First Division A");

        Assert.True(topTierApplied);
        Assert.True(secondaryApplied);
        // Stronger alpha (0.35) pulls TopTier closer to bookmaker (0.45) than Global fallback (0.10).
        Assert.True(topTierProb < secondaryProb);
    }
}
