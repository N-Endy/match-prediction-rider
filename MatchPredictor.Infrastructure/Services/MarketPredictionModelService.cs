using System.Diagnostics;
using System.Text.Json;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Statistics;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.ML;
using Microsoft.ML.Data;
using Microsoft.ML.Trainers.LightGbm;

namespace MatchPredictor.Infrastructure.Services;

public sealed class MarketPredictionModelService : IMarketPredictionModelService
{
    internal const int CurrentBaselineVersion = 2;
    private const int MinimumTrainingSamples = 160;
    private const int MinimumHoldoutSamples = 50;
    private const double MinimumBrierImprovement = 0.0015;
    private const double MinimumShadowHoldoutImprovement = -0.0005;
    private const double RecencyHalfLifeDays = 30.0;
    internal static readonly PredictionMarket[] Markets =
    [
        PredictionMarket.BothTeamsScore,
        PredictionMarket.Over25Goals,
        PredictionMarket.Under25Goals,
        PredictionMarket.HomeWin,
        PredictionMarket.AwayWin,
        PredictionMarket.Draw,
        PredictionMarket.Over15Goals,
        PredictionMarket.Over05HalfTime
    ];
    internal static readonly string[] BaseFeatureColumns =
    [
        nameof(MarketModelInput.CalculatorProbability),
        nameof(MarketModelInput.StatisticalProbability),
        nameof(MarketModelInput.BookmakerProbability),
        nameof(MarketModelInput.HomeRestDays),
        nameof(MarketModelInput.AwayRestDays),
        nameof(MarketModelInput.RestDayDifferential),
        nameof(MarketModelInput.HomeFormPoints),
        nameof(MarketModelInput.AwayFormPoints),
        nameof(MarketModelInput.HomeGoalsForPerMatch),
        nameof(MarketModelInput.AwayGoalsForPerMatch),
        nameof(MarketModelInput.HomeGoalsAgainstPerMatch),
        nameof(MarketModelInput.AwayGoalsAgainstPerMatch),
        nameof(MarketModelInput.HeadToHeadHomeWins),
        nameof(MarketModelInput.HeadToHeadDraws),
        nameof(MarketModelInput.HeadToHeadAwayWins),
        nameof(MarketModelInput.HasSnapshot),
        nameof(MarketModelInput.HasStatistical),
        nameof(MarketModelInput.HasBookmaker),
        nameof(MarketModelInput.HasRestDays),
        nameof(MarketModelInput.BookmakerMinusCalculator),
        nameof(MarketModelInput.StatisticalMinusCalculator),
        nameof(MarketModelInput.SignalSpread),
        nameof(MarketModelInput.CrossMarketMatchDominance),
        nameof(MarketModelInput.CrossMarketDrawProb),
        nameof(MarketModelInput.CrossMarketOver25Prob),
        nameof(MarketModelInput.CrossMarketBttsProb),
        nameof(MarketModelInput.Over15CurveProb),
        nameof(MarketModelInput.Over35CurveProb),
        nameof(MarketModelInput.AhHomeWinLineProb),
        nameof(MarketModelInput.AhHomeBlowoutProb),
        nameof(MarketModelInput.FormPointsDifferential),
        nameof(MarketModelInput.ExpectedTotalGoalsProxy),
        nameof(MarketModelInput.GoalSupremacyProxy),
        nameof(MarketModelInput.MinTeamScoringProxy),
        nameof(MarketModelInput.LeagueEfficiencyTierCode),
        nameof(MarketModelInput.HomeHtGoalsForPerMatch),
        nameof(MarketModelInput.AwayHtGoalsForPerMatch),
        nameof(MarketModelInput.HomeHtGoalsAgainstPerMatch),
        nameof(MarketModelInput.AwayHtGoalsAgainstPerMatch),
        nameof(MarketModelInput.HomeOver05HtRate),
        nameof(MarketModelInput.AwayOver05HtRate),
        nameof(MarketModelInput.ExpectedFirstHalfGoalsProxy),
        nameof(MarketModelInput.HasHalfTimeForm)
    ];

    private static readonly string[] XgFeatureColumns =
    [
        nameof(MarketModelInput.HomeExpectedGoalsFor),
        nameof(MarketModelInput.AwayExpectedGoalsFor),
        nameof(MarketModelInput.HasExpectedGoals)
    ];

    private readonly ApplicationDbContext _dbContext;
    private readonly ILogger<MarketPredictionModelService> _logger;
    private readonly IMlXgFeatureReadiness? _xgFeatureReadiness;
    private readonly Func<IReadOnlyCollection<PredictionMarket>, CancellationToken, Task>? _challengerRetrainOverride;
    private readonly MLContext _mlContext = new(seed: 42);
    private Dictionary<PredictionMarket, PredictionEngine<MarketModelInput, MarketModelOutput>>? _engines;
    private Dictionary<PredictionMarket, PredictionEngine<MarketModelInput, MarketModelOutput>>? _challengerEngines;
    private readonly Dictionary<string, FixtureFeatureSnapshot?> _featureSnapshotCache = new(StringComparer.OrdinalIgnoreCase);
    private string[] _activeFeatureColumns = BaseFeatureColumns;
    private string _expectedFeatureSchemaJson = JsonSerializer.Serialize(BaseFeatureColumns);

    public MarketPredictionModelService(
        ApplicationDbContext dbContext,
        ILogger<MarketPredictionModelService> logger,
        IMlXgFeatureReadiness? xgFeatureReadiness = null)
        : this(dbContext, logger, xgFeatureReadiness, challengerRetrainOverride: null)
    {
    }

    internal MarketPredictionModelService(
        ApplicationDbContext dbContext,
        ILogger<MarketPredictionModelService> logger,
        IMlXgFeatureReadiness? xgFeatureReadiness,
        Func<IReadOnlyCollection<PredictionMarket>, CancellationToken, Task>? challengerRetrainOverride)
    {
        _dbContext = dbContext;
        _logger = logger;
        _xgFeatureReadiness = xgFeatureReadiness;
        _challengerRetrainOverride = challengerRetrainOverride;
    }

    public double? TryPredict(
        MatchData match,
        PredictionMarket market,
        double calculatorProbability,
        double? statisticalProbability,
        double? bookmakerProbability)
    {
        var engines = _engines ??= LoadEngines(isPromoted: true, isShadow: false);
        if (!engines.TryGetValue(market, out var engine))
        {
            return null;
        }

        var features = LoadLatestFeatureSnapshot(match);
        var marketContext = ExtractMarketContext(match);
        var output = engine.Predict(MapFeatures(
            calculatorProbability,
            statisticalProbability,
            bookmakerProbability,
            features,
            marketContext: marketContext));

        return Math.Clamp(output.Probability, 0.0f, 1.0f);
    }

    public double? TryPredictChallenger(
        MatchData match,
        PredictionMarket market,
        double calculatorProbability,
        double? statisticalProbability,
        double? bookmakerProbability)
    {
        var engines = _challengerEngines ??= LoadEngines(isPromoted: false, isShadow: true);
        if (!engines.TryGetValue(market, out var engine))
        {
            return null;
        }

        var features = LoadLatestFeatureSnapshot(match);
        var marketContext = ExtractMarketContext(match);
        var output = engine.Predict(MapFeatures(
            calculatorProbability,
            statisticalProbability,
            bookmakerProbability,
            features,
            marketContext: marketContext));

        return Math.Clamp(output.Probability, 0.0f, 1.0f);
    }

