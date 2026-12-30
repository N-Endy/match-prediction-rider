using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Application.Services;

public class SourceComparisonQueries : ISourceComparisonQueries
{
    private const int BootstrapIterations = 1000;
    private static readonly TimeSpan ScoreboardCacheDuration = TimeSpan.FromMinutes(10);

    private readonly ApplicationDbContext _dbContext;
    private readonly SourceComparisonThresholds _thresholds;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _timeProvider;

    public SourceComparisonQueries(
        ApplicationDbContext dbContext,
        IOptions<SourceComparisonThresholds> thresholds,
        IMemoryCache cache,
        TimeProvider? timeProvider = null)
    {
        _dbContext = dbContext;
        _thresholds = thresholds.Value;
        _cache = cache;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<SourceComparisonFixtureView>> GetFixturesForDateAsync(
        SourceComparisonFilter filter,
        CancellationToken cancellationToken = default)
    {
        var query = _dbContext.SourceComparisons
            .AsNoTracking()
            .Where(r => r.MatchLocalDate == filter.Date);

        if (filter.Group.HasValue)
        {
            query = query.Where(r => r.MarketGroup == filter.Group.Value);
        }

        if (!string.IsNullOrWhiteSpace(filter.League))
        {
            var leagueTrimmed = filter.League.Trim();
            query = query.Where(r => r.League == leagueTrimmed);
        }

        var rows = await query
            .OrderBy(r => r.MatchDateTimeUtc)
            .ThenBy(r => r.HomeTeam)
            .ThenBy(r => r.MarketGroup)
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            return [];
        }

        var fixtureKeys = rows.Select(r => r.FixtureKey).Distinct().ToList();
        var signalObservations = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(f =>
                f.MatchLocalDate == filter.Date &&
                f.IsCurrentRevision &&
                fixtureKeys.Contains(f.FixtureKey))
            .Select(f => new { f.FixtureKey, f.Market, f.FeatureContributionsJson })
            .ToListAsync(cancellationToken);

        var breakdownMap = new Dictionary<(string FixtureKey, ComparisonMarketGroup Group), string>();
        foreach (var obs in signalObservations)
        {
            var group = MapMarketToGroup(obs.Market);
            if (group.HasValue && !string.IsNullOrWhiteSpace(obs.FeatureContributionsJson))
            {
                breakdownMap.TryAdd((obs.FixtureKey, group.Value), obs.FeatureContributionsJson);
            }
        }

        var normalizedAgreement = (filter.AgreementFilter ?? "all").Trim().ToLowerInvariant();
        var grouped = rows
            .GroupBy(r => r.FixtureKey, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var ordered = g.OrderBy(r => r.MarketGroup).ToList();
                var first = ordered[0];
                var rowViews = ordered.Select(r =>
                {
                    breakdownMap.TryGetValue((r.FixtureKey, r.MarketGroup), out var breakdown);
                    return new SourceComparisonRowView(
                        r.Id,
                        r.MarketGroup,
                        r.SourcePick,
                        ResolvePickProbability(r.MarketGroup, r.SourcePick, r.SourceP1, r.SourceP2, r.SourceP3),
                        r.SourceP1,
                        r.SourceP2,
                        r.SourceP3,
                        r.AppPick,
                        ResolvePickProbability(r.MarketGroup, r.AppPick, r.AppP1, r.AppP2, r.AppP3),
                        r.AppP1,
                        r.AppP2,
                        r.AppP3,
                        r.AppPublishedPick,
                        r.AgreementType,
                        r.ConvictionDeltaPp,
                        r.IsFrozen,
                        r.IsVoid,
                        r.SourceCorrect,
                        r.AppCorrect,
                        r.SourceBrier,
                        r.AppBrier,
                        breakdown);
                }).ToList();

                var hasFlip = rowViews.Any(r => r.AgreementType == ComparisonAgreement.Flip);
                var hasDisagreement = rowViews.Any(r =>
                    r.AgreementType is ComparisonAgreement.Flip
                        or ComparisonAgreement.MarginalFlip
                        or ComparisonAgreement.Weaker
                        or ComparisonAgreement.Stronger);

                var score = ordered.Select(r => r.ActualScore).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
                var isVoid = ordered.Any(r => r.IsVoid);

                return new SourceComparisonFixtureView(
                    first.FixtureKey,
                    first.MatchLocalDate,
                    first.MatchDateTimeUtc,
                    first.League,
                    first.HomeTeam,
                    first.AwayTeam,
                    score,
                    isVoid,
                    hasDisagreement,
                    hasFlip,
                    rowViews);
            })
            .Where(f => normalizedAgreement switch
            {
                "flips" => f.HasFlip,
                "disagreements" => f.HasDisagreement,
                _ => true
            })
            .OrderBy(f => f.MatchDateTimeUtc ?? DateTime.MaxValue)
            .ThenBy(f => f.HomeTeam)
            .ToList();

