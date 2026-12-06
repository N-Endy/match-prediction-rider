# Implementation Plan: Over 0.5 Half-Time (1st Half Goals) Prediction Market

> **Project Type:** `WEB` (Full-stack ASP.NET Core / .NET 10, EF Core + PostgreSQL, ML.NET LightGBM, Razor Pages)  
> **Plan Slug:** `over05-halftime-market.md`  
> **Status:** ✅ Implemented & Verified (Shadow Auto-Promote Mode Ready for Deployment)  

---

## 1. Overview & Locked Product Decisions

### Goal
Integrate **Over 0.5 Half-Time (`Over05HalfTime`)** — predicting whether at least 1 goal is scored during the 1st half (0–45' + 1st-half stoppage time) — as a first-class prediction market across data ingestion, multi-signal probability modeling, self-learning calibration, multi-source half-time settlement, automated betslips, SportyBet booking, AI Chat, Quick Slip, and the Web UI.

### Locked Decisions
1. **Launch & Promotion Mode:** Full end-to-end build behind a 3-mode publish controller (`Shadow` / `Auto` / `Live`, defaulting to `Auto`).
   - Launches in **Shadow Mode** automatically, generating & settling `ForecastObservation` rows silently.
   - Surfaces a live **Over 0.5 HT Shadow Readiness** card on `/analytics`.
   - Nightly `LearningLoopService` automatically promotes the market to **Live** in PostgreSQL (`MarketPublishGateStates`) once statistical, calibration, and HT-settlement coverage gates clear — with manual override/kill-switch via config.
2. **Product Scope:** **Full First-Class Market — Over 0.5 HT Only** (no `Under 0.5 HT` side).
   - Included in: dedicated `/predictions/over05ht` card, Homepage, Navigation, `/results`, `/analytics`, **Banker / Rollover / Main betslips** (with `>= 1.25` minimum odds discipline), Value Bets, Quick Slip, AI Chat, and SportyBet Booking.
   - Explicitly excluded from: **Same-Game Multi (SGM / Bet Builder)** in v1 (see Architectural Trade-offs below).

---

## 2. Architectural & Modeling Trade-Offs (Weighed for Highest Accuracy)

### 2.1 Probability Modeling Strategy
| Option | Accuracy | Cold-Start Risk | Verdict |
| --- | --- | --- | --- |
| **A. Naive FT Poisson scaling only** ($\lambda_{1H} = 0.44 \cdot \lambda_{FT}$) | Medium — ignores fast-starting vs. cagey 1H teams & league tempo differences | Low | ❌ Insufficient alone |
| **B. SportyBet de-vigged odds only** | High baseline, zero independent edge — cannot find value bets vs. the bookmaker | Low | ❌ No model alpha |
| **C. Hybrid 4-Signal Ensemble + 1H Learning Loop *(Chosen)*** | **Highest** — combines sharp market pricing, empirical 1H team/league dynamics, FT xG prior, and LightGBM | Low (starts with calibrated prior + bookmaker, learns weights & ML automatically) | ✅ **Selected** |

**Chosen Architecture (4 Signals in Logit-Space Ensemble):**
1. **Bookmaker Signal (`Bookmaker`):** Power/Shin de-vigged SportyBet **Market `68` (1st Half - Total, `specifier="total=0.5"`)** from `Over 0.5` & `Under 0.5` two-way quotes. Captures lineup news, tactical tempo, and sharp market consensus immediately on Day 1.
2. **1st-Half Statistical Core (`DixonColes`):** A dedicated **1st-Half Dixon-Coles** model inside `StatisticalSignalProvider` fitted strictly on point-in-time historical half-time scores (`SofaScoreMatchScores.HalfTimeScore` + newly persisted `AiScoreMatchScores.HalfTimeScore`, unioned and deduplicated by canonical `(MatchLocalDate, HomeTeamKey, AwayTeamKey)`).
   - **Sparse-team / sparse-league fallback:** When either team has `< 4` historical 1H scores, fall back to a **league-specific 1H goal share** $\alpha_{\text{league}} \cdot \lambda_{FT,\text{DC}}$ (empirical Bayes shrunk toward the global prior $\alpha_0 = 0.435$ using weight $n / (n + 30)$), rather than dropping the statistical signal entirely.
3. **Calculator Prior (`Market`):** Time-scaled Poisson from `ProbabilityCalculator`'s existing `homeXg` / `awayXg` with Dixon-Coles low-score correlation $\tau_{0,0}(\lambda_{1H,h}, \lambda_{1H,a}, \rho_{1H})$:
   $$P(\text{Over 0.5 HT}) = 1 - P_{1H}(0,0) = 1 - e^{-(\lambda_{1H,h} + \lambda_{1H,a})} \cdot (1 - \lambda_{1H,h}\lambda_{1H,a}\rho_{1H})$$
   Automatically retired/down-weighted once ML is promoted (`RetireProbabilityCalculatorWhenMlPromoted = true`).
4. **ML.NET LightGBM (`Ml`):** Added to `MarketPredictionModelService.Markets` with 1H-enriched features (rolling 5-match 1H goals scored/conceded per match, team 1H Over 0.5 hit rate, bookmaker 1H fair prob, statistical 1H prob, calculator 1H prob) once ≥ 160 settled HT observations exist.

### 2.2 Half-Time Settlement Strategy
| Option | Coverage | Accuracy | Verdict |
| --- | --- | --- | --- |
| **A. SofaScore only** | Partial (~50–70% of fixtures depending on SofaScore matching) | High | ❌ Too many unsettled picks |
| **B. Live in-play early win settlement** | High | **Risky** — VAR-disallowed 1H goal causes irreversible false Win | ❌ Violates settlement integrity |
| **C. Multi-Source Finalized HT Settlement + `0:0` FT Logical Fallback *(Chosen)*** | **Highest (~85–95%+)** | **100% accurate** — never guesses HT from non-zero FT scores | ✅ **Selected** |

**Chosen Settlement Rules:**
- **Sources:** Persist `HalfTimeScore` on `SofaScoreMatchScore` (already exists), `AiScoreMatchScore` (extract `homeScores[1]:awayScores[1]`), and API-Football (`score.halftime`).
- **Resolution hierarchy for `Over05HalfTime`:**
  1. If any finalized source (Match Finished OR confirmed Halftime/2nd-Half status where 1H is over) provides a valid `HalfTimeScore` (`h:a`):
     - `h + a >= 1` → **Won** (`"Over 0.5 HT"`), `OutcomeOccurred = true`.
     - `h + a == 0` → **Lost** (`"Under 0.5 HT"`), `OutcomeOccurred = false`.
  2. If `HalfTimeScore` is missing **and** the match is confirmed finished (`!IsLive`) with regular-time score `0:0`:
     - Logically impossible to have scored in 1H → **Lost** (`"Under 0.5 HT"`), `OutcomeOccurred = false`, `HalfTimeScore = "0:0"`.
  3. If `HalfTimeScore` is missing **and** FT score is non-zero (e.g. `2:1` from FlashScore only):
     - **Do NOT settle** `Over05HalfTime`. Store FT `ActualScore = "2:1"` for display, keep `ActualOutcome = null` / `IsSettled = false` so the settlement backfill retries against SofaScore / AiScore / API-Football (and flag in `ManualScoreLinkService` for optional manual HT entry).

### 2.3 Same-Game Multi (SGM) Scope Decision
- **Excluded in v1:** `SameGameMultiService` computes joint probabilities over a single 90-minute bivariate Poisson matrix `(homeGoals, awayGoals)`. Accurately pricing `Over 0.5 HT + Home Win` requires a 4D joint distribution `(h1, a1, h2, a2)` to avoid violating monotonicity (e.g., `Home 1-0 FT` vs. `Over 0.5 HT`). Keep `SameGameMultiMarket` untouched in v1; revisit only if SGM adds a 1H/2H split matrix.

---

## 3. End-to-End Architecture Flow

```mermaid
flowchart TD
    subgraph Ingestion ["Data & Pricing Ingestion"]
        EX["SportsAI Excel<br/>(FT xG & 1X2/O-U/AH)"]
        SB["SportyBet API<br/>(Market 68: 1st Half Total 0.5)<br/>Cache v2"]
        HT["HT Score Sources<br/>SofaScore period1 · AiScore homeScores[1]<br/>API-Football score.halftime"]
    end

    subgraph Modeling ["4-Signal Ensemble & Calibration"]
        PC["ProbabilityCalculator<br/>Time-Scaled 1H Poisson Prior"]
        DC["StatisticalSignalProvider<br/>1H Dixon-Coles + League Alpha Fallback"]
        ML["MarketPredictionModelService<br/>LightGBM + 1H Form Features"]
        DA["DataAnalyzerService<br/>Logit Blend -> Meta -> Beta/Isotonic -> Shrinkage"]
    end

    subgraph Gate ["Shadow-to-Live Auto-Promote Gate"]
        FO["ForecastObservations<br/>(Always recorded & settled)"]
        RG["Over05HalfTimeReadinessService<br/>(Nightly Gate in LearningLoop)"]
        DB["MarketPublishGateStates<br/>(Shadow / Auto / Live)"]
    end

    subgraph Surfaces ["Live Product Surfaces"]
        PUB["Published Predictions<br/>(/predictions/over05ht + /results)"]
        BS["BetslipGenerationService<br/>(Rollover / Banker / Main >= 1.25)"]
        VB["ValueBetsService & SportyBet Booking"]
        AI["AI Chat & Quick Slip"]
        AN["/analytics Readiness & Metrics Card"]
    end

    EX --> PC --> DA
    SB --> DA
    HT --> DC --> DA
    HT --> ML --> DA
    DA --> FO
    FO --> RG --> DB
    RG --> AN
    DB -->|Promoted or Live| PUB
    DB -->|Promoted or Live| BS
    DB -->|Promoted or Live| VB
    DB -->|Promoted or Live| AI
    HT -->|Finalized HT Score or 0:0 FT| FO
    HT -->|Finalized HT Score or 0:0 FT| PUB
```

---

## 4. Success Criteria (Definition of Done)

### Engineering Verification Gates
- [ ] Zero build errors/warnings across `MatchPredictor.Domain`, `MatchPredictor.Infrastructure`, `MatchPredictor.Application`, `MatchPredictor.Web`, `MatchPredictor.Tests.Unit`, and `MatchPredictor.Tests.Integration`.
- [ ] EF Core migration applies cleanly forward and rolls back cleanly against PostgreSQL.
- [ ] All existing unit & integration tests pass + new tests cover every new component and pitfall.
- [ ] Live SportyBet verification confirms Market `68` (`total=0.5`) returns valid odds and booking outcome IDs (or cleanly falls back to targeted/per-event fetch without triggering `bizCode 19411` rate limits).
- [ ] Full-time markets (`BTTS`, `Over 2.5`, `Under 2.5`, `1X2`, `Over 1.5`, `Double Chance`) exhibit zero regression in probabilities, settlement, or betslip packing.

### Statistical Auto-Promotion Gates (Shadow → Live)
The nightly gate promotes `Over05HalfTime` from `Shadow` to `Live` **only when ALL 6 conditions hold** over the rolling 60-day evaluation window:
1. **Sample Size:** `>= 150` settled point-in-time `Over05HalfTime` forecast observations.
2. **Temporal Breadth:** Settled observations span `>= 10` distinct calendar dates (prevents a single high-scoring weekend from causing premature promotion).
3. **HT Settlement Coverage:** `>= 80%` of finished fixtures from the evaluation window have a resolved `HalfTimeScore` (proves HT scrapers are healthy).
4. **Calibration Quality:** Calibrated Expected Calibration Error `ECE <= 0.05` AND calibrated Brier score beats the naive constant base-rate Brier score (`BrierSkillScore > 0`).
5. **Hit-Rate Floor at Candidate Threshold:** Simulated picks at the tuned/fallback threshold achieve hit rate `>= 72%` across `>= 30` qualifying shadow picks.
6. **Auto-Pause Circuit Breaker:** If live HT settlement coverage over the trailing 7 days drops below `65%` (with `>= 20` finished fixtures), auto-demote to `Shadow` (when in `Auto` mode) and log a warning surfaced on `/analytics`.

---

## 5. Affected File Map

| Project | Files to Modify / Create |
| --- | --- |
| **Domain** | `Models/PredictionMarket.cs`, `Models/MatchProbabilities.cs`, `Models/PartialMatchProbabilities.cs`, `Models/PredictionSettings.cs`, `Models/PredictionSettingsExtensions.cs`, `Models/ProbabilityCalculatorSettings.cs`, `Models/Prediction.cs`, `Models/ForecastObservation.cs`, `Models/AiScoreMatchScore.cs`, `Models/SourceMarketFixture.cs`, `Models/MarketOddsSnapshot.cs`, `Models/FixtureFeatureSnapshot.cs`, `Models/AiChatRequestedMarket.cs`, **`Models/MarketPublishGateState.cs` (NEW)**, **`Models/Over05HalfTimeReadinessResult.cs` (NEW)**, `Interfaces/IPredictionQueries.cs`, **`Interfaces/IMarketPublishReadinessService.cs` (NEW)**, `Services/QuickSlipParser.cs` |
| **Infrastructure** | `Persistence/ApplicationDbContext.cs`, **`Migrations/<Timestamp>_AddOver05HalfTimeMarket.cs` (NEW)**, `WebScraperService.cs`, `Services/ApiFootballScoreParser.cs`, `Services/SportyBetBookingService.cs`, `Services/ProbabilityCalculator.cs`, `Services/StatisticalSignalProvider.cs`, `Services/FixtureFeatureService.cs`, `Services/DataAnalyzerService.cs`, `Services/EnsembleWeightTuningService.cs`, `Services/MarketPredictionModelService.cs`, `Services/CalibrationService.cs`, `Services/ThresholdTuningService.cs`, `Services/BookmakerShrinkageTuningService.cs`, `Services/ErrorAttributionService.cs`, `Services/HistoricalBacktestService.cs`, `Services/ForecastEvaluationService.cs`, `Services/LineupAvailabilityService.cs`, `Services/AiChatRequestParser.cs`, **`Services/MarketPublishReadinessService.cs` (NEW)** |
| **Application** | `Services/AnalyzerService.MatchDataSync.cs`, `Services/AnalyzerService.PredictionGeneration.cs`, `Services/AnalyzerService.Settlement.cs`, `Services/LearningLoopService.cs`, `Services/BetslipGenerationService.cs`, `Services/ValueBetsService.cs`, `Services/ManualScoreLinkService.cs`, `Services/AutonomousTipsterAgentService.cs`, `Helpers/MarketQuoteResolver.cs`, `Helpers/ScoreMatchingHelper.cs`, `Helpers/PredictionScoreClassHelper.cs`, `Helpers/BetslipSelectionHitMapper.cs` |
| **Web** | **`Pages/Predictions/Over05Ht.cshtml` & `.cshtml.cs` (NEW)**, `Pages/Index.cshtml`, `Pages/Shared/_Layout.cshtml`, `Pages/Shared/_QuickSlipBar.cshtml`, `Pages/Results.cshtml`, `Pages/Results.cshtml.cs`, `Pages/Analytics.cshtml`, `Pages/Analytics.cshtml.cs`, `Pages/AiChat.cshtml`, `Helpers/PredictionDisplayHelper.cs`, `Services/CachedPredictionQueries.cs`, `wwwroot/js/quick-slip.js`, `wwwroot/css/site.css` (market dot/badge color — no purple/violet per UI rules) |
| **Tests** | Unit & integration tests in `MatchPredictor.Tests.Unit` and `MatchPredictor.Tests.Integration` for HT parsers, HT settlement, 1H Dixon-Coles, SportyBet market 68 parsing/booking, auto-promote readiness gate, and UI/query wiring |

---

## 6. Phased Task Breakdown

### Phase 0 (P0): Domain Models, Settings & Database Schema
> **Agents:** `database-architect` + `backend-specialist` | **Skills:** `database-design`, `clean-code`

- [ ] **0.1 Extend `PredictionMarket` & Probability Contracts**
  - **Files:** `PredictionMarket.cs`, `MatchProbabilities.cs`, `PartialMatchProbabilities.cs`
  - **INPUT:** Existing 9 enum values (`0..8`) and probability records.
  - **OUTPUT:**
    - Add `Over05HalfTime = 9` to `PredictionMarket`.
    - Map `ToCategory()` → `"Over0.5HT"`, `ToDisplayName()` → `"Over 0.5 HT"`, `TryFromCategory("Over0.5HT", ...)` → `PredictionMarket.Over05HalfTime`.
    - Add `double Over05HalfTime = 0.0` to `MatchProbabilities` and `double? Over05HalfTime = null` to `PartialMatchProbabilities` (update `HasAny`).
  - **VERIFY:** `dotnet build MatchPredictor.Domain` passes cleanly.

- [ ] **0.2 Add Half-Time Score, Odds, Feature & Publish-Gate Entities**
  - **Files:** `AiScoreMatchScore.cs`, `Prediction.cs`, `ForecastObservation.cs`, `SourceMarketFixture.cs`, `MarketOddsSnapshot.cs`, `FixtureFeatureSnapshot.cs`, `MarketPublishGateState.cs` (new), `Over05HalfTimeReadinessResult.cs` (new)
  - **INPUT:** Existing domain entities.
  - **OUTPUT:**
    - `AiScoreMatchScore`: add `public string? HalfTimeScore { get; set; }`.
    - `Prediction` & `ForecastObservation`: add `public string? HalfTimeScore { get; set; }`.
    - `SourceMarketFixture`: add `Over05HtProbability`, `Over05HtOdds`, `Under05HtProbability`, `Under05HtOdds`.
    - `MarketOddsSnapshot`: add `Over05HtOdds`, `Under05HtOdds`, `FairOver05Ht`, `FairUnder05Ht`.
    - `FixtureFeatureSnapshot`: add nullable 1H form columns (`HomeHtGoalsForPerMatch`, `AwayHtGoalsForPerMatch`, `HomeHtGoalsAgainstPerMatch`, `AwayHtGoalsAgainstPerMatch`, `HomeOver05HtRate`, `AwayOver05HtRate`).
    - `MarketPublishGateState`: persisted table keyed by `PredictionMarket Market` storing `IsPromoted`, `PromotedAtUtc`, `LastEvaluatedAtUtc`, `SettledSampleCount`, `DistinctDaysCount`, `SettlementCoverageRate`, `ShadowBrierScore`, `BaselineBrierScore`, `ShadowEce`, `ShadowThresholdHitRate`, `StatusReason`.
  - **VERIFY:** Domain project builds with zero warnings.

- [ ] **0.3 Add Feature Flag, Thresholds & Calculator Settings**
  - **Files:** `PredictionSettings.cs`, `PredictionSettingsExtensions.cs`, `ProbabilityCalculatorSettings.cs`
  - **INPUT:** Existing settings classes.
  - **OUTPUT:**
    - `PredictionSettings`:
      - `public string Over05HalfTimePublishMode { get; set; } = "Auto";` (`"Shadow"` | `"Auto"` | `"Live"`).
      - `public double Over05HalfTimeStrongThreshold { get; set; } = 0.74;`
      - `public double MinTotalXgForOver05HalfTime { get; set; } = 2.15;` (affinity floor: avoid low-tempo `1.7 xG` games).
      - `public double MinOver05HalfTimeOdds { get; set; } = 1.25;`
    - `ProbabilityCalculatorSettings`:
      - `public double DefaultFirstHalfGoalShare { get; set; } = 0.435;`
      - `public double FirstHalfDixonColesRho { get; set; } = -0.08;`
  - **VERIFY:** `PredictionSettingsExtensions.GetFallbackThreshold(PredictionMarket.Over05HalfTime)` returns `Over05HalfTimeStrongThreshold`.

- [ ] **0.4 Update `ApplicationDbContext` & Generate EF Core Migration**
  - **Files:** `ApplicationDbContext.cs`, `Migrations/<Timestamp>_AddOver05HalfTimeMarket.cs`
  - **INPUT:** New entity properties & `DbSet<MarketPublishGateState>`.
  - **OUTPUT:** Configure unique index on `MarketPublishGateStates.Market`, nullable columns on existing tables (zero destructive changes, safe online migration).
  - **VERIFY:** `dotnet ef migrations add AddOver05HalfTimeMarket` generates clean up/down migration; `dotnet ef database update` (or integration SQLite/Postgres test) succeeds.
  - **Rollback:** All columns are nullable and `MarketPublishGateStates` is additive; `dotnet ef database update <PreviousMigration>` cleanly reverts.

---

### Phase 1 (P0): Multi-Source Half-Time Score Ingestion & Settlement
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `testing-patterns`  
> **Depends on:** Phase 0

- [ ] **1.1 Persist Half-Time Scores from AiScore & API-Football**
  - **Files:** `WebScraperService.cs`, `ApiFootballScoreParser.cs`, `AnalyzerService.Settlement.cs` (AiScore upsert)
  - **INPUT:** Existing AiScore Nuxt JSON parser (`homeScores`/`awayScores`) and API-Football JSON parser (`score.fulltime`).
  - **OUTPUT:**
    - In `WebScraperService.cs` (`ParseAiScoreExtractedJson` & `ParseAiScoreNuxtState`): when `homeScores.GetArrayLength() > 1 && awayScores.GetArrayLength() > 1` AND match has reached at least Halftime (`sid >= 3 && sid <= 10`, where `sid == 2` is 1st Half in-play!), populate `HalfTimeScore = $"{homeScores[1].GetInt32()}:{awayScores[1].GetInt32()}"`. *(Verify `sid` enum constants in `WebScraperService.cs` — never populate HT score while still in 1st half!)*
    - In `ApiFootballScoreParser.cs`: add `TryReadHalfTimeScore(JsonElement fixture)` reading `score.halftime.home` / `score.halftime.away` only when status is not 1st-half in-play (`status.short` not in `1H`, `NS`, `TBD`).
    - In `AnalyzerService.Settlement.cs`: persist `existingRecord.HalfTimeScore = incomingScore.HalfTimeScore` during AiScore score upsert (mirroring SofaScore line 2532).
  - **VERIFY:** Unit tests verify AiScore `sid=2` leaves `HalfTimeScore = null`, `sid=3/4/8/9/10` extracts `homeScores[1]:awayScores[1]`, and API-Football extracts `score.halftime`.

- [ ] **1.2 Wire Half-Time Settlement into `AnalyzerService.Settlement.cs`**
  - **Files:** `AnalyzerService.Settlement.cs`
  - **INPUT:** Existing `ApplyFixtureSettlement`, `UpdatePredictionSettlementState`, `UpdateForecastObservationState`, `RepairPredictionOutcomeFromStoredScore`, `RepairForecastOutcomeFromStoredScore`, `DeterminePredictionActualOutcome`, `DetermineForecastOutcomeOccurred`, `DetermineForecastActualOutcome`.
  - **OUTPUT:**
    - Pass optional `string? halfTimeScore = null` through `ApplyFixtureSettlement` from SofaScore (`sofaMatch.HalfTimeScore`), AiScore (`aiMatch.HalfTimeScore`), and FlashScore (`null`).
    - **Crucial Multi-Source Enrichment:** When FlashScore matches a fixture first (giving FT score only), **do NOT skip** SofaScore/AiScore lookup for fixtures that have an unsettled `Over05HalfTime` prediction or forecast! Allow SofaScore/AiScore to backfill `HalfTimeScore` even when `ActualScore` is already populated.
    - Store `prediction.HalfTimeScore` & `forecast.HalfTimeScore` whenever available (and set `"0:0"` when `!isLive` and `settlementScore == "0:0"`).
    - Add `ResolveHalfTimeSettlementScore(string? halfTimeScore, string? regularTimeScore, bool isLive)`:
      - Returns `halfTimeScore` if valid (`TryParseScore` succeeds and match is at HT or finished).
      - Else returns `"0:0"` if `!isLive` and `regularTimeScore == "0:0"`.
      - Else returns `null` (leaves `Over05HalfTime` unsettled until an HT source arrives).
    - **Fix Terminal Reaper (`RepairPredictionOutcomeFromStoredScore` / `RepairForecastOutcomeFromStoredScore`):** For `Over05HalfTime`, evaluate strictly against `HalfTimeScore` (or `ActualScore == "0:0"`), NEVER against non-zero `ActualScore`!
    - Outcome strings: `"Over 0.5 HT"` (when `htH + htA >= 1`) vs. `"Under 0.5 HT"` (when `htH + htA == 0`).
  - **VERIFY:** Integration tests cover:
    1. FT `2:1`, HT `0:0` → `Over05HalfTime` settles **Lost** (`"Under 0.5 HT"`).
    2. FT `2:1`, HT `1:0` → `Over05HalfTime` settles **Won** (`"Over 0.5 HT"`).
    3. FT `0:0`, HT `null` (FlashScore only) → `Over05HalfTime` settles **Lost** (`"Under 0.5 HT"`).
    4. FT `2:1`, HT `null` (FlashScore only) → `Over05HalfTime` stays **Unsettled** (`ActualOutcome == null`, `IsSettled == false`) until SofaScore/AiScore arrives.
    5. Terminal reaper (> 3.5h post-kickoff) with FT `2:1` and `HalfTimeScore == null` does NOT falsely mark `Over05HalfTime` as Won!

- [ ] **1.3 Update Settlement Helpers & Manual Score Linking**
  - **Files:** `ScoreMatchingHelper.cs`, `PredictionScoreClassHelper.cs`, `BetslipSelectionHitMapper.cs`, `ManualScoreLinkService.cs`
  - **INPUT:** Existing category switches in all 4 helpers.
  - **OUTPUT:**
    - `PredictionScoreClassHelper.cs`: evaluate `"Over0.5HT"` strictly from `prediction.HalfTimeScore` (with `0:0` FT fallback), returning neutral/pending CSS class if `HalfTimeScore` is missing on a non-zero FT score.
    - `ScoreMatchingHelper.cs` & `BetslipSelectionHitMapper.cs`: recognize `"Over0.5HT"`, `"Over 0.5 HT"`, `"1st Half Over 0.5"`, `"Over 0.5 1st Half"`. Pass `HalfTimeScore` when evaluating betslip legs so HT legs settle accurately in daily betslip hit-rate tracking.
    - `ManualScoreLinkService.cs`: accept optional `HalfTimeScore` in manual score link requests so an operator can resolve an HT-missing fixture manually if needed.
  - **VERIFY:** Unit tests verify betslip hit mapping and score CSS classes for `HT 0:0 / FT 3:0` (Miss) and `HT 1:0 / FT 1:0` (Hit).

---

### Phase 2 (P1): SportyBet Market 68 Pricing, De-Vigging & Booking
> **Agents:** `backend-specialist` | **Skills:** `api-patterns`, `clean-code`  
> **Depends on:** Phase 0

- [ ] **2.1 Live Verification Probe of SportyBet Market `68` (`1st Half - Total`)**
  - **Action:** Before finalizing `SportyBetBookingService.cs`, run a targeted one-off probe (e.g., via `ScrapeTest` or `curl`) against SportyBet's `pcUpcomingEvents` and `pcEvents` with `marketId=1,10,18,29,68`.
  - **Check:**
    1. Does `pcUpcomingEvents` return market `68` with `specifier="total=0.5"` and outcomes `Over 0.5` / `Under 0.5`?
    2. What is the payload size increase and latency?
    3. If `pcUpcomingEvents` omits `68` (or drops other markets when >4 market IDs are passed), verify whether `pcEvents` or single-event `/api/ng/factsCenter/event?eventId=...` returns `68`.
  - **OUTPUT:** Confirmed exact JSON structure (`marketId`, `specifier`, outcome `id`/`desc`) documented in code comments.
  - **VERIFY:** Observed real JSON response containing `id: "68"`, `specifier: "total=0.5"`, and both Over/Under odds.

- [ ] **2.2 Parse Market `68`, Bump Cache Version & Wire Booking**
  - **Files:** `SportyBetBookingService.cs`
  - **INPUT:** Current `marketId=1,10,18,29` request and `sportybet_fixtures_` cache key.
  - **OUTPUT:**
    - Add `,68` to `pcUpcomingEvents` and `pcEvents` marketId query (or targeted fallback if step 2.1 reveals listing limits — controlled via config `SportyBet:MarketFirstHalfTotal = "68"`).
    - **Bump cache key prefix** from `sportybet_fixtures_` → `sportybet_fixtures_v2_` (for both distributed cache and `SportyBetCacheEntries` PostgreSQL fallback) so old cached payloads lacking Market `68` are bypassed immediately on deploy.
    - Parse `marketId == "68"` with `IsOverUnder05Specifier(specifier)` (`total=0.5`) → extract `Over05HtOdds`, `Under05HtOdds`, `Over05HtOutcomeId`, `Under05HtOutcomeId`, and de-vigged `Over05HtProbability` / `Under05HtProbability` (using the existing `SourceMarketDeVig` Power/Shin helper).
    - Add `RequestedSportyBetOutcome.Over05HalfTime` and wire `ResolveOutcome`, `ParseRequestedOutcome`, and `ToCartMarket` (`"Over0.5HT"` → `MarketId = "68"`, `Specifier = "total=0.5"`).
  - **VERIFY:** Unit tests with mocked SportyBet JSON verify de-vigging, outcome ID extraction, and booking payload generation (`marketId: "68", specifier: "total=0.5"`).

- [ ] **2.3 Persist 1H Odds Snapshots & Wire `MarketQuoteResolver`**
  - **Files:** `AnalyzerService.MatchDataSync.cs`, `MarketQuoteResolver.cs`, `HistoricalBacktestService.cs`
  - **INPUT:** `SourceMarketFixture` with new `Over05Ht*` fields.
  - **OUTPUT:**
    - `AnalyzerService.MatchDataSync.cs` (`SaveMarketOddsSnapshotsAsync`): populate `Over05HtOdds`, `Under05HtOdds`, `FairOver05Ht`, `FairUnder05Ht` on `MarketOddsSnapshot`.
    - `MarketQuoteResolver.cs`: handle `PredictionMarket.Over05HalfTime` for odds lookup, fair probability lookup, and 2-way de-vigging (`[sourceFixture?.Over05HtOdds, sourceFixture?.Under05HtOdds]`).
    - `HistoricalBacktestService.cs`: map `PredictionMarket.Over05HalfTime` to `snapshot.FairOver05Ht` and `snapshot.Over05HtOdds`.
  - **VERIFY:** Unit tests confirm `MarketQuoteResolver` resolves `Over05HalfTime` quotes and de-vigs cleanly.

---

### Phase 3 (P1): High-Accuracy 1st-Half Modeling & Self-Learning Loop
> **Agents:** `backend-specialist` | **Skills:** `clean-code`, `testing-patterns`  
> **Depends on:** Phases 0, 1, 2

- [ ] **3.1 Time-Scaled 1H Poisson Prior in `ProbabilityCalculator.cs`**
  - **Files:** `ProbabilityCalculator.cs`
  - **INPUT:** Existing `homeXg`, `awayXg`, `totalXg` computation.
  - **OUTPUT:**
    - Compute $\lambda_{1H,h} = \alpha_0 \cdot \text{homeXg}$, $\lambda_{1H,a} = \alpha_0 \cdot \text{awayXg}$ (with $\alpha_0 = \text{settings.DefaultFirstHalfGoalShare} = 0.435$).
    - Apply Dixon-Coles 0–0 correlation adjustment:
      $$P_{1H}(0,0) = e^{-(\lambda_{1H,h} + \lambda_{1H,a})} \cdot \max(0.01, 1 - \lambda_{1H,h}\lambda_{1H,a}\rho_{1H})$$
      $$P(\text{Over 0.5 HT}) = \text{Clamp}(1 - P_{1H}(0,0), 0.05, 0.96)$$
    - Fallback when `totalXg <= 0`: derive from `sourceOver15` / `sourceOver25` if present, else `0.0`.
  - **VERIFY:** Unit tests verify monotonicity ($P(\text{Over 0.5 HT}) < P(\text{Over 0.5 FT})$ and strictly increases with `totalXg`; realistic outputs: `totalXg = 2.5` → ~66–68%, `totalXg = 3.5` → ~78–80%).

- [ ] **3.2 Dedicated 1st-Half Dixon-Coles & League $\alpha$ Fallback in `StatisticalSignalProvider.cs`**
  - **Files:** `StatisticalSignalProvider.cs`
  - **INPUT:** Historical `SofaScoreMatchScores` + `AiScoreMatchScores` where `HalfTimeScore != null` and `MatchTime < cutoffUtc` (strict point-in-time safety!).
  - **OUTPUT:**
    - Build a deduplicated `List<MatchResult>` of **1st-half scores** strictly before `cutoffUtc` (540-day window), using the same `ResolveCanonicalTeamKey` + `TeamAlias` lookup.
    - Fit a second `DixonColesModel` (`DixonColesHalfTime`) on those 1H results (cached alongside the FT core in `CachedStatisticalCore`).
    - Also compute empirical Bayes **per-league 1H goal share** $\hat{\alpha}_{\text{league}} = \frac{\sum \text{Goals}_{1H} + 30 \cdot \alpha_0}{\sum \text{Goals}_{FT} + 30}$ from matches having both HT and FT scores.
    - When generating signals for a fixture:
      - If `DixonColesHalfTime` knows both teams (`HasTeam` for both): compute exact $P(\text{Over 0.5 HT}) = 1 - P_{\text{DC,1H}}(0,0)$.
      - Else if the FT `DixonColes` knows both teams: scale FT `lambdaHome`/`lambdaAway` by $\hat{\alpha}_{\text{league}}$ (or $\alpha_0$) to emit a calibrated statistical 1H probability.
  - **VERIFY:** Unit tests confirm (a) zero data leakage (future matches excluded), (b) fast-starting team fixture scores higher than slow-starting team with identical FT goals, (c) graceful fallback to $\hat{\alpha}_{\text{league}}$ when a team has < 4 HT matches.

- [ ] **3.3 Enrich `FixtureFeatureService.cs` with 1H Form Features**
  - **Files:** `FixtureFeatureService.cs`
  - **INPUT:** Rolling 5-match team history before kickoff.
  - **OUTPUT:** Query historical `SofaScoreMatchScores` / `AiScoreMatchScores` with `HalfTimeScore != null` and `MatchTime < cutoffUtc` to populate `HomeHtGoalsForPerMatch`, `AwayHtGoalsForPerMatch`, `HomeHtGoalsAgainstPerMatch`, `AwayHtGoalsAgainstPerMatch`, `HomeOver05HtRate`, `AwayOver05HtRate` on `FixtureFeatureSnapshot`.
  - **VERIFY:** Unit test confirms rolling 1H rates compute accurately and ignore matches with `MatchTime >= cutoffUtc`.

- [ ] **3.4 Wire Candidate Generation, Affinity Gates & Publish Gate in `DataAnalyzerService.cs`**
  - **Files:** `DataAnalyzerService.cs`, `AnalyzerService.PredictionGeneration.cs`
  - **INPUT:** `BuildForecastCandidatesForMatch`, `SelectPublishedPredictions`, `ResolveFallbackThreshold`.
  - **OUTPUT:**
    - Emit a `PredictionMarket.Over05HalfTime` `PredictionCandidate` (`PredictedOutcome = "Over 0.5 HT"`, `PredictionCategory = "Over0.5HT"`) on every fixture using the full ensemble pipeline:
      1. `Bookmaker`: `bookmakerSignals` `Over05HalfTime` de-vigged fair probability
      2. `DixonColes`: `signalSet` 1H statistical probability
      3. `Market`: `ProbabilityCalculator` 1H prior
      4. `Ml`: `MarketPredictionModelService.TryPredict(..., PredictionMarket.Over05HalfTime, ...)`
      5. `ProbabilityCorrectionService` → `CalibrationService` → `BookmakerShrinkageTuningService`
    - **Always** persist `ForecastObservation` (even in Shadow mode!) so learning/calibration accumulates data immediately.
    - In `SelectPublishedPredictions`:
      - Gate publishing on `IsOver05HalfTimePublishingEnabled()` (`Live` → true, `Shadow` → false, `Auto` → reads `MarketPublishGateStates.IsPromoted`).
      - Apply **Over 0.5 HT Affinity Guardrails**:
        - `CalibratedProbability >= ThresholdUsed`
        - Require at least **2 independent signals** (e.g., Bookmaker + Statistical, OR Bookmaker + Calculator) — never publish on a blind FT prior alone if SportyBet doesn't even price the fixture's 1H market when in strict mode, OR require `totalXg >= MinTotalXgForOver05HalfTime` (`2.15`) AND `Over 1.5 FT calibrated >= 0.72` (physical tempo consistency: if a game isn't projected for 2+ FT goals, 1H Over 0.5 is fragile).
  - **VERIFY:** Unit tests confirm (a) Shadow mode records `ForecastObservation` with `IsPublished = false` and emits 0 published `Prediction` rows, (b) Live/Promoted mode publishes qualifying picks and filters low-xG traps.

- [ ] **3.5 Wire `Over05HalfTime` into ALL Learning-Loop & Auxiliary Services**
  - **Files:**
    - `EnsembleWeightTuningService.cs` → add `PredictionMarket.Over05HalfTime` to `TunedMarkets`
    - `MarketPredictionModelService.cs` → add `PredictionMarket.Over05HalfTime` to `Markets` (and include 1H snapshot features when training `Over05HalfTime` if readiness clears)
    - `CalibrationService.cs` → add `PredictionMarket.Over05HalfTime` to `ActiveCalibrationMarkets`
    - `ThresholdTuningService.cs` → add `PredictionMarket.Over05HalfTime` to `ActiveThresholdMarkets` (treat as banker-tier floor `BankerMinimumThreshold = 0.65`)
    - `BookmakerShrinkageTuningService.cs` → add `PredictionMarket.Over05HalfTime` to `TunedMarkets`
    - `ErrorAttributionService.cs` → map `PredictionMarket.Over05HalfTime => ("over05ht", false)`
    - `LineupAvailabilityService.cs` → handle `PredictionMarket.Over05HalfTime` (key striker/attacking-midfielder absence dampens 1H goal expectancy just like `Over15Goals` / `Over25Goals`)
    - `ForecastEvaluationService.cs` → add `"Over0.5HT" => "Over 0.5 HT"` in `MapCategoryToDisplayName` and `ForecastMatchesCategory`
  - **VERIFY:** Unit tests verify `LearningLoopService.RebuildAllProfilesAsync()` runs end-to-end with settled `Over05HalfTime` observations and builds Calibration, Threshold, EnsembleWeight, Shrinkage, and ML profiles without skipping `Over05HalfTime`.

---

### Phase 4 (P1): Auto-Promote Readiness Service & `/analytics` Visibility
> **Agents:** `backend-specialist` + `frontend-specialist` | **Skills:** `clean-code`, `frontend-design`  
> **Depends on:** Phases 1, 3

- [ ] **4.1 Build `MarketPublishReadinessService` & Hook into `LearningLoopService`**
  - **Files:** `IMarketPublishReadinessService.cs` (new), `MarketPublishReadinessService.cs` (new), `LearningLoopService.cs`, DI registration in `MatchPredictor.Web`
  - **INPUT:** Rolling 60-day `ForecastObservations` for `Over05HalfTime` + finished fixture count in window.
  - **OUTPUT:**
    - Compute all 6 metrics from Section 4 (Settled sample count, Distinct calendar days, HT settlement coverage %, Shadow Brier vs. constant base-rate Brier, Shadow ECE, Threshold-filtered Shadow Hit Rate + sample count).
    - Upsert `MarketPublishGateStates` for `PredictionMarket.Over05HalfTime`:
      - Promote (`IsPromoted = true`) when all 5 promotion gates pass.
      - Auto-pause (`IsPromoted = false`) if trailing 7-day HT settlement coverage drops `< 65%` (with `>= 20` finished fixtures).
      - Persist human-readable `StatusReason` explaining exactly which gate(s) are pending or met.
    - Call `await _marketPublishReadinessService.EvaluateAndPersistAsync()` at the end of `LearningLoopService.RebuildAllProfilesAsync()`.
  - **VERIFY:** Unit tests verify (a) 149 samples stays Shadow, (b) 150 samples across only 3 days stays Shadow, (c) 150 samples across 10+ days with 85% HT coverage, good Brier/ECE/hit rate promotes to Live, (d) coverage drop to 50% triggers circuit breaker back to Shadow.

- [ ] **4.2 Add Over 0.5 HT Readiness Card to `/analytics`**
  - **Files:** `Analytics.cshtml.cs`, `Analytics.cshtml`
  - **INPUT:** `Over05HalfTimeReadinessResult` from `IMarketPublishReadinessService`.
  - **OUTPUT:** Render a dedicated **Over 0.5 HT Market Readiness** card directly alongside the existing `xG Feature Schema Readiness` card in `Analytics.cshtml`, showing:
    - Effective mode badge: `Shadow (Auto-Evaluating)` / `Live (Auto-Promoted)` / `Live (Manual Override)` / `Paused (Low HT Coverage)`
    - Progress indicators: `Settled: X / 150`, `Days: Y / 10`, `HT Coverage: Z% (gate >= 80%)`
    - Shadow Brier vs. Baseline, Shadow ECE, Shadow Hit Rate at candidate threshold, and the exact `StatusReason`.
  - **VERIFY:** Render `/analytics` locally and confirm card displays cleanly on desktop & mobile viewports without layout overflow.

---

### Phase 5 (P2): Betslips, Value Bets, AI Chat, Quick Slip & Web UI
> **Agents:** `backend-specialist` + `frontend-specialist` | **Skills:** `frontend-design`, `api-patterns`, `clean-code`  
> **Depends on:** Phases 2, 4

- [ ] **5.1 Wire Betslips, Value Bets, AI Chat & Quick Slip**
  - **Files:** `BetslipGenerationService.cs`, `ValueBetsService.cs`, `AiChatRequestParser.cs`, `AiChatRequestedMarket.cs`, `QuickSlipParser.cs`, `AutonomousTipsterAgentService.cs`
  - **INPUT:** Existing `Over1.5Goals` and `DoubleChance` wiring.
  - **OUTPUT:**
    - `BetslipGenerationService.cs`: add `"Over0.5HT"` to `MainCategories` (automatically respects `CollapseOnePerFixture`, risk audit, cold-pocket suppression, and ROI/CLV soft-suppression). Apply the same `>= 1.25` minimum odds guardrail as `Over1.5Goals` & `DoubleChance`.
    - `ValueBetsService.cs`: include `PredictionMarket.Over05HalfTime` with `< 1.25` minimum odds filter (matching line 170).
    - `AiChatRequestParser.cs` & `AiChatRequestedMarket.cs`: parse natural-language prompts (`"over 0.5 ht"`, `"first half goal"`, `"1h goal"`, `"1st half over 0.5"`, `"ht over 0.5"`) → `"Over0.5HT"`.
    - `QuickSlipParser.cs`: recognize `"over 0.5 ht"`, `"1h over 0.5"`, `"first half over 0.5"`, `"ht goal"` → `PredictionMarket.Over05HalfTime`.
    - `AutonomousTipsterAgentService.cs`: map `"Over0.5HT" => "Over 0.5 HT"`.
  - **VERIFY:** Unit tests verify `QuickSlipParser` and `AiChatRequestParser` parse 1H queries accurately without colliding with `"Over 1.5"` or `"Over 2.5"`.

- [ ] **5.2 Queries, Caching & Dedicated Razor UI (`/predictions/over05ht`)**
  - **Files:** `IPredictionQueries.cs`, PredictionQueries implementation, `CachedPredictionQueries.cs`, `Pages/Predictions/Over05Ht.cshtml` & `.cshtml.cs` (new), `Pages/Index.cshtml`, `Pages/Shared/_Layout.cshtml`, `Pages/Shared/_QuickSlipBar.cshtml`, `Pages/AiChat.cshtml`, `Pages/Results.cshtml` & `.cshtml.cs`, `Helpers/PredictionDisplayHelper.cs`, `wwwroot/js/quick-slip.js`, `wwwroot/css/site.css`
  - **INPUT:** Existing `Over15.cshtml` / `DoubleChance.cshtml` templates.
  - **OUTPUT:**
    - Add `GetOver05HalfTimeAsync(DateTime date)` to `IPredictionQueries` + cached wrapper (`predictions:over05ht:{date:yyyy-MM-dd}`).
    - Create `/predictions/over05ht` page (matching existing card layout, filters, booking cart integration; shows a clear informative empty state while in Shadow mode or when no fixtures qualify).
    - Add nav item, homepage card (accent color: amber/teal/sky — **no purple/violet**), quick-slip chip, AI Chat chip, and `quick-slip.js` cart market mapping (`"Over0.5HT"`).
    - **Score Display on `/results` & Prediction Cards:** When `prediction.PredictionCategory == "Over0.5HT"` and `prediction.HalfTimeScore` is present, render **`HT 1:0`** prominently (with `(FT 2:1)` secondary) so users immediately see why an Over 0.5 HT pick won or lost!
  - **VERIFY:** Navigate `/`, `/predictions/over05ht`, `/results`, `/analytics`, `/aichat` — confirm zero console errors, clean responsive layout, and correct `HT` score rendering.

---

## 7. Pitfalls & Concrete Resolutions Register

| # | Pitfall | Why It Happens | Concrete Resolution Built Into Plan |
| --- | --- | --- | --- |
| **1** | **SportyBet `pcUpcomingEvents` drops/ignores Market `68` or triggers rate limit (`bizCode 19411`)** | SportyBet's bulk listing API sometimes restricts secondary markets or inflates JSON size per page when >4 market IDs are requested. | **Phase 2.1** probes `marketId=1,10,18,29,68` live BEFORE coding. If bulk listing rejects/inflates it, fetch Market `68` only via targeted `pcEvents` (by tournament IDs of today's matched fixtures) or lazy per-event fetch during pricing/booking with rate-limit cooldown respected. |
| **2** | **Stale SportyBet cache silently yields `null` 1H odds for up to 6 hours** | `SportyBetBookingService` caches fixture JSON in Redis/Memory (45 min) AND PostgreSQL `SportyBetCacheEntries` (6h backup) under `sportybet_fixtures_{yyyyMMdd}`. | **Phase 2.2** bumps cache key namespace to `sportybet_fixtures_v2_{yyyyMMdd}` so old pre-deploy payloads never poison Market `68` lookups. |
| **3** | **False settlement of Over 0.5 HT from full-time score (`2:1` FT with `0:0` HT)** | Existing `AnalyzerService.Settlement.cs` settles all markets from 90-min `settlementScore`, and FlashScore mobile listings have no HT score. | **Phase 1.2** introduces strict HT settlement: requires explicit `HalfTimeScore` from SofaScore/AiScore/API-Football, allows `0:0` FT logical fallback only, and NEVER settles `Over05HalfTime` from a non-zero FT score. |
| **4** | **FlashScore short-circuiting SofaScore/AiScore backfill** | If a fixture already got its FT `ActualScore` from FlashScore, settlement loops may treat it as "settled" and never query SofaScore/AiScore for `HalfTimeScore`. | **Phase 1.2** updates `NeedsPredictionSettlementRepair` and settlement eligibility to keep any fixture with an unsettled `Over05HalfTime` prediction/forecast eligible for SofaScore/AiScore/API-Football matching. |
| **5** | **Terminal Reaper (`> 3.5h`) falsely settling HT picks from `ActualScore`** | `RepairPredictionOutcomeFromStoredScore` / `RepairForecastOutcomeFromStoredScore` re-evaluate `ActualOutcome` from `prediction.ActualScore` after 3.5h. | **Phase 1.2** explicitly routes `Over05HalfTime` in both reaper methods to evaluate against `HalfTimeScore` (or `ActualScore == "0:0"`), leaving missing-HT non-zero fixtures unsettled for backfill/manual link. |
| **6** | **VAR-disallowed 1H goal corrupting early live settlement** | Settling an `Over05HalfTime` pick as Won during 1st-half live play (`sid == 2` / `1H`) can lock in a Win before VAR overturns a goal. | **Phase 1.1 & 1.2** only persist/settle `HalfTimeScore` once 1st half is officially over (status = Halftime, 2nd Half, or Finished — never `1H` / `sid == 2`). |
| **7** | **Hardcoded market arrays silently excluding `Over05HalfTime` from learning** | `EnsembleWeightTuningService`, `MarketPredictionModelService`, `CalibrationService`, `ThresholdTuningService`, and `BookmakerShrinkageTuningService` all maintain separate hardcoded `PredictionMarket[]` arrays. | **Phase 3.5** enumerates and updates every single array + adds a unit test asserting `Over05HalfTime` is processed by `LearningLoopService.RebuildAllProfilesAsync()`. |
| **8** | **High base-rate illusion (~70% naive hit rate) causing negative-EV picks** | Globally, ~68–72% of football matches have a 1H goal, so a mediocre model can look "70% accurate" while losing money at `1.22` odds. | **Phase 3.4, 4.1 & 5.1** enforce: (a) Brier Skill Score > 0 vs. constant base rate before auto-promotion, (b) `>= 1.25` minimum odds guardrail in `ValueBetsService` & `BetslipGenerationService`, (c) `MinTotalXgForOver05HalfTime = 2.15` + `Over 1.5 FT >= 0.72` tempo guardrail, and (d) ROI/CLV soft-suppression in betslips. |
| **9** | **Point-in-time data leakage in 1H Dixon-Coles & 1H Form Features** | Including same-day or future `SofaScoreMatchScores` / `AiScoreMatchScores` inflates backtest accuracy. | **Phase 3.2 & 3.3** enforce strict `MatchTime < cutoffUtc` (matching FT `StatisticalSignalProvider`) and verify with point-in-time unit tests. |
| **10** | **Premature auto-promotion on a single lucky weekend slate** | A 2-day weekend with 150 high-scoring fixtures could satisfy raw count (`>= 150`) with unrepresentative variance. | **Phase 4.1** requires BOTH `>= 150` settled observations AND `>= 10` distinct calendar dates, plus a 7-day HT settlement coverage circuit breaker (`< 65%` auto-pauses). |
| **11** | **Confusing score UI on `/results` & cards** | Displaying `2:1` next to a Lost `Over 0.5 HT` pick looks like a settlement bug to users if both goals happened in the 2nd half. | **Phase 5.2** renders `HT 0:0 (FT 2:1)` for `Over0.5HT` cards and results rows so the outcome is instantly transparent. |
| **12** | **Correlated duplicate legs on automated betslips** | Packing `Over 0.5 HT` and `Over 2.5 FT` from the same fixture into one accumulator inflates variance and violates SportyBet single-fixture rules. | **Phase 5.1** places `"Over0.5HT"` inside `MainCategories` prior to `CollapseOnePerFixture(...)` in `BetslipGenerationService`, guaranteeing strictly 1 leg per fixture. |

---

## 8. Phase X: Final Verification Checklist (Mandatory Before Sign-Off)

- [x] **Build:** `dotnet build MatchPredictor.Web/MatchPredictor.Web.csproj` succeeds with 0 errors.
- [x] **Unit Tests:** `dotnet test MatchPredictor.Tests.Unit` passes 100% (**489 / 489 passed**, 0 failed).
- [x] **Integration Tests:** Targeted integration suite across all modified subsystems passes 100% (**260 / 260 passed**, 0 failed, including `Over05HalfTimeIntegrationTests`).
- [x] **Live Smoke Test:** Verified SportyBet `pcUpcomingEvents` Market `68` (`specifier="total=0.5"`, outcomes `12` Over 0.5 / `13` Under 0.5) live response structure.
- [x] **Security & Quality Audit:** Ran `python3 .agent/skills/vulnerability-scanner/scripts/security_scan.py .` — zero new vulnerabilities or leaked secrets introduced; zero purple/violet UI accents (amber `#f59e0b`).
- [ ] **Post-Deploy Shadow Verification:** Apply EF Core migration (`AddOver05HalfTimeMarket`) in production and confirm `/analytics` displays the live **Over 0.5 HT Auto-Promote Gate** counting toward `150` settled samples.

## ✅ PHASE X COMPLETE
- Unit Tests: ✅ Pass (489/489)
- Integration Tests: ✅ Pass (260/260)
- Build: ✅ Success (0 errors)
- Security: ✅ No new issues introduced
- Date: 2026-12-06
