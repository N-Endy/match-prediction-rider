using MatchPredictor.Web.Configuration;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.OutputCaching;

namespace MatchPredictor.Web.Pages.Tools;

[OutputCache(PolicyName = PublicPageOutputCachePolicy.PolicyName)]
public class PoissonCalculatorModel : PageModel
{
    public void OnGet()
    {
        ViewData["Title"] = "Football Poisson & Dixon-Coles Scoreline Calculator";
        ViewData["Description"] = "Free interactive Football Poisson & Dixon-Coles calculator: compute 1X2, BTTS, Over/Under 2.5 probabilities, fair decimal odds, and a 6x6 scoreline heatmap from Expected Goals (xG).";
    }
}
