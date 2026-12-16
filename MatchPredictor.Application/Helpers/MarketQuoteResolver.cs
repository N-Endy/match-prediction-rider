using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Statistics;

namespace MatchPredictor.Application.Helpers;

public static class MarketQuoteResolver
{
    public const string LivePricingSourceLabel = "Live source pull";
    public const string StoredPricingSourceLabel = "Stored sync snapshot";
    public const string LiveOddsFreshnessLabel = "Fresh from today's source pricing pull.";
    public const string StoredOddsFreshnessLabel = "Using the latest stored sync pricing for this fixture.";
    public const string SourceOddsDerivationLabel = "Source decimal odds";
    public const string LiveDerivedOddsDerivationLabel = "Derived from live source probability";
    public const string StoredDerivedOddsDerivationLabel = "Derived from stored sync probability";
    public const string LiveSourceName = "SportyBet";
    public const string StoredSourceName = "Stored sync snapshot";

    public static bool TryResolve(
        MatchData match,
        SourceMarketFixture? sourceFixture,
        PredictionMarket market,
        out MarketQuote quote)
    {
        return TryResolve(match, sourceFixture, market, isBttsNo: false, out quote);
    }

    public static bool TryResolve(
        MatchData match,
        SourceMarketFixture? sourceFixture,
        PredictionMarket market,
        bool isBttsNo,
        out MarketQuote quote)
    {
        return TryResolve(match, sourceFixture, market, isBttsNo ? "No BTTS" : null, out quote);
    }

    public static bool TryResolve(
        MatchData match,
        SourceMarketFixture? sourceFixture,
        PredictionMarket market,
        string? outcome,
        out MarketQuote quote)
    {
        quote = new MarketQuote();

        var liveProbability = GetLiveProbability(sourceFixture, market, outcome);
        var storedProbability = GetStoredProbability(match, market, outcome);
        var selectedProbability = liveProbability ?? storedProbability;
        var rawOdds = GetLiveRawOdds(sourceFixture, market, outcome);

        if (rawOdds is not > 1d && selectedProbability is null or <= 0d)
        {
            return false;
        }

        var decimalOdds = rawOdds is > 1d
            ? rawOdds.Value
            : liveProbability is > 0d
                ? BetPricingMath.ConvertProbabilityToDecimalOdds(liveProbability) ?? 0d
                : BetPricingMath.ConvertProbabilityToDecimalOdds(storedProbability) ?? 0d;

        if (decimalOdds <= 1d)
        {
            return false;
        }

        var impliedProbability = BetPricingMath.ConvertDecimalOddsToProbability(decimalOdds) ?? 0d;
        if (impliedProbability <= 0d)
        {
            return false;
        }

        // When pricing from raw source odds, remove the bookmaker overround so edges are
        // measured against a fair probability — consistent with the normalized stored
        // probabilities used on the other path. Without this, raw-odds quotes carry the
        // vig and systematically understate edges relative to derived quotes.
        var effectiveMarketProbability = rawOdds is > 1d
            ? DeVigImpliedProbability(sourceFixture, market, impliedProbability, outcome)
            : selectedProbability!.Value;

        var isLiveQuote = rawOdds is > 1d || liveProbability is > 0d;
        quote = new MarketQuote
        {
            MarketProbability = effectiveMarketProbability,
            DecimalOdds = decimalOdds,
            ImpliedProbability = impliedProbability,
            PricingSource = isLiveQuote ? LivePricingSourceLabel : StoredPricingSourceLabel,
            OddsFreshness = isLiveQuote ? LiveOddsFreshnessLabel : StoredOddsFreshnessLabel,
            OddsDerivationSource = rawOdds is > 1d
                ? SourceOddsDerivationLabel
                : liveProbability is > 0d
                    ? LiveDerivedOddsDerivationLabel
                    : StoredDerivedOddsDerivationLabel,
            SourceName = isLiveQuote ? LiveSourceName : StoredSourceName
        };
        return true;
    }

