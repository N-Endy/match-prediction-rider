namespace MatchPredictor.Domain.Interfaces;

/// <summary>
/// Invalidates cached betslip sets, value singles, and public output cache entries
/// immediately after scheduled or on-demand betslip generation runs.
/// </summary>
public interface IBetslipCacheInvalidator
{
    void InvalidateAllBetslipCaches();
}
