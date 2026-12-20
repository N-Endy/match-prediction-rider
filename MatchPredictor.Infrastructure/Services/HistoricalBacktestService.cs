using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Statistics.Backtesting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Infrastructure.Services;

public sealed class HistoricalBacktestService : IHistoricalBacktestService
{
    private const int LookbackDays = 90;

    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<HistoricalBacktestService> _logger;
    private readonly double _minimumEdge;

    public HistoricalBacktestService(
        ApplicationDbContext dbContext,
        ILogger<HistoricalBacktestService> logger,
        IOptions<PredictionSettings>? predictionOptions = null)
    {
        _dbContext = dbContext;
        _logger = logger;
        _minimumEdge = predictionOptions?.Value.ValueBetMinimumEdge ?? 0.03;
    }

    public async Task RunNightlyBacktestAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = DateTime.UtcNow.AddDays(-LookbackDays);
        var forecasts = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(forecast =>
                forecast.IsSettled &&
                forecast.OutcomeOccurred != null &&
                forecast.IsPublished &&
                (forecast.SettledAt ?? forecast.CreatedAt) >= cutoff)
            .ToListAsync(cancellationToken);

        var pointInTime = PointInTimeBacktestingSelector.SelectForecasts(forecasts);
        if (pointInTime.Count < 30)
        {
            _logger.LogInformation(
                "Skipping historical backtest — only {Count} settled published forecasts in the lookback window.",
                pointInTime.Count);
            return;
        }

        var fixtureKeys = pointInTime
            .Select(forecast => forecast.FixtureKey)
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var marketSnapshots = fixtureKeys.Count == 0
            ? []
            : await _dbContext.MarketOddsSnapshots
                .AsNoTracking()
                .Where(snapshot => fixtureKeys.Contains(snapshot.FixtureKey))
                .ToListAsync(cancellationToken);
        var marketSnapshotsByFixture = marketSnapshots
            .GroupBy(snapshot => snapshot.FixtureKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderBy(snapshot => snapshot.CapturedAtUtc).ToList(), StringComparer.OrdinalIgnoreCase);

        var predictionOddsSnapshots = fixtureKeys.Count == 0
            ? []
            : await (from s in _dbContext.PredictionOddsSnapshots.AsNoTracking()
                     where s.DecimalOdds > 1.0 &&
                           (s.SnapshotKind == PredictionOddsSnapshotKind.Publish || s.SnapshotKind == PredictionOddsSnapshotKind.Close)
                     join p in _dbContext.Predictions.AsNoTracking() on s.PredictionId equals p.Id
                     where fixtureKeys.Contains(p.FixtureKey)
                     select new
                     {
                         p.PredictionRunId,
                         p.FixtureKey,
                         p.PredictionCategory,
                         p.PredictedOutcome,
                         s.SnapshotKind,
                         s.DecimalOdds,
                         s.ImpliedProbability,
                         s.CapturedAtUtc
                     })
                     .ToListAsync(cancellationToken);