    public async Task RebuildProfilesAsync(CancellationToken cancellationToken = default)
    {
        await ResolveActiveFeatureColumnsAsync(cancellationToken);
        var existingChampions = await _dbContext.MarketMlModelProfiles
            .AsNoTracking()
            .Where(profile => profile.IsPromoted)
            .ToDictionaryAsync(profile => profile.Market, cancellationToken);
        var nextProfiles = new List<MarketMlModelProfile>();
        var marketsToTrain = new List<PredictionMarket>();

        foreach (var market in Markets)
        {
            if (existingChampions.TryGetValue(market, out var activeChampion) &&
                string.Equals(activeChampion.FeatureSchemaJson, _expectedFeatureSchemaJson, StringComparison.Ordinal) &&
                activeChampion.BaselineVersion >= CurrentBaselineVersion)
            {
                // Keep the promoted champion in place so new challengers earn promotion
                // through the shadow gate (100+ live settled predictions, p < 0.05).
                nextProfiles.Add(CloneProfileForSave(activeChampion));
                continue;
            }

            if (existingChampions.TryGetValue(market, out var outdatedChampion) &&
                outdatedChampion.BaselineVersion < CurrentBaselineVersion)
            {
                _logger.LogInformation(
                    "Re-evaluating champion ML model for {Market} because baseline version upgraded ({OldVersion} -> {NewVersion}).",
                    market,
                    outdatedChampion.BaselineVersion,
                    CurrentBaselineVersion);
            }

            marketsToTrain.Add(market);
        }

        if (marketsToTrain.Count > 0)
        {
            var cutoff = DateTime.UtcNow.AddDays(-180);
            var prepWatch = Stopwatch.StartNew();
            var featureSnapshotsByFixture = await LoadFeatureSnapshotLookupAsync(cutoff.AddDays(-14), cancellationToken);
            var matchContextsByFixture = await LoadMatchMarketContextLookupAsync(cutoff, cancellationToken);
            var ensembleWeights = await LoadEnsembleWeightsByMarketAsync(cancellationToken);
            _logger.LogInformation(
                "Prepared LightGBM rebuild inputs for {MarketCount} market(s) ({SnapshotFixtures} snapshot keys, {MatchCurveFixtures} MatchData curve keys) in {ElapsedMs}ms.",
                marketsToTrain.Count,
                featureSnapshotsByFixture.Count,
                matchContextsByFixture.Count,
                prepWatch.ElapsedMilliseconds);

            foreach (var market in marketsToTrain)
            {
                var marketWatch = Stopwatch.StartNew();
                var rows = await BuildMarketTrainingRowsAsync(market, cutoff, featureSnapshotsByFixture, matchContextsByFixture, cancellationToken);
                if (rows.Count < MinimumTrainingSamples + MinimumHoldoutSamples)
                {
                    _logger.LogInformation(
                        "Skipping ML model for {Market}: only {RowCount} rows (need {Minimum}).",
                        market,
                        rows.Count,
                        MinimumTrainingSamples + MinimumHoldoutSamples);
                    continue;
                }

                var splitIndex = Math.Max(MinimumTrainingSamples, (int)Math.Round(rows.Count * 0.7));
                if (splitIndex >= rows.Count - MinimumHoldoutSamples + 1)
                {
                    splitIndex = rows.Count - MinimumHoldoutSamples;
                }

                var training = rows.Take(splitIndex).ToList();
                var holdout = rows.Skip(splitIndex).ToList();
                var fitWatch = Stopwatch.StartNew();
                var pipeline = _mlContext.Transforms.Concatenate("Features", _activeFeatureColumns)
                    .Append(_mlContext.BinaryClassification.Trainers.LightGbm(BuildLightGbmOptions()));
                var trainingView = _mlContext.Data.LoadFromEnumerable(training);
                var model = pipeline.Fit(trainingView);
                var predictions = model.Transform(_mlContext.Data.LoadFromEnumerable(holdout));
                var scored = _mlContext.Data.CreateEnumerable<MarketModelOutput>(predictions, reuseRowObject: false).ToList();
                fitWatch.Stop();

                var weights = ensembleWeights.TryGetValue(market, out var tuned)
                    ? new EnsembleWeights
                    {
                        Bookmaker = tuned.BookmakerWeight,
                        Market = tuned.CalculatorWeight,
                        DixonColes = tuned.DixonColesWeight
                    }
                    : EnsembleWeights.ProductionDefault;

                var baselineBrier = WeightedBrier(holdout, holdout.Select(row => ResolveEnsembleBaselineProbability(row, weights)).ToList());
                var candidateBrier = WeightedBrier(holdout, scored.Select(row => (double)row.Probability).ToList());
                var improvement = baselineBrier - candidateBrier;
                if (improvement < MinimumBrierImprovement)
                {
                    _logger.LogInformation(
                        "ML model for {Market} not promoted (fit={FitMs}ms, total={TotalMs}ms, train={TrainCount}, holdout={HoldoutCount}): candidate Brier {Candidate:F4} vs baseline {Baseline:F4}.",
                        market,
                        fitWatch.ElapsedMilliseconds,
                        marketWatch.ElapsedMilliseconds,
                        training.Count,
                        holdout.Count,
                        candidateBrier,
                        baselineBrier);
                    continue;
                }

                await using var stream = new MemoryStream();
                _mlContext.Model.Save(model, trainingView.Schema, stream);
                nextProfiles.Add(new MarketMlModelProfile
                {
                    Market = market,
                    ModelBytes = stream.ToArray(),
                    TrainingSampleCount = training.Count,
                    HoldoutSampleCount = holdout.Count,
                    BaselineBrierScore = baselineBrier,
                    CandidateBrierScore = candidateBrier,
                    Improvement = improvement,
                    IsPromoted = true,
                    BaselineVersion = CurrentBaselineVersion,
                    FeatureSchemaJson = _expectedFeatureSchemaJson,
                    UpdatedAtUtc = DateTime.UtcNow
                });
                _logger.LogInformation(
                    "ML model for {Market} promoted (fit={FitMs}ms, total={TotalMs}ms, train={TrainCount}, holdout={HoldoutCount}): candidate Brier {Candidate:F4} vs baseline {Baseline:F4}.",
                    market,
                    fitWatch.ElapsedMilliseconds,
                    marketWatch.ElapsedMilliseconds,
                    training.Count,
                    holdout.Count,
                    candidateBrier,
                    baselineBrier);
            }
        }

        var candidateShadows = await _dbContext.MarketMlModelProfiles
            .AsNoTracking()
            .Where(profile => profile.IsShadow)
            .ToListAsync(cancellationToken);

        var retiredShadowCount = 0;
        foreach (var shadow in candidateShadows)
        {
            if (!string.Equals(shadow.FeatureSchemaJson, _expectedFeatureSchemaJson, StringComparison.Ordinal) ||
                shadow.BaselineVersion < CurrentBaselineVersion)
            {
                _logger.LogWarning(
                    "Retiring shadow ML model for {Market} because feature schema or baseline version changed.",
                    shadow.Market);
                retiredShadowCount++;
                continue;
            }

            nextProfiles.Add(CloneProfileForSave(shadow));
        }

        try
        {
            await _dbContext.MarketMlModelProfiles.ExecuteDeleteAsync(cancellationToken);
        }
        catch (InvalidOperationException)
        {
            var existing = await _dbContext.MarketMlModelProfiles.ToListAsync(cancellationToken);
            _dbContext.MarketMlModelProfiles.RemoveRange(existing);
        }

        await _dbContext.MarketMlModelProfiles.AddRangeAsync(nextProfiles, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);
        _engines = null;
        _challengerEngines = null;

        var activeShadowMarkets = nextProfiles
            .Where(profile => profile.IsShadow)
            .Select(profile => profile.Market)
            .ToHashSet();
        var missingShadowMarkets = Markets
            .Where(market => !activeShadowMarkets.Contains(market))
            .ToList();

        if (retiredShadowCount > 0 || missingShadowMarkets.Count > 0)
        {
            _logger.LogInformation(
                "Training shadow ML challengers for {MissingCount} market(s) after rebuild (retired={RetiredCount}).",
                missingShadowMarkets.Count,
                retiredShadowCount);
            if (_challengerRetrainOverride is not null)
            {
                await _challengerRetrainOverride(missingShadowMarkets, cancellationToken);
            }
            else
            {
                await TrainChallengerProfilesForMarketsAsync(missingShadowMarkets, cancellationToken);
            }
        }
    }

    public Task TrainChallengerProfilesAsync(CancellationToken cancellationToken = default) =>
        TrainChallengerProfilesForMarketsAsync(Markets, cancellationToken);

