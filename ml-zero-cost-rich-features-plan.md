# Implementation Plan: Zero-Cost ML Feature Enrichment (Option B)

> **Project Type:** `WEB` (ASP.NET Core / .NET 10, ML.NET LightGBM, EF Core + PostgreSQL, xUnit)  
> **Plan Slug:** `ml-zero-cost-rich-features-plan.md`  
> **Status:** Complete — Deployed & Verified Live (`18fdac8` / Railway `0e4fa3b6-f979-40d6-9a48-a5051e449347`)  

---

## 1. Overview & Goals

Upgrade `MarketPredictionModelService`'s LightGBM feature vector from **19 → 34 features** using high-signal, **\$0** features that **already exist in PostgreSQL (`ForecastObservations`, `MatchDatas`, `FixtureFeatureSnapshots`)** — with **zero paid subscriptions**, **zero scraping**, and **zero database schema migrations**.

### Live Neon Historical Coverage Verified (`br-cool-snow-axdo2rd8`)
| Existing Data Source | Live 180d Coverage | New Signal Unlocked for LightGBM |
| :--- | :--- | :--- |
| `ForecastObservations.FeatureContributionsJson` | **267,320 / 274,581 (97.4%)** | Bookmaker-vs-Calculator gap, DixonColes-vs-Calculator gap, Signal Spread, Cross-market `1X2` dominance, `Draw`, `Over 2.5`, `BTTS` |
| `MatchDatas` (Excel AH & O/U curves) | **28,024 / 37,234 (75.3%) AH**, **25,533 (68.6%) O3.5** across last 90d | Asian Handicap home supremacy (`AhZeroHome` / `AhMinusHalfHome`), blowout line (`AhMinusOneHome`), `Over 1.5` floor & `Over 3.5` tail probabilities |
| `FixtureFeatureSnapshots` | **79,177 / 89,086 (88.9%)** | Opponent-matched `ExpectedTotalGoalsProxy`, `GoalSupremacyProxy`, `MinTeamScoringProxy` (strongest non-odds BTTS signal), `FormPointsDifferential` |
| `ForecastObservations.League` / `MatchData.League` | **100%** | `LeagueEfficiencyTierCode` (`TopTier = 2`, `Secondary = 1`, `Lower = 0`) so LightGBM learns league-tier trust |

---

## 2. Feature Specification (15 New Zero-Cost Features)

Every new feature is computed identically at **training time** (`BuildTrainingRow`) and **live inference time** (`TryPredict` / `TryPredictChallenger`), with strict `(0.0001, 0.9999)` sanitization (`float.NaN` when missing, handled natively by LightGBM):

