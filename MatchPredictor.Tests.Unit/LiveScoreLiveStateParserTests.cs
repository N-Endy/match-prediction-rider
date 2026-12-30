using System.Net;
using System.Text;
using MatchPredictor.Domain.Helpers;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class LiveScoreLiveStateParserTests
{
    private static string ReadGolden(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "livescore", fileName);
        if (!File.Exists(path))
        {
            // Fallback relative to project directory when run without CopyToOutputDirectory
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MatchPredictor.sln")))
            {
                dir = dir.Parent;
            }
            path = Path.Combine(dir!.FullName, "MatchPredictor.Tests.Unit", "TestData", "livescore", fileName);
        }

        return File.ReadAllText(path);
    }

    [Fact]
    public void ParseLiveStates_ParsesGoldenFilesForStoppageHtRedCardsAetAndPostponed()
    {
        var g1 = LiveScoreFeedParser.ParseLiveStates(ReadGolden("prematch_and_live_stoppage.json"));
        Assert.Equal(2, g1.Count);

        var pre = g1.Single(e => e.EventId == "livescore:2100001");
        Assert.Equal(LivePhase.Scheduled, pre.Phase);
        Assert.Null(pre.Minute);

        var stop = g1.Single(e => e.EventId == "livescore:2100002");
        Assert.Equal(LivePhase.FirstHalf, stop.Phase);
        Assert.Equal(45, stop.Minute);
        Assert.Equal(2, stop.StoppageMinute);
        Assert.Equal(1, stop.HomeGoals);
        Assert.Equal(0, stop.AwayGoals);

        var g2 = LiveScoreFeedParser.ParseLiveStates(ReadGolden("halftime_and_redcard.json"));
        var ht = g2.Single(e => e.EventId == "livescore:2100003");
        Assert.Equal(LivePhase.HalfTime, ht.Phase);
        Assert.Equal(45, ht.Minute);
        Assert.Equal(1, ht.HomeRedCards);
        Assert.Equal(0, ht.AwayRedCards);

        var late = g2.Single(e => e.EventId == "livescore:2100004");
        Assert.Equal(LivePhase.SecondHalf, late.Phase);
        Assert.Equal(90, late.Minute);
        Assert.Equal(4, late.StoppageMinute);
        Assert.Equal(2, late.AwayRedCards);

        var g3 = LiveScoreFeedParser.ParseLiveStates(ReadGolden("finished_aet_postponed.json"));
        var aet = g3.Single(e => e.EventId == "livescore:2100005");
        Assert.Equal(LivePhase.Finished, aet.Phase);
        Assert.Equal("2:2", aet.RegularTimeScore);

        var postp = g3.Single(e => e.EventId == "livescore:2100006");
        Assert.Equal(LivePhase.Void, postp.Phase);
    }

    [Theory]
    [InlineData(PredictionMarket.Over25Goals, "Over 2.5", LivePhase.SecondHalf, 65, 2, 1, null, null, LivePickStatusKind.LockedWon)]
    [InlineData(PredictionMarket.Over25Goals, "Over 2.5", LivePhase.SecondHalf, 65, 1, 1, null, null, LivePickStatusKind.Pending)]
    [InlineData(PredictionMarket.Under25Goals, "Under 2.5", LivePhase.SecondHalf, 70, 1, 1, null, null, LivePickStatusKind.Winning)]
    [InlineData(PredictionMarket.Under25Goals, "Under 2.5", LivePhase.SecondHalf, 70, 2, 1, null, null, LivePickStatusKind.LockedLost)]
    [InlineData(PredictionMarket.BothTeamsScore, "BTTS", LivePhase.FirstHalf, 30, 1, 1, null, null, LivePickStatusKind.LockedWon)]
    [InlineData(PredictionMarket.BothTeamsScore, "No BTTS", LivePhase.FirstHalf, 30, 1, 1, null, null, LivePickStatusKind.LockedLost)]
    [InlineData(PredictionMarket.Over05HalfTime, "Over 0.5 HT", LivePhase.HalfTime, 45, 0, 0, 0, 0, LivePickStatusKind.LockedLost)]
    [InlineData(PredictionMarket.Over05HalfTime, "Over 0.5 HT", LivePhase.FirstHalf, 25, 1, 0, null, null, LivePickStatusKind.LockedWon)]
    [InlineData(PredictionMarket.HomeWin, "Home Win", LivePhase.SecondHalf, 80, 2, 1, null, null, LivePickStatusKind.Winning)]
    [InlineData(PredictionMarket.HomeWin, "Home Win", LivePhase.Finished, 90, 2, 1, null, null, LivePickStatusKind.SettledWon)]
    [InlineData(PredictionMarket.DoubleChance, "1X", LivePhase.SecondHalf, 60, 1, 1, null, null, LivePickStatusKind.Winning)]
    [InlineData(PredictionMarket.DoubleChance, "X2", LivePhase.SecondHalf, 60, 2, 0, null, null, LivePickStatusKind.Losing)]
    [InlineData(PredictionMarket.HomeWin, "Home Win", LivePhase.Void, null, 0, 0, null, null, LivePickStatusKind.Void)]
    public void LivePickStatusEvaluator_EvaluatesAllMarketsCorrectly(
        PredictionMarket market,
        string outcome,
        LivePhase phase,
        int? minute,
        int homeGoals,
        int awayGoals,
        int? htHome,
        int? htAway,
        LivePickStatusKind expectedKind)
    {
        var state = new LiveMatchStateSnapshot(phase, minute, null, homeGoals, awayGoals, htHome, htAway, 0, 0);
        var status = LivePickStatusEvaluator.Evaluate(market, outcome, state, "Arsenal", "Chelsea");
        Assert.Equal(expectedKind, status.Kind);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public int Calls { get; private set; }
        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class StubClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;
        public StubClientFactory(HttpClient client) => _client = client;
        public HttpClient CreateClient(string name) => _client;
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public MutableTimeProvider(DateTimeOffset now) => Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task LiveScoreLiveClient_OpensCircuitBreakerAfterThreeFailuresAndRecovers()
    {
        var shouldFail = true;
        var handler = new StubHttpMessageHandler(_ =>
        {
            if (shouldFail)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ReadGolden("prematch_and_live_stoppage.json"), Encoding.UTF8, "application/json")
            };
        });

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 30, 19, 0, 0, TimeSpan.Zero));
        var config = new ConfigurationBuilder().Build();
        var client = new LiveScoreLiveClient(
            new StubClientFactory(new HttpClient(handler)),
            config,
            NullLogger<LiveScoreLiveClient>.Instance,
            clock);

        var r1 = await client.FetchLiveStatesAsync(false);
        var r2 = await client.FetchLiveStatesAsync(false);
        var r3 = await client.FetchLiveStatesAsync(false);
        Assert.False(r1.CircuitBreakerOpen);
        Assert.False(r2.CircuitBreakerOpen);
        Assert.True(r3.CircuitBreakerOpen);

        var callsBeforeOpen = handler.Calls;
        var r4 = await client.FetchLiveStatesAsync(false);
        Assert.True(r4.CircuitBreakerOpen);
        Assert.Equal(callsBeforeOpen, handler.Calls); // Zero HTTP calls while breaker is open

        // Advance past 5-minute backoff and recover
        clock.Now = clock.Now.AddMinutes(6);
        shouldFail = false;
        var r5 = await client.FetchLiveStatesAsync(false);
        Assert.True(r5.Succeeded);
        Assert.Equal(2, r5.Events.Count);
    }
}