    private async Task TrainChallengerProfilesForMarketsAsync(
        IReadOnlyCollection<PredictionMarket> targetMarkets,
        CancellationToken cancellationToken)
    {
        if (targetMarkets.Count == 0)
        {
            return;
        }

        await ResolveActiveFeatureColumnsAsync(cancellationToken);
        var cutoff = DateTime.UtcNow.AddDays(-180);
        var hasSettledForecasts = await _dbContext.ForecastObservations
            .AsNoTracking()
            .AnyAsync(forecast =>
                forecast.IsSettled &&
                forecast.OutcomeOccurred != null &&
                (forecast.SettledAt ?? forecast.CreatedAt) >= cutoff,
                cancellationToken);

        if (!hasSettledForecasts)
        {
            _logger.LogInformation("No settled forecasts found for challenger training.");
            return;
        }

        var featureSnapshotsByFixture = await LoadFeatureSnapshotLookupAsync(cutoff.AddDays(-30), cancellationToken);
        var matchContextsByFixture = await LoadMatchMarketContextLookupAsync(cutoff, cancellationToken);
        var ensembleWeights = await LoadEnsembleWeightsByMarketAsync(cancellationToken);
        var activeChampionsByMarket = await _dbContext.MarketMlModelProfiles
            .AsNoTracking()
            .Where(p => p.IsPromoted)
            .ToDictionaryAsync(p => p.Market, cancellationToken);
        var challengerProfiles = new List<MarketMlModelProfile>();
        var candidateDiagnosticProfiles = new List<MarketMlModelProfile>();
        var rejectedShadowMarkets = new HashSet<PredictionMarket>();

        foreach (var market in targetMarkets)
        {
            var rows = await BuildMarketTrainingRowsAsync(market, cutoff, featureSnapshotsByFixture, matchContextsByFixture, cancellationToken);
            if (rows.Count < MinimumTrainingSamples + MinimumHoldoutSamples)
            {
                continue;
            }

            var splitIndex = Math.Max(MinimumTrainingSamples, (int)Math.Round(rows.Count * 0.7));
            if (splitIndex >= rows.Count - MinimumHoldoutSamples + 1)
            {
                splitIndex = rows.Count - MinimumHoldoutSamples;
            }

            var training = rows.Take(splitIndex).ToList();
            var holdout = rows.Skip(splitIndex).ToList();

            var fitWatch = Stopwatch.StartNew();
            var pipeline = _mlContext.Transforms.Concatenate("Features", _activeFeatureColumns)
                .Append(_mlContext.BinaryClassification.Trainers.LightGbm(BuildLightGbmOptions()));

            var trainingView = _mlContext.Data.LoadFromEnumerable(training);
            var model = pipeline.Fit(trainingView);
            var predictions = model.Transform(_mlContext.Data.LoadFromEnumerable(holdout));
            var scored = _mlContext.Data.CreateEnumerable<MarketModelOutput>(predictions, reuseRowObject: false).ToList();
            _logger.LogInformation(
                "Trained shadow challenger ML model for {Market} in {FitMs}ms (train={TrainCount}, holdout={HoldoutCount}).",
                market,
                fitWatch.ElapsedMilliseconds,
                training.Count,
                holdout.Count);

            var weights = ensembleWeights.TryGetValue(market, out var tuned)
                ? new EnsembleWeights
                {
                    Bookmaker = tuned.BookmakerWeight,
                    Market = tuned.CalculatorWeight,
                    DixonColes = tuned.DixonColesWeight
                }
                : EnsembleWeights.ProductionDefault;

            var baselineBrier = WeightedBrier(holdout, holdout.Select(row => ResolveEnsembleBaselineProbability(row, weights)).ToList());
            var candidateBrier = WeightedBrier(holdout, scored.Select(row => (double)row.Probability).ToList());
            var improvement = baselineBrier - candidateBrier;

            var championCeilingExceeded = activeChampionsByMarket.TryGetValue(market, out var champ) &&
                champ.BaselineVersion >= CurrentBaselineVersion &&
                candidateBrier > champ.CandidateBrierScore + Math.Abs(MinimumShadowHoldoutImprovement);

            if (improvement < MinimumShadowHoldoutImprovement || championCeilingExceeded)
            {
                rejectedShadowMarkets.Add(market);
                // Persist a lightweight Candidate diagnostic row (no model bytes) so Analytics displays
                // all 8 markets with their actual holdout Brier & delta instead of hiding rejected markets.
                candidateDiagnosticProfiles.Add(new MarketMlModelProfile
                {
                    Market = market,
                    ModelBytes = [],
                    TrainingSampleCount = training.Count,
                    HoldoutSampleCount = holdout.Count,
                    BaselineBrierScore = baselineBrier,
                    CandidateBrierScore = candidateBrier,
                    Improvement = improvement,
                    IsPromoted = false,
                    IsShadow = false,
                    BaselineVersion = CurrentBaselineVersion,
                    FeatureSchemaJson = _expectedFeatureSchemaJson,
                    UpdatedAtUtc = DateTime.UtcNow
                });
                _logger.LogInformation(
                    "Skipping shadow challenger deployment for {Market}: holdout candidate Brier {Candidate:F4} vs baseline {Baseline:F4} (delta {Delta:+0.0000;-0.0000;0.0000}, floor {Floor:+0.0000;-0.0000;0.0000}).",
                    market,
                    candidateBrier,
                    baselineBrier,
                    improvement,
                    MinimumShadowHoldoutImprovement);
                continue;
            }

            await using var stream = new MemoryStream();
            _mlContext.Model.Save(model, trainingView.Schema, stream);

            challengerProfiles.Add(new MarketMlModelProfile
            {
                Market = market,
                ModelBytes = stream.ToArray(),
                TrainingSampleCount = training.Count,
                HoldoutSampleCount = holdout.Count,
                BaselineBrierScore = baselineBrier,
                CandidateBrierScore = candidateBrier,
                Improvement = improvement,
                IsPromoted = false,
                IsShadow = true,
                BaselineVersion = CurrentBaselineVersion,
                FeatureSchemaJson = _expectedFeatureSchemaJson,
                UpdatedAtUtc = DateTime.UtcNow
            });
        }

        var marketsToReplace = challengerProfiles.Select(p => p.Market)
            .Concat(rejectedShadowMarkets)
            .Distinct()
            .ToList();
        var existingNonPromoted = await _dbContext.MarketMlModelProfiles
            .Where(p => !p.IsPromoted && marketsToReplace.Contains(p.Market))
            .ToListAsync(cancellationToken);
        var existingChallengers = existingNonPromoted.Where(p => p.IsShadow).ToList();
        var existingCandidates = existingNonPromoted.Where(p => !p.IsShadow).ToList();

        // Preserve active shadow challengers that have not yet reached the promotion sample floor
        // (and are under 30 days old with a matching feature schema and baseline version) so weekly
        // retraining does not starve lower-volume markets of promotion opportunities.
        var maxActiveShadowAge = TimeSpan.FromDays(30);
        var preservedMarkets = existingChallengers
            .Where(existing =>
                !rejectedShadowMarkets.Contains(existing.Market) &&
                existing.ShadowSampleCount < ModelPromotionGate.DefaultMinimumSampleCount &&
                existing.BaselineVersion >= CurrentBaselineVersion &&
                string.Equals(existing.FeatureSchemaJson, _expectedFeatureSchemaJson, StringComparison.Ordinal) &&
                (DateTime.UtcNow - existing.UpdatedAtUtc) < maxActiveShadowAge)
            .Select(existing => existing.Market)
            .ToHashSet();

        var profilesToRemove = existingChallengers
            .Where(existing => !preservedMarkets.Contains(existing.Market))
            .Concat(existingCandidates)
            .ToList();
        var profilesToAdd = challengerProfiles
            .Where(profile => !preservedMarkets.Contains(profile.Market))
            .Concat(candidateDiagnosticProfiles.Where(profile => !activeChampionsByMarket.ContainsKey(profile.Market)))
            .ToList();

        if (profilesToAdd.Count > 0 || profilesToRemove.Count > 0)
        {
            _dbContext.MarketMlModelProfiles.RemoveRange(profilesToRemove);
            await _dbContext.MarketMlModelProfiles.AddRangeAsync(profilesToAdd, cancellationToken);
            await _dbContext.SaveChangesAsync(cancellationToken);
            _challengerEngines = null;
        }

        _logger.LogInformation(
            "Challenger ML training complete: replaced {ReplacedCount}, diagnostic candidates {CandidateCount}, preserved in-progress {PreservedCount}.",
            challengerProfiles.Count(profile => !preservedMarkets.Contains(profile.Market)),
            candidateDiagnosticProfiles.Count(profile => !activeChampionsByMarket.ContainsKey(profile.Market)),
            preservedMarkets.Count);
    }

    public async Task LogShadowPredictionAsync(
        int predictionId,
        string fixtureKey,
        PredictionMarket market,
        string predictedOutcome,
        double championProbability,
        double challengerProbability,
        CancellationToken ct = default)
    {
        var record = new ModelShadowEvaluation
        {
            PredictionId = predictionId,
            FixtureKey = fixtureKey,
            Market = market,
            PredictedOutcome = predictedOutcome,
            ChampionCalibratedProbability = championProbability,
            ChallengerCalibratedProbability = challengerProbability,
            IsSettled = false,
            CapturedAtUtc = DateTime.UtcNow
        };

        await _dbContext.ModelShadowEvaluations.AddAsync(record, ct);
        await _dbContext.SaveChangesAsync(ct);
    }

    public async Task LogShadowPredictionsBatchAsync(
        IReadOnlyCollection<ModelShadowEvaluation> records,
        CancellationToken ct = default)
    {
        if (records.Count == 0)
        {
            return;
        }

        await _dbContext.ModelShadowEvaluations.AddRangeAsync(records, ct);
        await _dbContext.SaveChangesAsync(ct);
    }

