namespace MatchPredictor.Domain.Models;

public sealed record LiveScoreEventState(
    string EventId,
    string League,
    string HomeTeam,
    string AwayTeam,
    DateTime KickoffUtc,
    string RawStatus,
    LivePhase Phase,
    int? Minute,
    int? StoppageMinute,
    int HomeGoals,
    int AwayGoals,
    int? HtHomeGoals,
    int? HtAwayGoals,
    int HomeRedCards,
    int AwayRedCards,
    string? RegularTimeScore);

public sealed record LiveMatchStateSnapshot(
    LivePhase Phase,
    int? Minute,
    int? StoppageMinute,
    int HomeGoals,
    int AwayGoals,
    int? HtHomeGoals,
    int? HtAwayGoals,
    int HomeRedCards,
    int AwayRedCards);

public sealed record LivePickStatus(
    LivePickStatusKind Kind,
    string Headline,
    int? GoalsNeeded = null);

public sealed class LiveTrackerSettings
{
    public const string SectionName = "LiveTracker";

    public bool Enabled { get; set; } = false;
    public int PollSeconds { get; set; } = 60;
    public bool ModelEnabled { get; set; } = false;
    public bool PicksVisible { get; set; } = false;
    public bool OddsEnabled { get; set; } = false;
    public int OddsMaxRequestsPerMinute { get; set; } = 10;

    public int EffectivePollSeconds => Math.Clamp(PollSeconds, 30, 300);
    public int EffectiveOddsMaxRequestsPerMinute => Math.Clamp(OddsMaxRequestsPerMinute, 1, 30);
}

public sealed record LivePickView(
    int PredictionId,
    string Category,
    string PredictedOutcome,
    decimal? PreMatchConfidence,
    LivePickStatus Status,
    double? LiveModelProbability,
    bool IsModelPromoted);

public sealed record LiveTrackView(
    int TrackId,
    string FixtureKey,
    string League,
    string HomeTeam,
    string AwayTeam,
    DateTime? KickoffUtc,
    LivePhase Phase,
    int? Minute,
    int? StoppageMinute,
    int HomeGoals,
    int AwayGoals,
    int? HtHomeGoals,
    int? HtAwayGoals,
    int HomeRedCards,
    int AwayRedCards,
    bool HasLambda,
    string LambdaSource,
    DateTime? LastFeedUpdateUtc,
    string? FinalRegularTimeScore,
    IReadOnlyList<LivePickView> Picks);

public sealed record LiveRecommendationView(
    int Id,
    int TrackId,
    string League,
    string HomeTeam,
    string AwayTeam,
    DateTime IssuedAtUtc,
    int IssuedMinute,
    string ScoreAtIssue,
    LiveMarket Market,
    decimal? Line,
    string Outcome,
    double ModelProbability,
    double FairOdds,
    double? OfferedOdds,
    double? EdgePct,
    DateTime ValidUntilUtc,
    bool IsExpired,
    bool IsShadow,
    string Rationale,
    bool? OutcomeOccurred,
    bool IsVoid);

public sealed record CalibrationBucketPoint(
    string Label,
    double BucketCenter,
    int Count,
    double MeanPredicted,
    double EmpiricalHitRate,
    double AbsError);

public sealed record LiveMarketGateReport(
    LiveMarket Market,
    string Label,
    bool IsPromoted,
    int SettledRecommendationCount,
    int SettledSampleCount,
    double Recent30dShare,
    double MaxBucketCalibrationError,
    double SampleBrierScore,
    double BaselineBrierScore,
    bool PassedSampleSize,
    bool PassedCalibration,
    bool PassedBrier,
    bool PassedStability,
    bool PassedRecency,
    string StatusReason,
    IReadOnlyList<CalibrationBucketPoint> Buckets);

public sealed record LiveDashboardState(
    DateTime GeneratedAtUtc,
    bool TrackerEnabled,
    bool ModelEnabled,
    bool PicksVisible,
    DateTime? LastFeedUpdateUtc,
    bool IsFeedStale,
    IReadOnlyList<LiveTrackView> LiveNow,
    IReadOnlyList<LiveTrackView> Upcoming,
    IReadOnlyList<LiveTrackView> FinishedToday,
    IReadOnlyList<LiveRecommendationView> VisiblePicks,
    IReadOnlyList<LiveRecommendationView> RecentShadowRecs,
    IReadOnlyList<LiveMarketGateReport> MarketGates);
