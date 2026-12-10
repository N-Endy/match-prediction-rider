using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Persistence;
using MatchPredictor.Infrastructure.Services.Llm;
using MatchPredictor.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatchPredictor.Infrastructure.Services;

public sealed class EditorialContentService : IEditorialContentService
{
    public const int MinRequiredWords = 550;
    public const int MinRequiredH2Headings = 3;
    public const int MinWeeklyRecapSettledCount = 15;
    public const int MinWeekendBriefingSignals = 5;
    public const string DefaultAuthorName = "Nelson Okafor";
    public const string DefaultAuthorRole = "Founder & Quantitative Developer, MatchPredictor";
    public const string WeeklyJournalCategory = "Weekly Data Journal";

    private static readonly string[] BannedGamblingPhrases =
    [
        "guaranteed win",
        "guaranteed profit",
        "sure banker",
        "100% sure",
        "free money",
        "stake now",
        "bet big",
        "fixed match",
        "cannot lose",
        "risk-free bet",
        "lock of the century",
        "easy money"
    ];

    private static readonly Regex MarkdownFenceRegex = new(
        @"^\s*```(?:html|xml)?\s*|\s*```\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DangerousTagBlockRegex = new(
        @"<(script|style|iframe|object|embed|form|svg)\b[^>]*>[\s\S]*?</\1>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DangerousSelfClosingTagRegex = new(
        @"<(script|style|iframe|object|embed|input|button)\b[^>]*/?>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InlineEventAttrRegex = new(
        @"\s+on[a-z]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JavascriptHrefRegex = new(
        @"(href|src)\s*=\s*([""'])\s*javascript:[^""']*\2",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled);

    private static readonly Regex H2HeadingRegex = new(
        @"<h2\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ApplicationDbContext _dbContext;
    private readonly IChatCompletionsClient _chatClient;
    private readonly ILogger<EditorialContentService> _logger;

    public EditorialContentService(
        ApplicationDbContext dbContext,
        IChatCompletionsClient chatClient,
        ILogger<EditorialContentService> logger)
    {
        _dbContext = dbContext;
        _chatClient = chatClient;
        _logger = logger;
    }

    public async Task<IReadOnlyList<EditorialArticle>> GetPublishedArticlesAsync(int limit = 50, CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 100);
        return await _dbContext.EditorialArticles
            .AsNoTracking()
            .Where(a => a.IsPublished)
            .OrderByDescending(a => a.PublishedAtUtc)
            .Take(safeLimit)
            .ToListAsync(ct);
    }

