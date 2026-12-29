using System.Text.RegularExpressions;

namespace MatchPredictor.Web.Helpers;

public static partial class BetslipDisplayHelper
{
    /// <summary>
    /// Strips currency payout segments and betting jargon from stored tier labels in review-safe mode,
    /// e.g. "Daily (30-100x · ₦3k-₦10k @ ₦100)" → "Daily (30-100x)", "Banker" → "Consensus".
    /// </summary>
    public static string SanitizeTierLabel(string? tierLabel)
    {
        if (string.IsNullOrWhiteSpace(tierLabel))
        {
            return string.Empty;
        }

        var sanitized = CurrencyPayoutSegmentRegex().Replace(tierLabel, string.Empty);
        sanitized = NairaSymbolRegex().Replace(sanitized, string.Empty);
        sanitized = ReplaceBettingTerms(sanitized);
        return sanitized.Trim();
    }

    public static string SanitizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var sanitized = CurrencyPayoutSegmentRegex().Replace(title, string.Empty);
        sanitized = NairaSymbolRegex().Replace(sanitized, string.Empty);
        return ReplaceBettingTerms(sanitized).Trim();
    }

    private static string ReplaceBettingTerms(string input)
    {
        return input
            .Replace("Smart Acca", "Multi-Match Portfolio", StringComparison.OrdinalIgnoreCase)
            .Replace("Bet Builder", "Multi-Angle Selection", StringComparison.OrdinalIgnoreCase)
            .Replace("Rollover", "Top Anchor", StringComparison.OrdinalIgnoreCase)
            .Replace("Banker", "Consensus", StringComparison.OrdinalIgnoreCase)
            .Replace("AI Draws", "Draw Watchlist", StringComparison.OrdinalIgnoreCase)
            .Replace("Ladder", "Tiered List", StringComparison.OrdinalIgnoreCase)
            .Replace("Betslip", "Selection List", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"\s*[·•]\s*₦[^)]*", RegexOptions.CultureInvariant)]
    private static partial Regex CurrencyPayoutSegmentRegex();

    [GeneratedRegex(@"₦[0-9.,]*[kKmM]?", RegexOptions.CultureInvariant)]
    private static partial Regex NairaSymbolRegex();
}
