# Implementation Plan: Phase 3 & Phase 4 — Automatic Self-Correction & Episodic AI Memory

**Slug:** `self-correction-memory-plan`  
**Status:** Planned (Ready for Review)  
**Prerequisites:** Phase 1 (`LeagueThresholdProfiles`, `FeatureDriftSnapshots`, 4-way `EnsembleWeightTuningService`, persisted `PredictionRiskAuditorService` flags) & Phase 2 (`PredictionErrorAttributions`, `BiasSliceReports`, `ErrorAttributionService`, `/Analytics` Self-Awareness UI)

---

## 1. Objective

Close the final two loops from passive self-diagnosis to **autonomous self-correction and episodic reasoning**:
- **Phase 3 (Self-Correction):** Automatically convert `BiasSliceReports` and `FeatureDriftSnapshots` into bounded, holdout-gated corrective actions—raising thresholds & soft-suppressing `(Market, League)` cold pockets with cooldown re-entry, shrinking overconfident `HighDivergence` / drifted probabilities toward bookmaker odds, and empirically evaluating `LineupAvailabilityService` adjustments.
- **Phase 4 (Episodic AI Memory):** Persist and settle `OperationsTipsterService` dossiers/tickets so `AutonomousTipsterAgentService` and `AiAdvisorService` remember both the statistical model's recent blind spots and the AI Tipster's own realized ticket P&L.

---

## 2. End-to-End Architecture

```
ErrorAttributionService (00:12 WAT) & FeatureDriftMonitorService (00:18 WAT)
   ├── Updates ColdPocketSuppressionProfiles (hysteresis + cooldown)
   ├── Settles OperationsDossierRecords / OperationsTicketRecords
   └── Feeds SelfAwarenessSummaryDto + TipsterEpisodicMemoryDto
            │
            ├──► Phase 3: Quantitative Self-Correction
            │      ├─ BookmakerShrinkageTuningService (LearningLoopService, 00:20 WAT)
            │      │    └─ Walk-forward Brier gate -> DisagreementShrinkageProfiles
            │      ├─ DataAnalyzerService (BuildForecastCandidatesForMatch)
            │      │    └─ Bounded logit shrinkage toward Bookmaker on HighDivergence/Drift
            │      ├─ ThresholdTuningService -> +0.03..+0.05 boost on ColdPocket leagues
            │      └─ BetslipGenerationService -> down-rank (Category, League) cold pockets
            │
            └──► Phase 4: Episodic Memory in LLM Reasoning
                   ├─ AutonomousTipsterAgentService (injected memory + past ticket P&L)
                   ├─ AiAdvisorService (cold-pocket & risk-audit context warnings)
                   └─ /Admin/Operations & /Analytics (30d Tipster P&L by Pillar)
```

---

## 3. Phase 3: Automatic Self-Correction & Adaptive Guardrails

### Task 3.1: Domain & Persistence for Cold Pockets and Shrinkage (`MatchPredictor.Domain`, `MatchPredictor.Infrastructure`)
- **Files:**
  - Create `MatchPredictor.Domain/Models/ColdPocketSuppressionProfile.cs` (`Market`, `League`, `IsSuppressed`, `ThresholdBoost` `[0.03..0.05]`, `BetslipPenalty`, `SampleCount`, `RecentRoiPercent`, `RecentCalibrationBias`, `TriggeredAtUtc`, `CooldownUntilUtc`, `ConsecutiveHealthyRuns`, `Reason`)
  - Create `MatchPredictor.Domain/Models/DisagreementShrinkageProfile.cs` (`Market`, `ShrinkageAlpha` `[0.0..0.35]`, `DivergenceThreshold` `0.10`, `DriftBonusAlpha`, `TrainingSampleCount`, `HoldoutSampleCount`, `BaselineHoldoutBrier`, `CandidateHoldoutBrier`, `IsPromoted`, `UpdatedAtUtc`)
  - Edit `MatchPredictor.Infrastructure/Persistence/ApplicationDbContext.cs` (unique index on `(Market, League)` for `ColdPocketSuppressionProfiles`; index on `Market` for `DisagreementShrinkageProfiles`)
