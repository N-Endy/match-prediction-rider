using MatchPredictor.Domain.Models;

namespace MatchPredictor.Application.Helpers;

public static class SourceMarketFixtureMatcher
{
    private static readonly TimeSpan TightKickoffWindow = TimeSpan.FromMinutes(90);
    private static readonly TimeSpan LooseKickoffWindow = TimeSpan.FromHours(3);
    private static readonly TimeSpan MaxKickoffWindow = TimeSpan.FromHours(8);

    public static SourceMarketFixture? FindBestFixture(
        IEnumerable<SourceMarketFixture> fixtures,
        string? homeTeam,
        string? awayTeam,
        string? league,
        DateTime? scheduledUtc,
        IReadOnlyDictionary<string, int>? aliasLookup = null)
    {
        SourceMarketFixture? bestFixture = null;
        var bestScore = 0.0;

        foreach (var fixture in fixtures)
        {
            var homeMatch = TeamAliasMatchHelper.GetTeamMatchResult(
                homeTeam ?? string.Empty,
                fixture.HomeTeam,
                league,
                fixture.League,
                aliasLookup);
            if (!homeMatch.IsMatch)
                continue;

            var awayMatch = TeamAliasMatchHelper.GetTeamMatchResult(
                awayTeam ?? string.Empty,
                fixture.AwayTeam,
                league,
                fixture.League,
                aliasLookup);
            if (!awayMatch.IsMatch)
                continue;

            var score = homeMatch.Score + awayMatch.Score;
            if (!string.IsNullOrWhiteSpace(league) && !string.IsNullOrWhiteSpace(fixture.League))
            {
                score += ScoreMatchingHelper.GetLeagueMatchScore(league, fixture.League) * 0.2;
            }

            if (scheduledUtc.HasValue && fixture.MatchTimeUtc.HasValue)
            {
                var kickoffDelta = (fixture.MatchTimeUtc.Value - scheduledUtc.Value).Duration();
                if (kickoffDelta > MaxKickoffWindow)
                    continue;

                if (kickoffDelta <= TightKickoffWindow)
                {
                    score += 0.25;
                }
                else if (kickoffDelta <= LooseKickoffWindow)
                {
                    score += 0.10;
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestFixture = fixture;
            }
        }

        // Both teams already passed IsMatch; combined score only ranks candidates.
        return bestFixture;
    }

    /// <summary>
    /// Returns true when at least one SportyBet fixture belongs to a league compatible with
    /// <paramref name="predictionLeague"/>, distinguishing genuine team-matching misses from
    /// youth/lower-tier competitions that SportyBet does not list at all.
    /// </summary>
    public static bool HasLeagueCoverage(
        IEnumerable<string> availableFixtureLeagues,
        string? predictionLeague)
    {
        if (string.IsNullOrWhiteSpace(predictionLeague))
        {
            return false;
        }

        foreach (var fixtureLeague in availableFixtureLeagues)
        {
            if (!string.IsNullOrWhiteSpace(fixtureLeague) &&
                ScoreMatchingHelper.GetLeagueMatchScore(predictionLeague, fixtureLeague) >= 0.6)
            {
                return true;
            }
        }

        return false;
    }
}
