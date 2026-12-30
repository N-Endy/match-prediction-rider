using System.Globalization;
using System.Text.Json;
using MatchPredictor.Domain.Models;

namespace MatchPredictor.Infrastructure.Services;

/// <summary>
/// Pure parser for LiveScore's public daily soccer scoreboard JSON feed
/// (https://prod-public-api.livescore.com/v1/api/app/date/soccer/{yyyyMMdd}/0).
/// Extracts live/finished FT scores, 90-minute regular-time scores, half-time scores,
/// and explicit postponed/suspended/cancelled statuses.
/// </summary>
public static class LiveScoreFeedParser
{
    public static List<AiScoreMatchScore> ParseDateFeedJson(string json)
    {
        var results = new List<AiScoreMatchScore>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return results;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("Stages", out var stages) || stages.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        var seenEventIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var stage in stages.EnumerateArray())
        {
            var country = TryGetString(stage, "Cnm");
            var leagueName = TryGetString(stage, "Snm");
            var league = BuildLeagueName(country, leagueName);

            if (!stage.TryGetProperty("Events", out var events) || events.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var ev in events.EnumerateArray())
            {
                var parsed = ParseEvent(ev, league, seenEventIds);
                if (parsed is not null)
                {
                    results.Add(parsed);
                }
            }
        }

