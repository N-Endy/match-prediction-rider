using MatchPredictor.Application.Helpers;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Application.Services;

public sealed class ManualScoreLinkService : IManualScoreLinkService
{
    public const double HintSimilarityFloor = 0.70;
    public const double HintMinSideScore = 0.62;
    public const double HintMinLeagueScore = 0.40;
    public const double HintReviewSimilarityFloor = 0.50;
    public const double HintReviewMinSideScore = 0.35;
    public const int MaxHintCandidates = 5;
    private const double OrientationPreferenceEpsilon = 0.05;
    private static readonly TimeSpan FutureFixtureSettlementTolerance = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan HintKickoffProximity = TimeSpan.FromHours(36);

    private readonly ApplicationDbContext _dbContext;
    private readonly ITeamResolutionService _teamResolutionService;
    private readonly ILogger<ManualScoreLinkService> _logger;

    public ManualScoreLinkService(
        ApplicationDbContext dbContext,
        ITeamResolutionService teamResolutionService,
        ILogger<ManualScoreLinkService> logger)
    {
        _dbContext = dbContext;
        _teamResolutionService = teamResolutionService;
        _logger = logger;
    }

    public async Task<IReadOnlyDictionary<int, ScoreNearMissHintSet>> GetHintsAsync(
        IReadOnlyList<int> predictionIds,
        CancellationToken cancellationToken = default)
    {
        if (predictionIds.Count == 0)
        {
            return new Dictionary<int, ScoreNearMissHintSet>();
        }

        var distinctIds = predictionIds.Distinct().ToList();
        var predictions = await _dbContext.Predictions
            .AsNoTracking()
            .Where(prediction => distinctIds.Contains(prediction.Id) && prediction.IsCurrentRevision)
            .ToListAsync(cancellationToken);

        var unscoredEligible = predictions
            .Where(prediction => string.IsNullOrWhiteSpace(prediction.ActualScore))
            .Where(IsEligibleForHint)
            .ToList();

        if (unscoredEligible.Count == 0)
        {
            return new Dictionary<int, ScoreNearMissHintSet>();
        }

        var aliasLookup = await _teamResolutionService.LoadAliasLookupAsync(cancellationToken);
        var (startOfWindowUtc, endOfWindowUtc, minDate, maxDate) = BuildCandidateWindows(unscoredEligible);

        var flashScores = await _dbContext.MatchScores
            .AsNoTracking()
            .Where(score => !string.IsNullOrWhiteSpace(score.Score))
            .Where(score =>
                (score.MatchTime >= startOfWindowUtc && score.MatchTime < endOfWindowUtc) ||
                (score.MatchLocalDate != default && score.MatchLocalDate >= minDate && score.MatchLocalDate <= maxDate))
            .ToListAsync(cancellationToken);

        var aiScores = await _dbContext.AiScoreMatchScores
            .AsNoTracking()
            .Where(score => !string.IsNullOrWhiteSpace(score.Score))
            .Where(score =>
                (score.MatchTime >= startOfWindowUtc && score.MatchTime < endOfWindowUtc) ||
                (score.MatchLocalDate != default && score.MatchLocalDate >= minDate && score.MatchLocalDate <= maxDate))
            .ToListAsync(cancellationToken);

        var sofaScores = await _dbContext.SofaScoreMatchScores
            .AsNoTracking()
            .Where(score => !string.IsNullOrWhiteSpace(score.Score) || !string.IsNullOrWhiteSpace(score.DisplayedScore))
            .Where(score =>
                (score.MatchTime >= startOfWindowUtc && score.MatchTime < endOfWindowUtc) ||
                (score.MatchLocalDate != default && score.MatchLocalDate >= minDate && score.MatchLocalDate <= maxDate))
            .ToListAsync(cancellationToken);

        var candidates = flashScores
            .Select(score => ToCandidate(
                "FlashScore",
                score.Id,
                null,
                score.HomeTeam,
                score.AwayTeam,
                score.League,
                score.Score,
                score.IsLive,
                ResolveStoredLocalDate(score.MatchLocalDate, score.MatchTime),
                score.MatchTime))
            .Concat(aiScores.Select(score => ToCandidate(
                "AiScore",
                score.Id,
                score.SourceEventId,
                score.HomeTeam,
                score.AwayTeam,
                score.League,
                score.Score,
                score.IsLive,
                ResolveStoredLocalDate(score.MatchLocalDate, score.MatchTime),
                score.MatchTime)))
            .Concat(sofaScores.Select(score => ToCandidate(
                "SofaScore",
                score.Id,
                score.EventId?.ToString(),
                score.HomeTeam,
                score.AwayTeam,
                score.League,
                string.IsNullOrWhiteSpace(score.DisplayedScore) ? score.Score : score.DisplayedScore!,
                score.IsLive,
                ResolveStoredLocalDate(score.MatchLocalDate, score.MatchTime),
                score.MatchTime)))
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate.Score))
            .ToList();

        var hintsByFixture = new Dictionary<string, ScoreNearMissHintSet>(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<int, ScoreNearMissHintSet>();

        foreach (var prediction in unscoredEligible)
        {
            var fixtureKey = string.IsNullOrWhiteSpace(prediction.FixtureKey)
                ? FixtureIdentityFactory.FromPrediction(prediction).FixtureKey
                : prediction.FixtureKey;

            if (hintsByFixture.TryGetValue(fixtureKey, out var existing))
            {
                result[prediction.Id] = existing with
                {
                    PredictionId = prediction.Id,
                    Candidates = existing.Candidates
                        .Select(candidate => candidate with { PredictionId = prediction.Id })
                        .ToList()
                };
                continue;
            }

            var hintSet = FindHintCandidates(prediction, candidates, aliasLookup);
            if (hintSet.Candidates.Count == 0)
            {
                continue;
            }

            hintsByFixture[fixtureKey] = hintSet;
            result[prediction.Id] = hintSet;
        }

        return result;
    }

    public async Task<ManualScoreConfirmResult> ConfirmAsync(
        ManualScoreConfirmRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.PredictionId <= 0 ||
            request.SourceRowId <= 0 ||
            string.IsNullOrWhiteSpace(request.SourceName))
        {
            return new ManualScoreConfirmResult { Success = false, Error = "Invalid confirm request." };
        }

        var seedPrediction = await _dbContext.Predictions
            .FirstOrDefaultAsync(
                prediction => prediction.Id == request.PredictionId && prediction.IsCurrentRevision,
                cancellationToken);

        if (seedPrediction is null)
        {
            return new ManualScoreConfirmResult { Success = false, Error = "Prediction not found." };
        }

        var scraped = await LoadScrapedScoreAsync(request.SourceName, request.SourceRowId, cancellationToken);
        if (scraped is null)
        {
            return new ManualScoreConfirmResult { Success = false, Error = "Scraped score row not found." };
        }

        if (string.IsNullOrWhiteSpace(scraped.Score))
        {
            return new ManualScoreConfirmResult { Success = false, Error = "Scraped score is empty." };
        }

        var aliasLookup = await _teamResolutionService.LoadAliasLookupAsync(cancellationToken);
        var orientation = ResolveOrientation(
            seedPrediction,
            scraped.HomeTeam,
            scraped.AwayTeam,
            scraped.League,
            aliasLookup,
            HintReviewMinSideScore,
            HintReviewSimilarityFloor);
        var appliedScore = orientation.IsFlipped ? ReverseScore(scraped.Score) : scraped.Score;
        var appliedHalfTimeScore = string.IsNullOrWhiteSpace(scraped.HalfTimeScore)
            ? null
            : (orientation.IsFlipped ? ReverseScore(scraped.HalfTimeScore) : scraped.HalfTimeScore);
        var aliasScrapedHome = orientation.IsFlipped ? scraped.AwayTeam : scraped.HomeTeam;
        var aliasScrapedAway = orientation.IsFlipped ? scraped.HomeTeam : scraped.AwayTeam;

        var fixtureKey = string.IsNullOrWhiteSpace(seedPrediction.FixtureKey)
            ? FixtureIdentityFactory.FromPrediction(seedPrediction).FixtureKey
            : seedPrediction.FixtureKey;
        var localDate = ResolveLocalDate(seedPrediction);

        var fixturePredictions = await _dbContext.Predictions
            .Where(prediction =>
                prediction.IsCurrentRevision &&
                prediction.MatchLocalDate == localDate &&
                (prediction.FixtureKey == fixtureKey ||
                 (prediction.HomeTeam == seedPrediction.HomeTeam &&
                  prediction.AwayTeam == seedPrediction.AwayTeam &&
                  prediction.League == seedPrediction.League)))
            .ToListAsync(cancellationToken);

        if (fixturePredictions.Count == 0)
        {
            fixturePredictions = [seedPrediction];
        }

        var fixtureForecasts = await _dbContext.ForecastObservations
            .Where(forecast =>
                forecast.IsCurrentRevision &&
                forecast.MatchLocalDate == localDate &&
                ((forecast.FixtureKey == fixtureKey && !string.IsNullOrWhiteSpace(fixtureKey)) ||
                 (forecast.HomeTeam == seedPrediction.HomeTeam &&
                  forecast.AwayTeam == seedPrediction.AwayTeam &&
                  forecast.League == seedPrediction.League)))
            .ToListAsync(cancellationToken);

        foreach (var prediction in fixturePredictions)
        {
            ApplyPredictionSettlement(prediction, appliedScore, appliedHalfTimeScore, scraped.BttsLabel, scraped.IsLive, scraped.SourceName, scraped.SourceEventId);
        }

        foreach (var forecast in fixtureForecasts)
        {
            ApplyForecastSettlement(forecast, appliedScore, appliedHalfTimeScore, scraped.BttsLabel, scraped.IsLive, scraped.SourceName, scraped.SourceEventId);
        }

        await _teamResolutionService.EnsureManualConfirmAliasesAsync(
            seedPrediction.HomeTeam,
            seedPrediction.AwayTeam,
            aliasScrapedHome,
            aliasScrapedAway,
            seedPrediction.League,
            cancellationToken);

        await _dbContext.SaveChangesAsync(cancellationToken);

        var nowUtc = DateTime.UtcNow;
        var updates = fixturePredictions
            .Select(prediction => new ManualScoreConfirmPredictionUpdate
            {
                PredictionId = prediction.Id,
                ScoreClass = PredictionScoreClassHelper.GetScoreClass(prediction, nowUtc),
                IsLive = PredictionScoreClassHelper.IsActuallyLive(prediction, nowUtc)
            })
            .ToList();

        _logger.LogInformation(
            "Manual score confirm: prediction {PredictionId} linked to {SourceName}#{SourceRowId} score {Score} (flipped={Flipped}); updated {Count} prediction(s).",
            request.PredictionId,
            scraped.SourceName,
            request.SourceRowId,
            appliedScore,
            orientation.IsFlipped,
            fixturePredictions.Count);

        return new ManualScoreConfirmResult
        {
            Success = true,
            ActualScore = appliedScore,
            IsLive = updates.Any(update => update.IsLive),
            UpdatedPredictionCount = fixturePredictions.Count,
            UpdatedPredictionIds = fixturePredictions.Select(prediction => prediction.Id).ToList(),
            Updates = updates
        };
    }

    private static (DateTime StartUtc, DateTime EndUtc, DateOnly MinDate, DateOnly MaxDate) BuildCandidateWindows(
        IReadOnlyList<Prediction> predictions)
    {
        var localDates = predictions
            .Select(ResolveLocalDate)
            .Where(date => date != default)
            .Distinct()
            .ToList();

        var minDate = localDates.Count == 0
            ? DateTimeProvider.GetLocalDate().AddDays(-2)
            : localDates.Min().AddDays(-1);
        var maxDate = localDates.Count == 0
            ? DateTimeProvider.GetLocalDate().AddDays(1)
            : localDates.Max().AddDays(1);

        var kickoffs = predictions
            .Where(prediction => prediction.MatchDateTime.HasValue)
            .Select(prediction => prediction.MatchDateTime!.Value)
            .ToList();

        DateTime startUtc;
        DateTime endUtc;
        if (kickoffs.Count > 0)
        {
            startUtc = kickoffs.Min().AddDays(-2);
            endUtc = kickoffs.Max().AddDays(2);
        }
        else
        {
            startUtc = DateTimeProvider.ConvertLocalToUtc(
                minDate.AddDays(-1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified));
            endUtc = DateTimeProvider.ConvertLocalToUtc(
                maxDate.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified));
        }

        return (startUtc, endUtc, minDate, maxDate);
    }

    private static ScoreCandidate ToCandidate(
        string sourceName,
        int sourceRowId,
        string? sourceEventId,
        string homeTeam,
        string awayTeam,
        string league,
        string score,
        bool isLive,
        DateOnly matchLocalDate,
        DateTime matchTime) =>
        new(sourceName, sourceRowId, sourceEventId, homeTeam, awayTeam, league, score, isLive, matchLocalDate, matchTime);

    private static ScoreNearMissHintSet FindHintCandidates(
        Prediction prediction,
        IReadOnlyList<ScoreCandidate> candidates,
        IReadOnlyDictionary<string, int> aliasLookup)
    {
        var scored = new List<(ScoreCandidate Candidate, double Similarity, bool IsFlipped, string RejectionHint)>();

        foreach (var candidate in candidates)
        {
            if (!IsWithinHintWindow(prediction, candidate))
            {
                continue;
            }

            var orientation = ResolveOrientation(
                prediction,
                candidate.HomeTeam,
                candidate.AwayTeam,
                candidate.League,
                aliasLookup,
                HintReviewMinSideScore,
                HintReviewSimilarityFloor);

            if (!orientation.Accepted)
            {
                continue;
            }

            scored.Add((candidate, orientation.Similarity, orientation.IsFlipped, orientation.RejectionHint));
        }

        var ranked = scored
            .OrderByDescending(item => item.Similarity)
            .ThenBy(item => item.IsFlipped)
            .ThenBy(item => item.Candidate.IsLive)
            .Take(MaxHintCandidates)
            .Select(item => new ScoreNearMissHint
            {
                PredictionId = prediction.Id,
                SourceName = item.Candidate.SourceName,
                SourceRowId = item.Candidate.SourceRowId,
                SourceEventId = item.Candidate.SourceEventId,
                ScrapedHomeTeam = item.Candidate.HomeTeam,
                ScrapedAwayTeam = item.Candidate.AwayTeam,
                ScrapedLeague = item.Candidate.League,
                Score = item.Candidate.Score,
                IsLive = item.Candidate.IsLive,
                IsFlipped = item.IsFlipped,
                Similarity = item.Similarity,
                RejectionHint = item.RejectionHint
            })
            .ToList();

        return new ScoreNearMissHintSet
        {
            PredictionId = prediction.Id,
            Candidates = ranked
        };
    }

    private static OrientationScore ResolveOrientation(
        Prediction prediction,
        string scrapedHome,
        string scrapedAway,
        string? scrapedLeague,
        IReadOnlyDictionary<string, int> aliasLookup,
        double minSideScore,
        double minSimilarity)
    {
        var normal = ScorePair(
            prediction.HomeTeam,
            prediction.AwayTeam,
            scrapedHome,
            scrapedAway,
            prediction.League,
            scrapedLeague,
            aliasLookup,
            flipped: false,
            minSideScore,
            minSimilarity);

        var flipped = ScorePair(
            prediction.HomeTeam,
            prediction.AwayTeam,
            scrapedAway,
            scrapedHome,
            prediction.League,
            scrapedLeague,
            aliasLookup,
            flipped: true,
            minSideScore,
            minSimilarity);

        if (!normal.Accepted && !flipped.Accepted)
        {
            return OrientationScore.Rejected;
        }

        if (normal.Accepted && flipped.Accepted)
        {
            if (flipped.Similarity > normal.Similarity + OrientationPreferenceEpsilon)
            {
                return flipped;
            }

            return normal;
        }

        return normal.Accepted ? normal : flipped;
    }

    private static OrientationScore ScorePair(
        string predictionHome,
        string predictionAway,
        string scrapedHome,
        string scrapedAway,
        string? predictionLeague,
        string? scrapedLeague,
        IReadOnlyDictionary<string, int> aliasLookup,
        bool flipped,
        double minSideScore,
        double minSimilarity)
    {
        var leagueScore = ScoreMatchingHelper.GetLeagueMatchScore(predictionLeague, scrapedLeague);
        if (leagueScore < HintMinLeagueScore)
        {
            return OrientationScore.Rejected;
        }

        var homeMatch = TeamAliasMatchHelper.GetHintTeamMatchResult(
            predictionHome,
            scrapedHome,
            predictionLeague,
            scrapedLeague,
            aliasLookup);
        var awayMatch = TeamAliasMatchHelper.GetHintTeamMatchResult(
            predictionAway,
            scrapedAway,
            predictionLeague,
            scrapedLeague,
            aliasLookup);

        if (homeMatch.HasQualifierMismatch || awayMatch.HasQualifierMismatch)
        {
            return OrientationScore.Rejected;
        }

        if (homeMatch.Score < minSideScore || awayMatch.Score < minSideScore)
        {
            return OrientationScore.Rejected;
        }

        var similarity = (homeMatch.Score + awayMatch.Score) / 2.0;
        if (similarity < minSimilarity)
        {
            return OrientationScore.Rejected;
        }

        var isReviewBand = homeMatch.Score < HintMinSideScore ||
                           awayMatch.Score < HintMinSideScore ||
                           similarity < HintSimilarityFloor;

        var rejectionHint = isReviewBand
            ? "ReviewBand"
            : !homeMatch.IsMatch || !awayMatch.IsMatch
                ? "NearMiss"
                : similarity < 0.84
                    ? "BelowFuzzyFloor"
                    : flipped
                        ? "FlippedOrientation"
                        : "AmbiguousOrNearMiss";

        return new OrientationScore(true, flipped, similarity, rejectionHint);
    }

    private static bool IsWithinHintWindow(Prediction prediction, ScoreCandidate candidate)
    {
        if (prediction.MatchDateTime.HasValue)
        {
            var hoursApart = Math.Abs((candidate.MatchTime - prediction.MatchDateTime.Value).TotalHours);
            if (hoursApart <= HintKickoffProximity.TotalHours)
            {
                return true;
            }
        }

        var targetDate = ResolveLocalDate(prediction);
        var candidateDate = candidate.MatchLocalDate != default
            ? candidate.MatchLocalDate
            : DateTimeProvider.ConvertUtcToLocalDate(candidate.MatchTime);

        if (targetDate != default && candidateDate != default)
        {
            return Math.Abs(candidateDate.DayNumber - targetDate.DayNumber) <= 1;
        }

        return false;
    }

    private static DateOnly ResolveStoredLocalDate(DateOnly matchLocalDate, DateTime matchTime)
    {
        if (matchLocalDate != default)
        {
            return matchLocalDate;
        }

        return DateTimeProvider.ConvertUtcToLocalDate(matchTime);
    }

    private async Task<ScrapedScoreRow?> LoadScrapedScoreAsync(
        string sourceName,
        int sourceRowId,
        CancellationToken cancellationToken)
    {
        if (string.Equals(sourceName, "FlashScore", StringComparison.OrdinalIgnoreCase))
        {
            var row = await _dbContext.MatchScores.FirstOrDefaultAsync(score => score.Id == sourceRowId, cancellationToken);
            return row is null
                ? null
                : new ScrapedScoreRow("FlashScore", row.HomeTeam, row.AwayTeam, row.League, row.Score, row.HalfTimeScore, row.BTTSLabel, row.IsLive, null);
        }

        if (string.Equals(sourceName, "AiScore", StringComparison.OrdinalIgnoreCase))
        {
            var row = await _dbContext.AiScoreMatchScores.FirstOrDefaultAsync(score => score.Id == sourceRowId, cancellationToken);
            return row is null
                ? null
                : new ScrapedScoreRow("AiScore", row.HomeTeam, row.AwayTeam, row.League, row.Score, row.HalfTimeScore, row.BTTSLabel, row.IsLive, row.SourceEventId);
        }

        if (string.Equals(sourceName, "SofaScore", StringComparison.OrdinalIgnoreCase))
        {
            var row = await _dbContext.SofaScoreMatchScores.FirstOrDefaultAsync(score => score.Id == sourceRowId, cancellationToken);
            if (row is null)
            {
                return null;
            }

            var score = string.IsNullOrWhiteSpace(row.DisplayedScore) ? row.Score : row.DisplayedScore;
            return new ScrapedScoreRow(
                "SofaScore",
                row.HomeTeam,
                row.AwayTeam,
                row.League,
                score,
                row.HalfTimeScore,
                row.BTTSLabel,
                row.IsLive,
                row.EventId?.ToString());
        }

        return null;
    }

    private static bool IsEligibleForHint(Prediction prediction)
    {
        var nowUtc = DateTime.UtcNow;
        if (prediction.MatchDateTime.HasValue)
        {
            return prediction.MatchDateTime.Value <= nowUtc + FutureFixtureSettlementTolerance;
        }

        var today = DateTimeProvider.GetLocalDate();
        var localDate = ResolveLocalDate(prediction);
        return localDate != default && localDate <= today;
    }

    private static DateOnly ResolveLocalDate(Prediction prediction)
    {
        if (prediction.MatchLocalDate != default)
        {
            return prediction.MatchLocalDate;
        }

        return DateTimeProvider.ParseLocalDateOrNull(prediction.Date) ?? default;
    }

    private static string ReverseScore(string score)
    {
        if (!TryParseScore(score, out var home, out var away))
        {
            return score;
        }

        var separator = score.Contains(':', StringComparison.Ordinal) ? ":" : "-";
        return $"{away}{separator}{home}";
    }

    private static void ApplyPredictionSettlement(
        Prediction prediction,
        string score,
        string? halfTimeScore,
        bool bttsLabel,
        bool isLive,
        string sourceName,
        string? sourceEventId)
    {
        var effectiveIsLive = DetermineEffectivePredictionIsLive(prediction, score, bttsLabel, isLive);
        prediction.ActualScore = score;
        if (!string.IsNullOrWhiteSpace(halfTimeScore))
        {
            prediction.HalfTimeScore = halfTimeScore;
        }
        else if (!effectiveIsLive && TryParseScore(score, out var ftH, out var ftA) && ftH == 0 && ftA == 0)
        {
            prediction.HalfTimeScore = "0:0";
        }
        prediction.IsLive = effectiveIsLive;
        prediction.SettledSourceName = sourceName;
        prediction.SettledSourceEventId = sourceEventId;
        prediction.ActualOutcome = effectiveIsLive
            ? null
            : DeterminePredictionActualOutcome(prediction.PredictionCategory, score, prediction.HalfTimeScore, bttsLabel);
    }

    private static void ApplyForecastSettlement(
        ForecastObservation forecast,
        string score,
        string? halfTimeScore,
        bool bttsLabel,
        bool isLive,
        string sourceName,
        string? sourceEventId)
    {
        var effectiveIsLive = DetermineEffectiveForecastIsLive(forecast, score, bttsLabel, isLive);
        forecast.ActualScore = score;
        if (!string.IsNullOrWhiteSpace(halfTimeScore))
        {
            forecast.HalfTimeScore = halfTimeScore;
        }
        else if (!effectiveIsLive && TryParseScore(score, out var ftH, out var ftA) && ftH == 0 && ftA == 0)
        {
            forecast.HalfTimeScore = "0:0";
        }
        forecast.IsLive = effectiveIsLive;
        forecast.SettledSourceName = sourceName;
        forecast.SettledSourceEventId = sourceEventId;

        if (effectiveIsLive)
        {
            forecast.IsSettled = false;
            forecast.OutcomeOccurred = null;
            forecast.ActualOutcome = null;
            forecast.SettledAt = null;
            return;
        }

        var outcomeOccurred = DetermineForecastOutcomeOccurred(
            forecast.Market,
            score,
            forecast.HalfTimeScore,
            bttsLabel,
            forecast.PredictedOutcome);

        if (forecast.Market == PredictionMarket.Over05HalfTime && !outcomeOccurred.HasValue)
        {
            // Never mark Over 0.5 HT settled when only a non-0:0 FT score is available.
            forecast.IsSettled = false;
            forecast.SettledAt = null;
            forecast.OutcomeOccurred = null;
            forecast.ActualOutcome = null;
            return;
        }

        forecast.IsSettled = true;
        forecast.SettledAt = DateTime.UtcNow;
        forecast.OutcomeOccurred = outcomeOccurred;
        forecast.ActualOutcome = DetermineForecastActualOutcome(forecast.Market, score, forecast.HalfTimeScore, bttsLabel, forecast.PredictedOutcome);
    }

    private static bool DetermineEffectivePredictionIsLive(
        Prediction prediction,
        string score,
        bool? bttsLabel,
        bool sourceIsLive)
    {
        if (!sourceIsLive)
        {
            return false;
        }

        return PredictionMarketExtensions.TryFromCategory(prediction.PredictionCategory, out var market) &&
               CanSettleMarketEarly(market, score, bttsLabel)
            ? false
            : sourceIsLive;
    }

    private static bool DetermineEffectiveForecastIsLive(
        ForecastObservation forecast,
        string score,
        bool? bttsLabel,
        bool sourceIsLive)
    {
        if (!sourceIsLive)
        {
            return false;
        }

        return CanSettleMarketEarly(forecast.Market, score, bttsLabel)
            ? false
            : sourceIsLive;
    }

    private static bool CanSettleMarketEarly(PredictionMarket market, string score, bool? bttsLabel)
    {
        return market switch
        {
            PredictionMarket.BothTeamsScore => HasBothTeamsScored(score, bttsLabel),
            PredictionMarket.Over25Goals => HasOver25BeenMet(score),
            PredictionMarket.Over15Goals => HasOver15BeenMet(score),
            _ => false
        };
    }

    private static bool HasBothTeamsScored(string score, bool? fallbackBttsLabel)
    {
        if (TryParseScore(score, out var homeGoals, out var awayGoals))
        {
            return homeGoals > 0 && awayGoals > 0;
        }

        return fallbackBttsLabel == true;
    }

    private static bool HasOver25BeenMet(string score) =>
        TryParseScore(score, out var homeGoals, out var awayGoals) && homeGoals + awayGoals > 2;

    private static bool HasOver15BeenMet(string score) =>
        TryParseScore(score, out var homeGoals, out var awayGoals) && homeGoals + awayGoals >= 2;

    private static string? DeterminePredictionActualOutcome(string predictionCategory, string score, string? halfTimeScore, bool? bttsLabel) =>
        predictionCategory switch
        {
            "BothTeamsScore" => DetermineBttsOutcome(score, bttsLabel),
            "Draw" => DetermineDrawOutcome(score),
            "Over2.5Goals" => DetermineOver25Outcome(score),
            "Under2.5Goals" => DetermineOver25Outcome(score),
            "Over1.5Goals" => DetermineOver15Outcome(score),
            "DoubleChance" => DetermineDoubleChanceOutcome(score),
            "Over0.5HT" => DetermineOver05HalfTimeOutcome(score, halfTimeScore),
            "StraightWin" => DetermineStraightWinOutcome(score),
            _ => null
        };

    private static string? DetermineOver05HalfTimeOutcome(string score, string? halfTimeScore)
    {
        if (TryParseScore(halfTimeScore, out var htH, out var htA))
        {
            return htH + htA >= 1 ? "Over 0.5 HT" : "Under 0.5 HT";
        }

        if (TryParseScore(score, out var ftH, out var ftA) && ftH == 0 && ftA == 0)
        {
            return "Under 0.5 HT";
        }

        return null;
    }

    private static bool? DetermineForecastOutcomeOccurred(
        PredictionMarket market,
        string score,
        string? halfTimeScore,
        bool bttsLabel,
        string? predictedOutcome = null) =>
        market switch
        {
            PredictionMarket.BothTeamsScore => ResolveBttsOutcomeOccurred(score, bttsLabel, predictedOutcome),
            PredictionMarket.Over25Goals => TryParseScore(score, out var ho, out var ao) ? ho + ao > 2 : null,
            PredictionMarket.Under25Goals => TryParseScore(score, out var hu, out var au) ? hu + au <= 2 : null,
            PredictionMarket.Draw => TryParseScore(score, out var hd, out var ad) ? hd == ad : null,
            PredictionMarket.HomeWin => TryParseScore(score, out var hw, out var aw) ? hw > aw : null,
            PredictionMarket.AwayWin => TryParseScore(score, out var ha, out var aa) ? aa > ha : null,
            PredictionMarket.StraightWin =>
                DetermineStraightWinOutcome(score) is "Home Win" or "Away Win",
            PredictionMarket.Over15Goals => TryParseScore(score, out var ho15, out var ao15) ? ho15 + ao15 >= 2 : null,
            PredictionMarket.DoubleChance => DetermineDoubleChanceOutcomeOccurred(score, predictedOutcome),
            PredictionMarket.Over05HalfTime => ResolveOver05HalfTimeOccurred(score, halfTimeScore),
            _ => null
        };

    private static bool ResolveBttsOutcomeOccurred(string score, bool bttsLabel, string? predictedOutcome)
    {
        var bttsYes = TryParseScore(score, out var h, out var a) ? h > 0 && a > 0 : bttsLabel;
        var norm = (predictedOutcome ?? string.Empty).Trim();
        var isNoBtts = norm.Equals("No BTTS", StringComparison.OrdinalIgnoreCase) ||
                       norm.Equals("BTTS No", StringComparison.OrdinalIgnoreCase) ||
                       norm.Equals("No", StringComparison.OrdinalIgnoreCase);
        return isNoBtts ? !bttsYes : bttsYes;
    }

    private static bool? ResolveOver05HalfTimeOccurred(string score, string? halfTimeScore)
    {
        if (TryParseScore(halfTimeScore, out var htH, out var htA))
        {
            return htH + htA >= 1;
        }

        if (TryParseScore(score, out var ftH, out var ftA) && ftH == 0 && ftA == 0)
        {
            return false;
        }

        return null;
    }

    private static bool? DetermineDoubleChanceOutcomeOccurred(string score, string? predictedOutcome)
    {
        if (TryParseScore(score, out var homeGoals, out var awayGoals))
        {
            var norm = (predictedOutcome ?? string.Empty).Trim().ToLowerInvariant();
            return norm switch
            {
                "1x" or "1/x" or "home or draw" or "home/draw" => homeGoals >= awayGoals,
                "x2" or "x/2" or "draw or away" or "draw/away" => awayGoals >= homeGoals,
                "12" or "1/2" or "home or away" or "home/away" => homeGoals != awayGoals,
                _ => homeGoals >= awayGoals
            };
        }
        return null;
    }

    private static string? DetermineForecastActualOutcome(
        PredictionMarket market,
        string score,
        string? halfTimeScore,
        bool bttsLabel,
        string? predictedOutcome = null) =>
        market switch
        {
            PredictionMarket.BothTeamsScore => DetermineBttsOutcome(score, bttsLabel),
            PredictionMarket.Over25Goals => DetermineOver25Outcome(score),
            PredictionMarket.Under25Goals => DetermineOver25Outcome(score),
            PredictionMarket.Draw => DetermineDrawOutcome(score),
            PredictionMarket.HomeWin => (DetermineForecastOutcomeOccurred(market, score, halfTimeScore, bttsLabel, predictedOutcome) ?? false) ? "Home Win" : "Not Home Win",
            PredictionMarket.AwayWin => (DetermineForecastOutcomeOccurred(market, score, halfTimeScore, bttsLabel, predictedOutcome) ?? false) ? "Away Win" : "Not Away Win",
            PredictionMarket.StraightWin => DetermineStraightWinOutcome(score),
            PredictionMarket.Over15Goals => DetermineOver15Outcome(score),
            PredictionMarket.DoubleChance => DetermineDoubleChanceOutcome(score),
            PredictionMarket.Over05HalfTime => DetermineOver05HalfTimeOutcome(score, halfTimeScore),
            _ => null
        };

    private static string DetermineBttsOutcome(string score, bool? fallbackBttsLabel)
    {
        if (TryParseScore(score, out var homeGoals, out var awayGoals))
        {
            return homeGoals > 0 && awayGoals > 0 ? "BTTS" : "No BTTS";
        }

        return fallbackBttsLabel switch
        {
            true => "BTTS",
            false => "No BTTS",
            null => "Unknown"
        };
    }

    private static string DetermineDrawOutcome(string score) =>
        TryParseScore(score, out var h, out var a) ? (h == a ? "Draw" : "Not Draw") : "Unknown";

    private static string DetermineOver25Outcome(string score) =>
        TryParseScore(score, out var h, out var a) ? (h + a > 2 ? "Over 2.5" : "Under 2.5") : "Unknown";

    private static string DetermineStraightWinOutcome(string score)
    {
        if (!TryParseScore(score, out var h, out var a))
        {
            return "Unknown";
        }

        if (h > a)
        {
            return "Home Win";
        }

        return h < a ? "Away Win" : "Draw";
    }

    private static string DetermineOver15Outcome(string score) =>
        TryParseScore(score, out var h, out var a) ? (h + a >= 2 ? "Over 1.5" : "Under 1.5") : "Unknown";

    private static string DetermineDoubleChanceOutcome(string score)
    {
        if (!TryParseScore(score, out var h, out var a)) return "Unknown";
        if (h > a) return "1X, 12";
        if (h == a) return "1X, X2";
        return "X2, 12";
    }

    private static bool TryParseScore(string? score, out int home, out int away)
    {
        home = away = 0;
        if (string.IsNullOrWhiteSpace(score))
        {
            return false;
        }

        var normalized = score.Replace("–", "-").Replace("—", "-").Trim();
        var parts = normalized.Contains(':')
            ? normalized.Split(':', StringSplitOptions.TrimEntries)
            : normalized.Split('-', StringSplitOptions.TrimEntries);

        return parts.Length == 2 &&
               int.TryParse(parts[0].Trim(), out home) &&
               int.TryParse(parts[1].Trim(), out away);
    }

    private sealed record ScoreCandidate(
        string SourceName,
        int SourceRowId,
        string? SourceEventId,
        string HomeTeam,
        string AwayTeam,
        string League,
        string Score,
        bool IsLive,
        DateOnly MatchLocalDate,
        DateTime MatchTime);

    private sealed record ScrapedScoreRow(
        string SourceName,
        string HomeTeam,
        string AwayTeam,
        string League,
        string Score,
        string? HalfTimeScore,
        bool BttsLabel,
        bool IsLive,
        string? SourceEventId);

    private readonly record struct OrientationScore(bool Accepted, bool IsFlipped, double Similarity, string RejectionHint)
    {
        public static OrientationScore Rejected => new(false, false, 0, string.Empty);
    }
}
