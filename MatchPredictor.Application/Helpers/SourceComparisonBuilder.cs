using MatchPredictor.Domain.Models;

namespace MatchPredictor.Application.Helpers;

/// <summary>
/// Pure builder that pairs raw sports-ai.dev Excel probabilities with the application's
/// final calibrated predictions across Result, Goals25, and Btts market groups.
/// </summary>
public static class SourceComparisonBuilder
{
    private const double TieEpsilon = 1e-9;

    public static IReadOnlyList<SourceComparisonDraft> Build(
        MatchData match,
        IReadOnlyList<PredictionCandidate> fixtureCandidates,
        IReadOnlyList<PredictionCandidate> fixturePublished,
        SourceComparisonThresholds? thresholds = null)
    {
        ArgumentNullException.ThrowIfNull(match);
        thresholds ??= new SourceComparisonThresholds();

        var localDate = match.MatchLocalDate
            ?? fixtureCandidates.FirstOrDefault()?.MatchLocalDate
            ?? DateOnly.FromDateTime(DateTime.UtcNow);
        var matchUtc = match.MatchDateTime ?? fixtureCandidates.FirstOrDefault()?.MatchDateTime;
        var fixtureKey = !string.IsNullOrWhiteSpace(match.FixtureKey)
            ? match.FixtureKey
            : fixtureCandidates.FirstOrDefault()?.FixtureKey ?? string.Empty;
        var league = match.League ?? fixtureCandidates.FirstOrDefault()?.League ?? string.Empty;
        var homeTeam = match.HomeTeam ?? fixtureCandidates.FirstOrDefault()?.HomeTeam ?? string.Empty;
        var awayTeam = match.AwayTeam ?? fixtureCandidates.FirstOrDefault()?.AwayTeam ?? string.Empty;

        return
        [
            BuildResultGroup(match, fixtureCandidates, fixturePublished, thresholds, fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam),
            BuildGoals25Group(match, fixtureCandidates, fixturePublished, thresholds, fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam),
            BuildBttsGroup(match, fixtureCandidates, fixturePublished, thresholds, fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam)
        ];
    }

    private static SourceComparisonDraft BuildResultGroup(
        MatchData match,
        IReadOnlyList<PredictionCandidate> candidates,
        IReadOnlyList<PredictionCandidate> published,
        SourceComparisonThresholds thresholds,
        string fixtureKey,
        DateOnly localDate,
        DateTime? matchUtc,
        string league,
        string homeTeam,
        string awayTeam)
    {
        var hasSource = match.TryGetNormalizedOneX2(out var src);
        var homeCand = candidates.FirstOrDefault(c => c.Market == PredictionMarket.HomeWin);
        var drawCand = candidates.FirstOrDefault(c => c.Market == PredictionMarket.Draw);
        var awayCand = candidates.FirstOrDefault(c => c.Market == PredictionMarket.AwayWin);
        var hasApp = homeCand is not null && drawCand is not null && awayCand is not null;

        var publishedPick = ResolvePublishedResultPick(published);

        if (!hasSource && !hasApp)
        {
            return EmptyDraft(fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam, ComparisonMarketGroup.Result, ComparisonAgreement.NoSource, publishedPick);
        }

        string sourcePick = string.Empty;
        double? srcP1 = null, srcP2 = null, srcP3 = null;
        if (hasSource)
        {
            srcP1 = src.home;
            srcP2 = src.draw;
            srcP3 = src.away;
            sourcePick = PickResultOutcome(src.home, src.draw, src.away);
        }

        string appPick = string.Empty;
        double? appP1 = null, appP2 = null, appP3 = null;
        if (hasApp)
        {
            appP1 = homeCand!.CalibratedProbability;
            appP2 = drawCand!.CalibratedProbability;
            appP3 = awayCand!.CalibratedProbability;
            appPick = PickResultOutcome(appP1.Value, appP2.Value, appP3.Value);
        }

        if (!hasSource)
        {
            return new SourceComparisonDraft(
                fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam,
                ComparisonMarketGroup.Result, string.Empty, null, null, null,
                appPick, appP1, appP2, appP3, publishedPick,
                ComparisonAgreement.NoSource, 0.0);
        }

        if (!hasApp)
        {
            return new SourceComparisonDraft(
                fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam,
                ComparisonMarketGroup.Result, sourcePick, srcP1, srcP2, srcP3,
                string.Empty, null, null, null, publishedPick,
                ComparisonAgreement.NoApp, 0.0);
        }

        var srcProbOfSourcePick = LookupResultProbability(sourcePick, srcP1!.Value, srcP2!.Value, srcP3!.Value);
        var appProbOfSourcePick = LookupResultProbability(sourcePick, appP1!.Value, appP2!.Value, appP3!.Value);
        var appProbOfAppPick = LookupResultProbability(appPick, appP1.Value, appP2.Value, appP3.Value);
        var deltaPp = (appProbOfSourcePick - srcProbOfSourcePick) * 100.0;

        ComparisonAgreement agreement;
        if (!string.Equals(sourcePick, appPick, StringComparison.OrdinalIgnoreCase))
        {
            agreement = (appProbOfAppPick - appProbOfSourcePick) + TieEpsilon >= thresholds.FlipMarginResult
                ? ComparisonAgreement.Flip
                : ComparisonAgreement.MarginalFlip;
        }
        else
        {
            agreement = ClassifySamePickDelta(deltaPp, thresholds.ConvictionDeltaThresholdPp);
        }

        return new SourceComparisonDraft(
            fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam,
            ComparisonMarketGroup.Result, sourcePick, srcP1, srcP2, srcP3,
            appPick, appP1, appP2, appP3, publishedPick,
            agreement, Math.Round(deltaPp, 2));
    }

