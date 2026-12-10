using System.Globalization;
using System.Text;

namespace MatchPredictor.Domain.Helpers;

/// <summary>
/// Classifies football competitions into market-efficiency tiers so ensemble blending weights
/// and bookmaker-disagreement shrinkage can adapt separately to hyper-efficient top leagues
/// versus softer secondary/minor leagues while falling back to Global when sample sizes are small.
/// </summary>
public static class LeagueEfficiencyTierClassifier
{
    public const string Global = "Global";
    public const string TopTier = "TopTier";
    public const string Secondary = "Secondary";

    public static readonly IReadOnlyList<string> SpecificTiers = [TopTier, Secondary];

    private static readonly HashSet<string> TopTierNormalizedNames = new(StringComparer.Ordinal)
    {
        "premier league",
        "english premier league",
        "england premier league",
        "england epl",
        "epl",
        "la liga",
        "laliga",
        "spain la liga",
        "spain laliga",
        "spanish la liga",
        "spain primera division",
        "la liga ea sports",
        "spain la liga ea sports",
        "bundesliga",
        "1 bundesliga",
        "germany bundesliga",
        "germany 1 bundesliga",
        "german bundesliga",
        "serie a",
        "italy serie a",
        "italian serie a",
        "serie a tim",
        "italy serie a tim",
        "serie a enilive",
        "italy serie a enilive",
        "ligue 1",
        "france ligue 1",
        "french ligue 1",
        "ligue 1 uber eats",
        "france ligue 1 uber eats",
        "ligue 1 mcdonalds",
        "france ligue 1 mcdonalds",
        "uefa champions league",
        "champions league",
        "europe uefa champions league",
        "europe champions league",
        "uefa europa league",
        "europa league",
        "europe uefa europa league",
        "europe europa league",
        "efl championship",
        "england championship",
        "england efl championship",
        "english championship",
        "sky bet championship",
        "england sky bet championship"
    };

    private static readonly string[] TopTierPrefixAllowlist =
    [
        "uefa champions league ",
        "europe uefa champions league ",
        "uefa europa league ",
        "europe uefa europa league "
    ];

    private static readonly string[] Disqualifiers =
    [
        "women",
        "femin",
        "femmin",
        "youth",
        "u19",
        "u20",
        "u21",
        "u23",
        "reserve",
        "academy"
    ];

    public static string Classify(string? league)
    {
        if (string.IsNullOrWhiteSpace(league))
        {
            return Global;
        }

        var normalized = Normalize(league);
        if (normalized.Length == 0)
        {
            return Global;
        }

        if (TopTierNormalizedNames.Contains(normalized))
        {
            return TopTier;
        }

        foreach (var disqualifier in Disqualifiers)
        {
            if (normalized.Contains(disqualifier, StringComparison.Ordinal))
            {
                return Secondary;
            }
        }

        foreach (var prefix in TopTierPrefixAllowlist)
        {
            if (normalized.StartsWith(prefix, StringComparison.Ordinal))
            {
                return TopTier;
            }
        }

        return Secondary;
    }

    public static string NormalizeTier(string? tier)
    {
        if (string.IsNullOrWhiteSpace(tier))
        {
            return Global;
        }

        if (tier.Equals(TopTier, StringComparison.OrdinalIgnoreCase))
        {
            return TopTier;
        }

        if (tier.Equals(Secondary, StringComparison.OrdinalIgnoreCase))
        {
            return Secondary;
        }

        return Global;
    }

    private static string Normalize(string input)
    {
        var decomposed = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        var lastWasSpace = true;

        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastWasSpace = false;
            }
            else if (ch is '\'' or '’' or '.')
            {
                // Drop apostrophes/periods so "1. Bundesliga" -> "1 bundesliga" (space follows) and "McDonald's" -> "mcdonalds".
                continue;
            }
            else if (!lastWasSpace)
            {
                sb.Append(' ');
                lastWasSpace = true;
            }
        }

        return sb.ToString().Trim();
    }
}
