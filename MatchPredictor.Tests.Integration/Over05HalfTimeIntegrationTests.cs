using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Repositories;
using MatchPredictor.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class Over05HalfTimeIntegrationTests
{
    private static ApplicationDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"over05ht-tests-{Guid.NewGuid():N}")
            .Options;
        return new ApplicationDbContext(options);
    }

    [Fact]
    public async Task MarketPublishReadinessService_Requires150SamplesAcross10DaysAndGoodMetricsBeforeAutoPromoting()
    {
        await using var db = CreateDbContext();
        var service = new MarketPublishReadinessService(
            db,
            Options.Create(new PredictionSettings { Over05HalfTimePublishMode = "Auto" }));

        var nowUtc = DateTime.UtcNow;
        var baseDate = DateOnly.FromDateTime(nowUtc).AddDays(-20);

        // Seed 150 well-calibrated observations across ONLY 3 distinct days -> must stay Shadow!
        // Bucket 0.80: 100 picks (80 hits = 80.0% actual -> 0 ECE); Bucket 0.50: 50 picks (25 hits = 50.0% actual -> 0 ECE)
        for (var i = 0; i < 150; i++)
        {
            var isHighConfidence = i < 100;
            var prob = isHighConfidence ? 0.80 : 0.50;
            var occurred = isHighConfidence ? (i % 5 != 0) : (i % 2 == 0);
            db.ForecastObservations.Add(new ForecastObservation
            {
                FixtureKey = $"f-3day-{i}",
                MatchLocalDate = baseDate.AddDays(i % 3),
                MatchDateTime = nowUtc.AddDays(-(18 - (i % 3))),
                League = "Premier League",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                Market = PredictionMarket.Over05HalfTime,
                PredictedOutcome = "Over 0.5 HT",
                RawProbability = prob,
                CorrectedProbability = prob,
                CalibratedProbability = prob,
                IsSettled = true,
                OutcomeOccurred = occurred,
                ActualScore = occurred ? "2:1" : "0:0",
                HalfTimeScore = occurred ? "1:0" : "0:0",
                ActualOutcome = occurred ? "Over 0.5 HT" : "Under 0.5 HT",
                CreatedAt = nowUtc.AddDays(-(18 - (i % 3))),
                SettledAt = nowUtc.AddDays(-(18 - (i % 3)))
            });
        }
        await db.SaveChangesAsync();

        var tooFewDaysResult = await service.EvaluateAndPersistOver05HalfTimeAsync();
        Assert.False(tooFewDaysResult.IsPromoted);
        Assert.False(service.IsOver05HalfTimePublishingEnabled());
        Assert.Contains("days 3/10", tooFewDaysResult.Reason);

        // Spread the same 150 observations across 15 distinct calendar days -> must Auto-Promote!
        var stored = await db.ForecastObservations.ToListAsync();
        for (var i = 0; i < stored.Count; i++)
        {
            stored[i].MatchLocalDate = baseDate.AddDays(i % 15);
            stored[i].MatchDateTime = nowUtc.AddDays(-(18 - (i % 15)));
            stored[i].CreatedAt = nowUtc.AddDays(-(18 - (i % 15)));
        }
        await db.SaveChangesAsync();

        var promotedResult = await service.EvaluateAndPersistOver05HalfTimeAsync();
        Assert.True(promotedResult.IsPromoted);
        Assert.True(promotedResult.IsPublishingActive);
        Assert.True(service.IsOver05HalfTimePublishingEnabled());
        Assert.Equal("Live (Auto-Promoted)", promotedResult.EffectiveBadge);
    }

    [Fact]
    public async Task MarketPublishReadinessService_TripsCircuitBreakerWhenTrailing7DayCoverageDropsBelow65Percent()
    {
        await using var db = CreateDbContext();
        var service = new MarketPublishReadinessService(
            db,
            Options.Create(new PredictionSettings { Over05HalfTimePublishMode = "Auto" }));

        var nowUtc = DateTime.UtcNow;
        db.MarketPublishGateStates.Add(new MarketPublishGateState
        {
            Market = PredictionMarket.Over05HalfTime,
            IsPromoted = true,
            PromotedAtUtc = nowUtc.AddDays(-10)
        });

        // 25 finished observations in trailing 7 days, only 10 settled (40% HT coverage < 65%)
        for (var i = 0; i < 25; i++)
        {
            var settled = i < 10;
            db.ForecastObservations.Add(new ForecastObservation
            {
                FixtureKey = $"f-7d-{i}",
                MatchLocalDate = DateOnly.FromDateTime(nowUtc).AddDays(-2),
                MatchDateTime = nowUtc.AddDays(-2),
                League = "La Liga",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                Market = PredictionMarket.Over05HalfTime,
                PredictedOutcome = "Over 0.5 HT",
                RawProbability = 0.78,
                CorrectedProbability = 0.78,
                CalibratedProbability = 0.78,
                IsSettled = settled,
                OutcomeOccurred = settled ? true : null,
                ActualScore = "2:1",
                HalfTimeScore = settled ? "1:0" : null,
                ActualOutcome = settled ? "Over 0.5 HT" : null,
                IsLive = false,
                CreatedAt = nowUtc.AddDays(-2),
                SettledAt = settled ? nowUtc.AddDays(-2) : null
            });
        }
        await db.SaveChangesAsync();

        var pausedResult = await service.EvaluateAndPersistOver05HalfTimeAsync();
        Assert.False(pausedResult.IsPromoted);
        Assert.True(pausedResult.IsPausedForLowCoverage);
        Assert.False(service.IsOver05HalfTimePublishingEnabled());
        Assert.Equal("Paused (Low HT Coverage)", pausedResult.EffectiveBadge);
    }

    [Fact]
    public async Task MarketPublishReadinessService_ComputesHalfTimeCoverageAgainstFullTimeSettledFixturesOnly()
    {
        await using var db = CreateDbContext();
        var service = new MarketPublishReadinessService(
            db,
            Options.Create(new PredictionSettings { Over05HalfTimePublishMode = "Auto" }));

        var nowUtc = DateTime.UtcNow;
        var baseDate = DateOnly.FromDateTime(nowUtc).AddDays(-18);

        // 150 well-calibrated HT-settled observations across 15 days
        for (var i = 0; i < 150; i++)
        {
            var isHighConfidence = i < 100;
            var prob = isHighConfidence ? 0.80 : 0.50;
            var occurred = isHighConfidence ? (i % 5 != 0) : (i % 2 == 0);
            db.ForecastObservations.Add(new ForecastObservation
            {
                FixtureKey = $"ft-ht-{i}",
                MatchLocalDate = baseDate.AddDays(i % 15),
                MatchDateTime = nowUtc.AddDays(-(16 - (i % 15))),
                League = "Premier League",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                Market = PredictionMarket.Over05HalfTime,
                PredictedOutcome = "Over 0.5 HT",
                RawProbability = prob,
                CorrectedProbability = prob,
                CalibratedProbability = prob,
                IsSettled = true,
                OutcomeOccurred = occurred,
                ActualScore = occurred ? "2:1" : "0:0",
                HalfTimeScore = occurred ? "1:0" : "0:0",
                ActualOutcome = occurred ? "Over 0.5 HT" : "Under 0.5 HT",
                CreatedAt = nowUtc.AddDays(-(16 - (i % 15))),
                SettledAt = nowUtc.AddDays(-(16 - (i % 15)))
            });
        }

        // 5 FT-settled fixtures that missed HalfTimeScore (should count in denominator -> 150/155 = 96.8%)
        for (var i = 0; i < 5; i++)
        {
            db.ForecastObservations.Add(new ForecastObservation
            {
                FixtureKey = $"ft-only-{i}",
                MatchLocalDate = baseDate.AddDays(i),
                MatchDateTime = nowUtc.AddDays(-(10 - i)),
                League = "Serie A",
                HomeTeam = $"FtHome{i}",
                AwayTeam = $"FtAway{i}",
                Market = PredictionMarket.Over05HalfTime,
                PredictedOutcome = "Over 0.5 HT",
                CalibratedProbability = 0.76,
                IsSettled = false,
                OutcomeOccurred = null,
                ActualScore = "2:0",
                HalfTimeScore = null,
                IsLive = false,
                CreatedAt = nowUtc.AddDays(-(10 - i))
            });
        }

        // 60 past-date unmatched/postponed fixtures with NO full-time score at all (must NOT drag HT coverage down)
        for (var i = 0; i < 60; i++)
        {
            db.ForecastObservations.Add(new ForecastObservation
            {
                FixtureKey = $"unmatched-{i}",
                MatchLocalDate = baseDate.AddDays(i % 10),
                MatchDateTime = nowUtc.AddDays(-(14 - (i % 10))),
                League = "Regional Division",
                HomeTeam = $"UnmHome{i}",
                AwayTeam = $"UnmAway{i}",
                Market = PredictionMarket.Over05HalfTime,
                PredictedOutcome = "Over 0.5 HT",
                CalibratedProbability = 0.72,
                IsSettled = false,
                OutcomeOccurred = null,
                ActualScore = null,
                HalfTimeScore = null,
                IsLive = false,
                CreatedAt = nowUtc.AddDays(-(14 - (i % 10)))
            });
        }

        await db.SaveChangesAsync();

        var result = await service.EvaluateAndPersistOver05HalfTimeAsync();

        Assert.True(result.IsPromoted, result.Reason);
        Assert.InRange(result.SettlementCoverageRate, 0.96, 0.97);
    }

    [Fact]
    public async Task MarketPublishReadinessService_IgnoresLegacyZeroSignalOneESixArtifacts()
    {
        await using var db = CreateDbContext();
        var service = new MarketPublishReadinessService(
            db,
            Options.Create(new PredictionSettings { Over05HalfTimePublishMode = "Auto" }));

        var nowUtc = DateTime.UtcNow;
        var baseDate = DateOnly.FromDateTime(nowUtc).AddDays(-18);

        // 150 well-calibrated observations across 15 days whose Brier barely beats baseline
        for (var i = 0; i < 150; i++)
        {
            var isHighConfidence = i < 100;
            var prob = isHighConfidence ? 0.78 : 0.68;
            var occurred = isHighConfidence ? (i % 5 != 0) : (i % 3 != 0);
            db.ForecastObservations.Add(new ForecastObservation
            {
                FixtureKey = $"valid-{i}",
                MatchLocalDate = baseDate.AddDays(i % 15),
                MatchDateTime = nowUtc.AddDays(-(16 - (i % 15))),
                League = "Premier League",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                Market = PredictionMarket.Over05HalfTime,
                PredictedOutcome = "Over 0.5 HT",
                RawProbability = prob,
                CorrectedProbability = prob,
                CalibratedProbability = prob,
                IsSettled = true,
                OutcomeOccurred = occurred,
                ActualScore = occurred ? "2:1" : "0:0",
                HalfTimeScore = occurred ? "1:0" : "0:0",
                ActualOutcome = occurred ? "Over 0.5 HT" : "Under 0.5 HT",
                CreatedAt = nowUtc.AddDays(-(16 - (i % 15))),
                SettledAt = nowUtc.AddDays(-(16 - (i % 15)))
            });
        }

        // 3 legacy zero-signal 1e-6 bug rows that all hit (would add ~2.9 Brier error and block promotion if included)
        for (var i = 0; i < 3; i++)
        {
            db.ForecastObservations.Add(new ForecastObservation
            {
                FixtureKey = $"zero-signal-{i}",
                MatchLocalDate = baseDate.AddDays(i),
                MatchDateTime = nowUtc.AddDays(-(12 - i)),
                League = "Women's League",
                HomeTeam = $"ZeroHome{i}",
                AwayTeam = $"ZeroAway{i}",
                Market = PredictionMarket.Over05HalfTime,
                PredictedOutcome = "Over 0.5 HT",
                RawProbability = 1e-6,
                CorrectedProbability = 1e-6,
                CalibratedProbability = 0.02,
                IsSettled = true,
                OutcomeOccurred = true,
                ActualScore = "4:1",
                HalfTimeScore = "2:0",
                ActualOutcome = "Over 0.5 HT",
                CreatedAt = nowUtc.AddDays(-(12 - i)),
                SettledAt = nowUtc.AddDays(-(12 - i))
            });
        }

        await db.SaveChangesAsync();

        var result = await service.EvaluateAndPersistOver05HalfTimeAsync();

        Assert.True(result.IsPromoted, result.Reason);
        Assert.Equal(150, result.SettledSampleCount);
        Assert.True(result.ShadowBrierScore < result.BaselineBrierScore);
    }

    [Fact]
    public async Task StatisticalSignalProvider_ProducesPointInTimeFirstHalfSignalFromHistoricalHalfTimeScores()
    {
        StatisticalSignalProvider.ClearCache();
        await using var db = CreateDbContext();

        var kickoffUtc = new DateTime(2026, 12, 6, 15, 0, 0, DateTimeKind.Utc);
        var teams = new[] { "FastStart FC", "SlowBurn FC", "MidTempo FC", "OpenPlay FC" };

        // Seed 60 finished FT + HT historical matches strictly before kickoff
        var matchIndex = 0;
        for (var round = 0; round < 5; round++)
        {
            for (var i = 0; i < teams.Length; i++)
            {
                for (var j = 0; j < teams.Length; j++)
                {
                    if (i == j) continue;
                    matchIndex++;
                    var matchTime = kickoffUtc.AddDays(-(60 - (matchIndex % 50)));
                    var isFast = teams[i] == "FastStart FC" || teams[j] == "FastStart FC";
                    var htScore = isFast ? "2:1" : "0:0";
                    var ftScore = isFast ? "2:1" : "2:1";

                    db.MatchScores.Add(new MatchScore
                    {
                        League = "Test League",
                        HomeTeam = teams[i],
                        AwayTeam = teams[j],
                        Score = ftScore,
                        RegularTimeScore = ftScore,
                        MatchTime = matchTime,
                        MatchLocalDate = DateOnly.FromDateTime(matchTime),
                        IsLive = false
                    });

                    db.SofaScoreMatchScores.Add(new SofaScoreMatchScore
                    {
                        League = "Test League",
                        HomeTeam = teams[i],
                        AwayTeam = teams[j],
                        Score = ftScore,
                        RegularTimeScore = ftScore,
                        HalfTimeScore = htScore,
                        MatchTime = matchTime,
                        MatchLocalDate = DateOnly.FromDateTime(matchTime),
                        IsLive = false
                    });
                }
            }
        }
        await db.SaveChangesAsync();

        var provider = new StatisticalSignalProvider(db);
        var fastMatch = new MatchData
        {
            League = "Test League",
            HomeTeam = "FastStart FC",
            AwayTeam = "OpenPlay FC",
            MatchDateTime = kickoffUtc
        };
        var slowMatch = new MatchData
        {
            League = "Test League",
            HomeTeam = "SlowBurn FC",
            AwayTeam = "MidTempo FC",
            MatchDateTime = kickoffUtc
        };

        var signals = provider.BuildSignals([fastMatch, slowMatch]);
        var fastSignal = signals.GetSignal(fastMatch);
        var slowSignal = signals.GetSignal(slowMatch);

        Assert.NotNull(fastSignal);
        Assert.NotNull(slowSignal);
        Assert.True(fastSignal!.Over05HalfTime > slowSignal!.Over05HalfTime,
            $"Expected fast-starting 1H team ({fastSignal.Over05HalfTime:F3}) to exceed slow-starting team ({slowSignal.Over05HalfTime:F3}) despite identical FT scores.");
    }

    [Fact]
    public async Task PredictionQueries_ExcludesUnsettledOver05HtFromRecentResultsUntilHalfTimeScoreExists()
    {
        await using var db = CreateDbContext();
        var todayLocal = DateOnly.FromDateTime(DateTime.UtcNow);

        db.Predictions.AddRange(
            new Prediction
            {
                Date = todayLocal.ToString("dd-MM-yyyy"),
                Time = "14:00",
                MatchLocalDate = todayLocal,
                FixtureKey = "settled-ht",
                League = "Premier League",
                HomeTeam = "Team A",
                AwayTeam = "Team B",
                PredictionCategory = "Over0.5HT",
                PredictedOutcome = "Over 0.5 HT",
                ActualScore = "2:1",
                HalfTimeScore = "1:0",
                ActualOutcome = "Over 0.5 HT",
                WasPublished = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid()
            },
            new Prediction
            {
                Date = todayLocal.ToString("dd-MM-yyyy"),
                Time = "16:00",
                MatchLocalDate = todayLocal,
                FixtureKey = "missing-ht-ft-only",
                League = "Premier League",
                HomeTeam = "Team C",
                AwayTeam = "Team D",
                PredictionCategory = "Over0.5HT",
                PredictedOutcome = "Over 0.5 HT",
                ActualScore = "2:1",
                HalfTimeScore = null,
                ActualOutcome = null,
                WasPublished = true,
                IsCurrentRevision = true,
                PredictionRunId = Guid.NewGuid()
            });
        await db.SaveChangesAsync();

        var queries = new PredictionQueries(db);
        var settled = await queries.GetRecentSettledPublishedAsync(7);

        Assert.Single(settled);
        Assert.Equal("settled-ht", settled[0].FixtureKey);
    }
}
