using System.Text.Json;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Services;
using MatchPredictor.Web.Api;
using MatchPredictor.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class AiChatControllerTests
{
    [Fact]
    public async Task Chat_WithoutAuthCookie_ReturnsUnauthorized()
    {
        var controller = new AiChatController(
            new FakeAiAdvisorService(),
            new FakeAiChatAuthTicketService { IsLoginRequired = true },
            new FakeUserTrackingService(),
            NullLogger<AiChatController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        var result = await controller.Chat(new ChatRequest { Message = "Hello" }, CancellationToken.None);

        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, unauthorized.StatusCode);
        Assert.Contains("Unauthorized", JsonSerializer.Serialize(unauthorized.Value));
    }

    [Fact]
    public async Task Chat_WhenLoginNotRequired_AllowsChatWithoutPriorAuthCookie()
    {
        var advisor = new FakeAiAdvisorService();
        var auth = new FakeAiChatAuthTicketService
        {
            IsLoginRequired = false,
            SessionId = "anon-session"
        };
        var controller = new AiChatController(
            advisor,
            auth,
            new FakeUserTrackingService(),
            NullLogger<AiChatController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        var result = await controller.Chat(new ChatRequest { Message = "Hello" }, CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.True(auth.EnsureSessionCalled);
        Assert.Equal("anon-session", advisor.LastSessionId);
    }

    [Fact]
    public async Task Reset_ClearsSessionStoreAndReturnsOk()
    {
        var advisor = new FakeAiAdvisorService();
        var auth = new FakeAiChatAuthTicketService
        {
            IsLoginRequired = false,
            SessionId = "reset-session-1"
        };
        var sessionStore = new RecordingAiChatSessionStore();
        var controller = new AiChatController(
            advisor,
            auth,
            new FakeUserTrackingService(),
            NullLogger<AiChatController>.Instance,
            sessionStore)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        var result = await controller.Reset(CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("reset-session-1", sessionStore.LastResetSessionId);
    }

    [Fact]
    public async Task Stream_WhenLoginNotRequired_EmitsServerSentEvents()
    {
        var advisor = new FakeAiAdvisorService();
        var auth = new FakeAiChatAuthTicketService { IsLoginRequired = false, SessionId = "anon-stream" };
        var httpContext = new DefaultHttpContext();
        httpContext.Response.Body = new MemoryStream();

        var controller = new AiChatController(
            advisor,
            auth,
            new FakeUserTrackingService(),
            NullLogger<AiChatController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            }
        };

        await controller.Stream(new ChatRequest { Message = "Analyze match" }, CancellationToken.None);

        Assert.Equal("text/event-stream", httpContext.Response.ContentType);
        httpContext.Response.Body.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(httpContext.Response.Body);
        var body = await reader.ReadToEndAsync();
        Assert.Contains("data: ", body);
        Assert.Contains("\"EventType\":\"text\"", body);
        Assert.Contains("\"EventType\":\"done\"", body);
    }

    [Fact]
    public async Task Stream_EmitsMetadataWithShowBookAllAndAutoBook()
    {
        var advisor = new FakeAiAdvisorService
        {
            CustomChunks =
            [
                new AiChatStreamChunk { EventType = "text", Content = "Booking matches" },
                new AiChatStreamChunk
                {
                    EventType = "action",
                    Action = new AiChatAction { ActionKey = "P1", HomeTeam = "Arsenal", AwayTeam = "Chelsea" }
                },
                new AiChatStreamChunk
                {
                    EventType = "metadata",
                    ShowBookAll = true,
                    AutoBook = true
                },
                new AiChatStreamChunk { EventType = "done" }
            ]
        };
        var auth = new FakeAiChatAuthTicketService { IsLoginRequired = false, SessionId = "anon-stream" };
        var httpContext = new DefaultHttpContext();
        httpContext.Response.Body = new MemoryStream();

        var controller = new AiChatController(
            advisor,
            auth,
            new FakeUserTrackingService(),
            NullLogger<AiChatController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            }
        };

        await controller.Stream(new ChatRequest { Message = "book the matches" }, CancellationToken.None);

        httpContext.Response.Body.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(httpContext.Response.Body);
        var body = await reader.ReadToEndAsync();
        Assert.Contains("\"EventType\":\"metadata\"", body);
        Assert.Contains("\"ShowBookAll\":true", body);
        Assert.Contains("\"AutoBook\":true", body);
        Assert.Contains("\"Action\":", body);
        Assert.Contains("Arsenal", body);
    }

    [Fact]
    public async Task Chat_WhenServiceThrows_ReturnsGeneric500WithoutInternalDetails()
    {
        var httpContext = new DefaultHttpContext();

        var controller = new AiChatController(
            new FakeAiAdvisorService { ExceptionToThrow = new InvalidOperationException("sensitive internals") },
            new FakeAiChatAuthTicketService { IsValid = true, SessionId = "session-123", IsLoginRequired = true },
            new FakeUserTrackingService(),
            NullLogger<AiChatController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            }
        };

        var result = await controller.Chat(new ChatRequest { Message = "Hello" }, CancellationToken.None);

        var failure = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status500InternalServerError, failure.StatusCode);

        var payload = JsonSerializer.Serialize(failure.Value);
        Assert.Contains("temporarily unavailable", payload);
        Assert.DoesNotContain("sensitive internals", payload);
    }

    [Fact]
    public async Task Chat_WithTamperedAuthTicket_ReturnsUnauthorized()
    {
        var controller = new AiChatController(
            new FakeAiAdvisorService(),
            new FakeAiChatAuthTicketService { IsValid = false, IsLoginRequired = true },
            new FakeUserTrackingService(),
            NullLogger<AiChatController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };

        var result = await controller.Chat(new ChatRequest { Message = "Hello" }, CancellationToken.None);

        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, unauthorized.StatusCode);
    }

    private sealed class FakeAiAdvisorService : IAiAdvisorService
    {
        public Exception? ExceptionToThrow { get; init; }
        public string? LastSessionId { get; private set; }

        public Task<AiChatResponse> GetAdviceAsync(string userPrompt, string sessionId, CancellationToken ct = default)
        {
            LastSessionId = sessionId;
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            return Task.FromResult(new AiChatResponse
            {
                Message = "ok"
            });
        }

        public IReadOnlyList<AiChatStreamChunk>? CustomChunks { get; init; }

        public async IAsyncEnumerable<AiChatStreamChunk> StreamAdviceAsync(
            string userPrompt,
            string sessionId,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            if (CustomChunks is not null)
            {
                foreach (var chunk in CustomChunks)
                {
                    yield return chunk;
                }
                yield break;
            }

            var res = await GetAdviceAsync(userPrompt, sessionId, ct);
            yield return new AiChatStreamChunk { EventType = "text", Content = res.Message };
            yield return new AiChatStreamChunk { EventType = "done" };
        }

        public Task<string> AnalyzeValueBetsAsync(string payload, CancellationToken ct = default) =>
            Task.FromResult(string.Empty);

        public Task<IReadOnlyList<BetslipDrawPickSelection>> SelectBestDrawPicksAsync(
            IReadOnlyList<BetslipDrawPickRequest> candidates,
            int count = 5,
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<BetslipDrawPickSelection>>(
                candidates.Take(count).Select(c => new BetslipDrawPickSelection { PredictionId = c.PredictionId }).ToList());

        public Task<BankerPickResult> SelectBankerPicksAsync(
            IReadOnlyList<BankerPickRequest> candidates,
            double minOdds,
            double maxOdds,
            CancellationToken ct = default) =>
            Task.FromResult(new BankerPickResult());

        public Task<BankerPickResult> SelectRolloverPickAsync(
            IReadOnlyList<BankerPickRequest> candidates,
            double minOdds,
            double maxOdds,
            CancellationToken ct = default) =>
            Task.FromResult(new BankerPickResult());

        public Task<LadderRankResult> RankLadderCandidatesAsync(
            IReadOnlyList<LadderRankRequest> candidates,
            CancellationToken ct = default) =>
            Task.FromResult(new LadderRankResult());

        public Task<BetslipScreenResult> ScreenBetslipCandidatesAsync(
            IReadOnlyList<BetslipScreenRequest> candidates,
            CancellationToken ct = default) =>
            Task.FromResult(new BetslipScreenResult());

        public Task<LadderComposeResult> ComposeLadderSlipsAsync(
            IReadOnlyList<LadderRankRequest> candidates,
            IReadOnlyList<LadderComposeBandRequest> bands,
            CancellationToken ct = default) =>
            Task.FromResult(new LadderComposeResult());
    }

    private sealed class FakeUserTrackingService : IUserTrackingService
    {
        public bool IsEnabled => true;

        public Task EnsureTrackingContextAsync(HttpContext httpContext, CancellationToken ct = default) => Task.CompletedTask;

        public Task TrackPageViewAsync(HttpContext httpContext, CancellationToken ct = default) => Task.CompletedTask;

        public Task TrackEventAsync(
            HttpContext httpContext,
            string eventType,
            string? pagePath = null,
            IReadOnlyDictionary<string, string?>? metadata = null,
            CancellationToken ct = default) => Task.CompletedTask;

        public Task<UsageSnapshot> GetUsageSnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult(new UsageSnapshot());
    }

    private sealed class FakeAiChatAuthTicketService : IAiChatAuthTicketService
    {
        public bool IsValid { get; init; }
        public string? SessionId { get; init; }
        public bool IsLoginRequired { get; init; } = true;
        public bool EnsureSessionCalled { get; private set; }

        public bool TryValidate(HttpContext httpContext, out string? sessionId)
        {
            sessionId = IsValid ? SessionId ?? "session-1" : null;
            return IsValid;
        }

        public bool IsAuthenticated(HttpContext httpContext) => IsValid;

        public string SignIn(HttpContext httpContext) => SessionId ?? "session-1";

        public string EnsureSession(HttpContext httpContext)
        {
            EnsureSessionCalled = true;
            return SessionId ?? "session-1";
        }

        public void SignOut(HttpContext httpContext)
        {
        }
    }

    private sealed class RecordingAiChatSessionStore : IAiChatSessionStore
    {
        public string? LastResetSessionId { get; private set; }

        public Task<AiChatSessionState> LoadAsync(string sessionId, CancellationToken ct) =>
            Task.FromResult(new AiChatSessionState());

        public Task SaveTurnAsync(
            string sessionId,
            AiChatSessionState state,
            string userPrompt,
            AiChatResponse response,
            AiChatContextBuilder.AiChatContextSelection? selection,
            IReadOnlyCollection<int> discussedPredictionIds,
            AiChatNormalizedRequest? normalizedRequest,
            CancellationToken ct,
            string? knowledgeTopic = null) => Task.CompletedTask;

        public Task ResetAsync(string sessionId, CancellationToken ct)
        {
            LastResetSessionId = sessionId;
            return Task.CompletedTask;
        }
    }
}
