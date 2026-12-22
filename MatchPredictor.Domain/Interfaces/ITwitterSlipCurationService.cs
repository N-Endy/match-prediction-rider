using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Interfaces;

public interface ITwitterSlipCurationService
{
    Task<TwitterStudioViewDto> GetStudioViewAsync(DateOnly? targetDate = null, CancellationToken ct = default);

    Task<TwitterStudioViewDto> GenerateOrRefreshSlateAsync(
        DateOnly? targetDate = null,
        string? onlySlotKind = null,
        bool forceUnlock = false,
        CancellationToken ct = default);

    Task<TwitterPromoTicketRecord?> TogglePostedAsync(int ticketId, CancellationToken ct = default);

    Task<TwitterPromoTicketRecord?> SettleLegManuallyAsync(
        int legId,
        string status,
        string? settledScore = null,
        CancellationToken ct = default);

    Task<int> SettlePendingTicketsAsync(CancellationToken ct = default);
}
