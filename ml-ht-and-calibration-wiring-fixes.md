# Implementation Plan: ML Pipeline, Over 0.5 HT Settlement, Calibration & SofaScore Wiring Fixes

> **Project Type:** `WEB` (ASP.NET Core / .NET 10, EF Core + PostgreSQL, LightGBM / ML.NET, Hangfire, xUnit)  
> **Plan Slug:** `ml-ht-and-calibration-wiring-fixes.md`  
> **Status:** Complete — Deployed & Verified Live (`782ded7` / Railway `9b470286-b610-41c9-8845-37736b3fd2aa`)  

---

## 1. Overview & Goals

Fix **five verified production wiring bugs** discovered across ML Promotion Status, Over 0.5 HT Auto-Promote settlement, Isotonic Calibration, and SofaScore scraping — backed directly by live Neon (`br-cool-snow-axdo2rd8`) and Railway log evidence.

### Verified Root Causes in Live Production
1. **`BTTS` ML training labels inverted on ~17% of rows:**
   - [MarketPredictionModelService.cs](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Infrastructure/Services/MarketPredictionModelService.cs#L638-L672) queries `ForecastObservations` for `Market == BothTeamsScore` without selecting `PredictedOutcome`.
   - Live Neon has **5,776 `"BTTS"`** and **1,152 `"No BTTS"`** rows under `Market = 0`. On `"No BTTS"` rows, `OutcomeOccurred == true` means BTTS did *not* happen, yet `ReadSignal` feeds BTTS-Yes probabilities without inverting `Label`.
2. **`Over 2.5` ML Champion multiplied by `MlWeight = 0.000` + Apples-to-Oranges Shadow Gate:**
   - Live Neon `EnsembleWeightProfiles` holds 5-month-old rows from `2026-07-16/17` (`Bookmaker=0.9, Calculator=0, DixonColes=0, MlWeight=0.0`) that predate the Dec 2026 `MlWeight` column migration — silently zeroing out the promoted `Over 2.5` ML Champion in `BlendLogit`.
   - [DataAnalyzerService.cs](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Infrastructure/Services/DataAnalyzerService.cs#L1024-L1039) scores `ChallengerCalibratedProbability` as **unblended standalone LightGBM** instead of blending `challengerMl` through `BlendLogit` like the Champion — comparing raw ML solo against the full ensemble.
   - `MarketPredictionModelService.TryReadProbability` & `EnsembleWeightTuningService.ReadMarketProbability` still accept `0.0` uncomputed defaults, and `BuildLightGbmOptions()` uses unregularized defaults (`31` leaves, `0.1` LR, `0` L2) causing uniform `-0.005` to `-0.006` holdout overfitting across all 6 markets.
3. **`Over 0.5 HT` permanently starved of half-time scores (`HT cov 0%`):**
   - `MatchScores` (FlashScore — the only working score feed) has **no `HalfTimeScore` column**, and [AnalyzerService.Settlement.cs](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Application/Services/AnalyzerService.Settlement.cs#L499) hardcodes `null` for FlashScore HT score.
   - Both fallback sources (`SofaScoreMatchScores = 0 rows`, `AiScoreMatchScores = 0 rows in 7d / 0 HT scores ever`) are blocked by Cloudflare on Railway. Without FlashScore HT capture, `Over 0.5 HT` can never reach its `80%` HT coverage gate.
4. **Latent Beta-vs-Isotonic validation leakage:**
   - [CalibrationService.cs](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Infrastructure/Services/CalibrationService.cs#L351-L359) evaluates `betaProfile.Alpha/Beta/Gamma` (re-fit on **100%** of data at line 539) on the 30% validation split against Isotonic fit on only 70% — creating in-sample leakage whenever Beta becomes `IsRecommended = true`.
5. **Dead SofaScore browser scraping burning Railway Chrome cycles:**
   - Railway logs show SofaScore fails on 100% of runs (`SofaScore browser listing page was blocked by a challenge page ('Sofascore')`, `0` rows in Neon), yet retries headless Chrome every ~30 minutes without a cooldown/disable switch.

---

## 2. Architectural Design

```mermaid
flowchart TD
    subgraph T1["Track 1: ML Pipeline & Shadow Parity"]
        TR["BuildMarketTrainingRowsAsync<br/>Select PredictedOutcome;<br/>Invert Label on No BTTS;<br/>Reject <=0.0001 / >=0.9999 defaults"] --> LGB["Regularized LightGBM<br/>Leaves=15, MinLeaf=40, LR=0.03, L2=1.0"]
        LGB --> BLEND["DataAnalyzerService<br/>Blend Champion & Challenger<br/>via identical BlendLogit() path"]
        EWT["EnsembleWeightTuningService<br/>Reject 0/1 defaults;<br/>Re-tune stale pre-ML profiles;<br/>Apply ProductionDefault.Ml floor<br/>for newly promoted Champions"] --> BLEND
    end

    subgraph T2["Track 2: FlashScore Half-Time Capture"]
        FS1["Layer 1 (0 HTTP): FlashScore Listing<br/>Capture score when span.live == 'HT'"] --> DB[("MatchScores.HalfTimeScore<br/>(EF Migration — preserve non-null on upsert)")]
        FS2["Layer 2 (Targeted HTTP): flashscore.mobi/match/{id}/<br/>Only for finished unsettled Over0.5HT picks<br/>(max 60/run, concurrency 4, cached in DB)"] --> DB
        DB --> SET["AnalyzerService.Settlement<br/>Pass flashMatch.HalfTimeScore into ApplyFixtureSettlement"]
    end

    subgraph T3["Track 3: Calibration & Scraper Hygiene"]
        CAL["CalibrationService<br/>Compare Isotonic vs 70%-trained Beta<br/>(zero validation leakage)"]
        SOFA["WebScraperService<br/>Config toggle ScrapingValues:EnableSofaScoreFallback<br/>+ 6h challenge-block cooldown"]
    end
```

---

## 3. Success Criteria (Definition of Done)

- [x] `MarketPredictionModelService` correctly inverts `Label` on `"No BTTS"` training rows, rejects `<= 0.0001` / `>= 0.9999` sub-signal defaults, and trains regularized LightGBM models (`NumberOfLeaves = 15`, `MinimumExampleCountPerLeaf = 40`, `LearningRate = 0.03`, `L2Regularization = 1.0`).
- [x] `DataAnalyzerService` evaluates `ChallengerCalibratedProbability` through the same `BlendLogit` ensemble + calibration pipeline as the Champion (apples-to-apples `ModelShadowEvaluations`).
- [x] Promoted ML Champions are never silently zeroed out by stale pre-ML `EnsembleWeightProfiles` (`MlWeight = 0.0` from before ML existed); `EnsembleWeightTuningService` also sanitizes `0.0` defaults and refreshes stale profiles.
- [x] `MatchScores` stores `HalfTimeScore` via additive nullable EF Core migration; FlashScore listing captures live `"HT"` scores automatically and targeted detail fetch fills finished `Over 0.5 HT` matches without Cloudflare issues; `AnalyzerService.Settlement` passes `flashMatch.HalfTimeScore` into settlement.
- [x] `CalibrationService.BuildIsotonicProfile` evaluates against 70%-trained Beta parameters (never 100%-deployed parameters), eliminating in-sample leakage.
- [x] SofaScore fallback respects `ScrapingValues:EnableSofaScoreFallback` (default `false`) and applies a 6-hour cooldown after challenge-page blocks when enabled — eliminating wasted headless Chrome runs on Railway.
- [ ] All unit + targeted integration tests pass 100%, EF migration applies cleanly on Neon, Railway deployment reaches `SUCCESS`, and live production logs confirm clean execution.

---

## 4. Affected File Map

| Project | Files to Modify / Create |
| :--- | :--- |
| **Domain** | `Models/MatchScore.cs` (add `HalfTimeScore` + `[NotMapped] DetailPath`), `Interfaces/IWebScraperService.cs` (add `FetchFlashScoreHalfTimeScoreAsync` with default impl) |
| **Infrastructure** | `Services/MarketPredictionModelService.cs`, `Services/DataAnalyzerService.cs`, `Services/EnsembleWeightTuningService.cs`, `Services/CalibrationService.cs`, `WebScraperService.cs`, `Migrations/*_AddMatchScoreHalfTimeScore.cs` (NEW EF migration) |
| **Application** | `Services/AnalyzerService.Settlement.cs`, `Services/ManualScoreLinkService.cs` |
| **Web** | `appsettings.json` (`ScrapingValues:EnableSofaScoreFallback: false`) |
| **Tests** | **`MatchPredictor.Tests.Unit/MlCalibrationAndFlashScoreHtTests.cs` (NEW)**, update `MatchPredictor.Tests.Integration/MarketPredictionModelServiceIntegrationTests.cs`, `CalibrationServiceTests.cs`, `EnsembleWeightTuningServiceTests.cs`, `Over05HalfTimeIntegrationTests.cs` |

---

## 5. Phased Task Breakdown

### Phase 1 (P0): Fix ML Training Labels, Signal Sanitization & Regularization
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `testing-patterns`

- [ ] **1.1 Fix `BTTS` `"No BTTS"` Label Inversion in `MarketPredictionModelService.cs`**
  - **Files:** `MatchPredictor.Infrastructure/Services/MarketPredictionModelService.cs`
  - **INPUT:** `BuildMarketTrainingRowsAsync` omits `PredictedOutcome`, so `"No BTTS"` rows keep `OutcomeOccurred` un-inverted against BTTS-Yes input signals.
  - **OUTPUT:** Select `PredictedOutcome` in `BuildMarketTrainingRowsAsync`. In `BuildTrainingRow`, when `forecast.Market == PredictionMarket.BothTeamsScore && IsBttsNoOutcome(forecast.PredictedOutcome)`, set `label = !(forecast.OutcomeOccurred == true)` and invert `fallback` (`1.0 - forecast.RawProbability`) so every `BothTeamsScore` training/holdout row consistently represents `P(BTTS = Yes)`.
  - **VERIFY:** Unit test feeds `"BTTS"` (`OutcomeOccurred = true`) and `"No BTTS"` (`OutcomeOccurred = true`) rows and asserts `Label == true` for `"BTTS"` and `Label == false` for `"No BTTS"`, with `CalculatorProbability` / `BookmakerProbability` representing `P(BTTS = Yes)` in both cases.

- [ ] **1.2 Reject Uncomputed `0.0` / `1.0` Signal Defaults in `MarketPredictionModelService` & `EnsembleWeightTuningService`**
  - **Files:** `MatchPredictor.Infrastructure/Services/MarketPredictionModelService.cs`, `MatchPredictor.Infrastructure/Services/EnsembleWeightTuningService.cs`
  - **OUTPUT:** Require `!double.IsNaN(v) && !double.IsInfinity(v) && v > 0.0001 && v < 0.9999` inside `TryReadProbability` (ML service) and `ReadMarketProbability` (ensemble tuner) so uncomputed `0.0` defaults become `null` / `NaN` (`HasStatistical = 0f`) instead of corrupting splits or logit blends.
  - **VERIFY:** Unit test confirms `statisticalSignal: { over25: 0.0 }` maps to `HasStatistical = 0f` and `float.IsNaN(StatisticalProbability)`.

- [ ] **1.3 Regularize `BuildLightGbmOptions()`**
  - **Files:** `MatchPredictor.Infrastructure/Services/MarketPredictionModelService.cs`
  - **OUTPUT:** Tune `LightGbmBinaryTrainer.Options`:
    - `NumberOfThreads = 1` (preserve Railway CFS spinlock fix!)
    - `NumberOfLeaves = 15`, `MinimumExampleCountPerLeaf = 40`, `LearningRate = 0.03`, `NumberOfIterations = 120`
    - `Booster = new GradientBooster.Options { L2Regularization = 1.0, SubsampleFraction = 0.8, FeatureFraction = 0.8 }`
  - **VERIFY:** Unit test verifies `BuildLightGbmOptions()` enforces `NumberOfThreads == 1` and regularized tree parameters; integration test confirms LightGBM fits cleanly within `< 1s` on synthetic rows.

---

### Phase 2 (P0): Fix Apples-to-Oranges Shadow Evaluation & Stale `MlWeight = 0.0`
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `testing-patterns`  
> **Depends on:** Phase 1

- [ ] **2.1 Blend Shadow Challenger Through Identical `BlendLogit` Pipeline in `DataAnalyzerService.cs`**
  - **Files:** `MatchPredictor.Infrastructure/Services/DataAnalyzerService.cs`
  - **INPUT:** Lines 1024–1039 score `rawChallenger` standalone (unblended), while the Champion is blended via `BlendLogit(bookmaker, calculator, dixonColes, ml)`.
  - **OUTPUT:** Extract a shared helper `BlendMarketWithMl(PredictionMarket market, string? league, double? bookmakerValue, double calculatorValue, double? statisticalValue, double? mlValue)` used by both `BlendWithPerMarketWeights` (Champion) and challenger scoring (passing `challengerMl` with effective ML weight = `weights.Ml > 0 ? weights.Ml : EnsembleWeights.ProductionDefault.Ml`), then apply the same BTTS-No inversion, correction, and calibration.
  - **VERIFY:** Unit test confirms that when `challengerMl` equals Champion ML (or when Bookmaker dominates), `ChallengerCalibratedProbability` blends with Bookmaker/Dixon-Coles identically to Champion rather than collapsing to raw unblended ML.

- [ ] **2.2 Unblock Stale Pre-ML `EnsembleWeightProfiles` (`MlWeight = 0.0`)**
  - **Files:** `MatchPredictor.Infrastructure/Services/DataAnalyzerService.cs`, `MatchPredictor.Infrastructure/Services/EnsembleWeightTuningService.cs`
  - **INPUT:** July 2026 `EnsembleWeightProfiles` rows have `MlWeight = 0.0` from migration default and remain retained indefinitely, zeroing out promoted Champions like `Over 2.5`.
  - **OUTPUT:**
    - In `DataAnalyzerService.BlendMarketWithMl`: when a promoted ML Champion exists (`mlValue is not null`) and `weights.Ml <= 0` because the loaded `EnsembleWeightProfile` predates ML weight tuning (`profile.UpdatedAt < new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)` or `profile.SampleCount` had no ML — tracked cleanly via a `bool HasTunedMlWeight` check or expiring profiles older than 90 days in `EnsembleWeightTuningService`!), apply `EnsembleWeights.ProductionDefault.Ml` (`0.8`) so newly promoted Champions are actually blended and generate `mlSignal` observations for tuning.
    - In `EnsembleWeightTuningService.RebuildProfilesAsync`: do not retain `EnsembleWeightProfiles` older than `90` days when fresh samples exist (`staleProfileCutoff = DateTime.UtcNow.AddDays(-90)`), allowing stale July 2026 profiles to be cleanly replaced on the next tuning run.
  - **VERIFY:** Integration test seeds a stale `2026-07-17` `EnsembleWeightProfile` with `MlWeight = 0.0`, runs `EnsembleWeightTuningService.RebuildProfilesAsync`, and verifies it is refreshed rather than retained forever.

---

### Phase 3 (P0): Wire FlashScore `HalfTimeScore` Capture for `Over 0.5 HT` Settlement
> **Agents:** `backend-specialist` + `database-architect` | **Skills:** `database-design`, `clean-code`, `testing-patterns`

- [ ] **3.1 Add `HalfTimeScore` to `MatchScore` & Create EF Core Migration**
  - **Files:** `MatchPredictor.Domain/Models/MatchScore.cs`, `MatchPredictor.Infrastructure/Persistence/ApplicationDbContext.cs`, `MatchPredictor.Infrastructure/Migrations/*_AddMatchScoreHalfTimeScore.cs`
  - **OUTPUT:**
    - Add `public string? HalfTimeScore { get; set; }` (nullable `varchar(16)`) and `[NotMapped] public string? DetailPath { get; set; }` to `MatchScore`.
    - Generate idempotent EF Core migration (`AddMatchScoreHalfTimeScore`) adding nullable column `"HalfTimeScore"` to `"MatchScores"` (safe zero-downtime `ALTER TABLE "MatchScores" ADD COLUMN "HalfTimeScore" text NULL`).
  - **VERIFY:** Migration compiles cleanly and `ApplicationDbContextModelSnapshot` matches model with zero pending changes.

- [ ] **3.2 Capture FlashScore `HalfTimeScore` (Listing HT + Targeted Detail Fetch)**
  - **Files:** `MatchPredictor.Domain/Interfaces/IWebScraperService.cs`, `MatchPredictor.Infrastructure/WebScraperService.cs`
  - **OUTPUT:**
    - In `ParseScoreDataHtml`:
      - Extract `<a href="...">` relative path into `MatchScore.DetailPath`.
      - When `isLive` and `currentTime` is `"HT"` or `"Half Time"` (case-insensitive), set `HalfTimeScore = score` immediately (zero extra HTTP calls!).
    - Add `Task<string?> FetchFlashScoreHalfTimeScoreAsync(string detailPath, CancellationToken ct = default)` (default interface method returning `null`) using plain `HttpClient` against `flashscore.mobi{detailPath}` with a pure testable parser `internal static string? ParseFlashScoreDetailHalfTimeScore(string html)` matching `1st Half` / `(X-Y)` HT score formats on FlashScore mobile detail pages.
  - **VERIFY:** Unit tests verify `ParseScoreDataHtml` captures `HalfTimeScore` on `HT` spans + extracts `DetailPath`, and `ParseFlashScoreDetailHalfTimeScore` parses real `flashscore.mobi` detail HTML patterns accurately (including `0-0`, `2-1`, and missing/postponed cases).

- [ ] **3.3 Persist & Propagate FlashScore `HalfTimeScore` in Settlement**
  - **Files:** `MatchPredictor.Application/Services/AnalyzerService.Settlement.cs`, `MatchPredictor.Application/Services/ManualScoreLinkService.cs`
  - **OUTPUT:**
    - Preserve existing non-null `HalfTimeScore` when upserting `MatchScores` (so a `HT` score captured at minute 45 isn't overwritten by `null` when the match finishes at FT!).
    - Before finalizing FlashScore settlement, for finished FlashScore matches that lack `HalfTimeScore`, have a `DetailPath`, and correspond to an unsettled `Over05HalfTime` forecast/prediction: fetch `FetchFlashScoreHalfTimeScoreAsync` (concurrency `4`, per-run cap `60`, persist back to `MatchScores.HalfTimeScore` so each match is fetched at most once).
    - Pass `flashMatch.HalfTimeScore` (instead of `null`) into `ApplyFixtureSettlement(...)` at line 499, and pass `row.HalfTimeScore` in `ManualScoreLinkService.cs` line 556.
  - **VERIFY:** Integration test runs FlashScore settlement for an `Over05HalfTime` forecast with `MatchScore.HalfTimeScore = "1:0"` and proves `ForecastObservation.IsSettled == true`, `OutcomeOccurred == true`, and `HalfTimeScore == "1:0"`.

---

### Phase 4 (P1): Fix Latent Beta-vs-Isotonic Validation Leakage
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `testing-patterns`

- [ ] **4.1 Compare Isotonic Against 70%-Trained Beta Parameters**
  - **Files:** `MatchPredictor.Infrastructure/Services/CalibrationService.cs`
  - **INPUT:** `BuildIsotonicProfile` evaluates `betaProfile.Alpha/Beta/Gamma` (re-fit on 100% of data) on the 30% validation set.
  - **OUTPUT:** Inside `BuildIsotonicProfile`, when `betaProfile is { IsRecommended: true }`, fit validation-baseline Beta parameters strictly on `training` (`FitBetaCalibration(training)`) — matching the exact 70% training split used to fit `trainingKnots` and `trainingBucketProfiles`.
  - **VERIFY:** Unit/integration test confirms Isotonic and Beta are evaluated on identical strictly out-of-sample 70/30 splits with zero validation leakage.

---

### Phase 5 (P1): Gate Dead SofaScore Browser Retries
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `server-management`

- [ ] **5.1 Add `ScrapingValues:EnableSofaScoreFallback` Toggle + Challenge Cooldown**
  - **Files:** `MatchPredictor.Web/appsettings.json`, `MatchPredictor.Application/Services/AnalyzerService.Settlement.cs`, `MatchPredictor.Infrastructure/WebScraperService.cs`
  - **OUTPUT:**
    - Read `ScrapingValues:EnableSofaScoreFallback` (default `false` in `appsettings.json`, overridable via env var `ScrapingValues__EnableSofaScoreFallback=true` if ever re-enabled).
    - When disabled, skip `ScrapeSofaScoreMatchScoresAsync` cleanly without launching Chrome or logging noisy `Empty` cycles every 30 min.
    - When enabled, add a 6-hour in-memory cooldown in `WebScraperService` after consecutive Cloudflare challenge-page blocks so it doesn't hammer Chrome every 30 minutes.
  - **VERIFY:** Unit/integration test verifies SofaScore scraper is skipped when `EnableSofaScoreFallback=false`.

---

## 6. Pitfalls & Concrete Resolutions Register

| # | Pitfall | Why It Happens | Concrete Resolution Built Into Plan |
| --- | --- | --- | --- |
| **1** | **Overwriting live `HT` score with `null` at full-time** | When FlashScore transitions a match from `<span class="live">HT</span>` to `<span>15:00</span> <a class="fin">2-1</a>`, the listing row no longer has `HT`. | **Phase 3.3** preserves existing non-null `MatchScore.HalfTimeScore` during DB upsert (`existing.HalfTimeScore ??= incoming.HalfTimeScore`). |
| **2** | **FlashScore detail fetch slows down score-update job** | Fetching detail pages for 500 finished matches synchronously would bloat job runtime. | **Phase 3.2/3.3** only fetches detail pages for finished fixtures that **both** lack `HalfTimeScore` **and** have an unsettled `Over05HalfTime` forecast/prediction, capped at `60` per run with `SemaphoreSlim(4)` and cached permanently into `MatchScores.HalfTimeScore`. |
| **3** | **Resetting `Over 2.5` shadow/champion state unexpectedly** | Changing `BuildLightGbmOptions` doesn't change `FeatureSchemaJson`, so existing `Over 2.5` Champion stays intact until replaced by a better regularized challenger. | **Phase 1 & 2** preserve `FeatureSchemaJson` compatibility while letting the nightly `challenger-training-job` train improved regularized challengers under apples-to-apples shadow evaluation. |
| **4** | **Breaking existing `CalibrationServiceTests` or `EnsembleWeightTuningServiceTests`** | Existing tests may construct `EnsembleWeightProfile` without setting `UpdatedAt` (default `DateTime.MinValue`). | **Phase 2.2** only expires persisted profiles with `UpdatedAt != default && UpdatedAt < staleCutoff` (or sets `UpdatedAt = DateTime.UtcNow` in existing test fixtures if needed) and validates every existing test passes. |
| **5** | **EF migration failure on Neon production** | Non-nullable column additions fail on populated tables (`MatchScores` has 120k+ rows). | **Phase 3.1** adds `HalfTimeScore` strictly as nullable `text NULL` (instant PostgreSQL metadata-only `ALTER TABLE`, zero table rewrite, zero lock). |

---

## 7. Phase X: Verification Checklist (Mandatory Before Sign-Off)

- [x] **Build:** `MatchPredictor.Web`, `MatchPredictor.Tests.Unit`, and `MatchPredictor.Tests.Integration` build with 0 errors.
- [x] **New & Updated Tests:**
  - `MlCalibrationAndFlashScoreHtTests.cs`: BTTS-No label inversion, `0.0` signal rejection, regularized LightGBM options, FlashScore `HT` listing + detail HTML parser, SofaScore toggle.
  - Full `MatchPredictor.Tests.Unit` (536/536 pass).
  - Targeted `MatchPredictor.Tests.Integration` (`MarketPredictionModel`, `Calibration`, `EnsembleWeight`, `Over05HalfTime`, `ErrorAttribution`, `DataAnalyzer`, `WebScraper`, `ScoreUpdater`, `Analytics`, `Hangfire`) — 94/94 pass.
- [x] **Security Scan:** `security_scan.py` reports zero new findings.
- [x] **Live Production Verification (`https://matchpredictor.dev` + Railway + Neon):**
  - Committed `782ded7` and pushed to `origin/ai-plan`; Railway deployment `9b470286-b610-41c9-8845-37736b3fd2aa` reached `SUCCESS` with `22` Hangfire jobs registered and zero runtime errors.
  - Verified EF migration `20261206105711_AddMatchScoreHalfTimeScore` applied cleanly on Neon (`MatchScores.HalfTimeScore varchar(16) NULL`).
  - Verified live `https://matchpredictor.dev/`, `https://matchpredictor.dev/predictions/over05ht`, and `https://matchpredictor.dev/AiChat` return HTTP `200` with `0` failed requests and `0` console/page errors.