    public async Task EvaluateAndSettleShadowPredictionsAsync(CancellationToken cancellationToken = default)
    {
        var unsettledEvals = await _dbContext.ModelShadowEvaluations
            .Where(e => !e.IsSettled)
            .ToListAsync(cancellationToken);

        if (unsettledEvals.Count > 0)
        {
            var forecastIds = unsettledEvals
                .Where(e => e.ForecastObservationId.HasValue)
                .Select(e => e.ForecastObservationId!.Value)
                .Distinct()
                .ToList();
            var forecastsById = forecastIds.Count > 0
                ? await _dbContext.ForecastObservations
                    .AsNoTracking()
                    .Where(f => forecastIds.Contains(f.Id))
                    .ToDictionaryAsync(f => f.Id, cancellationToken)
                : new Dictionary<int, ForecastObservation>();

            // Fallback for superseded revision ForecastObservationIds that ScoreUpdater never settles:
            // resolve outcome from the settled current-revision ForecastObservation for the same fixture/market/outcome.
            var unresolvedFixtureKeys = unsettledEvals
                .Where(e =>
                    !string.IsNullOrWhiteSpace(e.FixtureKey) &&
                    (!e.ForecastObservationId.HasValue ||
                     !forecastsById.TryGetValue(e.ForecastObservationId.Value, out var f) ||
                     !f.IsSettled ||
                     !f.OutcomeOccurred.HasValue))
                .Select(e => e.FixtureKey)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var settledForecastsByKey = unresolvedFixtureKeys.Count > 0
                ? (await _dbContext.ForecastObservations
                    .AsNoTracking()
                    .Where(f =>
                        f.IsCurrentRevision &&
                        f.IsSettled &&
                        f.OutcomeOccurred != null &&
                        unresolvedFixtureKeys.Contains(f.FixtureKey))
                    .Select(f => new { f.FixtureKey, f.Market, f.PredictedOutcome, OutcomeOccurred = f.OutcomeOccurred!.Value })
                    .ToListAsync(cancellationToken))
                    .GroupBy(f => (
                        FixtureKey: f.FixtureKey.Trim().ToLowerInvariant(),
                        f.Market,
                        Outcome: (f.PredictedOutcome ?? string.Empty).Trim().ToLowerInvariant()))
                    .ToDictionary(g => g.Key, g => g.First().OutcomeOccurred)
                : new Dictionary<(string FixtureKey, PredictionMarket Market, string Outcome), bool>();

            var predIds = unsettledEvals
                .Where(e => !e.ForecastObservationId.HasValue && e.PredictionId > 0)
                .Select(e => e.PredictionId)
                .Distinct()
                .ToList();
            var predictionsById = predIds.Count > 0
                ? await _dbContext.Predictions
                    .AsNoTracking()
                    .Where(p => predIds.Contains(p.Id))
                    .ToDictionaryAsync(p => p.Id, cancellationToken)
                : new Dictionary<int, Prediction>();

            var settledCount = 0;
            var staleOrphans = new List<ModelShadowEvaluation>();
            var orphanCutoffUtc = DateTime.UtcNow.AddDays(-14);

            foreach (var eval in unsettledEvals)
            {
                bool? outcomeOccurred = null;
                if (eval.ForecastObservationId.HasValue &&
                    forecastsById.TryGetValue(eval.ForecastObservationId.Value, out var forecast) &&
                    forecast.IsSettled &&
                    forecast.OutcomeOccurred.HasValue)
                {
                    outcomeOccurred = forecast.OutcomeOccurred.Value;
                }
                else if (eval.PredictionId > 0 &&
                         predictionsById.TryGetValue(eval.PredictionId, out var prediction) &&
                         !string.IsNullOrWhiteSpace(prediction.ActualOutcome) &&
                         !prediction.IsLive)
                {
                    outcomeOccurred = string.Equals(prediction.ActualOutcome, eval.PredictedOutcome, StringComparison.OrdinalIgnoreCase);
                }
                else if (!string.IsNullOrWhiteSpace(eval.FixtureKey))
                {
                    var key = (
                        FixtureKey: eval.FixtureKey.Trim().ToLowerInvariant(),
                        eval.Market,
                        Outcome: (eval.PredictedOutcome ?? string.Empty).Trim().ToLowerInvariant());
                    if (settledForecastsByKey.TryGetValue(key, out var fallbackOutcome))
                    {
                        outcomeOccurred = fallbackOutcome;
                    }
                }

                if (!outcomeOccurred.HasValue)
                {
                    if (eval.CapturedAtUtc < orphanCutoffUtc)
                    {
                        staleOrphans.Add(eval);
                    }

                    continue;
                }

                var outcomeVal = outcomeOccurred.Value ? 1.0 : 0.0;
                eval.OutcomeOccurred = outcomeOccurred.Value;
                eval.ChampionBrierLoss = Math.Pow(eval.ChampionCalibratedProbability - outcomeVal, 2);
                eval.ChallengerBrierLoss = Math.Pow(eval.ChallengerCalibratedProbability - outcomeVal, 2);
                eval.IsSettled = true;
                eval.SettledAtUtc = DateTime.UtcNow;
                settledCount++;
            }

            if (staleOrphans.Count > 0)
            {
                _dbContext.ModelShadowEvaluations.RemoveRange(staleOrphans);
            }

            if (settledCount > 0 || staleOrphans.Count > 0)
            {
                await _dbContext.SaveChangesAsync(cancellationToken);
                _logger.LogInformation(
                    "Settled {Count} shadow model evaluation(s); purged {OrphanCount} stale unsettled orphan(s).",
                    settledCount,
                    staleOrphans.Count);
            }
        }

        // Always evaluate promotion gates per market for the active shadow challenger generation,
        // even if no new rows were settled during this specific invocation.
        foreach (var market in Markets)
        {
            var shadowProfile = await _dbContext.MarketMlModelProfiles
                .FirstOrDefaultAsync(p => p.Market == market && p.IsShadow, cancellationToken);

            if (shadowProfile is null)
            {
                continue;
            }

            var rawSettledMarketEvals = await _dbContext.ModelShadowEvaluations
                .AsNoTracking()
                .Where(e =>
                    e.Market == market &&
                    e.IsSettled &&
                    e.ChampionBrierLoss.HasValue &&
                    e.ChallengerBrierLoss.HasValue &&
                    e.CapturedAtUtc >= shadowProfile.UpdatedAtUtc)
                .OrderByDescending(e => e.SettledAtUtc)
                .Take(1000)
                .ToListAsync(cancellationToken);

            // Deduplicate by (FixtureKey, PredictedOutcome) so multi-revision runs never double-count
            // the same match in Wilcoxon significance testing.
            var settledMarketEvals = rawSettledMarketEvals
                .GroupBy(e => (
                    FixtureKey: string.IsNullOrWhiteSpace(e.FixtureKey) ? $"id:{e.Id}" : e.FixtureKey.Trim().ToLowerInvariant(),
                    Outcome: (e.PredictedOutcome ?? string.Empty).Trim().ToLowerInvariant()))
                .Select(group => group
                    .OrderByDescending(e => e.CapturedAtUtc)
                    .ThenByDescending(e => e.Id)
                    .First())
                .OrderByDescending(e => e.SettledAtUtc)
                .Take(250)
                .ToList();

            if (settledMarketEvals.Count == 0)
            {
                continue;
            }

            var champLosses = settledMarketEvals.Select(e => e.ChampionBrierLoss!.Value).ToList();
            var challLosses = settledMarketEvals.Select(e => e.ChallengerBrierLoss!.Value).ToList();

            var gateResult = ModelPromotionGate.EvaluateMeanLoss(champLosses, challLosses);

            shadowProfile.ShadowSampleCount = gateResult.SampleCount;
            shadowProfile.ShadowChampionBrierScore = gateResult.ChampionLoss;
            shadowProfile.ShadowBrierScore = gateResult.ChallengerLoss;
            shadowProfile.PromotionPValue = gateResult.PValue;

            if (gateResult.ShouldPromote)
            {
                _logger.LogInformation(
                    "🎉 Auto-promoting challenger model for {Market}! {Summary}",
                    market,
                    gateResult.Summary);

                var currentChampion = await _dbContext.MarketMlModelProfiles
                    .FirstOrDefaultAsync(p => p.Market == market && p.IsPromoted, cancellationToken);
                var previousLabel = currentChampion is not null ? "Champion (prev)" : "Ensemble";
                if (currentChampion is not null)
                {
                    _dbContext.MarketMlModelProfiles.Remove(currentChampion);
                }

                shadowProfile.IsPromoted = true;
                shadowProfile.IsShadow = false;
                shadowProfile.UpdatedAtUtc = DateTime.UtcNow;

                _dbContext.PromotionHistories.Add(new PromotionHistory
                {
                    Market = market,
                    ChangeType = "ML",
                    PreviousValue = previousLabel,
                    NewValue = "Champion",
                    BaselineScore = gateResult.ChampionLoss,
                    CandidateScore = gateResult.ChallengerLoss,
                    Improvement = gateResult.Improvement,
                    EffectiveAt = DateTime.UtcNow
                });

                _engines = null;
                _challengerEngines = null;
            }

            await _dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    private static MarketMlModelProfile CloneProfileForSave(MarketMlModelProfile source) => new()
    {
        Market = source.Market,
        ModelBytes = source.ModelBytes,
        TrainingSampleCount = source.TrainingSampleCount,
        HoldoutSampleCount = source.HoldoutSampleCount,
        BaselineBrierScore = source.BaselineBrierScore,
        CandidateBrierScore = source.CandidateBrierScore,
        Improvement = source.Improvement,
        IsPromoted = source.IsPromoted,
        IsShadow = source.IsShadow,
        ShadowSampleCount = source.ShadowSampleCount,
        ShadowChampionBrierScore = source.ShadowChampionBrierScore,
        ShadowBrierScore = source.ShadowBrierScore,
        PromotionPValue = source.PromotionPValue,
        BaselineVersion = source.BaselineVersion,
        FeatureSchemaJson = source.FeatureSchemaJson,
        UpdatedAtUtc = source.UpdatedAtUtc
    };

    private Dictionary<PredictionMarket, PredictionEngine<MarketModelInput, MarketModelOutput>> LoadEngines(bool isPromoted, bool isShadow)
    {
        ResolveActiveFeatureColumnsAsync(CancellationToken.None).GetAwaiter().GetResult();
        var engines = new Dictionary<PredictionMarket, PredictionEngine<MarketModelInput, MarketModelOutput>>();
        var profiles = _dbContext.MarketMlModelProfiles
            .AsNoTracking()
            .Where(profile => profile.IsPromoted == isPromoted && profile.IsShadow == isShadow)
            .ToList();

        foreach (var profile in profiles)
        {
            if (!string.Equals(profile.FeatureSchemaJson, _expectedFeatureSchemaJson, StringComparison.Ordinal))
            {
                _logger.LogInformation(
                    "Skipping ML model for {Market} because feature schema changed.",
                    profile.Market);
                continue;
            }

            using var stream = new MemoryStream(profile.ModelBytes);
            var model = _mlContext.Model.Load(stream, out _);
            engines[profile.Market] = _mlContext.Model.CreatePredictionEngine<MarketModelInput, MarketModelOutput>(model);
        }

        return engines;
    }

    /// <summary>
    /// Pin LightGBM to a single native OpenMP thread so libgomp does not spawn host-core-count
    /// threads inside CPU-throttled containers (which causes 30+ min CFS spinlock stalls),
    /// and apply conservative tree regularization for noisy binary football probabilities.
    /// </summary>
    internal static LightGbmBinaryTrainer.Options BuildLightGbmOptions() => new()
    {
        LabelColumnName = nameof(MarketModelInput.Label),
        FeatureColumnName = "Features",
        ExampleWeightColumnName = nameof(MarketModelInput.Weight),
        NumberOfThreads = 1,
        NumberOfLeaves = 15,
        MinimumExampleCountPerLeaf = 40,
        LearningRate = 0.03,
        NumberOfIterations = 120,
        Booster = new GradientBooster.Options
        {
            L2Regularization = 1.0,
            SubsampleFraction = 0.8,
            FeatureFraction = 0.8
        }
    };

    private FixtureFeatureSnapshot? LoadLatestFeatureSnapshot(MatchData match)
    {
        if (string.IsNullOrWhiteSpace(match.FixtureKey))
        {
            return null;
        }

        if (_featureSnapshotCache.TryGetValue(match.FixtureKey, out var cached))
        {
            return cached;
        }

        var snapshot = _dbContext.FixtureFeatureSnapshots
            .AsNoTracking()
            .Where(snapshot => snapshot.FixtureKey == match.FixtureKey)
            .OrderByDescending(snapshot => snapshot.CapturedAtUtc)
            .FirstOrDefault();

        _featureSnapshotCache[match.FixtureKey] = snapshot;
        return snapshot;
    }

    internal async Task<Dictionary<PredictionMarket, EnsembleWeightProfile>> LoadEnsembleWeightsByMarketAsync(CancellationToken cancellationToken)
    {
        // Strictly use Global-tier weights for global holdout baselines so league-tier-only rows
        // (e.g. TopTier or Secondary with CalculatorWeight = 0) never distort global holdout evaluation.
        return (await _dbContext.EnsembleWeightProfiles
                .AsNoTracking()
                .ToListAsync(cancellationToken))
            .Where(p => string.Equals(
                LeagueEfficiencyTierClassifier.NormalizeTier(p.LeagueTier),
                LeagueEfficiencyTierClassifier.Global,
                StringComparison.OrdinalIgnoreCase))
            .GroupBy(p => p.Market)
            .ToDictionary(g => g.Key, g => g.First());
    }

    internal async Task<Dictionary<string, List<FixtureFeatureSnapshot>>> LoadFeatureSnapshotLookupAsync(
        DateTime snapshotCutoffUtc,
        CancellationToken cancellationToken)
    {
        var snapshots = await _dbContext.FixtureFeatureSnapshots
            .AsNoTracking()
            .Where(snapshot => snapshot.CapturedAtUtc >= snapshotCutoffUtc)
            .Select(snapshot => new FixtureFeatureSnapshot
            {
                FixtureKey = snapshot.FixtureKey,
                CapturedAtUtc = snapshot.CapturedAtUtc,
                HomeRestDays = snapshot.HomeRestDays,
                AwayRestDays = snapshot.AwayRestDays,
                HomeFormPointsPerMatch = snapshot.HomeFormPointsPerMatch,
                AwayFormPointsPerMatch = snapshot.AwayFormPointsPerMatch,
                HomeFormGoalsForPerMatch = snapshot.HomeFormGoalsForPerMatch,
                AwayFormGoalsForPerMatch = snapshot.AwayFormGoalsForPerMatch,
                HomeFormGoalsAgainstPerMatch = snapshot.HomeFormGoalsAgainstPerMatch,
                AwayFormGoalsAgainstPerMatch = snapshot.AwayFormGoalsAgainstPerMatch,
                HeadToHeadHomeWins = snapshot.HeadToHeadHomeWins,
                HeadToHeadDraws = snapshot.HeadToHeadDraws,
                HeadToHeadAwayWins = snapshot.HeadToHeadAwayWins,
                HomeExpectedGoalsFor = snapshot.HomeExpectedGoalsFor,
                AwayExpectedGoalsFor = snapshot.AwayExpectedGoalsFor,
                HomeHtGoalsForPerMatch = snapshot.HomeHtGoalsForPerMatch,
                AwayHtGoalsForPerMatch = snapshot.AwayHtGoalsForPerMatch,
                HomeHtGoalsAgainstPerMatch = snapshot.HomeHtGoalsAgainstPerMatch,
                AwayHtGoalsAgainstPerMatch = snapshot.AwayHtGoalsAgainstPerMatch,
                HomeOver05HtRate = snapshot.HomeOver05HtRate,
                AwayOver05HtRate = snapshot.AwayOver05HtRate
            })
            .ToListAsync(cancellationToken);

        return IndexFeatureSnapshots(snapshots);
    }

    internal async Task<Dictionary<string, MatchMarketContext>> LoadMatchMarketContextLookupAsync(
        DateTime cutoffUtc,
        CancellationToken cancellationToken)
    {
        var cutoffLocalDate = DateOnly.FromDateTime(cutoffUtc.AddDays(-7));
        var rows = await _dbContext.MatchDatas
            .AsNoTracking()
            .Where(match => !string.IsNullOrWhiteSpace(match.FixtureKey) &&
                            (!match.MatchLocalDate.HasValue || match.MatchLocalDate.Value >= cutoffLocalDate))
            .Select(match => new MatchData
            {
                Id = match.Id,
                FixtureKey = match.FixtureKey,
                League = match.League,
                HomeWin = match.HomeWin,
                Draw = match.Draw,
                AwayWin = match.AwayWin,
                OverTwoGoals = match.OverTwoGoals,
                UnderTwoGoals = match.UnderTwoGoals,
                BttsYes = match.BttsYes,
                BttsNo = match.BttsNo,
                OverOnePointFive = match.OverOnePointFive,
                OverThreeGoals = match.OverThreeGoals,
                AhZeroHome = match.AhZeroHome,
                AhMinusHalfHome = match.AhMinusHalfHome,
                AhMinusOneHome = match.AhMinusOneHome
            })
            .ToListAsync(cancellationToken);

        var lookup = new Dictionary<string, (int Id, MatchMarketContext Context)>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in rows)
        {
            if (lookup.TryGetValue(match.FixtureKey, out var existing) && existing.Id >= match.Id)
            {
                continue;
            }

            lookup[match.FixtureKey] = (match.Id, ExtractMarketContext(match));
        }

        return lookup.ToDictionary(pair => pair.Key, pair => pair.Value.Context, StringComparer.OrdinalIgnoreCase);
    }

    internal static MatchMarketContext ExtractMarketContext(MatchData match)
    {
        var hasOneX2 = match.TryGetNormalizedOneX2(out var oneX2);
        var hasOver25 = match.TryGetNormalizedOver25Pair(out var over25Pair);
        var hasBtts = match.TryGetNormalizedBttsPair(out var bttsPair);

        return new MatchMarketContext(
            HomeWin: hasOneX2 ? SanitizeProbability(oneX2.home) : null,
            Draw: hasOneX2 ? SanitizeProbability(oneX2.draw) : null,
            AwayWin: hasOneX2 ? SanitizeProbability(oneX2.away) : null,
            Over25: hasOver25 ? SanitizeProbability(over25Pair.over25) : null,
            BttsYes: hasBtts ? SanitizeProbability(bttsPair.yes) : null,
            Over15: SanitizeProbability(match.OverOnePointFive),
            Over35: SanitizeProbability(match.OverThreeGoals),
            AhZeroHome: SanitizeProbability(match.AhZeroHome),
            AhMinusHalfHome: SanitizeProbability(match.AhMinusHalfHome),
            AhMinusOneHome: SanitizeProbability(match.AhMinusOneHome),
            League: match.League);
    }

    internal async Task<List<MarketModelInput>> BuildMarketTrainingRowsAsync(
        PredictionMarket market,
        DateTime cutoffUtc,
        IReadOnlyDictionary<string, List<FixtureFeatureSnapshot>> featureSnapshotsByFixture,
        IReadOnlyDictionary<string, MatchMarketContext>? matchContextsByFixture,
        CancellationToken cancellationToken)
    {
        var marketForecasts = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(forecast =>
                forecast.Market == market &&
                forecast.IsSettled &&
                forecast.OutcomeOccurred != null &&
                (forecast.SettledAt ?? forecast.CreatedAt) >= cutoffUtc)
            .Select(forecast => new ForecastObservation
            {
                FixtureKey = forecast.FixtureKey,
                MatchLocalDate = forecast.MatchLocalDate,
                MatchLocalTime = forecast.MatchLocalTime,
                Date = forecast.Date,
                Time = forecast.Time,
                League = forecast.League,
                HomeTeam = forecast.HomeTeam,
                AwayTeam = forecast.AwayTeam,
                Market = forecast.Market,
                PredictedOutcome = forecast.PredictedOutcome,
                RawProbability = forecast.RawProbability,
                OutcomeOccurred = forecast.OutcomeOccurred,
                MatchDateTime = forecast.MatchDateTime,
                CreatedAt = forecast.CreatedAt,
                SettledAt = forecast.SettledAt,
                RevisionNumber = forecast.RevisionNumber,
                FeatureContributionsJson = forecast.FeatureContributionsJson
            })
            .ToListAsync(cancellationToken);

        return PointInTimeBacktestingSelector.SelectForecasts(marketForecasts)
            .OrderBy(forecast => forecast.SettledAt ?? forecast.CreatedAt)
            .Select(forecast => BuildTrainingRow(forecast, featureSnapshotsByFixture, matchContextsByFixture))
            .Where(row => row is not null)
            .Cast<MarketModelInput>()
            .ToList();
    }

    internal static Dictionary<string, List<FixtureFeatureSnapshot>> IndexFeatureSnapshots(
        IEnumerable<FixtureFeatureSnapshot> featureSnapshots)
    {
        var lookup = new Dictionary<string, List<FixtureFeatureSnapshot>>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in featureSnapshots)
        {
            if (string.IsNullOrWhiteSpace(snapshot.FixtureKey))
            {
                continue;
            }

            if (!lookup.TryGetValue(snapshot.FixtureKey, out var bucket))
            {
                bucket = [];
                lookup[snapshot.FixtureKey] = bucket;
            }

            bucket.Add(snapshot);
        }

        foreach (var bucket in lookup.Values)
        {
            bucket.Sort((left, right) => right.CapturedAtUtc.CompareTo(left.CapturedAtUtc));
        }

        return lookup;
    }

