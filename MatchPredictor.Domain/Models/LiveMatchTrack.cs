namespace MatchPredictor.Domain.Models;

/// <summary>
/// Persisted live state of a fixture that has one or more published predictions.
/// Updated only when score, phase, red cards, or minute milestones change.
/// </summary>
public class LiveMatchTrack
{
    public int Id { get; set; }
    public string FixtureKey { get; set; } = string.Empty;
    public DateOnly MatchLocalDate { get; set; }
    public DateTime? KickoffUtc { get; set; }
    public string League { get; set; } = string.Empty;
    public string HomeTeam { get; set; } = string.Empty;
    public string AwayTeam { get; set; } = string.Empty;

    public string? LiveScoreEventId { get; set; }
    public string? SportyBetEventId { get; set; }

    public LivePhase Phase { get; set; } = LivePhase.Scheduled;
    public int? Minute { get; set; }
    public int? StoppageMinute { get; set; }
    public int HomeGoals { get; set; }
    public int AwayGoals { get; set; }
    public int? HtHomeGoals { get; set; }
    public int? HtAwayGoals { get; set; }
    public int HomeRedCards { get; set; }
    public int AwayRedCards { get; set; }

    public double? PreMatchLambdaHome { get; set; }
    public double? PreMatchLambdaAway { get; set; }
    public string LambdaSource { get; set; } = string.Empty;

    public DateTime? LastFeedUpdateUtc { get; set; }
    public DateTime LastChangeUtc { get; set; } = DateTime.UtcNow;
    public int FeedFailureCount { get; set; }
    public string? FinalRegularTimeScore { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Periodic & event-driven calibration sample recorded by the in-play probability model.
/// </summary>
public class LiveModelSample
{
    public long Id { get; set; }
    public int LiveMatchTrackId { get; set; }
    public LiveMatchTrack? Track { get; set; }

    public int Minute { get; set; }
    public int HomeGoals { get; set; }
    public int AwayGoals { get; set; }
    public int HomeRedCards { get; set; }
    public int AwayRedCards { get; set; }

    public LiveMarket Market { get; set; }
    public decimal? Line { get; set; }
    public double ModelProbability { get; set; }
    public double? NaiveBaselineProbability { get; set; }
    public double? BookImpliedProbability { get; set; }
    public string ModelVersion { get; set; } = string.Empty;

    public bool? OutcomeOccurred { get; set; }
    public bool IsVoid { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? SettledAtUtc { get; set; }
}

/// <summary>
/// An in-play recommendation issued (in shadow or visible mode) at a specific score state.
/// </summary>
public class LiveRecommendation
{
    public int Id { get; set; }
    public int LiveMatchTrackId { get; set; }
    public LiveMatchTrack? Track { get; set; }

    public DateTime IssuedAtUtc { get; set; } = DateTime.UtcNow;
    public int IssuedMinute { get; set; }
    public string ScoreAtIssue { get; set; } = string.Empty;

    public LiveMarket Market { get; set; }
    public decimal? Line { get; set; }
    public string Outcome { get; set; } = string.Empty;

    public double ModelProbability { get; set; }
    public double FairOdds { get; set; }
    public double? OfferedOdds { get; set; }
    public double? EdgePct { get; set; }
    public DateTime ValidUntilUtc { get; set; }

    public bool IsShadow { get; set; } = true;
    public string Rationale { get; set; } = string.Empty;
    public bool? OutcomeOccurred { get; set; }
    public bool IsVoid { get; set; }
    public DateTime? SettledAtUtc { get; set; }
    public string ModelVersion { get; set; } = string.Empty;
}

/// <summary>
/// Persisted promotion gate status per live market (re-evaluated nightly).
/// </summary>
public class LiveMarketGateState
{
    public int Id { get; set; }
    public LiveMarket Market { get; set; }
    public bool IsPromoted { get; set; }
    public DateTime? PromotedAtUtc { get; set; }
    public DateTime LastEvaluatedAtUtc { get; set; } = DateTime.UtcNow;

    public int SettledRecommendationCount { get; set; }
    public int SettledSampleCount { get; set; }
    public double Recent30dShare { get; set; }
    public double MaxBucketCalibrationError { get; set; }
    public double SampleBrierScore { get; set; }
    public double BaselineBrierScore { get; set; }
    public bool PassedFirstHalf { get; set; }
    public bool PassedSecondHalf { get; set; }
    public string StatusReason { get; set; } = "Awaiting shadow samples.";
}
