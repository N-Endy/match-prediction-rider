using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.Extensions.Caching.Memory;

namespace MatchPredictor.Web.Services;

public sealed class BetslipCacheInvalidator : IBetslipCacheInvalidator
{
    private readonly IMemoryCache _cache;

    public BetslipCacheInvalidator(IMemoryCache cache)
    {
        _cache = cache;
    }

    public void InvalidateAllBetslipCaches()
    {
        CachedBetslipQueries.InvalidateToday(_cache);
    }
}

public class CachedBetslipQueries : IBetslipQueries
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(2);
    private const string CurrentCacheKey = "betslips:current";
    public const string ValueSinglesCacheKey = "betslips:value-singles:v2";

    private readonly IBetslipQueries _inner;
    private readonly IMemoryCache _cache;

    public CachedBetslipQueries(IBetslipQueries inner, IMemoryCache cache)
    {
        _inner = inner;
        _cache = cache;
    }

    public static void InvalidateToday(IMemoryCache cache)
    {
        var today = DateTimeProvider.GetLocalDate();
        cache.Remove(CurrentCacheKey);
        cache.Remove(ValueSinglesCacheKey);
        cache.Remove($"betslips:today-sets:{today:yyyy-MM-dd}");
        cache.Remove($"betslips:private-synergy-dates:60");
        cache.Remove($"betslips:private-synergy-date:{today:yyyy-MM-dd}");
        cache.Remove($"betslips:private-synergy-recent:30");
        foreach (var section in Enum.GetValues<BetslipRecordSection>())
        {
            cache.Remove($"betslips:latest:{section}");
            cache.Remove($"betslips:dates:{section}:{today.Year:D4}-{today.Month:D2}");
            cache.Remove($"betslips:history:{section}:{today:yyyy-MM-dd}");
            cache.Remove($"betslips:recent:{section}:30");
        }
    }

    public async Task<BetslipSet?> GetCurrentSetAsync(CancellationToken ct = default)
    {
        if (_cache.TryGetValue(CurrentCacheKey, out BetslipSet? cached))
        {
            return cached;
        }

        var result = await _inner.GetCurrentSetAsync(ct);
        _cache.Set(CurrentCacheKey, result, CacheTtl);
        return result;
    }

    public async Task<IReadOnlyList<BetslipSet>> GetTodaySetsAsync(CancellationToken ct = default)
    {
        var today = DateTimeProvider.GetLocalDate();
        var result = await _cache.GetOrCreateAsync(
            $"betslips:today-sets:{today:yyyy-MM-dd}",
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheTtl;
                return await _inner.GetTodaySetsAsync(ct);
            });

        return result ?? [];
    }

    public async Task<IReadOnlyList<DateOnly>> GetSlipDatesAsync(
        BetslipRecordSection section,
        int year,
        int month,
        CancellationToken ct = default)
    {
        var result = await _cache.GetOrCreateAsync(
            $"betslips:dates:{section}:{year:D4}-{month:D2}",
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheTtl;
                return await _inner.GetSlipDatesAsync(section, year, month, ct);
            });

        return result ?? [];
    }

    public Task<DateOnly?> GetLatestSlipDateAsync(
        BetslipRecordSection section,
        CancellationToken ct = default)
    {
        return _cache.GetOrCreateAsync(
            $"betslips:latest:{section}",
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheTtl;
                return await _inner.GetLatestSlipDateAsync(section, ct);
            });
    }

    public async Task<BetslipRecordsForDate> GetSlipsForDateAsync(
        BetslipRecordSection section,
        DateOnly date,
        CancellationToken ct = default)
    {
        var result = await _cache.GetOrCreateAsync(
            $"betslips:history:{section}:{date:yyyy-MM-dd}",
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheTtl;
                return await _inner.GetSlipsForDateAsync(section, date, ct);
            });

        return result ?? new BetslipRecordsForDate { Date = date, Section = section };
    }

    public async Task<IReadOnlyList<BetslipRecordsForDate>> GetRecentSlipsForSectionAsync(
        BetslipRecordSection section,
        int days = 30,
        CancellationToken ct = default)
    {
        var result = await _cache.GetOrCreateAsync(
            $"betslips:recent:{section}:{days}",
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheTtl;
                return await _inner.GetRecentSlipsForSectionAsync(section, days, ct);
            });

        return result ?? [];
    }

    public Task<(IReadOnlyDictionary<int, Prediction> PredictionsById, IReadOnlyList<Prediction> FallbackPredictions)> GetPredictionsForSlipsAsync(
        DateOnly slipDate,
        IReadOnlyCollection<Betslip> slips,
        CancellationToken ct = default)
        => _inner.GetPredictionsForSlipsAsync(slipDate, slips, ct);

    public async Task<IReadOnlyList<DateOnly>> GetPrivateSynergyDatesAsync(
        int maxDays = 60,
        CancellationToken ct = default)
    {
        var result = await _cache.GetOrCreateAsync(
            $"betslips:private-synergy-dates:{maxDays}",
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheTtl;
                return await _inner.GetPrivateSynergyDatesAsync(maxDays, ct);
            });

        return result ?? [];
    }

    public async Task<PrivateSynergyRecordsForDate> GetPrivateSynergyForDateAsync(
        DateOnly date,
        CancellationToken ct = default)
    {
        var result = await _cache.GetOrCreateAsync(
            $"betslips:private-synergy-date:{date:yyyy-MM-dd}",
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheTtl;
                return await _inner.GetPrivateSynergyForDateAsync(date, ct);
            });

        return result ?? new PrivateSynergyRecordsForDate { Date = date };
    }

    public async Task<IReadOnlyList<PrivateSynergyRecordsForDate>> GetRecentPrivateSynergyAsync(
        int days = 30,
        CancellationToken ct = default)
    {
        var result = await _cache.GetOrCreateAsync(
            $"betslips:private-synergy-recent:{days}",
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheTtl;
                return await _inner.GetRecentPrivateSynergyAsync(days, ct);
            });

        return result ?? [];
    }
}
