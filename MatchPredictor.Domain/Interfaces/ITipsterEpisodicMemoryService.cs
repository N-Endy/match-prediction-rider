using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Interfaces;

public interface ITipsterEpisodicMemoryService
{
    Task<int> SettlePendingOperationsTicketsAsync(CancellationToken ct = default);

    Task<TipsterEpisodicMemoryDto> BuildEpisodicMemoryAsync(
        int windowDays = 30,
        CancellationToken ct = default);
}
