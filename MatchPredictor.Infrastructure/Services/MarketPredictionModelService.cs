using System.Diagnostics;
using System.Text.Json;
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
    private const int MinimumTrainingSamples = 160;
    private const int MinimumHoldoutSamples = 50;
    private const double MinimumBrierImprovement = 0.0015;
    private const double RecencyHalfLifeDays = 30.0;
    private static readonly PredictionMarket[] Markets =
    [
        PredictionMarket.BothTeamsScore,
        PredictionMarket.Over25Goals,
        PredictionMarket.Under25Goals,
        PredictionMarket.HomeWin,
        PredictionMarket.AwayWin,
        PredictionMarket.Draw,
        PredictionMarket.Over05HalfTime
    ];
    private static readonly string[] BaseFeatureColumns =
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
        nameof(MarketModelInput.HasRestDays)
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
    {
        _dbContext = dbContext;
        _logger = logger;
        _xgFeatureReadiness = xgFeatureReadiness;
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
        var output = engine.Predict(MapFeatures(
            calculatorProbability,
            statisticalProbability,
            bookmakerProbability,
            features));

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
        var output = engine.Predict(MapFeatures(
            calculatorProbability,
            statisticalProbability,
            bookmakerProbability,
            features));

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
                string.Equals(activeChampion.FeatureSchemaJson, _expectedFeatureSchemaJson, StringComparison.Ordinal))
            {
                // Keep the promoted champion in place so new challengers earn promotion
                // through the shadow gate (100+ live settled predictions, p < 0.05).
                nextProfiles.Add(CloneProfileForSave(activeChampion));
                continue;
            }

            marketsToTrain.Add(market);
        }

        if (marketsToTrain.Count > 0)
        {
            var cutoff = DateTime.UtcNow.AddDays(-180);
            var prepWatch = Stopwatch.StartNew();
            var featureSnapshotsByFixture = await LoadFeatureSnapshotLookupAsync(cutoff.AddDays(-14), cancellationToken);
            var ensembleWeights = await LoadEnsembleWeightsByMarketAsync(cancellationToken);
            _logger.LogInformation(
                "Prepared LightGBM rebuild inputs for {MarketCount} market(s) ({SnapshotFixtures} fixture snapshot keys) in {ElapsedMs}ms.",
                marketsToTrain.Count,
                featureSnapshotsByFixture.Count,
                prepWatch.ElapsedMilliseconds);

            foreach (var market in marketsToTrain)
            {
                var marketWatch = Stopwatch.StartNew();
                var rows = await BuildMarketTrainingRowsAsync(market, cutoff, featureSnapshotsByFixture, cancellationToken);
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

        foreach (var shadow in candidateShadows)
        {
            if (!string.Equals(shadow.FeatureSchemaJson, _expectedFeatureSchemaJson, StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "Retiring shadow ML model for {Market} because feature schema changed.",
                    shadow.Market);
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
    }

    public async Task TrainChallengerProfilesAsync(CancellationToken cancellationToken = default)
    {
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
        var ensembleWeights = await LoadEnsembleWeightsByMarketAsync(cancellationToken);
        var challengerProfiles = new List<MarketMlModelProfile>();

        foreach (var market in Markets)
        {
            var rows = await BuildMarketTrainingRowsAsync(market, cutoff, featureSnapshotsByFixture, cancellationToken);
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
                FeatureSchemaJson = _expectedFeatureSchemaJson,
                UpdatedAtUtc = DateTime.UtcNow
            });
        }

        var marketsToReplace = challengerProfiles.Select(p => p.Market).ToList();
        var existingChallengers = await _dbContext.MarketMlModelProfiles
            .Where(p => p.IsShadow && marketsToReplace.Contains(p.Market))
            .ToListAsync(cancellationToken);

        _dbContext.MarketMlModelProfiles.RemoveRange(existingChallengers);
        await _dbContext.MarketMlModelProfiles.AddRangeAsync(challengerProfiles, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);

        _challengerEngines = null;
        _logger.LogInformation("Trained {Count} challenger ML models in shadow mode.", challengerProfiles.Count);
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

    public async Task EvaluateAndSettleShadowPredictionsAsync(CancellationToken cancellationToken = default)
    {
        var unsettledEvals = await _dbContext.ModelShadowEvaluations
            .Where(e => !e.IsSettled)
            .ToListAsync(cancellationToken);

        if (unsettledEvals.Count == 0)
        {
            return;
        }

        var predIds = unsettledEvals.Select(e => e.PredictionId).Distinct().ToList();
        var predictions = await _dbContext.Predictions
            .AsNoTracking()
            .Where(p => predIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken);

        var settledCount = 0;
        foreach (var eval in unsettledEvals)
        {
            if (!predictions.TryGetValue(eval.PredictionId, out var prediction) ||
                string.IsNullOrWhiteSpace(prediction.ActualOutcome) ||
                prediction.IsLive)
            {
                continue;
            }

            var outcomeOccurred = string.Equals(prediction.ActualOutcome, eval.PredictedOutcome, StringComparison.OrdinalIgnoreCase);
            var outcomeVal = outcomeOccurred ? 1.0 : 0.0;

            eval.OutcomeOccurred = outcomeOccurred;
            eval.ChampionBrierLoss = Math.Pow(eval.ChampionCalibratedProbability - outcomeVal, 2);
            eval.ChallengerBrierLoss = Math.Pow(eval.ChallengerCalibratedProbability - outcomeVal, 2);
            eval.IsSettled = true;
            eval.SettledAtUtc = DateTime.UtcNow;
            settledCount++;
        }

        if (settledCount > 0)
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger.LogInformation("Settled {Count} shadow model evaluations.", settledCount);
        }

        // Check promotion gates per market for the active shadow challenger generation.
        foreach (var market in Markets)
        {
            var shadowProfile = await _dbContext.MarketMlModelProfiles
                .FirstOrDefaultAsync(p => p.Market == market && p.IsShadow, cancellationToken);

            if (shadowProfile is null)
            {
                continue;
            }

            var settledMarketEvals = await _dbContext.ModelShadowEvaluations
                .AsNoTracking()
                .Where(e =>
                    e.Market == market &&
                    e.IsSettled &&
                    e.ChampionBrierLoss.HasValue &&
                    e.ChallengerBrierLoss.HasValue &&
                    e.CapturedAtUtc >= shadowProfile.UpdatedAtUtc)
                .OrderByDescending(e => e.SettledAtUtc)
                .Take(250)
                .ToListAsync(cancellationToken);

            if (settledMarketEvals.Count == 0)
            {
                continue;
            }

            var champLosses = settledMarketEvals.Select(e => e.ChampionBrierLoss!.Value).ToList();
            var challLosses = settledMarketEvals.Select(e => e.ChallengerBrierLoss!.Value).ToList();

            var gateResult = ModelPromotionGate.Evaluate(champLosses, challLosses);

            shadowProfile.ShadowSampleCount = gateResult.SampleCount;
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
                if (currentChampion is not null)
                {
                    _dbContext.MarketMlModelProfiles.Remove(currentChampion);
                }

                shadowProfile.IsPromoted = true;
                shadowProfile.IsShadow = false;
                shadowProfile.UpdatedAtUtc = DateTime.UtcNow;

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
        ShadowBrierScore = source.ShadowBrierScore,
        PromotionPValue = source.PromotionPValue,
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

    private async Task<Dictionary<PredictionMarket, EnsembleWeightProfile>> LoadEnsembleWeightsByMarketAsync(CancellationToken cancellationToken)
    {
        return (await _dbContext.EnsembleWeightProfiles
                .AsNoTracking()
                .ToListAsync(cancellationToken))
            .GroupBy(p => p.Market)
            .ToDictionary(
                g => g.Key,
                g => g.FirstOrDefault(p => p.LeagueTier == MatchPredictor.Domain.Helpers.LeagueEfficiencyTierClassifier.Global) ?? g.First());
    }

    private async Task<Dictionary<string, List<FixtureFeatureSnapshot>>> LoadFeatureSnapshotLookupAsync(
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
                AwayExpectedGoalsFor = snapshot.AwayExpectedGoalsFor
            })
            .ToListAsync(cancellationToken);

        return IndexFeatureSnapshots(snapshots);
    }

    private async Task<List<MarketModelInput>> BuildMarketTrainingRowsAsync(
        PredictionMarket market,
        DateTime cutoffUtc,
        IReadOnlyDictionary<string, List<FixtureFeatureSnapshot>> featureSnapshotsByFixture,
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
            .Select(forecast => BuildTrainingRow(forecast, featureSnapshotsByFixture))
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
        return BuildTrainingRow(forecast, IndexFeatureSnapshots(featureSnapshots));
    }

    internal static MarketModelInput? BuildTrainingRow(
        ForecastObservation forecast,
        IReadOnlyDictionary<string, List<FixtureFeatureSnapshot>> featureSnapshotsByFixture)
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

        return MapFeatures(
            signals.Calculator,
            signals.Statistical,
            signals.Bookmaker,
            featureSnapshot,
            label,
            (float)RecencyWeighting.CalculateWeight(forecast.SettledAt ?? forecast.CreatedAt, RecencyHalfLifeDays));
    }

    internal static MarketModelInput MapFeatures(
        double calculatorProbability,
        double? statisticalProbability,
        double? bookmakerProbability,
        FixtureFeatureSnapshot? featureSnapshot,
        bool label = false,
        float weight = 1f)
    {
        var hasSnapshot = featureSnapshot is not null;
        var hasRestDays = featureSnapshot?.HomeRestDays is not null && featureSnapshot?.AwayRestDays is not null;
        var homeRestDays = ToFeature(featureSnapshot?.HomeRestDays);
        var awayRestDays = ToFeature(featureSnapshot?.AwayRestDays);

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
            HomeExpectedGoalsFor = ToFeature(featureSnapshot?.HomeExpectedGoalsFor),
            AwayExpectedGoalsFor = ToFeature(featureSnapshot?.AwayExpectedGoalsFor),
            HasExpectedGoals = featureSnapshot?.HomeExpectedGoalsFor is not null &&
                               featureSnapshot.AwayExpectedGoalsFor is not null
                ? 1f
                : 0f
        };
    }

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
        public float HomeExpectedGoalsFor { get; set; }
        public float AwayExpectedGoalsFor { get; set; }
        public float HasExpectedGoals { get; set; }
    }

    private sealed class MarketModelOutput
    {
        [ColumnName("Probability")]
        public float Probability { get; set; }
    }
}
