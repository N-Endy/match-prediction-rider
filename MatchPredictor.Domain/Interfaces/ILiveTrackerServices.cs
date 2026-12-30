using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Interfaces;

public interface ILiveScoreLiveClient
{
    Task<LiveFeedFetchResult> FetchLiveStatesAsync(
        bool includeYesterdayUtc,
        CancellationToken cancellationToken = default);
}

public sealed record LiveFeedFetchResult(
    bool Succeeded,
    IReadOnlyList<LiveScoreEventState> Events,
    string? ErrorMessage = null,
    bool CircuitBreakerOpen = false);

public interface IPreMatchGoalExpectationResolver
{
    Task<(double LambdaHome, double LambdaAway, string Source)?> ResolveAsync(
        string fixtureKey,
        DateOnly matchLocalDate,
        string homeTeam,
        string awayTeam,
        string league,
        CancellationToken cancellationToken = default);
}

public interface ILiveModelOrchestrator
{
    Task OnStateChangedAsync(
        LiveMatchTrack track,
        LiveMatchStateSnapshot? previousState,
        CancellationToken cancellationToken = default);
}

public interface ILiveSettlementService
{
    Task<int> SettleTrackAsync(LiveMatchTrack track, CancellationToken cancellationToken = default);
    Task<int> SettlePendingAsync(CancellationToken cancellationToken = default);
}

public interface ILiveModelEvaluationService
{
    Task<IReadOnlyList<LiveMarketGateReport>> EvaluateAllMarketsAsync(
        bool persistGateStates = false,
        CancellationToken cancellationToken = default);
}

public interface ILiveTrackerQueries
{
    Task<LiveDashboardState> GetDashboardStateAsync(CancellationToken cancellationToken = default);
}
