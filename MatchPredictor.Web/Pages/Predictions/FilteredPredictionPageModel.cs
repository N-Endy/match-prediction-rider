using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Utils;
using MatchPredictor.Web.Configuration;
using MatchPredictor.Web.Helpers;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.WebUtilities;

namespace MatchPredictor.Web.Pages.Predictions;

[OutputCache(PolicyName = PublicPageOutputCachePolicy.PolicyName)]
public abstract class FilteredPredictionPageModel : PageModel
{
    protected readonly IPredictionQueries PredictionQueries;

    protected FilteredPredictionPageModel(IPredictionQueries predictionQueries)
    {
        PredictionQueries = predictionQueries;
    }

    public IReadOnlyDictionary<int, ScoreNearMissHintSet> ScoreNearMissHints { get; private set; } =
        new Dictionary<int, ScoreNearMissHintSet>();

    [BindProperty(SupportsGet = true)]
    public string Search { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)]
    public string League { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)]
    public string KickoffWindow { get; set; } = "all";

    [BindProperty(SupportsGet = true)]
    public string Status { get; set; } = "all";

    [BindProperty(SupportsGet = true)]
    public string ConfidenceBand { get; set; } = "all";

    [BindProperty(SupportsGet = true)]
    public string OutcomeFilter { get; set; } = "all";

    public List<Prediction> Matches { get; private set; } = [];
    public List<Prediction> FilteredMatches { get; private set; } = [];
    public List<string> LeagueOptions { get; private set; } = [];
    public DateTime? LastUpdatedLocal { get; private set; }
    public string LatestRunLabel { get; private set; } = string.Empty;
    public string LatestRunReason { get; private set; } = string.Empty;

    public int TotalMatchCount => Matches.Count;
    public int VisibleMatchCount => FilteredMatches.Count;
    public virtual decimal WatchConfidenceThreshold => 0.60m;
    public virtual decimal StrongConfidenceThreshold => 0.70m;
    public virtual decimal EliteConfidenceThreshold => 0.80m;
    public bool HasActiveFilters =>
        !string.IsNullOrWhiteSpace(Search) ||
        !string.IsNullOrWhiteSpace(League) ||
        !IsDefaultFilter(KickoffWindow) ||
        !IsDefaultFilter(Status) ||
        !IsDefaultFilter(ConfidenceBand) ||
        !IsDefaultFilter(OutcomeFilter);

    public string NormalizedOutcomeFilter =>
        string.IsNullOrWhiteSpace(OutcomeFilter) ? "all" : OutcomeFilter.Trim().ToLowerInvariant();

    public int CountByOutcome(string outcome)
    {
        var normalized = string.IsNullOrWhiteSpace(outcome) ? "all" : outcome.Trim().ToLowerInvariant();
        if (normalized == "all")
        {
            return Matches.Count;
        }

        return Matches.Count(prediction => MatchesOutcomeFilter(prediction, normalized));
    }

    public string BuildOutcomeUrl(string outcome)
    {
        var path = HttpContext?.Request.Path.Value ?? string.Empty;
        var query = QueryHelpers.ParseQuery(HttpContext?.Request.QueryString.Value ?? string.Empty);
        var dict = query.ToDictionary(k => k.Key, v => (string?)v.Value.ToString());
        if (string.IsNullOrWhiteSpace(outcome) || string.Equals(outcome, "all", StringComparison.OrdinalIgnoreCase))
        {
            dict.Remove("OutcomeFilter");
        }
        else
        {
            dict["OutcomeFilter"] = outcome;
        }

        return QueryHelpers.AddQueryString(path, dict);
    }

    protected async Task<IActionResult> LoadAsync(Task<IReadOnlyList<Prediction>> resultsTask)
    {
        var loaded = (await resultsTask).ToList();
        return await FinalizeLoadAsync(loaded);
    }

    protected async Task<IActionResult> LoadAsync(params Task<IReadOnlyList<Prediction>>[] resultTasks)
    {
        if (resultTasks is null || resultTasks.Length == 0)
        {
            return await FinalizeLoadAsync([]);
        }

        var batches = await Task.WhenAll(resultTasks);
        var merged = new List<Prediction>();
        var seenIds = new HashSet<int>();
        var seenFallbackKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var batch in batches)
        {
            foreach (var prediction in batch)
            {
                if (prediction.Id > 0)
                {
                    if (!seenIds.Add(prediction.Id))
                    {
                        continue;
                    }
                }
                else
                {
                    var key = $"{prediction.HomeTeam}|{prediction.AwayTeam}|{prediction.PredictionCategory}|{prediction.PredictedOutcome}|{prediction.Time}";
                    if (!seenFallbackKeys.Add(key))
                    {
                        continue;
                    }
                }

                merged.Add(prediction);
            }
        }

        // Order multi-market hubs by kickoff time ascending, then confidence descending,
        // so high-base-rate markets (e.g. Over 1.5) do not bury Draw or Over 2.5 on the "All" view.
        var ordered = merged
            .OrderBy(p => p.MatchDateTime ?? DateTime.MaxValue)
            .ThenBy(p => p.MatchLocalTime ?? TimeOnly.MaxValue)
            .ThenByDescending(PredictionDisplayHelper.GetConfidenceValue)
            .ThenBy(p => p.HomeTeam, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return await FinalizeLoadAsync(ordered);
    }

    private async Task<IActionResult> FinalizeLoadAsync(List<Prediction> loadedMatches)
    {
        Matches = loadedMatches;
        FilteredMatches = ApplyFilters(Matches).ToList();
        LeagueOptions = Matches
            .Select(match => match.League?.Trim())
            .Where(league => !string.IsNullOrWhiteSpace(league))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(league => league, StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();

        var latestPrediction = Matches
            .OrderByDescending(match => match.CreatedAt)
            .FirstOrDefault();

        if (latestPrediction is not null)
        {
            LastUpdatedLocal = DateTimeProvider.ConvertUtcToLocal(latestPrediction.CreatedAt);
            LatestRunLabel = latestPrediction.RunLabel;
            LatestRunReason = latestPrediction.RunReason;
        }

        await LoadScoreNearMissHintsAsync();
        if (PageContext?.ViewData is not null)
        {
            ViewData["ScoreNearMissHints"] = ScoreNearMissHints;
            if (HasActiveFilters || TotalMatchCount == 0)
            {
                ViewData["Robots"] = "noindex, follow";
            }

            if (VisibleMatchCount == 0)
            {
                ViewData["HideAds"] = true;
            }

            if (HttpContext is not null)
            {
                ViewData["IsAdminOperator"] = HttpContext.IsAdminOperator();
            }
        }

        return Page();
    }

    private static bool IsDefaultFilter(string? value) =>
        string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "all", StringComparison.OrdinalIgnoreCase);

    private async Task LoadScoreNearMissHintsAsync()
    {
        if (HttpContext is null || !HttpContext.IsAdminOperator() || FilteredMatches.Count == 0)
        {
            ScoreNearMissHints = new Dictionary<int, ScoreNearMissHintSet>();
            return;
        }

        var scoreLinkService = HttpContext.RequestServices.GetService<IManualScoreLinkService>();
        if (scoreLinkService is null)
        {
            ScoreNearMissHints = new Dictionary<int, ScoreNearMissHintSet>();
            return;
        }

        var predictionIds = FilteredMatches
            .Where(match => string.IsNullOrWhiteSpace(match.ActualScore))
            .Select(match => match.Id)
            .Distinct()
            .ToList();

        if (predictionIds.Count == 0)
        {
            ScoreNearMissHints = new Dictionary<int, ScoreNearMissHintSet>();
            return;
        }

        ScoreNearMissHints = await scoreLinkService.GetHintsAsync(predictionIds);
    }

    private IEnumerable<Prediction> ApplyFilters(IEnumerable<Prediction> predictions)
    {
        var nowUtc = DateTime.UtcNow;
        var normalizedSearch = (Search ?? string.Empty).Trim();
        var normalizedLeague = (League ?? string.Empty).Trim();
        var normalizedKickoff = string.IsNullOrWhiteSpace(KickoffWindow)
            ? "all"
            : KickoffWindow.Trim().ToLowerInvariant();
        var normalizedStatus = string.IsNullOrWhiteSpace(Status)
            ? "all"
            : Status.Trim().ToLowerInvariant();
        var normalizedConfidence = string.IsNullOrWhiteSpace(ConfidenceBand)
            ? "all"
            : ConfidenceBand.Trim().ToLowerInvariant();
        var normalizedOutcome = string.IsNullOrWhiteSpace(OutcomeFilter)
            ? "all"
            : OutcomeFilter.Trim().ToLowerInvariant();

        foreach (var prediction in predictions)
        {
            if (!MatchesOutcomeFilter(prediction, normalizedOutcome))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(normalizedSearch))
            {
                var haystack = $"{prediction.League} {prediction.HomeTeam} {prediction.AwayTeam} {prediction.PredictedOutcome}";
                if (!haystack.Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(normalizedLeague) &&
                !string.Equals(prediction.League, normalizedLeague, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!MatchesKickoffWindow(prediction, normalizedKickoff))
            {
                continue;
            }

            if (!MatchesStatus(prediction, normalizedStatus, nowUtc))
            {
                continue;
            }

            if (!MatchesConfidence(prediction, normalizedConfidence))
            {
                continue;
            }

            yield return prediction;
        }
    }

    private static bool MatchesOutcomeFilter(Prediction prediction, string normalizedOutcome)
    {
        if (string.IsNullOrWhiteSpace(normalizedOutcome) || normalizedOutcome == "all")
        {
            return true;
        }

        var outcome = (prediction.PredictedOutcome ?? string.Empty).Trim();
        var category = (prediction.PredictionCategory ?? string.Empty).Trim();

        return normalizedOutcome switch
        {
            "yes" or "btts" => !outcome.Contains("no", StringComparison.OrdinalIgnoreCase),
            "no" or "nobtts" => outcome.Contains("no", StringComparison.OrdinalIgnoreCase),
            "home" => category.Equals("StraightWin", StringComparison.OrdinalIgnoreCase) &&
                      outcome.Equals("Home Win", StringComparison.OrdinalIgnoreCase),
            "away" => category.Equals("StraightWin", StringComparison.OrdinalIgnoreCase) &&
                      outcome.Equals("Away Win", StringComparison.OrdinalIgnoreCase),
            "draw" => category.Equals("Draw", StringComparison.OrdinalIgnoreCase) ||
                      outcome.Equals("Draw", StringComparison.OrdinalIgnoreCase),
            "1x" => outcome.Equals("1X", StringComparison.OrdinalIgnoreCase) ||
                    outcome.Equals("1/X", StringComparison.OrdinalIgnoreCase),
            "x2" => outcome.Equals("X2", StringComparison.OrdinalIgnoreCase) ||
                    outcome.Equals("X/2", StringComparison.OrdinalIgnoreCase),
            "12" => outcome.Equals("12", StringComparison.OrdinalIgnoreCase) ||
                    outcome.Equals("1/2", StringComparison.OrdinalIgnoreCase),
            "over25" => category.Equals("Over2.5Goals", StringComparison.OrdinalIgnoreCase),
            "under25" => category.Equals("Under2.5Goals", StringComparison.OrdinalIgnoreCase),
            "over15" => category.Equals("Over1.5Goals", StringComparison.OrdinalIgnoreCase),
            "over05ht" => category.Equals("Over0.5HT", StringComparison.OrdinalIgnoreCase),
            _ => true
        };
    }

    private static bool MatchesKickoffWindow(Prediction prediction, string kickoffWindow)
    {
        if (string.IsNullOrWhiteSpace(kickoffWindow) || kickoffWindow == "all")
        {
            return true;
        }

        var localTime = prediction.MatchLocalTime ?? DateTimeProvider.ParseLocalTimeOrNull(prediction.Time);
        if (!localTime.HasValue)
        {
            return true;
        }

        var hour = localTime.Value.Hour;
        return kickoffWindow switch
        {
            "morning" => hour is >= 0 and < 12,
            "afternoon" => hour is >= 12 and < 17,
            "evening" => hour is >= 17 and < 21,
            "late" => hour is >= 21,
            _ => true
        };
    }

    private static bool MatchesStatus(Prediction prediction, string status, DateTime nowUtc)
    {
        if (string.IsNullOrWhiteSpace(status) || status == "all")
        {
            return true;
        }

        var isLive = PredictionDisplayHelper.IsActuallyLive(prediction, nowUtc);
        var isFinished = !isLive && !string.IsNullOrWhiteSpace(prediction.ActualScore);
        var isUpcoming = !isLive && !isFinished;

        return status switch
        {
            "upcoming" => isUpcoming,
            "live" => isLive,
            "finished" => isFinished,
            _ => true
        };
    }

    private bool MatchesConfidence(Prediction prediction, string confidenceBand)
    {
        if (string.IsNullOrWhiteSpace(confidenceBand) || confidenceBand == "all")
        {
            return true;
        }

        var confidence = PredictionDisplayHelper.GetConfidenceValue(prediction);
        return confidenceBand switch
        {
            "elite" => confidence >= EliteConfidenceThreshold,
            "strong" => confidence >= StrongConfidenceThreshold,
            "watch" => confidence >= WatchConfidenceThreshold,
            _ => true
        };
    }
}
