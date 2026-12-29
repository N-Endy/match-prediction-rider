using MatchPredictor.Web.Configuration;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class HangfireRecurringJobsTests
{
    [Fact]
    public void RegisteredRecurringJobIds_MatchJobsScheduledByRegister()
    {
        Assert.Equal(23, HangfireRecurringJobs.RegisteredRecurringJobIds.Length);
        Assert.Contains("prediction-prewarm-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("prediction-generation-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("prediction-generation-post-analysis-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("prediction-generation-refresh-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("score-update-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("score-backfill-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("closing-line-snapshot-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("daily-analysis-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("historical-backtest-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("team-alias-seed-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("team-match-stats-sync-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("statistical-coverage-diagnostics-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("cleanup-old-predictions", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("sportybet-cache-warmup-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("betslip-generation-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("betslip-generation-midday-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.DoesNotContain("lineup-refresh-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("lineup-refresh-job", HangfireRecurringJobs.LegacyRecurringJobIds);
        Assert.Contains("interim-odds-snapshot-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("challenger-training-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("shadow-evaluation-settle-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("feature-drift-check-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("error-attribution-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("editorial-weekly-recap-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
        Assert.Contains("editorial-weekend-briefing-job", HangfireRecurringJobs.RegisteredRecurringJobIds);
    }

    [Fact]
    public void AllRecurringJobIds_IncludesRegisteredAndLegacyIdsForCleanup()
    {
        foreach (var jobId in HangfireRecurringJobs.RegisteredRecurringJobIds)
        {
            Assert.Contains(jobId, HangfireRecurringJobs.AllRecurringJobIds);
        }

        foreach (var jobId in HangfireRecurringJobs.LegacyRecurringJobIds)
        {
            Assert.Contains(jobId, HangfireRecurringJobs.AllRecurringJobIds);
        }

        Assert.Equal(
            HangfireRecurringJobs.RegisteredRecurringJobIds.Length + HangfireRecurringJobs.LegacyRecurringJobIds.Length,
            HangfireRecurringJobs.AllRecurringJobIds.Length);
    }

    [Theory]
    [InlineData("RunDailyAnalysisAsync", true)]
    [InlineData("ExtractDataAndSyncDatabaseAsync", true)]
    [InlineData("GeneratePredictionsAsync", true)]
    [InlineData("RunScoreUpdaterAsync", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void IsStartupPipelineMethod_MatchesOnlyStartupPipelineJobs(string? methodName, bool expected)
    {
        Assert.Equal(expected, HangfireRecurringJobs.IsStartupPipelineMethod(methodName));
    }
}
