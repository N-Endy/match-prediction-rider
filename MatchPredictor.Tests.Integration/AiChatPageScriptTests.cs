using System.Text.RegularExpressions;
using Jint;
using Xunit;

namespace MatchPredictor.Tests.Integration;

public class AiChatPageScriptTests
{
    [Fact]
    public void ChatScript_EscapesHtmlBeforeApplyingFormatting()
    {
        var script = ExtractScript(ResolveAiChatPagePath());

        var engine = new Engine();
        engine.Execute("""
            var document = {
                body: { appendChild: function() {} },
                getElementById: function() { return null; },
                querySelectorAll: function() { return []; },
                createElement: function() {
                    return {
                        style: {},
                        dataset: {},
                        classList: { add: function() {}, remove: function() {} },
                        appendChild: function() {},
                        addEventListener: function() {},
                        querySelectorAll: function() { return []; },
                        closest: function() { return null; }
                    };
                },
                addEventListener: function() {}
            };
            var fetch = async function() { return { ok: true, json: async function() { return {}; } }; };
            var addToCart = function() {};
            var openCartModal = function() {};
            """);
        engine.Execute(script);

        var html = engine.Invoke("formatMessageHtml", "<img src=x onerror=alert(1)> **safe**").AsString();

        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", html);
        Assert.Contains("<strong>safe</strong>", html);
        Assert.DoesNotContain("<img", html);
    }

    [Fact]
    public void ChatScript_RendersPerActionExplanationsThroughEscapedFormatter()
    {
        var script = ExtractScript(ResolveAiChatPagePath());

        Assert.Contains("action.explanation", script);
        Assert.Contains("formatMessageHtml(action.explanation)", script);
    }

    [Fact]
    public void ChatScript_RendersOddsAndStrengthMetadata_ForReturnedActions()
    {
        var script = ExtractScript(ResolveAiChatPagePath());

        Assert.Contains("action.estimatedOdds", script);
        Assert.Contains("action.modelProbability", script);
        Assert.Contains("action.marketProbability", script);
        Assert.Contains("action.edgePoints", script);
    }

    [Fact]
    public void ChatScript_RendersFootballInsightMetadata_ForReturnedActions()
    {
        var script = ExtractScript(ResolveAiChatPagePath());

        Assert.Contains("action.analysisSummary", script);
        Assert.Contains("action.analysisConfidence", script);
        Assert.Contains("action.insightSource", script);
        Assert.Contains("action.insightBullets", script);
    }

    [Fact]
    public void ChatScript_RendersWorkingSlipSummary_AndSuggestedPrompts()
    {
        var script = ExtractScript(ResolveAiChatPagePath());

        Assert.Contains("response.workingSlipSummary", script);
        Assert.Contains("buildWorkingSlipSummary", script);
        Assert.Contains("response.suggestedPrompts", script);
        Assert.Contains("sendSuggestedPrompt", script);
    }

    [Fact]
    public void ChatScript_RendersKnowledgeCards_ThroughEscapedFormatter()
    {
        var script = ExtractScript(ResolveAiChatPagePath());

        Assert.Contains("response.knowledgeCards", script);
        Assert.Contains("buildKnowledgeCards", script);
        Assert.Contains("formatMessageHtml(card.body", script);
    }

    [Fact]
    public void ChatScript_AutoBooksWhenResponseRequestsIt()
    {
        var script = ExtractScript(ResolveAiChatPagePath());

        Assert.Contains("response.autoBook", script);
        Assert.Contains("addAllAndBookFromBubble", script);
        Assert.Contains("addAllAndBook(bookBtn)", script);
    }

    [Fact]
    public void ChatScript_DefinesGridAndKnowledgeListHelpers_AndHandlesStreamingActions()
    {
        var script = ExtractScript(ResolveAiChatPagePath());

        Assert.Contains("function buildActionGrid", script);
        Assert.Contains("function buildGroupedActionSection", script);
        Assert.Contains("function buildKnowledgeCardList", script);
        Assert.Contains("normalizeAction", script);
        Assert.Contains("buildGroupedActionSection(accumulatedActions)", script);
        Assert.Contains("mp-chat-market-tabs", script);
        Assert.Contains("mp-chat-insight-toggle", script);
        Assert.Contains("summary.count ?? summary.Count", script);
        Assert.Contains("summary.bookableCount ?? summary.BookableCount", script);
        Assert.Contains("summary.markets ?? summary.Markets", script);
        Assert.Contains("mp-book-btn-inline", script);
        Assert.DoesNotContain("mp-chat-booking-code", script);
        Assert.Contains("showBookAll", script);
        Assert.Contains("autoBook", script);
    }

