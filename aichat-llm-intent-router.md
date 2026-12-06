# Implementation Plan: AI Chat LLM-First Intent Router, Rich Filter Schema & Unique-Fixture Allocation

> **Project Type:** `WEB` (ASP.NET Core / .NET 10, EF Core + PostgreSQL, Gemini/OpenAI/Groq LLM Client, Razor Pages)  
> **Plan Slug:** `aichat-llm-intent-router.md`  
> **Status:** Complete (Phase X Verified)  

---

## 1. Overview & Locked Decisions

### Goal
Upgrade AI Chat from a brittle **regex-first** parser (which suffers from false confidence on natural English like *"10 BANKER picks each from over 1.5, straight win, btts, and over 2.5"*) into a **natural-language LLM-First Intent Router** backed by a **Rich Filter Schema**, **Scarcity-First Unique-Fixture Allocation**, and **Dynamic Response Token Scaling** — while preserving 100% database grounding, anti-hallucination validation, and offline deterministic fallback.

### Locked Decisions
1. **Architecture (`1A` — LLM-First Intent Router + Rich Filter Schema):**
   - Flip [AiChatRequestParser.cs](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Infrastructure/Services/AiChatRequestParser.cs) so [AiChatSchemaFallbackService.cs](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Infrastructure/Services/AiChatSchemaFallbackService.cs) (running on `ModelTier.Fast` with `temperature = 0.0`, `ReasoningEffort = "none"`, strict `JsonMode = true`, and an `8s` timeout) parses natural-language prompts **first**.
   - Retain deterministic regex parsing strictly as:
     1. A zero-latency **fast-path pre-gate** for security refusals and trivial follow-ups (`"book them"`, empty prompts).
     2. A resilient **offline / timeout / error fallback** (upgraded with `"each"` multiplier and `Over0.5HT` support so even offline fallback works cleanly).
   - Expand `AiChatNormalizedRequest` and `AiChatContextBuilder` to support natural constraints: per-market counts (`"10 each"`), `UniqueFixtures`, league include/exclude (`"only EPL"`, `"skip Serie A"`), kickoff time windows (`"after 5pm"`, `"evening games"`), odds range (`minOdds`/`maxOdds`), minimum confidence (`minConfidence`), and `Over0.5HT`.
2. **Fixture Uniqueness (`2` — Unique Fixtures by Default):**
   - Across multi-market pick requests (e.g., Over 1.5 + Straight Win + BTTS + Over 2.5), **each fixture can appear at most once by default** (`UniqueFixtures = true`), ensuring the entire returned list is cleanly bookable on a single SportyBet slip without conflicting legs.
   - Exceptions: `RequireSameFixtureMarkets == true` (e.g., *"matches listed under both BTTS and Over 2.5"*) or when the user explicitly requests allowing duplicate fixtures (`UniqueFixtures = false`).

---

## 2. Architectural Design & Key Decisions

### 2.1 End-to-End Request Flow

```mermaid
flowchart TD
    UI["Browser UI (AiChat.cshtml)<br/>POST /api/ai/chat/stream (90s timeout)"] --> CTL["AiChatController<br/>Rate Limit + Auth Ticket + SSE"]
    CTL --> SEC["1. Deterministic Pre-Gate<br/>Empty Check · SecurityGuardrail · Trivial Booking Follow-Up"]
    SEC -->|Blocked| REF["Immediate Security Refusal (0 LLM cost)"]
    SEC -->|Safe| DET["2. Compute Deterministic Baseline<br/>(Includes 'each' multiplier + Over0.5HT)"]
    DET --> RTR{"3. LLM-First Intent Router<br/>(ModelTier.Fast · temp=0 · 8s timeout)<br/>Input: Prompt + Session Summary +<br/>Local Time + Today's League Names"}
    RTR -->|Valid JSON| SAN["4. SanitizeRequest()<br/>Normalize Markets · Clamp Counts/Odds/Time ·<br/>Preserve Security & Invariants"]
    RTR -->|Timeout / Error / Unconfigured| SAN2["Fallback to Deterministic Baseline"]
    SAN --> CTX["5. AiChatContextBuilder.BuildSelection()<br/>Apply Scope + Rich Filters (League/Kickoff/Odds/Conf) +<br/>Banker/Value Ranking + Scarcity-First Unique-Fixture Slicing"]
    SAN2 --> CTX
    CTX --> INS["6. Football Insight Enrichment (Bounded 10s)<br/>+ 75/25 Blended Re-Ranking"]
    INS --> LLM["7. Main Advisor LLM<br/>(Dynamic maxTokens: 4000..8192 +<br/>Concise mode when count > 15)"]
    LLM --> VAL["8. Anti-Hallucination Validator<br/>Verify ActionKeys · Enforce UniqueFixtures ·<br/>Build WorkingSlipSummary · Save Session"]
    VAL --> SSE["9. SSE Stream to Browser<br/>thinking -> text -> actions -> metadata -> done"]
```

