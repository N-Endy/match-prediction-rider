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
        return await LoadAsync(
            PredictionQueries.GetOver25Async(today),
            PredictionQueries.GetUnder25Async(today),
            PredictionQueries.GetOver15Async(today),
            PredictionQueries.GetOver05HalfTimeAsync(today));
    }
}