- **Verify:** `dotnet build MatchPredictor.Infrastructure` passes with 0 errors.

### Task 3.2: Cold-Pocket Lifecycle & Cooldown State Machine (`MatchPredictor.Infrastructure`)
- **Depends on:** Task 3.1
- **Files:**
  - Edit `MatchPredictor.Infrastructure/Services/ErrorAttributionService.cs`
- **Details:**
  - During `RunNightlyAttributionAsync`, evaluate each `MarketLeague` row in `BiasSliceReports`:
    - **Enter / Sustain Suppression:** When `IsColdPocket == true`, upsert `ColdPocketSuppressionProfile` with `IsSuppressed = true`, `ThresholdBoost = Clamp(-CalibrationBias * 0.35, 0.03, 0.05)`, `BetslipPenalty = 15.0`, `CooldownUntilUtc = nowUtc.AddDays(7)`, `ConsecutiveHealthyRuns = 0`.
    - **Hysteresis & Automatic Re-Entry:** Only clear `IsSuppressed = false` after `nowUtc >= CooldownUntilUtc` AND the slice achieves `CalibrationBias >= -0.02` and (`FlatStakeRoiPercent == null || FlatStakeRoiPercent >= 0.0`) for `2` consecutive nightly runs (preventing flapping).
  - Record state transitions in `PromotionHistories` (`ChangeType = "ColdPocket"`).
- **Verify:** Integration test in `ErrorAttributionServiceTests.cs` verifying entry, threshold boost calculation, cooldown hold, and 2-run healthy re-entry.

### Task 3.3: Enforce Cold-Pocket Boosts & Soft-Suppression (`MatchPredictor.Infrastructure`, `MatchPredictor.Application`)
- **Depends on:** Task 3.2
- **Files:**
  - Edit `MatchPredictor.Infrastructure/Services/ThresholdTuningService.cs` (add `ColdPocketSuppressionProfiles` lookup inside `GetThresholdDecision`, capping total threshold at `GetMaximumThreshold(market)` and tagging `ThresholdSource` with `+ColdPocket`, keeping `WasPublished` logic purely threshold-driven and public pages intact)
  - Edit `MatchPredictor.Application/Helpers/PublishedMarketSuppressor.cs` (add `EvaluateLeagueColdPocketsAsync` reading active `ColdPocketSuppressionProfiles`)
  - Edit `MatchPredictor.Application/Services/BetslipGenerationService.cs` (down-rank picks matching active `(Market, League)` cold pockets in `ApplySuppressedCategoryRankingPenalty` / `ApplyColdPocketPenalty`)
  - Edit `MatchPredictor.Application/Services/OperationsTipsterService.cs` (exclude active cold-pocket picks from `BuildCompounderTicketAsync` and flag them for `AutonomousTipsterAgentService`)
- **Verify:** Unit/integration tests confirming `(Market, League)` cold pocket boosts threshold by `0.03–0.05`, down-ranks betslips, leaves non-cold leagues untouched, and excludes from Compounder.

### Task 3.4: Walk-Forward Gated Bookmaker Shrinkage (`MatchPredictor.Infrastructure`)
- **Depends on:** Task 3.1
- **Files:**
  - Create `MatchPredictor.Domain/Interfaces/IBookmakerShrinkageTuningService.cs`
  - Create `MatchPredictor.Infrastructure/Services/BookmakerShrinkageTuningService.cs`
  - Edit `MatchPredictor.Application/Services/LearningLoopService.cs` (run after `CalibrationService` and before `ThresholdTuningService`)
  - Edit `MatchPredictor.Infrastructure/Services/DataAnalyzerService.cs` (apply promoted shrinkage in logit space toward `bookmakerSignal` when `CalibratedProbability - bookmakerProb > DivergenceThreshold` or latest `FeatureDriftSnapshot.HasSignificantDrift == true`, logging `shrinkageApplied` and `preShrinkageProbability` in `FeatureContributionsJson`)
  - Edit `MatchPredictor.Web/Program.cs` (register `IBookmakerShrinkageTuningService`)