    public static bool TryResolve(
        MatchData match,
        Prediction prediction,
        SourceMarketFixture? sourceFixture,
        out MarketQuote quote)
    {
        quote = new MarketQuote();

        if (!TryResolvePredictionMarket(prediction, out var market))
        {
            return false;
        }

        return TryResolve(match, sourceFixture, market, prediction.PredictedOutcome, out quote);
    }

    /// <summary>
    /// Resolves a de-vigged market quote for stakeable-edge checks. Prefers live/stored
    /// probabilities, then falls back to implied probability from live decimal odds.
    /// </summary>
    public static bool TryResolveStakeableQuote(
        Prediction prediction,
        SourceMarketFixture? sourceFixture,
        MatchData? storedMatch,
        out MarketQuote quote)
    {
        if (TryResolve(storedMatch ?? new MatchData(), prediction, sourceFixture, out quote))
        {
            return true;
        }

        if (!TryResolveLiveDecimalOdds(prediction, sourceFixture, out var decimalOdds))
        {
            quote = new MarketQuote();
            return false;
        }

        var impliedProbability = BetPricingMath.ConvertDecimalOddsToProbability(decimalOdds) ?? 0d;
        if (impliedProbability <= 0d)
        {
            quote = new MarketQuote();
            return false;
        }

        var marketProbability = impliedProbability;
        if (TryResolvePredictionMarket(prediction, out var market))
        {
            marketProbability = DeVigImpliedProbability(sourceFixture, market, impliedProbability, prediction.PredictedOutcome);
        }

        quote = new MarketQuote
        {
            MarketProbability = marketProbability,
            DecimalOdds = decimalOdds,
            ImpliedProbability = impliedProbability,
            PricingSource = LivePricingSourceLabel,
            OddsFreshness = LiveOddsFreshnessLabel,
            OddsDerivationSource = SourceOddsDerivationLabel,
            SourceName = LiveSourceName
        };
        return true;
    }

    /// <summary>
    /// Resolves live SportyBet decimal odds for a prediction from a matched source fixture.
    /// Prefers raw book odds; falls back to probability-derived odds.
    /// </summary>
    public static bool TryResolveLiveDecimalOdds(
        Prediction prediction,
        SourceMarketFixture? sourceFixture,
        out double decimalOdds)
    {
        decimalOdds = 0d;
        if (sourceFixture is null || !TryResolvePredictionMarket(prediction, out var market))
        {
            return false;
        }

        var rawOdds = GetLiveRawOdds(sourceFixture, market, prediction.PredictedOutcome);
        if (rawOdds is > 1d)
        {
            decimalOdds = rawOdds.Value;
            return true;
        }

        var derived = BetPricingMath.ConvertProbabilityToDecimalOdds(GetLiveProbability(sourceFixture, market, prediction.PredictedOutcome));
        if (derived is > 1d)
        {
            decimalOdds = derived.Value;
            return true;
        }

        return false;
    }

    private static bool TryResolvePredictionMarket(Prediction prediction, out PredictionMarket market)
    {
        market = prediction.PredictionCategory switch
        {
            "BothTeamsScore" => PredictionMarket.BothTeamsScore,
            "Over2.5Goals" => PredictionMarket.Over25Goals,
            "Under2.5Goals" => PredictionMarket.Under25Goals,
            "Draw" => PredictionMarket.Draw,
            "StraightWin" when prediction.PredictedOutcome.Equals("Home Win", StringComparison.OrdinalIgnoreCase) => PredictionMarket.HomeWin,
            "StraightWin" when prediction.PredictedOutcome.Equals("Away Win", StringComparison.OrdinalIgnoreCase) => PredictionMarket.AwayWin,
            "Over1.5Goals" => PredictionMarket.Over15Goals,
            "DoubleChance" => PredictionMarket.DoubleChance,
            "Over0.5HT" => PredictionMarket.Over05HalfTime,
            _ => default
        };

        return prediction.PredictionCategory switch
        {
            "BothTeamsScore" => true,
            "Over2.5Goals" => true,
            "Under2.5Goals" => true,
            "Draw" => true,
            "StraightWin" => market is PredictionMarket.HomeWin or PredictionMarket.AwayWin,
            "Over1.5Goals" => true,
            "DoubleChance" => true,
            "Over0.5HT" => true,
            _ => false
        };
    }

