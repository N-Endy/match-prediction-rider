# Implementation Plan: AI Chat Curated Slips, Rollover Engine & Full Wiring Overhaul

> **Project Type:** `WEB` (ASP.NET Core / .NET 10, EF Core + PostgreSQL, OpenAI-Compatible Gemini/OpenAI/Groq LLM Client, Razor Pages + Vanilla JS)  
> **Plan Slug:** `aichat-curated-slips-and-rollover.md`  
> **Status:** Complete (Phase X Verified — 2026-12-23)  

---

## 1. Overview & Locked Decisions

### Goal
Transform MatchPredictor's AI Chat ("Nelson") from a fragmented pipeline (where rollovers, value bets, match discussions, and slip refinements bypass the LLM into robotic templates, multi-turn context traps silently discard 95% of today's card, `IAiLlmRouter` is dead code, and only one flat list of picks can be returned) into a **tipster-grade, bankroll-aware curated slip & rollover strategist** — delivering rich, structured, multi-slip and rollover responses (e.g., ₦1,000 → ₦100,000 rollover plans with exact Day-by-Day tables + a grounded, bookable Day 1 slip, or multi-tier Safe/Balanced/Value slip bundles) while maintaining **100% database grounding, exact C# math, anti-hallucination validation, and offline fallback**.

### Locked Architectural Decisions ("Best for Both App & User")
1. **Deterministic Math + Grounded Curation + LLM Strategist (Hybrid Architecture):**
   - **C# owns all exact math and hard safety gates:** rollover compounding schedules, daily target odds, payout projections, risk/cold-pocket/publish filtering, joint win-probability slip optimization, and anti-hallucination `ActionKey` verification.
   - **The Advisor LLM owns tipster curation, synthesis & presentation:** explaining why each slip's legs fit together, presenting the rollover roadmap + staking/profit-banking rules, highlighting variance/risks, and writing grounded per-leg reasoning citing model probabilities, signal alignment, EV edges, and `footballInsight` form/H2H stats.
   - Deterministic templates remain strictly as **offline / API-failure fallbacks**, never as the primary path when an LLM is configured.
2. **Multi-Slip Structured Contract (`Slips[]`) + Backward Compatibility:**
   - Extend `AiChatResponse` and `AiChatStreamChunk` with an optional `Slips: List<AiChatCuratedSlip>` array (while continuing to populate flattened `Actions` for legacy clients and existing tests).
   - Each curated slip renders as its own card in `AiChat.cshtml` with its own title, risk badge, combined odds, projected return (when stake is known), strategy note, leg cards, and **independent "Add Slip & Open"** button.
3. **Rollover Challenge Engine (Smart Dual-Pace Defaults):**
   - When a user requests a bankroll rollover without specifying days (e.g., *"rollover from ₦1,000 to ₦100,000"*), `AiChatSlipCuratorService` computes the exact multiplier (`100x`), defaults to a **recommended balanced pace (7 days @ ~1.93 odds/day)**, also includes a **safer alternative pace (10 days @ ~1.59 odds/day)** plus a **profit-locking checkpoint** (e.g., banking initial stake / partial profit mid-challenge), and **immediately curates a grounded, bookable Day 1 slip** from today's card — no unnecessary clarifying round-trip!
   - When a user specifies days or daily odds (e.g., *"5-day rollover"* or *"2 odds rollover"*), the engine honors their exact parameters.
4. **Provider-Aware Model Tiering (`IAiLlmRouter` Activated):**
   - Keep `AiChatSchemaFallbackService` (intent router) pinned to `ModelTier.Fast` (`temperature = 0.0`, `ReasoningEffort = "none"`, 8s timeout).
   - Wire `_llmRouter` into `AiAdvisorService.CompleteChatAsync` so curated slips, rollovers, multi-tier bundles, value analysis, and match discussions automatically route to `ModelTier.DeepReasoning` (e.g., `gemini-3.8-pro`), while simple Q&A/help stays on `ModelTier.Fast`. Fix `AiLlmRouter.ResolveModelForTier` to be provider-aware (Gemini / OpenAI / Groq).
5. **Fix Every Discovered AI Chat Wiring Bug in the Same Rollout:**
   - Fix Turn-2 `IsSessionFollowUpPrompt` silent card-clipping bug.
   - Fix `FindBestRolloverCombo` leg-padding bias, missing safety gates, and `1 << N` integer bitmask overflow.
   - Add `POST /api/ai/chat/reset` so "New Chat" resets server-side `AiChatSessionStore`.
   - Upgrade `formatMessageHtml` in `AiChat.cshtml` to safely render Markdown tables, headings, lists, and dividers (while staying 100% XSS-escaped and Jint-compatible).
   - Widen DB prediction load window to `today + 3 days` so late-night users can ask for tomorrow/weekend slips without affecting default `"today"` scope.
   - Upgrade `StreamAdviceAsync` to emit real pipeline stage updates and remove the 10ms/word artificial lag.

---

## 2. Tech Stack & Architectural Design

### Tech Stack (Existing — Zero New External Dependencies)
- **Backend:** ASP.NET Core / .NET 10, EF Core + PostgreSQL, `IDistributedCache` session store, OpenAI-compatible HTTP client (`Gemini` / `OpenAI` / `Groq`).
- **Frontend:** Razor Pages (`AiChat.cshtml`), Vanilla JS (ES2020 compatible with `Jint` unit harness), CSS in `wwwroot/css/site.css` (palette: emerald `#10b981`, cyan `#38bdf8`, amber `#f59e0b`, crimson `#ef4444`, dark slate — zero purple/violet).
- **Testing:** xUnit (`MatchPredictor.Tests.Unit`, `MatchPredictor.Tests.Integration`), Jint JS tests (`AiChatPageScriptTests`).

### 2.1 Upgraded End-to-End Request Flow

