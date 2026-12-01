# Implementation Plan: Phase 2 — Error Attribution, Bias Detection & Self-Awareness Diagnostics

**Slug:** `error-attribution-bias-detection`  
**Status:** Planned (Ready for Review)  
**Prerequisite:** Phase 1 Closed-Loop Fixes (`LeagueThresholdProfiles`, `FeatureDriftSnapshots`, 4-way `EnsembleWeightTuningService`, persisted `PredictionRiskAuditorService` flags)

---

## 1. Objective

Give MatchPredictor diagnostic **post-mortem visibility** into *where* and *why* settled predictions fail, turning raw outcomes and `FeatureContributionsJson` provenance into structured failure tags, sub-model Brier scorecards, bias-slice alerts (`Market × League`, confidence bands, model-vs-market disagreement, CLV steam), and an `/Analytics` Self-Awareness Diagnostics view.

---

## 2. Architecture & Data Flow

```
Settled ForecastObservations + PredictionOddsSnapshots (Publish & Close)
  + Predictions (RiskLevel, RecommendPublish) + MatchLineupSnapshots
                          │
                          ▼  (Hangfire: "error-attribution-job" @ 00:12 WAT)
            ┌──────────────────────────────────────┐
            │       ErrorAttributionService        │
            │ 1. Per-signal Brier & CLV scoring    │
            │ 2. PrimaryFailureTag classification  │
            │ 3. BiasSliceReport aggregation       │
            └─────────────┬────────────────────────┘
                          │
            ┌─────────────┴─────────────┐
            ▼                           ▼
PredictionErrorAttributions       BiasSliceReports
(per-pick post-mortem rows)       (rolling 14d/30d/60d bias slices)
            │                           │
            └─────────────┬─────────────┘
                          ▼
         /Analytics Diagnostics ("Self-Awareness" panels)
   • Failure Taxonomy • Sub-Model Leaderboard • Cold Pockets • Risk Auditor Scorecard
```

---

## 3. Task Breakdown & Dependencies

### Task 1: Domain Models & Failure Taxonomy (`MatchPredictor.Domain`)
- **Files:**
  - Create `MatchPredictor.Domain/Models/PredictionErrorAttribution.cs`
  - Create `MatchPredictor.Domain/Models/BiasSliceReport.cs`
  - Create `MatchPredictor.Domain/Models/SelfAwarenessSummaryDto.cs`
  - Create `MatchPredictor.Domain/Interfaces/IErrorAttributionService.cs`
- **Details:**
  - `PredictionErrorAttribution`: `ForecastObservationId` (unique index), `PredictionId`, `FixtureKey`, `MatchLocalDate`, `League`, `Market`, `PredictedOutcome`, `OutcomeOccurred`, `CalibratedProbability`, `BookmakerProbability`, `CalculatorProbability`, `StatisticalProbability`, `MlProbability`, `PublishDecimalOdds`, `CloseDecimalOdds`, `ClvPercent`, `BlendedBrierLoss`, `BookmakerBrierLoss`, `CalculatorBrierLoss`, `StatisticalBrierLoss`, `MlBrierLoss`, `ModelVsBookmakerGap`, `PrimaryFailureTag` (`Hit`, `OverconfidentVsBookmaker`, `NegativeClvSteamAgainst`, `StatisticalSignalHurt`, `MlSignalHurt`, `ThinStatisticalHistory`, `LineupShock`, `RiskAuditorFlaggedMiss`, `HighVarianceUpset`), `RiskLevelAtPublish`, `RecommendPublishAtPublish`, `AttributedAtUtc`.
  - `BiasSliceReport`: `WindowDays`, `SliceDimension` (`MarketLeague`, `ConfidenceBand`, `DisagreementBucket`, `RiskAuditorLevel`, `SignalLeaderboard`), `SliceKey`, `Market`, `SampleCount`, `HitRate`, `ExpectedProbability`, `CalibrationBias`, `BrierScore`, `FlatStakeRoiPercent`, `AverageClvPercent`, `IsColdPocket`, `UpdatedAtUtc`.
- **Verify:** `dotnet build MatchPredictor.Domain` succeeds with 0 errors.

### Task 2: EF Core Persistence & Migration (`MatchPredictor.Infrastructure`)
- **Depends on:** Task 1
- **Files:**
  - Edit `MatchPredictor.Infrastructure/Persistence/ApplicationDbContext.cs` (add `DbSet<PredictionErrorAttribution>`, `DbSet<BiasSliceReport>`, indexes on `(MatchLocalDate, Market)`, `ForecastObservationId` unique, `(WindowDays, SliceDimension, IsColdPocket)`)
  - Create migration `AddErrorAttributionAndBiasSlices`
- **Verify:** `dotnet ef migrations add AddErrorAttributionAndBiasSlices --project MatchPredictor.Infrastructure` succeeds cleanly with only the two new tables and indexes.

### Task 3: `ErrorAttributionService` Implementation (`MatchPredictor.Infrastructure`)
- **Depends on:** Task 2
- **Files:**
  - Create `MatchPredictor.Infrastructure/Services/ErrorAttributionService.cs`
  - Edit `MatchPredictor.Web/Program.cs` (register `AddScoped<IErrorAttributionService, ErrorAttributionService>()`)
