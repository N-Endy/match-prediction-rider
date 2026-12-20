using System.Text.Json;
using MatchPredictor.Application.Services;
using MatchPredictor.Domain.Interfaces;
using MatchPredictor.Domain.Models;
using MatchPredictor.Infrastructure.Services.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatchPredictor.Tests.Unit;

public class AutonomousTipsterAgentTests
{
    private sealed class StubChatClient : IChatCompletionsClient
    {
        public bool IsConfigured { get; set; } = true;
        public string Provider => "test";
        public string Model => "test-model";
        public ChatCompletionsResult ResultToReturn { get; set; } = new() { Success = true, Content = "{}" };
        public Exception? ExceptionToThrow { get; set; }
        public ChatCompletionsRequest? LastRequest { get; private set; }

        public Task<ChatCompletionsResult> CompleteAsync(ChatCompletionsRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            if (ExceptionToThrow is not null)
            {
                return Task.FromException<ChatCompletionsResult>(ExceptionToThrow);
            }

            return Task.FromResult(ResultToReturn);
        }

        public async IAsyncEnumerable<string> StreamAsync(
            ChatCompletionsRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield return ResultToReturn.Content;
        }
    }

    private sealed class StubBookingService : ISportyBetBookingService
    {
        public int BookCallCount { get; private set; }

        public Task<BookingResult> BookGamesAsync(List<BookingSelection> selections)
        {
            BookCallCount++;
            return Task.FromResult(new BookingResult
            {
                Success = true,
                BookingCode = "AUTOBK1",
                BookingUrl = "https://www.sportybet.com/ng/?shareCode=AUTOBK1",
                BookedCount = selections.Count
            });
        }
    }

    [Fact]
    public async Task ReasonAndComposeDossierAsync_WhenLlmNotConfigured_ReturnsNull()
    {
        var chatClient = new StubChatClient { IsConfigured = false };
        var bookingService = new StubBookingService();
        var agent = new AutonomousTipsterAgentService(chatClient, bookingService, NullLogger<AutonomousTipsterAgentService>.Instance);

        var result = await agent.ReasonAndComposeDossierAsync(
            DateOnly.FromDateTime(DateTime.UtcNow),
            [],
            new Dictionary<int, decimal>(),
            0);

        Assert.Null(result);
    }

    [Fact]
    public async Task ReasonAndComposeDossierAsync_WhenLlmFailsOrTimesOut_ReturnsNull()
    {
        var chatClient = new StubChatClient
        {
            IsConfigured = true,
            ResultToReturn = new ChatCompletionsResult
            {
                Success = false,
                IsTimeout = true,
                ErrorBody = "Request timed out after 14s"
            }
        };
        var bookingService = new StubBookingService();
        var agent = new AutonomousTipsterAgentService(chatClient, bookingService, NullLogger<AutonomousTipsterAgentService>.Instance);

        var predictions = new List<Prediction>
        {
            new() { Id = 1, HomeTeam = "Arsenal", AwayTeam = "Chelsea", MatchLocalDate = DateOnly.FromDateTime(DateTime.UtcNow), Date = "2026-11-01", Time = "15:00", WasPublished = true, IsCurrentRevision = true }
        };

        var result = await agent.ReasonAndComposeDossierAsync(
            DateOnly.FromDateTime(DateTime.UtcNow),
            predictions,
            new Dictionary<int, decimal> { [1] = 1.85m },
            1);

        Assert.Null(result);
    }

    [Fact]
    public async Task ReasonAndComposeDossierAsync_ValidJsonResponse_ParsesAdaptiveTicketsAndClampsRisk()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var predictions = new List<Prediction>
        {
            new() { Id = 1, FixtureKey = "fx-1", HomeTeam = "Arsenal", AwayTeam = "Chelsea", MatchLocalDate = today, Date = today.ToString("yyyy-MM-dd"), Time = "15:00", ConfidenceScore = 0.72m, PredictionCategory = "StraightWin", PredictedOutcome = "Arsenal Win" },
            new() { Id = 2, FixtureKey = "fx-2", HomeTeam = "Liverpool", AwayTeam = "Everton", MatchLocalDate = today, Date = today.ToString("yyyy-MM-dd"), Time = "17:30", ConfidenceScore = 0.68m, PredictionCategory = "Over2.5Goals", PredictedOutcome = "Over 2.5" }
        };

