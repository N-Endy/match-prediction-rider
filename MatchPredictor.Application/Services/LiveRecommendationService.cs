using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Statistics;
using Microsoft.EntityFrameworkCore;

namespace MatchPredictor.Application.Services;

/// <summary>
/// Issues in-play recommendations subject to strict freshness, probability, fair-odds,
/// per-match cap, de-duplication, and cross-market correlation guards.
/// </summary>
public sealed class LiveRecommendationService
{
    public const int MinMinute = 15;
    public const int MaxMinute = 80;
    public const double MaxFairOddsProbability = 1.0 / 1.20; // fair odds >= 1.20
    public const int MaxActivePerMatch = 2;
    public static readonly TimeSpan RecommendationTtl = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan MaxFeedAge = TimeSpan.FromMinutes(2);

    private readonly ApplicationDbContext _dbContext;
    private readonly TimeProvider _timeProvider;

    public LiveRecommendationService(ApplicationDbContext dbContext, TimeProvider? timeProvider = null)
    {
        _dbContext = dbContext;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static double GetThreshold(LiveMarket market) =>
        market switch
        {
            LiveMarket.Dc1X or LiveMarket.DcX2 or LiveMarket.Dc12 => 0.80,
            LiveMarket.HomeWin or LiveMarket.Draw or LiveMarket.AwayWin => 0.65,
            _ => 0.72
        };

    public async Task<IReadOnlyList<LiveRecommendation>> EvaluateAsync(
        LiveMatchTrack track,
        LiveMatchStateSnapshot state,
        InPlayModelOutput output,
        bool scoreChanged,
        IReadOnlySet<LiveMarket> promotedMarkets,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;

        var existingForTrack = await _dbContext.LiveRecommendations
            .Where(r => r.LiveMatchTrackId == track.Id)
            .ToListAsync(cancellationToken);

        // Expire prior active recommendations immediately when the score changes
        if (scoreChanged)
        {
            foreach (var rec in existingForTrack)
            {
                if (rec.ValidUntilUtc > nowUtc)
                {
                    rec.ValidUntilUtc = nowUtc;
                }
            }
        }

        if (!IsEligibleForIssuance(track, state, nowUtc))
        {
            return [];
        }

        var scoreAtIssue = $"{state.HomeGoals}-{state.AwayGoals}";
        var minute = state.Phase == LivePhase.HalfTime ? 45 : state.Minute!.Value;

        var activeCount = existingForTrack.Count(r => r.ValidUntilUtc > nowUtc && r.ScoreAtIssue == scoreAtIssue);
        if (activeCount >= MaxActivePerMatch)
        {
            return [];
        }

        var existingKeys = existingForTrack
            .Select(r => (r.Market, r.Line, r.Outcome, r.ScoreAtIssue))
            .ToHashSet();

        var existingActiveMarkets = existingForTrack
            .Where(r => r.ValidUntilUtc > nowUtc && r.ScoreAtIssue == scoreAtIssue)
            .Select(r => (r.Market, r.Line))
            .ToList();

        var candidates = BuildCandidates(state, output)
            .Where(c => c.Probability >= GetThreshold(c.Market))
            .Where(c => c.Probability <= MaxFairOddsProbability)
            .OrderByDescending(c => c.Probability - GetThreshold(c.Market))
            .ToList();

        var created = new List<LiveRecommendation>();
        foreach (var cand in candidates)
        {
            if (activeCount + created.Count >= MaxActivePerMatch)
            {
                break;
            }

            if (existingKeys.Contains((cand.Market, cand.Line, cand.Outcome, scoreAtIssue)))
            {
                continue;
            }

            if (IsCorrelatedWithExisting(cand.Market, cand.Line, state, existingActiveMarkets))
            {
                continue;
            }

            var isShadow = !promotedMarkets.Contains(cand.Market);
            var rec = new LiveRecommendation
            {
                LiveMatchTrackId = track.Id,
                IssuedAtUtc = nowUtc,
                IssuedMinute = minute,
                ScoreAtIssue = scoreAtIssue,
                Market = cand.Market,
                Line = cand.Line,
                Outcome = cand.Outcome,
                ModelProbability = Math.Round(cand.Probability, 4),
                FairOdds = Math.Round(1.0 / cand.Probability, 3),
                ValidUntilUtc = nowUtc + RecommendationTtl,
                IsShadow = isShadow,
                Rationale = BuildRationale(state, minute, output),
                ModelVersion = InPlayProbabilityModel.CurrentModelVersion
            };

            _dbContext.LiveRecommendations.Add(rec);
            created.Add(rec);
            existingKeys.Add((cand.Market, cand.Line, cand.Outcome, scoreAtIssue));
            existingActiveMarkets.Add((cand.Market, cand.Line));
        }

        return created;
    }

    internal static bool IsEligibleForIssuance(LiveMatchTrack track, LiveMatchStateSnapshot state, DateTime nowUtc)
    {
        if (!track.PreMatchLambdaHome.HasValue || !track.PreMatchLambdaAway.HasValue)
        {
            return false;
        }

        if (!track.LastFeedUpdateUtc.HasValue || nowUtc - track.LastFeedUpdateUtc.Value > MaxFeedAge)
        {
            return false;
        }

        if (state.Phase is not (LivePhase.FirstHalf or LivePhase.HalfTime or LivePhase.SecondHalf))
        {
            return false;
        }

        if (state.Phase == LivePhase.HalfTime)
        {
            return true;
        }

        return state.Minute.HasValue && state.Minute.Value >= MinMinute && state.Minute.Value <= MaxMinute;
    }

    public static bool IsCorrelatedWithExisting(
        LiveMarket candidateMarket,
        decimal? candidateLine,
        LiveMatchStateSnapshot state,
        IReadOnlyCollection<(LiveMarket Market, decimal? Line)> existing)
    {
        var total = state.HomeGoals + state.AwayGoals;
        var nextGoalLine = total + 0.5m;
        var oneSideScored = (state.HomeGoals > 0) ^ (state.AwayGoals > 0);

        foreach (var (exMarket, exLine) in existing)
        {
            // Never pair Over(T+0.5) and BTTS Yes when one side has scored (BTTS Yes implies Over T+0.5)
            if (oneSideScored)
            {
                if (candidateMarket == LiveMarket.BttsYes && exMarket == LiveMarket.OverLine && exLine == nextGoalLine)
                {
                    return true;
                }

                if (exMarket == LiveMarket.BttsYes && candidateMarket == LiveMarket.OverLine && candidateLine == nextGoalLine)
                {
                    return true;
                }
            }

            // Never pair same-direction O/U lines on the same match
            if (candidateMarket == LiveMarket.OverLine && exMarket == LiveMarket.OverLine) return true;
            if (candidateMarket == LiveMarket.UnderLine && exMarket == LiveMarket.UnderLine) return true;

            // Never pair Straight Win with covering Double Chance
            if ((candidateMarket == LiveMarket.HomeWin && exMarket == LiveMarket.Dc1X) ||
                (exMarket == LiveMarket.HomeWin && candidateMarket == LiveMarket.Dc1X) ||
                (candidateMarket == LiveMarket.AwayWin && exMarket == LiveMarket.DcX2) ||
                (exMarket == LiveMarket.AwayWin && candidateMarket == LiveMarket.DcX2))
            {
                return true;
            }
        }

        return false;
    }

    private static List<(LiveMarket Market, decimal? Line, string Outcome, double Probability)> BuildCandidates(
        LiveMatchStateSnapshot state,
        InPlayModelOutput output)
    {
        var total = state.HomeGoals + state.AwayGoals;
        var list = new List<(LiveMarket, decimal?, string, double)>
        {
            (LiveMarket.HomeWin, null, "Home Win", output.HomeWin),
            (LiveMarket.Draw, null, "Draw", output.Draw),
            (LiveMarket.AwayWin, null, "Away Win", output.AwayWin),
            (LiveMarket.Dc1X, null, "1X", output.Dc1X),
            (LiveMarket.DcX2, null, "X2", output.DcX2),
            (LiveMarket.Dc12, null, "12", output.Dc12)
        };

        // Only evaluate BTTS if not already landed
        if (state.HomeGoals == 0 || state.AwayGoals == 0)
        {
            list.Add((LiveMarket.BttsYes, null, "BTTS Yes", output.BttsYes));
            list.Add((LiveMarket.BttsNo, null, "No BTTS", output.BttsNo));
        }

        foreach (var (line, overProb) in output.OverLines)
        {
            if (total > line) continue; // Already landed
            list.Add((LiveMarket.OverLine, line, $"Over {line:0.0}", overProb));
            if (output.UnderLines.TryGetValue(line, out var underProb))
            {
                list.Add((LiveMarket.UnderLine, line, $"Under {line:0.0}", underProb));
            }
        }

        return list;
    }

    private static string BuildRationale(LiveMatchStateSnapshot state, int minute, InPlayModelOutput output)
    {
        var score = $"{state.HomeGoals}-{state.AwayGoals}";
        var totalRem = output.RemainingLambdaHome + output.RemainingLambdaAway;
        var phaseLabel = state.Phase == LivePhase.HalfTime ? "HT" : $"{minute}'";
        var cardNote = state.HomeRedCards > 0 || state.AwayRedCards > 0
            ? $", cards {state.HomeRedCards}-{state.AwayRedCards}"
            : string.Empty;
        var stateNote = state.HomeGoals == state.AwayGoals
            ? "level"
            : state.HomeGoals > state.AwayGoals ? "away trailing boost" : "home trailing boost";

        return $"{score} at {phaseLabel}, λ_rem {totalRem:0.00} (H {output.RemainingLambdaHome:0.00} / A {output.RemainingLambdaAway:0.00}), {stateNote}{cardNote}";
    }
}
