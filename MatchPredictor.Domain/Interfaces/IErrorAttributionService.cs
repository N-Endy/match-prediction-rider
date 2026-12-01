using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Interfaces;

public interface IErrorAttributionService
{
    Task<int> RunNightlyAttributionAsync(CancellationToken ct = default);

    Task<SelfAwarenessSummaryDto> GetSelfAwarenessSummaryAsync(
        int lookbackDays = 30,
        CancellationToken ct = default);
}