        var oddsLookup = new Dictionary<int, decimal>
        {
            [1] = 1.70m,
            [2] = 1.60m
        };

        var llmResponse = new AutonomousSlateLlmResponse
        {
            SlateGrade = "GRADE A — PRIME BOARD (+EV DENSE)",
            ExecutiveBriefing = "High quality slate with dominant home volume and proven xG trends.",
            TacticalWatchouts = "Be cautious with midweek European rotation candidates.",
            RecommendedTotalDailyRiskPercent = 9.5m, // Deliberately exceeding 7.5% ceiling to test guardrail clamping
            Tickets =
            [
                new AutonomousTicketLlmDto
                {
                    PillarKind = "Compounder",
                    Title = "The Capital Compounder",
                    Subtitle = "Pillar 1 · Steady Growth",
                    TargetOddsRange = "1.50x – 2.25x",
                    AllocationPercent = 60m,
                    RecommendedUnits = 3.0m,
                    TacticalAnalysis = "Elite home momentum and tactical superiority in both fixtures.",
                    SelectedPredictionIds = [1, 2],
                    CustomLegRationales = new Dictionary<int, string>
                    {
                        [1] = "Arsenal's counter-press disrupts Chelsea's build-up play.",
                        [2] = "Merseyside derbies at Anfield produce relentless tempo and transition overloads."
                    }
                }
            ]
        };

        var chatClient = new StubChatClient
        {
            IsConfigured = true,
            ResultToReturn = new ChatCompletionsResult
            {
                Success = true,
                Content = JsonSerializer.Serialize(llmResponse)
            }
        };

        var bookingService = new StubBookingService();
        var agent = new AutonomousTipsterAgentService(chatClient, bookingService, NullLogger<AutonomousTipsterAgentService>.Instance);

        var dossier = await agent.ReasonAndComposeDossierAsync(today, predictions, oddsLookup, 10);

        Assert.NotNull(dossier);
        Assert.Equal("Autonomous Reasoning Agent", dossier.EngineMode);
        Assert.Equal("GRADE A — PRIME BOARD (+EV DENSE)", dossier.SlateGrade);
        Assert.Equal(7.5m, dossier.TotalDailyRiskBudgetPercent); // Clamped from 9.5m to 7.5m max cap

