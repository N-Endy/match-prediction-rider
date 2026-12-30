namespace MatchPredictor.Domain.Models;

/// <summary>
/// Compares the raw sports-ai.dev Excel source pick against the application's final
/// calibrated prediction for a fixture and market group, frozen at kickoff and settled at FT.
/// </summary>
public class SourceComparison
{
    public int Id { get; set; }
    public string FixtureKey { get; set; } = string.Empty;
    public DateOnly MatchLocalDate { get; set; }
    public DateTime? MatchDateTimeUtc { get; set; }
    public string League { get; set; } = string.Empty;
    public string HomeTeam { get; set; } = string.Empty;
    public string AwayTeam { get; set; } = string.Empty;

    public ComparisonMarketGroup MarketGroup { get; set; }

    public string SourcePick { get; set; } = string.Empty;
    public double? SourceP1 { get; set; }
    public double? SourceP2 { get; set; }
    public double? SourceP3 { get; set; }

    public string AppPick { get; set; } = string.Empty;
    public double? AppP1 { get; set; }
    public double? AppP2 { get; set; }
    public double? AppP3 { get; set; }
    public string? AppPublishedPick { get; set; }

    public ComparisonAgreement AgreementType { get; set; }
    public double ConvictionDeltaPp { get; set; }

    public Guid PredictionRunId { get; set; }
    public int RevisionCount { get; set; } = 1;
    public bool IsFrozen { get; set; }
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public string? ActualScore { get; set; }
    public bool IsVoid { get; set; }
    public bool? SourceCorrect { get; set; }
    public bool? AppCorrect { get; set; }
    public double? SourceBrier { get; set; }
    public double? AppBrier { get; set; }
    public DateTime? SettledAtUtc { get; set; }
}
