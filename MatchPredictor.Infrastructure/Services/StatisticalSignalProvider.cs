using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Statistics;
using Microsoft.EntityFrameworkCore;

namespace MatchPredictor.Infrastructure.Services;

/// <summary>
/// Builds the trained statistical core (Dixon-Coles goals model + Elo ratings) from
/// finished <see cref="MatchScore"/> history and exposes per-fixture probability
/// signals for the publish pipeline.
///
/// Point-in-time safety: history is restricted to matches that finished strictly
/// before the earliest upcoming kickoff, mirroring <see cref="RegressionPredictorService"/>,
/// so a fixture can never be informed by its own (or any same-slate) result.
/// </summary>
public sealed class StatisticalSignalProvider : IStatisticalSignalProvider
{
    private const int HistoryWindowDays = 540;
    private const double GlobalFirstHalfSharePrior = 0.435;
    private const double LeagueSharePriorStrength = 30.0;
    private const double FirstHalfDixonColesRhoFallback = -0.08;
    private static readonly object CacheLock = new();
    private static readonly object RebuildLock = new();
    private static readonly TimeSpan HalfLifeTuningTtl = TimeSpan.FromHours(24);
    private static CachedStatisticalCore? _cachedCore;
    private static double? _tunedHalfLifeDays;
    private static DateTime _halfLifeTunedAtUtc;
    private static int _halfLifeTuningInProgress;
    private readonly ApplicationDbContext _db;
    private readonly DixonColesOptions _dixonColesOptions;
    private readonly EloOptions _eloOptions;
    private readonly EnsembleWeights _signalWeights;

    public static void ClearCache()
    {
        lock (CacheLock)
        {
            _cachedCore = null;
            _tunedHalfLifeDays = null;
            _halfLifeTunedAtUtc = default;
        }
    }

    private sealed class CachedStatisticalCore
    {
        public DateTime CachedAtUtc { get; init; }
        public int LatestScoreId { get; init; }
        public DateTime LatestScoreTime { get; init; }
        public DateTime CutoffUtc { get; init; }
        public DixonColesModel DixonColes { get; init; } = null!;
        public DixonColesModel? DixonColesHalfTime { get; init; }
        public IReadOnlyDictionary<string, double> LeagueFirstHalfShares { get; init; } = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        public EloRatingModel Elo { get; init; } = null!;
        public IReadOnlyDictionary<string, string> AliasLookup { get; init; } = null!;
    }

    public StatisticalSignalProvider(ApplicationDbContext db)
        : this(db, null, null, null)
    {
    }

    public StatisticalSignalProvider(
        ApplicationDbContext db,
        DixonColesOptions? dixonColesOptions,
        EloOptions? eloOptions,
        EnsembleWeights? signalWeights)
    {
        _db = db;
        _dixonColesOptions = dixonColesOptions ?? new DixonColesOptions();
        _eloOptions = eloOptions ?? new EloOptions();
        // Inside the provider we only blend the two statistical models with each other;
        // the market/base blend happens later in the pipeline.
        _signalWeights = signalWeights ?? new EnsembleWeights { Market = 0, Base = 0, DixonColes = 1.1, Elo = 0.7 };
    }

