namespace MatchPredictor.Domain.Models;

public class OperationsDossierRecord
{
    public int Id { get; set; }
    public DateOnly SlateDate { get; set; }
    public DateTime GeneratedAtUtc { get; set; }
    public string SlateGrade { get; set; } = string.Empty;
    public string EngineMode { get; set; } = string.Empty;
    public decimal TotalDailyRiskBudgetPercent { get; set; }
    public int TotalFixturesAnalyzed { get; set; }
    public int PublishedPicksCount { get; set; }
    public string ExecutiveSummary { get; set; } = string.Empty;
    public List<OperationsTicketRecord> Tickets { get; set; } = [];
}

public class OperationsTicketRecord
{
    public int Id { get; set; }
    public int OperationsDossierRecordId { get; set; }
    public OperationsDossierRecord Dossier { get; set; } = null!;
    public DateOnly SlateDate { get; set; }
    public OperationsPillarKind PillarKind { get; set; }
    public string Title { get; set; } = string.Empty;
    public string EngineMode { get; set; } = string.Empty;
    public decimal CombinedOdds { get; set; }
    public decimal ModelProbability { get; set; }
    public decimal ImpliedProbability { get; set; }
    public decimal EdgePercent { get; set; }
    public decimal RecommendedUnits { get; set; }
    public bool IsPreserved { get; set; }
    public string Status { get; set; } = "Pending"; // Pending, Won, Lost, Void
    public decimal RealizedUnitsPnl { get; set; }
    public DateTime? SettledAtUtc { get; set; }
    public List<OperationsTicketLegRecord> Legs { get; set; } = [];
}

public class OperationsTicketLegRecord
{
    public int Id { get; set; }
    public int OperationsTicketRecordId { get; set; }
    public OperationsTicketRecord Ticket { get; set; } = null!;
    public int PredictionId { get; set; }
    public string FixtureKey { get; set; } = string.Empty;
    public string HomeTeam { get; set; } = string.Empty;
    public string AwayTeam { get; set; } = string.Empty;
    public string League { get; set; } = string.Empty;
    public string Market { get; set; } = string.Empty;
    public string PredictedOutcome { get; set; } = string.Empty;
    public decimal Odds { get; set; }
    public decimal ModelProbability { get; set; }
    public string Status { get; set; } = "Pending"; // Pending, Won, Lost, Void
    public DateTime? SettledAtUtc { get; set; }
}