    private static double DeVigImpliedProbability(
        SourceMarketFixture? sourceFixture,
        PredictionMarket market,
        double impliedProbability,
        string? outcome = null)
    {
        if (market == PredictionMarket.DoubleChance)
        {
            return DeVigDoubleChanceProbability(sourceFixture, impliedProbability, outcome);
        }

        var isBttsNo = IsBttsNoOutcome(outcome);

        // (odds set, index of the requested outcome within the set)
        (double?[] Odds, int OutcomeIndex)? outcomeSet = market switch
        {
            PredictionMarket.HomeWin =>
                ([sourceFixture?.HomeWinOdds, sourceFixture?.DrawOdds, sourceFixture?.AwayWinOdds], 0),
            PredictionMarket.Draw =>
                ([sourceFixture?.HomeWinOdds, sourceFixture?.DrawOdds, sourceFixture?.AwayWinOdds], 1),
            PredictionMarket.AwayWin =>
                ([sourceFixture?.HomeWinOdds, sourceFixture?.DrawOdds, sourceFixture?.AwayWinOdds], 2),
            PredictionMarket.Over25Goals =>
                ([sourceFixture?.Over25Odds, sourceFixture?.Under25Odds], 0),
            PredictionMarket.Under25Goals =>
                ([sourceFixture?.Over25Odds, sourceFixture?.Under25Odds], 1),
            PredictionMarket.BothTeamsScore =>
                ([sourceFixture?.BttsYesOdds, sourceFixture?.BttsNoOdds], isBttsNo ? 1 : 0),
            PredictionMarket.Over15Goals =>
                ([sourceFixture?.Over15Odds, sourceFixture?.Under15Odds], 0),
            PredictionMarket.Over05HalfTime =>
                ([sourceFixture?.Over05HtOdds, sourceFixture?.Under05HtOdds], 0),
            _ => null
        };

        // Only de-vig when the full outcome set is priced; otherwise the overround
        // cannot be measured and the raw implied probability is the best available.
        if (outcomeSet is not { } set || set.Odds.Any(odds => odds is not > 1d))
        {
            return impliedProbability;
        }

        var quotedOdds = set.Odds.Select(odds => odds!.Value).ToArray();

        // Shin for 3-outcome (models favourite-longshot bias), Power for 2-outcome markets.
        var fairProbabilities = quotedOdds.Length == 3
            ? OddsMath.FairProbabilitiesShin(quotedOdds)
            : OddsMath.FairProbabilitiesPower(quotedOdds);

        return Math.Clamp(fairProbabilities[set.OutcomeIndex], 0d, 1d);
    }