    public IStatisticalSignalSet BuildSignals(IReadOnlyCollection<MatchData> matches)
    {
        var upcoming = matches
            .Where(match => !string.IsNullOrWhiteSpace(match.HomeTeam) && !string.IsNullOrWhiteSpace(match.AwayTeam))
            .ToList();

        if (upcoming.Count == 0)
        {
            return EmptySignalSet.Instance;
        }

        var nowUtc = DateTime.UtcNow;
        var earliestKickoffUtc = upcoming
            .Where(match => match.MatchDateTime.HasValue)
            .Select(match => match.MatchDateTime!.Value)
            .DefaultIfEmpty(nowUtc)
            .Min();
        var cutoffUtc = earliestKickoffUtc < nowUtc ? earliestKickoffUtc : nowUtc;
        var historyStartUtc = cutoffUtc.AddDays(-HistoryWindowDays);

        var latestScoreInfo = _db.MatchScores
            .AsNoTracking()
            .Where(score => !score.IsLive &&
                            score.MatchTime >= historyStartUtc &&
                            score.MatchTime < cutoffUtc)
            .OrderByDescending(score => score.MatchTime)
            .Select(score => new { score.Id, score.MatchTime })
            .FirstOrDefault();

        if (latestScoreInfo == null)
        {
            return EmptySignalSet.Instance;
        }

        DixonColesModel? dixonColes = null;
        DixonColesModel? dixonColesHalfTime = null;
        IReadOnlyDictionary<string, double>? leagueFirstHalfShares = null;
        EloRatingModel? elo = null;
        IReadOnlyDictionary<string, string>? aliasLookup = null;

        lock (CacheLock)
        {
            if (_cachedCore != null &&
                _cachedCore.LatestScoreId == latestScoreInfo.Id &&
                _cachedCore.LatestScoreTime == latestScoreInfo.MatchTime &&
                Math.Abs((cutoffUtc - _cachedCore.CutoffUtc).TotalMinutes) < 60 &&
                (nowUtc - _cachedCore.CachedAtUtc) < TimeSpan.FromHours(1))
            {
                dixonColes = _cachedCore.DixonColes;
                dixonColesHalfTime = _cachedCore.DixonColesHalfTime;
                leagueFirstHalfShares = _cachedCore.LeagueFirstHalfShares;
                elo = _cachedCore.Elo;
                aliasLookup = _cachedCore.AliasLookup;
            }
        }

        if (dixonColes == null || elo == null || aliasLookup == null || leagueFirstHalfShares == null)
        {
            lock (RebuildLock)
            {
                lock (CacheLock)
                {
                    if (_cachedCore != null &&
                        _cachedCore.LatestScoreId == latestScoreInfo.Id &&
                        _cachedCore.LatestScoreTime == latestScoreInfo.MatchTime &&
                        Math.Abs((cutoffUtc - _cachedCore.CutoffUtc).TotalMinutes) < 60 &&
                        (nowUtc - _cachedCore.CachedAtUtc) < TimeSpan.FromHours(1))
                    {
                        dixonColes = _cachedCore.DixonColes;
                        dixonColesHalfTime = _cachedCore.DixonColesHalfTime;
                        leagueFirstHalfShares = _cachedCore.LeagueFirstHalfShares;
                        elo = _cachedCore.Elo;
                        aliasLookup = _cachedCore.AliasLookup;
                    }
                }

                if (dixonColes == null || elo == null || aliasLookup == null || leagueFirstHalfShares == null)
                {
                    var scores = _db.MatchScores
                        .AsNoTracking()
                        .Where(score => !score.IsLive &&
                                        score.MatchTime >= historyStartUtc &&
                                        score.MatchTime < cutoffUtc)
                        .ToList();

                    aliasLookup = LoadTeamAliasLookup();
                    var results = new List<MatchResult>(scores.Count);
                    foreach (var score in scores)
                    {
                        if (TryParseScore(score.Score, out var homeGoals, out var awayGoals))
                        {
                            results.Add(new MatchResult(
                                ResolveCanonicalTeamKey(score.HomeTeam, score.League, aliasLookup),
                                ResolveCanonicalTeamKey(score.AwayTeam, score.League, aliasLookup),
                                homeGoals,
                                awayGoals,
                                score.MatchTime,
                                score.League));
                        }
                    }

                    if (results.Count == 0)
                    {
                        return EmptySignalSet.Instance;
                    }

                    double effectiveHalfLifeDays;
                    bool shouldScheduleHalfLifeTuning;
                    lock (CacheLock)
                    {
                        effectiveHalfLifeDays = _tunedHalfLifeDays ?? _dixonColesOptions.HalfLifeDays;
                        shouldScheduleHalfLifeTuning =
                            results.Count >= Math.Max(40, _dixonColesOptions.MinMatchesPerTeam * 8) &&
                            (nowUtc - _halfLifeTunedAtUtc) >= HalfLifeTuningTtl;
                    }

                    var effectiveDixonColesOptions = _dixonColesOptions with { HalfLifeDays = effectiveHalfLifeDays };
                    dixonColes = DixonColesModel.Fit(results, cutoffUtc, effectiveDixonColesOptions);
                    elo = new EloRatingModel(_eloOptions).Train(results);

                    (dixonColesHalfTime, leagueFirstHalfShares) = BuildHalfTimeStatisticalCore(
                        historyStartUtc,
                        cutoffUtc,
                        aliasLookup,
                        effectiveDixonColesOptions);

                    lock (CacheLock)
                    {
                        _cachedCore = new CachedStatisticalCore
                        {
                            CachedAtUtc = nowUtc,
                            LatestScoreId = latestScoreInfo.Id,
                            LatestScoreTime = latestScoreInfo.MatchTime,
                            CutoffUtc = cutoffUtc,
                            DixonColes = dixonColes,
                            DixonColesHalfTime = dixonColesHalfTime,
                            LeagueFirstHalfShares = leagueFirstHalfShares,
                            Elo = elo,
                            AliasLookup = aliasLookup
                        };
                    }

                    if (shouldScheduleHalfLifeTuning)
                    {
                        ScheduleBackgroundHalfLifeTuning(results, cutoffUtc, _dixonColesOptions);
                    }
                }
            }
        }

        var signals = new Dictionary<string, MatchProbabilities>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in upcoming)
        {
            var home = match.HomeTeam!.Trim();
            var away = match.AwayTeam!.Trim();
            var key = BuildKey(home, away);
            if (signals.ContainsKey(key))
            {
                continue;
            }

            // Require enough history for both teams in at least one of the models.
            var canonicalHome = ResolveCanonicalTeamKey(home, match.League, aliasLookup);
            var canonicalAway = ResolveCanonicalTeamKey(away, match.League, aliasLookup);
            var hasFtModel = dixonColes.HasTeam(canonicalHome, match.League) && dixonColes.HasTeam(canonicalAway, match.League);
            var hasHtModel = dixonColesHalfTime is not null &&
                             dixonColesHalfTime.HasTeam(canonicalHome, match.League) &&
                             dixonColesHalfTime.HasTeam(canonicalAway, match.League);
            if (!hasFtModel && !hasHtModel)
            {
                continue;
            }

            var over05HtProbability = ResolveFirstHalfOver05Probability(
                canonicalHome,
                canonicalAway,
                match.League,
                dixonColes,
                dixonColesHalfTime,
                leagueFirstHalfShares,
                hasFtModel,
                hasHtModel);

            if (!hasFtModel)
            {
                if (over05HtProbability > 0)
                {
                    signals[key] = new MatchProbabilities(0, 0, 0, 0, 0, 0, Over05HalfTime: over05HtProbability);
                }
                continue;
            }

            var dixonColesSignal = dixonColes.Predict(canonicalHome, canonicalAway, match.League) with
            {
                Over05HalfTime = over05HtProbability
            };

            MatchProbabilities? eloSignal = null;
            if (elo.HasTeam(canonicalHome) && elo.HasTeam(canonicalAway))
            {
                var (homeWin, draw, awayWin) = elo.PredictResult(canonicalHome, canonicalAway);
                eloSignal = new MatchProbabilities(
                    Btts: dixonColesSignal.Btts,
                    Over25: dixonColesSignal.Over25,
                    Under25: dixonColesSignal.Under25,
                    Draw: draw,
                    HomeWin: homeWin,
                    AwayWin: awayWin,
                    Over15: dixonColesSignal.Over15,
                    Over05HalfTime: over05HtProbability);
            }

            signals[key] = EnsembleProbabilityBlender.Blend(
                market: null,
                baseModel: null,
                dixonColes: dixonColesSignal,
                elo: eloSignal,
                weights: _signalWeights);
        }

