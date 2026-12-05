namespace MatchPredictor.Domain.Models;

/// <summary>
/// Persistent PostgreSQL L2 cache entry for SportyBet fixture cards and tournament lists
/// so container restarts and deployments without Redis do not wipe cached SportyBet data.
/// </summary>
public class SportyBetCacheEntry
{
    public string CacheKey { get; set; } = string.Empty;
    public string PayloadJson { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; }
}