- **Details:**
  - **Incremental Attribution (`RunNightlyAttributionAsync`):** Query settled `ForecastObservations` from the last 60 days not yet in `PredictionErrorAttributions` (deduplicated via `PointInTimeBacktestingSelector.SelectForecasts`), join `PredictionOddsSnapshots` (Publish + Close), `Predictions` (risk audit columns), and `MatchLineupSnapshots` (confirmed lineup adjustments).
  - **Per-Signal Scoring:** Parse `FeatureContributionsJson` (`bookmakerSignal`, `calculatorSignal`, `statisticalSignal`, `mlSignal`, handling `"No BTTS"` inversion cleanly) and compute squared Brier error for each signal alongside `BlendedBrierLoss`.
  - **Failure Tagging (deterministic priority):**
    1. `OutcomeOccurred == true` → `"Hit"`
    2. `RecommendPublish == false || RiskLevel == "high"` → `"RiskAuditorFlaggedMiss"`
    3. `ClvPercent <= -0.03` → `"NegativeClvSteamAgainst"`
    4. `ModelVsBookmakerGap >= 0.08` and `BookmakerBrierLoss < BlendedBrierLoss` → `"OverconfidentVsBookmaker"`
    5. `StatisticalSignal` missing or `Ml`/`Statistical` individually worsened Brier vs Bookmaker by `>= 0.05` → `"ThinStatisticalHistory"` / `"StatisticalSignalHurt"` / `"MlSignalHurt"`
    6. Confirmed lineup adjustment applied → `"LineupShock"`
    7. Otherwise → `"HighVarianceUpset"`
  - **Slice Aggregation:** Rebuild `BiasSliceReports` for 30-day window across `MarketLeague`, `ConfidenceBand` (`50-60%`, `60-70%`, `70-80%`, `80%+`), `DisagreementBucket` (`<-0.05`, `-0.05..+0.05`, `+0.05..+0.10`, `>+0.10`), `RiskAuditorLevel` (`low`, `medium`, `high`, `blocked`), and `SignalLeaderboard` (`Blended`, `Bookmaker`, `DixonColes`, `ML`, `Calculator`). Flag `IsColdPocket` when `SampleCount >= 15` and (`FlatStakeRoiPercent < -5.0` or `CalibrationBias < -0.08`).
- **Verify:** Unit + integration tests in `ErrorAttributionServiceTests.cs` covering failure tag classification, `"No BTTS"` signal orientation, incremental idempotency, and cold-pocket detection.

### Task 4: Hangfire Scheduling & Retention (`MatchPredictor.Web` & `MatchPredictor.Application`)
- **Depends on:** Task 3
- **Files:**
  - Edit `MatchPredictor.Domain/Models/ScrapingEventNames.cs` (add `ErrorAttribution = "error_attribution"`)
  - Edit `MatchPredictor.Web/Configuration/HangfireRecurringJobs.cs` (register `"error-attribution-job"` at `"12 0 * * *"` WAT, before `feature-drift-check-job` and `daily-analysis-job`)
  - Edit `MatchPredictor.Web/Api/OpsJobsController.cs` (add `"error-attribution"` manual trigger)
  - Edit `MatchPredictor.Application/Services/AnalyzerService.cs` (`CleanupOldPredictionsAndMatchDataAsync` retention: 180d for `PredictionErrorAttributions`)
  - Edit `MatchPredictor.Tests.Integration/HangfireRecurringJobsTests.cs`
- **Verify:** `HangfireRecurringJobsTests` passes with updated job count and `"error-attribution-job"` assertion.

### Task 5: `/Analytics` Self-Awareness UI (`MatchPredictor.Web`)
- **Depends on:** Task 3
- **Files:**
  - Edit `MatchPredictor.Web/Services/AnalyticsQueries.cs` (load `SelfAwarenessSummaryDto` / latest `BiasSliceReports` + top failure tags)
  - Edit `MatchPredictor.Web/Pages/Analytics.cshtml.cs` (expose `SelfAwarenessSummary`)
  - Edit `MatchPredictor.Web/Pages/Analytics.cshtml` (add Self-Awareness panels inside `diagnostics-view`: Sub-Model Brier Leaderboard, Failure Taxonomy Breakdown, Active Cold-Pocket & Bias Alerts, Risk Auditor Post-Settlement Scorecard)
- **Verify:** `Analytics` Razor page compiles cleanly and renders with empty-state handling when no attributions exist yet.

### Task 6: Verification (LAST)
- **Depends on:** Tasks 1–5
- **Run:**
  - `dotnet test MatchPredictor.Tests.Unit --no-restore`
  - `dotnet test MatchPredictor.Tests.Integration --no-restore`
  - `python .agent/skills/lint-and-validate/scripts/lint_runner.py .` (if applicable)

---

## 4. Rollback & Safety Guarantees
- **Zero Impact on Live Inference:** Phase 2 is strictly read-only on `ForecastObservations`/`Predictions` and writes only to two new additive tables (`PredictionErrorAttributions`, `BiasSliceReports`), so prediction generation and settlement cannot regress.
- **Additive Migration:** Reversible via `dotnet ef migrations remove` or `Down()` dropping the two tables.
- **Foundation for Phase 3 & 4:** Once `BiasSliceReports` and `PredictionErrorAttributions` accumulate 2–4 weeks of data, Phase 3 can safely consume `IsColdPocket` and `DisagreementBucket` bias in `PublishedMarketSuppressor` / `DataAnalyzerService`, and Phase 4 can inject `SelfAwarenessSummaryDto` directly into `AutonomousTipsterAgentService` and `AiAdvisorService`.
