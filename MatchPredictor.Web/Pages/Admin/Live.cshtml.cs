using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Web.Filters;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatchPredictor.Web.Pages.Admin;

[PrivateSelectionsAuth]
public class LiveModel : PageModel
{
    private readonly ILiveTrackerQueries _queries;

    public LiveModel(ILiveTrackerQueries queries)
    {
        _queries = queries;
    }

    public LiveDashboardState State { get; private set; } = null!;

    public async Task OnGetAsync(CancellationToken cancellationToken = default)
    {
        State = await _queries.GetDashboardStateAsync(cancellationToken);
    }

    public async Task<IActionResult> OnGetStateAsync(CancellationToken cancellationToken = default)
    {
        var state = await _queries.GetDashboardStateAsync(cancellationToken);
        return new JsonResult(state);
    }

    public IActionResult OnPostLogout()
    {
        PrivateSelectionsAuthAttribute.ClearAuthCookie(HttpContext);
        return Redirect("/");
    }

    public static string FormatMinuteBadge(LiveTrackView track) =>
        track.Phase switch
        {
            LivePhase.HalfTime => "HT",
            LivePhase.Finished => "FT",
            LivePhase.Void => "VOID",
            LivePhase.Scheduled => "PRE",
            LivePhase.ExtraTime => track.Minute.HasValue ? $"{track.Minute}' ET" : "ET",
            _ => track.Minute.HasValue
                ? (track.StoppageMinute is > 0 ? $"{track.Minute}+{track.StoppageMinute}'" : $"{track.Minute}'")
                : "LIVE"
        };

    public static string FormatPhaseCss(LivePhase phase) =>
        phase switch
        {
            LivePhase.HalfTime => "is-ht",
            LivePhase.Finished or LivePhase.Void or LivePhase.Scheduled => "is-ft",
            _ => ""
        };
}
