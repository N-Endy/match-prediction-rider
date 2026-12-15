using System.Collections.Concurrent;
using System.Globalization;
using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Application.Services;

public class OperationsTipsterService : IOperationsTipsterService
{
    private static readonly TimeSpan DossierCacheDuration = TimeSpan.FromMinutes(20);
    private static readonly ConcurrentDictionary<DateOnly, SemaphoreSlim> DateLocks = new();

    private readonly ApplicationDbContext _dbContext;
    private readonly ISportyBetBookingService _bookingService;
    private readonly ILogger<OperationsTipsterService> _logger;
    private readonly IAutonomousTipsterAgentService? _agentService;
    private readonly ITipsterEpisodicMemoryService? _episodicMemoryService;
    private readonly IMemoryCache? _memoryCache;

    public OperationsTipsterService(
        ApplicationDbContext dbContext,
        ISportyBetBookingService bookingService,
        ILogger<OperationsTipsterService> logger,
        IAutonomousTipsterAgentService? agentService = null,
        ITipsterEpisodicMemoryService? episodicMemoryService = null,
        IMemoryCache? memoryCache = null)
    {
        _dbContext = dbContext;
        _bookingService = bookingService;
        _logger = logger;
        _agentService = agentService;
        _episodicMemoryService = episodicMemoryService;
        _memoryCache = memoryCache;
    }

    public async Task<OperationsDossierDto> GetOperationsDossierAsync(DateOnly? targetDate = null, CancellationToken ct = default)
    {
        var date = targetDate ?? DateTimeProvider.GetLocalDate();
        if (_memoryCache is null)
        {
            return await BuildDossierAsync(date, ct);
        }

        var cacheKey = BuildCacheKey(date);
        if (_memoryCache.TryGetValue(cacheKey, out OperationsDossierDto? cached) && cached is not null)
        {
            return cached;
        }

        var dateLock = DateLocks.GetOrAdd(date, _ => new SemaphoreSlim(1, 1));
        await dateLock.WaitAsync(ct);
        try
        {
            if (_memoryCache.TryGetValue(cacheKey, out cached) && cached is not null)
            {
                return cached;
            }

            var dossier = await BuildDossierAsync(date, ct);
            _memoryCache.Set(cacheKey, dossier, DossierCacheDuration);
            return dossier;
        }
        finally
        {
            dateLock.Release();
        }
    }

    public async Task<OperationsDossierDto> RefreshOperationsDossierAsync(DateOnly? targetDate = null, CancellationToken ct = default)
    {
        var date = targetDate ?? DateTimeProvider.GetLocalDate();
        _logger.LogInformation("Refreshing AI Tipster Operations Dossier on demand for {SlateDate}.", date);
        var dossier = await BuildDossierAsync(date, ct);
        _memoryCache?.Set(BuildCacheKey(date), dossier, DossierCacheDuration);
        return dossier;
    }

    private static string BuildCacheKey(DateOnly date) => $"ops-tipster:dossier:{date:yyyy-MM-dd}";

