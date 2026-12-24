using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Models;

namespace MatchPredictor.Application.Helpers;

public static class SynergyBetslipComposer
{
    public sealed class FixtureCandidateGroup
    {
        public string FixtureKey { get; init; } = string.Empty;
        public BetslipComposerCandidate? Draw { get; set; }
        public BetslipComposerCandidate? Under25 { get; set; }
        public BetslipComposerCandidate? Over25 { get; set; }
        public BetslipComposerCandidate? StraightWin { get; set; }
        public BetslipComposerCandidate? Btts { get; set; }
    }

    public static IReadOnlyList<ComposedBetslip> ComposeSynergySlips(
        IReadOnlyList<BetslipComposerCandidate> candidates,
        SynergySlipSettings? settings = null,
        IReadOnlyList<BetslipComposerCandidate>? triggerSignals = null)
    {
        settings ??= new SynergySlipSettings();

        var bettableGroups = GroupCandidatesByFixture(candidates);
        var signalGroups = triggerSignals is { Count: > 0 }
            ? GroupCandidatesByFixture(triggerSignals)
            : bettableGroups;

        var underFortressPicks = new List<BetslipComposerCandidate>();
        var favoriteWinPicks = new List<BetslipComposerCandidate>();
        var favoriteOverPicks = new List<BetslipComposerCandidate>();
        var goalFrenzyOverPicks = new List<BetslipComposerCandidate>();
        var goalFrenzyBttsPicks = new List<BetslipComposerCandidate>();
        var drawBttsStrikePicks = new List<BetslipComposerCandidate>();

        foreach (var (fixtureKey, betGroup) in bettableGroups)
        {
            var sigGroup = signalGroups.GetValueOrDefault(fixtureKey) ?? betGroup;

            var drawConf = Math.Max((double)(sigGroup.Draw?.Confidence ?? 0m), (double)(betGroup.Draw?.Confidence ?? 0m));
            var underConf = Math.Max((double)(sigGroup.Under25?.Confidence ?? 0m), (double)(betGroup.Under25?.Confidence ?? 0m));
            var overConf = Math.Max((double)(sigGroup.Over25?.Confidence ?? 0m), (double)(betGroup.Over25?.Confidence ?? 0m));
            var winConf = Math.Max((double)(sigGroup.StraightWin?.Confidence ?? 0m), (double)(betGroup.StraightWin?.Confidence ?? 0m));
            var bttsConf = Math.Max((double)(sigGroup.Btts?.Confidence ?? 0m), (double)(betGroup.Btts?.Confidence ?? 0m));

            // 1. "Under 2.5 + Draw" High Confidence (Draw >= 0.35, Under >= 0.65)
            if (betGroup.Under25 is not null &&
                drawConf >= settings.UnderFortressDrawMin &&
                underConf >= settings.UnderFortressUnderMin)
            {
                underFortressPicks.Add(WithAiNote(
                    betGroup.Under25,
                    $"Trigger: Draw {drawConf * 100:0.0}% + Under 2.5 {underConf * 100:0.0}%"));
            }

            // 2. "Over 2.5 + Straight Win" High Confidence (SW >= 0.75, Over >= 0.65)
            if (winConf >= settings.FavoriteMachineWinMin && overConf >= settings.FavoriteMachineOverMin)
            {
                var triggerNote = $"Trigger: Win {winConf * 100:0.0}% + Over 2.5 {overConf * 100:0.0}%";
                if (betGroup.StraightWin is not null)
                {
                    favoriteWinPicks.Add(WithAiNote(betGroup.StraightWin, triggerNote));
                }
                if (betGroup.Over25 is not null)
                {
                    favoriteOverPicks.Add(WithAiNote(betGroup.Over25, triggerNote));
                }
            }

            // 3. "BTTS (Yes) + Over 2.5" High Confidence (BTTS Yes >= 0.60, Over >= 0.65)
            if (bttsConf >= settings.GoalFrenzyBttsMin && overConf >= settings.GoalFrenzyOverMin)
            {
                var triggerNote = $"Trigger: BTTS Yes {bttsConf * 100:0.0}% + Over 2.5 {overConf * 100:0.0}%";
                if (betGroup.Over25 is not null)
                {
                    goalFrenzyOverPicks.Add(WithAiNote(betGroup.Over25, triggerNote));
                }
                if (betGroup.Btts is not null)
                {
                    goalFrenzyBttsPicks.Add(WithAiNote(betGroup.Btts, triggerNote));
                }
            }

            // 4. "Draw + BTTS (Yes)" Strike (Draw qualified >= 0.30, BTTS Yes >= 0.57)
            if (betGroup.Btts is not null &&
                drawConf >= settings.DrawBttsStrikeDrawMin &&
                bttsConf >= settings.DrawBttsStrikeBttsMin)
            {
                drawBttsStrikePicks.Add(WithAiNote(
                    betGroup.Btts,
                    $"Trigger: Draw {drawConf * 100:0.0}% + BTTS Yes {bttsConf * 100:0.0}%"));
            }
        }

        return
        [
            BuildSlip(
                BetslipKinds.SynergyUnderFortressSlipNumber,
                "Under 2.5 Fortress",
                BetslipKinds.SynergyUnderFortressTierLabel,
                $"Exploits the statistical synergy of high-probability draws (Draw ≥ {settings.UnderFortressDrawMin:0.00}) and low total goals (Under ≥ {settings.UnderFortressUnderMin:0.00}).",
                underFortressPicks,
                settings.MaxPicksPerSlip),

            BuildSlip(
                BetslipKinds.SynergyFavoriteWinSlipNumber,
                "Favorite Machine (Win)",
                BetslipKinds.SynergyFavoriteWinTierLabel,
                $"Backs dominant straight wins that simultaneously project high total goals (Win ≥ {settings.FavoriteMachineWinMin:0.00}, Over ≥ {settings.FavoriteMachineOverMin:0.00}).",
                favoriteWinPicks,
                settings.MaxPicksPerSlip),

            BuildSlip(
                BetslipKinds.SynergyFavoriteOverSlipNumber,
                "Favorite Machine (Over 2.5)",
                BetslipKinds.SynergyFavoriteOverTierLabel,
                $"Takes the Over 2.5 market on heavy favorites with high goal volume (Win ≥ {settings.FavoriteMachineWinMin:0.00}, Over ≥ {settings.FavoriteMachineOverMin:0.00}).",
                favoriteOverPicks,
                settings.MaxPicksPerSlip),

            BuildSlip(
                BetslipKinds.SynergyGoalFrenzyOverSlipNumber,
                "Goal Frenzy (Over 2.5)",
                BetslipKinds.SynergyGoalFrenzyOverTierLabel,
                $"Takes the Over 2.5 market on explosive matches with dual-threat scoring (BTTS Yes ≥ {settings.GoalFrenzyBttsMin:0.00}, Over ≥ {settings.GoalFrenzyOverMin:0.00}).",
                goalFrenzyOverPicks,
                settings.MaxPicksPerSlip),

            BuildSlip(
                BetslipKinds.SynergyGoalFrenzyBttsSlipNumber,
                "Goal Frenzy (BTTS)",
                BetslipKinds.SynergyGoalFrenzyBttsTierLabel,
                $"Backs both teams to score (Yes) in high-paced, high-confidence games (BTTS Yes ≥ {settings.GoalFrenzyBttsMin:0.00}, Over ≥ {settings.GoalFrenzyOverMin:0.00}).",
                goalFrenzyBttsPicks,
                settings.MaxPicksPerSlip),

            BuildSlip(
                BetslipKinds.SynergyDrawBttsStrikeSlipNumber,
                "Draw/BTTS Strike (BTTS)",
                BetslipKinds.SynergyDrawBttsStrikeTierLabel,
                $"Backs BTTS (Yes) in competitive draw candidates where clean sheets are statistically rare (Draw ≥ {settings.DrawBttsStrikeDrawMin:0.00}, BTTS Yes ≥ {settings.DrawBttsStrikeBttsMin:0.00}).",
                drawBttsStrikePicks,
                settings.MaxPicksPerSlip)
        ];
    }

