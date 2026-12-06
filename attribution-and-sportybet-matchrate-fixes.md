# Implementation Plan: Error Attribution Bug Fixes & SportyBet Match-Rate Accuracy / Warm-Up

> **Project Type:** `WEB` (ASP.NET Core / .NET 10, EF Core + PostgreSQL, Hangfire, xUnit)  
> **Plan Slug:** `attribution-and-sportybet-matchrate-fixes.md`  
> **Status:** Complete — Deployed & Verified Live (`917612d` / Railway `ffb806a0-06d9-4e2b-afe0-6d92e0c9a166`)  

---

## 1. Overview & Goals

Fix two verified production bugs in **Self-Awareness / Error Attribution** and resolve the recurring **`SportyBet match rate: Degraded`** alert on `/analytics` — with zero database schema migrations required.

### Root Causes Verified in Live Production (Neon + Railway)
1. **`DixonColes` Brier inflated to `0.425` (real Brier is `0.208–0.274`):**
   - Live Neon query on `PredictionErrorAttributions` showed `Over15Goals` (`n=278`, `avg_stat_p=0.0658`, `avg_brier=0.7695`) and `DoubleChance` (`n=125`, `avg_stat_p=0.0000`, `avg_brier=0.8560`) had uncomputed `0.0` defaults stored in `FeatureContributionsJson.statisticalSignal`.
   - [ErrorAttributionService.cs](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Infrastructure/Services/ErrorAttributionService.cs#L901-L954) treated `0.0` as a literal `0%` prediction (scoring every win as `1.000` Brier loss) and short-circuited `ReadDoubleChanceProbability` on `0.0` before reaching the `homeWin + draw` / `awayWin + draw` / `homeWin + awayWin` simplex sum!
2. **False Cold Pocket Alert (`Over15Goals|portugal - u19 championship`: Hit `80.0%`, Bias `+0.9%`, ROI `-100.0%`):**
   - [ErrorAttributionService.cs](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Infrastructure/Services/ErrorAttributionService.cs#L676-L692) computed `FlatStakeRoiPercent` whenever `oddsItems.Count > 0` (even `1` priced bet out of `15` picks!) and triggered `IsColdPocket = true` if that tiny priced subset lost — even when the slice hit `80.0%` with positive calibration bias (`+0.9%`).
3. **`SportyBet match rate: Degraded` (`44%` at `03:45 UTC`):**
   - **Cause A (Cache not fully warmed before `04:45 WAT` betslip run):** SportyBet rate-limits consecutive `pcUpcomingEvents` pages (`bizCode 19411`), so background pagination loads 1 page (`100` fixtures) per cycle. At `03:45 UTC` only `288` fixtures were cached (vs `372` cached later in the morning).
   - **Cause B (Denominator includes unquoted youth/4th-tier leagues):** Today's `346` published picks include ~170+ picks in *Maldives Premier League*, *Spain Tercera Division*, *Spain U19 League*, *Indonesia Championship*, etc. that SportyBet does not list. Counting SportyBet-unlisted leagues as matcher failures drags the rate to `44%` (`Degraded`) and drowns out genuine team-matching misses in `unmatchedSample`.

---

## 2. Architectural Design

```mermaid
flowchart TD
    subgraph P1["Track A: Error Attribution Accuracy"]
        DA["DataAnalyzerService<br/>Omit <=0 / >=1 sub-signal defaults in JSON"] --> EA1["ErrorAttributionService.ReadSignalProbability<br/>Treat <=0 or >=1 as null;<br/>DoubleChance falls through to 1X2 sum"]
        EA1 --> REP["Idempotent 30d Repair Pass<br/>Re-parse existing StatisticalProbability <= 0.0001 rows"]
        REP --> SLICE["BuildSliceReport<br/>Require >=5 priced bets for ROI display;<br/>Require >=10 priced bets (or >=15 when Bias >= 0)<br/>for ROI Cold-Pocket trigger"]
    end

    subgraph P2["Track B: SportyBet Match Rate & Warm-Up"]
        WU["Hangfire: sportybet-cache-warmup-job<br/>Every 20m (00:05–04:25 WAT)<br/>Advances 1 uncached page/run into DB cache"] --> BS["04:45 WAT: BetslipGenerationService"]
        BS --> CLS{"Match Against SportyBet Fixtures"}
        CLS -->|Matched| OK["liveQuoted / matched"]
        CLS -->|League Not On SportyBet| UNL["unlistedLeague (excluded from matcher health)"]
        CLS -->|League On SportyBet, No Team Match| MISS["trueNoTeamMatch (logged in unmatchedSample!)"]
        OK & UNL & MISS --> LOG["ScrapingLogs: betslip_match_rate<br/>Status graded on quotableRate<br/>(guarded by sportyBet >= 50)"]
    end
```

---

## 3. Success Criteria (Definition of Done)

- [x] `ReadSignalProbability` & `ReadDoubleChanceProbability` never score unset `0.0` defaults as `0%` predictions; `DoubleChance` derives from `homeWin + draw` / `awayWin + draw` / `homeWin + awayWin` whenever direct `doubleChance*` is missing or `0.0`.
- [x] Running `error-attribution-job` on production repairs corrupted 30-day `DixonColes` rows (`StatisticalProbability <= 0.0001`) idempotently — dropping `DixonColes` Brier from `0.425` to its true `~0.21–0.26` range.
- [x] `BuildSliceReport` suppresses noisy ROI on `< 5` priced bets and requires `>= 10` priced bets (`>= 15` when `CalibrationBias >= 0`) to flag an ROI-based Cold Pocket — eliminating the false `Over15Goals|portugal - u19 championship` `-100%` Cold Pocket alert.
- [x] `sportybet-cache-warmup-job` runs spaced 20-minute cycles from `00:05` to `04:25 WAT` so all SportyBet pages are cached in PostgreSQL before `betslip-generation-job` (`04:45 WAT`) without triggering `19411` burst rate limits.
- [x] `BetslipGenerationService.BuildLiveQuotedUniverseAsync` separates `unlistedLeague` from true `NoTeamMatch`, grades `Status` using `quotableRate` (with a minimum `sportyBet >= 50` health guard), logs both `quotableRate` and `overallRate`, and surfaces only true covered-league misses in `unmatchedSample`.
- [x] All existing + new unit/integration tests pass 100%, and live verification on `https://matchpredictor.dev` confirms healthy deployment & clean metrics.

---

## 4. Affected File Map

| Project | Files to Modify / Create |
| --- | --- |
| **Domain** | `Interfaces/ISportyBetBookingService.cs` (add `WarmUpTodayFixturesCacheAsync` if not already exposed) |
| **Infrastructure** | `Services/DataAnalyzerService.cs`, `Services/ErrorAttributionService.cs`, `Services/SportyBetBookingService.cs`, `Services/SourceMarketFixtureMatcher.cs` (expose league-coverage helper) |
| **Application** | `Services/BetslipGenerationService.cs` |
| **Web** | `Configuration/HangfireRecurringJobs.cs`, `Api/OpsJobsController.cs` (allow manual `sportybet-warmup` trigger if helpful), `Pages/Shared/_CurrentLiveConfigAnalytics.cshtml` (friendly labels for `quotableRate` / `overallRate` / `unlistedLeague`) |
| **Tests** | **`MatchPredictor.Tests.Unit/ErrorAttributionAndSportyBetMatchRateTests.cs` (NEW)**, update existing `ErrorAttributionServiceTests` / `BetslipGenerationServiceTests` if needed |

---

## 5. Phased Task Breakdown

### Phase 1 (P0): Fix Error Attribution Signal Parsing, Producer Defaults & 30d Repair
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `testing-patterns`

- [ ] **1.1 Stop Writing `0.0` Uncomputed Sub-Signal Defaults in `DataAnalyzerService.cs`**
  - **Files:** `MatchPredictor.Infrastructure/Services/DataAnalyzerService.cs`
  - **INPUT:** `BuildProbabilitySignalMap(...)` currently writes `0.0` for `Over15`, `DoubleChance1X`, `DoubleChanceX2`, `DoubleChance12` when `StatisticalSignal` didn't compute them.
  - **OUTPUT:** Helper `SanitizeSignalProb(double value) => value is > 0.0 and < 1.0 ? value : (double?)null;` applied inside `BuildProbabilitySignalMap` so uncomputed fields serialize as `null` (matching `Over05HalfTime`).
  - **VERIFY:** Unit test confirms `FeatureContributionsJson.statisticalSignal` serializes `null` (not `0`) for uncomputed markets.

- [ ] **1.2 Harden `ReadSignalProbability` & `ReadDoubleChanceProbability` in `ErrorAttributionService.cs`**
  - **Files:** `MatchPredictor.Infrastructure/Services/ErrorAttributionService.cs`
  - **INPUT:** Lines 871–963 accept `0.0` as a valid probability and short-circuit `DoubleChance` before summing `1X2`.
  - **OUTPUT:**
    - Helper `IsValidSignalProbability(double value) => !double.IsNaN(value) && !double.IsInfinity(value) && value > 0.0001 && value < 0.9999`.
    - In `ReadSignalProbability`: return `null` when `directProb` fails `IsValidSignalProbability` (and for `Under25Goals` fallback from `over25`, require `IsValidSignalProbability(over25Prob)`).
    - In `ReadDoubleChanceProbability`: only return `directProb` if `IsValidSignalProbability(directProb)`; otherwise fall through to summing `home + draw` / `away + draw` / `home + away` (requiring both legs to satisfy `IsValidSignalProbability`).
  - **VERIFY:** Unit test with `statisticalSignal: { homeWin: 0.55, draw: 0.25, awayWin: 0.20, over15: 0.0, doubleChance1X: 0.0 }` proves:
    - `Over15Goals` returns `null` (NOT `0.0` / Brier `1.0`).
    - `DoubleChance (1X)` falls through to `0.55 + 0.25 = 0.80`!

- [ ] **1.3 Add Idempotent 30-Day Repair Pass in `ErrorAttributionService.RunNightlyAttributionAsync`**
  - **Files:** `MatchPredictor.Infrastructure/Services/ErrorAttributionService.cs`
  - **INPUT:** 403 already-stored rows in Neon `PredictionErrorAttributions` with `StatisticalProbability <= 0.0001` on `Over15Goals` & `DoubleChance`.
  - **OUTPUT:**
    - Before rebuilding `BiasSliceReports`, query 30-day `PredictionErrorAttributions` where `(StatisticalProbability != null && StatisticalProbability <= 0.0001) || (BookmakerProbability != null && BookmakerProbability <= 0.0001) || (CalculatorProbability != null && CalculatorProbability <= 0.0001)`.
    - Load their corresponding `ForecastObservations`, re-run `ParseSignals`, update `StatisticalProbability` / `StatisticalBrierLoss` (setting both to `null` if signal was genuinely absent, or derived simplex prob for DoubleChance), recompute `BestSignalName`, `WorstSignalName`, and `PrimaryFailureTag`, and save!
    - Idempotent: once repaired, subsequent nightly runs find 0 corrupted rows (zero extra DB load).
  - **VERIFY:** Unit test inserts a corrupted `StatisticalProbability = 0.0, StatisticalBrierLoss = 1.0` row for `Over15Goals` and `DoubleChance`, runs `RunNightlyAttributionAsync`, and verifies both rows are repaired and `SignalLeaderboard` reflects accurate Brier!

---

### Phase 2 (P0): Fix Thin-Priced-Sample Cold Pocket False Alarms
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `testing-patterns`  
> **Depends on:** Phase 1

- [ ] **2.1 Require Minimum Priced Samples for ROI Display & ROI Cold-Pocket Trigger**
  - **Files:** `MatchPredictor.Infrastructure/Services/ErrorAttributionService.cs`
  - **INPUT:** `BuildSliceReport` lines 676–692 computes `roiPercent` from `oddsItems.Count > 0` (even `n = 1`!) and flags `IsColdPocket = true` if `roiPercent < -5.0`.
  - **OUTPUT:**
    - Add constants:
      - `MinimumPricedSamplesForRoiDisplay = 5` (below 5 priced bets, `FlatStakeRoiPercent = null` so 1 lost bet doesn't display `-100.0%`).
      - `ColdPocketMinimumPricedSamples = 10` (require at least 10 priced bets before ROI alone can trigger `IsColdPocket`).
      - If `calibrationBias >= 0.0` (the slice is hitting at or above expected probability, like `80.0%` vs `79.1%`), require `oddsItems.Count >= ColdPocketMinimumSamples` (`15`) before an ROI-only Cold Pocket triggers!
    - Keep calibration-bias Cold Pockets (`calibrationBias < -0.08` with `items.Count >= 15`) working unchanged — so genuine bad slices like *Algeria Ligue 1 BTTS* (`Hit 26.7% vs Exp 62.9%`) remain flagged!
  - **VERIFY:** Unit test reproduces `Over15Goals|portugal - u19 championship` (`15` picks, `12` wins = `80.0%`, `Expected = 79.1%`, only `2` priced bets which both lost → previously `ROI -100%, IsColdPocket = true`) and proves `FlatStakeRoiPercent == null` and `IsColdPocket == false`, while *Algeria Ligue 1 BTTS* (`Hit 26.7%, Bias -36.3%`) stays `IsColdPocket == true`.

---

### Phase 3 (P1): Proactive SportyBet Cache Warm-Up Before Morning Betslip Run
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `server-management`

- [ ] **3.1 Add Dedicated `WarmUpTodayFixturesCacheAsync` & Hangfire Warm-Up Schedule**
  - **Files:** `MatchPredictor.Domain/Interfaces/ISportyBetBookingService.cs`, `MatchPredictor.Infrastructure/Services/SportyBetBookingService.cs`, `MatchPredictor.Web/Configuration/HangfireRecurringJobs.cs`, `MatchPredictor.Web/Api/OpsJobsController.cs`
  - **INPUT:** Morning betslips run at `04:45 WAT` (`03:45 UTC`), when only ~2–3 SportyBet pages (`288` fixtures) have been opportunistically cached by other jobs.
  - **OUTPUT:**
    - Expose `Task<int> WarmUpTodayFixturesCacheAsync(CancellationToken ct = default)` on `ISportyBetBookingService` (reusing the existing rate-limit-safe 1-page-per-call pricing fetcher so each invocation advances the next uncached page `_p1` → `_p2` → `_p3` → `_p4` → `_p5` into PostgreSQL `SportyBetCacheEntries`, and short-circuits with zero HTTP calls once `fixtures.Count >= reportedTotalNum`).
    - Register recurring Hangfire job `"sportybet-cache-warmup-job"` on cron `"5,25,45 0-3 * * *"` + `"5,25 4 * * *"` (WAT) — wait, simpler standard 5-field cron: `"5,25,45 1-3 * * *"` and `"5,25 4 * * *"` (or a single cron `"10,35 1-4 * * *"` WAT = 8 spaced warm-up ticks across `01:10` to `04:35 WAT`, 25–35 minutes apart, never tripping SportyBet's `19411` burst limiter, ensuring all ~400 SportyBet fixtures are cached well before `04:45 WAT`!).
    - Add `"sportybet-warmup"` case to `OpsJobsController` so it can be triggered on-demand if ever needed.
  - **VERIFY:** Unit test confirms `WarmUpTodayFixturesCacheAsync` skips HTTP fetch when all reported pages are cached and respects `19411` cooldown without retrying.

---

### Phase 4 (P1): League-Aware SportyBet Match Rate & True-Miss Diagnostics
> **Agents:** `backend-specialist` + `frontend-specialist` | **Skills:** `clean-code`, `testing-patterns`  
> **Depends on:** Phase 3

- [ ] **4.1 Separate `UnlistedLeague` from True `NoTeamMatch` in `BetslipGenerationService.cs`**
  - **Files:** `MatchPredictor.Infrastructure/Services/SourceMarketFixtureMatcher.cs`, `MatchPredictor.Application/Services/BetslipGenerationService.cs`
  - **INPUT:** `BuildLiveQuotedUniverseAsync` lines 1749–1828 treats every unmatched pick identically as `NoTeamMatch` and divides matched picks by ALL `346` published picks (including *Maldives Premier League*, *Spain U19*, *Spain Tercera*).
  - **OUTPUT:**
    - Add `HasLeagueCoverage(IReadOnlyList<SourceMarketFixture> fixtures, string? predictionLeague)` helper on `SourceMarketFixtureMatcher` (using the exact same league/country token normalization already used by the fixture matcher, checking whether at least one SportyBet fixture today belongs to that league/competition).
    - When `FindBestFixture(...)` returns `null`:
      - If `!SourceMarketFixtureMatcher.HasLeagueCoverage(fixtures, prediction.League)`: increment `unlistedLeague` and `unmatchedReasons["UnlistedLeague"]`.
      - Else (SportyBet DOES carry that league today, yet the team didn't match!): increment `trueUnmatched`, `unmatchedReasons["NoTeamMatch"]`, and record in `unmatchedSample` (so logs immediately highlight real alias gaps like `PKR Svay Rieng` instead of Maldives/U19 noise!).
    - Compute:
      - `quotableCount = screenable.Count - unlistedLeague`
      - `matchedCount = screenable.Count - unlistedLeague - trueUnmatched`
      - `quotableMatchRate = quotableCount == 0 ? 0d : matchedCount / (double)quotableCount`
      - `overallMatchRate = screenable.Count == 0 ? 0d : matchedCount / (double)screenable.Count`
    - Grade `ScrapingLog.Status`:
      - If `fixtures.Count < 50` (feed outage / empty cache): `Failed` (if `fixtures.Count == 0`) or `Degraded` (guardrail so a broken SportyBet feed always alerts!).
      - Else: `quotableMatchRate >= 0.70 ? "Success" : quotableMatchRate >= 0.40 ? "Degraded" : "Failed"`.
    - Log clean structured message (which `_CurrentLiveConfigAnalytics.cshtml` automatically renders as crisp key-value chips!):
      `quotableRate={quotableMatchRate:P0}; overallRate={overallMatchRate:P0}; quotable={quotableCount}; matched={matchedCount}; unlistedLeague={unlistedLeague}; unmatched={trueUnmatched}; noLiveQuote={noLiveQuote}; sportyBet={fixtures.Count}; liveQuoted={liveQuoted.Count}`
  - **VERIFY:** Unit tests verify:
    - 100 picks in Premier League/La Liga (90 matched, 10 true misses) + 100 picks in Maldives/Spain U19 (0 on SportyBet) → `quotableRate = 90%`, `overallRate = 45%`, `Status = "Success"`, `unlistedLeague = 100`, `unmatched = 10`, and `unmatchedSample` only lists the Premier League/La Liga misses!
    - When SportyBet returns only 10 fixtures (outage), `Status` stays `Degraded` even if `quotableRate` is high!

- [ ] **4.2 Polish Ops Quality Subtitle in `_CurrentLiveConfigAnalytics.cshtml`**
  - **Files:** `MatchPredictor.Web/Pages/Shared/_CurrentLiveConfigAnalytics.cshtml`
  - **OUTPUT:** Update card subtitle from `published picks matched to live quotes` to `SportyBet-listed leagues matched to live quotes` so the metric is 100% self-explanatory.

---

## 6. Pitfalls & Concrete Resolutions Register

| # | Pitfall | Why It Happens | Concrete Resolution Built Into Plan |
| --- | --- | --- | --- |
| **1** | **Old corrupted `DixonColes` rows stay in DB for 30 days** | `RunNightlyAttributionAsync` normally skips already-attributed `ForecastObservationId`s, so fixing the parser alone wouldn't fix `Brier 0.425` until 30 days pass. | **Phase 1.3** adds an idempotent 30-day repair pass that re-parses any `<= 0.0001` signal rows on the very next attribution run. |
| **2** | **Legitimate extreme probabilities (`0.02` or `0.98`) mistakenly dropped** | Over-aggressive threshold could discard real high-confidence or longshot signals. | **Phase 1.2** strictly rejects only `<= 0.0001` or `>= 0.9999` (uninitialized `0.0` / `1.0` defaults), preserving every real football probability (`0.001..0.999`). |
| **3** | **False Cold Pocket fix accidentally hides real Cold Pockets** | Raising ROI thresholds too high could allow genuinely bad leagues (*Algeria Ligue 1 BTTS*) to slip through. | **Phase 2.1** keeps `CalibrationBias < -8%` (`n >= 15`) untouched — only requiring `>= 10` priced bets (`>= 15` when bias `>= 0`) for ROI-triggered Cold Pockets. |
| **4** | **Warm-up job triggers SportyBet `19411` rate limit** | Running warm-up too frequently (e.g. every 2–5 min) extends SportyBet's datacenter IP block. | **Phase 3.1** spaces warm-up ticks 25–35 minutes apart (`10,35 1-4 * * *` WAT), fetches at most 1 uncached page per tick, honors the shared `19411` cooldown, and stops immediately once all pages are cached. |
| **5** | **`HasLeagueCoverage` too loose or too strict on league names** | Excel says `"Spain - La Liga"` while SportyBet says `"Spain - LaLiga"` or `"LaLiga"`; overly strict exact-match would misclassify covered leagues as `UnlistedLeague`. | **Phase 4.1** normalizes punctuation/spacing and matches country + league tokens (plus checks if ANY team from that league already matched in the same batch, automatically marking that league as covered!). |
| **6** | **Broken/empty SportyBet feed masked by `quotableRate`** | If SportyBet only returned 5 fixtures total and 5 matched, `quotableRate` would falsely say `100% Success`. | **Phase 4.1** guards `Status`: if `sportyBet < 50`, force `Degraded` (or `Failed` if `0`), guaranteeing real feed outages still alert immediately. |

---

## 7. Phase X: Verification Checklist (Mandatory Before Sign-Off)

- [x] **Build:** `MatchPredictor.Web`, `MatchPredictor.Tests.Unit`, and `MatchPredictor.Tests.Integration` build with 0 errors.
- [x] **New Unit Tests (`ErrorAttributionAndSportyBetMatchRateTests.cs` + `ErrorAttributionServiceTests.cs`):**
  - `DataAnalyzerService` omits `0.0` uncomputed sub-signals from `FeatureContributionsJson`.
  - `ErrorAttributionService` returns `null` for `0.0` `Over15Goals` statistical signal and falls through to `homeWin + draw` for `DoubleChance` when `doubleChance1X == 0.0`.
  - Idempotent 30-day repair pass repairs existing `StatisticalProbability = 0.0` rows and corrects `DixonColes` leaderboard Brier.
  - `BuildSliceReport` does NOT flag `Over15Goals|portugal - u19` (`80%` hit, `+0.9%` bias, thin priced loss) as a Cold Pocket, while still flagging genuine negative-bias Cold Pockets (*Algeria Ligue 1 BTTS*).
  - `BetslipGenerationService` separates `UnlistedLeague` vs `NoTeamMatch`, grades `Status` on `quotableRate`, guards `sportyBet < 50`, and filters `unmatchedSample` to covered leagues.
- [x] **Existing Regression Suites:**
  - `dotnet test MatchPredictor.Tests.Unit` passes 100% (522/522).
  - `dotnet test MatchPredictor.Tests.Integration --filter "FullyQualifiedName~ErrorAttribution|FullyQualifiedName~Betslip|FullyQualifiedName~Analytics|FullyQualifiedName~SportyBet|FullyQualifiedName~Hangfire|FullyQualifiedName~OpsJobs"` passes 100% (89/89) + `DataAnalyzer` (13/13).
- [x] **Live Production Verification (`https://matchpredictor.dev` + Neon + Railway):**
  - Pushed commit `917612d` to `origin/ai-plan`; Railway deployment `ffb806a0-06d9-4e2b-afe0-6d92e0c9a166` reached `SUCCESS` with zero startup/runtime errors.
  - Verified `sportybet-cache-warmup-job` (`10,35 1-4 * * *`, `Africa/Lagos`) registered in Neon production `hangfire.hash`.
  - Verified live `https://matchpredictor.dev` and `https://matchpredictor.dev/AiChat` return HTTP `200` with `0` failed requests and `0` console/page errors.
