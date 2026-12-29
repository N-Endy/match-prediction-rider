using MatchPredictor.Web.Configuration;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.OutputCaching;

namespace MatchPredictor.Web.Pages.Tools;

[OutputCache(PolicyName = PublicPageOutputCachePolicy.PolicyName)]
public class IndexModel : PageModel
{
    public void OnGet()
    {
        ViewData["Title"] = "Free Football Analytics & Probability Calculators";
        ViewData["Description"] = "Interactive football modeling calculators: Bivariate Poisson & Dixon-Coles scoreline heatmap, No-Vig Fair Odds & Shin margin removal, and Brier Score calibration evaluator.";
    }
}
