using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Web.Configuration;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.OutputCaching;

namespace MatchPredictor.Web.Pages.Guides;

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

    [BindProperty(SupportsGet = true)]
    public string Category { get; set; } = string.Empty;

    public IReadOnlyList<GuideArticle> Guides { get; private set; } = [];
    public IReadOnlyList<string> AvailableCategories { get; private set; } = [];
    public int TotalArticleCount { get; private set; }
    public int DataJournalCount { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        var allArticles = new List<GuideArticle>();
        try
        {
            var dbArticles = await _editorialService.GetPublishedArticlesAsync(50, ct);
            allArticles.AddRange(dbArticles.Select(GuideArticle.FromEditorial));
            DataJournalCount = dbArticles.Count;
        }
        catch
        {
            // Keep Guides hub resilient if editorial table is unavailable.
        }

        var existingSlugs = new HashSet<string>(allArticles.Select(a => a.Slug), StringComparer.OrdinalIgnoreCase);
        var evergreen = _guideService.GetAllGuides()
            .Where(g => !existingSlugs.Contains(g.Slug))
            .OrderByDescending(g => g.PublishedIsoDate, StringComparer.Ordinal);
        allArticles.AddRange(evergreen);

        TotalArticleCount = allArticles.Count;

        var preferredOrder = new[]
        {
            "Weekly Data Journal",
            "Statistical Modeling",
            "Market Analytics",
            "League Analytics"
        };

        AvailableCategories = preferredOrder
            .Where(cat => allArticles.Any(a => string.Equals(a.Category, cat, StringComparison.OrdinalIgnoreCase)))
            .Concat(allArticles
                .Select(a => a.Category)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(c => !preferredOrder.Contains(c, StringComparer.OrdinalIgnoreCase)))
            .ToList();

        var normalizedCategory = (Category ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(normalizedCategory))
        {
            ViewData["Robots"] = "noindex, follow";
            Guides = allArticles
                .Where(a => string.Equals(a.Category, normalizedCategory, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        else
        {
            Guides = allArticles;
        }

        ViewData["Title"] = "Football Predictive Modeling Guides & Quantitative Research";
        ViewData["Description"] = "In-depth football analytics guides, Dixon-Coles Poisson modeling, probability calibration research, and weekly data-grounded model ledger reviews by MatchPredictor.";
    }
}
