using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Interfaces;

public interface IBookmakerShrinkageTuningService
{
    double ApplyShrinkage(
        PredictionMarket market,
        double calibratedProbability,
        double? bookmakerProbability,
        bool hasSignificantDrift,
        out bool shrinkageApplied);

    Task RebuildProfilesAsync(CancellationToken ct = default);
}
