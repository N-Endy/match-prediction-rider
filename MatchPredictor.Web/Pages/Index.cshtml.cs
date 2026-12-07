using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Web.Configuration;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.OutputCaching;

namespace MatchPredictor.Web.Pages;

[OutputCache(PolicyName = PublicPageOutputCachePolicy.PolicyName)]
public class IndexModel : PageModel
{
    private readonly IGuideContentService _guideService;
    private readonly IEditorialContentService _editorialService;

    public IndexModel(
        IGuideContentService guideService,
        IEditorialContentService editorialService)
    {
        _guideService = guideService;
        _editorialService = editorialService;
    }

    public IReadOnlyList<GuideArticle> LatestArticles { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var combined = new List<GuideArticle>();
        try
        {
            var dbArticles = await _editorialService.GetPublishedArticlesAsync(3, ct);
            combined.AddRange(dbArticles.Select(GuideArticle.FromEditorial));
        }
        catch
        {
            // Keep homepage resilient if editorial table is unavailable during startup/migration.
        }

        if (combined.Count < 3)
        {
            var existingSlugs = new HashSet<string>(combined.Select(a => a.Slug), StringComparer.OrdinalIgnoreCase);
            var evergreen = _guideService.GetAllGuides()
                .Where(g => !existingSlugs.Contains(g.Slug))
                .OrderByDescending(g => g.PublishedIsoDate, StringComparer.Ordinal)
                .Take(3 - combined.Count);
            combined.AddRange(evergreen);
        }

        LatestArticles = combined;
    }
}
