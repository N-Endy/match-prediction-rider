using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Interfaces;

public interface IEditorialContentService
{
    Task<EditorialArticle?> GenerateWeeklyModelRecapAsync(CancellationToken ct = default);
    Task<EditorialArticle?> GenerateWeekendStatisticalBriefingAsync(CancellationToken ct = default);
    Task<IReadOnlyList<EditorialArticle>> GetPublishedArticlesAsync(int limit = 50, CancellationToken ct = default);
    Task<EditorialArticle?> GetPublishedBySlugAsync(string slug, CancellationToken ct = default);
}