        return new SignalSet(signals);
    }

    private (DixonColesModel? Model, IReadOnlyDictionary<string, double> LeagueShares) BuildHalfTimeStatisticalCore(
        DateTime historyStartUtc,
        DateTime cutoffUtc,
        IReadOnlyDictionary<string, string> aliasLookup,
        DixonColesOptions options)
    {
        var sofaRows = _db.SofaScoreMatchScores
            .AsNoTracking()
            .Where(s => !s.IsLive &&
                        s.HalfTimeScore != null &&
                        s.MatchTime >= historyStartUtc &&
                        s.MatchTime < cutoffUtc)
            .Select(s => new { s.HomeTeam, s.AwayTeam, s.League, s.MatchTime, s.MatchLocalDate, s.Score, s.RegularTimeScore, s.HalfTimeScore })
            .ToList();

        var aiRows = _db.AiScoreMatchScores
            .AsNoTracking()
            .Where(s => !s.IsLive &&
                        s.HalfTimeScore != null &&
                        s.MatchTime >= historyStartUtc &&
                        s.MatchTime < cutoffUtc)
            .Select(s => new { s.HomeTeam, s.AwayTeam, s.League, s.MatchTime, s.MatchLocalDate, s.Score, s.RegularTimeScore, s.HalfTimeScore })
            .ToList();

        var dedupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var htResults = new List<MatchResult>(sofaRows.Count + aiRows.Count);
        var leagueGoalTotals = new Dictionary<string, (double HtGoals, double FtGoals)>(StringComparer.OrdinalIgnoreCase);

        void IngestRow(string homeTeam, string awayTeam, string league, DateTime matchTime, DateOnly matchLocalDate, string? ftScore, string? rtScore, string? htScore)
        {
            if (!TryParseScore(htScore, out var htHome, out var htAway) || htHome < 0 || htAway < 0)
            {
                return;
            }

            var canonicalHome = ResolveCanonicalTeamKey(homeTeam, league, aliasLookup);
            var canonicalAway = ResolveCanonicalTeamKey(awayTeam, league, aliasLookup);
            var dateKey = matchLocalDate != default ? matchLocalDate.ToString("yyyy-MM-dd") : matchTime.ToString("yyyy-MM-dd");
            var dedupKey = $"{dateKey}|{canonicalHome}|{canonicalAway}";
            if (!dedupKeys.Add(dedupKey))
            {
                return;
            }

            htResults.Add(new MatchResult(canonicalHome, canonicalAway, htHome, htAway, matchTime, league));

            var fullScore = !string.IsNullOrWhiteSpace(rtScore) ? rtScore : ftScore;
            if (!string.IsNullOrWhiteSpace(league) &&
                TryParseScore(fullScore, out var ftHome, out var ftAway) &&
                ftHome + ftAway >= htHome + htAway)
            {
                var leagueKey = league.Trim();
                leagueGoalTotals.TryGetValue(leagueKey, out var agg);
                leagueGoalTotals[leagueKey] = (agg.HtGoals + htHome + htAway, agg.FtGoals + ftHome + ftAway);
            }
        }

        foreach (var row in sofaRows)
        {
            IngestRow(row.HomeTeam, row.AwayTeam, row.League, row.MatchTime, row.MatchLocalDate, row.Score, row.RegularTimeScore, row.HalfTimeScore);
        }

        foreach (var row in aiRows)
        {
            IngestRow(row.HomeTeam, row.AwayTeam, row.League, row.MatchTime, row.MatchLocalDate, row.Score, row.RegularTimeScore, row.HalfTimeScore);
        }

        var leagueShares = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (leagueName, totals) in leagueGoalTotals)
        {
            // Empirical-Bayes shrinkage toward global first-half goal share prior
            var shrunkShare = (totals.HtGoals + (LeagueSharePriorStrength * GlobalFirstHalfSharePrior)) /
                              (totals.FtGoals + LeagueSharePriorStrength);
            leagueShares[leagueName] = Math.Clamp(shrunkShare, 0.32, 0.54);
        }

        if (htResults.Count < 20)
        {
            return (null, leagueShares);
        }

        var htModel = DixonColesModel.Fit(htResults, cutoffUtc, options with { MaxGoals = 6 });
        return (htModel, leagueShares);
    }

    private static double ResolveFirstHalfOver05Probability(
        string canonicalHome,
        string canonicalAway,
        string? league,
        DixonColesModel ftModel,
        DixonColesModel? htModel,
        IReadOnlyDictionary<string, double> leagueFirstHalfShares,
        bool hasFtModel,
        bool hasHtModel)
    {
        if (hasHtModel && htModel is not null)
        {
            var (lambdaHt, muHt) = htModel.ExpectedGoals(canonicalHome, canonicalAway);
            var matrix = htModel.CalculateScoreProbabilityMatrix(lambdaHt, muHt);
            return Math.Clamp(1.0 - matrix[0, 0], 0.05, 0.96);
        }

        if (!hasFtModel)
        {
            return 0.0;
        }

        var (lambdaFt, muFt) = ftModel.ExpectedGoals(canonicalHome, canonicalAway);
        var share = !string.IsNullOrWhiteSpace(league) &&
                    leagueFirstHalfShares.TryGetValue(league.Trim(), out var leagueShare)
            ? leagueShare
            : GlobalFirstHalfSharePrior;
        var lambda1H = Math.Max(lambdaFt * share, 0.02);
        var mu1H = Math.Max(muFt * share, 0.02);
        var tau00 = Math.Max(0.05, 1.0 - (lambda1H * mu1H * FirstHalfDixonColesRhoFallback));
        var p00 = Math.Min(0.99, Math.Exp(-(lambda1H + mu1H)) * tau00);
        return Math.Clamp(1.0 - p00, 0.05, 0.96);
    }

    private static string BuildKey(string home, string away) => $"{home}\u0001{away}";

    private IReadOnlyDictionary<string, string> LoadTeamAliasLookup()
    {
        return _db.TeamAliases
            .AsNoTracking()
            .OrderByDescending(alias => alias.SourceName == "ManualConfirm")
            .ThenByDescending(alias => alias.CreatedAtUtc)
            .ThenByDescending(alias => alias.Id)
            .Select(alias => new
            {
                alias.TeamId,
                alias.NormalizedAlias,
                alias.LeagueScope
            })
            .AsEnumerable()
            .Select(alias => new
            {
                Key = TeamNameNormalizer.BuildAliasKey(alias.NormalizedAlias, alias.LeagueScope),
                Value = $"team:{alias.TeamId}"
            })
            .Where(alias => !string.IsNullOrWhiteSpace(alias.Key))
            .GroupBy(alias => alias.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.OrdinalIgnoreCase);
    }

    private static string ResolveCanonicalTeamKey(
        string teamName,
        string? league,
        IReadOnlyDictionary<string, string> aliasLookup)
    {
        var scopedKey = TeamNameNormalizer.BuildAliasKey(teamName, league);
        if (!string.IsNullOrWhiteSpace(scopedKey) && aliasLookup.TryGetValue(scopedKey, out var scopedTeamId))
        {
            return scopedTeamId;
        }

        var normalized = TeamNameNormalizer.NormalizeAlias(teamName);
        return !string.IsNullOrWhiteSpace(normalized) && aliasLookup.TryGetValue(normalized, out var globalTeamId)
            ? globalTeamId
            : teamName.Trim();
    }

    private static void ScheduleBackgroundHalfLifeTuning(
        List<MatchResult> results,
        DateTime cutoffUtc,
        DixonColesOptions options)
    {
        if (Interlocked.CompareExchange(ref _halfLifeTuningInProgress, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var tuning = DixonColesModel.TuneHalfLife(results, cutoffUtc, options);
                lock (CacheLock)
                {
                    _tunedHalfLifeDays = tuning.Promoted
                        ? tuning.SelectedHalfLifeDays
                        : options.HalfLifeDays;
                    _halfLifeTunedAtUtc = DateTime.UtcNow;
                }
            }
            catch
            {
                // Keep incumbent half-life on background tuning failure.
            }
            finally
            {
                Interlocked.Exchange(ref _halfLifeTuningInProgress, 0);
            }
        });
    }

    private static bool TryParseScore(string? score, out int home, out int away)
    {
        home = 0;
        away = 0;
        if (string.IsNullOrWhiteSpace(score))
        {
            return false;
        }

        var normalized = score.Replace("–", "-").Replace("—", "-").Trim();
        var parts = normalized.Contains(':')
            ? normalized.Split(':', StringSplitOptions.TrimEntries)
            : normalized.Split('-', StringSplitOptions.TrimEntries);

        return parts.Length == 2 &&
               int.TryParse(parts[0], out home) &&
               int.TryParse(parts[1], out away);
    }

    private sealed class SignalSet : IStatisticalSignalSet
    {
        private readonly IReadOnlyDictionary<string, MatchProbabilities> _signals;

        public SignalSet(IReadOnlyDictionary<string, MatchProbabilities> signals)
        {
            _signals = signals;
        }

        public MatchProbabilities? GetSignal(MatchData match)
        {
            if (string.IsNullOrWhiteSpace(match.HomeTeam) || string.IsNullOrWhiteSpace(match.AwayTeam))
            {
                return null;
            }

            var key = BuildKey(match.HomeTeam.Trim(), match.AwayTeam.Trim());
            return _signals.TryGetValue(key, out var probabilities) ? probabilities : null;
        }
    }

    private sealed class EmptySignalSet : IStatisticalSignalSet
    {
        public static readonly EmptySignalSet Instance = new();

        public MatchProbabilities? GetSignal(MatchData match) => null;
    }
}