    private static Dictionary<string, FixtureCandidateGroup> GroupCandidatesByFixture(
        IReadOnlyList<BetslipComposerCandidate> candidates)
    {
        var fixtureGroups = new Dictionary<string, FixtureCandidateGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            var key = !string.IsNullOrWhiteSpace(candidate.FixtureKey)
                ? candidate.FixtureKey
                : $"{candidate.League}|{candidate.HomeTeam}|{candidate.AwayTeam}";

            if (!fixtureGroups.TryGetValue(key, out var group))
            {
                group = new FixtureCandidateGroup { FixtureKey = key };
                fixtureGroups[key] = group;
            }

            switch (candidate.PredictionCategory)
            {
                case "Draw":
                    if (group.Draw is null || candidate.Confidence > group.Draw.Confidence)
                    {
                        group.Draw = candidate;
                    }
                    break;
                case "Under2.5Goals":
                    if (group.Under25 is null || candidate.Confidence > group.Under25.Confidence)
                    {
                        group.Under25 = candidate;
                    }
                    break;
                case "Over2.5Goals":
                    if (group.Over25 is null || candidate.Confidence > group.Over25.Confidence)
                    {
                        group.Over25 = candidate;
                    }
                    break;
                case "StraightWin":
                    if (group.StraightWin is null || candidate.Confidence > group.StraightWin.Confidence)
                    {
                        group.StraightWin = candidate;
                    }
                    break;
                case "BothTeamsScore":
                    // Strictly exclude "No BTTS" / "BTTS No" so Goal Frenzy & Draw/BTTS Strike only ever accept BTTS (Yes)!
                    if (!IsBttsNoOutcome(candidate.PredictedOutcome) &&
                        (group.Btts is null || candidate.Confidence > group.Btts.Confidence))
                    {
                        group.Btts = candidate;
                    }
                    break;
            }
        }

