using System.Globalization;
using System.Text;
using MatchPredictor.Domain.Models;

namespace MatchPredictor.Application.Helpers;

public static class TwitterTweetFormatter
{
    public static string BuildPreMatchTweet(
        TwitterPromoTicketRecord ticket,
        TwitterDiagnosticsReceipt? receipt,
        string brandUrl = "matchpredictor.dev",
        string? twitterHandle = null)
    {
        if (string.Equals(ticket.Status, "Skipped", StringComparison.OrdinalIgnoreCase) || ticket.Legs.Count == 0)
        {
            return $"No clean {TwitterPromoSlotKinds.ToDisplayName(ticket.SlotKind)} play today — diagnostics filters protected the bankroll. Live signals: https://{NormalizeBrandUrl(brandUrl)}";
        }

        var url = NormalizeBrandUrl(brandUrl);
        var slotEmoji = ticket.SlotKind switch
        {
            TwitterPromoSlotKinds.DailySafe => "🛡️",
            TwitterPromoSlotKinds.SmartAcca => "⚡",
            TwitterPromoSlotKinds.ValueSingle => "🎯",
            _ => "📊"
        };

        var slotName = TwitterPromoSlotKinds.ToDisplayName(ticket.SlotKind).ToUpperInvariant();
        var sb = new StringBuilder();
        sb.AppendLine($"{slotEmoji} {slotName} · {ticket.CombinedOdds.ToString("0.00", CultureInfo.InvariantCulture)}x ({ticket.SlateDate.ToString("dd MMM", CultureInfo.InvariantCulture)})");
        sb.AppendLine();

        foreach (var leg in ticket.Legs.OrderBy(l => l.KickoffUtc ?? DateTime.MaxValue))
        {
            var pickLabel = FormatShortPick(leg.MarketCategory, leg.PredictedOutcome);
            sb.AppendLine($"• {leg.HomeTeam} vs {leg.AwayTeam} — {pickLabel} ({leg.DecimalOdds.ToString("0.00", CultureInfo.InvariantCulture)})");
        }

        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(ticket.BookingCode))
        {
            sb.AppendLine($"🎟️ SportyBet Code: {ticket.BookingCode}");
        }

        var receiptBits = new List<string> { "0 cold pockets", "Bookmaker-aligned" };
        if (receipt is not null && receipt.StatBackedLegCount > 0)
        {
            receiptBits.Add($"{receipt.StatBackedLegCount}/{ticket.LegCount} stat-backed");
        }

        sb.AppendLine($"📊 {string.Join(" · ", receiptBits)}");
        sb.Append($"🔗 Full analytics & live picks: https://{url}");

        var handle = NormalizeHandle(twitterHandle);
        if (!string.IsNullOrWhiteSpace(handle))
        {
            sb.Append($" | {handle}");
        }

