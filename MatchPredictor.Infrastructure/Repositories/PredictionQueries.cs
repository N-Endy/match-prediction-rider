using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;

namespace MatchPredictor.Infrastructure.Repositories;

public class PredictionQueries : IPredictionQueries
{
    private readonly ApplicationDbContext _context;

    public PredictionQueries(ApplicationDbContext context)
    {
        _context = context;
    }

    public Task<IReadOnlyList<Prediction>> GetBTTSAsync(DateTime date) =>
        GetByCategoryAsync(date, "BothTeamsScore");

    public Task<IReadOnlyList<Prediction>> GetOver25Async(DateTime date) =>
        GetByCategoryAsync(date, "Over2.5Goals");

    public Task<IReadOnlyList<Prediction>> GetUnder25Async(DateTime date) =>
        GetByCategoryAsync(date, "Under2.5Goals");

    public Task<IReadOnlyList<Prediction>> GetStraightWinAsync(DateTime date) =>
        GetByCategoryAsync(date, "StraightWin");

    public Task<IReadOnlyList<Prediction>> GetDrawAsync(DateTime date) =>
        GetByCategoryAsync(date, "Draw");

    public Task<IReadOnlyList<Prediction>> GetOver15Async(DateTime date) =>
        GetByCategoryAsync(date, "Over1.5Goals");

    public Task<IReadOnlyList<Prediction>> GetDoubleChanceAsync(DateTime date) =>
        GetByCategoryAsync(date, "DoubleChance");

    public Task<IReadOnlyList<Prediction>> GetOver05HalfTimeAsync(DateTime date) =>
        GetByCategoryAsync(date, "Over0.5HT");

    public async Task<IReadOnlyList<Prediction>> GetRecentSettledPublishedAsync(int days = 30)
    {
        var windowDays = Math.Clamp(days, 1, 90);
        var todayLocal = DateOnly.FromDateTime(DateTimeProvider.GetLocalTime());
        var fromLocal = todayLocal.AddDays(-(windowDays - 1));

        var candidates = await _context.Predictions
            .AsNoTracking()
            .Where(p =>
                p.IsCurrentRevision &&
                p.WasPublished &&
                p.MatchLocalDate >= fromLocal &&
                p.MatchLocalDate <= todayLocal &&
                p.ActualScore != null &&
                p.ActualScore != "")
            .ToListAsync();

        return candidates
            .Where(p => !UnsupportedFixtureFilter.IsBookingsFixture(p.HomeTeam, p.AwayTeam))
            .Where(p => !string.Equals(p.PredictionCategory, "Over0.5HT", StringComparison.OrdinalIgnoreCase)
                        || !string.IsNullOrWhiteSpace(p.HalfTimeScore)
                        || !string.IsNullOrWhiteSpace(p.ActualOutcome))
            .OrderByDescending(p => p.MatchLocalDate)
            .ThenByDescending(p => p.MatchLocalTime ?? DateTimeProvider.ParseLocalTimeOrNull(p.Time))
            .ThenBy(p => p.League)
            .ThenBy(p => p.HomeTeam)
            .ToList();
    }

    private async Task<IReadOnlyList<Prediction>> GetByCategoryAsync(DateTime date, string category)
    {
        var localDate = DateOnly.FromDateTime(date);

        var filteredPredictions = await _context.Predictions
            .AsNoTracking()
            .Where(p => p.PredictionCategory == category && p.MatchLocalDate == localDate && p.IsCurrentRevision)
            .ToListAsync();

        var list = filteredPredictions
            .Where(p => !UnsupportedFixtureFilter.IsBookingsFixture(p.HomeTeam, p.AwayTeam))
            .OrderBy(p => p.MatchLocalTime ?? DateTimeProvider.ParseLocalTimeOrNull(p.Time))
            .ThenBy(p => p.League)
            .ThenBy(p => p.HomeTeam)
            .ToList();

        return list
            .DistinctBy(p => !string.IsNullOrWhiteSpace(p.FixtureKey)
                ? p.FixtureKey
                : $"{Normalize(p.League)}|{Normalize(p.HomeTeam)}|{Normalize(p.AwayTeam)}|{p.MatchLocalDate}")
            .ToList();
    }

    private static string Normalize(string? value)
    {
        return (value ?? string.Empty).Trim().ToLowerInvariant();
    }
}
