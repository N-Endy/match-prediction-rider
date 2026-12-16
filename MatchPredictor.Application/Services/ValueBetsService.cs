using System.Text.Json;
using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Statistics;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatchPredictor.Application.Services;

public class ValueBetsService : IValueBetsService
{
    private const int MaxAiExplanationCount = 12;

    private readonly ApplicationDbContext _dbContext;
    private readonly IDataAnalyzerService _dataAnalyzerService;
    private readonly IThresholdTuningService _thresholdTuningService;
    private readonly IAiAdvisorService _aiAdvisorService;
    private readonly ISourceMarketPricingService _sourceMarketPricingService;
    private readonly PredictionSettings _settings;
    private readonly ILogger<ValueBetsService> _logger;

    public ValueBetsService(
        ApplicationDbContext dbContext,
        IDataAnalyzerService dataAnalyzerService,
        IThresholdTuningService thresholdTuningService,
        IAiAdvisorService aiAdvisorService,
        ISourceMarketPricingService sourceMarketPricingService,
        IOptions<PredictionSettings> options,
        ILogger<ValueBetsService> logger)
    {
        _dbContext = dbContext;
        _dataAnalyzerService = dataAnalyzerService;
        _thresholdTuningService = thresholdTuningService;
        _aiAdvisorService = aiAdvisorService;
        _sourceMarketPricingService = sourceMarketPricingService;
        _settings = options.Value;
        _logger = logger;
    }

    public async Task<IEnumerable<ValueBetDto>> GetTopValueBetsAsync(int limit = 60, CancellationToken ct = default)
    {
        var report = await GetValueBetReportAsync(limit, ct);
        return report.Bets;
    }

    public Task<ValueBetReportDto> GetValueBetReportAsync(int limit = 60, CancellationToken ct = default)
    {
        return GetValueBetReportAsync(limit, options: null, ct);
    }

