using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.AspNetCore.Mvc;

namespace MatchPredictor.Web.Pages.Predictions;

public class Draw : FilteredPredictionPageModel
{
    public Draw(IPredictionQueries predictionQueries)
        : base(predictionQueries)
    {
    }

    public override decimal WatchConfidenceThreshold => 0.30m;
    public override decimal StrongConfidenceThreshold => 0.33m;
    public override decimal EliteConfidenceThreshold => 0.36m;

    public async Task<IActionResult> OnGet()
    {
        return await LoadAsync(PredictionQueries.GetDrawAsync(DateTimeProvider.GetLocalTime()));
    }
}
