using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Interfaces;

public interface IBetslipGenerationService
{
    Task GenerateDailyBetslipsAsync(string? runLabel = null);

    Task GeneratePrivateSynergySlipsOnlyAsync(CancellationToken ct = default)
        => GenerateDailyBetslipsAsync();

    Task<Betslip?> RebookPrivateSlipAsync(int betslipId, CancellationToken ct = default)
        => Task.FromResult<Betslip?>(null);
}