    private static SourceComparisonDraft BuildGoals25Group(
        MatchData match,
        IReadOnlyList<PredictionCandidate> candidates,
        IReadOnlyList<PredictionCandidate> published,
        SourceComparisonThresholds thresholds,
        string fixtureKey,
        DateOnly localDate,
        DateTime? matchUtc,
        string league,
        string homeTeam,
        string awayTeam)
    {
        var hasSource = match.TryGetNormalizedOver25Pair(out var src);
        var overCand = candidates.FirstOrDefault(c => c.Market == PredictionMarket.Over25Goals);
        var underCand = candidates.FirstOrDefault(c => c.Market == PredictionMarket.Under25Goals);

        double? appYes = overCand?.CalibratedProbability
            ?? (underCand is not null ? Math.Clamp(1.0 - underCand.CalibratedProbability, 0.0, 1.0) : null);
        double? appNo = underCand?.CalibratedProbability
            ?? (overCand is not null ? Math.Clamp(1.0 - overCand.CalibratedProbability, 0.0, 1.0) : null);

        var publishedPick = published
            .Where(c => c.Market is PredictionMarket.Over25Goals or PredictionMarket.Under25Goals)
            .OrderByDescending(c => c.CalibratedProbability)
            .FirstOrDefault()?.PredictedOutcome;

        return BuildBinaryGroup(
            ComparisonMarketGroup.Goals25,
            "Over 2.5",
            "Under 2.5",
            hasSource ? src.over25 : null,
            hasSource ? src.under25 : null,
            appYes,
            appNo,
            publishedPick,
            thresholds,
            fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam);
    }

    private static SourceComparisonDraft BuildBttsGroup(
        MatchData match,
        IReadOnlyList<PredictionCandidate> candidates,
        IReadOnlyList<PredictionCandidate> published,
        SourceComparisonThresholds thresholds,
        string fixtureKey,
        DateOnly localDate,
        DateTime? matchUtc,
        string league,
        string homeTeam,
        string awayTeam)
    {
        var hasSource = match.TryGetNormalizedBttsPair(out var src);
        var yesCand = candidates.FirstOrDefault(c =>
            c.Market == PredictionMarket.BothTeamsScore && !IsNoBtts(c.PredictedOutcome));
        var noCand = candidates.FirstOrDefault(c =>
            c.Market == PredictionMarket.BothTeamsScore && IsNoBtts(c.PredictedOutcome));

        double? appYes = yesCand?.CalibratedProbability
            ?? (noCand is not null ? Math.Clamp(1.0 - noCand.CalibratedProbability, 0.0, 1.0) : null);
        double? appNo = noCand?.CalibratedProbability
            ?? (yesCand is not null ? Math.Clamp(1.0 - yesCand.CalibratedProbability, 0.0, 1.0) : null);

        var publishedPick = published
            .Where(c => c.Market == PredictionMarket.BothTeamsScore)
            .OrderByDescending(c => c.CalibratedProbability)
            .FirstOrDefault()?.PredictedOutcome;

        return BuildBinaryGroup(
            ComparisonMarketGroup.Btts,
            "BTTS",
            "No BTTS",
            hasSource ? src.yes : null,
            hasSource ? src.no : null,
            appYes,
            appNo,
            publishedPick,
            thresholds,
            fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam);
    }