```mermaid
flowchart TD
    UI["AiChat.cshtml<br/>POST /api/ai/chat/stream | /reset"] --> CTL["AiChatController<br/>Auth Ticket · Rate Limit · SSE Keepalive"]
    CTL --> SEC["1. Single Security Pre-Gate (0 LLM cost)<br/>ValidateInboundPrompt + Trivial Booking Check"]
    SEC --> LOAD["2. Load Predictions Window (today-7d .. today+3d)<br/>+ Pricing + Feature Contributions + Session State"]
    LOAD --> RTR["3. LLM-First Intent Router (ModelTier.Fast, 8s)<br/>Extracts: Markets, Rich Filters, SlipArchetype,<br/>StartingStake, TargetPayout, Currency, RolloverDays,<br/>RequestedSlipCount, ReferencedContextMode"]
    RTR --> CTX["4. Context Resolution (FIXED)<br/>Narrow to Session Candidates ONLY when<br/>Intent=WorkingSlipRefinement/Settlement OR<br/>Explicit ReferencedContextMode"]
    CTX --> SEL["5. AiChatContextBuilder + AiChatSlipCuratorService<br/>- Rollover Roadmap Math (exact compounding + checkpoints)<br/>- Archetype Safety Gating (Banker/Rollover/Balanced/Value/HighOdds)<br/>- Joint-Probability Combo Optimizer (no bitmask overflow)<br/>- Multi-Slip Unique-Fixture Allocation"]
    SEL --> INS["6. Football Insight Enrichment (bounded 12s)<br/>+ 75/25 Blended Re-Ranking + Episodic Memory"]
    INS --> TIER["7. Provider-Aware IAiLlmRouter<br/>DeepReasoning for Rollovers / Multi-Slips / Discussion / Value<br/>Fast for simple Q&A"]
    TIER --> LLM["8. Main Advisor LLM (Mode-Aware System Prompt)<br/>Mode A: Curated Slip & Rollover Strategist<br/>Mode B: Tactical Match & Value Analyst<br/>Mode C: Large Slate Concise Mode (>15 picks)"]
    LLM --> VAL["9. Anti-Hallucination & Multi-Slip Validator<br/>Verify every ActionKey in Slips[] & Actions[]<br/>Recompute exact CombinedOdds & PotentialReturn in C#"]
    VAL --> SAVE["10. Persist Session State (2500-char history +<br/>ActiveRolloverPlan + ActiveSlips + WorkingSlip)"]
    SAVE --> SSE["11. Real Stage SSE Stream<br/>thinking(stages) -> text(chunks) -> slip/action -> metadata -> done"]
```

### 2.2 Rollover Roadmap Math & Archetype Curation Rules (`AiChatSlipCuratorService`)

#### Exact Rollover Math (Deterministic in C#)
Given `StartingStake` ($S_0 > 0$) and `TargetPayout` ($S_T > S_0$), multiplier $M = S_T / S_0$:
- **Default Pace Selection** (when `RolloverDays` and `TargetCombinedOdds` are both omitted):
  - Compute **Primary (Recommended) Plan**: pick day count $D_1 = \text{Clamp}(\lceil \log_{1.95}(M) \rceil, 3, 14)$ so daily required odds $r_1 = M^{1/D_1}$ sits cleanly in the sweet spot `1.65–2.05` (e.g., `₦1,000 → ₦100,000` ⇒ $M = 100$ ⇒ **7 days @ 1.93 odds/day**).
  - Compute **Safer Alternative Plan**: pick $D_2 = \text{Clamp}(\lceil \log_{1.60}(M) \rceil, D_1 + 2, 16)$ (e.g., `100x` ⇒ **10 days @ 1.59 odds/day**).
  - Generate exact **Day-by-Day Table** (`Day`, `StartStake`, `TargetOdds`, `ProjectedReturn`, `MilestoneNote`) with a **Safety / Profit-Lock Checkpoint** around Day $\lceil D/2 \rceil + 1$ (e.g., *"Bank original ₦1,000 stake + lock partial profit so you play risk-free from Day 5 onward"*).
- **Explicit Days or Daily Odds:**
  - If user specifies `RolloverDays` ($D$): $r = M^{1/D}$ (with a realistic risk warning if $r > 3.0$).
  - If user specifies daily `TargetCombinedOdds` ($r > 1.05$): $D = \lceil \ln(M) / \ln(r) \rceil$.

#### Slip Archetype Safety Gates & Scoring (Fixes `FindBestRolloverCombo`)
Instead of summing `qualityScore` across legs (which rewarded bloated slips), every candidate slip is scored by:
$$\text{SlipScore} = \underbrace{\left(\prod_{i=1}^{k} P_i^{\text{blended}}\right) \times 100}_{\text{Joint Win Probability}} + \underbrace{\overline{Q}_{\text{leg}} \times 0.45}_{\text{Mean Leg Quality}} - \text{OddsDeviationPenalty} - \text{LegVariancePenalty} + \text{LeagueDiversityBonus}$$

| Archetype | Allowed Markets | Hard Safety Gates | Target Odds Band | Max Legs |
| --- | --- | --- | --- | --- |
| **Rollover / Banker** | `Over1.5Goals`, `DoubleChance`, `Over0.5HT`, high-conviction `StraightWin` (NO `Draw`) | `RecommendPublish == true`, `RiskLevel != "high"`, `!ColdPocketWarning`, `Confidence >= Threshold + 0.08`, `Odds <= 1.75` | Daily target (default `1.60–2.05`) | 2–3 |
| **Safe / Low-Risk** | `Over1.5Goals`, `DoubleChance`, `Over0.5HT`, `StraightWin` | `RecommendPublish == true`, `RiskLevel != "high"`, `!ColdPocketWarning` | `1.80–2.50` | 2–4 |
| **Balanced Acca** | All non-Draw + high-confidence `BTTS` / `Over2.5Goals` | `RecommendPublish == true`, `RiskLevel != "high"` | `3.00–5.50` | 3–5 |
| **Value / +EV** | Any market with positive edge | `EdgePoints > 0`, `RecommendPublish == true` | `2.50–8.00` | 2–5 |
| **High-Odds / Longshot** | All markets (including `Draw`, `BTTS`, `Over2.5Goals`) | Published current card, positive margin | `8.00–25.00` (or user target) | 4–8 |

