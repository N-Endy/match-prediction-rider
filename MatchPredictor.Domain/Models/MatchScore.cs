using System;

namespace MatchPredictor.Domain.Models;

public class MatchScore
{
    public int Id { get; set; }
    public string League { get; set; } = string.Empty;
    public string HomeTeam { get; set; } = string.Empty;
    public string AwayTeam { get; set; } = string.Empty;
    public string Score { get; set; } = string.Empty;
    public DateTime MatchTime { get; set; }
    public DateOnly MatchLocalDate { get; set; }
    public string HomeTeamKey { get; set; } = string.Empty;
    public string AwayTeamKey { get; set; } = string.Empty;
    public string LeagueKey { get; set; } = string.Empty;
    public bool BTTSLabel { get; set; }
    public bool IsLive { get; set; }
    public string? RegularTimeScore { get; set; }
    public string? HalfTimeScore { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool IsExtraTime { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? DetailPath { get; set; }
}