    /// <summary>
    /// Double Chance outcomes (1X, X2, 12) are NOT mutually exclusive — their fair probabilities
    /// sum to 2.0, never 1.0. De-vig via the exact 2-way complement in 1X2 (1X vs Away, X2 vs Home,
    /// 12 vs Draw), falling back to de-vigged 1X2 Shin sums, then proportional scaling to 2.0.
    /// </summary>
    private static double DeVigDoubleChanceProbability(
        SourceMarketFixture? sourceFixture,
        double impliedProbability,
        string? outcome)
    {
        if (sourceFixture is null)
        {
            return impliedProbability;
        }

        var dcKind = ParseDoubleChanceOutcome(outcome);
        var (dcOdds, complementOdds) = dcKind switch
        {
            DoubleChanceKind.X2 => (sourceFixture.DoubleChanceX2Odds, sourceFixture.HomeWinOdds),
            DoubleChanceKind.OneTwo => (sourceFixture.DoubleChance12Odds, sourceFixture.DrawOdds),
            _ => (sourceFixture.DoubleChance1XOdds, sourceFixture.AwayWinOdds)
        };

        if (dcOdds is > 1d && complementOdds is > 1d)
        {
            var pairFair = OddsMath.FairProbabilitiesPower([dcOdds.Value, complementOdds.Value]);
            return Math.Clamp(pairFair[0], 0d, 1d);
        }

        if (sourceFixture.HomeWinOdds is > 1d && sourceFixture.DrawOdds is > 1d && sourceFixture.AwayWinOdds is > 1d)
        {
            var oneX2Fair = OddsMath.FairProbabilitiesShin(
                [sourceFixture.HomeWinOdds.Value, sourceFixture.DrawOdds.Value, sourceFixture.AwayWinOdds.Value]);
            var sum = dcKind switch
            {
                DoubleChanceKind.X2 => oneX2Fair[1] + oneX2Fair[2],
                DoubleChanceKind.OneTwo => oneX2Fair[0] + oneX2Fair[2],
                _ => oneX2Fair[0] + oneX2Fair[1]
            };
            return Math.Clamp(sum, 0d, 1d);
        }

        if (sourceFixture.DoubleChance1XOdds is > 1d &&
            sourceFixture.DoubleChanceX2Odds is > 1d &&
            sourceFixture.DoubleChance12Odds is > 1d)
        {
            var impliedSum = (1d / sourceFixture.DoubleChance1XOdds.Value)
                + (1d / sourceFixture.DoubleChanceX2Odds.Value)
                + (1d / sourceFixture.DoubleChance12Odds.Value);
            if (impliedSum > 2d)
            {
                return Math.Clamp((2d * impliedProbability) / impliedSum, 0d, 1d);
            }
        }

        return impliedProbability;
    }

    private enum DoubleChanceKind
    {
        OneX,
        X2,
        OneTwo
    }

    private static DoubleChanceKind ParseDoubleChanceOutcome(string? outcome)
    {
        var norm = (outcome ?? string.Empty).Trim().ToLowerInvariant();
        return norm switch
        {
            "x2" or "x/2" or "draw or away" or "draw/away" or "away or draw" or "away/draw" => DoubleChanceKind.X2,
            "12" or "1/2" or "home or away" or "home/away" => DoubleChanceKind.OneTwo,
            _ => DoubleChanceKind.OneX
        };
    }

    private static double? GetLiveProbability(SourceMarketFixture? sourceFixture, PredictionMarket market, string? outcome = null)
    {
        var isBttsNo = IsBttsNoOutcome(outcome);
        return market switch
        {
            PredictionMarket.HomeWin => sourceFixture?.HomeWinProbability,
            PredictionMarket.Draw => sourceFixture?.DrawProbability,
            PredictionMarket.AwayWin => sourceFixture?.AwayWinProbability,
            PredictionMarket.Over25Goals => sourceFixture?.Over25Probability,
            PredictionMarket.Under25Goals => sourceFixture?.Under25Probability,
            PredictionMarket.BothTeamsScore => isBttsNo ? sourceFixture?.BttsNoProbability : sourceFixture?.BttsYesProbability,
            PredictionMarket.Over15Goals => sourceFixture?.Over15Probability,
            PredictionMarket.DoubleChance => ParseDoubleChanceOutcome(outcome) switch
            {
                DoubleChanceKind.X2 => sourceFixture?.DoubleChanceX2Probability,
                DoubleChanceKind.OneTwo => sourceFixture?.DoubleChance12Probability,
                _ => sourceFixture?.DoubleChance1XProbability
            },
            PredictionMarket.Over05HalfTime => sourceFixture?.Over05HtProbability,
            _ => null
        };
    }

    private static double? GetLiveProbability(SourceMarketFixture? sourceFixture, PredictionMarket market, bool isBttsNo) =>
        GetLiveProbability(sourceFixture, market, isBttsNo ? "No BTTS" : null);