- **Safe Solver Cap:** Candidate pool per slip optimization is strictly capped at `16` top-ranked unique fixtures (so `1 << 16 = 65,536` iterations max — `< 2ms`, zero integer overflow risk ever!). For `maxLegs > 5` or high-odds slips, use a clean greedy-beam combo builder.
- **Multi-Slip Bundle De-duplication:** When building a multi-tier bundle (e.g., *"Give me Safe, Balanced, and High-Odds slips"*), prefer disjoint fixtures across slips when supply allows, and transparently note any anchor overlap if the day's card is small.

### 2.3 New / Extended Domain Contracts

- **`AiChatNormalizedRequest` additions (all optional/nullable for zero-migration session compatibility):**
  - `decimal? StartingStake`
  - `decimal? TargetPayout`
  - `string Currency` (default `""`, e.g., `"NGN"`, `"USD"`, `"GBP"`, `"EUR"`)
  - `int? RolloverDays`
  - `string SlipArchetype` (`""`, `"rollover_plan"`, `"safe_banker"`, `"balanced_acca"`, `"value_slip"`, `"high_odds"`, `"multi_tier_bundle"`)
  - `int? RequestedSlipCount` (clamped `1..4`)
- **`AiChatCuratedSlip` (NEW in `MatchPredictor.Domain/Models/AiChatCuratedSlip.cs`):**
  - `string SlipId` (e.g. `"slip-1"`)
  - `string Title` (e.g. `"Day 1 Rollover Slip — Safe Anchor"`)
  - `string Archetype` (`"rollover"`, `"banker"`, `"balanced"`, `"value"`, `"aggressive"`)
  - `string RiskLabel` (`"Low Risk"`, `"Moderate Risk"`, `"High Variance"`)
  - `double? TargetOdds`
  - `double? EstimatedCombinedOdds`
  - `decimal? SuggestedStake`
  - `decimal? EstimatedReturn`
  - `string? CurrencySymbol`
  - `string StrategyNote`
  - `List<AiChatAction> Actions`
- **`AiChatRolloverPlan` (NEW in `MatchPredictor.Domain/Models/AiChatRolloverPlan.cs`):**
  - `decimal StartingStake`, `decimal TargetPayout`, `string CurrencySymbol`, `double TotalMultiplier`
  - `int PrimaryDays`, `double PrimaryDailyOdds`, `int CurrentDay` (default `1`)
  - `int? SaferAlternativeDays`, `double? SaferAlternativeDailyOdds`
  - `string CheckpointAdvice`
  - `List<AiChatRolloverStep> Steps` (`Day`, `StartStake`, `TargetOdds`, `ProjectedReturn`, `Note`)
- **`AiChatResponse` & `AiChatStreamChunk` additions:**
  - `AiChatResponse`: add `List<AiChatCuratedSlip> Slips { get; set; } = [];` and `AiChatRolloverPlan? RolloverPlan { get; set; }`.
  - `AiChatStreamChunk`: add `AiChatCuratedSlip? Slip { get; set; }` and `AiChatRolloverPlan? RolloverPlan { get; set; }`.
- **`AiChatSessionState` additions:**
  - `AiChatRolloverPlan? ActiveRolloverPlan { get; set; }`
  - `List<AiChatCuratedSlipSummary> ActiveSlips { get; set; } = [];`

---

## 3. Success Criteria (Definition of Done)

- [x] **Rollover Experience:** Asking *"Build a rollover from N1000 to N100000"* (or *"₦1,000 to ₦100,000 in 10 days"*) immediately returns:
  - An exact C#-verified Day-by-Day compounding roadmap rendered as a clean HTML table + safer alternative pace + profit-banking checkpoint.
  - A grounded, bookable **Day 1 Rollover Slip** card (all legs `RecommendPublish == true`, non-high-risk, unique fixtures, exact combined odds & projected Day 1 return) with a one-click **"Add Slip & Open"** button.
  - Persisted `ActiveRolloverPlan` in `AiChatSessionState` so follow-ups like *"give me the 10-day safer version"* or *"swap leg 2"* work seamlessly.
- [x] **Multi-Slip Curation:** Asking *"Give me 3 different slips today: safe banker, balanced 4 odds, and a high-odds value slip"* returns 3 distinct `Slips[]` cards in one response, each with its own risk badge, combined odds, rationale, and independent **"Add Slip & Open"** button (never colliding into one giant cart unless clicked).
- [x] **Zero Silent Context Traps:** On Turn 2 after any pick request, asking *"Give me a rollover that turns ₦1,000 into ₦100,000"* or *"Give me 5 picks for this evening"* searches the **entire published card**, NOT just the previous turn's 3–5 matches.
- [x] **No Robot-Bypass on Core Intents:** Rollovers, Value Bets (honoring requested count & markets), Match Discussions, and Working Slip Refinements all flow through the Advisor LLM when configured (with deterministic offline fallback intact).
- [x] **Active Provider-Aware `IAiLlmRouter`:** Complex slip curation, rollovers, and match analysis route to `ModelTier.DeepReasoning` via `CompleteChatAsync(modelOverride: ...)`; intent router stays on `ModelTier.Fast`.
- [x] **Rollover Optimizer Safety & Math:** Zero `1 << N` overflow even on 40-leg working slips; joint-probability scoring favors clean 2–3 leg combos over bloated 4–6 leg padding; zero high-risk/cold-pocket legs in rollover/banker slips.
- [x] **Server-Side Reset:** Clicking **New Chat** calls `POST /api/ai/chat/reset`, wiping server-side `AiChatSessionStore` cleanly.
- [x] **Rich Safe Markdown:** `AiChat.cshtml` safely renders escaped Markdown tables, `##`/`###` headings, bullet/numbered lists, blockquotes, bold/italic/code, and passes `AiChatPageScriptTests` (Jint XSS + contract tests).
- [x] **Tomorrow / Weekend Visibility:** Published fixtures up to `today + 3 days` are queryable when user asks for `"tomorrow"` / `"weekend"` (while default `"today"` scope remains unchanged).
- [x] **Real Stage Streaming:** `StreamAdviceAsync` emits live stage progress events, removes duplicate inbound security validation, and streams smooth text chunks without artificial 10ms/word lag.
- [x] **All Tests & Audits Pass:** Existing unit & integration tests + new tests for every phase pass 100%, zero regressions, and `security_scan.py` passes cleanly.

---

## 4. Affected File Map (File Structure)

