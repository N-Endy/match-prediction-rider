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

    double ApplyShrinkage(
        PredictionMarket market,
        double calibratedProbability,
        double? bookmakerProbability,
        bool hasSignificantDrift,
        out bool shrinkageApplied,
        string? league)
        => ApplyShrinkage(market, calibratedProbability, bookmakerProbability, hasSignificantDrift, out shrinkageApplied);

    Task RebuildProfilesAsync(CancellationToken ct = default);
}
