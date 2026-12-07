using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using MatchPredictor.Web.Api;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class OpsJobsControllerTests
{
    private sealed class RecordingBackgroundJobClient : IBackgroundJobClient
    {
        public List<Job> EnqueuedJobs { get; } = [];

        public string Create(Job job, IState state)
        {
            EnqueuedJobs.Add(job);
            return $"job-{EnqueuedJobs.Count}";
        }

        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }

    [Theory]
    [InlineData("historical-backtest", "RunNightlyBacktestAsync")]
    [InlineData("challenger-training", "TrainChallengerProfilesAsync")]
    [InlineData("shadow-evaluation-settle", "EvaluateAndSettleShadowPredictionsAsync")]
    [InlineData("bookmaker-shrinkage", "RebuildProfilesAsync")]
    [InlineData("sportybet-warmup", "WarmUpTodayFixturesCacheAsync")]
    [InlineData("editorial-weekly-recap", "GenerateWeeklyModelRecapAsync")]
    [InlineData("editorial-weekend-briefing", "GenerateWeekendStatisticalBriefingAsync")]
    public void Trigger_EnqueuesNewSelfAwarenessOpsJobs(string jobName, string expectedMethodName)
    {
        var backgroundJobs = new RecordingBackgroundJobClient();
        var startupState = new OperationalStartupState();
        var controller = new OpsJobsController(backgroundJobs, startupState);

        var result = controller.Trigger(jobName);

        var accepted = Assert.IsType<AcceptedResult>(result);
        Assert.NotNull(accepted.Value);
        var enqueued = Assert.Single(backgroundJobs.EnqueuedJobs);
        Assert.Equal(expectedMethodName, enqueued.Method.Name);
    }
}