| Project | Files to Create / Modify |
| --- | --- |
| **Domain** | **NEW:** `Models/AiChatCuratedSlip.cs`, **NEW:** `Models/AiChatRolloverPlan.cs`, **MODIFY:** `Models/AiChatNormalizedRequest.cs`, `Models/AiChatResponse.cs`, `Models/AiChatStreamChunk.cs`, `Models/AiChatSessionState.cs`, `Interfaces/IAiLlmRouter.cs` |
| **Infrastructure** | **NEW:** `Services/AiChatSlipCuratorService.cs`, **MODIFY:** `Services/Llm/AiLlmRouter.cs`, `Services/AiChatSchemaFallbackService.cs`, `Services/AiChatRequestParser.cs`, `Services/AiChatContextBuilder.cs`, `Services/AiChatSessionStore.cs`, `Services/AiAdvisorService.cs` |
| **Web** | **MODIFY:** `Program.cs` (register `AiChatSlipCuratorService`), `Api/AiChatController.cs` (add `POST /api/ai/chat/reset`), `Pages/AiChat.cshtml` (rich Markdown renderer, multi-slip cards, rollover roadmap widget, real reset, new starter chips), `wwwroot/css/site.css` (curated slip cards, rollover table, risk badges — no purple) |
| **Tests** | **NEW:** `MatchPredictor.Tests.Unit/AiChatSlipCuratorAndRolloverTests.cs`, **MODIFY:** `MatchPredictor.Tests.Unit/AiChatIntentRouterAndFilterTests.cs`, `MatchPredictor.Tests.Integration/AiAdvisorServiceTests.cs`, `MatchPredictor.Tests.Integration/AiChatControllerTests.cs`, `MatchPredictor.Tests.Integration/AiChatPageScriptTests.cs` |

---

## 5. Phased Task Breakdown

### Phase 1 (P0): Domain Contracts, Provider-Aware LLM Router & Session Store Reset
> **Agent:** `backend-specialist` | **Skills:** `clean-code`, `api-patterns`  
> **Dependencies:** None (Foundation)

- [ ] **1.1 Add Curated Slip & Rollover Domain Contracts**
  - **Files:** `AiChatCuratedSlip.cs` (new), `AiChatRolloverPlan.cs` (new), `AiChatNormalizedRequest.cs`, `AiChatResponse.cs`, `AiChatStreamChunk.cs`, `AiChatSessionState.cs`
  - **INPUT:** Current single-slip Domain models.
  - **OUTPUT:**
    - Add `AiChatCuratedSlip`, `AiChatRolloverPlan`, `AiChatRolloverStep`, and `AiChatCuratedSlipSummary`.
    - Add optional properties (`StartingStake`, `TargetPayout`, `Currency`, `RolloverDays`, `SlipArchetype`, `RequestedSlipCount`) to `AiChatNormalizedRequest`.
    - Add `Slips` + `RolloverPlan` to `AiChatResponse` and `Slip` + `RolloverPlan` to `AiChatStreamChunk`.
    - Add `ActiveRolloverPlan` + `ActiveSlips` to `AiChatSessionState`.
  - **VERIFY:** `dotnet build MatchPredictor.Domain/MatchPredictor.Domain.csproj` succeeds with 0 warnings/errors.

- [ ] **1.2 Upgrade `IAiLlmRouter` to Provider-Aware Routing**
  - **Files:** `IAiLlmRouter.cs`, `AiLlmRouter.cs`
  - **INPUT:** Current Gemini-hardcoded `ResolveModelForTier(ModelTier, string)`.
  - **OUTPUT:**
    - Add provider-aware overload `ResolveModelForTier(ModelTier tier, string provider, string defaultModel)` (keep old signature delegating for backward compatibility).
    - Handle Gemini (`flash` ↔ `pro`), OpenAI (keep configured model / mini-vs-full), and Groq cleanly without cross-provider model contamination.
    - Expand `DetermineTier` to map `rollover_plan`, `curated_slips`, `multi_tier_bundle`, `value_bet_request`, `match_discussion`, `mixed_market_recommendation`, and `working_slip_refinement` to `ModelTier.DeepReasoning`.
  - **VERIFY:** Unit tests verify Fast vs DeepReasoning resolution across Gemini, OpenAI, and Groq without cross-provider leaks.

- [ ] **1.3 Upgrade `AiChatSessionStore` (Reset Method + Memory Cap + Working-Slip Persistence)**
  - **Files:** `AiChatSessionStore.cs`, `AiChatController.cs`
  - **INPUT:** 1,000-char truncated history, missing reset, incomplete working-slip mode list.
  - **OUTPUT:**
    - Add `Task ResetAsync(string sessionId, CancellationToken ct)` to `IAiChatSessionStore` / `AiChatSessionStore` (calls `_cache.RemoveAsync(GetSessionCacheKey(sessionId), ct)`).
    - Add `POST /api/ai/chat/reset` in `AiChatController.cs` (respecting existing auth ticket & rate-limit wiring).
    - Raise `MaxMessageLength` from `1000` → `2500` in `AiChatSessionStore` (and matching constant in `AiAdvisorService`).
    - Persist `WorkingSlipActionKeys` & `WorkingSlipPredictionIds` for all slip-producing modes (`recommend_picks`, `mixed_market_recommendation`, `working_slip_refinement`, `rollover_plan`, `curated_slips`, `value_bet_request`), plus persist `ActiveRolloverPlan` and `ActiveSlips`.
  - **VERIFY:** Integration test verifies `POST /api/ai/chat/reset` clears prior history, working slip, and pending rollover state.

---

### Phase 2 (P0): Upgrade Intent Router & Parser for Bankroll, Rollovers & Multi-Slip Archetypes
> **Agent:** `backend-specialist` | **Skills:** `clean-code`, `testing-patterns`  
> **Dependencies:** Phase 1

