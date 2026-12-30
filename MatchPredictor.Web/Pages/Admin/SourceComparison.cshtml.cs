using System.Globalization;
using System.Text.Json;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Utils;
using MatchPredictor.Web.Filters;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatchPredictor.Web.Pages.Admin;

[PrivateSelectionsAuth]
public class SourceComparisonModel : PageModel
{
    private readonly ISourceComparisonQueries _queries;

    public SourceComparisonModel(ISourceComparisonQueries queries)
    {
        _queries = queries;
    }

    public DateOnly SelectedDate { get; private set; }
    public string AgreementFilter { get; private set; } = "all";
    public string GroupFilter { get; private set; } = "all";
    public string? LeagueFilter { get; private set; }
    public int WindowDays { get; private set; } = 30;

    public SourceComparisonScoreboard Scoreboard { get; private set; } = null!;
    public IReadOnlyList<SourceComparisonFixtureView> Fixtures { get; private set; } = [];
    public IReadOnlyList<string> Leagues { get; private set; } = [];

    public int TotalFixturesCount { get; private set; }
    public int FlipFixturesCount { get; private set; }
    public int DisagreementFixturesCount { get; private set; }

    public async Task OnGetAsync(
        [FromQuery] string? date = null,
        [FromQuery] string? filter = "all",
        [FromQuery] string? group = "all",
        [FromQuery] string? league = null,
        [FromQuery] int window = 30,
        CancellationToken cancellationToken = default)
    {
        SelectedDate = ParseDateOrToday(date);
        AgreementFilter = NormalizeAgreementFilter(filter);
        GroupFilter = NormalizeGroupFilter(group);
        LeagueFilter = string.IsNullOrWhiteSpace(league) ? null : league.Trim();
        WindowDays = window switch
        {
            <= 7 => 7,
            <= 30 => 30,
            _ => 90
        };

        var parsedGroup = ParseGroup(GroupFilter);

        Scoreboard = await _queries.GetScoreboardAsync(WindowDays, cancellationToken);
        Leagues = await _queries.GetLeaguesForDateAsync(SelectedDate, cancellationToken);

        // Fetch unfiltered count metrics for the selected date/group/league so summary chips stay accurate
        var allForSlice = await _queries.GetFixturesForDateAsync(
            new SourceComparisonFilter(SelectedDate, "all", parsedGroup, LeagueFilter),
            cancellationToken);

        TotalFixturesCount = allForSlice.Count;
        FlipFixturesCount = allForSlice.Count(f => f.HasFlip);
        DisagreementFixturesCount = allForSlice.Count(f => f.HasDisagreement);

        Fixtures = AgreementFilter switch
        {
            "flips" => allForSlice.Where(f => f.HasFlip).ToList(),
            "disagreements" => allForSlice.Where(f => f.HasDisagreement).ToList(),
            _ => allForSlice
        };
    }

    public IActionResult OnPostLogout()
    {
        PrivateSelectionsAuthAttribute.ClearAuthCookie(HttpContext);
        return Redirect("/");
    }

    public static string FormatGroupLabel(ComparisonMarketGroup group) =>
        group switch
        {
            ComparisonMarketGroup.Result => "1X2 Result",
            ComparisonMarketGroup.Goals25 => "Over / Under 2.5",
            ComparisonMarketGroup.Btts => "BTTS",
            _ => group.ToString()
        };

    public static string FormatAgreementLabel(ComparisonAgreement agreement) =>
        agreement switch
        {
            ComparisonAgreement.Flip => "FLIP · Disagrees",
            ComparisonAgreement.MarginalFlip => "Marginal Flip",
            ComparisonAgreement.Weaker => "Weaker Conviction",
            ComparisonAgreement.Stronger => "Stronger Conviction",
            ComparisonAgreement.Agree => "Agrees",
            ComparisonAgreement.NoSource => "App Only",
            ComparisonAgreement.NoApp => "Source Only",
            _ => agreement.ToString()
        };

    public static string FormatAgreementCss(ComparisonAgreement agreement) =>
        agreement switch
        {
            ComparisonAgreement.Flip => "mp-sc-badge-flip",
            ComparisonAgreement.MarginalFlip => "mp-sc-badge-marginal",
            ComparisonAgreement.Weaker => "mp-sc-badge-weaker",
            ComparisonAgreement.Stronger => "mp-sc-badge-stronger",
            ComparisonAgreement.Agree => "mp-sc-badge-agree",
            _ => "mp-sc-badge-nodata"
        };

    public static IReadOnlyList<(string Label, string Value)> ParseSignalSummary(string? json, ComparisonMarketGroup group)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var result = new List<(string, string)>();

            var propName = group switch
            {
                ComparisonMarketGroup.Result => "homeWin",
                ComparisonMarketGroup.Goals25 => "over25",
                ComparisonMarketGroup.Btts => "btts",
                _ => "homeWin"
            };

            void TryAdd(string section, string displayLabel)
            {
                if (!root.TryGetProperty(section, out var node) || node.ValueKind != JsonValueKind.Object)
                {
                    return;
                }

                if (group == ComparisonMarketGroup.Result &&
                    TryGetDouble(node, "homeWin", out var h) &&
                    TryGetDouble(node, "draw", out var d) &&
                    TryGetDouble(node, "awayWin", out var a))
                {
                    result.Add((displayLabel, $"H {h:P0} / D {d:P0} / A {a:P0}"));
                }
                else if (TryGetDouble(node, propName, out var val))
                {
                    var keyLabel = group == ComparisonMarketGroup.Goals25 ? "O2.5" : "BTTS";
                    result.Add((displayLabel, $"{keyLabel} {val:P0}"));
                }
            }

            TryAdd("calculatorSignal", "Excel Calculator");
            TryAdd("bookmakerSignal", "De-vigged Bookmaker");
            TryAdd("statisticalSignal", "Dixon-Coles + Elo");

            if (root.TryGetProperty("mlSignal", out var mlNode) && mlNode.ValueKind == JsonValueKind.Number)
            {
                result.Add(("LightGBM ML", $"{mlNode.GetDouble():P0}"));
            }

            return result;
        }
        catch
        {
            return [];
        }
    }

    private static bool TryGetDouble(JsonElement element, string name, out double value)
    {
        value = 0;
        if (element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number)
        {
            value = prop.GetDouble();
            return true;
        }

        return false;
    }

    private static DateOnly ParseDateOrToday(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        return DateTimeProvider.GetLocalDate();
    }

    private static string NormalizeAgreementFilter(string? raw) =>
        (raw ?? "all").Trim().ToLowerInvariant() switch
        {
            "disagreements" => "disagreements",
            "flips" => "flips",
            _ => "all"
        };

    private static string NormalizeGroupFilter(string? raw) =>
        (raw ?? "all").Trim().ToLowerInvariant() switch
        {
            "result" => "result",
            "goals" => "goals",
            "btts" => "btts",
            _ => "all"
        };

    private static ComparisonMarketGroup? ParseGroup(string normalized) =>
        normalized switch
        {
            "result" => ComparisonMarketGroup.Result,
            "goals" => ComparisonMarketGroup.Goals25,
            "btts" => ComparisonMarketGroup.Btts,
            _ => null
        };
}
