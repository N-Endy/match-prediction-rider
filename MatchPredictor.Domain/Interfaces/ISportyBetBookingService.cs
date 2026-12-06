using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Interfaces;

public interface ISportyBetBookingService
{
    Task<BookingResult> BookGamesAsync(List<BookingSelection> selections);
    Task<int> WarmUpTodayFixturesCacheAsync(CancellationToken ct = default) => Task.FromResult(0);
}