    internal static MarketModelInput? BuildTrainingRow(
        ForecastObservation forecast,
        IReadOnlyCollection<FixtureFeatureSnapshot> featureSnapshots)
    {
        return BuildTrainingRow(forecast, IndexFeatureSnapshots(featureSnapshots), matchContextsByFixture: null);
    }

    internal static MarketModelInput? BuildTrainingRow(
        ForecastObservation forecast,
        IReadOnlyDictionary<string, List<FixtureFeatureSnapshot>> featureSnapshotsByFixture,
        IReadOnlyDictionary<string, MatchMarketContext>? matchContextsByFixture = null)
    {
        // BothTeamsScore observations contain both "BTTS" and "No BTTS" outcomes, while the ML
        // model always predicts P(BTTS = Yes) and DataAnalyzerService inverts at inference time.
        var invertBtts = forecast.Market == PredictionMarket.BothTeamsScore &&
                         IsBttsNoOutcome(forecast.PredictedOutcome);
        var fallbackProbability = invertBtts
            ? Math.Clamp(1.0 - forecast.RawProbability, 0.0, 1.0)
            : forecast.RawProbability;
        var label = invertBtts
            ? forecast.OutcomeOccurred != true
            : forecast.OutcomeOccurred == true;

        var signals = ParseSignals(forecast.FeatureContributionsJson, fallbackProbability);
        FixtureFeatureSnapshot? featureSnapshot = null;
        if (!string.IsNullOrWhiteSpace(forecast.FixtureKey) &&
            featureSnapshotsByFixture.TryGetValue(forecast.FixtureKey, out var candidates))
        {
            var cutoffUtc = forecast.MatchDateTime ?? forecast.CreatedAt;
            foreach (var candidate in candidates)
            {
                if (candidate.CapturedAtUtc <= cutoffUtc)
                {
                    featureSnapshot = candidate;
                    break;
                }
            }
        }

        MatchMarketContext? fromMatchData = null;
        if (!string.IsNullOrWhiteSpace(forecast.FixtureKey) &&
            matchContextsByFixture is not null)
        {
            matchContextsByFixture.TryGetValue(forecast.FixtureKey, out fromMatchData);
        }

        var marketContext = ResolveTrainingMarketContext(
            fromMatchData,
            forecast.FeatureContributionsJson,
            forecast.League);

        return MapFeatures(
            signals.Calculator,
            signals.Statistical,
            signals.Bookmaker,
            featureSnapshot,
            label,
            (float)RecencyWeighting.CalculateWeight(forecast.SettledAt ?? forecast.CreatedAt, RecencyHalfLifeDays),
            marketContext);
    }