        Assert.Single(dossier.Tickets);
        var ticket = dossier.Tickets[0];
        Assert.Equal(OperationsPillarKind.Compounder, ticket.PillarKind);
        Assert.Equal(2, ticket.Legs.Count);
        Assert.Equal(2.72m, ticket.CombinedOdds); // 1.70 * 1.60 = 2.72
        Assert.Equal("AUTOBK1", ticket.BookingCode);
        Assert.Equal("Arsenal's counter-press disrupts Chelsea's build-up play.", ticket.Legs[0].TacticalRationale);
    }

    [Fact]
    public async Task ReasonAndComposeDossierAsync_RejectsDuplicateFixtures_AndPreservesUnmetTickets()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var predictions = new List<Prediction>
        {
            new() { Id = 10, FixtureKey = "fx-derby", HomeTeam = "Inter", AwayTeam = "Milan", MatchLocalDate = today, Date = today.ToString("yyyy-MM-dd"), Time = "20:45", ConfidenceScore = 0.65m, PredictionCategory = "StraightWin", PredictedOutcome = "Inter Win" },
            new() { Id = 11, FixtureKey = "fx-derby", HomeTeam = "Inter", AwayTeam = "Milan", MatchLocalDate = today, Date = today.ToString("yyyy-MM-dd"), Time = "20:45", ConfidenceScore = 0.60m, PredictionCategory = "BothTeamsScore", PredictedOutcome = "BTTS" }
        };

        var oddsLookup = new Dictionary<int, decimal>
        {
            [10] = 2.05m,
            [11] = 1.75m
        };

        var llmResponse = new AutonomousSlateLlmResponse
        {
            SlateGrade = "GRADE B — SOLID DISCIPLINED SLATE",
            ExecutiveBriefing = "Selective board.",
            TacticalWatchouts = "None.",
            RecommendedTotalDailyRiskPercent = 5.0m,
            Tickets =
            [
                new AutonomousTicketLlmDto
                {
                    PillarKind = "ValueEdge",
                    Title = "The Value Edge",
                    AllocationPercent = 30m,
                    RecommendedUnits = 1.5m,
                    SelectedPredictionIds = [10, 11] // Duplicate fixture keys!
                },
                new AutonomousTicketLlmDto
                {
                    PillarKind = "MultiplierSniper",
                    Title = "The Multiplier Sniper",
                    IsPreserved = true,
                    PreservationReason = "Insufficient independent high-odds positive EV lines.",
                    SelectedPredictionIds = []
                }
            ]
        };

        var chatClient = new StubChatClient
        {
            IsConfigured = true,
            ResultToReturn = new ChatCompletionsResult
            {
                Success = true,
                Content = JsonSerializer.Serialize(llmResponse)
            }
        };

        var bookingService = new StubBookingService();
        var agent = new AutonomousTipsterAgentService(chatClient, bookingService, NullLogger<AutonomousTipsterAgentService>.Instance);

        var dossier = await agent.ReasonAndComposeDossierAsync(today, predictions, oddsLookup, 5);

        Assert.NotNull(dossier);
        Assert.Equal(2, dossier.Tickets.Count);

        // Ticket 1: Duplicated fixture key fx-derby should be deduplicated to 1 leg
        var valueTicket = dossier.Tickets.First(t => t.PillarKind == OperationsPillarKind.ValueEdge);
        Assert.Single(valueTicket.Legs);
        Assert.Equal(10, valueTicket.Legs[0].PredictionId);

        // Ticket 2: Preserved capital
        var preservedTicket = dossier.Tickets.First(t => t.PillarKind == OperationsPillarKind.MultiplierSniper);
        Assert.True(preservedTicket.IsPreserved);
        Assert.Equal(0m, preservedTicket.RecommendedUnits);
    }

    [Fact]
    public async Task ReasonAndComposeDossierAsync_InjectsSelfAwarenessMemoryIntoPrompt()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var predictions = new List<Prediction>
        {
            new() { Id = 20, FixtureKey = "fx-mem", HomeTeam = "Arsenal", AwayTeam = "Chelsea", League = "Premier League", MatchLocalDate = today, Date = today.ToString("yyyy-MM-dd"), Time = "20:00", ConfidenceScore = 0.72m, PredictionCategory = "Over1.5Goals", PredictedOutcome = "Over 1.5" }
        };

        var llmResponse = new AutonomousSlateLlmResponse
        {
            SlateGrade = "GRADE B — SOLID DISCIPLINED SLATE",
            ExecutiveBriefing = "Disciplined slate.",
            TacticalWatchouts = "Watch Serie A Over 2.5 cold pocket.",
            RecommendedTotalDailyRiskPercent = 4.0m,
            Tickets =
            [
                new AutonomousTicketLlmDto
                {
                    PillarKind = "Compounder",
                    Title = "Compounder",
                    AllocationPercent = 100m,
                    RecommendedUnits = 2.0m,
                    SelectedPredictionIds = [20]
                }
            ]
        };

        var chatClient = new StubChatClient
        {
            IsConfigured = true,
            ResultToReturn = new ChatCompletionsResult
            {
                Success = true,
                Content = JsonSerializer.Serialize(llmResponse)
            }
        };

        var stubMemory = new StubEpisodicMemoryService(new TipsterEpisodicMemoryDto(
            WindowDays: 30,
            TotalSettledTickets: 10,
            TotalWonTickets: 7,
            TotalUnitsWagered: 20m,
            TotalRealizedUnitsPnl: 4.5m,
            OverallRoiPercent: 22.5,
            PillarBreakdown: [],
            EngineBreakdown: [],
            TopFailureTags: ["OverconfidentVsBookmaker (4)"],
            ActiveColdPockets: ["Over 2.5 in serie a (Bias -14.0%)"],
            HasSignificantFeatureDrift: true,
            DriftSummary: "HomeExpectedGoalsFor PSI 0.320"));

        var agent = new AutonomousTipsterAgentService(
            chatClient,
            new StubBookingService(),
            NullLogger<AutonomousTipsterAgentService>.Instance,
            stubMemory);

        var dossier = await agent.ReasonAndComposeDossierAsync(
            today,
            predictions,
            new Dictionary<int, decimal> { [20] = 1.40m },
            10);

        Assert.NotNull(dossier);
        Assert.NotNull(chatClient.LastRequest);
        var userMsg = chatClient.LastRequest!.Messages.Last().Content;
        Assert.Contains("SELF_AWARENESS_MEMORY", userMsg);
        Assert.Contains("Over 2.5 in serie a", userMsg);
        Assert.Contains("OverconfidentVsBookmaker", userMsg);
    }

    [Fact]
    public async Task ReasonAndComposeDossierAsync_RethrowsOperationCanceled_WhenCallerCancels()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var predictions = new List<Prediction>
        {
            new()
            {
                Id = 30,
                HomeTeam = "Arsenal",
                AwayTeam = "Everton",
                League = "Premier League",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                ConfidenceScore = 0.76m,
                MatchLocalDate = today,
                MatchDateTime = DateTime.UtcNow.AddHours(3)
            }
        };

        var chatClient = new StubChatClient { IsConfigured = true };
        var bookingService = new StubBookingService();
        var agent = new AutonomousTipsterAgentService(chatClient, bookingService, NullLogger<AutonomousTipsterAgentService>.Instance);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            agent.ReasonAndComposeDossierAsync(
                today,
                predictions,
                new Dictionary<int, decimal> { [30] = 1.75m },
                10,
                cts.Token));

        Assert.Null(chatClient.LastRequest);
        Assert.Equal(0, bookingService.BookCallCount);
    }

    [Fact]
    public async Task ReasonAndComposeDossierAsync_StillFallsBackToNull_OnInternalLlmTimeout()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var predictions = new List<Prediction>
        {
            new()
            {
                Id = 31,
                HomeTeam = "Arsenal",
                AwayTeam = "Everton",
                League = "Premier League",
                PredictionCategory = "Over2.5Goals",
                PredictedOutcome = "Over 2.5",
                ConfidenceScore = 0.76m,
                MatchLocalDate = today,
                MatchDateTime = DateTime.UtcNow.AddHours(3)
            }
        };

        // Internal HttpClient timeout throws TaskCanceledException while caller ct is NOT canceled
        var chatClient = new StubChatClient
        {
            IsConfigured = true,
            ExceptionToThrow = new TaskCanceledException("Internal 14s timeout elapsed.")
        };
        var bookingService = new StubBookingService();
        var agent = new AutonomousTipsterAgentService(chatClient, bookingService, NullLogger<AutonomousTipsterAgentService>.Instance);

        var result = await agent.ReasonAndComposeDossierAsync(
            today,
            predictions,
            new Dictionary<int, decimal> { [31] = 1.75m },
            10,
            CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(0, bookingService.BookCallCount);
    }

    [Fact]
    public async Task ReasonAndComposeDossierAsync_CuratesLargeCandidatePool_AndMarksSmallSampleRoiUnreliable()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var predictions = new List<Prediction>();
        var odds = new Dictionary<int, decimal>();

        for (var i = 1; i <= 80; i++)
        {
            predictions.Add(new Prediction
            {
                Id = i,
                FixtureKey = $"fx-curate-{i}",
                HomeTeam = $"Home{i}",
                AwayTeam = $"Away{i}",
                League = i <= 25 ? "England - Premier League" : "Regional Amateur Cup",
                PredictionCategory = i % 2 == 0 ? "Over1.5Goals" : "StraightWin",
                PredictedOutcome = i % 2 == 0 ? "Over 1.5" : "Home Win",
                ConfidenceScore = i <= 25 ? 0.80m : 0.62m,
                MatchLocalDate = today,
                MatchDateTime = DateTime.UtcNow.AddHours(3)
            });
            odds[i] = 1.55m;
        }

        var llmResponse = new AutonomousSlateLlmResponse
        {
            SlateGrade = "GRADE B — SOLID DISCIPLINED SLATE",
            ExecutiveBriefing = "Focused top-league anchors.",
            TacticalWatchouts = "Small 3-ticket sample ROI ignored.",
            RecommendedTotalDailyRiskPercent = 3.5m,
            Tickets =
            [
                new AutonomousTicketLlmDto
                {
                    PillarKind = "Compounder",
                    Title = "The Capital Compounder",
                    AllocationPercent = 100m,
                    RecommendedUnits = 2.0m,
                    SelectedPredictionIds = [1, 2]
                }
            ]
        };

        var chatClient = new StubChatClient
        {
            IsConfigured = true,
            ResultToReturn = new ChatCompletionsResult { Success = true, Content = JsonSerializer.Serialize(llmResponse) }
        };
        var smallSampleMemory = new StubEpisodicMemoryService(new TipsterEpisodicMemoryDto(
            WindowDays: 30,
            TotalSettledTickets: 3,
            TotalWonTickets: 1,
            TotalUnitsWagered: 5m,
            TotalRealizedUnitsPnl: -1.88m,
            OverallRoiPercent: -37.6,
            PillarBreakdown: [],
            EngineBreakdown: [],
            TopFailureTags: [],
            ActiveColdPockets: [],
            HasSignificantFeatureDrift: false,
            DriftSummary: null));

        var agent = new AutonomousTipsterAgentService(
            chatClient,
            new StubBookingService(),
            NullLogger<AutonomousTipsterAgentService>.Instance,
            smallSampleMemory);

        var dossier = await agent.ReasonAndComposeDossierAsync(today, predictions, odds, 120);

        Assert.NotNull(dossier);
        Assert.NotNull(chatClient.LastRequest);
        Assert.Equal(30, chatClient.LastRequest!.TimeoutSeconds);
        var userMsg = chatClient.LastRequest.Messages.Last().Content;
        Assert.Contains($"showing top {AutonomousTipsterAgentService.MaxPromptCandidates} curated candidates", userMsg);
        Assert.Contains("\"RoiSampleReliable\":false", userMsg);
    }

    [Fact]
    public async Task ReasonAndComposeDossierAsync_ReturnsNullForFallback_WhenLlmPreservesZeroBetsOnDeepBoardWithoutDrift()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var predictions = new List<Prediction>();
        var odds = new Dictionary<int, decimal>();

        for (var i = 1; i <= 20; i++)
        {
            predictions.Add(new Prediction
            {
                Id = 200 + i,
                FixtureKey = $"fx-deep-{i}",
                HomeTeam = $"DeepHome{i}",
                AwayTeam = $"DeepAway{i}",
                League = "England - Premier League",
                PredictionCategory = "Over1.5Goals",
                PredictedOutcome = "Over 1.5",
                ConfidenceScore = 0.78m,
                RiskLevel = "low",
                MatchLocalDate = today,
                MatchDateTime = DateTime.UtcNow.AddHours(3)
            });
            odds[200 + i] = 1.45m;
        }

        var preservedOnlyResponse = new AutonomousSlateLlmResponse
        {
            SlateGrade = "GRADE C — CONSERVATION SLATE",
            ExecutiveBriefing = "Preserving capital due to -37.6% ROI.",
            TacticalWatchouts = "Sitting out.",
            RecommendedTotalDailyRiskPercent = 3.0m,
            Tickets =
            [
                new AutonomousTicketLlmDto
                {
                    PillarKind = "Compounder",
                    Title = "Capital Preservation — No Bet",
                    IsPreserved = true,
                    PreservationReason = "Negative 3-ticket ROI.",
                    SelectedPredictionIds = []
                }
            ]
        };

        var chatClient = new StubChatClient
        {
            IsConfigured = true,
            ResultToReturn = new ChatCompletionsResult { Success = true, Content = JsonSerializer.Serialize(preservedOnlyResponse) }
        };
        var agent = new AutonomousTipsterAgentService(
            chatClient,
            new StubBookingService(),
            NullLogger<AutonomousTipsterAgentService>.Instance);

        var dossier = await agent.ReasonAndComposeDossierAsync(today, predictions, odds, 100);

        // Must return null so OperationsTipsterService falls back to deterministic 3-pillar engine
        Assert.Null(dossier);
    }

    private sealed class StubEpisodicMemoryService : ITipsterEpisodicMemoryService
    {
        private readonly TipsterEpisodicMemoryDto _memory;

        public StubEpisodicMemoryService(TipsterEpisodicMemoryDto memory)
        {
            _memory = memory;
        }

        public Task<int> SettlePendingOperationsTicketsAsync(CancellationToken ct = default) => Task.FromResult(0);
        public Task<TipsterEpisodicMemoryDto> BuildEpisodicMemoryAsync(int windowDays = 30, CancellationToken ct = default) => Task.FromResult(_memory);
    }
}