- **Details:**
  - Grid-search `ShrinkageAlpha` in `{0.00, 0.05, 0.10, 0.15, 0.20, 0.25, 0.30, 0.35}` over last 90 days of `ForecastObservations` (70/30 chronological split), promoting only if candidate holdout Brier beats unshrunk baseline by `>= 0.0015`.
- **Verify:** Integration test `BookmakerShrinkageTuningServiceTests.cs` verifying promotion when `HighDivergence` misses are fixed by shrinkage, and non-promotion when model edge is genuine.

### Task 3.5: Lineup Impact Empirical Verification (`MatchPredictor.Infrastructure`)
- **Depends on:** Task 3.1
- **Files:**
  - Edit `MatchPredictor.Infrastructure/Services/LineupAvailabilityService.cs` (store `preLineupCalibratedProbability` and `preLineupCorrectedProbability` in `FeatureContributionsJson` before applying lineup delta)
  - Edit `MatchPredictor.Infrastructure/Services/ErrorAttributionService.cs` (compute `PreLineupBrierLoss` vs `PostLineupBrierLoss` for `LineupAdjustedAtPublish == true` rows and emit a `LineupEffectiveness` slice in `BiasSliceReports`)
- **Verify:** Test verifying `PreLineup` vs `PostLineup` Brier comparison is persisted and surfaced in `SelfAwarenessSummaryDto`.

---

## 4. Phase 4: Episodic Memory for AI Tipster & AI Chat

### Task 4.1: Persist & Settle Operations Tipster Dossiers (`MatchPredictor.Domain`, `MatchPredictor.Infrastructure`, `MatchPredictor.Application`)
- **Depends on:** Task 3.1
- **Files:**
  - Create `MatchPredictor.Domain/Models/OperationsDossierRecord.cs` (`OperationsDossierRecord`, `OperationsTicketRecord`, `OperationsTicketLegRecord` with `SlateDate`, `EngineMode`, `SlateGrade`, `PillarKind`, `CombinedOdds`, `RecommendedUnits`, `IsPreserved`, `Status` `Pending|Won|Lost|Void`, `RealizedUnitsPnl`, `SettledAtUtc`)
  - Edit `MatchPredictor.Infrastructure/Persistence/ApplicationDbContext.cs` + create EF migration `AddSelfCorrectionAndOperationsMemory`
  - Edit `MatchPredictor.Application/Services/OperationsTipsterService.cs` (persist generated dossier/tickets/legs per `SlateDate`, updating latest non-settled revision without duplicating identical tickets)
  - Edit `MatchPredictor.Infrastructure/Services/ErrorAttributionService.cs` (or dedicated `IOperationsDossierSettlementService` called before attribution: settle pending `OperationsTicketLegRecord`s from `Prediction.ActualOutcome`/`ActualScore` using `BetslipSelectionHitMapper` semantics and compute ticket `Won`/`Lost` + `RealizedUnitsPnl`)
- **Verify:** Integration tests verifying dossier persistence, leg settlement (`Won`/`Lost`), and `RealizedUnitsPnl` math (`units * (combinedOdds - 1)` on win, `-units` on loss).