### 2.2 Why Scarcity-First Allocation Matters for `UniqueFixtures = true`
Suppose you ask for **10 banker picks each from Over 1.5, Straight Win, BTTS, and Over 2.5** (`40` unique fixtures). Today's published card might have:
- `Over 1.5`: 42 fixtures
- `Straight Win`: 28 fixtures
- `BTTS`: 18 fixtures
- `Over 2.5`: 11 fixtures (where 7 of those 11 also rank in the top 10 of `Over 1.5`)

| Allocation Algorithm | Over 2.5 Filled | Total Unique Picks | Verdict |
| --- | --- | --- | --- |
| **A. Naive prompt-order greedy** (`Over 1.5` picks first, locking 7 of `Over 2.5`'s fixtures) | Only 4 / 10 | 34 / 40 (artificial shortfall!) | ❌ Wastes scarce supply |
| **B. Scarcity-First Unique-Fixture Allocation *(Chosen)*** — sort slices by `availableCandidatesInMarket` ascending (`Over 2.5` → `BTTS` → `Straight Win` → `Over 1.5`), locking `FixtureKey` as each pick is assigned | **10 / 10** | **40 / 40** (all 4 markets fulfilled, 0 duplicate fixtures!) | ✅ **Selected** |

After scarcity-first assignment, the final selected list is re-ordered back into the user's requested market order (or overall rank) for clean presentation.

### 2.3 Rich Filter Schema Additions (`AiChatNormalizedRequest`)
All new fields are optional/nullable so existing serialized `AiChatSessionState` blobs deserialize cleanly with zero migration needed:
- `bool UniqueFixtures { get; set; } = true;` (auto-set to `false` when `RequireSameFixtureMarkets == true`)
- `List<string> IncludeLeagues { get; set; } = [];` (e.g., `["Premier League", "La Liga"]`)
- `List<string> ExcludeLeagues { get; set; } = [];` (e.g., `["Serie A"]`)
- `TimeOnly? KickoffAfterLocal { get; set; }` (e.g., `17:00` for *"after 5pm"* / *"evening"*)
- `TimeOnly? KickoffBeforeLocal { get; set; }` (e.g., `15:00` for *"early kickoffs"*)
- `double? MinOdds { get; set; }` / `double? MaxOdds { get; set; }` (e.g., `1.30..1.75`)
- `double? MinConfidence { get; set; }` (e.g., `0.75` for *"75%+ confidence"*)
- `bool ParsedByLlmRouter { get; set; }` (distinguishes LLM-first routing from offline regex fallback without adding misleading "fallback" warnings on normal turns)

---

## 3. Success Criteria (Definition of Done)

- [x] `"10 BANKER picks each from over 1.5, straight win, btts, and over 2.5"` parses into `4` slices of `10` (`40` total), applies `SafetyBias = "safer"`, enforces `UniqueFixtures = true` (zero repeated fixtures across all 4 markets), and returns up to `40` grounded, non-truncated picks.
- [x] Natural-language constraints (`"skip Serie A"`, `"only Premier League and Bundesliga"`, `"kickoff after 6pm"`, `"odds under 1.60"`, `"at least 75% confidence"`, `"include over 0.5 ht"`) filter candidates deterministically in `AiChatContextBuilder` and report clear warnings if filters leave fewer picks than requested.
- [x] Same-fixture double queries (`"matches listed under both BTTS and Over 2.5"`) continue to work by automatically disabling `UniqueFixtures`.
- [x] Security-sensitive / prompt-injection prompts are rejected in `< 5ms` BEFORE touching the LLM router.
- [x] If the LLM router times out (>8s), rate-limits, or returns invalid JSON, the system seamlessly falls back to `ParseDeterministic` (which also supports `"each"` multipliers and `Over0.5HT`).
- [x] All existing `AiChatRequestParserTests`, `AiChatContextBuilderTests`, `AiChatControllerTests`, and new LLM-first router / rich-filter / scarcity-allocation tests pass 100%.

---

## 4. Affected File Map

| Project | Files to Modify / Create |
| --- | --- |
| **Domain** | `Models/AiChatNormalizedRequest.cs`, `Models/AiChatParseResult.cs`, `Interfaces/IAiChatSchemaFallbackService.cs`, **`Models/AiChatIntentRouterContext.cs` (NEW)** |
| **Infrastructure** | `Services/Llm/ChatCompletionsModels.cs`, `Services/Llm/OpenAiCompatibleChatCompletionsClient.cs`, `Services/AiChatSchemaFallbackService.cs`, `Services/AiChatRequestParser.cs`, `Services/AiChatContextBuilder.cs`, `Services/AiAdvisorService.cs` |
| **Web** | `Pages/AiChat.cshtml` (bump `AbortController` timeout to `90s` + render live stage thinking text), `appsettings.json` (`AiChat:UseLlmFirstIntentRouter = true`) |
| **Tests** | `MatchPredictor.Tests.Integration/AiChatRequestParserTests.cs`, `MatchPredictor.Tests.Integration/AiChatContextBuilderTests.cs`, **`MatchPredictor.Tests.Unit/AiChatIntentRouterAndFilterTests.cs` (NEW)** |

---

## 5. Phased Task Breakdown

### Phase 1 (P0): Rich Filter Schema, Router Context & Fast-Tier Model Override
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `api-patterns`

- [ ] **1.1 Extend `AiChatNormalizedRequest` & Create `AiChatIntentRouterContext`**
  - **Files:** `AiChatNormalizedRequest.cs`, `AiChatParseResult.cs`, `AiChatIntentRouterContext.cs` (new), `IAiChatSchemaFallbackService.cs`
  - **INPUT:** Current `AiChatNormalizedRequest` and `IAiChatSchemaFallbackService.TryParseAsync`.
  - **OUTPUT:**
    - Add `UniqueFixtures` (default `true`), `IncludeLeagues`, `ExcludeLeagues`, `KickoffAfterLocal`, `KickoffBeforeLocal`, `MinOdds`, `MaxOdds`, `MinConfidence`, and `ParsedByLlmRouter` to `AiChatNormalizedRequest`.
    - Create `AiChatIntentRouterContext` holding compact turn context: `CurrentLocalTime`, `HasWorkingSlip`, `HasContextCandidates`, `LastIntent`, `LastRequestedMarkets`, `AvailableLeaguesToday` (distinct league strings on today's card).
    - Add default-parameter overload on `IAiChatSchemaFallbackService.TryParseAsync(..., AiChatIntentRouterContext? routerContext = null, CancellationToken ct = default)` so existing stubs/tests keep compiling without breaking.
  - **VERIFY:** `MatchPredictor.Domain` builds cleanly.

- [ ] **1.2 Add `ModelOverride` Support to `ChatCompletionsRequest`**
  - **Files:** `ChatCompletionsModels.cs`, `OpenAiCompatibleChatCompletionsClient.cs`
  - **INPUT:** Current `ChatCompletionsRequest` (uses default configured model for every call).
  - **OUTPUT:** Add `public string? ModelOverride { get; init; }` so the intent router always uses `IAiLlmRouter.ResolveModelForTier(ModelTier.Fast, ...)` even when the default model is a slower reasoning/pro model.
  - **VERIFY:** Unit test verifies `ModelOverride` is sent in request payload when set and falls back to default model when null.

---

### Phase 2 (P0): Upgrade LLM-First Intent Router & Deterministic Fallback
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `testing-patterns`  
> **Depends on:** Phase 1

- [ ] **2.1 Upgrade `AiChatSchemaFallbackService` into a Rich, Fast-Tier Intent Router**
  - **Files:** `AiChatSchemaFallbackService.cs`
  - **INPUT:** Existing 7-market schema prompt without `Over0.5HT`, `"each"`, rich filters, or card context.
  - **OUTPUT:**
    - Inject optional `IAiLlmRouter` to force `ModelTier.Fast` via `ModelOverride`, `Temperature = 0.0`, `JsonMode = true`, `ReasoningEffort = "none"`, `MaxTokens = 900`, `TimeoutSeconds = 8`.
    - Update system prompt with:
      - All 8 supported markets: `BothTeamsScore`, `Over2.5Goals`, `Under2.5Goals`, `Over1.5Goals`, `Over0.5HT`, `DoubleChance`, `StraightWin`, `Draw`.
      - Explicit `"each"` / per-market distribution rule with concrete few-shot examples (e.g., *"10 banker picks each from over 1.5, straight win, btts, and over 2.5"* → 4 entries each with `count: 10, explicitCount: true`, `requestedTotalCount: 40`, `safetyBias: "safer"`, `uniqueFixtures: true`).
      - Rich filter extraction instructions: `includeLeagues` (canonicalized against `availableLeaguesToday` — e.g., `"EPL"` → `"Premier League"`), `excludeLeagues` (e.g., `"skip Serie A"`), `kickoffAfterLocal` / `kickoffBeforeLocal` (using `currentLocalTime` for `"evening"` → `17:00`, `"late night"` → `20:00`, `"early"` → before `15:00`), `minOdds`, `maxOdds`, `minConfidence`, `uniqueFixtures` (default `true`, `false` only if user asks for same-fixture doubles or explicitly allows duplicate fixtures).
      - Support for `LiveInPlayRecommendation` intent so live queries are also routed cleanly.
    - Parse HH:mm strings cleanly into `TimeOnly?` via custom or resilient JSON deserialization so `"18:00"` / `"18:00:00"` never causes deserialization failure.
  - **VERIFY:** Unit tests with mocked JSON responses confirm accurate deserialization of `"10 each"`, league filters, kickoff windows, odds/confidence caps, and `Over0.5HT`.

- [ ] **2.2 Invert `AiChatRequestParser.ParseAsync` to LLM-First + Upgrade `ParseDeterministic` Fallback**
  - **Files:** `AiChatRequestParser.cs`
  - **INPUT:** Current regex-first gate (`if (!deterministic.Request.NeedsSemanticFallback) return deterministic;`).
  - **OUTPUT:**
    - **Step 1 (Pre-gate):** Run `ParseDeterministic` first (takes `< 1ms`) strictly as baseline + fast-path security/trivial check:
      - Short-circuit immediately (no LLM call) ONLY when:
        - `Intent == AiChatIntent.SecurityRefusal`, OR
        - Trivial pure booking follow-up (`WantsBooking && RequestedMarkets.Count == 0 && RequestedTotalCount == null && hasWorkingSlip`).
    - **Step 2 (LLM-First Routing):** For all other prompts (when `UseLlmFirstIntentRouter` is enabled, default `true`), call `_schemaFallbackService.TryParseAsync(userPrompt, deterministic.Request, routerContext, ct)`.
      - If valid result returned: pass through `SanitizeRequest(...)` (which enforces security invariants, clamps counts `1..60`, validates odds `1.01..100`, validates confidence `0.05..0.99`, normalizes market names, reconciles `RequestedTotalCount` when per-market counts are set, and forces `UniqueFixtures = false` when `RequireSameFixtureMarkets == true`), mark `ParsedByLlmRouter = true`, and return WITHOUT emitting a scary "semantic fallback" warning note!
      - If null/timeout/exception: seamlessly return the deterministic parse.
    - **Step 3 (Upgrade `ParseDeterministic` offline fallback):**
      - Add `"each"` distributor regex (`@"\b(?<count>\d{1,3}|couple|few|several|handful)\b(?:\s+\w+){0,3}\s+each\b"`): when matched alongside `>= 2` mentioned markets, assign `Count = resolvedCount, ExplicitCount = true` to **every** mentioned market and `RequestedTotalCount = resolvedCount * markets.Count` (clamped at `MaxRequestedCandidates = 60`).
      - Add `Over0.5HT` patterns to `MarketMentionRegex`, `ExplicitMarketCountRegex`, `SameFixtureMarketPairRegex`, and `NormalizeMarketCategory`.
      - Add basic deterministic league-exclusion / odds-ceiling / confidence-floor extraction as offline backup.
  - **VERIFY:** `ParseDeterministic` handles `"10 BANKER picks each from over 1.5, straight win, btts, and over 2.5"` → 4 slices of 10 = 40 total (`SafetyBias = "safer"`, `UniqueFixtures = true`), AND `ParseAsync` prefers the LLM router result when configured while falling back gracefully when stub returns `null`.

---

### Phase 3 (P1): Rich Filtering & Scarcity-First Unique-Fixture Slicing in `AiChatContextBuilder`
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `testing-patterns`  
> **Depends on:** Phases 1, 2

- [ ] **3.1 Apply Rich Filters in `AiChatContextBuilder.BuildSelection`**
  - **Files:** `AiChatContextBuilder.cs`
  - **INPUT:** `AiChatNormalizedRequest` with new filter properties.
  - **OUTPUT:**
    - Apply deterministic filter pipeline right after scope/bookable filtering:
      - `IncludeLeagues`: keep candidates whose `League` matches any included league (case-insensitive substring / normalized alias match, e.g., `"Premier League"`, `"EPL"`).
      - `ExcludeLeagues`: exclude candidates matching any excluded league.
      - `KickoffAfterLocal` / `KickoffBeforeLocal`: compare against `candidate.MatchLocalTime` (parsed from `KickoffTime` / `MatchDateTimeUtc` converted to local time).
      - `MinOdds` / `MaxOdds`: filter on `candidate.EstimatedOdds` (skip candidates lacking odds only if an explicit odds bound was requested).
      - `MinConfidence`: filter on `(double)candidate.ConfidenceScore >= request.MinConfidence`.
    - Also add `"Over0.5HT"` to `GetMarketDisplayName`, `ToCartMarket`, `GetOrderedMentionedMarkets`, and `CalculateRankingScore` (`SafetyBias = "safer"` gives `Over0.5HT` a `+22` banker boost alongside `Over1.5Goals` `+25` and `StraightWin` `+20`!).
    - Surface clear, user-friendly filter explanation & zero-match messages when strict filters leave 0 matches (e.g., *"No bookable picks on today's card matched your filters (exclude Serie A, kickoff after 18:00, odds <= 1.60)."*).
  - **VERIFY:** Unit tests cover every filter individually and in combination.

- [ ] **3.2 Implement Scarcity-First Unique-Fixture Allocation**
  - **Files:** `AiChatContextBuilder.cs`
  - **INPUT:** `SelectRequestedMarketSlices` & `SelectRequestedCandidates` (currently greedy in prompt order, deduplicating only by `ActionKey`).
  - **OUTPUT:**
    - When `request.UniqueFixtures && !request.RequireSameFixtureMarkets`:
      - Maintain `seenFixtureKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)` using `BuildSameFixtureGroupKey(candidate)`.
      - Order `requestedMarketSlices` by **eligible candidate count ascending** (scarcest market picks first!), keeping original slice order as tie-breaker.
      - For each slice, pick top-ranked candidates whose `ActionKey` AND `FixtureKey` have not been used yet, up to `slice.Count`.
      - During `FlexibleMix` backfill (when `ExplicitCount == false`), also enforce `seenFixtureKeys.Add(...)` so backfilled picks never duplicate a fixture!
      - Re-sort final `selected` list into the user's original requested market order (with highest-ranked picks first inside each market) so the response reads cleanly in the order the user asked.
      - When a market has a shortfall specifically caused by fixture deduplication (e.g., enough total predictions existed, but some collided with scarcer markets), append a helpful shortfall warning noting unique-fixture exclusivity.
    - When `request.UniqueFixtures == false` or `request.RequireSameFixtureMarkets == true`: keep `ActionKey`-only deduplication so same-fixture doubles work identically to today.
  - **VERIFY:** Unit test constructs the exact starvation scenario (10 `Over 2.5` fixtures overlapping with `Over 1.5`'s top picks) and proves Scarcity-First delivers `40/40` unique fixtures with `0` duplicate fixtures!

---

### Phase 4 (P1): Advisor Dynamic Token Scaling, Streaming Progress & Anti-Truncation Guards
> **Agents:** `backend-specialist` + `frontend-specialist` | **Skills:** `clean-code`, `frontend-design`  
> **Depends on:** Phases 2, 3

- [ ] **4.1 Pass `AiChatIntentRouterContext` & Enforce Unique Fixtures in `AiAdvisorService.cs`**
  - **Files:** `AiAdvisorService.cs`
  - **INPUT:** `GetAdviceAsync` (lines 166–185), `BuildChatSystemPrompt`, `CompleteChatAsync` (line 532), `ParseAiChatResponse` (lines 3630–3705).
  - **OUTPUT:**
    - Build `AiChatIntentRouterContext` from `candidateCatalog` (distinct today leagues + `DateTimeProvider.GetLocalTime()` + session working slip/last intent) and pass into `_requestParser.ParseAsync(...)`.
    - **Dynamic `maxTokens` scaling:** Replace hardcoded `4000` with `Math.Clamp(2800 + (selection.Candidates.Count * 120), 4000, 8192)` so a 40-pick JSON response never truncates mid-object!
    - **Concise mode for large slates (`selection.Candidates.Count > 15`):** Inject a system-prompt rule: *"Because this slip has >15 picks, keep each recommendation's `explanation` to 1 crisp sentence (max 15 words) and organize `message` with clean per-market summary bullets so the full JSON completes cleanly."*
    - **Bounded insight enrichment timeout:** Wrap `_footballInsightService.GetInsightsAsync` in a linked `CancellationTokenSource` (~12s budget) so a 40-pick request never stalls past the HTTP timeout if an upstream stats provider is slow (already-fetched insights still apply; unenriched picks gracefully use AppCoreStrength).
    - **Unique-fixture enforcement in `ParseAiChatResponse`:** When `selection.NormalizedRequest.UniqueFixtures && !selection.NormalizedRequest.RequireSameFixtureMarkets`, also guard against the LLM somehow returning two `ActionKey`s from the same fixture.
    - **Suppress noisy fallback note on LLM-first turns:** Only surface a parser warning when `UsedSemanticFallback` happened on a degraded path, NOT on normal `ParsedByLlmRouter == true` turns (still show helpful `InterpretationNotes` when a constraint was inferred, e.g., `"evening -> kickoff >= 17:00"`).
  - **VERIFY:** Integration test verifies a 40-candidate mock LLM response parses all 40 actions with zero truncation and zero duplicate fixtures.

- [ ] **4.2 Progressive Thinking Stages & 90s Timeout in `AiChat.cshtml`**
  - **Files:** `MatchPredictor.Web/Pages/AiChat.cshtml`, `AiAdvisorService.cs` (`StreamAdviceAsync`)
  - **INPUT:** Single `"Analyzing match dynamics..."` event + 60s frontend `AbortController` timeout.
  - **OUTPUT:**
    - Bump frontend `AbortController` timeout from `60000` → `90000` ms (gives headroom for 40-pick multi-market requests with web search / insights).
    - Keep `thinking` banner descriptive (`"Understanding your request, filtering today's card, and ranking picks..."`).
  - **VERIFY:** Manual / automated UI check confirms streaming renders cleanly without premature 60s aborts.

---

## 6. Pitfalls & Concrete Resolutions Register

| # | Pitfall | Why It Happens | Concrete Resolution Built Into Plan |
| --- | --- | --- | --- |
| **1** | **Prompt injection / secret extraction hits the LLM router** | Moving LLM parsing first could send adversarial prompts straight to the LLM before security checks. | **Phase 2.2** runs `AiSecurityGuardrailService` + deterministic `SecurityRefusal` pre-gate FIRST — malicious prompts are rejected in `<5ms` with zero LLM calls. |
| **2** | **40-pick LLM JSON truncates at `maxTokens = 4000`** | 40 picks × ~100 tokens each + prose exceeds 4,000 tokens, causing `TryParseChatModelResponse` to fail and drop the whole response to a generic fallback. | **Phase 4.1** dynamically scales `maxTokens` up to `8192` based on `selection.Candidates.Count` AND instructs concise ≤15-word per-pick explanations whenever `Candidates.Count > 15`. |
| **3** | **Greedy market slicing starves scarce markets under `UniqueFixtures = true`** | Taking top 10 `Over 1.5` picks first locks fixtures that `Over 2.5` or `BTTS` desperately needed, causing artificial shortfalls. | **Phase 3.2** sorts requested slices by available supply ascending (**Scarcity-First Allocation**) before locking `FixtureKey`, then restores display order. |
| **4** | **LLM router adds latency or hangs on slow provider** | Adding a second sequential LLM call could push total response time past the browser's timeout. | **Phase 2.1 & 4.2** force `ModelTier.Fast` + `ReasoningEffort = "none"` + `TimeoutSeconds = 8` on the router (typically ~250–450ms), bound football insight enrichment to `12s`, bump browser timeout to `90s`, and fall back immediately to `ParseDeterministic` on timeout/error. |
| **5** | **LLM router hallucinates invalid league names, markets, or entity terms** | User says `"EPL"` while DB stores `"English Premier League"`, or LLM puts `"banker"` into `EntityTerms` (killing all results). | **Phase 2.1 & 2.2** pass today's exact `AvailableLeaguesToday` list into the router prompt AND run every LLM output through `SanitizeRequest()` to strip generic tokens, normalize markets, and clamp ranges. |
| **6** | **Breaking existing `AiChatRequestParserTests` / `StubSchemaFallbackService`** | Existing tests expect `ParseAsync` to work when `IAiChatSchemaFallbackService` returns `null`, and expect `ParseDeterministic` behavior to stay intact. | **Phase 1.1 & 2.2** keep backward-compatible default parameters on `TryParseAsync` and fall back seamlessly to `ParseDeterministic` whenever the router returns `null`. |
| **7** | **Default `UniqueFixtures = true` breaks same-fixture double queries** | Prompts like *"Which matches are listed under both BTTS and Over 2.5?"* explicitly WANT the same fixture across two markets. | **Phase 2.2 & 3.2** automatically force `UniqueFixtures = false` whenever `RequireSameFixtureMarkets == true` (or when the user asks to allow duplicates). |
| **8** | **External Football Insight enrichment times out on 40 candidates** | Fetching live external insights for 40 fixtures in one request can bottleneck latency. | **Phase 4.1** caps insight enrichment with a `12s` linked cancellation token so partial/fast insights apply without ever stalling the user's chat response. |
| **9** | **Misleading "semantic fallback" warning shown on every chat turn** | Existing line 59 of `AiChatRequestParser.cs` appends `"Interpreted this request through semantic fallback..."` whenever `TryParseAsync` succeeds. | **Phase 2.2 & 4.1** introduce `ParsedByLlmRouter` separate from `UsedSemanticFallback`, keeping normal responses clean and only showing interpretation notes when helpful (e.g., inferred time windows or shortfalls). |
| **10** | **`Over0.5HT` missing from `AiChatContextBuilder` & `AiChatSchemaFallbackService`** | Our earlier Over 0.5 HT rollout wired `AiChatRequestParser.NormalizeMarketCategory`, but `AiChatSchemaFallbackService` prompt & `AiChatContextBuilder` helpers still listed only 7 markets. | **Phase 2.1, 2.2 & 3.1** add `Over0.5HT` across the LLM router prompt, regex fallback, `GetMarketDisplayName`, `ToCartMarket`, `GetOrderedMentionedMarkets`, and `"safer"` banker scoring. |

---

## 7. Phase X: Verification Checklist (Complete — 2026-12-06)

- [x] **Build:** `dotnet build MatchPredictor.Web/MatchPredictor.Web.csproj` succeeded with 0 errors.
- [x] **New Unit Tests (`AiChatIntentRouterAndFilterTests.cs`):** All 12 new tests passed (including `"10 BANKER picks each..."`, Scarcity-First 40-pick unique allocation, rich filters, same-fixture double query, security pre-gate, trivial booking pre-gate, router timeout fallback, `Over0.5HT`, dynamic `maxTokens` scaling, and `ModelOverride` payload).
- [x] **Existing Regression Suites:**
  - `dotnet test MatchPredictor.Tests.Unit` — **501/501 passed**.
  - `dotnet test MatchPredictor.Tests.Integration --filter "FullyQualifiedName~AiChat|FullyQualifiedName~AiAdvisor"` — **154/154 passed**.
- [x] **Security Scan:** `python3 .agent/skills/vulnerability-scanner/scripts/security_scan.py .` — zero new warnings or secrets introduced.