    [Fact]
    public void ChatScript_NormalizeAction_HandlesBothPascalAndCamelCase()
    {
        var script = ExtractScript(ResolveAiChatPagePath());

        var engine = new Engine();
        engine.Execute("""
            var document = {
                body: { appendChild: function() {} },
                getElementById: function() { return null; },
                querySelectorAll: function() { return []; },
                createElement: function() {
                    return {
                        style: {},
                        dataset: {},
                        classList: { add: function() {}, remove: function() {} },
                        appendChild: function() {},
                        addEventListener: function() {},
                        querySelectorAll: function() { return []; },
                        closest: function() { return null; }
                    };
                },
                addEventListener: function() {}
            };
            var fetch = async function() { return { ok: true, json: async function() { return {}; } }; };
            var addToCart = function() {};
            var openCartModal = function() {};
            """);
        engine.Execute(script);

        var normalized = engine.Invoke("normalizeAction", new
        {
            HomeTeam = "Arsenal",
            AwayTeam = "Chelsea",
            Market = "BTTS",
            Prediction = "Yes",
            PredictionId = 42
        });

        var homeTeam = normalized.Get("homeTeam").AsString();
        var awayTeam = normalized.Get("awayTeam").AsString();
        var market = normalized.Get("market").AsString();
        var predId = (int)normalized.Get("predictionId").AsNumber();

        Assert.Equal("Arsenal", homeTeam);
        Assert.Equal("Chelsea", awayTeam);
        Assert.Equal("BTTS", market);
        Assert.Equal(42, predId);
    }

    [Fact]
    public void ChatScript_RendersSafeMarkdownTablesHeadingsAndLists_WithoutXss()
    {
        var script = ExtractScript(ResolveAiChatPagePath());

        var engine = new Engine();
        engine.Execute("""
            var document = {
                body: { appendChild: function() {} },
                getElementById: function() { return null; },
                querySelectorAll: function() { return []; },
                createElement: function() {
                    return {
                        style: {},
                        dataset: {},
                        classList: { add: function() {}, remove: function() {} },
                        appendChild: function() {},
                        addEventListener: function() {},
                        querySelectorAll: function() { return []; },
                        closest: function() { return null; }
                    };
                },
                addEventListener: function() {}
            };
            var fetch = async function() { return { ok: true, json: async function() { return {}; } }; };
            var addToCart = function() {};
            var openCartModal = function() {};
            """);
        engine.Execute(script);

        var markdown = """
            ### Rollover Roadmap
            | Day | Stake | Target Odds | Return |
            | --- | --- | --- | --- |
            | Day 1 | ₦1,000 | 1.93 | <script>alert(1)</script> |

            - **Anchor 1:** Safe Over 1.5
            - *Anchor 2:* Low variance
            """;

        var html = engine.Invoke("formatMessageHtml", markdown).AsString();

        Assert.Contains("<h4 class=\"mp-chat-heading\">Rollover Roadmap</h4>", html);
        Assert.Contains("<table class=\"mp-chat-table\">", html);
        Assert.Contains("<th>Day</th>", html);
        Assert.Contains("<td>₦1,000</td>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("<ul class=\"mp-chat-list\">", html);
        Assert.Contains("<strong>Anchor 1:</strong>", html);
    }

    [Fact]
    public void ChatScript_DefinesMultiSlipRolloverAndServerResetHelpers()
    {
        var script = ExtractScript(ResolveAiChatPagePath());

        Assert.Contains("function buildRolloverPlanBanner", script);
        Assert.Contains("function buildCuratedSlipsSection", script);
        Assert.Contains("/api/ai/chat/reset", script);
        Assert.Contains("eventType === 'rollover_plan'", script);
        Assert.Contains("eventType === 'slip'", script);
    }

    private static string ResolveAiChatPagePath()
    {
        var candidates = new[]
        {
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "MatchPredictor.Web", "Pages", "AiChat.cshtml")),
            "/Users/nnamdi/Desktop/Okafor Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Web/Pages/AiChat.cshtml",
            "/Users/nnamdi/Desktop/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Web/Pages/AiChat.cshtml"
        };

        return candidates.First(File.Exists);
    }

    private static string ExtractScript(string path)
    {
        var content = File.ReadAllText(path);
        var match = Regex.Match(content, @"<script>([\s\S]*?)</script>", RegexOptions.Singleline);
        Assert.True(match.Success, "Could not find AI Chat page script block.");
        return match.Groups[1].Value;
    }
}