        return fixtureGroups;
    }

    private static bool IsBttsNoOutcome(string? predictedOutcome)
    {
        var normalized = (predictedOutcome ?? string.Empty).Trim();
        return normalized.Equals("No BTTS", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("BTTS No", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("No", StringComparison.OrdinalIgnoreCase) ||
               normalized.Equals("NG", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("No BTTS", StringComparison.OrdinalIgnoreCase);
    }

    private static BetslipComposerCandidate WithAiNote(BetslipComposerCandidate candidate, string note) =>
        new()
        {
            PredictionId = candidate.PredictionId,
            FixtureKey = candidate.FixtureKey,
            League = candidate.League,
            HomeTeam = candidate.HomeTeam,
            AwayTeam = candidate.AwayTeam,
            Market = candidate.Market,
            PredictedOutcome = candidate.PredictedOutcome,
            PredictionCategory = candidate.PredictionCategory,
            Confidence = candidate.Confidence,
            MatchDateTimeUtc = candidate.MatchDateTimeUtc,
            DecimalOdds = candidate.DecimalOdds,
            AiNote = string.IsNullOrWhiteSpace(candidate.AiNote) ? note : $"{candidate.AiNote} · {note}",
            ResearchScore = candidate.ResearchScore
        };

    private static ComposedBetslip BuildSlip(
        int slipNumber,
        string title,
        string tierLabel,
        string summary,
        List<BetslipComposerCandidate> rawPicks,
        int maxPicks)
    {
        var distinctPicks = rawPicks
            .DistinctBy(p => p.PredictionId)
            .OrderByDescending(p => p.Confidence)
            .ThenBy(p => p.MatchDateTimeUtc)
            .Take(maxPicks)
            .ToList();

        var combinedOdds = distinctPicks.Count > 0 && distinctPicks.All(p => p.DecimalOdds.HasValue && p.DecimalOdds.Value > 1)
            ? distinctPicks.Aggregate(1d, (acc, p) => acc * p.DecimalOdds!.Value)
            : (double?)null;

        return new ComposedBetslip
        {
            SlipNumber = slipNumber,
            Title = title,
            TierLabel = tierLabel,
            TargetMinSelections = 1,
            TargetMaxSelections = maxPicks,
            Selections = distinctPicks,
            ShortfallNote = distinctPicks.Count == 0 ? "No qualifying fixtures today" : null,
            AiSummary = summary,
            TargetCombinedOdds = combinedOdds,
            IsPrivate = true,
            IsSynergy = true
        };
    }
}