- [ ] **2.1 Extend `AiChatSchemaFallbackService` (LLM-First Intent Router)**
  - **Files:** `AiChatSchemaFallbackService.cs`
  - **INPUT:** Current router prompt (only knows `targetCombinedOdds`, no stakes/rollover plans/multi-slips).
  - **OUTPUT:**
    - Add JSON keys: `startingStake`, `targetPayout`, `currency`, `rolloverDays`, `slipArchetype`, `requestedSlipCount`.
    - Add clear few-shot examples in the system prompt:
      - *"rollover from N1000 to N100000"* → `slipArchetype="rollover_plan"`, `startingStake=1000`, `targetPayout=100000`, `currency="NGN"`, `actionDirective="rollover_plan"`, `safetyBias="safer"`.
      - *"give me 3 slips: safe banker, balanced 4 odds, and a high odds slip"* → `slipArchetype="multi_tier_bundle"`, `requestedSlipCount=3`, `uniqueFixtures=true`.
      - *"5 safe banker picks for tomorrow"* → `scope="tomorrow"`, `slipArchetype="safe_banker"`, `safetyBias="safer"`.
    - Explicit rule for `referencedContextMode`: ONLY set `"working_slip"` or `"last_recommendations"` when the user is actually editing/referencing the prior slip — NEVER just because the prompt contains `"this"`, `"that"`, or `"last"`!
    - Include `activeRolloverPlan` summary in `routerContext` payload so follow-ups like *"make it 10 days instead"* or *"give me Day 1 backup"* route cleanly.
  - **VERIFY:** Unit tests verify accurate JSON deserialization for Naira/USD/GBP stakes, rollover plans, multi-slip bundles, and explicit vs non-follow-up `"that"`/`"this"` prompts.

- [ ] **2.2 Upgrade `AiChatRequestParser` Deterministic Fallback & Sanitizer**
  - **Files:** `AiChatRequestParser.cs`
  - **INPUT:** Current deterministic fallback and `SanitizeRequest`.
  - **OUTPUT:**
    - Add deterministic regex extraction for bankroll rollover targets (`"N1000 to N100000"`, `"₦5,000 to ₦50,000 in 5 days"`, `"$50 to $500"`), currency symbol normalization (`N`/`₦`/`NGN` → `NGN`, `$`/`USD` → `USD`, `£` → `GBP`, `€` → `EUR`), `RolloverDays` (`2..30`), `SlipArchetype`, and `RequestedSlipCount` (`1..4`).
    - Update `SanitizeRequest` to clamp stakes (`> 0`), validate `TargetPayout > StartingStake`, clamp `RolloverDays` (`2..30`), clamp `RequestedSlipCount` (`1..4`), and allow `"tomorrow"` / `"weekend"` in `NormalizeScope`.
  - **VERIFY:** Deterministic tests pass offline when LLM router returns `null`.

---

### Phase 3 (P0): Build `AiChatSlipCuratorService` & Fix Context / Card Window Wiring
> **Agent:** `backend-specialist` | **Skills:** `clean-code`, `testing-patterns`  
> **Dependencies:** Phases 1, 2

- [ ] **3.1 Create `AiChatSlipCuratorService` (Rollover Math + Multi-Tier Safe Slip Optimizer)**
  - **Files:** `MatchPredictor.Infrastructure/Services/AiChatSlipCuratorService.cs` (new), `MatchPredictor.Web/Program.cs`
  - **INPUT:** Today's candidate pool + `AiChatNormalizedRequest` + `TipsterEpisodicMemoryDto`.
  - **OUTPUT:**
    - `BuildRolloverPlan(decimal startingStake, decimal targetPayout, string currency, int? requestedDays, double? requestedDailyOdds)`:
      - Exact compounding math ($r = (S_T / S_0)^{1/D}$), primary recommended pace (~1.65–2.05 odds/day) + safer alternative pace (~1.50–1.65 odds/day), exact Day-by-Day `Steps[]`, and mid-challenge profit-banking `CheckpointAdvice`.
    - `CurateSlipForArchetype(candidates, archetype, targetOdds, maxLegs, coldPocketTags, excludedFixtureKeys)`:
      - Enforces strict archetype safety gates (no `high` risk, no `RecommendPublish == false`, no `ColdPocketWarning`, no `Draw` on Banker/Rollover).
      - Replaces broken sum-based bitmask scoring with **Joint Win Probability × Mean Leg Quality** scoring, league-diversity bonus, and strict `pool.Take(16)` cap (eliminating `1 << 31` overflow forever).
      - Falls back gracefully (relaxing odds band slightly before ever touching weak legs) and emits clear warnings if today's card cannot support the full target odds safely.
    - `CurateMultiTierSlips(candidates, request, coldPocketTags)`:
      - Builds 2–4 distinct named slips (*Safe Banker ~1.8–2.3 odds*, *Balanced Acca ~3.5–5.0 odds*, *Value/High-Odds ~8–15 odds*, or user-specified tiers) with unique-fixture preference across slips and exact C#-calculated `EstimatedCombinedOdds` and `EstimatedReturn`.
  - **VERIFY:** Comprehensive unit suite (`AiChatSlipCuratorAndRolloverTests.cs`) verifies:
    - ₦1,000 → ₦100,000 math (7-day @ 1.93 & 10-day @ 1.59, exact Day 1..N progression, checkpoint).
    - Cleaner 2-leg combo beats bloated 4-leg combo at same odds.
    - High-risk / cold-pocket / `RecommendPublish == false` legs are strictly blocked from Rollover/Banker slips.
    - 40-candidate pool never overflows bitmask and completes in `< 10ms`.
    - Multi-tier bundle produces 3 disjoint curated slips when supply allows.