        var publishOddsByRun = predictionOddsSnapshots
            .Where(s => s.SnapshotKind == PredictionOddsSnapshotKind.Publish)
            .GroupBy(s => BuildForecastOddsKey(s.PredictionRunId, s.FixtureKey, s.PredictionCategory, s.PredictedOutcome), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.CapturedAtUtc).First(), StringComparer.OrdinalIgnoreCase);

        var publishOddsByFixtureMarket = predictionOddsSnapshots
            .Where(s => s.SnapshotKind == PredictionOddsSnapshotKind.Publish)
            .GroupBy(s => BuildFixtureMarketOddsKey(s.FixtureKey, s.PredictionCategory, s.PredictedOutcome), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.CapturedAtUtc).First(), StringComparer.OrdinalIgnoreCase);

        var closeOddsByRun = predictionOddsSnapshots
            .Where(s => s.SnapshotKind == PredictionOddsSnapshotKind.Close)
            .GroupBy(s => BuildForecastOddsKey(s.PredictionRunId, s.FixtureKey, s.PredictionCategory, s.PredictedOutcome), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CapturedAtUtc).First(), StringComparer.OrdinalIgnoreCase);

        var closeOddsByFixtureMarket = predictionOddsSnapshots
            .Where(s => s.SnapshotKind == PredictionOddsSnapshotKind.Close)
            .GroupBy(s => BuildFixtureMarketOddsKey(s.FixtureKey, s.PredictionCategory, s.PredictedOutcome), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CapturedAtUtc).First(), StringComparer.OrdinalIgnoreCase);

        var samples = pointInTime
            .Select(forecast =>
            {
                marketSnapshotsByFixture.TryGetValue(forecast.FixtureKey, out var snapshots);
                var orderedSnapshots = snapshots ?? [];
                var category = forecast.Market.ToCategory();
                var oddsKey = BuildForecastOddsKey(forecast.PredictionRunId, forecast.FixtureKey, category, forecast.PredictedOutcome);
                var siblingKey = BuildFixtureMarketOddsKey(forecast.FixtureKey, category, forecast.PredictedOutcome);

                if (!publishOddsByRun.TryGetValue(oddsKey, out var directPublishSnapshot))
                {
                    publishOddsByFixtureMarket.TryGetValue(siblingKey, out directPublishSnapshot);
                }

                if (!closeOddsByRun.TryGetValue(oddsKey, out var directCloseSnapshot))
                {
                    closeOddsByFixtureMarket.TryGetValue(siblingKey, out directCloseSnapshot);
                }

                var marketSnapshotsWithOdds = orderedSnapshots
                    .Select(snapshot => (Snapshot: snapshot, Odds: ResolveDecimalOdds(snapshot, forecast.Market, forecast.PredictedOutcome)))
                    .Where(item => item.Odds is > 1.0)
                    .ToList();

                double? publishOdds = null;
                DateTime? publishCapturedAtUtc = null;
                if (directPublishSnapshot is not null && directPublishSnapshot.DecimalOdds > 1.0)
                {
                    publishOdds = directPublishSnapshot.DecimalOdds;
                    publishCapturedAtUtc = directPublishSnapshot.CapturedAtUtc;
                }
                else if (marketSnapshotsWithOdds.Count > 0)
                {
                    var closestBeforePublish = marketSnapshotsWithOdds
                        .LastOrDefault(item => item.Snapshot.CapturedAtUtc <= forecast.CreatedAt);
                    var selected = closestBeforePublish.Snapshot is not null
                        ? closestBeforePublish
                        : marketSnapshotsWithOdds[0];
                    publishOdds = selected.Odds;
                    publishCapturedAtUtc = selected.Snapshot.CapturedAtUtc;
                }

                double? closeOdds = null;
                if (directCloseSnapshot is not null && directCloseSnapshot.DecimalOdds > 1.0)
                {
                    closeOdds = directCloseSnapshot.DecimalOdds;
                }
                else if (marketSnapshotsWithOdds.Count > 0)
                {
                    var latestMarket = marketSnapshotsWithOdds[^1];
                    if (!publishCapturedAtUtc.HasValue || latestMarket.Snapshot.CapturedAtUtc > publishCapturedAtUtc.Value)
                    {
                        closeOdds = latestMarket.Odds;
                    }
                }

                return new BacktestSample(
                    Probability: forecast.CalibratedProbability > 0 ? forecast.CalibratedProbability : forecast.RawProbability,
                    Outcome: forecast.OutcomeOccurred == true,
                    DecimalOdds: publishOdds,
                    CloseDecimalOdds: closeOdds,
                    DateUtc: forecast.MatchDateTime ?? forecast.SettledAt ?? forecast.CreatedAt,
                    FairMarketProbability: ResolveFairMarketProbability(
                        orderedSnapshots,
                        forecast.Market,
                        forecast.PredictedOutcome,
                        publishOdds,
                        directPublishSnapshot?.ImpliedProbability));
            })
            .ToList();

        var metrics = BacktestEvaluator.Evaluate(samples, betThreshold: 0.0);
        var stakeableSamples = samples
            .Where(sample =>
                sample.FairMarketProbability is double marketProbability &&
                BetPricingMath.MeetsMinimumEdge(sample.Probability, marketProbability, _minimumEdge))
            .ToList();
        var stakeableMetrics = stakeableSamples.Count == 0
            ? BacktestMetrics.Empty
            : BacktestEvaluator.Evaluate(stakeableSamples, betThreshold: 0.0);
        var summary = new HistoricalBacktestSummary
        {
            RunAtUtc = DateTime.UtcNow,
            SampleCount = metrics.SampleCount,
            BrierScore = metrics.Brier,
            ExpectedCalibrationError = metrics.Ece,
            LogLoss = metrics.LogLoss,
            FlatStakeRoiPercent = metrics.Roi * 100.0,
            AverageClvPercent = metrics.Clv * 100.0,
            StakeableBetCount = stakeableMetrics.BetCount,
            StakeableFlatStakeRoiPercent = stakeableMetrics.Roi * 100.0,
            StakeableAverageClvPercent = stakeableMetrics.Clv * 100.0,
            LookbackDays = LookbackDays
        };

        _dbContext.HistoricalBacktestSummaries.Add(summary);
        await _dbContext.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Historical backtest complete: {Samples} samples, Brier={Brier:F4}, ECE={Ece:F4}, ROI={Roi:F1}%, stakeable ROI={StakeableRoi:F1}% ({StakeableBets} bets).",
            summary.SampleCount,
            summary.BrierScore,
            summary.ExpectedCalibrationError,
            summary.FlatStakeRoiPercent,
            summary.StakeableFlatStakeRoiPercent,
            summary.StakeableBetCount);
    }

    private static string BuildForecastOddsKey(Guid runId, string fixtureKey, string category, string outcome) =>
        $"{runId}|{fixtureKey.Trim()}|{category.Trim()}|{outcome.Trim()}";

    private static string BuildFixtureMarketOddsKey(string fixtureKey, string category, string outcome) =>
        $"{fixtureKey.Trim()}|{category.Trim()}|{outcome.Trim()}";

    private static double? ResolveFairMarketProbability(
        IReadOnlyList<MarketOddsSnapshot> snapshots,
        PredictionMarket market,
        string? outcome,
        double? publishOdds,
        double? directImpliedProbability = null)
    {
        var isBttsNo = IsBttsNo(outcome);
        var fair = snapshots
            .Select(snapshot => market switch
            {
                PredictionMarket.HomeWin => snapshot.FairHomeWin,
                PredictionMarket.AwayWin => snapshot.FairAwayWin,
                PredictionMarket.Draw => snapshot.FairDraw,
                PredictionMarket.Over25Goals => snapshot.FairOver25,
                PredictionMarket.Under25Goals => snapshot.FairUnder25,
                PredictionMarket.BothTeamsScore => isBttsNo ? snapshot.FairBttsNo : snapshot.FairBttsYes,
                PredictionMarket.DoubleChance => ResolveDoubleChanceFairProbability(snapshot, outcome),
                PredictionMarket.Over05HalfTime => snapshot.FairOver05Ht,
                PredictionMarket.Over15Goals => null,
                _ => null
            })
            .FirstOrDefault(probability => probability is > 0 and < 1);

        if (fair is > 0)
        {
            return fair;
        }

        if (directImpliedProbability is > 0 and < 1)
        {
            return directImpliedProbability;
        }

        return publishOdds is > 1.0 ? 1.0 / publishOdds.Value : null;
    }

    private static double? ResolveDoubleChanceFairProbability(MarketOddsSnapshot snapshot, string? outcome)
    {
        var norm = (outcome ?? string.Empty).Trim().ToLowerInvariant();
        if (norm is "1x" or "1/x")
        {
            if (snapshot.FairHomeWin is > 0 and < 1 && snapshot.FairDraw is > 0 and < 1)
            {
                var sum = snapshot.FairHomeWin.Value + snapshot.FairDraw.Value;
                return sum is > 0 and < 1 ? sum : null;
            }
        }
        else if (norm is "x2" or "x/2")
        {
            if (snapshot.FairDraw is > 0 and < 1 && snapshot.FairAwayWin is > 0 and < 1)
            {
                var sum = snapshot.FairDraw.Value + snapshot.FairAwayWin.Value;
                return sum is > 0 and < 1 ? sum : null;
            }
        }
        else if (norm is "12" or "1/2")
        {
            if (snapshot.FairHomeWin is > 0 and < 1 && snapshot.FairAwayWin is > 0 and < 1)
            {
                var sum = snapshot.FairHomeWin.Value + snapshot.FairAwayWin.Value;
                return sum is > 0 and < 1 ? sum : null;
            }
        }

        return null;
    }

    private static double? ResolveDecimalOdds(MarketOddsSnapshot snapshot, PredictionMarket market, string? outcome)
    {
        var isBttsNo = IsBttsNo(outcome);
        return market switch
        {
            PredictionMarket.HomeWin => snapshot.HomeWinOdds,
            PredictionMarket.AwayWin => snapshot.AwayWinOdds,
            PredictionMarket.Draw => snapshot.DrawOdds,
            PredictionMarket.Over25Goals => snapshot.Over25Odds,
            PredictionMarket.Under25Goals => snapshot.Under25Odds,
            PredictionMarket.BothTeamsScore => isBttsNo ? snapshot.BttsNoOdds : snapshot.BttsYesOdds,
            PredictionMarket.DoubleChance => ResolveDoubleChanceOdds(snapshot, outcome),
            PredictionMarket.Over05HalfTime => snapshot.Over05HtOdds,
            _ => null
        };
    }

    private static double? ResolveDoubleChanceOdds(MarketOddsSnapshot snapshot, string? outcome)
    {
        var norm = (outcome ?? string.Empty).Trim().ToLowerInvariant();
        double? o1 = null, o2 = null;
        if (norm is "1x" or "1/x")
        {
            o1 = snapshot.HomeWinOdds;
            o2 = snapshot.DrawOdds;
        }
        else if (norm is "x2" or "x/2")
        {
            o1 = snapshot.DrawOdds;
            o2 = snapshot.AwayWinOdds;
        }
        else if (norm is "12" or "1/2")
        {
            o1 = snapshot.HomeWinOdds;
            o2 = snapshot.AwayWinOdds;
        }

        if (o1 is > 1.0 && o2 is > 1.0)
        {
            return (o1.Value * o2.Value) / (o1.Value + o2.Value);
        }

        return null;
    }

    private static bool IsBttsNo(string? outcome) =>
        outcome is not null && (outcome.Equals("No BTTS", StringComparison.OrdinalIgnoreCase) ||
                               outcome.Equals("BTTS No", StringComparison.OrdinalIgnoreCase));
}
