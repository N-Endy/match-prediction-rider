using MatchPredictor.Web.Configuration;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.OutputCaching;

namespace MatchPredictor.Web.Pages.Tools;

[OutputCache(PolicyName = PublicPageOutputCachePolicy.PolicyName)]
public class FairOddsCalculatorModel : PageModel
{
    public void OnGet()
    {
        ViewData["Title"] = "No-Vig Fair Odds & Shin Margin Removal Calculator";
        ViewData["Description"] = "Free interactive No-Vig Fair Odds calculator comparing Proportional, Power, and Shin's Method de-vigging on 2-way and 3-way football markets with Expected Value (EV) calculation.";
    }
}