        return results;
    }

    private static AiScoreMatchScore? ParseEvent(
        JsonElement ev,
        string league,
        HashSet<string> seenEventIds)
    {
        var eps = TryGetString(ev, "Eps").Trim();
        var phase = ClassifyPhase(eps, out var normalizedVoidStatus);
        if (phase == MatchPhase.NotStarted)
        {
            return null;
        }

        var (homeTeam, homeTeamId) = ReadTeam(ev, "T1");
        var (awayTeam, awayTeamId) = ReadTeam(ev, "T2");
        if (string.IsNullOrWhiteSpace(homeTeam) || string.IsNullOrWhiteSpace(awayTeam))
        {
            return null;
        }

        var rawEventId = TryGetString(ev, "Eid");
        var sourceEventId = string.IsNullOrWhiteSpace(rawEventId) ? null : $"livescore:{rawEventId}";
        if (!string.IsNullOrWhiteSpace(sourceEventId) && !seenEventIds.Add(sourceEventId))
        {
            return null;
        }

        var matchTime = ParseEsdUtc(ev) ?? DateTime.UtcNow;

        if (phase == MatchPhase.VoidOrPostponed)
        {
            return new AiScoreMatchScore
            {
                League = league,
                HomeTeam = homeTeam,
                AwayTeam = awayTeam,
                Score = normalizedVoidStatus,
                RegularTimeScore = null,
                HalfTimeScore = null,
                MatchTime = matchTime,
                SourceEventId = sourceEventId,
                HomeTeamId = homeTeamId,
                AwayTeamId = awayTeamId,
                BTTSLabel = false,
                IsLive = false
            };
        }

        if (!TryReadInt(ev, "Tr1", out var homeGoals) || !TryReadInt(ev, "Tr2", out var awayGoals))
        {
            return null;
        }

        var score = $"{homeGoals}:{awayGoals}";
        string? regularTimeScore = null;
        if (TryReadInt(ev, "Tr1OR", out var homeOr) && TryReadInt(ev, "Tr2OR", out var awayOr))
        {
            regularTimeScore = $"{homeOr}:{awayOr}";
        }
        else if (phase == MatchPhase.Finished && string.Equals(eps, "FT", StringComparison.OrdinalIgnoreCase))
        {
            regularTimeScore = score;
        }

        string? halfTimeScore = null;
        if (TryReadInt(ev, "Trh1", out var homeHt) && TryReadInt(ev, "Trh2", out var awayHt))
        {
            halfTimeScore = $"{homeHt}:{awayHt}";
        }

        return new AiScoreMatchScore
        {
            League = league,
            HomeTeam = homeTeam,
            AwayTeam = awayTeam,
            Score = score,
            RegularTimeScore = regularTimeScore,
            HalfTimeScore = halfTimeScore,
            MatchTime = matchTime,
            SourceEventId = sourceEventId,
            HomeTeamId = homeTeamId,
            AwayTeamId = awayTeamId,
            BTTSLabel = homeGoals > 0 && awayGoals > 0,
            IsLive = phase == MatchPhase.Live
        };
    }

    /// <summary>
    /// Parses live, half-time, scheduled, finished, and void event states including minute,
    /// stoppage time, phase, and optional red-card counts for the live tracker.
    /// </summary>
    public static List<LiveScoreEventState> ParseLiveStates(string json)
    {
        var results = new List<LiveScoreEventState>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return results;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("Stages", out var stages) || stages.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        var seenEventIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var stage in stages.EnumerateArray())
        {
            var country = TryGetString(stage, "Cnm");
            var leagueName = TryGetString(stage, "Snm");
            var league = BuildLeagueName(country, leagueName);

            if (!stage.TryGetProperty("Events", out var events) || events.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var ev in events.EnumerateArray())
            {
                var parsed = ParseLiveEventState(ev, league, seenEventIds);
                if (parsed is not null)
                {
                    results.Add(parsed);
                }
            }
        }

        return results;
    }

    private static LiveScoreEventState? ParseLiveEventState(
        JsonElement ev,
        string league,
        HashSet<string> seenEventIds)
    {
        var (homeTeam, _) = ReadTeam(ev, "T1");
        var (awayTeam, _) = ReadTeam(ev, "T2");
        if (string.IsNullOrWhiteSpace(homeTeam) || string.IsNullOrWhiteSpace(awayTeam))
        {
            return null;
        }

        var rawEventId = TryGetString(ev, "Eid");
        var eventId = string.IsNullOrWhiteSpace(rawEventId) ? string.Empty : $"livescore:{rawEventId}";
        if (!string.IsNullOrWhiteSpace(eventId) && !seenEventIds.Add(eventId))
        {
            return null;
        }

        var eps = TryGetString(ev, "Eps").Trim();
        var (phase, minute, stoppage) = ParseLivePhaseAndMinute(eps);
        var kickoffUtc = ParseEsdUtc(ev) ?? DateTime.UtcNow;

        TryReadInt(ev, "Tr1", out var homeGoals);
        TryReadInt(ev, "Tr2", out var awayGoals);

        int? htHome = TryReadInt(ev, "Trh1", out var h1) ? h1 : null;
        int? htAway = TryReadInt(ev, "Trh2", out var a1) ? a1 : null;

        string? regularTimeScore = null;
        if (TryReadInt(ev, "Tr1OR", out var homeOr) && TryReadInt(ev, "Tr2OR", out var awayOr))
        {
            regularTimeScore = $"{homeOr}:{awayOr}";
        }
        else if (phase == LivePhase.Finished && string.Equals(eps, "FT", StringComparison.OrdinalIgnoreCase))
        {
            regularTimeScore = $"{homeGoals}:{awayGoals}";
        }

        var homeRedCards = ReadRedCards(ev, "T1", "Tr1R");
        var awayRedCards = ReadRedCards(ev, "T2", "Tr2R");

        return new LiveScoreEventState(
            eventId,
            league,
            homeTeam,
            awayTeam,
            kickoffUtc,
            eps,
            phase,
            minute,
            stoppage,
            homeGoals,
            awayGoals,
            htHome,
            htAway,
            homeRedCards,
            awayRedCards,
            regularTimeScore);
    }

    internal static (LivePhase Phase, int? Minute, int? StoppageMinute) ParseLivePhaseAndMinute(string? epsRaw)
    {
        var eps = (epsRaw ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(eps))
        {
            return (LivePhase.Unknown, null, null);
        }

        var lower = eps.ToLowerInvariant();
        if (lower is "ns" or "tba" or "tbd" or "sched")
        {
            return (LivePhase.Scheduled, null, null);
        }

        if (lower is "postp." or "postp" or "postponed" or "pst"
            or "susp." or "susp" or "suspended"
            or "canc." or "canc" or "cancelled" or "canceled"
            or "aband." or "abandoned" or "abd" or "abd."
            or "int." or "int" or "interrupted"
            or "awd" or "wo" or "w.o.")
        {
            return (LivePhase.Void, null, null);
        }

        if (lower is "ft" or "aet" or "ap" or "after et" or "after pen." or "after pen" or "pen.")
        {
            return (LivePhase.Finished, 90, null);
        }

        if (lower == "ht")
        {
            return (LivePhase.HalfTime, 45, null);
        }

        if (lower is "et" or "bt" or "p")
        {
            return (LivePhase.ExtraTime, 90, null);
        }

        if (lower == "1h")
        {
            return (LivePhase.FirstHalf, null, null);
        }

        if (lower == "2h")
        {
            return (LivePhase.SecondHalf, null, null);
        }

        // Minute strings: "38'", "45+2'", "90+4'", "105+1'"
        var stripped = eps.TrimEnd('\'', ' ');
        var plusIdx = stripped.IndexOf('+');
        if (plusIdx > 0)
        {
            var basePart = stripped[..plusIdx].Trim();
            var stopPart = stripped[(plusIdx + 1)..].Trim();
            if (int.TryParse(basePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var baseMin))
            {
                int? stopMin = int.TryParse(stopPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s >= 0 ? s : null;
                var phase = baseMin <= 45 ? LivePhase.FirstHalf : baseMin <= 90 ? LivePhase.SecondHalf : LivePhase.ExtraTime;
                return (phase, baseMin, stopMin);
            }
        }
        else if (int.TryParse(stripped, NumberStyles.Integer, CultureInfo.InvariantCulture, out var min))
        {
            var phase = min <= 45 ? LivePhase.FirstHalf : min <= 90 ? LivePhase.SecondHalf : LivePhase.ExtraTime;
            return (phase, min, null);
        }

        if (lower == "live")
        {
            return (LivePhase.FirstHalf, null, null);
        }

        return (LivePhase.Unknown, null, null);
    }

    private static int ReadRedCards(JsonElement ev, string teamProp, string directCounterProp)
    {
        if (TryReadInt(ev, directCounterProp, out var direct) && direct >= 0)
        {
            return Math.Min(direct, 5);
        }

        if (ev.TryGetProperty(teamProp, out var arr) &&
            arr.ValueKind == JsonValueKind.Array &&
            arr.GetArrayLength() > 0 &&
            TryReadInt(arr[0], "Rc", out var teamRc) &&
            teamRc >= 0)
        {
            return Math.Min(teamRc, 5);
        }

        return 0;
    }

    internal static MatchPhase ClassifyPhase(string? epsRaw, out string normalizedVoidStatus)
    {
        normalizedVoidStatus = string.Empty;
        var eps = (epsRaw ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(eps))
        {
            return MatchPhase.NotStarted;
        }

        var lower = eps.ToLowerInvariant();
        if (lower is "ns" or "tba" or "tbd" or "sched")
        {
            return MatchPhase.NotStarted;
        }

        if (lower is "postp." or "postp" or "postponed" or "pst")
        {
            normalizedVoidStatus = "Postp.";
            return MatchPhase.VoidOrPostponed;
        }

        if (lower is "susp." or "susp" or "suspended")
        {
            normalizedVoidStatus = "Susp.";
            return MatchPhase.VoidOrPostponed;
        }

        if (lower is "canc." or "canc" or "cancelled" or "canceled")
        {
            normalizedVoidStatus = "Canc.";
            return MatchPhase.VoidOrPostponed;
        }

        if (lower is "aband." or "abandoned" or "abd" or "abd.")
        {
            normalizedVoidStatus = "Abd.";
            return MatchPhase.VoidOrPostponed;
        }

        if (lower is "int." or "int" or "interrupted")
        {
            normalizedVoidStatus = "Susp.";
            return MatchPhase.VoidOrPostponed;
        }

        if (lower is "awd" or "wo" or "w.o.")
        {
            normalizedVoidStatus = "AWD";
            return MatchPhase.VoidOrPostponed;
        }

        if (lower is "ft" or "aet" or "ap" or "after et" or "after pen." or "after pen" or "pen.")
        {
            return MatchPhase.Finished;
        }

        if (lower is "ht" or "et" or "bt" or "p" or "live" || lower.EndsWith('\''))
        {
            return MatchPhase.Live;
        }

        return MatchPhase.NotStarted;
    }

    private static DateTime? ParseEsdUtc(JsonElement ev)
    {
        if (!ev.TryGetProperty("Esd", out var esdProp))
        {
            return null;
        }

        var raw = esdProp.ValueKind switch
        {
            JsonValueKind.Number => esdProp.GetRawText(),
            JsonValueKind.String => esdProp.GetString(),
            _ => null
        };

        if (string.IsNullOrWhiteSpace(raw) || raw.Length != 14)
        {
            return null;
        }

        return DateTime.TryParseExact(
            raw,
            "yyyyMMddHHmmss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var dt)
            ? dt
            : null;
    }

    private static (string Name, string? Id) ReadTeam(JsonElement ev, string propertyName)
    {
        if (!ev.TryGetProperty(propertyName, out var arr) ||
            arr.ValueKind != JsonValueKind.Array ||
            arr.GetArrayLength() == 0)
        {
            return (string.Empty, null);
        }

        var first = arr[0];
        var name = TryGetString(first, "Nm");
        var id = TryGetString(first, "ID");
        return (name, string.IsNullOrWhiteSpace(id) ? null : id);
    }

    private static string BuildLeagueName(string country, string stageName)
    {
        if (string.IsNullOrWhiteSpace(country))
        {
            return stageName;
        }

        if (string.IsNullOrWhiteSpace(stageName))
        {
            return country;
        }

        return $"{country} - {stageName}";
    }

    private static string TryGetString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
        {
            return string.Empty;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => prop.GetRawText(),
            _ => string.Empty
        };
    }

    private static bool TryReadInt(JsonElement obj, string name, out int value)
    {
        value = 0;
        if (!obj.TryGetProperty(name, out var prop))
        {
            return false;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out value))
        {
            return true;
        }

        if (prop.ValueKind == JsonValueKind.String &&
            int.TryParse(prop.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        return false;
    }

    internal enum MatchPhase
    {
        NotStarted,
        Live,
        Finished,
        VoidOrPostponed
    }
}