    internal static MarketModelInput MapFeatures(
        double calculatorProbability,
        double? statisticalProbability,
        double? bookmakerProbability,
        FixtureFeatureSnapshot? featureSnapshot,
        bool label = false,
        float weight = 1f,
        MatchMarketContext? marketContext = null)
    {
        var hasSnapshot = featureSnapshot is not null;
        var hasRestDays = featureSnapshot?.HomeRestDays is not null && featureSnapshot?.AwayRestDays is not null;
        var homeRestDays = ToFeature(featureSnapshot?.HomeRestDays);
        var awayRestDays = ToFeature(featureSnapshot?.AwayRestDays);

        var bookmakerMinusCalculator = bookmakerProbability.HasValue
            ? (float)(bookmakerProbability.Value - calculatorProbability)
            : float.NaN;
        var statisticalMinusCalculator = statisticalProbability.HasValue
            ? (float)(statisticalProbability.Value - calculatorProbability)
            : float.NaN;

        var signalMin = calculatorProbability;
        var signalMax = calculatorProbability;
        var signalCount = 1;
        if (statisticalProbability.HasValue)
        {
            signalMin = Math.Min(signalMin, statisticalProbability.Value);
            signalMax = Math.Max(signalMax, statisticalProbability.Value);
            signalCount++;
        }
        if (bookmakerProbability.HasValue)
        {
            signalMin = Math.Min(signalMin, bookmakerProbability.Value);
            signalMax = Math.Max(signalMax, bookmakerProbability.Value);
            signalCount++;
        }
        var signalSpread = signalCount >= 2 ? (float)(signalMax - signalMin) : float.NaN;

        var crossMarketDominance = marketContext?.HomeWin is double hw && marketContext.AwayWin is double aw
            ? (float)Math.Abs(hw - aw)
            : float.NaN;
        var ahHomeWinLine = marketContext?.AhZeroHome ?? marketContext?.AhMinusHalfHome;

        var formPointsDiff = featureSnapshot?.HomeFormPointsPerMatch is double hfp &&
                             featureSnapshot.AwayFormPointsPerMatch is double afp
            ? (float)(hfp - afp)
            : float.NaN;

        double? homeExpectedGoals = featureSnapshot?.HomeFormGoalsForPerMatch is double hgf &&
                                    featureSnapshot.AwayFormGoalsAgainstPerMatch is double aga
            ? 0.5 * (hgf + aga)
            : null;
        double? awayExpectedGoals = featureSnapshot?.AwayFormGoalsForPerMatch is double agf &&
                                    featureSnapshot.HomeFormGoalsAgainstPerMatch is double hga
            ? 0.5 * (agf + hga)
            : null;

        var expectedTotalGoalsProxy = homeExpectedGoals.HasValue && awayExpectedGoals.HasValue
            ? (float)(homeExpectedGoals.Value + awayExpectedGoals.Value)
            : float.NaN;
        var goalSupremacyProxy = homeExpectedGoals.HasValue && awayExpectedGoals.HasValue
            ? (float)(homeExpectedGoals.Value - awayExpectedGoals.Value)
            : float.NaN;
        var minTeamScoringProxy = homeExpectedGoals.HasValue && awayExpectedGoals.HasValue
            ? (float)Math.Min(homeExpectedGoals.Value, awayExpectedGoals.Value)
            : float.NaN;

        var tierCode = EncodeLeagueTier(marketContext?.League);

        double? homeExpectedHtGoals = featureSnapshot?.HomeHtGoalsForPerMatch is double hhtgf &&
                                      featureSnapshot.AwayHtGoalsAgainstPerMatch is double ahtga
            ? 0.5 * (hhtgf + ahtga)
            : null;
        double? awayExpectedHtGoals = featureSnapshot?.AwayHtGoalsForPerMatch is double ahtgf &&
                                      featureSnapshot.HomeHtGoalsAgainstPerMatch is double hhtga
            ? 0.5 * (ahtgf + hhtga)
            : null;
        var expectedFirstHalfGoalsProxy = homeExpectedHtGoals.HasValue && awayExpectedHtGoals.HasValue
            ? (float)(homeExpectedHtGoals.Value + awayExpectedHtGoals.Value)
            : float.NaN;
        var hasHalfTimeForm = featureSnapshot is not null &&
                              (featureSnapshot.HomeHtGoalsForPerMatch.HasValue ||
                               featureSnapshot.AwayHtGoalsForPerMatch.HasValue ||
                               featureSnapshot.HomeHtGoalsAgainstPerMatch.HasValue ||
                               featureSnapshot.AwayHtGoalsAgainstPerMatch.HasValue ||
                               featureSnapshot.HomeOver05HtRate.HasValue ||
                               featureSnapshot.AwayOver05HtRate.HasValue);

        return new MarketModelInput
        {
            Label = label,
            Weight = weight,
            CalculatorProbability = (float)calculatorProbability,
            StatisticalProbability = ToFeature(statisticalProbability),
            BookmakerProbability = ToFeature(bookmakerProbability),
            HomeRestDays = homeRestDays,
            AwayRestDays = awayRestDays,
            RestDayDifferential = hasRestDays ? homeRestDays - awayRestDays : float.NaN,
            HomeFormPoints = ToFeature(featureSnapshot?.HomeFormPointsPerMatch),
            AwayFormPoints = ToFeature(featureSnapshot?.AwayFormPointsPerMatch),
            HomeGoalsForPerMatch = ToFeature(featureSnapshot?.HomeFormGoalsForPerMatch),
            AwayGoalsForPerMatch = ToFeature(featureSnapshot?.AwayFormGoalsForPerMatch),
            HomeGoalsAgainstPerMatch = ToFeature(featureSnapshot?.HomeFormGoalsAgainstPerMatch),
            AwayGoalsAgainstPerMatch = ToFeature(featureSnapshot?.AwayFormGoalsAgainstPerMatch),
            HeadToHeadHomeWins = hasSnapshot ? featureSnapshot!.HeadToHeadHomeWins : float.NaN,
            HeadToHeadDraws = hasSnapshot ? featureSnapshot!.HeadToHeadDraws : float.NaN,
            HeadToHeadAwayWins = hasSnapshot ? featureSnapshot!.HeadToHeadAwayWins : float.NaN,
            HasSnapshot = hasSnapshot ? 1f : 0f,
            HasStatistical = statisticalProbability is not null ? 1f : 0f,
            HasBookmaker = bookmakerProbability is not null ? 1f : 0f,
            HasRestDays = hasRestDays ? 1f : 0f,
            BookmakerMinusCalculator = bookmakerMinusCalculator,
            StatisticalMinusCalculator = statisticalMinusCalculator,
            SignalSpread = signalSpread,
            CrossMarketMatchDominance = crossMarketDominance,
            CrossMarketDrawProb = ToFeature(marketContext?.Draw),
            CrossMarketOver25Prob = ToFeature(marketContext?.Over25),
            CrossMarketBttsProb = ToFeature(marketContext?.BttsYes),
            Over15CurveProb = ToFeature(marketContext?.Over15),
            Over35CurveProb = ToFeature(marketContext?.Over35),
            AhHomeWinLineProb = ToFeature(ahHomeWinLine),
            AhHomeBlowoutProb = ToFeature(marketContext?.AhMinusOneHome),
            FormPointsDifferential = formPointsDiff,
            ExpectedTotalGoalsProxy = expectedTotalGoalsProxy,
            GoalSupremacyProxy = goalSupremacyProxy,
            MinTeamScoringProxy = minTeamScoringProxy,
            LeagueEfficiencyTierCode = tierCode,
            HomeHtGoalsForPerMatch = ToFeature(featureSnapshot?.HomeHtGoalsForPerMatch),
            AwayHtGoalsForPerMatch = ToFeature(featureSnapshot?.AwayHtGoalsForPerMatch),
            HomeHtGoalsAgainstPerMatch = ToFeature(featureSnapshot?.HomeHtGoalsAgainstPerMatch),
            AwayHtGoalsAgainstPerMatch = ToFeature(featureSnapshot?.AwayHtGoalsAgainstPerMatch),
            HomeOver05HtRate = ToFeature(featureSnapshot?.HomeOver05HtRate),
            AwayOver05HtRate = ToFeature(featureSnapshot?.AwayOver05HtRate),
            ExpectedFirstHalfGoalsProxy = expectedFirstHalfGoalsProxy,
            HasHalfTimeForm = hasHalfTimeForm ? 1f : 0f,
            HomeExpectedGoalsFor = ToFeature(featureSnapshot?.HomeExpectedGoalsFor),
            AwayExpectedGoalsFor = ToFeature(featureSnapshot?.AwayExpectedGoalsFor),
            HasExpectedGoals = featureSnapshot?.HomeExpectedGoalsFor is not null &&
                               featureSnapshot.AwayExpectedGoalsFor is not null
                ? 1f
                : 0f
        };
    }