    private static SourceComparisonDraft BuildBinaryGroup(
        ComparisonMarketGroup group,
        string yesLabel,
        string noLabel,
        double? srcYes,
        double? srcNo,
        double? appYes,
        double? appNo,
        string? publishedPick,
        SourceComparisonThresholds thresholds,
        string fixtureKey,
        DateOnly localDate,
        DateTime? matchUtc,
        string league,
        string homeTeam,
        string awayTeam)
    {
        var hasSource = srcYes.HasValue && srcNo.HasValue;
        var hasApp = appYes.HasValue && appNo.HasValue;

        if (!hasSource && !hasApp)
        {
            return EmptyDraft(fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam, group, ComparisonAgreement.NoSource, publishedPick);
        }

        var sourcePick = hasSource
            ? (srcYes!.Value + TieEpsilon >= srcNo!.Value ? yesLabel : noLabel)
            : string.Empty;
        var appPick = hasApp
            ? (appYes!.Value + TieEpsilon >= appNo!.Value ? yesLabel : noLabel)
            : string.Empty;

        if (!hasSource)
        {
            return new SourceComparisonDraft(
                fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam,
                group, string.Empty, null, null, null,
                appPick, appYes, appNo, null, publishedPick,
                ComparisonAgreement.NoSource, 0.0);
        }

        if (!hasApp)
        {
            return new SourceComparisonDraft(
                fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam,
                group, sourcePick, srcYes, srcNo, null,
                string.Empty, null, null, null, publishedPick,
                ComparisonAgreement.NoApp, 0.0);
        }

        var srcIsYes = string.Equals(sourcePick, yesLabel, StringComparison.OrdinalIgnoreCase);
        var srcProb = srcIsYes ? srcYes!.Value : srcNo!.Value;
        var appProbOfSource = srcIsYes ? appYes!.Value : appNo!.Value;
        var appProbOfApp = string.Equals(appPick, yesLabel, StringComparison.OrdinalIgnoreCase) ? appYes!.Value : appNo!.Value;
        var deltaPp = (appProbOfSource - srcProb) * 100.0;

        ComparisonAgreement agreement;
        if (!string.Equals(sourcePick, appPick, StringComparison.OrdinalIgnoreCase))
        {
            agreement = appProbOfApp + TieEpsilon >= thresholds.FlipMinBinaryProbability
                ? ComparisonAgreement.Flip
                : ComparisonAgreement.MarginalFlip;
        }
        else
        {
            agreement = ClassifySamePickDelta(deltaPp, thresholds.ConvictionDeltaThresholdPp);
        }

        return new SourceComparisonDraft(
            fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam,
            group, sourcePick, srcYes, srcNo, null,
            appPick, appYes, appNo, null, publishedPick,
            agreement, Math.Round(deltaPp, 2));
    }

    /// <summary>Deterministic argmax with tie order Home Win > Draw > Away Win.</summary>
    internal static string PickResultOutcome(double home, double draw, double away)
    {
        if (home + TieEpsilon >= draw && home + TieEpsilon >= away)
        {
            return "Home Win";
        }

        if (draw + TieEpsilon >= away)
        {
            return "Draw";
        }

        return "Away Win";
    }

    private static double LookupResultProbability(string pick, double home, double draw, double away) =>
        pick switch
        {
            "Home Win" => home,
            "Draw" => draw,
            "Away Win" => away,
            _ => home
        };

    private static ComparisonAgreement ClassifySamePickDelta(double deltaPp, double thresholdPp)
    {
        if (deltaPp <= -thresholdPp - TieEpsilon)
        {
            return ComparisonAgreement.Weaker;
        }

        if (deltaPp >= thresholdPp + TieEpsilon)
        {
            return ComparisonAgreement.Stronger;
        }

        return ComparisonAgreement.Agree;
    }

    private static string? ResolvePublishedResultPick(IReadOnlyList<PredictionCandidate> published)
    {
        var winner = published
            .Where(c => c.Market is PredictionMarket.HomeWin or PredictionMarket.Draw or PredictionMarket.AwayWin or PredictionMarket.StraightWin)
            .OrderByDescending(c => c.CalibratedProbability)
            .FirstOrDefault();

        return winner?.PredictedOutcome;
    }

    private static bool IsNoBtts(string? outcome)
    {
        var trimmed = (outcome ?? string.Empty).Trim();
        return trimmed.Equals("No BTTS", StringComparison.OrdinalIgnoreCase) ||
               trimmed.Equals("BTTS No", StringComparison.OrdinalIgnoreCase);
    }

    private static SourceComparisonDraft EmptyDraft(
        string fixtureKey,
        DateOnly localDate,
        DateTime? matchUtc,
        string league,
        string homeTeam,
        string awayTeam,
        ComparisonMarketGroup group,
        ComparisonAgreement agreement,
        string? publishedPick) =>
        new(fixtureKey, localDate, matchUtc, league, homeTeam, awayTeam,
            group, string.Empty, null, null, null,
            string.Empty, null, null, null, publishedPick,
            agreement, 0.0);
}
