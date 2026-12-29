using MatchPredictor.Web.Configuration;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.OutputCaching;

namespace MatchPredictor.Web.Pages.Tools;

[OutputCache(PolicyName = PublicPageOutputCachePolicy.PolicyName)]
public class CalibrationCalculatorModel : PageModel
{
    public void OnGet()
    {
        ViewData["Title"] = "Brier Score & Football Forecast Calibration Evaluator";
        ViewData["Description"] = "Free interactive Brier Score, Log Loss, and Expected Calibration Error (ECE) calculator with live reliability bars for auditing sports and probabilistic forecasts.";
    }
}