        return grouped;
    }

    public async Task<IReadOnlyList<string>> GetLeaguesForDateAsync(
        DateOnly date,
        CancellationToken cancellationToken = default)
    {
        return await _dbContext.SourceComparisons
            .AsNoTracking()
            .Where(r => r.MatchLocalDate == date && r.League != "")
            .Select(r => r.League)
            .Distinct()
            .OrderBy(l => l)
            .ToListAsync(cancellationToken);
    }

    public async Task<SourceComparisonScoreboard> GetScoreboardAsync(
        int windowDays = 30,
        CancellationToken cancellationToken = default)
    {
        var clampedDays = windowDays switch
        {
            <= 7 => 7,
            <= 30 => 30,
            _ => 90
        };

        var cacheKey = $"source-comparison-scoreboard:{clampedDays}";
        if (_cache.TryGetValue(cacheKey, out SourceComparisonScoreboard? cached) && cached is not null)
        {
            return cached;
        }

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var todayLocal = DateOnly.FromDateTime(DateTimeProvider.ConvertUtcToLocal(nowUtc));
        var startDate = todayLocal.AddDays(-clampedDays);

        var rows = await _dbContext.SourceComparisons
            .AsNoTracking()
            .Where(r => r.MatchLocalDate >= startDate && r.SettledAtUtc != null && !r.IsVoid)
            .ToListAsync(cancellationToken);

        var scoreboard = BuildScoreboard(rows, clampedDays, _thresholds.MinSampleWarningThreshold);
        _cache.Set(cacheKey, scoreboard, ScoreboardCacheDuration);
        return scoreboard;
    }

    internal static SourceComparisonScoreboard BuildScoreboard(
        IReadOnlyList<SourceComparison> settledNonVoidRows,
        int windowDays,
        int minSampleWarningThreshold = 30)
    {
        var agreementCounts = Enum.GetValues<ComparisonAgreement>()
            .ToDictionary(a => a, a => settledNonVoidRows.Count(r => r.AgreementType == a));

        var overall = ComputeGroupMetrics("Overall", null, settledNonVoidRows, minSampleWarningThreshold);
        var byGroup = new List<SourceComparisonGroupMetrics>
        {
            ComputeGroupMetrics(
                "1X2 Result",
                ComparisonMarketGroup.Result,
                settledNonVoidRows.Where(r => r.MarketGroup == ComparisonMarketGroup.Result).ToList(),
                minSampleWarningThreshold),
            ComputeGroupMetrics(
                "Over/Under 2.5",
                ComparisonMarketGroup.Goals25,
                settledNonVoidRows.Where(r => r.MarketGroup == ComparisonMarketGroup.Goals25).ToList(),
                minSampleWarningThreshold),
            ComputeGroupMetrics(
                "BTTS",
                ComparisonMarketGroup.Btts,
                settledNonVoidRows.Where(r => r.MarketGroup == ComparisonMarketGroup.Btts).ToList(),
                minSampleWarningThreshold)
        };

        return new SourceComparisonScoreboard(windowDays, overall, byGroup, agreementCounts);
    }

    private static SourceComparisonGroupMetrics ComputeGroupMetrics(
        string label,
        ComparisonMarketGroup? group,
        IReadOnlyList<SourceComparison> rows,
        int minSampleThreshold)
    {
        var totalSettled = rows.Count;
        var flips = rows.Where(r => r.AgreementType == ComparisonAgreement.Flip).ToList();
        var flipCount = flips.Count;
        var flipAppCorrect = flips.Count(r => r.AppCorrect == true);
        var flipSourceCorrect = flips.Count(r => r.SourceCorrect == true);
        var flipBothWrong = flips.Count(r => r.AppCorrect == false && r.SourceCorrect == false);

        double? flipAppPct = flipCount > 0 ? Math.Round(flipAppCorrect * 100.0 / flipCount, 1) : null;
        double? flipSourcePct = flipCount > 0 ? Math.Round(flipSourceCorrect * 100.0 / flipCount, 1) : null;

        var brierDiffs = rows
            .Where(r => r.SourceBrier.HasValue && r.AppBrier.HasValue)
            .Select(r => r.SourceBrier!.Value - r.AppBrier!.Value)
            .ToArray();

        double? brierEdge = null;
        double? ciLow = null;
        double? ciHigh = null;
        if (brierDiffs.Length > 0)
        {
            brierEdge = brierDiffs.Average();
            if (brierDiffs.Length >= 5)
            {
                (ciLow, ciHigh) = ComputeBootstrapCi(brierDiffs);
            }
        }

        var weakerRows = rows.Where(r => r.AgreementType == ComparisonAgreement.Weaker && r.SourceCorrect.HasValue).ToList();
        var agreeRows = rows.Where(r => r.AgreementType == ComparisonAgreement.Agree && r.SourceCorrect.HasValue).ToList();

        double? weakerHitPct = weakerRows.Count > 0
            ? Math.Round(weakerRows.Count(r => r.SourceCorrect == true) * 100.0 / weakerRows.Count, 1)
            : null;
        double? agreeHitPct = agreeRows.Count > 0
            ? Math.Round(agreeRows.Count(r => r.SourceCorrect == true) * 100.0 / agreeRows.Count, 1)
            : null;

        return new SourceComparisonGroupMetrics(
            label,
            group,
            totalSettled,
            flipCount,
            flipAppCorrect,
            flipSourceCorrect,
            flipBothWrong,
            flipAppPct,
            flipSourcePct,
            brierEdge.HasValue ? Math.Round(brierEdge.Value, 4) : null,
            ciLow.HasValue ? Math.Round(ciLow.Value, 4) : null,
            ciHigh.HasValue ? Math.Round(ciHigh.Value, 4) : null,
            weakerRows.Count,
            weakerHitPct,
            agreeRows.Count,
            agreeHitPct,
            flipCount < minSampleThreshold,
            totalSettled < minSampleThreshold);
    }

    private static (double Low, double High) ComputeBootstrapCi(double[] diffs)
    {
        var rng = new Random(42);
        var n = diffs.Length;
        var means = new double[BootstrapIterations];

        for (var i = 0; i < BootstrapIterations; i++)
        {
            var sum = 0.0;
            for (var j = 0; j < n; j++)
            {
                sum += diffs[rng.Next(n)];
            }

            means[i] = sum / n;
        }

        Array.Sort(means);
        var lowIdx = (int)(0.025 * (BootstrapIterations - 1));
        var highIdx = (int)(0.975 * (BootstrapIterations - 1));
        return (means[lowIdx], means[highIdx]);
    }

    private static ComparisonMarketGroup? MapMarketToGroup(PredictionMarket market) =>
        market switch
        {
            PredictionMarket.HomeWin or PredictionMarket.Draw or PredictionMarket.AwayWin => ComparisonMarketGroup.Result,
            PredictionMarket.Over25Goals or PredictionMarket.Under25Goals => ComparisonMarketGroup.Goals25,
            PredictionMarket.BothTeamsScore => ComparisonMarketGroup.Btts,
            _ => null
        };

    private static double? ResolvePickProbability(
        ComparisonMarketGroup group,
        string? pick,
        double? p1,
        double? p2,
        double? p3)
    {
        if (string.IsNullOrWhiteSpace(pick))
        {
            return null;
        }

        return group switch
        {
            ComparisonMarketGroup.Result => pick.Trim() switch
            {
                "Home Win" => p1,
                "Draw" => p2,
                "Away Win" => p3,
                _ => p1
            },
            ComparisonMarketGroup.Goals25 => pick.Equals("Over 2.5", StringComparison.OrdinalIgnoreCase) ? p1 : p2,
            ComparisonMarketGroup.Btts => pick.Equals("BTTS", StringComparison.OrdinalIgnoreCase) ? p1 : p2,
            _ => null
        };
    }
}