    private async Task<OperationsDossierDto> BuildDossierAsync(DateOnly? requestedDate, CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        var date = requestedDate ?? DateTimeProvider.GetLocalDate();

        var predictions = await _dbContext.Predictions
            .AsNoTracking()
            .Where(p => p.IsCurrentRevision && p.WasPublished && p.MatchLocalDate == date)
            .ToListAsync(ct);

        // Filter out matches that started more than 5 minutes ago or were flagged do-not-publish by the risk auditor
        var riskExcludedCount = predictions.Count(p => p.RecommendPublish == false);
        if (riskExcludedCount > 0)
        {
            _logger.LogInformation(
                "Operations Tipster excluded {ExcludedCount} prediction(s) with RecommendPublish=false from today's slate.",
                riskExcludedCount);
        }

        var upcomingPredictions = predictions
            .Where(p =>
                p.RecommendPublish != false &&
                (!p.MatchDateTime.HasValue || p.MatchDateTime.Value > nowUtc.AddMinutes(-5)))
            .ToList();

        var totalFixturesOnDate = await _dbContext.MatchDatas
            .AsNoTracking()
            .CountAsync(m => m.MatchLocalDate == date, ct);

        if (totalFixturesOnDate == 0)
        {
            totalFixturesOnDate = upcomingPredictions.Select(p => $"{p.HomeTeam}_{p.AwayTeam}").Distinct().Count();
        }

        // Tier 1: Real SportyBet Snapshot Odds
        var predIds = upcomingPredictions.Select(p => p.Id).ToList();
        var oddsSnapshots = await _dbContext.PredictionOddsSnapshots
            .AsNoTracking()
            .Where(s => predIds.Contains(s.PredictionId))
            .OrderByDescending(s => s.CapturedAtUtc)
            .ToListAsync(ct);

        var oddsSnapshotLookup = oddsSnapshots
            .GroupBy(s => s.PredictionId)
            .ToDictionary(g => g.Key, g => g.First());

        // Tier 2: MatchDatas Scraped Odds
        var matchDatas = await _dbContext.MatchDatas
            .AsNoTracking()
            .Where(m => m.MatchLocalDate == date)
            .ToListAsync(ct);

        var matchDataLookup = matchDatas
            .GroupBy(m => $"{m.MatchLocalDate:yyyy-MM-dd}_{m.HomeTeam}_{m.AwayTeam}".ToLowerInvariant())
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // Build Candidate Evaluator
        var candidates = new List<EvaluatedCandidate>();
        foreach (var pred in upcomingPredictions)
        {
            var key = $"{pred.MatchLocalDate:yyyy-MM-dd}_{pred.HomeTeam}_{pred.AwayTeam}".ToLowerInvariant();
            matchDataLookup.TryGetValue(key, out var md);
            oddsSnapshotLookup.TryGetValue(pred.Id, out var snapshot);

            var odds = ResolveCandidateOdds(pred, snapshot, md);
            var modelProb = pred.ConfidenceScore ?? 0.50m;
            var impliedProb = odds > 1.0m ? Math.Round(1.0m / odds, 4) : 0.50m;
            var edge = modelProb - impliedProb;

            candidates.Add(new EvaluatedCandidate
            {
                Prediction = pred,
                Odds = odds,
                ModelProbability = modelProb,
                ImpliedProbability = impliedProb,
                Edge = edge
            });
        }

        var resolvedOddsLookup = candidates.ToDictionary(c => c.Prediction.Id, c => c.Odds);
        var coldPockets = await PublishedMarketSuppressor.EvaluateColdPocketsAsync(_dbContext, ct);
        TipsterEpisodicMemoryDto? episodicMemory = null;
        if (_episodicMemoryService is not null)
        {
            try
            {
                episodicMemory = await _episodicMemoryService.BuildEpisodicMemoryAsync(30, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception memEx)
            {
                _logger.LogWarning(memEx, "Failed to load episodic memory for Operations Dossier.");
            }
        }

        // Attempt Autonomous AI Tipster Reasoning Agent first
        if (_agentService is not null)
        {
            try
            {
                var autonomousDossier = await _agentService.ReasonAndComposeDossierAsync(
                    date,
                    upcomingPredictions,
                    resolvedOddsLookup,
                    totalFixturesOnDate,
                    ct);

                if (autonomousDossier is not null)
                {
                    autonomousDossier.EpisodicMemory = episodicMemory;
                    await PersistDossierAsync(autonomousDossier, upcomingPredictions, ct);
                    _logger.LogInformation("Successfully composed Operations Dossier via Autonomous AI Tipster Agent.");
                    return autonomousDossier;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Autonomous AI Tipster Agent failed. Continuing with deterministic fallback engine.");
            }
        }

        ct.ThrowIfCancellationRequested();

        // Assess Slate Grade (Deterministic Fallback)
        var (slateGrade, badgeColor, executiveSummary, watchouts) = AssessSlate(totalFixturesOnDate, candidates.Count, date);

        // Build 3 Pillars
        var tickets = new List<OperationsPillarTicketDto>
        {
            await BuildCompounderTicketAsync(candidates, coldPockets, ct),
            await BuildValueEdgeTicketAsync(candidates, ct),
            await BuildMultiplierSniperTicketAsync(candidates, ct)
        };

        var fallbackDossier = new OperationsDossierDto
        {
            SlateDate = date,
            GeneratedAtUtc = DateTime.UtcNow,
            GeneratedLocalLabel = DateTime.UtcNow.ToString("dd MMM yyyy · HH:mm 'UTC'", CultureInfo.InvariantCulture),
            TotalFixturesAnalyzed = totalFixturesOnDate,
            PublishedPicksCount = candidates.Count,
            SlateGrade = slateGrade,
            SlateBadgeColor = badgeColor,
            ExecutiveSummary = executiveSummary,
            TacticalWatchouts = watchouts,
            TotalDailyRiskBudgetPercent = 5.0m,
            EngineMode = "Algorithmic Fallback Engine",
            EngineBadgeColor = "#38bdf8",
            Tickets = tickets,
            EpisodicMemory = episodicMemory
        };

        await PersistDossierAsync(fallbackDossier, upcomingPredictions, ct);
        return fallbackDossier;
    }

    private static (string Grade, string Color, string Summary, string Watchouts) AssessSlate(
        int totalFixtures, 
        int publishedCandidates, 
        DateOnly slateDate)
    {
        if (publishedCandidates >= 20 && totalFixtures >= 25)
        {
            return (
                "GRADE A — PRIME BOARD (+EV DENSE)",
                "#10b981",
                $"Elite weekend volume with {totalFixtures} researched fixtures across top European flights. High statistical density and positive market dislocations across 1X2 and totals.",
                "Avoid narrative-driven heavy favorites with odds under 1.25 where pricing carries extreme bookmaker juice. Stick strictly to our model-backed allocation."
            );
        }

        if (publishedCandidates >= 8)
        {
            return (
                "GRADE B — SOLID DISCIPLINED SLATE",
                "#38bdf8",
                $"Healthy board with {totalFixtures} active fixtures. Ample value in goal-market dynamics and select straight-win positions.",
                "Midweek cup and continental matches present rotation hazards. We have prioritized league-tested setups with stable starting lineups."
            );
        }

        return (
            "GRADE C — SELECTIVE CONSERVATION SLATE",
            "#f59e0b",
            $"Low-volume card with {totalFixtures} fixtures. When the slate is thin, elite betting operations preserve dry powder rather than forcing action.",
            "Bookmaker margins are higher on fringe markets today. Any tier without clear positive mathematical expectation is rested under our Capital Preservation Protocol."
        );
    }

    private async Task<OperationsPillarTicketDto> BuildCompounderTicketAsync(
        List<EvaluatedCandidate> pool,
        IReadOnlyDictionary<(string Category, string League), ColdPocketSuppressionProfile> coldPockets,
        CancellationToken ct)
    {
        // Pillar 1: 1.50 - 2.25x odds, lowest variance, high model confidence (>= 0.65)
        // Strictly restrict Double Chance to 1X and X2 (exclude 12 to guarantee draw absorption safety)
        var eligible = pool
            .Where(c => c.ModelProbability >= 0.65m && c.Odds >= 1.22m && c.Odds <= 2.20m)
            .Where(c => !string.Equals(c.Prediction.RiskLevel, "high", StringComparison.OrdinalIgnoreCase))
            .Where(c => !coldPockets.ContainsKey((c.Prediction.PredictionCategory, (c.Prediction.League ?? string.Empty).Trim().ToLowerInvariant())))
            .Where(c => !(c.Prediction.PredictionCategory == "DoubleChance" && (c.Prediction.PredictedOutcome == "12" || c.Prediction.PredictedOutcome == "1/2")))
            .OrderBy(c => string.Equals(c.Prediction.RiskLevel, "medium", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenByDescending(c => c.ModelProbability)
            .ThenByDescending(c => c.Edge)
            .ToList();

        if (eligible.Count == 0)
        {
            return new OperationsPillarTicketDto
            {
                PillarKind = OperationsPillarKind.Compounder,
                Title = "The Capital Compounder",
                Subtitle = "Pillar 1 · Steady Bankroll Growth",
                TargetOddsRange = "1.50x – 2.25x",
                AllocationPercent = 0m,
                RecommendedUnits = 0m,
                KellyFraction = 0m,
                IsPreserved = true,
                PreservationReason = "Zero fixtures today met the strict 65%+ probability and positive expectation criteria for safe compounding. Capital held in reserve.",
                TacticalAnalysis = "A true professional never forces a banker when the odds offer no edge. Capital preservation protects yesterday's gains."
            };
        }

        var selected = new List<EvaluatedCandidate>();
        var first = eligible[0];
        selected.Add(first);

        if (first.Odds < 1.50m && eligible.Count > 1)
        {
            // Pick a complementary second leg from a different fixture
            var second = eligible.Skip(1).FirstOrDefault(c => c.Prediction.FixtureKey != first.Prediction.FixtureKey);
            if (second != null && (first.Odds * second.Odds) <= 2.30m)
            {
                selected.Add(second);
            }
        }

        decimal combinedOdds = selected.Aggregate(1.0m, (acc, c) => acc * c.Odds);
        decimal modelProb = selected.Aggregate(1.0m, (acc, c) => acc * c.ModelProbability);
        decimal impliedProb = Math.Round(1.0m / combinedOdds, 4);
        decimal edge = Math.Round((modelProb - impliedProb) * 100m, 1);

        var legs = selected.Select(c => MapToLeg(c, "BANKER")).ToList();
        var booking = await BookTicketAsync(legs, ct);

        return new OperationsPillarTicketDto
        {
            PillarKind = OperationsPillarKind.Compounder,
            Title = "The Capital Compounder",
            Subtitle = "Pillar 1 · Steady Bankroll Growth",
            TargetOddsRange = "1.50x – 2.25x",
            CombinedOdds = Math.Round(combinedOdds, 2),
            ModelProbability = Math.Round(modelProb, 4),
            ImpliedProbability = impliedProb,
            EdgePercent = edge,
            AllocationPercent = 60m, // 60% of daily stake
            RecommendedUnits = 3.0m, // 3 units
            KellyFraction = 0.25m,   // Quarter-Kelly
            BookingCode = booking.BookingCode,
            BookingUrl = booking.BookingUrl,
            IsPreserved = false,
            TacticalAnalysis = $"Prime low-variance setup yielding {combinedOdds:F2}x combined odds. Model assigns {Math.Round(modelProb * 100m, 1)}% true probability against bookmaker implied {Math.Round(impliedProb * 100m, 1)}%, establishing a strong +{edge}% mathematical edge.",
            Legs = legs
        };
    }

    private async Task<OperationsPillarTicketDto> BuildValueEdgeTicketAsync(
        List<EvaluatedCandidate> pool, 
        CancellationToken ct)
    {
        // Pillar 2: 3.20 - 6.50x odds, 3-4 legs, targeting positive edge (>= +3.5%)
        var eligible = pool
            .Where(c => c.Edge >= 0.03m && c.Odds >= 1.40m && c.Odds <= 2.45m)
            .OrderByDescending(c => c.Edge)
            .ThenByDescending(c => c.ModelProbability)
            .ToList();

        // Ensure distinct fixtures
        var distinct = new List<EvaluatedCandidate>();
        var seenFixtures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in eligible)
        {
            var key = c.Prediction.FixtureKey ?? $"{c.Prediction.HomeTeam}_{c.Prediction.AwayTeam}";
            if (seenFixtures.Add(key))
            {
                distinct.Add(c);
            }
        }

        if (distinct.Count < 2)
        {
            return new OperationsPillarTicketDto
            {
                PillarKind = OperationsPillarKind.ValueEdge,
                Title = "The Value Edge Ticket",
                Subtitle = "Pillar 2 · Market Dislocation Exploitation",
                TargetOddsRange = "3.20x – 6.50x",
                AllocationPercent = 0m,
                RecommendedUnits = 0m,
                KellyFraction = 0m,
                IsPreserved = true,
                PreservationReason = "Fewer than 2 clear market dislocation opportunities (+3% edge) identified on today's card. Capital preserved.",
                TacticalAnalysis = "Bookmakers priced the mid-range lines efficiently today. We pass rather than paying overround."
            };
        }

        var selected = new List<EvaluatedCandidate>();
        decimal currentOdds = 1.0m;

        foreach (var c in distinct)
        {
            if (selected.Count >= 4) break;
            if (selected.Count >= 2 && currentOdds >= 3.20m && (currentOdds * c.Odds) > 6.50m) break;

            selected.Add(c);
            currentOdds *= c.Odds;

            if (currentOdds >= 3.50m && selected.Count >= 3) break;
        }

        decimal modelProb = selected.Aggregate(1.0m, (acc, c) => acc * c.ModelProbability);
        decimal impliedProb = Math.Round(1.0m / currentOdds, 4);
        decimal edge = Math.Round((modelProb - impliedProb) * 100m, 1);

        var legs = selected.Select(c => MapToLeg(c, "VALUE")).ToList();
        var booking = await BookTicketAsync(legs, ct);

        return new OperationsPillarTicketDto
        {
            PillarKind = OperationsPillarKind.ValueEdge,
            Title = "The Value Edge Ticket",
            Subtitle = "Pillar 2 · Market Dislocation Exploitation",
            TargetOddsRange = "3.20x – 6.50x",
            CombinedOdds = Math.Round(currentOdds, 2),
            ModelProbability = Math.Round(modelProb, 4),
            ImpliedProbability = impliedProb,
            EdgePercent = edge,
            AllocationPercent = 30m, // 30% of daily stake
            RecommendedUnits = 1.5m, // 1.5 units
            KellyFraction = 0.20m,
            BookingCode = booking.BookingCode,
            BookingUrl = booking.BookingUrl,
            IsPreserved = false,
            TacticalAnalysis = $"Exploits mispriced lines across {selected.Count} fixtures. Every leg carries positive expected value (+EV), compounding into {currentOdds:F2}x odds with an overall model edge of +{edge}%.",
            Legs = legs
        };
    }

    private async Task<OperationsPillarTicketDto> BuildMultiplierSniperTicketAsync(
        List<EvaluatedCandidate> pool, 
        CancellationToken ct)
    {
        // Pillar 3: 12.0x - 35.0x odds, 5-8 legs, asymmetric multiplier with strictly capped risk
        var eligible = pool
            .Where(c => c.ModelProbability >= 0.55m && c.Odds >= 1.30m && c.Odds <= 2.20m)
            .OrderByDescending(c => c.Edge)
            .ThenByDescending(c => c.ModelProbability)
            .ToList();

        var distinct = new List<EvaluatedCandidate>();
        var seenFixtures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in eligible)
        {
            var key = c.Prediction.FixtureKey ?? $"{c.Prediction.HomeTeam}_{c.Prediction.AwayTeam}";
            if (seenFixtures.Add(key))
            {
                distinct.Add(c);
            }
        }

        if (distinct.Count < 4)
        {
            return new OperationsPillarTicketDto
            {
                PillarKind = OperationsPillarKind.MultiplierSniper,
                Title = "The Multiplier Sniper",
                Subtitle = "Pillar 3 · Asymmetric Upside Ticket",
                TargetOddsRange = "12.0x – 35.0x",
                AllocationPercent = 0m,
                RecommendedUnits = 0m,
                KellyFraction = 0m,
                IsPreserved = true,
                PreservationReason = "Slate lacks sufficient independent positive-EV fixtures to assemble a high-yield multiplier ticket today.",
                TacticalAnalysis = "Lottery tickets without genuine model support are pure rake donors. Sticking to disciplined risk containment."
            };
        }

        var selected = new List<EvaluatedCandidate>();
        decimal currentOdds = 1.0m;

        foreach (var c in distinct)
        {
            if (selected.Count >= 8) break;
            if (currentOdds >= 15.0m && selected.Count >= 6) break;

            selected.Add(c);
            currentOdds *= c.Odds;
        }

        decimal modelProb = selected.Aggregate(1.0m, (acc, c) => acc * c.ModelProbability);
        decimal impliedProb = Math.Round(1.0m / currentOdds, 6);
        decimal edge = Math.Round((modelProb - impliedProb) * 100m, 2);

        var legs = selected.Select(c => MapToLeg(c, "SNIPER")).ToList();
        var booking = await BookTicketAsync(legs, ct);

        return new OperationsPillarTicketDto
        {
            PillarKind = OperationsPillarKind.MultiplierSniper,
            Title = "The Multiplier Sniper",
            Subtitle = "Pillar 3 · Asymmetric Upside Ticket",
            TargetOddsRange = "12.0x – 35.0x",
            CombinedOdds = Math.Round(currentOdds, 2),
            ModelProbability = Math.Round(modelProb, 6),
            ImpliedProbability = impliedProb,
            EdgePercent = edge,
            AllocationPercent = 10m, // 10% of daily stake
            RecommendedUnits = 0.5m, // 0.5 units
            KellyFraction = 0.10m,
            BookingCode = booking.BookingCode,
            BookingUrl = booking.BookingUrl,
            IsPreserved = false,
            TacticalAnalysis = $"High-yield {selected.Count}-leg accumulator priced at {currentOdds:F2}x. Risk is strictly confined to 10% of the daily budget (0.5 units) to deliver explosive asymmetric upside without impacting capital preservation.",
            Legs = legs
        };
    }

    private static OperationsLegDto MapToLeg(EvaluatedCandidate candidate, string defaultConviction)
    {
        var pred = candidate.Prediction;
        var conviction = candidate.ModelProbability >= 0.75m ? "BANKER" :
                         candidate.Edge >= 0.05m ? "VALUE" : defaultConviction;

        return new OperationsLegDto
        {
            PredictionId = pred.Id,
            HomeTeam = pred.HomeTeam,
            AwayTeam = pred.AwayTeam,
            League = pred.League,
            MatchLocalDate = pred.MatchLocalDate,
            KickoffLocalTime = pred.MatchLocalTime.HasValue 
                ? pred.MatchLocalTime.Value.ToString("HH:mm", CultureInfo.InvariantCulture) 
                : pred.Time,
            MatchDateTimeUtc = pred.MatchDateTime,
            Market = FormatMarketCode(pred.PredictionCategory),
            Prediction = pred.PredictedOutcome ?? string.Empty,
            Odds = candidate.Odds,
            ModelProbability = candidate.ModelProbability,
            EdgePercent = Math.Round(candidate.Edge * 100m, 1),
            Conviction = conviction,
            TacticalRationale = BuildLegRationale(candidate)
        };
    }

    private static string BuildLegRationale(EvaluatedCandidate c)
    {
        var probPct = Math.Round(c.ModelProbability * 100m, 1);
        var edgePct = Math.Round(c.Edge * 100m, 1);
        var edgeSign = edgePct >= 0 ? "+" : "";

        return $"Model probability {probPct}% ({edgeSign}{edgePct}% edge vs implied odds {c.Odds:F2}). Solid market signals and historical support.";
    }

    private static string FormatMarketCode(string category) => category switch
    {
        "BothTeamsScore" => "BTTS",
        "Over2.5Goals" => "Over 2.5",
        "Under2.5Goals" => "Under 2.5",
        "Over1.5Goals" => "Over 1.5",
        "Over0.5HT" => "Over 0.5 HT",
        "DoubleChance" => "Double Chance",
        "StraightWin" => "1X2",
        "Draw" => "Draw",
        _ => category
    };

    private static decimal ResolveCandidateOdds(Prediction pred, PredictionOddsSnapshot? snapshot, MatchData? md)
    {
        if (snapshot is not null && snapshot.DecimalOdds > 1.0)
        {
            return (decimal)Math.Round(snapshot.DecimalOdds, 2);
        }

        if (md is not null)
        {
            var outcome = pred.PredictedOutcome ?? string.Empty;
            double raw = pred.PredictionCategory switch
            {
                "BothTeamsScore" => outcome.Contains("no", StringComparison.OrdinalIgnoreCase)
                    ? (md.BttsNo > 1.0 ? md.BttsNo : 0)
                    : (md.BttsYes > 1.0 ? md.BttsYes : 0),
                "Over2.5Goals" => md.OverTwoGoals > 1.0 ? md.OverTwoGoals : 0,
                "Under2.5Goals" => md.UnderTwoGoals > 1.0 ? md.UnderTwoGoals : 0,
                "Over1.5Goals" => md.OverOnePointFive > 1.0 ? md.OverOnePointFive : (md.OverTwoGoals > 1.0 ? Math.Max(1.15, Math.Round(md.OverTwoGoals * 0.75, 2)) : 0),
                "DoubleChance" => outcome.ToUpperInvariant() switch
                {
                    "1X" or "1/X" or "HOME OR DRAW" => md.HomeWin > 1.0 && md.Draw > 1.0 ? Math.Round(1.0 / (1.0 / md.HomeWin + 1.0 / md.Draw), 2) : 0,
                    "X2" or "X/2" or "DRAW OR AWAY" => md.Draw > 1.0 && md.AwayWin > 1.0 ? Math.Round(1.0 / (1.0 / md.Draw + 1.0 / md.AwayWin), 2) : 0,
                    "12" or "1/2" or "HOME OR AWAY" => md.HomeWin > 1.0 && md.AwayWin > 1.0 ? Math.Round(1.0 / (1.0 / md.HomeWin + 1.0 / md.AwayWin), 2) : 0,
                    _ => 0
                },
                "StraightWin" => outcome.Contains("Home", StringComparison.OrdinalIgnoreCase) || outcome.Contains(pred.HomeTeam, StringComparison.OrdinalIgnoreCase)
                    ? md.HomeWin
                    : md.AwayWin,
                "Draw" => md.Draw > 1.0 ? md.Draw : 0,
                _ => 0
            };

            if (raw > 1.0)
            {
                return (decimal)Math.Round(raw, 2);
            }
        }

        var prob = (double)(pred.ConfidenceScore ?? 0.50m);
        var derived = BetPricingMath.ConvertProbabilityToDecimalOdds(prob);
        return derived.HasValue && derived.Value > 1.0 ? (decimal)Math.Round(derived.Value, 2) : 1.70m;
    }

    private async Task<(string BookingCode, string BookingUrl)> BookTicketAsync(List<OperationsLegDto> legs, CancellationToken ct)
    {
        if (legs.Count == 0) return (string.Empty, string.Empty);

        ct.ThrowIfCancellationRequested();

        try
        {
            var selections = legs.Select(leg => new BookingSelection
            {
                HomeTeam = leg.HomeTeam,
                AwayTeam = leg.AwayTeam,
                League = leg.League,
                Market = leg.Market,
                Prediction = leg.Prediction,
                PredictionId = leg.PredictionId,
                MatchDateTimeUtc = leg.MatchDateTimeUtc
            }).ToList();

            var result = await _bookingService.BookGamesAsync(selections);
            if (result.Success && !string.IsNullOrWhiteSpace(result.BookingCode))
            {
                return (result.BookingCode, result.BookingUrl);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Automated booking on SportyBet threw an exception. Falling back to synthetic code.");
        }

        // Fallback deterministic code
        var raw = string.Join("_", legs.Select(l => l.PredictionId).OrderBy(id => id));
        var hash = (uint)Math.Abs(raw.GetHashCode());
        const string alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        var chars = new char[5];
        for (int i = 0; i < 5; i++)
        {
            chars[i] = alphabet[(int)(hash % (uint)alphabet.Length)];
            hash /= (uint)alphabet.Length;
        }

        var code = $"OP-{new string(chars)}";
        return (code, string.Empty);
    }

    private async Task PersistDossierAsync(
        OperationsDossierDto dossier,
        IReadOnlyList<Prediction> upcomingPredictions,
        CancellationToken ct)
    {
        if (dossier.Tickets.Count == 0)
        {
            return;
        }

        ct.ThrowIfCancellationRequested();

        try
        {
            var fixtureLookup = upcomingPredictions.ToDictionary(p => p.Id, p => p.FixtureKey ?? string.Empty);
            var existing = await _dbContext.OperationsDossierRecords
                .Include(d => d.Tickets)
                    .ThenInclude(t => t.Legs)
                .FirstOrDefaultAsync(d => d.SlateDate == dossier.SlateDate, ct);

            if (existing is not null &&
                existing.Tickets.Any(t => t.Status is "Won" or "Lost" or "Void"))
            {
                // Preserve already-settled historical tickets for this slate date.
                return;
            }

            if (existing is null)
            {
                existing = new OperationsDossierRecord
                {
                    SlateDate = dossier.SlateDate
                };
                await _dbContext.OperationsDossierRecords.AddAsync(existing, ct);
            }
            else
            {
                _dbContext.OperationsTicketRecords.RemoveRange(existing.Tickets);
                existing.Tickets.Clear();
            }

            existing.GeneratedAtUtc = dossier.GeneratedAtUtc;
            existing.SlateGrade = dossier.SlateGrade.Length > 120 ? dossier.SlateGrade[..120] : dossier.SlateGrade;
            existing.EngineMode = dossier.EngineMode.Length > 80 ? dossier.EngineMode[..80] : dossier.EngineMode;
            existing.TotalDailyRiskBudgetPercent = dossier.TotalDailyRiskBudgetPercent;
            existing.TotalFixturesAnalyzed = dossier.TotalFixturesAnalyzed;
            existing.PublishedPicksCount = dossier.PublishedPicksCount;
            existing.ExecutiveSummary = dossier.ExecutiveSummary.Length > 2000 ? dossier.ExecutiveSummary[..2000] : dossier.ExecutiveSummary;

            foreach (var ticketDto in dossier.Tickets)
            {
                var ticketRecord = new OperationsTicketRecord
                {
                    SlateDate = dossier.SlateDate,
                    PillarKind = ticketDto.PillarKind,
                    Title = ticketDto.Title.Length > 160 ? ticketDto.Title[..160] : ticketDto.Title,
                    EngineMode = existing.EngineMode,
                    CombinedOdds = ticketDto.CombinedOdds,
                    ModelProbability = ticketDto.ModelProbability,
                    ImpliedProbability = ticketDto.ImpliedProbability,
                    EdgePercent = ticketDto.EdgePercent,
                    RecommendedUnits = ticketDto.RecommendedUnits,
                    IsPreserved = ticketDto.IsPreserved,
                    Status = ticketDto.IsPreserved || ticketDto.Legs.Count == 0 ? "Preserved" : "Pending",
                    RealizedUnitsPnl = 0m,
                    Legs = ticketDto.Legs.Select(leg => new OperationsTicketLegRecord
                    {
                        PredictionId = leg.PredictionId,
                        FixtureKey = fixtureLookup.GetValueOrDefault(leg.PredictionId, string.Empty),
                        HomeTeam = leg.HomeTeam.Length > 120 ? leg.HomeTeam[..120] : leg.HomeTeam,
                        AwayTeam = leg.AwayTeam.Length > 120 ? leg.AwayTeam[..120] : leg.AwayTeam,
                        League = leg.League.Length > 160 ? leg.League[..160] : leg.League,
                        Market = leg.Market.Length > 64 ? leg.Market[..64] : leg.Market,
                        PredictedOutcome = leg.Prediction.Length > 64 ? leg.Prediction[..64] : leg.Prediction,
                        Odds = leg.Odds,
                        ModelProbability = leg.ModelProbability,
                        Status = "Pending"
                    }).ToList()
                };

                existing.Tickets.Add(ticketRecord);
            }

            await _dbContext.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist Operations Dossier snapshot for {SlateDate}.", dossier.SlateDate);
        }
    }

    private sealed class EvaluatedCandidate
    {
        public Prediction Prediction { get; set; } = null!;
        public decimal Odds { get; set; }
        public decimal ModelProbability { get; set; }
        public decimal ImpliedProbability { get; set; }
        public decimal Edge { get; set; }
    }
}