    public async Task<ValueBetReportDto> GetValueBetReportAsync(
        int limit,
        ValueBetReportOptions? options,
        CancellationToken ct = default)
    {
        var effectiveOptions = options ?? new ValueBetReportOptions();
        var now = DateTimeProvider.GetLocalTime();
        var todayLocalDate = DateOnly.FromDateTime(now);
        var nowUtc = DateTime.UtcNow;
        var currentLocalTime = TimeOnly.FromDateTime(now);
        var exclusionCounts = CreateExclusionCountMap();
        var report = new ValueBetReportDto
        {
            GeneratedAtLocal = now
        };
        if (effectiveOptions.IncludePerformanceSummary)
        {
            report.PerformanceSummary = await BuildPerformanceSummaryAsync(ct);
        }

        var upcomingMatches = await _dbContext.MatchDatas
            .AsNoTracking()
            .Where(m => m.MatchLocalDate == todayLocalDate)
            .Where(m =>
                (m.MatchDateTime.HasValue && m.MatchDateTime.Value >= nowUtc) ||
                (!m.MatchDateTime.HasValue && m.MatchLocalTime.HasValue && m.MatchLocalTime.Value >= currentLocalTime))
            .OrderBy(m => m.MatchDateTime)
            .ThenBy(m => m.MatchLocalTime)
            .ToListAsync(ct);

        if (!upcomingMatches.Any())
        {
            _logger.LogInformation("No upcoming matches available for Value Bets today.");
            report.ExclusionBreakdown = BuildExclusionBreakdown(exclusionCounts);
            return report;
        }

        upcomingMatches = upcomingMatches
            .Where(match => !UnsupportedFixtureFilter.IsBookingsFixture(match.HomeTeam, match.AwayTeam))
            .ToList();

        if (!upcomingMatches.Any())
        {
            _logger.LogInformation("No upcoming matches available for Value Bets today after excluding bookings fixtures.");
            report.ExclusionBreakdown = BuildExclusionBreakdown(exclusionCounts);
            return report;
        }

        IReadOnlyList<SourceMarketFixture> sourceMarketFixtures = [];
        try
        {
            sourceMarketFixtures = await _sourceMarketPricingService.GetTodaySourceMarketFixturesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load source market fixtures for Value Bets. Falling back to stored source probabilities only.");
            AddWarning(report, "Live source pricing is unavailable right now. Using the latest stored sync pricing where possible.");
        }

        var candidateBets = new List<ValueBetCandidate>();
        var currentPredictions = await _dbContext.Predictions
            .AsNoTracking()
            .Where(prediction => prediction.MatchLocalDate == todayLocalDate)
            .Where(prediction => prediction.IsCurrentRevision)
            .ToListAsync(ct);
        currentPredictions = currentPredictions
            .Where(prediction => !UnsupportedFixtureFilter.IsBookingsFixture(prediction.HomeTeam, prediction.AwayTeam))
            .ToList();
        var currentPredictionLookup = currentPredictions
            .GroupBy(prediction => BuildCurrentPredictionLookupKey(
                FixtureIdentityFactory.FromPrediction(prediction).FixtureKey,
                prediction.PredictionCategory,
                prediction.PredictedOutcome),
                StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(prediction => prediction.RevisionNumber)
                    .ThenByDescending(prediction => prediction.CreatedAt)
                    .First(),
                StringComparer.Ordinal);

        var bookmakerSignals = BookmakerSignalSetBuilder.Build(upcomingMatches, sourceMarketFixtures);

        Dictionary<string, List<PredictionCandidate>>? batchedByLeagueAndTeams = null;
        Dictionary<string, List<PredictionCandidate>>? batchedByTeams = null;
        HashSet<string>? uniqueTeamPairKeys = null;
        if (upcomingMatches.Count > 1)
        {
            try
            {
                var batchedCandidates = _dataAnalyzerService.BuildForecastCandidates(upcomingMatches, bookmakerSignals);
                batchedByLeagueAndTeams = new Dictionary<string, List<PredictionCandidate>>(StringComparer.OrdinalIgnoreCase);
                batchedByTeams = new Dictionary<string, List<PredictionCandidate>>(StringComparer.OrdinalIgnoreCase);
                foreach (var candidate in batchedCandidates)
                {
                    var fullKey = BuildMatchCandidateLookupKey(candidate.League, candidate.HomeTeam, candidate.AwayTeam);
                    if (!batchedByLeagueAndTeams.TryGetValue(fullKey, out var fullList))
                    {
                        fullList = [];
                        batchedByLeagueAndTeams[fullKey] = fullList;
                    }
                    fullList.Add(candidate);

                    var teamsKey = BuildTeamPairLookupKey(candidate.HomeTeam, candidate.AwayTeam);
                    if (!batchedByTeams.TryGetValue(teamsKey, out var teamsList))
                    {
                        teamsList = [];
                        batchedByTeams[teamsKey] = teamsList;
                    }
                    teamsList.Add(candidate);
                }

                uniqueTeamPairKeys = upcomingMatches
                    .GroupBy(m => BuildTeamPairLookupKey(m.HomeTeam, m.AwayTeam), StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() == 1)
                    .Select(g => g.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Batched Value Bets forecast generation failed for {MatchCount} fixture(s). Falling back to per-fixture isolation.",
                    upcomingMatches.Count);
            }
        }

        foreach (var match in upcomingMatches)
        {
            try
            {
                IReadOnlyList<PredictionCandidate> forecastCandidates;
                if (batchedByLeagueAndTeams is not null && batchedByTeams is not null && uniqueTeamPairKeys is not null)
                {
                    var fullKey = BuildMatchCandidateLookupKey(match.League, match.HomeTeam, match.AwayTeam);
                    var teamsKey = BuildTeamPairLookupKey(match.HomeTeam, match.AwayTeam);
                    if (batchedByLeagueAndTeams.TryGetValue(fullKey, out var exactList))
                    {
                        forecastCandidates = exactList;
                    }
                    else if (uniqueTeamPairKeys.Contains(teamsKey) && batchedByTeams.TryGetValue(teamsKey, out var fallbackList))
                    {
                        forecastCandidates = fallbackList;
                    }
                    else
                    {
                        forecastCandidates = [];
                    }
                }
                else
                {
                    forecastCandidates = _dataAnalyzerService.BuildForecastCandidates([match], bookmakerSignals);
                }
                report.ConsideredCandidateCount += forecastCandidates.Count;
                var pricedCandidates = new List<ValueBetCandidate>();
                var matchFixtureKey = FixtureIdentityFactory.FromMatchData(match).FixtureKey;
                var sourceFixture = SourceMarketFixtureMatcher.FindBestFixture(
                    sourceMarketFixtures,
                    match.HomeTeam,
                    match.AwayTeam,
                    match.League,
                    ResolveScheduledUtc(match));

                foreach (var forecastCandidate in forecastCandidates)
                {
                    if (!MarketQuoteResolver.TryResolve(
                            match,
                            sourceFixture,
                            forecastCandidate.Market,
                            forecastCandidate.PredictedOutcome,
                            out var marketQuote))
                    {
                        IncrementExclusion(exclusionCounts, "no_source_price");
                        continue;
                    }

                    var thresholdDecision = ResolveThresholdDecision(forecastCandidate.Market);
                    var calibratedProbability = Math.Clamp(forecastCandidate.CalibratedProbability, 0.0, 1.0);
                    if (calibratedProbability < thresholdDecision.Threshold)
                    {
                        IncrementExclusion(exclusionCounts, "below_threshold");
                        continue;
                    }

                    var edge = calibratedProbability - marketQuote.MarketProbability;
                    if (edge < _settings.ValueBetMinimumEdge)
                    {
                        IncrementExclusion(exclusionCounts, "insufficient_edge");
                        continue;
                    }

                    if (forecastCandidate.PredictionCategory is "Over1.5Goals" or "DoubleChance" && marketQuote.DecimalOdds < 1.25)
                    {
                        IncrementExclusion(exclusionCounts, "odds_below_floor");
                        continue;
                    }

                    if (forecastCandidate.PredictionCategory == "Over0.5HT" && marketQuote.DecimalOdds < _settings.MinOver05HalfTimeOdds)
                    {
                        IncrementExclusion(exclusionCounts, "odds_below_floor");
                        continue;
                    }

                    var expectedValuePercent = BetPricingMath.CalculateExpectedValuePercent(calibratedProbability, marketQuote.DecimalOdds) ?? 0d;
                    currentPredictionLookup.TryGetValue(
                        BuildCurrentPredictionLookupKey(
                            matchFixtureKey,
                            forecastCandidate.PredictionCategory,
                            forecastCandidate.PredictedOutcome),
                        out var linkedPrediction);

                    pricedCandidates.Add(new ValueBetCandidate
                    {
                        CandidateKey = BuildCandidateKey(
                            forecastCandidate.Date,
                            forecastCandidate.Time,
                            forecastCandidate.League,
                            forecastCandidate.HomeTeam,
                            forecastCandidate.AwayTeam,
                            forecastCandidate.PredictionCategory,
                            forecastCandidate.PredictedOutcome),
                        PredictionId = linkedPrediction?.Id,
                        MatchDateTimeUtc = match.MatchDateTime ?? ResolveScheduledUtc(match),
                        League = forecastCandidate.League,
                        HomeTeam = forecastCandidate.HomeTeam,
                        AwayTeam = forecastCandidate.AwayTeam,
                        KickoffTime = forecastCandidate.Time,
                        PredictionCategory = forecastCandidate.PredictionCategory,
                        PredictedOutcome = forecastCandidate.PredictedOutcome,
                        MathematicalProbability = calibratedProbability,
                        MarketProbability = marketQuote.MarketProbability,
                        DecimalOdds = marketQuote.DecimalOdds,
                        ImpliedProbability = marketQuote.ImpliedProbability,
                        ExpectedValuePercent = expectedValuePercent,
                        Edge = edge,
                        ThresholdUsed = thresholdDecision.Threshold,
                        ThresholdSource = thresholdDecision.ThresholdSource,
                        CalibratorUsed = forecastCandidate.CalibratorUsed,
                        PricingSource = marketQuote.PricingSource,
                        OddsFreshness = marketQuote.OddsFreshness,
                        OddsDerivationSource = marketQuote.OddsDerivationSource,
                        EdgeSource = BuildEdgeSource(calibratedProbability, marketQuote.MarketProbability),
                        FeatureContributionsJson = forecastCandidate.FeatureContributionsJson
                    });
                }

                candidateBets.AddRange(SelectBestMatchCandidates(pricedCandidates));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Skipping Value Bets analysis for {HomeTeam} vs {AwayTeam} in {League} because its data could not be processed safely.",
                    match.HomeTeam,
                    match.AwayTeam,
                    match.League);
                IncrementExclusion(exclusionCounts, "processing_error");
                AddWarning(report, "Some fixtures were skipped because their source data could not be processed safely. Showing the value bets that were still available.");
            }
        }

