using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Interfaces;

public interface IMarketPublishReadinessService
{
    /// <summary>
    /// Evaluates the Over 0.5 Half-Time shadow readiness gates, persists the updated
    /// <see cref="MarketPublishGateState"/>, and returns the latest readiness snapshot.
    /// </summary>
    Task<Over05HalfTimeReadinessResult> EvaluateAndPersistOver05HalfTimeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the latest readiness snapshot (combining live stats with persisted promotion state)
    /// without mutating database state.
    /// </summary>
    Task<Over05HalfTimeReadinessResult> GetOver05HalfTimeReadinessAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Synchronous fast check used by prediction generation to determine whether
    /// <see cref="PredictionMarket.Over05HalfTime"/> is currently allowed to publish.
    /// </summary>
    bool IsOver05HalfTimePublishingEnabled();
}