        return sb.ToString();
    }

    public static string BuildSettledWinTweet(
        TwitterPromoTicketRecord ticket,
        TwitterLedgerSummaryDto? ledger,
        string brandUrl = "matchpredictor.dev",
        string? twitterHandle = null)
    {
        var url = NormalizeBrandUrl(brandUrl);
        var slotName = TwitterPromoSlotKinds.ToDisplayName(ticket.SlotKind).ToUpperInvariant();
        var sb = new StringBuilder();
        sb.AppendLine($"✅ BOOM! {slotName} LANDED @ {ticket.CombinedOdds.ToString("0.00", CultureInfo.InvariantCulture)}x ({ticket.SlateDate.ToString("dd MMM", CultureInfo.InvariantCulture)})");
        sb.AppendLine();

        foreach (var leg in ticket.Legs.OrderBy(l => l.KickoffUtc ?? DateTime.MaxValue))
        {
            var icon = leg.Status == "Void" ? "⚪" : "✅";
            var scorePart = !string.IsNullOrWhiteSpace(leg.SettledScore) ? $" [{leg.SettledScore}]" : string.Empty;
            sb.AppendLine($"{icon} {leg.HomeTeam} vs {leg.AwayTeam} — {FormatShortPick(leg.MarketCategory, leg.PredictedOutcome)}{scorePart}");
        }

        sb.AppendLine();
        if (ledger is not null && ledger.TotalSettled > 0)
        {
            var sign = ledger.NetUnitsPnl >= 0 ? "+" : string.Empty;
            sb.AppendLine($"📈 30d Verified: {ledger.WonCount}/{ledger.TotalSettled} won ({ledger.WinRatePercent.ToString("0.0", CultureInfo.InvariantCulture)}%) · {sign}{ledger.NetUnitsPnl.ToString("0.00", CultureInfo.InvariantCulture)}u");
        }

        sb.Append($"🔗 Today's model board: https://{url}");
        var handle = NormalizeHandle(twitterHandle);
        if (!string.IsNullOrWhiteSpace(handle))
        {
            sb.Append($" | {handle}");
        }

        return sb.ToString();
    }

    public static string BuildWeeklyRecapTweet(
        TwitterLedgerSummaryDto ledger,
        IReadOnlyList<TwitterPromoTicketRecord> last7dTickets,
        string brandUrl = "matchpredictor.dev",
        string? twitterHandle = null)
    {
        var url = NormalizeBrandUrl(brandUrl);
        var settled7d = last7dTickets
            .Where(t => t.Status is "Won" or "Lost" or "Void")
            .ToList();

        var won7d = settled7d.Count(t => t.Status == "Won");
        var decided7d = settled7d.Count(t => t.Status is "Won" or "Lost");
        var netUnits7d = settled7d.Sum(t => t.RealizedUnitsPnl ?? 0m);
        var hitRate7d = decided7d > 0 ? Math.Round(won7d * 100m / decided7d, 1) : 0m;
        var sign = netUnits7d >= 0 ? "+" : string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("📊 7-DAY VERIFIED SLIP RECAP");
        sb.AppendLine();

        if (decided7d == 0)
        {
            sb.AppendLine("Tracking fresh diagnostics-gated slips — zero deleted losses, every code verified.");
        }
        else
        {
            sb.AppendLine($"✅ Record: {won7d}/{decided7d} Won ({hitRate7d.ToString("0.0", CultureInfo.InvariantCulture)}%)");
            sb.AppendLine($"💰 Net P&L (1u flat): {sign}{netUnits7d.ToString("0.00", CultureInfo.InvariantCulture)}u");

            var biggestWin = settled7d
                .Where(t => t.Status == "Won")
                .OrderByDescending(t => t.CombinedOdds)
                .FirstOrDefault();
            if (biggestWin is not null)
            {
                sb.AppendLine($"🏆 Best Landed: {TwitterPromoSlotKinds.ToDisplayName(biggestWin.SlotKind)} @ {biggestWin.CombinedOdds.ToString("0.00", CultureInfo.InvariantCulture)}x");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Every slip filtered by live calibration, cold-pocket blocks & bookmaker alignment.");
        sb.Append($"🔗 https://{url}");

        var handle = NormalizeHandle(twitterHandle);
        if (!string.IsNullOrWhiteSpace(handle))
        {
            sb.Append($" | {handle}");
        }

        return sb.ToString();
    }

    public static string FormatShortPick(string marketCategory, string predictedOutcome)
    {
        var outcome = (predictedOutcome ?? string.Empty).Trim();
        return marketCategory switch
        {
            "DoubleChance" => $"DC {outcome}",
            "Over0.5HT" => "Over 0.5 HT",
            "Over1.5Goals" => "Over 1.5",
            "Over2.5Goals" => "Over 2.5",
            "Under2.5Goals" => "Under 2.5",
            "BothTeamsScore" => outcome.Contains("no", StringComparison.OrdinalIgnoreCase) ? "No BTTS" : "BTTS Yes",
            "Draw" => "Draw",
            _ => string.IsNullOrWhiteSpace(outcome) ? marketCategory : outcome
        };
    }

    public static string NormalizeBrandUrl(string? brandUrl)
    {
        var value = (brandUrl ?? "matchpredictor.dev").Trim();
        value = value.Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
                     .Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase)
                     .TrimEnd('/');
        return string.IsNullOrWhiteSpace(value) ? "matchpredictor.dev" : value;
    }

    public static string NormalizeHandle(string? handle)
    {
        var trimmed = (handle ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        return trimmed.StartsWith('@') ? trimmed : $"@{trimmed}";
    }
}