        var topCandidates = candidateBets
            .OrderByDescending(c => c.ExpectedValuePercent)
            .ThenByDescending(c => c.Edge)
            .ThenByDescending(c => c.MathematicalProbability)
            .ThenBy(c => c.KickoffTime)
            .Take(limit)
            .ToList();

        if (!topCandidates.Any())
        {
            report.ExclusionBreakdown = BuildExclusionBreakdown(exclusionCounts);
            return report;
        }

        foreach (var candidate in topCandidates)
        {
            candidate.AiJustification = BuildFallbackJustification(candidate);
        }

        await PopulateSettledOutcomeSignalsAsync(topCandidates, ct);

        var candidatesForAi = effectiveOptions.IncludeAiJustifications
            ? topCandidates.Take(MaxAiExplanationCount).ToList()
            : [];
        if (candidatesForAi.Count > 0)
        {
            var payloadToAnalyze = JsonSerializer.Serialize(new
            {
                Picks = candidatesForAi.Select(candidate =>
                {
                    var signalBreakdown = SignalBreakdownParser.TryParse(
                        candidate.FeatureContributionsJson,
                        candidate.PredictionCategory,
                        candidate.PredictedOutcome,
                        candidate.MathematicalProbability);

                    return new
                    {
                        candidate.CandidateKey,
                        candidate.League,
                        candidate.HomeTeam,
                        candidate.AwayTeam,
                        candidate.KickoffTime,
                        candidate.PredictionCategory,
                        candidate.PredictedOutcome,
                        ModelProbabilityPct = Math.Round(candidate.MathematicalProbability * 100, 1),
                        MarketProbabilityPct = Math.Round(candidate.MarketProbability * 100, 1),
                        DecimalOdds = Math.Round(candidate.DecimalOdds, 2),
                        ImpliedProbabilityPct = Math.Round(candidate.ImpliedProbability * 100, 1),
                        ExpectedValuePct = Math.Round(candidate.ExpectedValuePercent * 100, 1),
                        EdgePctPoints = Math.Round(candidate.Edge * 100, 1),
                        ThresholdPct = Math.Round(candidate.ThresholdUsed * 100, 1),
                        candidate.ThresholdSource,
                        candidate.CalibratorUsed,
                        signalBreakdown = signalBreakdown is null
                            ? null
                            : new
                            {
                                modelSignals = SignalBreakdownParser.ToPayloadObject(signalBreakdown),
                                allSignalsAlign = signalBreakdown.SignalAgreement.AllSignalsAlign,
                                modelDivergesFromBookmaker = signalBreakdown.SignalAgreement.ModelDivergesFromBookmaker,
                                thinHistory = signalBreakdown.SignalAgreement.ThinHistory,
                                signalSpreadPoints = signalBreakdown.SignalAgreement.SignalSpreadPoints,
                                summary = signalBreakdown.SignalAgreement.Summary
                            }
                    };
                })
            });

            try
            {
                var aiResponseJson = await _aiAdvisorService.AnalyzeValueBetsAsync(payloadToAnalyze, ct);

                if (aiResponseJson.StartsWith("❌") || aiResponseJson.StartsWith("⏳") || aiResponseJson.StartsWith("⚠️"))
                {
                    _logger.LogWarning("AI Advisor returned an error/warning for Value Bets: {Message}", aiResponseJson);
                    AddWarning(report, "AI notes are temporarily unavailable. Showing deterministic value bets instead.");
                }
                else
                {
                    var aiJustifications = ParseAiJustifications(aiResponseJson);
                    foreach (var candidate in topCandidates)
                    {
                        if (aiJustifications.TryGetValue(candidate.CandidateKey, out var justification) &&
                            !string.IsNullOrWhiteSpace(justification))
                        {
                            candidate.AiJustification = justification.Trim();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falling back to deterministic Value Bet justifications after AI processing failed.");
                AddWarning(report, "AI notes are temporarily unavailable. Showing deterministic value bets instead.");
            }
        }

        ApplySimultaneousKellyOptimization(topCandidates);

        report.IncludedCandidateCount = topCandidates.Count;
        report.ExclusionBreakdown = BuildExclusionBreakdown(exclusionCounts);
        report.Bets = topCandidates.Select(candidate => candidate.ToDto()).ToList();
        return report;
    }

    private void ApplySimultaneousKellyOptimization(List<ValueBetCandidate> candidates)
    {
        if (candidates.Count == 0)
        {
            return;
        }

        var simCandidates = candidates.Select(c => new SimultaneousKellyCandidate(
            CandidateKey: c.CandidateKey,
            FixtureKey: $"{c.HomeTeam}|{c.AwayTeam}|{c.League}",
            ModelProbability: c.MathematicalProbability,
            DecimalOdds: c.DecimalOdds,
            KickoffUtc: c.MatchDateTimeUtc ?? DateTime.UtcNow,
            Edge: c.Edge,
            ExpectedValuePercent: c.ExpectedValuePercent
        )).ToList();

        var options = new SimultaneousKellyOptions(
            MaxWindowExposureFraction: _settings.MaxConcurrentWindowExposureFraction,
            WindowToleranceMinutes: _settings.ConcurrentWindowToleranceMinutes,
            KellyFraction: BetPricingMath.DefaultKellyFraction,
            EnforceFixtureExclusivity: _settings.EnforceFixtureExclusivityInSimultaneousKelly
        );

        var allocations = BetPricingMath.OptimizeSimultaneousKellyStakes(simCandidates, options);

        foreach (var c in candidates)
        {
            if (allocations.TryGetValue(c.CandidateKey, out var alloc))
            {
                c.StandaloneKellyStakeFraction = alloc.StandaloneStakeFraction;
                c.PortfolioKellyStakeFraction = alloc.PortfolioStakeFraction;
                c.ConcurrentWindowBetCount = alloc.WindowConcurrentBetCount;
                c.WindowTotalExposureFraction = alloc.WindowTotalExposureFraction;
                c.IsPortfolioCapped = alloc.WasCapped;
                c.ExcludedDueToFixtureExclusivity = alloc.ExcludedDueToFixtureExclusivity;
            }
            else
            {
                var standalone = BetPricingMath.CalculateFractionalKellyStakeFraction(
                    c.MathematicalProbability, c.DecimalOdds, BetPricingMath.DefaultKellyFraction);
                c.StandaloneKellyStakeFraction = standalone;
                c.PortfolioKellyStakeFraction = standalone;
                c.ConcurrentWindowBetCount = 1;
                c.WindowTotalExposureFraction = standalone;
                c.IsPortfolioCapped = false;
                c.ExcludedDueToFixtureExclusivity = false;
            }
        }
    }

    private IEnumerable<ValueBetCandidate> SelectBestMatchCandidates(IEnumerable<ValueBetCandidate> candidates)
    {
        var candidateList = candidates.ToList();
        var selected = new List<ValueBetCandidate>();

        var bestOneX2Candidate = candidateList
            .Where(candidate => candidate.PredictionCategory == "StraightWin")
            .OrderByDescending(candidate => candidate.ExpectedValuePercent)
            .ThenByDescending(candidate => candidate.Edge)
            .ThenByDescending(candidate => candidate.MathematicalProbability)
            .FirstOrDefault();

        if (bestOneX2Candidate != null)
        {
            selected.Add(bestOneX2Candidate);
        }

        var bestTotalsCandidate = candidateList
            .Where(candidate => candidate.PredictionCategory is "Over2.5Goals" or "Under2.5Goals")
            .OrderByDescending(candidate => candidate.ExpectedValuePercent)
            .ThenByDescending(candidate => candidate.Edge)
            .ThenByDescending(candidate => candidate.MathematicalProbability)
            .FirstOrDefault();

        if (bestTotalsCandidate != null)
        {
            selected.Add(bestTotalsCandidate);
        }

        var bestOver15Candidate = candidateList
            .Where(candidate => candidate.PredictionCategory == "Over1.5Goals")
            .OrderByDescending(candidate => candidate.ExpectedValuePercent)
            .ThenByDescending(candidate => candidate.Edge)
            .ThenByDescending(candidate => candidate.MathematicalProbability)
            .FirstOrDefault();

        if (bestOver15Candidate != null)
        {
            selected.Add(bestOver15Candidate);
        }

        var bestDoubleChanceCandidate = candidateList
            .Where(candidate => candidate.PredictionCategory == "DoubleChance")
            .OrderByDescending(candidate => candidate.ExpectedValuePercent)
            .ThenByDescending(candidate => candidate.Edge)
            .ThenByDescending(candidate => candidate.MathematicalProbability)
            .FirstOrDefault();

        if (bestDoubleChanceCandidate != null)
        {
            selected.Add(bestDoubleChanceCandidate);
        }

        var bestDrawCandidate = candidateList
            .Where(candidate => candidate.PredictionCategory == "Draw")
            .OrderByDescending(candidate => candidate.ExpectedValuePercent)
            .ThenByDescending(candidate => candidate.Edge)
            .ThenByDescending(candidate => candidate.MathematicalProbability)
            .FirstOrDefault();

        if (bestDrawCandidate != null)
        {
            selected.Add(bestDrawCandidate);
        }

        var bestOver05HtCandidate = candidateList
            .Where(candidate => candidate.PredictionCategory == "Over0.5HT")
            .OrderByDescending(candidate => candidate.ExpectedValuePercent)
            .ThenByDescending(candidate => candidate.Edge)
            .ThenByDescending(candidate => candidate.MathematicalProbability)
            .FirstOrDefault();

        if (bestOver05HtCandidate != null)
        {
            selected.Add(bestOver05HtCandidate);
        }

        selected.AddRange(candidateList.Where(candidate => candidate.PredictionCategory == "BothTeamsScore"));
        return selected;
    }

    private ThresholdDecision ResolveThresholdDecision(PredictionMarket market)
    {
        return market switch
        {
            PredictionMarket.BothTeamsScore => _thresholdTuningService.GetThresholdDecision(PredictionMarket.BothTeamsScore, _settings.BttsScoreThreshold),
            PredictionMarket.Over25Goals => _thresholdTuningService.GetThresholdDecision(PredictionMarket.Over25Goals, _settings.OverTwoGoalsStrongThreshold),
            PredictionMarket.Under25Goals => _thresholdTuningService.GetThresholdDecision(PredictionMarket.Under25Goals, _settings.UnderTwoGoalsStrongThreshold),
            PredictionMarket.Draw => _thresholdTuningService.GetThresholdDecision(PredictionMarket.Draw, _settings.DrawStrongThreshold),
            PredictionMarket.HomeWin => _thresholdTuningService.GetThresholdDecision(PredictionMarket.HomeWin, _settings.HomeWinStrong),
            PredictionMarket.AwayWin => _thresholdTuningService.GetThresholdDecision(PredictionMarket.AwayWin, _settings.AwayWinStrong),
            PredictionMarket.Over15Goals => _thresholdTuningService.GetThresholdDecision(PredictionMarket.Over15Goals, _settings.OverOneFiveStrongThreshold),
            PredictionMarket.DoubleChance => _thresholdTuningService.GetThresholdDecision(PredictionMarket.DoubleChance, _settings.DoubleChanceStrongThreshold),
            PredictionMarket.Over05HalfTime => _thresholdTuningService.GetThresholdDecision(PredictionMarket.Over05HalfTime, _settings.Over05HalfTimeStrongThreshold),
            _ => new ThresholdDecision
            {
                Threshold = 1.0,
                ThresholdSource = "Unsupported"
            }
        };
    }

    private static DateTime? ResolveScheduledUtc(MatchData match)
    {
        if (match.MatchDateTime.HasValue)
        {
            return match.MatchDateTime.Value;
        }

        if (match.MatchLocalDate.HasValue)
        {
            var localTime = match.MatchLocalTime ?? DateTimeProvider.ParseLocalTimeOrNull(match.Time) ?? new TimeOnly(0, 0);
            return DateTimeProvider.ConvertLocalToUtc(match.MatchLocalDate.Value.ToDateTime(localTime, DateTimeKind.Unspecified));
        }

        return DateTimeProvider.ParseProperDateAndTime(match.Date, match.Time).utcDateTime;
    }

    private static string BuildCandidateKey(
        string date,
        string kickoffTime,
        string league,
        string homeTeam,
        string awayTeam,
        string predictionCategory,
        string predictedOutcome)
    {
        return string.Join(
            "|",
            NormalizeKeyPart(date),
            NormalizeKeyPart(kickoffTime),
            NormalizeKeyPart(league),
            NormalizeKeyPart(homeTeam),
            NormalizeKeyPart(awayTeam),
            NormalizeKeyPart(predictionCategory),
            NormalizeKeyPart(predictedOutcome));
    }

    private static string NormalizeKeyPart(string? value)
    {
        return value?.Trim().ToLowerInvariant() ?? string.Empty;
    }

    private static string BuildMatchCandidateLookupKey(string? league, string? homeTeam, string? awayTeam)
    {
        return string.Join(
            "|",
            NormalizeKeyPart(league),
            NormalizeKeyPart(homeTeam),
            NormalizeKeyPart(awayTeam));
    }

    private static string BuildTeamPairLookupKey(string? homeTeam, string? awayTeam)
    {
        return string.Join(
            "|",
            NormalizeKeyPart(homeTeam),
            NormalizeKeyPart(awayTeam));
    }

    private static Dictionary<string, int> CreateExclusionCountMap()
    {
        return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["no_source_price"] = 0,
            ["below_threshold"] = 0,
            ["insufficient_edge"] = 0,
            ["processing_error"] = 0
        };
    }

    private static void IncrementExclusion(IDictionary<string, int> counts, string key)
    {
        counts[key] = counts.TryGetValue(key, out var current) ? current + 1 : 1;
    }

    private static List<ValueBetExclusionStat> BuildExclusionBreakdown(IReadOnlyDictionary<string, int> counts)
    {
        return
        [
            CreateExclusionStat(counts, "no_source_price", "No source price", "The match was skipped because no usable market probability was available for that market."),
            CreateExclusionStat(counts, "below_threshold", "Below threshold", "The calibrated model probability never cleared the market's publish threshold."),
            CreateExclusionStat(counts, "insufficient_edge", "Below edge floor", "The model leaned the right way, but not enough above the source market to count as value."),
            CreateExclusionStat(counts, "processing_error", "Skipped by data issue", "The match was skipped because its source data could not be processed safely.")
        ];
    }

    private static ValueBetExclusionStat CreateExclusionStat(
        IReadOnlyDictionary<string, int> counts,
        string key,
        string label,
        string description)
    {
        counts.TryGetValue(key, out var count);
        return new ValueBetExclusionStat
        {
            Key = key,
            Label = label,
            Description = description,
            Count = count
        };
    }

    private static string BuildEdgeSource(double modelProbability, double marketProbability)
    {
        return $"Model {(modelProbability * 100):F1}% vs market {(marketProbability * 100):F1}%";
    }

    private static string BuildFallbackJustification(ValueBetCandidate candidate)
    {
        var modelPct = candidate.MathematicalProbability * 100;
        var marketPct = candidate.MarketProbability * 100;
        var impliedPct = candidate.ImpliedProbability * 100;
        var edgePct = candidate.Edge * 100;
        var evPct = candidate.ExpectedValuePercent * 100;
        var thresholdPct = candidate.ThresholdUsed * 100;
        var thresholdDescriptor = candidate.ThresholdSource.Equals("Tuned", StringComparison.OrdinalIgnoreCase)
            ? "tuned"
            : "configured";

        return $"{candidate.PredictedOutcome} is priced at {candidate.DecimalOdds:0.00} ({impliedPct:F1}% implied) against a {modelPct:F1}% calibrated view for {evPct:+0.0;-0.0;0.0}% EV. " +
               $"That is model {modelPct:F1}% vs market {marketPct:F1}% (+{edgePct:F1} pts), and it clears the {thresholdDescriptor} {thresholdPct:F1}% threshold with the {candidate.CalibratorUsed} calibrator.";
    }

    private static void AddWarning(ValueBetReportDto report, string message)
    {
        if (report.Warnings.Contains(message, StringComparer.Ordinal))
        {
            return;
        }

        report.Warnings.Add(message);
    }

    private static Dictionary<string, string> ParseAiJustifications(string aiResponseJson) =>
        ValueBetJustificationParser.Parse(aiResponseJson);

    private async Task<ValueBetPerformanceSummary> BuildPerformanceSummaryAsync(CancellationToken ct)
    {
        var summary = new ValueBetPerformanceSummary();
        var cutoff = DateTime.UtcNow.AddDays(-60);

        var settled = await _dbContext.Predictions
            .AsNoTracking()
            .Where(prediction => prediction.WasPublished)
            .Where(prediction => prediction.IsCurrentRevision)
            .Where(prediction => prediction.MatchDateTime.HasValue && prediction.MatchDateTime.Value >= cutoff)
            .Where(prediction => !prediction.IsLive)
            .Where(prediction => prediction.ActualScore != null || prediction.ActualOutcome != null)
            .ToListAsync(ct);

        if (settled.Count == 0)
        {
            return summary;
        }

        var predictionIds = settled.Select(prediction => prediction.Id).ToList();
        var snapshots = await _dbContext.PredictionOddsSnapshots
            .AsNoTracking()
            .Where(snapshot => predictionIds.Contains(snapshot.PredictionId))
            .Where(snapshot => snapshot.SnapshotKind == PredictionOddsSnapshotKind.Publish || snapshot.SnapshotKind == PredictionOddsSnapshotKind.Close)
            .ToListAsync(ct);

        // Only picks with a captured publish-time price can be settled at real odds;
        // anything else would require inventing a price and corrupt ROI.
        var settledWithOdds = settled
            .Select(prediction => (Prediction: prediction, Odds: ResolvePublishOdds(prediction.Id, snapshots)))
            .Where(item => item.Odds.HasValue)
            .ToList();

        var returns = settledWithOdds
            .Select(item => IsPredictionWin(item.Prediction) ? item.Odds!.Value - 1.0 : -1.0)
            .ToList();

        summary.SettledBetCount = returns.Count;
        summary.WinningBetCount = settledWithOdds.Count(item => IsPredictionWin(item.Prediction));
        summary.WinRate = summary.SettledBetCount > 0 ? summary.WinningBetCount / (double)summary.SettledBetCount : 0.0;
        summary.TotalStakedUnits = summary.SettledBetCount;
        summary.NetProfitUnits = returns.Sum();
        summary.RoiPercent = summary.TotalStakedUnits > 0 ? summary.NetProfitUnits / summary.TotalStakedUnits : 0.0;
        summary.YieldPercent = summary.RoiPercent;
        summary.MaxDrawdownUnits = CalculateMaxDrawdown(returns);

        var clvSeries = snapshots
            .GroupBy(snapshot => snapshot.PredictionId)
            .Select(group =>
            {
                var publish = group.FirstOrDefault(item => item.SnapshotKind == PredictionOddsSnapshotKind.Publish);
                var close = group.FirstOrDefault(item => item.SnapshotKind == PredictionOddsSnapshotKind.Close);
                return BetPricingMath.CalculateClosingLineValuePercent(publish?.DecimalOdds, close?.DecimalOdds);
            })
            .Where(value => value.HasValue)
            .Select(value => value!.Value)
            .ToList();

        summary.ClosingLineSamples = clvSeries.Count;
        summary.AverageClosingLineValuePercent = clvSeries.Count > 0 ? clvSeries.Average() : 0.0;
        return summary;
    }

    private async Task PopulateSettledOutcomeSignalsAsync(IReadOnlyCollection<ValueBetCandidate> candidates, CancellationToken ct)
    {
        var predictionIds = candidates
            .Where(candidate => candidate.PredictionId.HasValue)
            .Select(candidate => candidate.PredictionId!.Value)
            .Distinct()
            .ToList();
        if (predictionIds.Count == 0)
        {
            return;
        }

        var predictions = await _dbContext.Predictions
            .AsNoTracking()
            .Where(prediction => predictionIds.Contains(prediction.Id))
            .ToDictionaryAsync(prediction => prediction.Id, ct);
        var snapshots = await _dbContext.PredictionOddsSnapshots
            .AsNoTracking()
            .Where(snapshot => predictionIds.Contains(snapshot.PredictionId))
            .Where(snapshot => snapshot.SnapshotKind == PredictionOddsSnapshotKind.Publish || snapshot.SnapshotKind == PredictionOddsSnapshotKind.Close)
            .ToListAsync(ct);

        foreach (var candidate in candidates)
        {
            if (!candidate.PredictionId.HasValue || !predictions.TryGetValue(candidate.PredictionId.Value, out var prediction))
            {
                continue;
            }

            if (!prediction.IsLive && (prediction.ActualScore != null || prediction.ActualOutcome != null))
            {
                var won = IsPredictionWin(prediction);
                candidate.IsSettledWin = won;
                candidate.RealizedReturnPercent = won ? candidate.DecimalOdds - 1.0 : -1.0;
            }

            var publish = snapshots.FirstOrDefault(item =>
                item.PredictionId == prediction.Id &&
                item.SnapshotKind == PredictionOddsSnapshotKind.Publish);
            var close = snapshots.FirstOrDefault(item =>
                item.PredictionId == prediction.Id &&
                item.SnapshotKind == PredictionOddsSnapshotKind.Close);
            candidate.ClosingLineValuePercent = BetPricingMath.CalculateClosingLineValuePercent(publish?.DecimalOdds, close?.DecimalOdds);
        }
    }

    private static double? ResolvePublishOdds(int predictionId, IReadOnlyCollection<PredictionOddsSnapshot> snapshots)
    {
        var publish = snapshots.FirstOrDefault(item =>
            item.PredictionId == predictionId &&
            item.SnapshotKind == PredictionOddsSnapshotKind.Publish);
        return publish is { DecimalOdds: > 1.0 } ? publish.DecimalOdds : null;
    }

    private static bool IsPredictionWin(Prediction prediction)
    {
        var actual = ResolveActualOutcome(prediction);
        return !string.IsNullOrWhiteSpace(actual) &&
               string.Equals(prediction.PredictedOutcome?.Trim(), actual.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveActualOutcome(Prediction prediction)
    {
        if (!string.IsNullOrWhiteSpace(prediction.ActualOutcome) &&
            !string.Equals(prediction.ActualOutcome, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            return prediction.ActualOutcome;
        }

        if (string.Equals(prediction.PredictionCategory, "Over0.5HT", StringComparison.OrdinalIgnoreCase))
        {
            if (TryParseScore(prediction.HalfTimeScore, out var htHome, out var htAway))
            {
                return htHome + htAway >= 1 ? "Over 0.5 HT" : "Under 0.5 HT";
            }

            if (TryParseScore(prediction.ActualScore, out var ftHome, out var ftAway) && ftHome == 0 && ftAway == 0)
            {
                return "Under 0.5 HT";
            }

            return null;
        }

        if (!TryParseScore(prediction.ActualScore, out var homeGoals, out var awayGoals))
        {
            return null;
        }

        return prediction.PredictionCategory switch
        {
            "BothTeamsScore" => homeGoals > 0 && awayGoals > 0 ? "BTTS" : "No BTTS",
            "Over2.5Goals" => homeGoals + awayGoals > 2 ? "Over 2.5" : "Under 2.5",
            "Under2.5Goals" => homeGoals + awayGoals > 2 ? "Over 2.5" : "Under 2.5",
            "Over1.5Goals" => homeGoals + awayGoals >= 2 ? "Over 1.5" : "Under 1.5",
            "DoubleChance" => PredictionScoreClassHelper.IsPredictionCorrect(prediction) ? (prediction.PredictedOutcome ?? "Double Chance") : "Loss",
            "StraightWin" => homeGoals > awayGoals ? "Home Win" : awayGoals > homeGoals ? "Away Win" : "Draw",
            "Draw" => homeGoals == awayGoals ? "Draw" : "Not Draw",
            _ => null
        };
    }

    private static bool TryParseScore(string? score, out int homeGoals, out int awayGoals)
    {
        homeGoals = 0;
        awayGoals = 0;
        if (string.IsNullOrWhiteSpace(score))
        {
            return false;
        }

        var normalized = score.Replace("–", "-").Replace("—", "-").Trim();
        var parts = normalized.Contains(':')
            ? normalized.Split(':', StringSplitOptions.TrimEntries)
            : normalized.Split('-', StringSplitOptions.TrimEntries);
        return parts.Length == 2 &&
               int.TryParse(parts[0], out homeGoals) &&
               int.TryParse(parts[1], out awayGoals);
    }

    private static double CalculateMaxDrawdown(IEnumerable<double> returns)
    {
        var equity = 0.0;
        var peak = 0.0;
        var maxDrawdown = 0.0;
        foreach (var value in returns)
        {
            equity += value;
            peak = Math.Max(peak, equity);
            maxDrawdown = Math.Max(maxDrawdown, peak - equity);
        }

        return maxDrawdown;
    }

    private sealed class ValueBetCandidate
    {
        public string CandidateKey { get; init; } = string.Empty;
        public int? PredictionId { get; init; }
        public DateTime? MatchDateTimeUtc { get; init; }
        public string League { get; init; } = string.Empty;
        public string HomeTeam { get; init; } = string.Empty;
        public string AwayTeam { get; init; } = string.Empty;
        public string KickoffTime { get; init; } = string.Empty;
        public string PredictionCategory { get; init; } = string.Empty;
        public string PredictedOutcome { get; init; } = string.Empty;
        public double MathematicalProbability { get; init; }
        public double MarketProbability { get; init; }
        public double DecimalOdds { get; init; }
        public double ImpliedProbability { get; init; }
        public double ExpectedValuePercent { get; init; }
        public double Edge { get; init; }
        public double ThresholdUsed { get; init; }
        public string ThresholdSource { get; init; } = "Configured";
        public string CalibratorUsed { get; init; } = "Bucket";
        public string PricingSource { get; init; } = "Stored sync snapshot";
        public string OddsFreshness { get; init; } = "Using the latest stored sync pricing for this fixture.";
        public string OddsDerivationSource { get; init; } = MarketQuoteResolver.StoredDerivedOddsDerivationLabel;
        public string EdgeSource { get; init; } = string.Empty;
        public string FeatureContributionsJson { get; init; } = "{}";
        public string AiJustification { get; set; } = string.Empty;
        public bool? IsSettledWin { get; set; }
        public double? RealizedReturnPercent { get; set; }
        public double? ClosingLineValuePercent { get; set; }

        public double StandaloneKellyStakeFraction { get; set; }
        public double PortfolioKellyStakeFraction { get; set; }
        public int ConcurrentWindowBetCount { get; set; } = 1;
        public double WindowTotalExposureFraction { get; set; }
        public bool IsPortfolioCapped { get; set; }
        public bool ExcludedDueToFixtureExclusivity { get; set; }

        public ValueBetDto ToDto()
        {
            var effectiveKellyStake = ExcludedDueToFixtureExclusivity
                ? 0d
                : PortfolioKellyStakeFraction;

            return new ValueBetDto
            {
                PredictionId = PredictionId,
                MatchDateTimeUtc = MatchDateTimeUtc,
                League = League,
                HomeTeam = HomeTeam,
                AwayTeam = AwayTeam,
                KickoffTime = KickoffTime,
                PredictionCategory = PredictionCategory,
                PredictedOutcome = PredictedOutcome,
                MathematicalProbability = MathematicalProbability,
                MarketProbability = MarketProbability,
                DecimalOdds = DecimalOdds,
                ImpliedProbability = ImpliedProbability,
                ExpectedValuePercent = ExpectedValuePercent,
                Edge = Edge,
                KellyFraction = BetPricingMath.DefaultKellyFraction,
                KellyStakeFraction = effectiveKellyStake,
                StandaloneKellyStakeFraction = StandaloneKellyStakeFraction,
                PortfolioKellyStakeFraction = PortfolioKellyStakeFraction,
                ConcurrentWindowBetCount = ConcurrentWindowBetCount,
                WindowTotalExposureFraction = WindowTotalExposureFraction,
                IsPortfolioCapped = IsPortfolioCapped,
                ExcludedDueToFixtureExclusivity = ExcludedDueToFixtureExclusivity,
                ThresholdUsed = ThresholdUsed,
                ThresholdSource = ThresholdSource,
                CalibratorUsed = CalibratorUsed,
                PricingSource = PricingSource,
                OddsFreshness = OddsFreshness,
                OddsDerivationSource = OddsDerivationSource,
                EdgeSource = EdgeSource,
                AiJustification = AiJustification,
                IsSettledWin = IsSettledWin,
                RealizedReturnPercent = RealizedReturnPercent,
                ClosingLineValuePercent = ClosingLineValuePercent
            };
        }
    }

    private static string BuildCurrentPredictionLookupKey(
        string fixtureKey,
        string predictionCategory,
        string predictedOutcome)
    {
        return string.Join(
            "|",
            fixtureKey,
            predictionCategory.Trim(),
            predictedOutcome.Trim());
    }
}
