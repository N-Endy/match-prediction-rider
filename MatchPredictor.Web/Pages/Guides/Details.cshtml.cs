using System.Text.Json;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Web.Configuration;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.OutputCaching;

namespace MatchPredictor.Web.Pages.Guides;

[OutputCache(PolicyName = PublicPageOutputCachePolicy.PolicyName)]
public class DetailsModel : PageModel
{
    private readonly IGuideContentService _guideService;
    private readonly IEditorialContentService _editorialService;

    public DetailsModel(
        IGuideContentService guideService,
        IEditorialContentService editorialService)
    {
        _guideService = guideService;
        _editorialService = editorialService;
    }

    public GuideArticle Article { get; private set; } = null!;
    public IReadOnlyList<GuideArticle> RelatedArticles { get; private set; } = [];
    public string CanonicalUrl { get; private set; } = string.Empty;
    public string JsonLd { get; private set; } = string.Empty;

    public async Task<IActionResult> OnGetAsync(string slug, CancellationToken ct)
    {
        var article = _guideService.GetGuideBySlug(slug);
        if (article is null)
        {
            try
            {
                var dbArticle = await _editorialService.GetPublishedBySlugAsync(slug, ct);
                if (dbArticle is not null)
                {
                    article = GuideArticle.FromEditorial(dbArticle);
                }
            }
            catch
            {
                // Fall through to 404 if DB is unavailable.
            }
        }

        if (article is null)
        {
            return NotFound();
        }

        Article = article;
        RelatedArticles = _guideService.GetAllGuides()
            .Where(g => !string.Equals(g.Slug, article.Slug, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(g => string.Equals(g.Category, article.Category, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(g => g.PublishedIsoDate, StringComparer.Ordinal)
            .Take(3)
            .ToList();

        var origin = $"{Request.Scheme}://{Request.Host.Value}";
        CanonicalUrl = $"{origin}/guides/{article.Slug}";

        ViewData["Title"] = $"{article.Title} – MatchPredictor";
        ViewData["Description"] = article.Summary;

        var isoDate = string.IsNullOrWhiteSpace(article.PublishedIsoDate)
            ? "2026-12-07"
            : article.PublishedIsoDate;

        var schemaData = new Dictionary<string, object?>
        {
            ["@context"] = "https://schema.org",
            ["@type"] = "Article",
            ["headline"] = article.Title,
            ["description"] = article.Summary,
            ["author"] = new Dictionary<string, string>
            {
                ["@type"] = "Person",
                ["name"] = article.AuthorName,
                ["jobTitle"] = article.AuthorRole,
                ["url"] = $"{origin}/about"
            },
            ["publisher"] = new Dictionary<string, string>
            {
                ["@type"] = "Organization",
                ["name"] = "MatchPredictor",
                ["url"] = origin
            },
            ["mainEntityOfPage"] = CanonicalUrl,
            ["datePublished"] = $"{isoDate}T00:00:00Z",
            ["dateModified"] = $"{isoDate}T00:00:00Z"
        };

        JsonLd = JsonSerializer.Serialize(schemaData, new JsonSerializerOptions { WriteIndented = false });

        return Page();
    }
}
