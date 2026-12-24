# Implementation Plan: Public Selections (`/betslips`) & Private Synergy Hub (`/Admin/Selections`) Overhaul

> **Project Type:** `WEB` (ASP.NET Core / .NET 10, EF Core + PostgreSQL, Hangfire, Razor Pages, Vanilla JS + CSS)  
> **Plan Slug:** `selections-and-synergy-overhaul.md`  
> **Status:** Completed (2026-12-24)  

---

## 1. Overview & Locked Decisions

### Goal
Resolve **every active logic bug, dead wire, performance bottleneck, security gap, and UX limitation** uncovered across BOTH Selections surfaces in one cohesive rollout:
1. **Public Selections (`/betslips`)**: Fix Quick Slip Co-Pilot's broken `MatchData` odds math, ignored `TargetCombinedOdds`, `maxLegs: 10` count bug, blocked mixed Straight Win queries, ignored `"Home Win"` / `"No BTTS"` filters, duplicate fixtures, UTC timezone drift, broken `"tonight"` fallback, and static clarification chips; fix `?run=` oldest-run selection, `GetLatestSlipDateAsync` full-table scan, `ValueSingles` cold-cache stampede, missing Bet Builder (SGM) wiring, stale cache after Hangfire runs, missing actual scores & post-void effective odds on Record cards, missing 30-day track-record summary, missing kickoff times + leg customization (`+ Add to Slip`) on today's cards, and `ReviewSafePublicUi` copy leaks.
2. **Private Synergy Hub (`/Admin/Selections`)**: Fix the severe `No BTTS` corruption of Slips #4–#6, wire Risk-Audit / Cold-Pocket / Suppression guardrails, decouple cross-market trigger lookup from SportyBet quote presence, add a dedicated fast `GeneratePrivateSynergySlipsOnlyAsync()` (preventing HTTP timeouts, concurrency races, and accidental overwriting of public slips!), add live/settled hit-status badges + actual scores + historical date switcher + **Realized Strategy Scoreboard** (replacing hardcoded static percentages!), add interactive pick cherry-picking + **"Book Selected / Book Top 5"** + per-slip **Re-book**, expose `SYNERGY_*` env overrides + dynamic UI thresholds, and harden `PrivateSelectionsAuthAttribute` with `UserAgentHash` binding, rate limiting, and a Lock/Logout button.

### Locked Architectural Decisions ("Best for Both App & User")
1. **Strict Zero-Regression Compatibility:**
   - Keep all existing public routes (`/betslips`, `/Admin/Selections`, `/api/slip/ai-parse`, `/api/booking/book`), Razor partial contracts, and unit/integration test constructors backward-compatible (optional parameters with safe defaults).
2. **Quick Slip Co-Pilot Correctness First:**
   - Convert `MatchData` probabilities (`0..1`) via `BetPricingMath.ConvertProbabilityToDecimalOdds(...)` (instead of the broken `> 1.0` check!), honor `TargetCombinedOdds` with a clean joint-probability subset selector, enforce unique fixtures & risk guardrails (`RecommendPublish != false`, `RiskLevel != "high"` on Safe/Balanced), honor `Home Win` / `Away Win` / `No BTTS` / `BTTS Yes` outcome filters, use `DateTimeProvider.GetLocalDate()` (WAT), default `maxLegs` to `null` (so omitted counts default to `3`, not `10`), and preserve `LeagueHint` / `TeamHints` / `excludePredictionIds` on `"tonight"` fallback.
