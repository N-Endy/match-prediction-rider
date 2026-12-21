using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Models;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class TwitterTweetFormatterTests
{
    [Fact]
    public void BuildPreMatchTweet_IncludesOddsBookingCodeReceiptAndBrandUrl()
    {
        var ticket = new TwitterPromoTicketRecord
        {
            SlateDate = new DateOnly(2026, 12, 21),
            SlotKind = TwitterPromoSlotKinds.DailySafe,
            Status = "Pending",
            CombinedOdds = 2.48m,
            LegCount = 2,
            BookingCode = "AB12CD",
            Legs =
            [
                new TwitterPromoTicketLegRecord
                {
                    HomeTeam = "Arsenal",
                    AwayTeam = "Brighton",
                    MarketCategory = "DoubleChance",
                    PredictedOutcome = "1X",
                    DecimalOdds = 1.18m,
                    KickoffUtc = new DateTime(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc)
                },
                new TwitterPromoTicketLegRecord
                {
                    HomeTeam = "Benfica",
                    AwayTeam = "Rio Ave",
                    MarketCategory = "Over1.5Goals",
                    PredictedOutcome = "Over 1.5",
                    DecimalOdds = 1.25m,
                    KickoffUtc = new DateTime(2026, 12, 21, 19, 0, 0, DateTimeKind.Utc)
                }
            ]
        };

        var receipt = new TwitterDiagnosticsReceipt { StatBackedLegCount = 2 };

        var tweet = TwitterTweetFormatter.BuildPreMatchTweet(ticket, receipt, "https://matchpredictor.dev/", "MatchPredTips");

        Assert.Contains("DAILY SAFE · 2.48x", tweet);
        Assert.Contains("Arsenal vs Brighton — DC 1X (1.18)", tweet);
        Assert.Contains("SportyBet Code: AB12CD", tweet);
        Assert.Contains("0 cold pockets · Bookmaker-aligned · 2/2 stat-backed", tweet);
        Assert.Contains("https://matchpredictor.dev | @MatchPredTips", tweet);
    }

    [Fact]
    public void BuildPreMatchTweet_WithoutHandle_UsesCleanSiteUrlOnly()
    {
        var ticket = new TwitterPromoTicketRecord
        {
            SlateDate = new DateOnly(2026, 12, 21),
            SlotKind = TwitterPromoSlotKinds.ValueSingle,
            Status = "Pending",
            CombinedOdds = 3.10m,
            LegCount = 1,
            Legs =
            [
                new TwitterPromoTicketLegRecord
                {
                    HomeTeam = "Team A",
                    AwayTeam = "Team B",
                    MarketCategory = "Draw",
                    PredictedOutcome = "Draw",
                    DecimalOdds = 3.10m
                }
            ]
        };

        var tweet = TwitterTweetFormatter.BuildPreMatchTweet(ticket, null, "matchpredictor.dev", null);

        Assert.Contains("https://matchpredictor.dev", tweet);
        Assert.DoesNotContain("| @", tweet);
    }

    [Fact]
    public void BuildSettledWinTweet_IncludesScoresAndLedgerSummary()
    {
        var ticket = new TwitterPromoTicketRecord
        {
            SlateDate = new DateOnly(2026, 12, 21),
            SlotKind = TwitterPromoSlotKinds.DailySafe,
            Status = "Won",
            CombinedOdds = 2.35m,
            LegCount = 1,
            Legs =
            [
                new TwitterPromoTicketLegRecord
                {
                    HomeTeam = "Chelsea",
                    AwayTeam = "Villa",
                    MarketCategory = "Over0.5HT",
                    PredictedOutcome = "Over 0.5 HT",
                    DecimalOdds = 1.29m,
                    Status = "Won",
                    SettledScore = "HT 1:0 (FT 2:1)"
                }
            ]
        };

        var ledger = new TwitterLedgerSummaryDto
        {
            TotalSettled = 10,
            WonCount = 6,
            WinRatePercent = 60.0m,
            NetUnitsPnl = 4.25m
        };

        var tweet = TwitterTweetFormatter.BuildSettledWinTweet(ticket, ledger, "matchpredictor.dev", "@myhandle");

        Assert.Contains("BOOM! DAILY SAFE LANDED @ 2.35x", tweet);
        Assert.Contains("[HT 1:0 (FT 2:1)]", tweet);
        Assert.Contains("6/10 won (60.0%) · +4.25u", tweet);
        Assert.Contains("@myhandle", tweet);
    }

    [Fact]
    public void BuildWeeklyRecapTweet_Computes7DayStatsAndBestWin()
    {
        var tickets = new List<TwitterPromoTicketRecord>
        {
            new() { SlotKind = TwitterPromoSlotKinds.DailySafe, Status = "Won", CombinedOdds = 2.40m, RealizedUnitsPnl = 1.40m },
            new() { SlotKind = TwitterPromoSlotKinds.SmartAcca, Status = "Won", CombinedOdds = 6.80m, RealizedUnitsPnl = 5.80m },
            new() { SlotKind = TwitterPromoSlotKinds.ValueSingle, Status = "Lost", CombinedOdds = 3.10m, RealizedUnitsPnl = -1.00m }
        };

        var tweet = TwitterTweetFormatter.BuildWeeklyRecapTweet(new TwitterLedgerSummaryDto(), tickets, "matchpredictor.dev");

        Assert.Contains("2/3 Won (66.7%)", tweet);
        Assert.Contains("+6.20u", tweet);
        Assert.Contains("Smart Acca @ 6.80x", tweet);
    }
}
