using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.AspNetCore.Mvc;

namespace MatchPredictor.Web.Pages.Predictions;

public class Goals : FilteredPredictionPageModel
{
    public Goals(IPredictionQueries predictionQueries)
        : base(predictionQueries)
    {
    }

    public async Task<IActionResult> OnGet()
    {
        var today = DateTimeProvider.GetLocalTime();
        // Await sequentially: IPredictionQueries uses a request-scoped EF Core DbContext.
        var over25 = await PredictionQueries.GetOver25Async(today);
        var under25 = await PredictionQueries.GetUnder25Async(today);
        var over15 = await PredictionQueries.GetOver15Async(today);
        var over05Ht = await PredictionQueries.GetOver05HalfTimeAsync(today);
        return await LoadAsync(over25, under25, over15, over05Ht);
    }
}