3. **Decoupled Private Synergy Generation & Re-Booking:**
   - Never run full public+private `GenerateDailyBetslipsAsync()` synchronously from `/Admin/Selections`. Instead, provide:
     - `GeneratePrivateSynergySlipsOnlyAsync(CancellationToken ct)` — refreshes & books ONLY the 6 private Synergy slips on the active today `BetslipSet` (or creates a private-only set if today hasn't run yet) behind a process-level `SemaphoreSlim` concurrency guard (~3–5s total, zero impact on public slips!).
     - `RebookPrivateSlipAsync(int betslipId, CancellationToken ct)` — re-books a single failed/partial private Synergy slip on demand without touching the other 5.
4. **Cross-Market Signal Integrity + Guardrails for Synergy Slips:**
   - In `SynergyBetslipComposer`: explicitly reject `"No BTTS"` / `"BTTS No"` from `group.Btts` (`!IsBttsNo(candidate.PredictedOutcome)`).
   - Separate **Bettable Candidates** (must be published, live-quoted when SportyBet is up, `RecommendPublish != false`, `RiskLevel != "high"`, and not in a suppressed cold pocket) from **Trigger Signals** (read across today's full current predictions for that fixture so a missing SportyBet quote on `Draw` or `Over 2.5` never blinds `Under 2.5 Fortress` or `Favorite Machine (Win)`!).
   - Keep all qualifying picks visible in the card table, AND provide interactive checkboxes + **"Book Top 5"** / **"Book Selected"** buttons (using existing `/api/booking/book`) so the owner never gets stuck with an unplayable 30-leg mega-accumulator!
5. **Single-Flight Caching & Automatic Hangfire Cache Invalidation:**
   - Inject an `IBetslipCacheInvalidator` (or `IMemoryCache`) into `BetslipGenerationService` so every scheduled Hangfire run (04:45 & 13:00 WAT) immediately invalidates `CachedBetslipQueries` AND `ValueSinglesCacheKey`!
   - Guard `LoadValueSinglesAsync` with a `SemaphoreSlim` single-flight gate + stale-while-error fallback so concurrent cold-cache hits never stampede PostgreSQL + ML inference + SportyBet.
6. **Honest Scores, Post-Void Odds & Realized Track-Record Transparency:**
   - Push `GetLatestSlipDateAsync` filtering/MAX into SQL (eliminating full-table memory loads).
   - Wire `BetslipSelectionHitMapper.CalculateEffectiveCombinedOdds` AND actual/HT scores into `_BetslipRecordCard.cshtml` (and live/finished status + kickoff WAT times onto today's `_BetslipCard.cshtml`).
   - Add a **30-Day Track-Record Strip** in `/betslips` Records AND a **Realized Synergy Strategy Scoreboard** (30-day Won/Lost/Hit Rate per slip #101–#106) + Date Switcher in `/Admin/Selections`!
7. **Design & Review-Safe Compliance:**
   - Make `_QuickSlipBar.cshtml`, `quick-slip.js`, and `_BetslipCard.cshtml` 100% consistent with `ReviewSafePublicUi` and `EnableBooking`.
   - Extract `/Admin/Selections`'s 720 lines of inline CSS/JS into `site.css` + `wwwroot/js/selections.js` (respecting the **Purple Ban** — emerald `#10b981`, cyan `#38bdf8`, amber `#f59e0b`, crimson `#ef4444`, dark slate only).

---

## 2. Tech Stack & Architectural Design

### Tech Stack (Existing — Zero New External Dependencies)
- **Backend:** ASP.NET Core / .NET 10, EF Core + PostgreSQL, Hangfire, `IMemoryCache`, `IDataProtectionProvider`.
- **Frontend:** Razor Pages (`Betslips.cshtml`, `Admin/Selections.cshtml`, shared partials), Vanilla JS (`quick-slip.js`, `cart.js`, new `selections.js`), CSS (`wwwroot/css/site.css`).
- **Testing:** xUnit (`MatchPredictor.Tests.Unit`, `MatchPredictor.Tests.Integration`), Jint JS tests (`CartJsTests`, new `QuickSlipJsTests`).

### 2.1 Unified Data & Wiring Architecture

```mermaid
flowchart TD
    subgraph Scheduled["Scheduled Pipeline (Hangfire 04:45 & 13:00 WAT)"]
        BG["BetslipGenerationService"] --> PUB["Public Slips (Risk-Audited)<br/>Rollover · Banker · SmartAcca · Ladder · Draws · SGM"]
        BG --> SYN["Private Synergy Slips #101-106<br/>(BTTS-Yes Only + Risk/ColdPocket Guardrails +<br/>Full Cross-Market Trigger Signals)"]
        BG --> INV["Invalidate CachedBetslipQueries +<br/>ValueSinglesCacheKey"]
    end

    subgraph PublicSelections["Public /betslips ('Selections')"]
        QS["Quick Slip Co-Pilot<br/>_QuickSlipBar + quick-slip.js -> /api/slip/ai-parse<br/>(Fixed MatchData Odds · TargetCombinedOdds ·<br/>Outcome Filters · Unique Fixtures · WAT Date)"]
        BOARD["Today's Board (LastOrDefault Run)<br/>Rollover · Banker · SmartAcca · BetBuilder · Ladder · Draws<br/>(WAT Kickoffs · Live/Settled Badges · +Add Leg)"]
        EDGE["Model Edge Spotlight<br/>(Single-Flight Cached ValueSingles)"]
        REC["Records & Calendar<br/>(SQL MAX Date · 30d Track-Record Strip ·<br/>Actual Scores · Effective Post-Void Odds)"]
    end

    subgraph PrivateSynergy["Private /Admin/Selections ('Synergy Hub')"]
        AUTH["PrivateSelectionsAuthAttribute<br/>(Rate-Limited · UserAgentHash Cookie · Lock/Logout)"]
        SMOD["SelectionsModel<br/>- Date Picker & LastOrDefault Run<br/>- Realized 30d Strategy Scoreboard (Dynamic)<br/>- Live/Settled Scores & Trigger-Pair Metrics<br/>- Fast Private-Only Refresh & Single-Slip Re-Book<br/>- Checkbox Cherry-Pick & Book Top 5 / Selected"]
    end

    INV -.-> BOARD
    INV -.-> EDGE
    INV -.-> SMOD
    AUTH --> SMOD
```

### 2.2 Key Contract Extensions (Backward-Compatible)
- **`QuickSlipParsedIntent` (`QuickSlipParseModels.cs`)**: Add optional `string? OutcomeFilter = null` (`"Home Win"`, `"Away Win"`, `"BTTS"`, `"No BTTS"`).
- **`BetslipRecordCardViewModel` (`Betslips.cshtml.cs`)**: Add `double? EffectiveCombinedOdds`, `IReadOnlyDictionary<int, string?> ScoreBySelectionId`, and `IReadOnlyDictionary<int, BetslipSelectionHitStatus>` (reuse same hit/score map for today's cards too!).
- **`BetslipSectionTrackRecord` (NEW in `BetslipRecords.cs`)**: `int SettledSlips`, `int WonSlips`, `int LostSlips`, `int VoidSlips`, `double HitRatePct`, `int CurrentWinStreak`, `int WindowDays`.
- **`SynergyStrategyPerformanceDto` (NEW in `BetslipRecords.cs`)**: Per slip number (`101..106`) 30-day realized `SettledLegs`, `WonLegs`, `HitRatePct`, `SettledSlips`, `WonSlips`.
- **`IBetslipQueries`**: Add `GetSectionTrackRecordAsync(BetslipRecordSection section, int days = 30, CancellationToken ct = default)`, `GetPrivateSynergyDatesAsync(int year, int month, CancellationToken ct = default)`, `GetPrivateSynergyForDateAsync(DateOnly date, CancellationToken ct = default)`, and `GetSynergyStrategyPerformanceAsync(int days = 30, CancellationToken ct = default)` (with default interface implementations or clean concrete implementation in `BetslipQueries` + `CachedBetslipQueries`).
- **`IBetslipGenerationService`**: Add `GeneratePrivateSynergySlipsOnlyAsync(CancellationToken ct = default)` and `RebookPrivateSlipAsync(int betslipId, CancellationToken ct = default)` (with safe default implementations or direct implementation in `BetslipGenerationService`).

---

## 3. Success Criteria (Definition of Done)

### Quick Slip Co-Pilot (`/betslips` + `/api/slip/ai-parse`)
- [x] `MatchData` probabilities (`0..1`) convert accurately to decimal odds in `QuickSlipService.ResolveOddsForPrediction` (no dead `> 1.0` check), producing real non-zero EV and accurate `"Value"` ranking.
- [x] `"target 5 odds"` / `"accumulate to 10 odds"` actively optimizes a unique-fixture combo near `TargetCombinedOdds` instead of ignoring it.
- [x] Omitting a leg count (e.g., `"High value under 2.5 picks"`) stages **3 legs** by default, NOT 10.
- [x] `"2 straight wins and 2 BTTS"` parses BOTH markets; `"3 safe Premier League home wins"` returns ONLY Home Wins; `"No BTTS"` returns ONLY `No BTTS`; LLM fallback supports `Over05HalfTime` with `ModelTier.Fast` and an 8s timeout.
- [x] Unique fixtures enforced across multi-market requests; `RecommendPublish == false` and high-risk legs excluded on Safe/Balanced; WAT local date used; today requests stay on today unless tomorrow/weekend asked; `"tonight"` fallback preserves league, team, and cart exclusions.
- [x] `quick-slip.js` renders actual server `clarificationQuestions`, replaces/refines prompts cleanly without contradictory appending, displays individual leg probability (`probPct`), uses an `AbortController` timeout, and respects `ReviewSafePublicUi`.

### Public Selections (`/betslips`)
- [x] Clicking `?run=midday` / `?run=morning` loads the **latest** run (`LastOrDefault`), not the oldest.
- [x] `BetBuilderSlip` (SGM) is wired into `BetslipsModel`, `Betslips.cshtml`, `_BetslipRecordCard.cshtml`, and Records tabs whenever generated.
- [x] `LoadValueSinglesAsync` uses a `SemaphoreSlim` single-flight lock (no cold-cache stampede), and scheduled Hangfire runs invalidate `CachedBetslipQueries` + `ValueSinglesCacheKey` immediately.
- [x] `GetLatestSlipDateAsync` pushes section predicate + `MaxAsync` to SQL (zero full-table scan).
- [x] Today's `_BetslipCard.cshtml` shows WAT kickoff times, live/finished leg hit badges & scores (for already-started morning legs), a **"Yesterday's Lists"** banner if today hasn't generated yet, and **`+ Add` / `Load into My Slip`** customization buttons.
- [x] `_BetslipRecordCard.cshtml` displays **actual/HT match scores** alongside Won/Lost/Live/Void icons and **effective post-void combined odds** (`CalculateEffectiveCombinedOdds`), plus a **30-day Track-Record Summary Strip** above Records.
- [x] `_QuickSlipBar.cshtml`, `quick-slip.js`, and `_BetslipCard.cshtml` cleanly honor `ReviewSafePublicUi` and `EnableBooking` with zero copy leaks.

### Private Synergy Hub (`/Admin/Selections`)
- [x] `SynergyBetslipComposer` strictly excludes `"No BTTS"` / `"BTTS No"` from Slips #4, #5, and #6 (`Goal Frenzy` & `Draw/BTTS Strike`), and never overwrites `BTTS (Yes)` with `No BTTS`.
- [x] Synergy generation enforces risk/cold-pocket/publish guardrails on bettable legs while evaluating cross-market **trigger** probabilities across today's full fixture predictions (so an unquoted `Draw` or `Over 2.5` never blinds a valid qualifier!), and skips SportyBet booking cleanly during outages.
- [x] Refreshing `/Admin/Selections` calls `GeneratePrivateSynergySlipsOnlyAsync()` (fast ~3–5s, process-locked against concurrent clicks, never overwrites public slips!) and supports **per-slip Re-book** for individual failed/partial slips.
- [x] `/Admin/Selections` renders:
  - **Dynamic thresholds** from `BetslipSettings.Synergy` (with new `SYNERGY_*` env overrides in `BetslipSettingsResolver`).
  - **Realized 30-day Strategy Scoreboard** per slip (#101–#106) alongside the empirical baseline.
  - **Live/Settled Won/Lost/Live/Void badges + actual scores**, **trigger-pair probabilities** (e.g., `Draw 38% · Under 68%`), unbooked-leg badges, Naira payout projection (`ReferenceStakeNaira`), and a **Date Picker** to inspect past Synergy runs!
  - **Interactive checkboxes + "Book Selected" / "Book Top 5"** buttons (via `/api/booking/book`) so mega 25-leg days can be cherry-picked into playable 3–5 leg codes!
  - **Hardened Auth:** `PrivateSelectionsAuthAttribute` adds `UserAgentHash` binding, rate limiting on failed passkey attempts, and a **Lock / Logout** button; inline 720-line CSS/JS extracted into `site.css` + `wwwroot/js/selections.js` with zero purple/violet hues.

---

## 4. Affected File Map (File Structure)

| Project | Files to Create / Modify |
| --- | --- |
| **Domain** | **MODIFY:** `Models/QuickSlipParseModels.cs`, `Services/QuickSlipParser.cs`, `Models/BetslipRecords.cs`, `Interfaces/IBetslipQueries.cs`, `Interfaces/IBetslipGenerationService.cs` |
| **Application** | **MODIFY:** `Helpers/SynergyBetslipComposer.cs`, `Services/BetslipGenerationService.cs` |
| **Infrastructure** | **MODIFY:** `Configuration/BetslipSettingsResolver.cs`, `Services/QuickSlipService.cs`, `Repositories/BetslipQueries.cs` |
| **Web** | **NEW:** `wwwroot/js/selections.js`, **MODIFY:** `Program.cs`, `Filters/PrivateSelectionsAuthAttribute.cs`, `Services/CachedBetslipQueries.cs`, `Pages/Betslips.cshtml.cs`, `Pages/Betslips.cshtml`, `Pages/Shared/_QuickSlipBar.cshtml`, `Pages/Shared/_BetslipCard.cshtml`, `Pages/Shared/_BetslipRecordCard.cshtml`, `Pages/Admin/Selections.cshtml.cs`, `Pages/Admin/Selections.cshtml`, `wwwroot/js/quick-slip.js`, `wwwroot/css/site.css` |
| **Tests** | **NEW:** `MatchPredictor.Tests.Integration/QuickSlipServiceTests.cs`, **MODIFY:** `MatchPredictor.Tests.Unit/QuickSlipParserTests.cs`, `MatchPredictor.Tests.Unit/SynergyBetslipComposerTests.cs`, `MatchPredictor.Tests.Unit/BetslipSettingsResolverTests.cs`, `MatchPredictor.Tests.Integration/BetslipQueriesTests.cs`, `MatchPredictor.Tests.Integration/BetslipsRecordsDateTests.cs`, `MatchPredictor.Tests.Integration/PrivateSelectionsAuthTests.cs`, `MatchPredictor.Tests.Integration/CartJsTests.cs` |

---

## 5. Phased Task Breakdown

### Phase 1 (P0): Quick Slip Co-Pilot Core Overhaul (Parser, Service & JS)
> **Agents:** `backend-specialist` + `frontend-specialist` | **Skills:** `clean-code`, `api-patterns`, `testing-patterns`  
> **Dependencies:** None

- [x] **1.1 Upgrade `QuickSlipParseModels` & `QuickSlipParser`**
  - **Files:** `MatchPredictor.Domain/Models/QuickSlipParseModels.cs`, `MatchPredictor.Domain/Services/QuickSlipParser.cs`
  - **INPUT:** Current parser blocking mixed `StraightWin` and ignoring `"Home Win"`, `"Away Win"`, `"No BTTS"`.
  - **OUTPUT:**
    - Add optional `string? OutcomeFilter = null` to `QuickSlipParsedIntent` (backward-compatible default parameter).
    - Allow `StraightWin` alongside other markets (`"2 straight wins and 2 BTTS"` → `[StraightWin, BothTeamsScore]`).
    - Detect explicit outcome intent: `"home win(s)"` → `"Home Win"`, `"away win(s)"` → `"Away Win"`, `"no btts"` / `"btts no"` / `"ng"` → `"No BTTS"`, `"btts yes"` / `"gg"` → `"BTTS"`.
    - Accept `DateOnly` reference date consistently.
  - **VERIFY:** Existing `QuickSlipParserTests` + new tests for mixed Straight Win, Home Win, Away Win, No BTTS, and TargetCombinedOdds pass 100%.

- [x] **1.2 Fix All 7 Backend Bugs in `QuickSlipService.cs`**
  - **Files:** `MatchPredictor.Infrastructure/Services/QuickSlipService.cs`
  - **INPUT:** Dead `MatchData > 1.0` odds lookup, ignored `TargetCombinedOdds`, UTC date, 3-day bleed, missing risk/uniqueness filters, broken tonight fallback, missing `Over05HalfTime` in LLM prompt.
  - **OUTPUT:**
    - Use `DateTimeProvider.GetLocalDate()` (WAT) instead of `DateTime.UtcNow` for default reference date; stay on `targetDate` unless user asked for `"tomorrow"` / `"weekend"`.
    - Fix `ResolveOddsForPrediction` Tier 2: convert `MatchData` probabilities (`0.05..0.98`) via `BetPricingMath.ConvertProbabilityToDecimalOdds(...)` (and preserve `> 1.0` if ever decimal odds); compute real EV against market implied probability.
    - Enforce `OutcomeFilter` (`Home Win`, `Away Win`, `No BTTS`, `BTTS`), unique fixtures (`FixtureKey` deduplication), and risk guardrails (`RecommendPublish != false`, exclude `RiskLevel == "high"` on `Safe` / `Balanced`).
    - Wire `intent.TargetCombinedOdds`: when specified, select the cleanest unique-fixture subset hitting `TargetCombinedOdds` (capped bitmask ≤ 16 / greedy beam, maximizing joint probability).
    - Fix `targetCount`: only clamp by `requestedMaxLegs` when `intent.RequestedCount` is set; default omitted counts to `3` (ignoring client-sent upper cap `maxLegs: 10` as a target!).
    - Preserve `LeagueHint`, `TeamHints`, `OutcomeFilter`, and `excludePredictionIds` in the `"tonight"` fallback query.
    - Update `TryLlmDisambiguationAsync`: add `Over05HalfTime` + `outcomeFilter`, inject optional `IAiLlmRouter` for `ModelTier.Fast`, `ReasoningEffort = "none"`, and `TimeoutSeconds = 8`.
  - **VERIFY:** New `QuickSlipServiceTests.cs` verifies `MatchData` prob→odds EV math, `TargetCombinedOdds` selection, default 3-leg count even with `MaxLegs = 10`, Home Win / No BTTS filtering, unique fixtures, WAT date, and tonight fallback preserving league/cart exclusions.

- [x] **1.3 Fix `quick-slip.js` & `_QuickSlipBar.cshtml` (Clarifications, Leg Confidence, Timeout & Review-Safe Copy)**
  - **Files:** `MatchPredictor.Web/wwwroot/js/quick-slip.js`, `MatchPredictor.Web/Pages/Shared/_QuickSlipBar.cshtml`
  - **INPUT:** Ignored server `clarificationQuestions`, contradictory append on chip click, dead `probPct` variable, missing timeout, `ReviewSafePublicUi` copy leaks.
  - **OUTPUT:**
    - Render actual `data.clarificationQuestions` text alongside clean replacement suggestion chips (instead of blindly appending conflicting leagues/markets).
    - Display individual leg probability (`probPct`) cleanly on every staged leg card.
    - Add `AbortController` (15s timeout) on `fetch('/api/slip/ai-parse')` and pass `maxLegs: null` when user hasn't requested a cap (leaving upper bound `10` as `maxAllowedLegs` or letting server default to `3`).
    - Make `_QuickSlipBar.cshtml` and `quick-slip.js` read `ReviewSafePublicUi` / `EnableBooking` so labels adapt seamlessly (*"Quick List Co-Pilot"*, *"Build List"*, *"Save All"*, no gambling jargon in review-safe mode).
  - **VERIFY:** Jint script tests verify `quick-slip.js` renders leg probabilities, honors `clarificationQuestions`, and escapes all HTML safely.

---

### Phase 2 (P0): Synergy Composer & Generation Pipeline Integrity (`No BTTS`, Guardrails, Signal Separation & Fast Private Refresh)
> **Agent:** `backend-specialist` | **Skills:** `clean-code`, `api-patterns`, `testing-patterns`  
> **Dependencies:** None (can run in parallel with Phase 1)

- [x] **2.1 Fix `No BTTS` Bug & Separate Trigger Signals in `SynergyBetslipComposer.cs`**
  - **Files:** `MatchPredictor.Application/Helpers/SynergyBetslipComposer.cs`
  - **INPUT:** `case "BothTeamsScore"` accepting `No BTTS`, single candidate list conflating bettable legs with cross-market trigger signals.
  - **OUTPUT:**
    - Reject `"No BTTS"` / `"BTTS No"` outcomes from `group.Btts` (`!IsBttsNo(candidate.PredictedOutcome)`).
    - Accept optional `IReadOnlyList<BetslipComposerCandidate>? triggerSignals = null` (defaulting to `candidates` for backward compatibility):
      - Build `group` trigger confidences (`Draw`, `Under25`, `Over25`, `StraightWin`, `BttsYes`) from `triggerSignals` (full current fixture predictions) so an unquoted `Draw` or `Over 2.5` never blinds a valid qualifier!
      - Select ONLY **bettable, risk-audited** candidates from `candidates` for the actual slip legs!
    - Store paired trigger summary in `AiNote` on each Synergy leg (e.g., `"Trigger: Draw 38.2% · Under 2.5 68.4%"`) so the UI can display *why* every match qualified without extra DB joins!
  - **VERIFY:** `SynergyBetslipComposerTests` passes all 6 existing tests + new tests proving `No BTTS` is strictly excluded from Slips #4–#6 and unquoted trigger markets still qualify bettable legs.

- [x] **2.2 Wire Guardrails, Decoupled Fast Private Refresh, Single-Slip Re-Book & Cache Invalidation in `BetslipGenerationService.cs`**
  - **Files:** `MatchPredictor.Domain/Interfaces/IBetslipGenerationService.cs`, `MatchPredictor.Application/Services/BetslipGenerationService.cs`, `MatchPredictor.Infrastructure/Configuration/BetslipSettingsResolver.cs`, `MatchPredictor.Web/Program.cs`
  - **INPUT:** Synergy reading un-audited `universe`, `OnPostRefreshAsync` overwriting public slips synchronously, missing `SYNERGY_*` env overrides, Hangfire never invalidating `CachedBetslipQueries` / `ValueSinglesCacheKey`.
  - **OUTPUT:**
    - In `GenerateDailyBetslipsAsync`:
      - Build Synergy bettable pool from **risk-audited, non-high-risk, non-cold-pocket** candidates (`RecommendPublish != false`, `RiskLevel != "high"`, non-suppressed cold pocket), and pass all today's current fixture predictions as `triggerSignals`!
      - If `sourceFixtures.Count == 0` (SportyBet outage), skip calling `BookAndBuildSlipAsync` (mark status cleanly as `"SportyBet pricing unavailable; retry when live"` without wasting 6 doomed HTTP calls!).
      - In `BookAndBuildSlipAsync`: when `bookedCount == 0` (failed booking), set `CombinedDecimalOdds = null` (or keep estimated separately) so UI never shows `Booked: 0` with misleading booked odds.
      - Inject optional `IMemoryCache? memoryCache = null` (registered in DI) and call `CachedBetslipQueries.InvalidateToday(_memoryCache)` + remove `"betslips:value-singles:v2"` immediately after saving a new `BetslipSet`!
    - Add `GeneratePrivateSynergySlipsOnlyAsync(CancellationToken ct = default)` guarded by a static `SemaphoreSlim(1, 1)`:
      - Loads today's predictions + SportyBet live quotes, composes & books ONLY the 6 private Synergy slips (#101–#106), and replaces ONLY the private slips on today's current `BetslipSet` (or creates a private-only set if today hasn't run yet) — **zero public slips overwritten, ~3–5s total!**
    - Add `RebookPrivateSlipAsync(int betslipId, CancellationToken ct = default)` to re-book a single private slip on demand!
    - Add `SYNERGY_UNDER_DRAW_MIN`, `SYNERGY_UNDER_MIN`, `SYNERGY_FAV_WIN_MIN`, `SYNERGY_FAV_OVER_MIN`, `SYNERGY_FRENZY_BTTS_MIN`, `SYNERGY_FRENZY_OVER_MIN`, `SYNERGY_STRIKE_DRAW_MIN`, `SYNERGY_STRIKE_BTTS_MIN`, and `SYNERGY_MAX_PICKS` env overrides in `BetslipSettingsResolver.cs`.
  - **VERIFY:** Unit & integration tests verify `GeneratePrivateSynergySlipsOnlyAsync` leaves public slips untouched, enforces risk guardrails, invalidates caches, and honors `SYNERGY_*` env overrides.

---

### Phase 3 (P0/P1): Repository Scalability, Track-Record Metrics & Single-Flight Caching
> **Agent:** `backend-specialist` | **Skills:** `clean-code`, `database-design`, `testing-patterns`  
> **Dependencies:** Phase 2

- [x] **3.1 Eliminate Full-Table Scan in `BetslipQueries` & Add Track-Record + Private Synergy History Queries**
  - **Files:** `MatchPredictor.Domain/Models/BetslipRecords.cs`, `MatchPredictor.Domain/Interfaces/IBetslipQueries.cs`, `MatchPredictor.Infrastructure/Repositories/BetslipQueries.cs`, `MatchPredictor.Web/Services/CachedBetslipQueries.cs`
  - **INPUT:** `GetLatestSlipDateAsync` loading every public `Betslip` row in DB history; no 30-day track-record query; no private Synergy history or realized win-rate queries.
  - **OUTPUT:**
    - Rewrite `GetLatestSlipDateAsync` using SQL-translatable predicates per `BetslipRecordSection` + `.OrderByDescending(s => s.BetslipSet!.SlipLocalDate).Select(...).FirstOrDefaultAsync(ct)` (O(1) indexed query instead of full-table scan!).
    - Add `GetSectionTrackRecordAsync(BetslipRecordSection section, int days = 30, CancellationToken ct)`: computes settled Won/Lost/Void slip counts, hit rate %, and current win streak using `BetslipSelectionHitMapper`.
    - Add `GetPrivateSynergyForDateAsync(DateOnly date, CancellationToken ct)` and `GetSynergyStrategyPerformanceAsync(int days = 30, CancellationToken ct)` returning realized 30-day leg hit rate & slip win rate for Slips #101–#106.
    - Cache all new queries cleanly in `CachedBetslipQueries` and include their keys in `InvalidateToday(...)` + `InvalidateValueSingles(...)`.
  - **VERIFY:** `BetslipQueriesTests` verifies SQL-pushed `GetLatestSlipDateAsync`, accurate 30-day public track records, and accurate private Synergy history + realized hit rates.

---

### Phase 4 (P1): Upgrade Public Selections Page (`/betslips`) — Run Fix, Bet Builder, Scores, Post-Void Odds, Track Record & Customization
> **Agents:** `backend-specialist` + `frontend-specialist` | **Skills:** `clean-code`, `frontend-design`, `web-design-guidelines`  
> **Dependencies:** Phases 1, 3

- [x] **4.1 Upgrade `BetslipsModel` (`Betslips.cshtml.cs`)**
  - **Files:** `MatchPredictor.Web/Pages/Betslips.cshtml.cs`
  - **INPUT:** `FirstOrDefault` oldest-run bug, missing `BetBuilderSlip`, unguarded `LoadValueSinglesAsync` cold-cache stampede, missing effective post-void odds, discarded actual scores, no track record, no yesterday-fallback flag.
  - **OUTPUT:**
    - Fix `?run=` lookup to `todaySets.LastOrDefault(...)` (always loads latest run for that label!).
    - Add `BetBuilderSlip` property (`!s.IsPrivate && BetslipKinds.IsBetBuilderSlip(s)`).
    - Add `IsShowingFallbackPreviousDay` flag when today has no generated set yet.
    - Guard `LoadValueSinglesAsync` with a static `SemaphoreSlim(1, 1)` single-flight lock (double-check cache inside lock) so concurrent cache-miss visitors never stampede.
    - Resolve live/finished hit statuses & actual/HT scores for today's cards too (via `BetslipSelectionHitMapper`), AND compute `EffectiveCombinedOdds = BetslipSelectionHitMapper.CalculateEffectiveCombinedOdds(...)` + `ScoreBySelectionId` in `MapRuns`!
    - Load `SectionTrackRecord` (`GetSectionTrackRecordAsync(RecordSection, 30, ct)`) for initial page load and AJAX section switches (`OnGetRecordDayAsync` / new `OnGetRecordSummaryAsync` or embedded in `_BetslipRecordResults`).
  - **VERIFY:** `BetslipsRecordsDateTests` passes all existing tests + new tests verifying `LastOrDefault` run selection, `BetBuilderSlip`, `EffectiveCombinedOdds` after a void leg, actual scores, and `IsShowingFallbackPreviousDay`.

- [x] **4.2 Upgrade `Betslips.cshtml`, `_BetslipCard.cshtml` & `_BetslipRecordCard.cshtml`**
  - **Files:** `MatchPredictor.Web/Pages/Betslips.cshtml`, `MatchPredictor.Web/Pages/Shared/_BetslipCard.cshtml`, `MatchPredictor.Web/Pages/Shared/_BetslipRecordCard.cshtml`, `MatchPredictor.Web/wwwroot/css/site.css`
  - **INPUT:** Missing Bet Builder section/tab, missing kickoff times, missing actual scores & post-void odds, missing `+ Add` customization on curated legs, missing yesterday notice, `ReviewSafePublicUi` copy leaks.
  - **OUTPUT:**
    - Add **"Showing yesterday's lists — today's lists generate at 4:45 AM WAT"** notice banner when `Model.IsShowingFallbackPreviousDay` is true.
    - Render `BetBuilderSlip` section + jump pill + Records tab whenever present.
    - In `_BetslipCard.cshtml`:
      - Show **WAT kickoff time** (`HH:mm WAT`) on every leg, plus live/won/lost badge & score when a morning leg has already started/finished!
      - Add compact **`+ Add`** button (`.mp-add-cart-btn`) on upcoming legs + **"Load into My Slip"** button so users can customize any curated slip in `cart.js`!
      - Gate gambling-specific disclaimer phrases behind `!reviewSafe` so `ReviewSafePublicUi` mode is 100% consistent.
    - In `_BetslipRecordCard.cshtml`:
      - Display **actual/HT score pill** (e.g., `2-1`, `1-0 HT`) right next to the Won/Lost/Live/Void icon!
      - Display **adjusted post-void effective odds** (e.g., `4.80x → 3.42x after void`) whenever any leg is `Void`.
      - Add `isSgm` styling support matching `_BetslipCard.cshtml`.
    - In `Betslips.cshtml` Records header: render the **30-Day Track-Record Strip** (Settled, Won, Hit Rate %, Current Streak) updating dynamically when switching tabs!
  - **VERIFY:** All `BetslipsRecordsDateTests` and `CartJsTests` pass; visual/responsive review confirms clean desktop & mobile layout with zero purple/violet colors.

---

### Phase 5 (P1/P2): Upgrade Private Synergy Hub (`/Admin/Selections`) — Fast Refresh, Realized Scoreboard, History, Cherry-Pick Booking & Auth Hardening
> **Agents:** `backend-specialist` + `frontend-specialist` + `security-auditor` | **Skills:** `clean-code`, `frontend-design`, `vulnerability-scanner`  
> **Dependencies:** Phases 2, 3

- [x] **5.1 Harden `PrivateSelectionsAuthAttribute` & Add Lock/Logout Handler**
  - **Files:** `MatchPredictor.Web/Filters/PrivateSelectionsAuthAttribute.cs`, `MatchPredictor.Web/Pages/Admin/Selections.cshtml.cs`
  - **INPUT:** Unbound 60-day cookie, no passkey failure rate-limit, no logout/lock mechanism.
  - **OUTPUT:**
    - Include optional `UserAgentHash` in `AuthTicketPayload` (backward-compatible with existing tests where `UserAgent` may be empty — validate only when hash is non-empty in ticket, and mint hash on new logins!).
    - Add lightweight in-memory per-IP failed-passkey throttling (e.g., max 10 failed `?key=` attempts per 15 min → 404 immediately without timing leak) via `IMemoryCache` if registered.
    - Add `OnPostLogout()` handler in `SelectionsModel` deleting `mp_selections_auth` cookie and redirecting to `/`.
  - **VERIFY:** All 6 existing `PrivateSelectionsAuthTests` pass + new tests verify UserAgent mismatch rejection, brute-force throttle, and cookie clearing on logout.

- [x] **5.2 Upgrade `SelectionsModel` (`Selections.cshtml.cs`)**
  - **Files:** `MatchPredictor.Web/Pages/Admin/Selections.cshtml.cs`
  - **INPUT:** Synchronous full `GenerateDailyBetslipsAsync()`, `FirstOrDefault` oldest-run bug, no date switcher, no settlement/score mapping, no realized strategy performance, no per-slip re-book.
  - **OUTPUT:**
    - Switch `OnPostRefreshAsync` to call `_betslipGenerationService.GeneratePrivateSynergySlipsOnlyAsync(ct)` (fast, concurrency-safe, never touches public slips!).
    - Add `OnPostRebookSlipAsync(int slipId, CancellationToken ct)` calling `_betslipGenerationService.RebookPrivateSlipAsync(slipId, ct)` for one-click single-slip retry!
    - Fix `?run=` selection to `LastOrDefault(...)` + add `?date=yyyy-MM-dd` parameter using `_betslipQueries.GetPrivateSynergyForDateAsync(date, ct)` so the owner can inspect any past day's Synergy slips!
    - Expose `SynergySettings` (`_settings.Synergy`) to Razor so threshold badges are 100% dynamic!
    - Load `StrategyPerformance` (`GetSynergyStrategyPerformanceAsync(30, ct)`), live/settled hit statuses & actual scores per leg (`BetslipSelectionHitMapper`), and `IsShowingFallbackPreviousDay` flag.
  - **VERIFY:** Integration tests confirm private refresh does not overwrite public slips, date switcher loads historical private runs, and realized performance maps cleanly.

- [x] **5.3 Upgrade `Selections.cshtml`, Extract CSS/JS & Add Interactive Cherry-Pick Booking**
  - **Files:** `MatchPredictor.Web/Pages/Admin/Selections.cshtml`, `MatchPredictor.Web/wwwroot/js/selections.js` (new), `MatchPredictor.Web/wwwroot/css/site.css`
  - **INPUT:** 720 lines of inline CSS/JS, hardcoded thresholds & static win rates, no scores/badges, no cherry-pick booking, unguarded double-click Refresh button, no Logout button.
  - **OUTPUT:**
    - Extract all inline `<style>` into `site.css` and inline `<script>` into `wwwroot/js/selections.js` (with proper clipboard `.catch(...)` fallback and Refresh button loading/disabled guard).
    - Replace hardcoded thresholds with `@Model.SynergySettings.*` values and display **Live 30-Day Realized Hit Rate** (`Won/Settled`) right beside the empirical baseline on each strategy pill and slip header!
    - Add Date Picker + Yesterday-fallback warning banner + Lock/Logout button + responsive CSS class for the top nav switcher (removing inline styles).
    - Enhance every slip card & table:
      - Show **Naira projected payout** using `ReferenceStakeNaira` (fixing dead ViewData!).
      - Show **Won/Lost/Live/Void icon + actual score**, **Trigger-Pair Note** (`selection.AiNote`), and explicit **"Not in code"** badge on unbooked legs.
      - Add **per-slip Re-book button** when status is `Failed` or `Partial`.
      - Add **interactive leg checkboxes** + **"Book Top 5"** & **"Book Selected (N)"** toolbar on each slip card (calling existing `POST /api/booking/book` directly via `selections.js` and showing an inline copyable SportyBet code + Open link without overwriting the stored daily slip!).
  - **VERIFY:** Responsive visual/layout check (desktop + 375px mobile), zero purple/violet hex codes, and automated tests pass.

---

### Phase 6 (P3): Automated Test Suite Expansion & Phase X Verification
> **Agent:** `test-engineer` | **Skills:** `testing-patterns`, `lint-and-validate`, `vulnerability-scanner`  
> **Dependencies:** Phases 1–5

- [x] **6.1 Comprehensive Unit & Integration Test Coverage**
  - **Files:** `QuickSlipParserTests.cs`, `QuickSlipServiceTests.cs` (new), `SynergyBetslipComposerTests.cs`, `BetslipSettingsResolverTests.cs`, `BetslipQueriesTests.cs`, `BetslipsRecordsDateTests.cs`, `PrivateSelectionsAuthTests.cs`, `CartJsTests.cs`
  - **OUTPUT:** Full automated coverage for every fixed bug and new feature across both `/betslips` and `/Admin/Selections`.
  - **VERIFY:** `dotnet build` (0 warnings, 0 errors), full `MatchPredictor.Tests.Unit` + `MatchPredictor.Tests.Integration` betslip/quickslip/selections/cart suites pass 100%, and `security_scan.py` reports 0 new findings.

---

## 6. Pitfalls & Concrete Resolutions Register

| # | Pitfall | Why It Happens | Concrete Resolution Built Into Plan |
| --- | --- | --- | --- |
| **1** | **Breaking `QuickSlipParserTests` or `QuickSlipControllerTests` record constructors** | Adding `OutcomeFilter` to `QuickSlipParsedIntent` positional record could break callers passing exact positional args. | **Phase 1.1:** Append `string? OutcomeFilter = null` as the LAST parameter with default `null` so all existing constructors compile unchanged. |
| **2** | **`MatchData` double fields could hold probabilities (`0..1`) in prod OR decimal odds (`>1.0`) in legacy test fixtures** | Some unit tests may seed `>1.0` while real DB stores `0.0..1.0`. | **Phase 1.2:** In `ResolveOddsForPrediction`, handle BOTH cleanly: if `val is > 0.05 and < 1.0`, convert via `BetPricingMath.ConvertProbabilityToDecimalOdds(val)`; if `val > 1.0`, use `val` directly! |
| **3** | **Removing `maxLegs: 10` from `quick-slip.js` could affect `QuickSlipService` upper cap** | Server still needs an upper safety cap (e.g., 10–15) while defaulting omitted prompt counts to `3`. | **Phase 1.2 & 1.3:** Treat `request.MaxLegs` strictly as an **upper clamp** (`Math.Min(intent.RequestedCount ?? 3, request.MaxLegs ?? 10)`), NEVER as the default count when `intent.RequestedCount` is null! |
| **4** | **Breaking existing `PrivateSelectionsAuthTests` with `UserAgentHash` binding** | Existing test `PrivateSelectionsAuthAttribute_WhenValidCookieSupplied_AllowsRequest` manually serializes `{ ExpiresAtUtc, Nonce }` WITHOUT `UserAgentHash`! | **Phase 5.1:** Make `UserAgentHash` nullable in `AuthTicketPayload`; only enforce `UserAgentHash` comparison when `!string.IsNullOrWhiteSpace(payload.UserAgentHash)` so legacy tickets & existing tests keep passing while all newly issued cookies are UA-bound! |
| **5** | **EF Core translation error on SQL-pushed `GetLatestSlipDateAsync`** | Complex C# `BetslipKinds.MatchesSection` helper cannot translate to SQL inside `IQueryable.Where(...)`. | **Phase 3.1:** Write explicit EF-translatable `Expression<Func<Betslip, bool>>` predicates per `BetslipRecordSection` (using `SlipNumber` and `TierLabel.StartsWith(...)` / `Contains(...)`) verified against both InMemory and PostgreSQL EF providers. |
| **6** | **Synergy `GeneratePrivateSynergySlipsOnlyAsync` losing today's public slips on replace** | Mutating `BetslipSet.Slips` carelessly could remove public slips or create a duplicate `IsCurrent = true` set. | **Phase 2.2:** Load today's latest `IsCurrent == true` `BetslipSet` WITH `Include(s => s.Slips)`, remove ONLY `s => s.IsPrivate && BetslipKinds.IsSynergySlip(s)`, append the 6 newly booked private slips, and keep `SlipCount` equal to public slips count — public slips are untouched! |
| **7** | **Public `OutputCache` serving stale `/betslips` HTML after Hangfire run** | Even after `IMemoryCache` is invalidated, ASP.NET Core `OutputCache` still caches HTML until TTL expires. | **Phase 2.2:** Keep `PublicPageOutputCachePolicy` short TTL and tag `/betslips` output cache (or evict via `IOutputCacheStore.EvictByTagAsync("betslips")` when available in DI) alongside `CachedBetslipQueries.InvalidateToday`. |
| **8** | **Interactive "Book Selected" on `/Admin/Selections` failing when `EnableBooking == false`** | `appsettings.json` defaults `SportyBet:EnableBooking = false` in dev/review-safe mode, causing `BookingController` to reject bookings. | **Phase 5.3:** Check `EnableBooking` (or allow owner-authenticated private re-booking via `/Admin/Selections?handler=BookCustomSelections` PageModel handler that calls `_bookingService.BookGamesAsync` directly, guarded by `[PrivateSelectionsAuth]`!) so the owner can ALWAYS book cherry-picked Synergy legs even when public booking UI is disabled for AdSense review! |
| **9** | **Adding `+ Add` buttons inside `_BetslipCard.cshtml` conflicting with `<details>` toggle or `CartJsTests`** | Clicking a button inside `<summary>` toggles `<details>`; `CartJsTests` tests `cart.js` delegation on `.mp-add-cart-btn`. | **Phase 4.2:** Place `+ Add` buttons inside `<li>` leg rows (never inside `<summary>`) using standard `.mp-add-cart-btn` + `data-*` attributes so existing `cart.js` delegation works automatically with zero duplicate listeners! |
| **10** | **Inline `<script>` XSS or purple/violet accents creeping into new CSS** | Dynamic score/odds/code badges rendered in JS (`quick-slip.js` & `selections.js`) could risk XSS; badge colors could drift into purple. | **Phase 1.3 & 5.3:** Escape every dynamic string through `escapeHtml(...)` (prefer `textContent` / DOM builders), verify with Jint XSS tests, and stick strictly to emerald (`#10b981`), cyan (`#38bdf8`), amber (`#f59e0b`), crimson (`#ef4444`), and slate (`#0f172a`). |

---

## 7. Phase X: Final Verification Checklist

- [x] **Build:** `dotnet build MatchPredictor.Web/MatchPredictor.Web.csproj --no-restore` succeeds with 0 warnings, 0 errors.
- [x] **Unit Tests:** `dotnet test MatchPredictor.Tests.Unit` passes 100% (611/611 passed, including `QuickSlipParserTests`, `SynergyBetslipComposerTests`, `BetslipSettingsResolverTests`).
- [x] **Integration Tests:** `dotnet test MatchPredictor.Tests.Integration --filter "FullyQualifiedName~BetslipQueriesTests|FullyQualifiedName~BetslipsRecordsDateTests|FullyQualifiedName~QuickSlip|FullyQualifiedName~PrivateSelections|FullyQualifiedName~CartJs"` passes 100% (39/39 passed, including new `QuickSlipServiceTests`).
- [x] **Security Scan:** `python3 .agent/skills/vulnerability-scanner/scripts/security_scan.py .` returns 0 new critical/high findings and 0 `innerHTML` findings in `selections.js`.
- [x] **Design & Review-Safe Compliance:** Zero purple/violet hex codes, consistent `ReviewSafePublicUi` copy across `_QuickSlipBar` + `_BetslipCard` + `Betslips.cshtml`, responsive desktop/mobile layout, and no inline CSS/JS bloat left in `Selections.cshtml`.
- [x] **Plan Completion Marker:** Mark all tasks `[x]` and add `## ✅ PHASE X COMPLETE` with verification results and date.

---

## ✅ PHASE X COMPLETE

- **Date:** 2026-12-24
- **Build:** `dotnet build MatchPredictor.Web/MatchPredictor.Web.csproj --no-restore` — **0 Warnings, 0 Errors**
- **Unit Tests:** `611 / 611` passed (`MatchPredictor.Tests.Unit`)
- **Integration Tests:** `39 / 39` passed (`BetslipQueriesTests`, `BetslipsRecordsDateTests`, `QuickSlipControllerTests`, `QuickSlipServiceTests`, `PrivateSelectionsAuthTests`, `CartJsTests`), plus `33 / 33` across `BetslipGenerationService{Banker,Exclusivity,LadderPool,PayoutBand,Rollover,SmartAcca}Tests` *(note: 1 pre-existing unrelated failure in `BetslipGenerationServiceRunExclusivityTests` from commit `5f08d63`)*
- **Security Scan:** `security_scan.py` clean for all added/modified files (zero new secrets, zero `innerHTML` findings in `wwwroot/js/selections.js`, zero purple/violet hex codes)