    private static MatchMarketContext ResolveTrainingMarketContext(
        MatchMarketContext? fromMatchData,
        string? featureContributionsJson,
        string? league)
    {
        var effectiveLeague = !string.IsNullOrWhiteSpace(fromMatchData?.League)
            ? fromMatchData.League
            : league;

        if (fromMatchData is not null &&
            fromMatchData.HomeWin.HasValue &&
            fromMatchData.Draw.HasValue &&
            fromMatchData.AwayWin.HasValue &&
            fromMatchData.Over25.HasValue &&
            fromMatchData.BttsYes.HasValue)
        {
            return fromMatchData with { League = effectiveLeague };
        }

        var sourceSignals = ParseSourceSignals(featureContributionsJson);
        return new MatchMarketContext(
            HomeWin: fromMatchData?.HomeWin ?? sourceSignals.HomeWin,
            Draw: fromMatchData?.Draw ?? sourceSignals.Draw,
            AwayWin: fromMatchData?.AwayWin ?? sourceSignals.AwayWin,
            Over25: fromMatchData?.Over25 ?? sourceSignals.Over25,
            BttsYes: fromMatchData?.BttsYes ?? sourceSignals.BttsYes,
            Over15: fromMatchData?.Over15,
            Over35: fromMatchData?.Over35,
            AhZeroHome: fromMatchData?.AhZeroHome,
            AhMinusHalfHome: fromMatchData?.AhMinusHalfHome,
            AhMinusOneHome: fromMatchData?.AhMinusOneHome,
            League: effectiveLeague);
    }