| Group | Feature Name | Formula / Source | Why It Helps |
| :--- | :--- | :--- | :--- |
| **A. Signal Disagreement** | `BookmakerMinusCalculator` | `Bookmaker − Calculator` (or `NaN`) | Captures overconfidence regimes (`>+10%` divergence has `-15.9%` bias live) |
| | `StatisticalMinusCalculator` | `Statistical − Calculator` (or `NaN`) | Captures Dixon-Coles tactical edge over feed |
| | `SignalSpread` | `max(signals) − min(signals)` when ≥ 2 signals (or `NaN`) | Ensemble uncertainty / consensus tightness |
| **B. Cross-Market Context** | `CrossMarketMatchDominance` | `|HomeWin − AwayWin|` from `MatchData` / `sourceSignals` | Mismatch strength (key for Draw, BTTS, Over/Under) |
| | `CrossMarketDrawProb` | Normalized `Draw` prob from `MatchData` / `sourceSignals` | Stalemate / low-scoring risk |
| | `CrossMarketOver25Prob` | Normalized `Over 2.5` prob from `MatchData` / `sourceSignals` | Match tempo indicator for BTTS, 1X2, Over 0.5 HT |
| | `CrossMarketBttsProb` | Normalized `BTTS Yes` prob from `MatchData` / `sourceSignals` | Two-way scoring likelihood for Over/Under, Draw |
| **C. AH & O/U Curve** | `Over15CurveProb` | Sanitized `MatchData.OverOnePointFive` | Goal-floor tempo probability |
| | `Over35CurveProb` | Sanitized `MatchData.OverThreeGoals` | High-scoring / shootout tail probability |
| | `AhHomeWinLineProb` | Sanitized `MatchData.AhZeroHome` (fallback `AhMinusHalfHome`) | Market-implied draw-no-bet home dominance |
| | `AhHomeBlowoutProb` | Sanitized `MatchData.AhMinusOneHome` | Market-implied 2+ goal margin probability |
| **D. Team & League Interactions** | `FormPointsDifferential` | `HomeFormPoints − AwayFormPoints` | Direct momentum edge |
| | `ExpectedTotalGoalsProxy` | `0.5*(HomeGF + AwayGA) + 0.5*(AwayGF + HomeGA)` | Opponent-matched expected total goals |
| | `GoalSupremacyProxy` | `0.5*(HomeGF + AwayGA) − 0.5*(AwayGF + HomeGA)` | Opponent-matched expected goal margin |
| | `MinTeamScoringProxy` | `min(0.5*(HomeGF + AwayGA), 0.5*(AwayGF + HomeGA))` | Weaker attack's scoring rate (#1 non-odds BTTS signal) |
| | `LeagueEfficiencyTierCode` | `TopTier = 2f`, `Secondary = 1f`, `Lower = 0f` | Market sharpness tier (`LeagueEfficiencyTierClassifier`) |

*(Note: 16 columns listed = 19 existing + 16 new = **35** `BaseFeatureColumns`. The 3 `XgFeatureColumns` remain cleanly gated out until a real xG source is ever wired.)*

---

## 3. Architectural Design & Parity Flow

```mermaid
flowchart LR
    subgraph Train["Training / Holdout (BuildMarketTrainingRowsAsync)"]
        FO["ForecastObservations (180d)"] --> PARSE["ParseSignals + ParseSourceSignals<br/>(Bookmaker, Calc, Stat, 1X2/O2.5/BTTS)"]
        MD["MatchDatas (FixtureKey lookup)"] --> CURVE["MatchMarketContext<br/>(AH lines, O1.5, O3.5, 1X2/O2.5/BTTS)"]
        FS["FixtureFeatureSnapshots"] --> FORM["Team Form + Attack/Defense Proxies"]
        PARSE & CURVE & FORM --> MAP["MapFeatures(...)<br/>35 identical columns"]
    end

    subgraph Infer["Live Inference (TryPredict / TryPredictChallenger)"]
        LIVE_MD["MatchData match"] --> LIVE_CURVE["MatchMarketContext.FromMatchData(match)"]
        LIVE_FS["LoadLatestFeatureSnapshot(match)"] --> LIVE_FORM["Team Form + Attack/Defense Proxies"]
        LIVE_CURVE & LIVE_FORM --> MAP2["MapFeatures(...)<br/>35 identical columns"]
    end

    MAP --> SCHEMA["_expectedFeatureSchemaJson<br/>Auto-retires old 19-col models;<br/>Trains fresh 35-col models on all 7 markets"]
```

---

## 4. Success Criteria (Definition of Done)

- [x] `MarketModelInput` and `BaseFeatureColumns` include all 16 new zero-cost features (35 base columns total), with `XgFeatureColumns` remaining gated until real xG exists.
- [x] Training (`BuildMarketTrainingRowsAsync`) bulk-loads `MatchMarketContext` from `MatchDatas` in a single query (`AsNoTracking`), falling back to `FeatureContributionsJson.sourceSignals` for older rows (>90d) where `MatchDatas` has been pruned.
- [x] Live inference (`TryPredict` & `TryPredictChallenger`) constructs `MatchMarketContext` directly from `MatchData` using the exact same normalization helper (`TryGetNormalizedOneX2`, `TryGetNormalizedOver25Pair`, `TryGetNormalizedBttsPair`, sanitized AH/O1.5/O3.5) — guaranteeing 100% train/serve parity.
- [x] Zero database migrations required; existing `FeatureSchemaJson` check safely retires stale 19-feature profiles and trains fresh 35-feature models on the next `RebuildProfilesAsync` / `TrainChallengerProfilesAsync` run.
- [x] All unit & integration tests (including new parity, sanitization, and LightGBM end-to-end training tests) pass 100%, and live production deployment on Railway (`0e4fa3b6-f979-40d6-9a48-a5051e449347`) + `https://matchpredictor.dev` is verified healthy.

