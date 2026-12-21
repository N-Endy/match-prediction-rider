namespace MatchPredictor.Domain.Models;

public static class TwitterPromoSlotKinds
{
    public const string DailySafe = "DailySafe";
    public const string SmartAcca = "SmartAcca";
    public const string ValueSingle = "ValueSingle";

    public static readonly string[] Ordered = [DailySafe, SmartAcca, ValueSingle];

    public static string ToDisplayName(string slotKind) => slotKind switch
    {
        DailySafe => "Daily Safe",
        SmartAcca => "Smart Acca",
        ValueSingle => "Value Single",
        _ => slotKind
    };

    public static string ToTargetOddsBand(string slotKind) => slotKind switch
    {
        DailySafe => "2.0x–3.0x",
        SmartAcca => "5.0x–10.0x",
        ValueSingle => "2.2x–3.8x",
        _ => string.Empty
    };
}

public class TwitterPromoTicketRecord
{
    public int Id { get; set; }
    public DateOnly SlateDate { get; set; }
    public string SlotKind { get; set; } = TwitterPromoSlotKinds.DailySafe;
    public string Title { get; set; } = string.Empty;
    public string Status { get; set; } = "Pending"; // Pending, Won, Lost, Void, Skipped
    public decimal CombinedOdds { get; set; }
    public decimal EstimatedHitProbability { get; set; }
    public int LegCount { get; set; }
    public string? BookingCode { get; set; }
    public string? BookingUrl { get; set; }
    public int BookedCount { get; set; }
    public string DiagnosticsReceiptJson { get; set; } = "{}";
    public string PreMatchTweetText { get; set; } = string.Empty;
    public string? SkipReason { get; set; }
    public bool IsPostedToTwitter { get; set; }
    public DateTime? PostedAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? SettledAtUtc { get; set; }
    public decimal? RealizedUnitsPnl { get; set; }
    public List<TwitterPromoTicketLegRecord> Legs { get; set; } = [];
}

public class TwitterPromoTicketLegRecord
{
    public int Id { get; set; }
    public int TwitterPromoTicketId { get; set; }
    public TwitterPromoTicketRecord Ticket { get; set; } = null!;
    public int PredictionId { get; set; }
    public string FixtureKey { get; set; } = string.Empty;
    public string HomeTeam { get; set; } = string.Empty;
    public string AwayTeam { get; set; } = string.Empty;
    public string League { get; set; } = string.Empty;
    public DateTime? KickoffUtc { get; set; }
    public string KickoffLocalLabel { get; set; } = string.Empty;
    public string MarketCategory { get; set; } = string.Empty;
    public string PredictedOutcome { get; set; } = string.Empty;
    public decimal DecimalOdds { get; set; }
    public decimal CalibratedProbability { get; set; }
    public decimal? BookmakerProbability { get; set; }
    public bool HasStatisticalSignal { get; set; }
    public bool IsHotLeagueSlice { get; set; }
    public string Status { get; set; } = "Pending"; // Pending, Won, Lost, Void
    public string? SettledScore { get; set; }
    public DateTime? SettledAtUtc { get; set; }
}

public sealed class TwitterDiagnosticsReceipt
{
    public int TotalUpcomingPublished { get; set; }
    public int ExcludedKickoffSoon { get; set; }
    public int ExcludedRiskBlocked { get; set; }
    public int ExcludedColdPocket { get; set; }
    public int ExcludedBookmakerDivergence { get; set; }
    public int ExcludedNegativeSteam { get; set; }
    public int ExcludedUnpriced { get; set; }
    public int CleanCandidatesAvailable { get; set; }
    public int StatBackedLegCount { get; set; }
    public int HotSliceLegCount { get; set; }
    public decimal MaxBookmakerGapPercent { get; set; }
    public decimal AverageCalibratedPercent { get; set; }
    public string SummaryLine { get; set; } = string.Empty;
}

public sealed class TwitterSlotLedgerStatDto
{
    public string SlotKind { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int SettledCount { get; set; }
    public int WonCount { get; set; }
    public int LostCount { get; set; }
    public int VoidCount { get; set; }
    public decimal WinRatePercent { get; set; }
    public decimal NetUnitsPnl { get; set; }
    public decimal RoiPercent { get; set; }
}

public sealed class TwitterLedgerSummaryDto
{
    public int WindowDays { get; set; } = 30;
    public int TotalSettled { get; set; }
    public int WonCount { get; set; }
    public int LostCount { get; set; }
    public int VoidCount { get; set; }
    public int PendingCount { get; set; }
    public int PostedSettledCount { get; set; }
    public int PostedWonCount { get; set; }
    public decimal WinRatePercent { get; set; }
    public decimal PostedWinRatePercent { get; set; }
    public decimal NetUnitsPnl { get; set; }
    public decimal RoiPercent { get; set; }
    public int CurrentWinStreak { get; set; }
    public List<TwitterSlotLedgerStatDto> SlotBreakdown { get; set; } = [];
}

public sealed class TwitterStudioViewDto
{
    public DateOnly SlateDate { get; set; }
    public string SlateDateLabel { get; set; } = string.Empty;
    public string DefaultBrandUrl { get; set; } = "matchpredictor.dev";
    public string ConfiguredHandle { get; set; } = string.Empty;
    public List<TwitterPromoTicketRecord> TodayTickets { get; set; } = [];
    public List<TwitterPromoTicketRecord> RecentHistory { get; set; } = [];
    public TwitterLedgerSummaryDto Ledger30d { get; set; } = new();
    public TwitterDiagnosticsReceipt? LatestFunnel { get; set; }
    public string WeeklyRecapTweetText { get; set; } = string.Empty;
}
