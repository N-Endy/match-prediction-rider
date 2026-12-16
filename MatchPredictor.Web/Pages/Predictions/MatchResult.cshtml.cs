using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.AspNetCore.Mvc;

namespace MatchPredictor.Web.Pages.Predictions;

public class MatchResult : FilteredPredictionPageModel
{
    public MatchResult(IPredictionQueries predictionQueries)
        : base(predictionQueries)
    {
    }

    public override decimal WatchConfidenceThreshold => 0.50m;
    public override decimal StrongConfidenceThreshold => 0.62m;
    public override decimal EliteConfidenceThreshold => 0.75m;

    public async Task<IActionResult> OnGet()
    {
        var today = DateTimeProvider.GetLocalTime();
        // Await sequentially: IPredictionQueries uses a request-scoped EF Core DbContext.
        var straightWin = await PredictionQueries.GetStraightWinAsync(today);
        var draws = await PredictionQueries.GetDrawAsync(today);
        return await LoadAsync(straightWin, draws);
    }
}
