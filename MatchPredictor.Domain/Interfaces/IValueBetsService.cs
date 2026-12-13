using MatchPredictor.Domain.Models;

namespace MatchPredictor.Domain.Interfaces;

public sealed record ValueBetReportOptions
{
    public bool IncludePerformanceSummary { get; init; } = true;
    public bool IncludeAiJustifications { get; init; } = true;
}

public interface IValueBetsService
{
    Task<IEnumerable<ValueBetDto>> GetTopValueBetsAsync(int limit = 60, CancellationToken ct = default);
    Task<ValueBetReportDto> GetValueBetReportAsync(int limit = 60, CancellationToken ct = default);
    Task<ValueBetReportDto> GetValueBetReportAsync(int limit, ValueBetReportOptions? options, CancellationToken ct = default)
        => GetValueBetReportAsync(limit, ct);
}