    private static double? GetLiveRawOdds(SourceMarketFixture? sourceFixture, PredictionMarket market, string? outcome = null)
    {
        var isBttsNo = IsBttsNoOutcome(outcome);
        return market switch
        {
            PredictionMarket.HomeWin => sourceFixture?.HomeWinOdds,
            PredictionMarket.Draw => sourceFixture?.DrawOdds,
            PredictionMarket.AwayWin => sourceFixture?.AwayWinOdds,
            PredictionMarket.Over25Goals => sourceFixture?.Over25Odds,
            PredictionMarket.Under25Goals => sourceFixture?.Under25Odds,
            PredictionMarket.BothTeamsScore => isBttsNo ? sourceFixture?.BttsNoOdds : sourceFixture?.BttsYesOdds,
            PredictionMarket.Over15Goals => sourceFixture?.Over15Odds,
            PredictionMarket.DoubleChance => ParseDoubleChanceOutcome(outcome) switch
            {
                DoubleChanceKind.X2 => sourceFixture?.DoubleChanceX2Odds,
                DoubleChanceKind.OneTwo => sourceFixture?.DoubleChance12Odds,
                _ => sourceFixture?.DoubleChance1XOdds
            },
            PredictionMarket.Over05HalfTime => sourceFixture?.Over05HtOdds,
            _ => null
        };
    }

    private static double? GetLiveRawOdds(SourceMarketFixture? sourceFixture, PredictionMarket market, bool isBttsNo) =>
        GetLiveRawOdds(sourceFixture, market, isBttsNo ? "No BTTS" : null);

    private static double? GetStoredProbability(MatchData match, PredictionMarket market, string? outcome = null)
    {
        var isBttsNo = IsBttsNoOutcome(outcome);

        if (market is PredictionMarket.HomeWin or PredictionMarket.Draw or PredictionMarket.AwayWin &&
            match.TryGetNormalizedOneX2(out var oneX2))
        {
            return market switch
            {
                PredictionMarket.HomeWin => oneX2.home,
                PredictionMarket.Draw => oneX2.draw,
                PredictionMarket.AwayWin => oneX2.away,
                _ => null
            };
        }

        if (market == PredictionMarket.Over25Goals && match.TryGetNormalizedOver25Pair(out var overUnder25))
        {
            return overUnder25.over25;
        }

        if (market == PredictionMarket.Under25Goals && match.TryGetNormalizedOver25Pair(out var underOver25))
        {
            return underOver25.under25;
        }

        if (market == PredictionMarket.BothTeamsScore && match.TryGetNormalizedBttsPair(out var bttsPair))
        {
            return isBttsNo ? bttsPair.no : bttsPair.yes;
        }

        if (market == PredictionMarket.Over15Goals)
        {
            return match.OverOnePointFive > 0 ? match.OverOnePointFive : null;
        }

        if (market == PredictionMarket.DoubleChance && match.TryGetNormalizedOneX2(out var dcOneX2))
        {
            return ParseDoubleChanceOutcome(outcome) switch
            {
                DoubleChanceKind.X2 => dcOneX2.away + dcOneX2.draw,
                DoubleChanceKind.OneTwo => dcOneX2.home + dcOneX2.away,
                _ => dcOneX2.home + dcOneX2.draw
            };
        }

        return null;
    }

    private static double? GetStoredProbability(MatchData match, PredictionMarket market, bool isBttsNo) =>
        GetStoredProbability(match, market, isBttsNo ? "No BTTS" : null);

    private static bool IsBttsNoOutcome(string? outcome) =>
        outcome is not null && (outcome.Equals("No BTTS", StringComparison.OrdinalIgnoreCase) || outcome.Equals("BTTS No", StringComparison.OrdinalIgnoreCase));

    private static bool IsBttsNo(Prediction prediction) =>
        IsBttsNoOutcome(prediction.PredictedOutcome);
}

public sealed class MarketQuote
{
    public double MarketProbability { get; init; }
    public double DecimalOdds { get; init; }
    public double ImpliedProbability { get; init; }
    public string PricingSource { get; init; } = string.Empty;
    public string OddsFreshness { get; init; } = string.Empty;
    public string OddsDerivationSource { get; init; } = string.Empty;
    public string SourceName { get; init; } = string.Empty;
}