---

## 5. Affected File Map

| Project | Files to Modify / Create |
| :--- | :--- |
| **Infrastructure** | `Services/MarketPredictionModelService.cs` (new `MatchMarketContext` record, `LoadMatchMarketContextLookupAsync`, `ParseSourceSignals`, expanded `MapFeatures` & `BaseFeatureColumns`) |
| **Tests (Unit)** | `MatchPredictor.Tests.Unit/MarketPredictionModelServiceTests.cs` (update schema assertions if any + add parity/feature math tests), `MatchPredictor.Tests.Unit/MlCalibrationAndFlashScoreHtTests.cs` |
| **Tests (Integration)** | `MatchPredictor.Tests.Integration/MarketPredictionModelServiceIntegrationTests.cs` (verify end-to-end 35-feature `RebuildProfilesAsync` & `TrainChallengerProfilesAsync` with `MatchDatas` join + `TryPredict` parity) |

---

## 6. Phased Task Breakdown

### Phase 1 (P0): Add `MatchMarketContext` & Feature Math in `MarketPredictionModelService.cs`
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `testing-patterns`

- [ ] **1.1 Define `MatchMarketContext` & Unified Extractors**
  - **Files:** `MatchPredictor.Infrastructure/Services/MarketPredictionModelService.cs`
  - **OUTPUT:**
    - `internal sealed record MatchMarketContext(...)` holding sanitized `HomeWin`, `Draw`, `AwayWin`, `Over25`, `BttsYes`, `Over15`, `Over35`, `AhZeroHome`, `AhMinusHalfHome`, `AhMinusOneHome`, `League`.
    - `internal static MatchMarketContext ExtractMarketContext(MatchData match)` for live inference (uses `TryGetNormalizedOneX2`, `TryGetNormalizedOver25Pair`, `TryGetNormalizedBttsPair`, and `(0.0001, 0.9999)` sanitization for `OverOnePointFive`, `OverThreeGoals`, `AhZeroHome`, `AhMinusHalfHome`, `AhMinusOneHome`).
    - `LoadMatchMarketContextLookupAsync(DateOnly cutoffDate, CancellationToken ct)` projecting only the needed numeric columns from `_dbContext.MatchDatas.AsNoTracking()` keyed by `FixtureKey` (ordered by latest `Id` per `FixtureKey`).
    - Fallback `ParseSourceSignals(string? featureContributionsJson)` reading `sourceSignals.{homeWin, draw, awayWin, over25, bttsYes}` for historical `ForecastObservations` older than `MatchDatas` retention.

- [ ] **1.2 Expand `BaseFeatureColumns`, `MarketModelInput`, and `MapFeatures`**
  - **Files:** `MatchPredictor.Infrastructure/Services/MarketPredictionModelService.cs`
  - **OUTPUT:**
    - Add the 16 new `float` properties to `MarketModelInput` and `BaseFeatureColumns` (total 35 base columns).
    - Compute all 16 features cleanly inside `MapFeatures(..., MatchMarketContext? marketContext = null)` (optional default parameter preserves backwards compatibility for existing callers/tests!).
    - Encode `LeagueEfficiencyTierCode`: `TopTier => 2f`, `Secondary => 1f`, else `0f` via `LeagueEfficiencyTierClassifier.Classify(marketContext?.League)`.
    - Wire `ExtractMarketContext(match)` in both `TryPredict` and `TryPredictChallenger`, and wire `matchContextLookup` into both `RebuildProfilesAsync` and `TrainChallengerProfilesAsync`.

---

### Phase 2 (P0): Unit & Integration Tests + Regression Audit
> **Agents:** `backend-specialist` | **Skills:** `testing-patterns`, `lint-and-validate`