- [ ] **3.2 Widen Prediction Window to `today + 3 days` & Support `"tomorrow"` / `"weekend"` Scope**
  - **Files:** `AiAdvisorService.cs` (`LoadPublishedPredictionsForChatAsync`), `AiChatContextBuilder.cs` (`BuildCandidateCatalog`, `DetectSelectionIntent`, `MatchesSelectionIntent`)
  - **INPUT:** Hard `<= todayLocalDate` filter clipping future published fixtures.
  - **OUTPUT:**
    - Load `earliestLocalDate = todayLocalDate.AddDays(-7)` through `latestLocalDate = todayLocalDate.AddDays(3)`.
    - Keep default `"today"` scope unchanged (only today's upcoming bookable picks), while `"tomorrow"` filters `MatchLocalDate == todayLocalDate.AddDays(1)` and `"weekend"` filters upcoming Sat/Sun within the loaded window.
    - If `"today"` has 0 upcoming bookable fixtures (e.g., late at night after all matches started) AND tomorrow's fixtures are already published, automatically inform the user or seamlessly offer tomorrow's card with an explicit note!
  - **VERIFY:** Unit & integration tests confirm `"today"` scope still excludes tomorrow's games by default, while `"tomorrow"` and `"weekend"` retrieve them cleanly.

---

### Phase 4 (P1): Re-Wire `AiAdvisorService` — Eliminate Context Trap, Remove LLM Bypasses, Activate DeepReasoning & Real Stage Streaming
> **Agent:** `backend-specialist` | **Skills:** `clean-code`, `api-patterns`, `testing-patterns`  
> **Dependencies:** Phases 1, 2, 3

- [ ] **4.1 Fix Turn-2 Silent Context Trap (`IsSessionFollowUpPrompt`)**
  - **Files:** `AiAdvisorService.cs`
  - **INPUT:** Line 274 narrowing `predictionsForSelection` whenever prompt contains `"this"`, `"that"`, `"them"`, `"last"`.
  - **OUTPUT:**
    - Run `_requestParser.ParseAsync(...)` BEFORE deciding whether to narrow `predictionsForSelection`.
    - Restrict `predictionsForSelection` to `contextCandidates` **ONLY** when:
      - `normalizedRequest.Intent is AiChatIntent.WorkingSlipRefinement or AiChatIntent.SettlementExplanation`, OR
      - `normalizedRequest.ReferencedContextMode` explicitly targets `"working_slip"` or `"last_recommendations"` AND `normalizedRequest.SlipArchetype` is empty AND `normalizedRequest.RequestedMarkets.Count == 0`.
  - **VERIFY:** Integration test proves Turn 1 (*"Give me 3 BTTS picks"*) → Turn 2 (*"Now give me a rollover that turns ₦1,000 into ₦100,000"*) searches the FULL card and builds Day 1 from fresh banker candidates (not trapped on the 3 BTTS games!).

- [ ] **4.2 Wire `IAiLlmRouter` (`ModelOverride`) into `CompleteChatAsync` + Scale Tokens**
  - **Files:** `AiAdvisorService.cs`
  - **INPUT:** Unused `_llmRouter` field and `CompleteChatAsync` lacking `modelOverride`.
  - **OUTPUT:**
    - Add `string? modelOverride = null` to `CompleteChatAsync`, passed to `ChatCompletionsRequest.ModelOverride`.
    - Resolve `tier = _llmRouter.DetermineTier(normalizedPrompt, effectiveContextMode)` and `modelOverride = _llmRouter.ResolveModelForTier(tier, _chatClient.Provider, _chatClient.Model)`.
    - Upgrade `ResolveChatMaxTokens(candidateCount, useWebSearch, isCuratedOrRollover)`: give curated multi-slip & rollover responses `5500..8192` token headroom so rich roadmaps + multi-slip JSON never truncate.
    - Add automatic single retry on default model if `DeepReasoning` model override fails/times out cleanly.
  - **VERIFY:** Unit test asserts `ModelOverride` is populated with Pro/DeepReasoning model on rollover & multi-slip turns and Fast model on simple help turns.

- [ ] **4.3 Route Rollovers, Multi-Tier Slips, Value Bets, Match Discussions & Slip Refinements Through the Main Advisor LLM**
  - **Files:** `AiAdvisorService.cs`
  - **INPUT:** 4 hardcoded C# bypass branches + flat `ChatModelResponse`.
  - **OUTPUT:**
    - **Rollover & Multi-Tier Path:** Call `AiChatSlipCuratorService` to compute exact `AiChatRolloverPlan` and curated `Slips[]` candidates, enrich those candidates with `FootballInsight`, pass the full structured roadmap + curated slip candidates + signals into the Advisor LLM so Nelson crafts a rich, structured tipster response (roadmap table, strategy & staking guidance, per-leg rationale), then validate every `ActionKey` and re-attach exact C#-computed odds/returns to `response.Slips` and `response.RolloverPlan`. (Keep deterministic fallback if LLM is unconfigured or fails.)
    - **Value Bet Path:** Honor user's `RequestedTotalCount` (instead of hardcoded `5`), market filters, and league filters; enrich with insights and pass through Advisor LLM for sharp EV explanation (deterministic fallback if offline).
    - **Match Discussion & Working Slip Refinement Paths:** When LLM is configured, pass the focused fixture(s) + `footballInsight` + active working slip/rollover plan into the Advisor LLM so Nelson gives genuine tactical breakdowns and handles natural refinements (*"swap leg 2 for an Over 1.5"*, *"switch to the 10-day safer rollover"*); retain existing deterministic builders strictly as offline/error fallbacks.
    - **Mode-Aware `BuildChatSystemPrompt`:** Split into 3 crisp prompt modes:
      1. `CuratedSlipAndRollover` — allows rich Markdown headings, Day-by-Day rollover table (matching exact C# math), risk/staking discipline, and sharp per-leg rationale.
      2. `TacticalMatchAndValue` — allows detailed statistical/form/EV tactical reads.
      3. `LargeSlateConcise` (`candidateCount > 15`) — preserves existing concise non-truncating mode for 20–60 pick requests.
    - Extend `ChatModelResponse` + `ParseAiChatResponse` to parse optional `slips: [{ slipId, title, archetype, riskLabel, strategyNote, recommendations: [{ actionKey, explanation }] }]` while enforcing unique-fixture & `CanBook` anti-hallucination validation and recomputing exact `EstimatedCombinedOdds` / `EstimatedReturn` in C#.
  - **VERIFY:** Integration tests cover rollover plan + Day 1 slip, 3-tier multi-slip bundle, custom-count value bets, match discussion LLM path, natural slip refinement, and offline deterministic fallback.

- [ ] **4.4 Real Stage-by-Stage Streaming & Eliminate Artificial Word Delay**
  - **Files:** `AiAdvisorService.cs` (`StreamAdviceAsync`)
  - **INPUT:** Single static `"thinking"` chunk, duplicate `ValidateInboundPrompt`, and `Task.Delay(10)` per word.
  - **OUTPUT:**
    - Introduce an internal progress callback (`Func<string, Task>? onStageChanged`) into `GetAdviceAsync` (or shared core pipeline) using `Channel<AiChatStreamChunk>` so `StreamAdviceAsync` streams real live stage updates:
      1. `"Understanding your slip & bankroll goal..."`
      2. `"Curating grounded slips from today's card..."`
      3. `"Checking team form, H2H & market edge..."`
      4. `"Crafting your strategy & final picks..."`
    - Remove duplicate inbound security check in `StreamAdviceAsync` (handled once cleanly).
    - Emit `RolloverPlan` and `Slip` stream events (`EventType = "rollover_plan"`, `EventType = "slip"`) alongside `action`, `card`, `metadata`, `done`.
    - Stream text in smooth sentence/line chunks without the artificial `10ms` per-word lag.
  - **VERIFY:** Integration test verifies SSE chunk ordering (`thinking` → `text` → `rollover_plan` / `slip` / `action` → `metadata` → `done`) and completes swiftly.

---

### Phase 5 (P2): Frontend Multi-Slip Cards, Rollover Roadmap UI, Safe Rich Markdown & Real Reset
> **Agent:** `frontend-specialist` | **Skills:** `frontend-design`, `clean-code`, `web-design-guidelines`  
> **Dependencies:** Phases 1, 4

- [ ] **5.1 Safe Rich Markdown Renderer (`formatMessageHtml`) in `AiChat.cshtml`**
  - **Files:** `MatchPredictor.Web/Pages/AiChat.cshtml`, `MatchPredictor.Web/wwwroot/css/site.css`
  - **INPUT:** Basic bold/italic/code/blockquote parser.
  - **OUTPUT:**
    - Keep `escapeHtml` FIRST on every token (100% XSS safe) and maintain full `Jint` compatibility.
    - Support:
      - Markdown tables (`| Col | Col |` with `| --- | --- |` separator) → `<div class="mp-chat-table-wrap"><table class="mp-chat-table">...</table></div>`
      - Headings (`##`, `###`) → `<h4 class="mp-chat-heading">...</h4>`
      - Unordered (`- `, `* `) and ordered (`1. `) lists → `<ul class="mp-chat-list">` / `<ol class="mp-chat-list">`
      - Horizontal rules (`---`) → `<hr class="mp-chat-divider">`
      - Existing `> blockquote`, `**bold**`, `*italic*`, `` `code` ``.
  - **VERIFY:** `AiChatPageScriptTests` verifies XSS payloads (`<img onerror=...>`, `<script>`) inside tables/headings/lists are escaped while valid tables/headings/lists render proper HTML.

- [ ] **5.2 Multi-Slip Cards, Rollover Plan Banner & Per-Slip Booking Buttons**
  - **Files:** `MatchPredictor.Web/Pages/AiChat.cshtml`, `MatchPredictor.Web/wwwroot/css/site.css`
  - **INPUT:** Flat `buildGroupedActionSection(actions)` + permanently disabled `addAllAndBook` button.
  - **OUTPUT:**
    - Handle `rollover_plan` and `slip` SSE events (and `response.rolloverPlan` / `response.slips` on fallback `/api/ai/chat`).
    - Add `buildRolloverPlanBanner(plan)`: compact emerald/cyan cockpit card showing `₦1,000 → ₦100,000 (100x)`, active pace (`7 days @ ~1.93 odds/day`), safer pace chip (`Switch to 10-day @ 1.59 odds`), and profit-banking checkpoint note.
    - Add `buildCuratedSlipsSection(slips)`: renders each `AiChatCuratedSlip` as a distinct card with:
      - Header: Slip Title + Risk Badge (`Low Risk` emerald / `Moderate Risk` cyan / `High Variance` amber — **no purple**) + Combined Odds pill (`~1.94 odds`) + Projected Return pill (`₦1,000 → ₦1,940`)
      - Strategy note line
      - Its own compact action cards (`buildActionCard`)
      - Independent **"Add Slip & Open"** button (resets back to clickable after 2.5s instead of permanently disabling `btn.disabled = true`, so users can re-add after clearing cart!).
    - Keep `buildGroupedActionSection(accumulatedActions)` intact whenever `slips` is empty (preserving all existing multi-market tabs and `AiChatPageScriptTests` assertions).
    - Wire `resetChatConversation()` to `await fetch('/api/ai/chat/reset', { method: 'POST' })` so server state clears on **New Chat**.
    - Add curated starter chips in the Welcome Hero:
      - *"Build a rollover from ₦1,000 to ₦100,000 with Day 1 slip"*
      - *"Give me 3 slips today: Safe 2-odds, Balanced 4-odds, and Value slip"*
      - *"Best safe banker slip around 2.0 odds for today"*
  - **VERIFY:** `AiChatPageScriptTests` passes all existing + new multi-slip, rollover banner, Markdown table, and reset assertions; visual/responsive check confirms clean layout on desktop & mobile with zero purple/violet hues.

---

### Phase 6 (P3): Comprehensive Automated Testing & Verification
> **Agent:** `test-engineer` | **Skills:** `testing-patterns`, `lint-and-validate`  
> **Dependencies:** Phases 1–5

- [ ] **6.1 Unit & Integration Test Expansion**
  - **Files:** `AiChatSlipCuratorAndRolloverTests.cs` (new), `AiChatIntentRouterAndFilterTests.cs`, `AiAdvisorServiceTests.cs`, `AiChatControllerTests.cs`, `AiChatPageScriptTests.cs`
  - **OUTPUT:**
    - Unit tests for rollover math (`₦1,000 → ₦100,000`, `$50 → $500`, custom days, custom daily odds), archetype safety gates, joint-probability optimizer vs leg-padding bias, 40-candidate no-overflow stress test, and multi-tier disjoint slip building.
    - Unit tests for provider-aware `AiLlmRouter` (Gemini/OpenAI/Groq).
    - Integration tests for Turn-2 `"that"`/`"this"` non-clipping, LLM-routed rollovers/multi-slips/value-bets/match-discussions, `POST /api/ai/chat/reset`, tomorrow/weekend scope loading, and SSE `rollover_plan` + `slip` chunks.
    - Jint script tests for Markdown tables/headings/lists XSS safety, `buildCuratedSlipsSection`, `buildRolloverPlanBanner`, and `resetChatConversation`.
  - **VERIFY:** Full unit + AI Chat integration test suites pass 100%.

---

## 6. Pitfalls & Concrete Resolutions Register

| # | Pitfall | Why It Happens | Concrete Resolution Built Into Plan |
| --- | --- | --- | --- |
| **1** | **LLM hallucinating compounding math or combined odds** | LLMs frequently miscalculate `1.93^7` or `1.42 × 1.38 × 1.29` in prose. | **Phase 3.1 & 4.3:** `AiChatSlipCuratorService` computes the exact Day-by-Day table and exact combined odds/returns in C#. The prompt instructs the LLM to quote the supplied roadmap verbatim, and `ParseAiChatResponse` recomputes `EstimatedCombinedOdds` & `EstimatedReturn` in C# from validated DB candidates. |
| **2** | **Breaking existing `AiAdvisorServiceTests` & `AiChatPageScriptTests`** | Existing tests assert legacy flat `Actions[]`, deterministic offline fallbacks (when mock `_chatClient` is unconfigured), and specific JS helper function names in `AiChat.cshtml`. | **Phase 1.1, 4.3 & 5.2:** Keep `Actions[]` populated alongside `Slips[]`, preserve deterministic fallback paths when `_chatClient.IsConfigured == false`, and retain all existing JS helper signatures (`buildActionGrid`, `buildGroupedActionSection`, `buildKnowledgeCardList`, etc.). |
| **3** | **Turn-2 prompt silently loses today's card** | Substring `.Contains("this"/"that"/"last")` currently shrinks `predictionsForSelection` to Turn 1's 3–5 picks. | **Phase 4.1:** Parse intent first; only narrow to `contextCandidates` on explicit `WorkingSlipRefinement`/`SettlementExplanation` or explicit `ReferencedContextMode` without fresh market/archetype intent. |
| **4** | **`DeepReasoning` model override fails on restricted API key / quota** | Some Gemini/OpenAI keys only have Flash/Mini tier quota or rate-limit Pro more tightly. | **Phase 4.2:** If `CompleteChatAsync` with `modelOverride` returns rate-limit/404/timeout, transparently retry once with `modelOverride: null` (default configured model) before falling back. |
| **5** | **Bitmask `1 << N` overflow on large working slips** | Shifting `1 << 31` overflows `int` into negative, silently returning empty rollover combos. | **Phase 3.1:** Hard-cap bitmask candidate pool to top `16` unique fixtures (`<= 65,536` masks) and use a beam/greedy builder for high-leg (`>5`) longshots. |
| **6** | **Multiple slips polluting one conflicting SportyBet cart** | Clicking "Add All" on a 3-slip response would dump 12 legs from Safe + Balanced + High-Odds into one betslip. | **Phase 5.2:** Render an independent **"Add Slip & Open"** button inside each `AiChatCuratedSlip` card scoped strictly to that slip's container, and hide the bubble-level "Add All" button when `slips.length > 1`. |
| **7** | **XSS injection through new Markdown table/heading/list rendering** | Adding richer HTML tags (`<table>`, `<ul>`, `<h4>`) in `formatMessageHtml` could introduce XSS if raw strings aren't escaped first. | **Phase 5.1:** Escape all text via `escapeHtml(...)` before applying inline/block formatting, never allow raw HTML pass-through, and cover with Jint XSS tests in `AiChatPageScriptTests`. |
| **8** | **JSON truncation on rich multi-slip + rollover responses** | Multi-slip JSON + roadmap prose can exceed 4,000 tokens and drop to generic fallback. | **Phase 4.2:** Scale `ResolveChatMaxTokens` to `5500..8192` whenever `Slips` / `RolloverPlan` / `DeepReasoning` is active, and instruct the LLM not to duplicate individual leg cards inside `message` (keep roadmap/strategy in `message` and leg rationales inside `slips[].recommendations[]`). |
| **9** | **Non-bookable or stale matches leaking into rollover Day 1** | Late-night users or high-risk matches could get included in a banker rollover. | **Phase 3.1 & 3.2:** Enforce `CanBook == true`, `RecommendPublish == true`, `RiskLevel != "high"`, `!ColdPocketWarning` on Rollover/Banker slips, and cleanly surface tomorrow's published card if today's upcoming bookable card is already finished. |
| **10** | **Jint incompatibility in `AiChat.cshtml` JS tests** | Modern JS features unsupported by the project's Jint version could break `AiChatPageScriptTests`. | **Phase 5.1 & 5.2:** Keep all JS inside `AiChat.cshtml` clean ES2020 syntax verified directly by running `dotnet test MatchPredictor.Tests.Integration --filter AiChatPageScriptTests`. |

---

## 7. Phase X: Final Verification Checklist

- [x] **Build:** `dotnet build MatchPredictor.Web/MatchPredictor.Web.csproj --no-restore` succeeded with 0 warnings, 0 errors.
- [x] **Unit Tests:** `dotnet test MatchPredictor.Tests.Unit` — **602/602 passed** (including all 8 new `AiChatSlipCuratorAndRolloverTests`).
- [x] **Integration Tests:** `dotnet test MatchPredictor.Tests.Integration --filter "FullyQualifiedName~AiChat|FullyQualifiedName~AiAdvisor"` — **161/161 passed** (including new Turn-2 rollover/non-clipping test, `/api/ai/chat/reset` controller test, and Jint Markdown/XSS/Multi-Slip script tests).
- [x] **Security Scan:** `python3 .agent/skills/vulnerability-scanner/scripts/security_scan.py .` — 0 new warnings or secrets introduced.
- [x] **UX / Design Compliance:** Verified zero purple/violet hex codes in `site.css` / `AiChat.cshtml`, responsive rollover tables & multi-slip cards, per-slip booking buttons, and server-side New Chat reset.

## ✅ PHASE X COMPLETE
- Build: ✅ Pass (`0 warnings, 0 errors`)
- Unit Tests: ✅ Pass (`602/602`)
- AI Chat Integration & Jint UI Tests: ✅ Pass (`161/161`)
- Security Scan: ✅ Pass (no new findings)
- Date: 2026-12-23