    private static (double? HomeWin, double? Draw, double? AwayWin, double? Over25, double? BttsYes) ParseSourceSignals(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}")
        {
            return default;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("sourceSignals", out var section) ||
                section.ValueKind != JsonValueKind.Object)
            {
                return default;
            }

            return (
                HomeWin: TryReadProbability(section, "homeWin", out var hw) ? hw : null,
                Draw: TryReadProbability(section, "draw", out var dr) ? dr : null,
                AwayWin: TryReadProbability(section, "awayWin", out var aw) ? aw : null,
                Over25: TryReadProbability(section, "over25", out var o25) ? o25 : null,
                BttsYes: TryReadProbability(section, "bttsYes", out var btts) ? btts : null);
        }
        catch
        {
            return default;
        }
    }

    private static double? SanitizeProbability(double value) =>
        !double.IsNaN(value) && !double.IsInfinity(value) && value > 0.0001 && value < 0.9999
            ? value
            : null;

    internal static float EncodeLeagueTier(string? league) =>
        LeagueEfficiencyTierClassifier.Classify(league) switch
        {
            LeagueEfficiencyTierClassifier.TopTier => 2f,
            LeagueEfficiencyTierClassifier.Secondary => 1f,
            _ => 0f
        };

    private async Task ResolveActiveFeatureColumnsAsync(CancellationToken cancellationToken)
    {
        _activeFeatureColumns = BaseFeatureColumns;
        if (_xgFeatureReadiness is not null)
        {
            var readiness = await _xgFeatureReadiness.EvaluateAsync(cancellationToken);
            if (readiness.MayBumpFeatureSchema)
            {
                _activeFeatureColumns = BaseFeatureColumns.Concat(XgFeatureColumns).ToArray();
                _logger.LogInformation(
                    "ML xG feature schema enabled: coverage {Coverage:P1} over {SampleSize} TeamMatchStats rows.",
                    readiness.XgCoverage,
                    readiness.SampleSize);
            }
            else
            {
                _logger.LogInformation("ML xG feature schema deferred: {Reason}", readiness.Reason);
            }
        }

        _expectedFeatureSchemaJson = JsonSerializer.Serialize(_activeFeatureColumns);
    }

    private static float ToFeature(double? value) => value is double number ? (float)number : float.NaN;

    internal static (double Calculator, double? Statistical, double? Bookmaker) ParseSignals(string? json, double fallback)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}")
        {
            return (fallback, null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var market = ReadString(document.RootElement, "market");
            var calculator = ReadSignal(document.RootElement, "calculatorSignal", market) ?? fallback;
            var statistical = ReadSignal(document.RootElement, "statisticalSignal", market);
            var bookmaker = ReadSignal(document.RootElement, "bookmakerSignal", market);
            return (calculator, statistical, bookmaker);
        }
        catch
        {
            return (fallback, null, null);
        }
    }

    internal static double? ReadSignal(JsonElement root, string sectionName, string? market)
    {
        if (!root.TryGetProperty(sectionName, out var section) || section.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        var (propertyName, complement) = market switch
        {
            nameof(PredictionMarket.BothTeamsScore) => ("btts", false),
            nameof(PredictionMarket.Over25Goals) => ("over25", false),
            nameof(PredictionMarket.Under25Goals) => ("under25", false),
            nameof(PredictionMarket.HomeWin) => ("homeWin", false),
            nameof(PredictionMarket.AwayWin) => ("awayWin", false),
            nameof(PredictionMarket.Draw) => ("draw", false),
            nameof(PredictionMarket.Over15Goals) => ("over15", false),
            nameof(PredictionMarket.Over05HalfTime) => ("over05Ht", false),
            _ => (string.Empty, false)
        };

        if (TryReadProbability(section, propertyName, out var probability))
        {
            return complement ? 1.0 - probability : probability;
        }

        if (market == nameof(PredictionMarket.Under25Goals) &&
            TryReadProbability(section, "over25", out var over25))
        {
            return 1.0 - over25;
        }

        return null;
    }

    private static bool TryReadProbability(JsonElement section, string propertyName, out double probability)
    {
        probability = 0;
        if (propertyName.Length == 0 ||
            !section.TryGetProperty(propertyName, out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDouble(out probability))
        {
            return false;
        }

        return !double.IsNaN(probability) &&
               !double.IsInfinity(probability) &&
               probability > 0.0001 &&
               probability < 0.9999;
    }

    private static bool IsBttsNoOutcome(string? outcome)
    {
        if (string.IsNullOrWhiteSpace(outcome))
        {
            return false;
        }

        var normalized = outcome.Trim().ToLowerInvariant();
        return normalized is "no btts" or "btts no" or "no";
    }

    private static string? ReadString(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static double WeightedBrier(IReadOnlyList<MarketModelInput> rows, IReadOnlyList<double> probabilities)
    {
        var weightedError = rows.Select((row, index) =>
        {
            var outcome = row.Label ? 1.0 : 0.0;
            return Math.Pow(Math.Clamp(probabilities[index], 0.0, 1.0) - outcome, 2) * Math.Max(row.Weight, 1e-6f);
        }).Sum();
        var totalWeight = rows.Sum(row => Math.Max(row.Weight, 1e-6f));
        return weightedError / Math.Max(totalWeight, 1e-9);
    }

    private static double ResolveEnsembleBaselineProbability(MarketModelInput row, EnsembleWeights weights)
    {
        var bookmaker = row.HasBookmaker > 0.5f ? (double?)row.BookmakerProbability : null;
        var statistical = row.HasStatistical > 0.5f ? (double?)row.StatisticalProbability : null;
        var calculator = (double)row.CalculatorProbability;
        return EnsembleProbabilityBlender.BlendLogit(
            (bookmaker, weights.Bookmaker),
            (calculator, weights.Market),
            (statistical, weights.DixonColes));
    }

    public sealed class MarketModelInput
    {
        public bool Label { get; set; }
        public float Weight { get; set; }
        public float CalculatorProbability { get; set; }
        public float StatisticalProbability { get; set; }
        public float BookmakerProbability { get; set; }
        public float HomeRestDays { get; set; }
        public float AwayRestDays { get; set; }
        public float RestDayDifferential { get; set; }
        public float HomeFormPoints { get; set; }
        public float AwayFormPoints { get; set; }
        public float HomeGoalsForPerMatch { get; set; }
        public float AwayGoalsForPerMatch { get; set; }
        public float HomeGoalsAgainstPerMatch { get; set; }
        public float AwayGoalsAgainstPerMatch { get; set; }
        public float HeadToHeadHomeWins { get; set; }
        public float HeadToHeadDraws { get; set; }
        public float HeadToHeadAwayWins { get; set; }
        public float HasSnapshot { get; set; }
        public float HasStatistical { get; set; }
        public float HasBookmaker { get; set; }
        public float HasRestDays { get; set; }
        public float BookmakerMinusCalculator { get; set; }
        public float StatisticalMinusCalculator { get; set; }
        public float SignalSpread { get; set; }
        public float CrossMarketMatchDominance { get; set; }
        public float CrossMarketDrawProb { get; set; }
        public float CrossMarketOver25Prob { get; set; }
        public float CrossMarketBttsProb { get; set; }
        public float Over15CurveProb { get; set; }
        public float Over35CurveProb { get; set; }
        public float AhHomeWinLineProb { get; set; }
        public float AhHomeBlowoutProb { get; set; }
        public float FormPointsDifferential { get; set; }
        public float ExpectedTotalGoalsProxy { get; set; }
        public float GoalSupremacyProxy { get; set; }
        public float MinTeamScoringProxy { get; set; }
        public float LeagueEfficiencyTierCode { get; set; }
        public float HomeHtGoalsForPerMatch { get; set; }
        public float AwayHtGoalsForPerMatch { get; set; }
        public float HomeHtGoalsAgainstPerMatch { get; set; }
        public float AwayHtGoalsAgainstPerMatch { get; set; }
        public float HomeOver05HtRate { get; set; }
        public float AwayOver05HtRate { get; set; }
        public float ExpectedFirstHalfGoalsProxy { get; set; }
        public float HasHalfTimeForm { get; set; }
        public float HomeExpectedGoalsFor { get; set; }
        public float AwayExpectedGoalsFor { get; set; }
        public float HasExpectedGoals { get; set; }
    }

    internal sealed record MatchMarketContext(
        double? HomeWin,
        double? Draw,
        double? AwayWin,
        double? Over25,
        double? BttsYes,
        double? Over15,
        double? Over35,
        double? AhZeroHome,
        double? AhMinusHalfHome,
        double? AhMinusOneHome,
        string? League);

    private sealed class MarketModelOutput
    {
        [ColumnName("Probability")]
        public float Probability { get; set; }
    }
}