- [ ] **2.1 Audit & Update Existing ML Tests**
  - Check `MarketPredictionModelServiceTests.cs` and `MarketPredictionModelServiceIntegrationTests.cs` for any hardcoded column counts or schema snapshots.
- [ ] **2.2 Add New Train/Serve Parity & Feature Math Tests**
  - Verify `BookmakerMinusCalculator`, `StatisticalMinusCalculator`, `SignalSpread` compute accurately and become `float.NaN` when inputs are missing.
  - Verify `ExpectedTotalGoalsProxy`, `GoalSupremacyProxy`, `MinTeamScoringProxy`, `FormPointsDifferential` math.
  - Verify `ExtractMarketContext(match)` at inference produces **bit-for-bit identical** feature vectors to `BuildTrainingRow(forecast, snapshots, matchContexts)` at training time!
  - Verify `LeagueEfficiencyTierCode` maps `Premier League` -> `2f`, `Eredivisie`/`Championship` -> `1f`, minor league -> `0f`.
  - Verify LightGBM trains & predicts cleanly with the 35-feature schema on in-memory EF Core (`RebuildProfilesAsync` + `TrainChallengerProfilesAsync` + `TryPredict`).

---

### Phase 3 (P0): Build, Security Scan, Deploy & Live Production Verification
> **Agents:** `orchestrator` + `backend-specialist` | **Skills:** `deployment-procedures`

- [ ] Build `MatchPredictor.Web`, `MatchPredictor.Tests.Unit`, and `MatchPredictor.Tests.Integration` (0 errors).
- [ ] Run full `MatchPredictor.Tests.Unit` and targeted `MatchPredictor.Tests.Integration` (100% pass).
- [ ] Run `security_scan.py` (0 new findings).
- [ ] Commit & push to `origin/ai-plan`; confirm Railway deployment reaches `SUCCESS` with zero startup/runtime errors.
- [ ] Verify `https://matchpredictor.dev/` and `https://matchpredictor.dev/AiChat` return HTTP `200` with zero errors.

---

## 7. Pitfalls & Concrete Resolutions Register

| # | Pitfall | Why It Happens | Concrete Resolution Built Into Plan |
| --- | --- | --- | --- |
| **1** | **Train/serve skew between `MatchDatas` and `sourceSignals`** | Older observations (>90d) lack `MatchDatas` rows, while recent ones have both `MatchDatas` and `sourceSignals`. | Always normalize `MatchData` `1X2`/`O2.5`/`BTTS` via the exact same `TryGetNormalized*` methods that wrote `sourceSignals`; use `MatchDatas` when present and fall back cleanly to `sourceSignals` for `CrossMarket*` features while leaving AH/O1.5/O3.5 as `float.NaN` when pruned. |
| **2** | **Duplicate `FixtureKey` rows in `MatchDatas`** | Re-ingesting Excel updates can create multiple rows per `FixtureKey`. | Group/deduplicate `LoadMatchMarketContextLookupAsync` by `FixtureKey` keeping the latest row (`OrderByDescending(m => m.Id)`). |
| **3** | **Memory pressure loading `MatchDatas` during nightly training** | Full `MatchData` entities carry strings and unused columns. | Project only the 12 needed fields (`AsNoTracking().Select(...)`) scoped to `MatchLocalDate >= cutoffDate` (~37k tiny structs ≈ < 5 MB RAM). |
| **4** | **Stale 19-feature model crashing at inference after schema bump** | ML.NET `PredictionEngine` expects exact column count in `Features`. | `MarketPredictionModelService` already guards via `FeatureSchemaJson == _expectedFeatureSchemaJson` in `LoadEngines` and `RebuildProfilesAsync` — old 19-feature models are safely skipped until the 35-feature models finish training. |
| **5** | **Existing tests calling `MapFeatures` with old 6-arg signature** | Direct unit test calls could fail to compile if signature breaks. | Keep `MatchMarketContext? marketContext = null` as an optional trailing parameter on `MapFeatures` and `BuildTrainingRow`. |
