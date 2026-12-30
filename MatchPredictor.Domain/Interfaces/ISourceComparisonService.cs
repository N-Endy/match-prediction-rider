using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Interfaces;

public interface ISourceComparisonService
{
    Task<int> CaptureAsync(
        IReadOnlyList<MatchData> generationMatches,
        IReadOnlyList<PredictionCandidate> forecastCandidates,
        IReadOnlyList<PredictionCandidate> publishedCandidates,
        PredictionRun run,
        CancellationToken cancellationToken = default);

    Task<int> SettlePendingAsync(CancellationToken cancellationToken = default);
}

public interface ISourceComparisonQueries
{
    Task<IReadOnlyList<SourceComparisonFixtureView>> GetFixturesForDateAsync(
        SourceComparisonFilter filter,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetLeaguesForDateAsync(
        DateOnly date,
        CancellationToken cancellationToken = default);

    Task<SourceComparisonScoreboard> GetScoreboardAsync(
        int windowDays = 30,
        CancellationToken cancellationToken = default);
}