    public async Task<EditorialArticle?> GetPublishedBySlugAsync(string slug, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        var normalized = slug.Trim().ToLowerInvariant();
        return await _dbContext.EditorialArticles
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.IsPublished && a.Slug.ToLower() == normalized, ct);
    }

    public async Task<EditorialArticle?> GenerateWeeklyModelRecapAsync(CancellationToken ct = default)
    {
        var utcNow = DateTime.UtcNow;
        var slug = FormatIsoWeekSlug("weekly-model-review", utcNow);

        var existing = await _dbContext.EditorialArticles
            .FirstOrDefaultAsync(a => a.Slug == slug, ct);
        if (existing is not null)
        {
            _logger.LogInformation("Weekly Model Review {Slug} already exists; skipping duplicate generation.", slug);
            return existing;
        }

        var localToday = DateOnly.FromDateTime(DateTimeProvider.ConvertUtcToLocal(utcNow));
        var endDate = localToday.AddDays(-1);
        var startDate = endDate.AddDays(-6);

        var settled = await _dbContext.ForecastObservations
            .AsNoTracking()
            .Where(o =>
                o.IsCurrentRevision &&
                o.IsPublished &&
                o.IsSettled &&
                o.OutcomeOccurred != null &&
                o.MatchLocalDate >= startDate &&
                o.MatchLocalDate <= endDate)
            .ToListAsync(ct);

        var totalSettled = settled.Count;
        if (totalSettled < MinWeeklyRecapSettledCount)
        {
            _logger.LogInformation(
                "Skipping Weekly Model Review {Slug}: only {SettledCount} settled forecasts in window (minimum required: {MinRequired}).",
                slug,
                totalSettled,
                MinWeeklyRecapSettledCount);
            return null;
        }

        var totalHits = settled.Count(o => o.OutcomeOccurred == true);
        var overallHitRate = totalSettled > 0 ? Math.Round(totalHits * 100.0 / totalSettled, 1) : 0.0;
        var overallBrier = totalSettled > 0
            ? Math.Round(settled.Average(o => Math.Pow(o.CalibratedProbability - (o.OutcomeOccurred == true ? 1.0 : 0.0), 2)), 4)
            : 0.0;

        var marketStats = settled
            .GroupBy(o => o.Market)
            .Select(g =>
            {
                var count = g.Count();
                var hits = g.Count(x => x.OutcomeOccurred == true);
                var hitRate = Math.Round(hits * 100.0 / count, 1);
                var avgProb = Math.Round(g.Average(x => x.CalibratedProbability) * 100.0, 1);
                var brier = Math.Round(g.Average(x => Math.Pow(x.CalibratedProbability - (x.OutcomeOccurred == true ? 1.0 : 0.0), 2)), 4);
                return new MarketWeeklyStat(
                    FormatMarketLabel(g.Key),
                    count,
                    hits,
                    hitRate,
                    avgProb,
                    Math.Round(hitRate - avgProb, 1),
                    brier);
            })
            .OrderByDescending(m => m.SettledCount)
            .ToList();

        var leagueStats = settled
            .Where(o => !string.IsNullOrWhiteSpace(o.League))
            .GroupBy(o => o.League.Trim())
            .Where(g => g.Count() >= 3)
            .Select(g =>
            {
                var count = g.Count();
                var hits = g.Count(x => x.OutcomeOccurred == true);
                var hitRate = Math.Round(hits * 100.0 / count, 1);
                var avgProb = Math.Round(g.Average(x => x.CalibratedProbability) * 100.0, 1);
                var brier = Math.Round(g.Average(x => Math.Pow(x.CalibratedProbability - (x.OutcomeOccurred == true ? 1.0 : 0.0), 2)), 4);
                return new LeagueWeeklyStat(g.Key, count, hits, hitRate, avgProb, Math.Round(hitRate - avgProb, 1), brier);
            })
            .OrderByDescending(l => l.HitRatePct)
            .ThenBy(l => l.BrierScore)
            .ToList();

        var topLeagues = leagueStats.Take(5).ToList();
        var laggingLeagues = leagueStats
            .OrderBy(l => l.CalibrationDeltaPct)
            .ThenByDescending(l => l.BrierScore)
            .Take(3)
            .ToList();

        var bandStats = BuildConfidenceBandStats(settled);

        var snapshotObj = new
        {
            windowStart = startDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            windowEnd = endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            totalSettled,
            totalHits,
            overallHitRatePct = overallHitRate,
            overallBrierScore = overallBrier,
            markets = marketStats,
            topLeagues,
            laggingLeagues,
            confidenceBands = bandStats
        };

        var snapshotJson = JsonSerializer.Serialize(snapshotObj);
        var marketTableHtml = BuildWeeklyMarketTableHtml(marketStats);
        var leagueTableHtml = BuildWeeklyLeagueTableHtml(topLeagues);

        var dateRangeLabel = $"{startDate:dd MMM} – {endDate:dd MMM yyyy}";
        var title = totalSettled > 0
            ? $"Weekly Model Ledger & Calibration Review ({dateRangeLabel}): {totalSettled} Settled Forecasts Audited"
            : $"Weekly Model Ledger & Calibration Review ({dateRangeLabel}): Methodology & Calibration Check";

        var summary = totalSettled > 0
            ? $"Auditing {totalSettled} settled football forecasts ({overallHitRate:0.0}% realized hit rate, {overallBrier:0.0000} Brier score) across {marketStats.Count} active markets and top domestic leagues."
            : $"Weekly quantitative calibration check covering MatchPredictor's probability pipeline, Brier score monitoring, and market gating across {dateRangeLabel}.";

        string candidateHtml = await TryGenerateGroundedNarrativeAsync(
            articleKind: "WeeklyRecap",
            title: title,
            snapshotJson: snapshotJson,
            deterministicTableHtml: marketTableHtml + leagueTableHtml,
            hasPrimaryData: totalSettled > 0,
            ct: ct)
            ?? BuildDeterministicWeeklyRecapHtml(
                dateRangeLabel,
                totalSettled,
                totalHits,
                overallHitRate,
                overallBrier,
                marketStats,
                topLeagues,
                laggingLeagues,
                bandStats,
                marketTableHtml,
                leagueTableHtml);

        if (!ValidateEditorialHtml(candidateHtml, out var finalHtml, out var wordCount, out var validationError))
        {
            _logger.LogWarning(
                "Skipping Weekly Model Review {Slug}: final HTML failed editorial validation ({Reason}).",
                slug,
                validationError);
            return null;
        }

        var readingMinutes = Math.Max(4, (int)Math.Ceiling(wordCount / 200.0));

        var article = new EditorialArticle
        {
            Slug = slug,
            Title = title,
            Category = WeeklyJournalCategory,
            ArticleKind = "WeeklyRecap",
            Summary = summary,
            ContentHtml = finalHtml,
            AuthorName = DefaultAuthorName,
            AuthorRole = DefaultAuthorRole,
            ReadingTime = $"{readingMinutes} min read",
            WordCount = wordCount,
            DataSnapshotJson = snapshotJson,
            IsPublished = true,
            PublishedAtUtc = utcNow,
            UpdatedAtUtc = utcNow
        };

        _dbContext.EditorialArticles.Add(article);
        await _dbContext.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Published Weekly Model Review {Slug} ({WordCount} words, {SettledCount} settled observations).",
            article.Slug,
            article.WordCount,
            totalSettled);

        return article;
    }

    public async Task<EditorialArticle?> GenerateWeekendStatisticalBriefingAsync(CancellationToken ct = default)
    {
        var utcNow = DateTime.UtcNow;
        var slug = FormatIsoWeekSlug("weekend-statistical-briefing", utcNow);

        var existing = await _dbContext.EditorialArticles
            .FirstOrDefaultAsync(a => a.Slug == slug, ct);
        if (existing is not null)
        {
            _logger.LogInformation("Weekend Statistical Briefing {Slug} already exists; skipping duplicate generation.", slug);
            return existing;
        }

        var localToday = DateOnly.FromDateTime(DateTimeProvider.ConvertUtcToLocal(utcNow));
        var endDate = localToday.AddDays(2);

        var upcomingPredictions = await _dbContext.Predictions
            .AsNoTracking()
            .Where(p =>
                p.IsCurrentRevision &&
                p.WasPublished &&
                p.MatchLocalDate >= localToday &&
                p.MatchLocalDate <= endDate)
            .OrderByDescending(p => p.ConfidenceScore)
            .ToListAsync(ct);

        if (upcomingPredictions.Count < MinWeekendBriefingSignals)
        {
            _logger.LogInformation(
                "Skipping Weekend Statistical Briefing {Slug}: only {SignalCount} published signals in window (minimum required: {MinRequired}).",
                slug,
                upcomingPredictions.Count,
                MinWeekendBriefingSignals);
            return null;
        }

        var fixtureCount = upcomingPredictions
            .Select(p => string.IsNullOrWhiteSpace(p.FixtureKey) ? $"{p.HomeTeam}|{p.AwayTeam}|{p.MatchLocalDate}" : p.FixtureKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        var categoryCounts = upcomingPredictions
            .GroupBy(p => p.PredictionCategory)
            .Select(g => new SlateCategoryStat(
                g.Key,
                g.Count(),
                Math.Round((double)g.Average(x => x.ConfidenceScore ?? 0m) * 100.0, 1)))
            .OrderByDescending(c => c.SignalCount)
            .ToList();

        var topLeagues = upcomingPredictions
            .Where(p => !string.IsNullOrWhiteSpace(p.League))
            .GroupBy(p => p.League.Trim())
            .Select(g => new SlateLeagueStat(g.Key, g.Count()))
            .OrderByDescending(l => l.SignalCount)
            .Take(6)
            .ToList();

        var standoutFixtures = upcomingPredictions
            .GroupBy(p => string.IsNullOrWhiteSpace(p.FixtureKey) ? $"{p.HomeTeam}|{p.AwayTeam}" : p.FixtureKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.ConfidenceScore ?? 0m).First())
            .OrderByDescending(x => x.ConfidenceScore ?? 0m)
            .Take(8)
            .Select(p => new SlateStandoutFixture(
                p.League,
                $"{p.HomeTeam} vs {p.AwayTeam}",
                p.MatchLocalDate.ToString("dd MMM", CultureInfo.InvariantCulture),
                p.PredictionCategory,
                p.PredictedOutcome,
                Math.Round((double)(p.ConfidenceScore ?? 0m) * 100.0, 1)))
            .ToList();

        var snapshotObj = new
        {
            windowStart = localToday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            windowEnd = endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            uniqueFixtureCount = fixtureCount,
            totalPublishedSignals = upcomingPredictions.Count,
            categories = categoryCounts,
            topLeagues,
            standoutFixtures
        };

        var snapshotJson = JsonSerializer.Serialize(snapshotObj);
        var standoutTableHtml = BuildWeekendStandoutTableHtml(standoutFixtures);
        var categoryTableHtml = BuildWeekendCategoryTableHtml(categoryCounts);

        var dateRangeLabel = $"{localToday:dd MMM} – {endDate:dd MMM yyyy}";
        var title = upcomingPredictions.Count > 0
            ? $"Weekend Matchday Statistical Briefing ({dateRangeLabel}): {fixtureCount} Fixtures & Tempo Signals"
            : $"Weekend Matchday Statistical Briefing ({dateRangeLabel}): Pre-Slate Analytical Framework";

        var summary = upcomingPredictions.Count > 0
            ? $"Quantitative preview of {fixtureCount} upcoming fixtures ({upcomingPredictions.Count} threshold-gated model signals) highlighting league tempo, probability concentrations, and key statistical matchups."
            : $"Pre-slate quantitative football briefing outlining MatchPredictor's weekend fixture modeling workflow, league tempo dynamics, and calibration gates for {dateRangeLabel}.";

        string candidateHtml = await TryGenerateGroundedNarrativeAsync(
            articleKind: "WeekendBriefing",
            title: title,
            snapshotJson: snapshotJson,
            deterministicTableHtml: standoutTableHtml + categoryTableHtml,
            hasPrimaryData: upcomingPredictions.Count > 0,
            ct: ct)
            ?? BuildDeterministicWeekendBriefingHtml(
                dateRangeLabel,
                fixtureCount,
                upcomingPredictions.Count,
                categoryCounts,
                topLeagues,
                standoutFixtures,
                standoutTableHtml,
                categoryTableHtml);

        if (!ValidateEditorialHtml(candidateHtml, out var finalHtml, out var wordCount, out var validationError))
        {
            _logger.LogWarning(
                "Skipping Weekend Statistical Briefing {Slug}: final HTML failed editorial validation ({Reason}).",
                slug,
                validationError);
            return null;
        }

        var readingMinutes = Math.Max(4, (int)Math.Ceiling(wordCount / 200.0));

        var article = new EditorialArticle
        {
            Slug = slug,
            Title = title,
            Category = WeeklyJournalCategory,
            ArticleKind = "WeekendBriefing",
            Summary = summary,
            ContentHtml = finalHtml,
            AuthorName = DefaultAuthorName,
            AuthorRole = DefaultAuthorRole,
            ReadingTime = $"{readingMinutes} min read",
            WordCount = wordCount,
            DataSnapshotJson = snapshotJson,
            IsPublished = true,
            PublishedAtUtc = utcNow,
            UpdatedAtUtc = utcNow
        };

        _dbContext.EditorialArticles.Add(article);
        await _dbContext.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Published Weekend Statistical Briefing {Slug} ({WordCount} words, {FixtureCount} fixtures).",
            article.Slug,
            article.WordCount,
            fixtureCount);

        return article;
    }

    public static string FormatIsoWeekSlug(string prefix, DateTime utcDateTime)
    {
        var isoYear = ISOWeek.GetYear(utcDateTime);
        var isoWeek = ISOWeek.GetWeekOfYear(utcDateTime);
        return $"{prefix}-{isoYear}-w{isoWeek:00}";
    }

    public static string SanitizeArticleHtml(string rawHtml)
    {
        if (string.IsNullOrWhiteSpace(rawHtml))
        {
            return string.Empty;
        }

        var cleaned = MarkdownFenceRegex.Replace(rawHtml.Trim(), string.Empty);
        cleaned = DangerousTagBlockRegex.Replace(cleaned, string.Empty);
        cleaned = DangerousSelfClosingTagRegex.Replace(cleaned, string.Empty);
        cleaned = InlineEventAttrRegex.Replace(cleaned, string.Empty);
        cleaned = JavascriptHrefRegex.Replace(cleaned, "$1=$2#$2");
        return cleaned.Trim();
    }

    public static int CountWords(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return 0;
        }

        var plain = WebUtility.HtmlDecode(HtmlTagRegex.Replace(html, " "));
        return plain.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
    }

    public static bool ContainsBannedGamblingPhrases(string html, out string? matchedPhrase)
    {
        matchedPhrase = null;
        if (string.IsNullOrWhiteSpace(html))
        {
            return false;
        }

        var plain = WebUtility.HtmlDecode(HtmlTagRegex.Replace(html, " "));
        foreach (var phrase in BannedGamblingPhrases)
        {
            if (plain.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            {
                matchedPhrase = phrase;
                return true;
            }
        }

        return false;
    }

    public static bool ValidateEditorialHtml(
        string rawHtml,
        out string sanitizedHtml,
        out int wordCount,
        out string? failureReason)
    {
        sanitizedHtml = SanitizeArticleHtml(rawHtml);
        wordCount = CountWords(sanitizedHtml);

        if (wordCount < MinRequiredWords)
        {
            failureReason = $"Word count {wordCount} is below minimum required {MinRequiredWords}.";
            return false;
        }

        var headingCount = H2HeadingRegex.Matches(sanitizedHtml).Count;
        if (headingCount < MinRequiredH2Headings)
        {
            failureReason = $"Heading count {headingCount} is below minimum required {MinRequiredH2Headings} <h2> sections.";
            return false;
        }

        if (ContainsBannedGamblingPhrases(sanitizedHtml, out var phrase))
        {
            failureReason = $"Contains disallowed gambling hype phrase: '{phrase}'.";
            return false;
        }

        failureReason = null;
        return true;
    }

    private async Task<string?> TryGenerateGroundedNarrativeAsync(
        string articleKind,
        string title,
        string snapshotJson,
        string deterministicTableHtml,
        bool hasPrimaryData,
        CancellationToken ct)
    {
        if (!_chatClient.IsConfigured || !hasPrimaryData)
        {
            return null;
        }

        var systemPrompt = """
            You are Nelson Okafor, Founder and Quantitative Developer at MatchPredictor (matchpredictor.dev), writing an objective, publication-grade football data journalism article.

            STRICT RULES:
            1. Output CLEAN semantic HTML body fragments ONLY using <h2>, <h3>, <p>, <ul>, <ol>, <li>, <strong>, <em>, and <div class="mp-article-callout"><p>...</p></div>. Do NOT include <html>, <head>, <body>, <h1>, <script>, <style>, <table>, or markdown fences.
            2. Ground EVERY statistic strictly in the provided JSON data snapshot. NEVER invent match scores, teams, leagues, percentages, or Brier scores not present in the JSON.
            3. Write between 750 and 1,050 words with 4 clear <h2> sections explaining what the numbers show, where model calibration held or drifted, why variance happens, and what researchers should monitor next.
            4. Editorial tone: calm, transparent quantitative journalism (like FiveThirtyEight or The Analyst). NEVER use gambling hype, promotional calls-to-action, or phrases like "guaranteed win", "sure banker", "stake now", "free money", or "easy money".
            5. Include an honest note that football probabilities are statistical estimates subject to variance and that full settled results are audited publicly on /results.
            """;

        var userPrompt = $"""
            Article Kind: {articleKind}
            Title: {title}

            Verified Proprietary PostgreSQL Data Snapshot (JSON):
            {snapshotJson}

            Write the complete HTML body sections now. We will insert the verified HTML data tables automatically after your first <h2> section.
            """;

        try
        {
            var result = await _chatClient.CompleteAsync(
                new ChatCompletionsRequest
                {
                    Messages =
                    [
                        new ChatCompletionsMessage { Role = "system", Content = systemPrompt },
                        new ChatCompletionsMessage { Role = "user", Content = userPrompt }
                    ],
                    Temperature = 0.35,
                    MaxTokens = 2200,
                    TimeoutSeconds = 35
                },
                ct);

            if (!result.Success || string.IsNullOrWhiteSpace(result.Content))
            {
                _logger.LogWarning("LLM editorial generation unsuccessful for {ArticleKind}; using deterministic builder.", articleKind);
                return null;
            }

            var mergedHtml = InsertTablesAfterFirstSection(SanitizeArticleHtml(result.Content), deterministicTableHtml);
            if (!ValidateEditorialHtml(mergedHtml, out var validatedHtml, out _, out var failureReason))
            {
                _logger.LogWarning(
                    "LLM editorial output failed validation for {ArticleKind} ({Reason}); falling back to deterministic builder.",
                    articleKind,
                    failureReason);
                return null;
            }

            return validatedHtml;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "LLM editorial generation threw exception for {ArticleKind}; falling back to deterministic builder.", articleKind);
            return null;
        }
    }

    private static string InsertTablesAfterFirstSection(string narrativeHtml, string tablesHtml)
    {
        if (string.IsNullOrWhiteSpace(tablesHtml))
        {
            return narrativeHtml;
        }

        var matches = H2HeadingRegex.Matches(narrativeHtml);
        if (matches.Count >= 2)
        {
            var secondH2Index = matches[1].Index;
            return narrativeHtml.Insert(secondH2Index, "\n" + tablesHtml + "\n");
        }

        return narrativeHtml + "\n" + tablesHtml;
    }

    private static List<ConfidenceBandStat> BuildConfidenceBandStats(IReadOnlyList<ForecastObservation> settled)
    {
        var bands = new (string Label, double Min, double Max)[]
        {
            ("55% – 64%", 0.55, 0.65),
            ("65% – 74%", 0.65, 0.75),
            ("75% – 84%", 0.75, 0.85),
            ("85%+", 0.85, 1.01)
        };

        var result = new List<ConfidenceBandStat>();
        foreach (var (label, min, max) in bands)
        {
            var bucket = settled.Where(o => o.CalibratedProbability >= min && o.CalibratedProbability < max).ToList();
            if (bucket.Count == 0)
            {
                continue;
            }

            var hits = bucket.Count(o => o.OutcomeOccurred == true);
            result.Add(new ConfidenceBandStat(
                label,
                bucket.Count,
                hits,
                Math.Round(hits * 100.0 / bucket.Count, 1),
                Math.Round(bucket.Average(o => o.CalibratedProbability) * 100.0, 1)));
        }

        return result;
    }

    private static string BuildWeeklyMarketTableHtml(IReadOnlyList<MarketWeeklyStat> markets)
    {
        if (markets.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("<div class=\"mp-editorial-table-wrap\">");
        sb.AppendLine("<table class=\"mp-editorial-table\">");
        sb.AppendLine("<thead><tr><th>Market</th><th>Settled</th><th>Hits</th><th>Realized Hit Rate</th><th>Avg Model Prob.</th><th>Calibration Delta</th><th>Brier Score</th></tr></thead>");
        sb.AppendLine("<tbody>");
        foreach (var m in markets)
        {
            var deltaSign = m.CalibrationDeltaPct >= 0 ? "+" : string.Empty;
            sb.AppendLine(
                $"<tr><td><strong>{WebUtility.HtmlEncode(m.Market)}</strong></td>" +
                $"<td>{m.SettledCount}</td>" +
                $"<td>{m.Hits}</td>" +
                $"<td>{m.HitRatePct:0.0}%</td>" +
                $"<td>{m.AvgPredictedPct:0.0}%</td>" +
                $"<td>{deltaSign}{m.CalibrationDeltaPct:0.0} pp</td>" +
                $"<td>{m.BrierScore:0.0000}</td></tr>");
        }

        sb.AppendLine("</tbody></table></div>");
        return sb.ToString();
    }

    private static string BuildWeeklyLeagueTableHtml(IReadOnlyList<LeagueWeeklyStat> leagues)
    {
        if (leagues.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("<div class=\"mp-editorial-table-wrap\">");
        sb.AppendLine("<table class=\"mp-editorial-table\">");
        sb.AppendLine("<thead><tr><th>League (n &ge; 3)</th><th>Settled</th><th>Realized Hit Rate</th><th>Avg Model Prob.</th><th>Brier Score</th></tr></thead>");
        sb.AppendLine("<tbody>");
        foreach (var l in leagues)
        {
            sb.AppendLine(
                $"<tr><td><strong>{WebUtility.HtmlEncode(l.League)}</strong></td>" +
                $"<td>{l.SettledCount}</td>" +
                $"<td>{l.HitRatePct:0.0}%</td>" +
                $"<td>{l.AvgPredictedPct:0.0}%</td>" +
                $"<td>{l.BrierScore:0.0000}</td></tr>");
        }

        sb.AppendLine("</tbody></table></div>");
        return sb.ToString();
    }

    private static string BuildWeekendStandoutTableHtml(IReadOnlyList<SlateStandoutFixture> fixtures)
    {
        if (fixtures.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("<div class=\"mp-editorial-table-wrap\">");
        sb.AppendLine("<table class=\"mp-editorial-table\">");
        sb.AppendLine("<thead><tr><th>Date</th><th>League</th><th>Fixture</th><th>Market</th><th>Model Signal</th><th>Calibrated Prob.</th></tr></thead>");
        sb.AppendLine("<tbody>");
        foreach (var f in fixtures)
        {
            sb.AppendLine(
                $"<tr><td>{WebUtility.HtmlEncode(f.DateLabel)}</td>" +
                $"<td>{WebUtility.HtmlEncode(f.League)}</td>" +
                $"<td><strong>{WebUtility.HtmlEncode(f.Fixture)}</strong></td>" +
                $"<td>{WebUtility.HtmlEncode(f.Market)}</td>" +
                $"<td>{WebUtility.HtmlEncode(f.PredictedOutcome)}</td>" +
                $"<td>{f.CalibratedPct:0.0}%</td></tr>");
        }

        sb.AppendLine("</tbody></table></div>");
        return sb.ToString();
    }

    private static string BuildWeekendCategoryTableHtml(IReadOnlyList<SlateCategoryStat> categories)
    {
        if (categories.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine("<div class=\"mp-editorial-table-wrap\">");
        sb.AppendLine("<table class=\"mp-editorial-table\">");
        sb.AppendLine("<thead><tr><th>Market Category</th><th>Published Signals</th><th>Average Calibrated Probability</th></tr></thead>");
        sb.AppendLine("<tbody>");
        foreach (var c in categories)
        {
            sb.AppendLine(
                $"<tr><td><strong>{WebUtility.HtmlEncode(c.Category)}</strong></td>" +
                $"<td>{c.SignalCount}</td>" +
                $"<td>{c.AvgConfidencePct:0.0}%</td></tr>");
        }

        sb.AppendLine("</tbody></table></div>");
        return sb.ToString();
    }

    private static string BuildDeterministicWeeklyRecapHtml(
        string dateRangeLabel,
        int totalSettled,
        int totalHits,
        double overallHitRate,
        double overallBrier,
        IReadOnlyList<MarketWeeklyStat> markets,
        IReadOnlyList<LeagueWeeklyStat> topLeagues,
        IReadOnlyList<LeagueWeeklyStat> laggingLeagues,
        IReadOnlyList<ConfidenceBandStat> bands,
        string marketTableHtml,
        string leagueTableHtml)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<h2>1. Executive Summary of the Seven-Day Settled Ledger</h2>");
        if (totalSettled > 0)
        {
            var p = overallHitRate / 100.0;
            var marginOfErrorPct = Math.Round(1.96 * Math.Sqrt(Math.Max(0.0, p * (1.0 - p)) / totalSettled) * 100.0, 1);
            sb.AppendLine(
                $"<p>Between <strong>{WebUtility.HtmlEncode(dateRangeLabel)}</strong>, MatchPredictor reconciled <strong>{totalSettled}</strong> published football forecasts against official full-time match results. Across all active markets, the platform recorded <strong>{totalHits}</strong> realized hits (<strong>{overallHitRate:0.0}%</strong> overall hit rate, 95% binomial sampling interval &plusmn;{marginOfErrorPct:0.0} percentage points) at a combined Brier score of <strong>{overallBrier:0.0000}</strong>.</p>");
            sb.AppendLine(
                "<p>Understanding that sampling interval is essential whenever reviewing a single seven-day ledger. Even a perfectly calibrated forecasting engine experiences noticeable week-to-week fluctuation on samples under a few hundred fixtures. For that reason, we evaluate model health along three complementary axes: calibration reliability (how closely average forecast probabilities track realized hit rates), Brier resolution (how sharply the model separates high-probability matches from coin-flip fixtures), and long-horizon stability across domestic league tiers.</p>");
        }
        else
        {
            sb.AppendLine(
                $"<p>During the review window covering <strong>{WebUtility.HtmlEncode(dateRangeLabel)}</strong>, MatchPredictor continued automated calibration monitoring, closing-line capture, and threshold governance across our eight analytical football markets while awaiting additional settled observations to clear minimum sample sizes.</p>");
        }

        sb.AppendLine(
            "<p>At MatchPredictor, we publish weekly quantitative audits for a simple reason: raw hit rates without probability calibration obscure whether a forecasting system is genuinely well-tuned or merely riding short-term variance. Every forecast that clears our daily publication gate is logged prior to kickoff and scored strictly against settled full-time and half-time match outcomes on our public <a href=\"/results\">Results Ledger</a>.</p>");

        sb.AppendLine("<h2>2. Market-by-Market Calibration &amp; Brier Score Breakdown</h2>");
        if (!string.IsNullOrEmpty(marketTableHtml))
        {
            sb.AppendLine(marketTableHtml);
            var sharpestMarket = markets.OrderBy(m => m.BrierScore).First();
            var widestVolume = markets.OrderByDescending(m => m.SettledCount).First();
            sb.AppendLine(
                $"<p>Across the seven-day sample, <strong>{WebUtility.HtmlEncode(widestVolume.Market)}</strong> generated the largest volume of threshold-gated observations ({widestVolume.SettledCount} settled fixtures at {widestVolume.HitRatePct:0.0}% realized accuracy versus an average predicted probability of {widestVolume.AvgPredictedPct:0.0}%). On pure probabilistic sharpness, <strong>{WebUtility.HtmlEncode(sharpestMarket.Market)}</strong> posted the lowest Brier error at <strong>{sharpestMarket.BrierScore:0.0000}</strong>.</p>");
        }
        else
        {
            sb.AppendLine(
                "<p>Each of our eight football markets—Both Teams to Score, Straight Win, Over 1.5, Over 0.5 Half-Time, Over 2.5, Under 2.5, Double Chance, and Draw—operates under independent isotonic or beta calibration layers. Markets with insufficient recent settled volume remain tightly gated or in shadow validation until out-of-sample holdout Brier checks confirm positive calibration stability.</p>");
        }

        sb.AppendLine(
            "<div class=\"mp-article-callout\"><p><strong>How to read the Calibration Delta:</strong> A delta close to 0.0 percentage points indicates that stated probabilities closely match empirical frequency. Positive deltas indicate conservative (underconfident) probabilities during the week; negative deltas flag markets where realized outcomes trailed expectations and warrant closer inspection in our nightly error attribution job.</p></div>");

        sb.AppendLine("<h2>3. League-Level Variance &amp; Confidence Band Reliability</h2>");
        if (!string.IsNullOrEmpty(leagueTableHtml))
        {
            sb.AppendLine(leagueTableHtml);
        }

        if (laggingLeagues.Count > 0)
        {
            var lagSummary = string.Join(
                ", ",
                laggingLeagues.Select(l => $"{WebUtility.HtmlEncode(l.League)} ({l.HitRatePct:0.0}% on n={l.SettledCount})"));
            sb.AppendLine(
                $"<p>League-specific variance remains a defining feature of football analytics. While top-performing competitions aligned closely with our Dixon-Coles and market-consensus blend, tighter calibration deltas appeared in {lagSummary}. Because single-week samples carry wide binomial standard errors, MatchPredictor never overreacts to a handful of matches; our automated cold-pocket diagnostics require sustained multi-week sample thresholds before adjusting league gates.</p>");
        }
        else
        {
            sb.AppendLine(
                "<p>Across domestic European and international competitions, scoring tempo and draw clustering fluctuate noticeably with midweek fixture congestion, travel recovery windows, and winter pitch conditions. Normalizing attack and defense intensities by league tier prevents high-tempo competitions such as the Bundesliga from distorting baseline expectations in tighter defensive divisions such as La Liga or Serie A.</p>");
        }

        if (bands.Count > 0)
        {
            sb.AppendLine("<ul>");
            foreach (var band in bands)
            {
                sb.AppendLine(
                    $"<li><strong>{WebUtility.HtmlEncode(band.BandLabel)} confidence band:</strong> {band.Hits}/{band.SettledCount} realized ({band.HitRatePct:0.0}% actual vs {band.AvgPredictedPct:0.0}% mean forecast probability).</li>");
            }

            sb.AppendLine("</ul>");
        }

        sb.AppendLine("<h2>4. Methodology Governance &amp; Focus for the Week Ahead</h2>");
        sb.AppendLine(
            "<p>Every night after matches settle, MatchPredictor executes three automated self-awareness pipelines: chronological LightGBM challenger retraining with strict zero-harm holdout gates, feature-drift monitoring against recent market quotes, and per-market error attribution. If a challenger model fails to reduce out-of-sample Brier error relative to our Dixon-Coles and Shin-devigged consensus baseline, its live blend weight stays strictly at zero.</p>");
        sb.AppendLine(
            "<p>This separation between live publication and offline challenger evaluation is deliberate. Short-term football results contain substantial binomial variance—a single red card, deflected shot, or penalty decision can swing any 90-minute match—so evaluating calibration strictly across rolling multi-week Brier scores and Closing Line Value prevents overreacting to noisy single-weekend streaks. When a genuine regime shift appears across a statistically valid sample, threshold updates and disagreement shrinkage profiles adapt automatically during the overnight cycle.</p>");
        sb.AppendLine(
            "<p>Readers interested in the underlying mathematics behind these weekly numbers can explore our evergreen primers on <a href=\"/guides/probability-calibration-and-brier-score-explained\">Probability Calibration &amp; Brier Scores</a> and <a href=\"/guides/cold-pockets-error-attribution-and-model-recalibration\">Error Attribution &amp; Cold Pockets</a>. As always, all probabilities published on MatchPredictor are statistical estimates subject to match-level variance and are provided strictly for 18+ informational and analytical research.</p>");

        return sb.ToString();
    }

    private static string BuildDeterministicWeekendBriefingHtml(
        string dateRangeLabel,
        int fixtureCount,
        int totalSignals,
        IReadOnlyList<SlateCategoryStat> categories,
        IReadOnlyList<SlateLeagueStat> topLeagues,
        IReadOnlyList<SlateStandoutFixture> standouts,
        string standoutTableHtml,
        string categoryTableHtml)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<h2>1. Quantitative Overview of the Upcoming Slate</h2>");
        if (totalSignals > 0)
        {
            sb.AppendLine(
                $"<p>For the matchday window covering <strong>{WebUtility.HtmlEncode(dateRangeLabel)}</strong>, MatchPredictor's morning and midday modeling runs have cleared <strong>{totalSignals}</strong> threshold-gated probability signals across <strong>{fixtureCount}</strong> distinct fixtures. Every fixture on the slate passes through Shin margin removal, bivariate Poisson and Dixon-Coles goal matrix projection, and chronological ML calibration before entering our public market cards.</p>");
        }
        else
        {
            sb.AppendLine(
                $"<p>Heading into the matchday window of <strong>{WebUtility.HtmlEncode(dateRangeLabel)}</strong>, MatchPredictor's automated data pipelines continuously ingest updated fixture schedules, rolling team attack and defense ratings, and de-vigged consensus probabilities. Fixtures only publish to our daily cards once both statistical separation and market-specific confidence thresholds are satisfied.</p>");
        }

        sb.AppendLine(
            "<p>Rather than publishing picks on every fixture regardless of uncertainty, our quantitative pipeline treats silence as a feature: matches with narrow probability margins, extreme model-versus-market disagreement, or unstable league variance are automatically held back until late lineup refreshes or closing-line convergence clarify the picture.</p>");

        sb.AppendLine("<h2>2. Key Statistical Standouts &amp; Market Distribution</h2>");
        if (!string.IsNullOrEmpty(standoutTableHtml))
        {
            sb.AppendLine(standoutTableHtml);
        }

        if (!string.IsNullOrEmpty(categoryTableHtml))
        {
            sb.AppendLine(categoryTableHtml);
        }

        if (categories.Count > 0)
        {
            var topCat = categories[0];
            sb.AppendLine(
                $"<p>Across the current slate, <strong>{WebUtility.HtmlEncode(topCat.Category)}</strong> leads in qualifying signal density with <strong>{topCat.SignalCount}</strong> cleared matchups averaging <strong>{topCat.AvgConfidencePct:0.0}%</strong> calibrated probability. Comparing signal volume across totals markets (Over 1.5, Over 2.5, Under 2.5) against 1X2 markets (Straight Win, Double Chance, Draw) helps illustrate whether the upcoming weekend skews toward open transitional football or compact tactical encounters.</p>");
        }
        else
        {
            sb.AppendLine(
                "<p>Across typical European weekend slates, totals markets (Over 1.5 Goals and Over 2.5 Goals) depend heavily on combined expected goal intensity &Lambda;, whereas Both Teams to Score hinges strictly on the weaker attacking side avoiding a zero-goal shutout. Readers can inspect live threshold-gated updates across all eight cards as morning and midday sync jobs complete.</p>");
        }

        sb.AppendLine("<h2>3. League Coverage &amp; Tempo Drivers to Monitor</h2>");
        if (topLeagues.Count > 0)
        {
            var leagueList = string.Join(", ", topLeagues.Select(l => $"{WebUtility.HtmlEncode(l.League)} ({l.SignalCount} signals)"));
            sb.AppendLine($"<p>The heaviest concentration of qualifying fixtures this cycle comes from: {leagueList}. When evaluating fixtures across multiple domestic divisions, remember that league-level baseline goal rates and home-advantage profiles vary substantially.</p>");
        }

        sb.AppendLine(
            "<ul>" +
            "<li><strong>Midweek recovery fatigue:</strong> Clubs returning from midweek continental ties on 72 hours of rest frequently exhibit steeper second-half defensive drop-offs and heavier squad rotation.</li>" +
            "<li><strong>Confirmed starting lineups:</strong> MatchPredictor's automated lineup refresh runs every 15 minutes ahead of kickoff to monitor late tactical changes.</li>" +
            "<li><strong>Closing-line movement:</strong> Watching how de-vigged consensus odds move in the final two hours before kickoff provides an objective check on late market information.</li>" +
            "</ul>");

        sb.AppendLine(
            "<div class=\"mp-article-callout\"><p><strong>Analytical reminder:</strong> High calibrated probability does not eliminate single-match variance. A 75% statistical expectation still misses one out of every four independent matches over the long run—which is why process calibration matters far more than any single fixture outcome.</p></div>");

        sb.AppendLine("<h2>4. Where to Follow Live Updates &amp; Post-Match Settlement</h2>");
        sb.AppendLine(
            "<p>As kickoff approaches across the weekend window, MatchPredictor refreshes odds snapshots every 30 minutes and captures closing-line benchmarks in the final 15 minutes before each match begins. Comparing our published early-morning probabilities against de-vigged kickoff consensus lets us audit Closing Line Value independently of single-match variance, ensuring that every market gate remains anchored to objective probabilistic skill rather than short-term luck.</p>");
        sb.AppendLine(
            "<p>You can filter today's live probabilities by league, kickoff window, and confidence band on our <a href=\"/predictions/btts\">BTTS</a>, <a href=\"/predictions/straightwin\">Straight Win</a>, <a href=\"/predictions/over15\">Over 1.5</a>, <a href=\"/predictions/over2\">Over 2.5</a>, <a href=\"/predictions/under2\">Under 2.5</a>, <a href=\"/predictions/doublechance\">Double Chance</a>, and <a href=\"/predictions/draw\">Draw</a> cards. Once final whistles blow across the weekend, every fixture automatically settles into our <a href=\"/results\">Results Ledger</a> and feeds Monday's Weekly Model Ledger &amp; Calibration Review.</p>");

        return sb.ToString();
    }

    private static string FormatMarketLabel(PredictionMarket market) => market switch
    {
        PredictionMarket.BothTeamsScore => "Both Teams to Score",
        PredictionMarket.StraightWin => "Straight Win",
        PredictionMarket.HomeWin => "Home Win",
        PredictionMarket.AwayWin => "Away Win",
        PredictionMarket.Draw => "Draw",
        PredictionMarket.Over15Goals => "Over 1.5 Goals",
        PredictionMarket.Over05HalfTime => "Over 0.5 Half-Time",
        PredictionMarket.Over25Goals => "Over 2.5 Goals",
        PredictionMarket.Under25Goals => "Under 2.5 Goals",
        PredictionMarket.DoubleChance => "Double Chance",
        _ => market.ToString()
    };

    private sealed record MarketWeeklyStat(
        string Market,
        int SettledCount,
        int Hits,
        double HitRatePct,
        double AvgPredictedPct,
        double CalibrationDeltaPct,
        double BrierScore);

    private sealed record LeagueWeeklyStat(
        string League,
        int SettledCount,
        int Hits,
        double HitRatePct,
        double AvgPredictedPct,
        double CalibrationDeltaPct,
        double BrierScore);

    private sealed record ConfidenceBandStat(
        string BandLabel,
        int SettledCount,
        int Hits,
        double HitRatePct,
        double AvgPredictedPct);

    private sealed record SlateCategoryStat(
        string Category,
        int SignalCount,
        double AvgConfidencePct);

    private sealed record SlateLeagueStat(
        string League,
        int SignalCount);

    private sealed record SlateStandoutFixture(
        string League,
        string Fixture,
        string DateLabel,
        string Market,
        string PredictedOutcome,
        double CalibratedPct);
}