### Task 4.2: Episodic Memory Builder (`MatchPredictor.Domain`, `MatchPredictor.Infrastructure`)
- **Depends on:** Task 4.1
- **Files:**
  - Create `MatchPredictor.Domain/Models/TipsterEpisodicMemoryDto.cs` (30d total units wagered/P&L/ROI, per-pillar hit rate & ROI, `Autonomous` vs `Fallback` ROI, top 3 failure tags, active `ColdPockets`, latest `FeatureDriftSnapshot` status)
  - Create `MatchPredictor.Domain/Interfaces/ITipsterEpisodicMemoryService.cs`
  - Create `MatchPredictor.Infrastructure/Services/TipsterEpisodicMemoryService.cs`
  - Edit `MatchPredictor.Web/Program.cs` (register DI)
- **Verify:** Integration test confirming compact, token-bounded episodic summary generation from settled `OperationsTicketRecords` + `SelfAwarenessSummaryDto`.

### Task 4.3: Inject Episodic Memory into `AutonomousTipsterAgentService` & `AiAdvisorService` (`MatchPredictor.Application`, `MatchPredictor.Infrastructure`)
- **Depends on:** Task 4.2
- **Files:**
  - Edit `MatchPredictor.Application/Prompts/AutonomousTipsterPrompt.cs` (add Core Principle #5: **Self-Awareness & Regime Discipline**—respect cold pockets, high-divergence warnings, drift alerts, and past pillar ROI)
  - Edit `MatchPredictor.Application/Services/AutonomousTipsterAgentService.cs` (inject optional `ITipsterEpisodicMemoryService?`, pass compact `SelfAwarenessMemory` + per-candidate `ColdPocketWarning` in `userPrompt`)
  - Edit `MatchPredictor.Infrastructure/Services/AiAdvisorService.cs` & `AiChatContextBuilder.cs` (include `RiskLevel`, `RecommendPublish`, and active `ColdPocket` flag in candidate context so AI Chat warns users on risky picks and cites recent model accuracy honestly)
- **Verify:** Unit tests in `AutonomousTipsterAgentTests.cs` & `AiAdvisorServiceTests.cs` asserting prompt payload includes episodic P&L, cold-pocket flags, and drift warning when active.

### Task 4.4: `/Admin/Operations` & `/Analytics` Tipster Scorecard UI (`MatchPredictor.Web`)
- **Depends on:** Task 4.2
- **Files:**
  - Edit `MatchPredictor.Web/Pages/Admin/Operations.cshtml.cs` & `Operations.cshtml` (display 30-day Tipster P&L strip by Pillar + Autonomous vs Fallback hit rate + active Drift/Cold-Pocket banner)
  - Edit `MatchPredictor.Web/Services/AnalyticsQueries.cs`, `Analytics.cshtml.cs`, & `Analytics.cshtml` (add `DisagreementShrinkage` promotion status & `OperationsTipster` 30d scorecard inside `diagnostics-view`)
- **Verify:** Razor pages build cleanly with empty-state handling.

### Task 4.5: Full Verification (LAST)
- **Depends on:** Tasks 3.1–4.4
- **Run:**
  - `dotnet test MatchPredictor.Tests.Unit --no-restore`
  - `dotnet test MatchPredictor.Tests.Integration --no-restore`
  - Verify `ApplicationDbContextModelSnapshot` has zero pending model changes (`dotnet ef migrations has-pending-model-changes --project MatchPredictor.Infrastructure`)

---

## 5. Rollback & Safety Guarantees
- **Holdout-Gated Self-Correction:** `BookmakerShrinkageTuningService` cannot alter live probabilities unless it beats the unshrunk baseline by `>= 0.0015` Brier on an out-of-time chronological holdout.
- **Public Board Continuity:** Cold-pocket profiles never empty public market pages—they only tighten thresholds (`+0.03..+0.05`) and soft-suppress in automated betslips/Operations, with automatic 2-run healthy cooldown recovery.
- **Additive Schema:** All Phase 3 & 4 schema additions (`ColdPocketSuppressionProfiles`, `DisagreementShrinkageProfiles`, `OperationsDossierRecords`, `OperationsTicketRecords`, `OperationsTicketLegRecords`) live in one reversible migration and default safely when empty.
