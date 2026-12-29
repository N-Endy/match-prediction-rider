# Analytics Diagnostics, Calibration & ML Accuracy Overhaul

## Overview

A full code and live Production Neon DB audit (`matchpredictor` / `Production`) revealed concrete calculation, statistical, and wiring bugs across **Calibration**, **Real-History Backtest Trend**, **ML Promotion Status**, and **Self-Awareness Diagnostics**.

## Project Type
**WEB** (.NET 10 ASP.NET Core Razor Pages + EF Core PostgreSQL + Hangfire + ML.NET LightGBM)

## Key Architectural Decisions
1. **Lineups (`lineup-refresh-job`)**: Retire/unschedule the recurring job (move to `LegacyRecurringJobIds`) while preserving `LineupAvailabilityService` and `MatchLineupSnapshots` for future use.
2. **Backtest Trend**: Switch nightly rollup to a **30-day rolling window**, exclude synthetic `"Stored sync snapshot"` odds from ROI/CLV, enforce same-source CLV pairs, require positive net EV for `Stakeable`, and persist `PricedBetCount`, `RealClvSampleCount`, and `MovedClvSampleCount`.
3. **Calibration**: Replace Wilcoxon-on-weighted-squared-error with a **paired mean-Brier test (`EvaluateMeanLoss`)** + hysteresis, canonicalize `BothTeamsScore` strictly to `P(BTTS Yes)`, and rebuild `LeagueCalibrationProfiles` on post-global-calibrated probabilities with Empirical-Bayes shrinkage and a chronological holdout gate.
4. **ML Shadow Pipeline**: Fix `No BTTS` pre-calibration inversion, fix `Calculator` retirement parity during shadow evaluation, deduplicate/clean up orphaned `ModelShadowEvaluations`, log ML promotions to `PromotionHistories`, and persist `Candidate` diagnostic rows for all 8 markets.

## Task Breakdown
- [x] **Task 1.1**: Add `ModelPromotionGate.EvaluateMeanLoss`, add `PromotionPValue` to `BetaCalibrationProfile`/`IsotonicCalibrationProfile`, add priced/CLV sample count columns to `HistoricalBacktestSummary`, and create EF migration. → Verify: `dotnet build` & `ModelPromotionGateTests` pass.
- [x] **Task 1.2**: Fix `CalibrationService` (`BTTS Yes` isolation, `EvaluateMeanLoss` + hysteresis, post-calibration holdout-gated `LeagueCalibrationProfiles`, adaptive `FitBetaCalibration` optimizer). → Verify: `CalibrationServiceTests` pass.
- [x] **Task 2.1**: Overhaul `HistoricalBacktestService` (30d window, exclude `Stored sync snapshot`, same-source CLV, timestamp-aligned `FairMarketProbability`, positive-EV `Stakeable` gate). → Verify: `HistoricalBacktestOddsResolutionIntegrationTests` pass.
- [x] **Task 3.1**: Fix `DataAnalyzerService` shadow `No BTTS` calibration order and shadow `Calculator` weight parity. → Verify: `DataAnalyzerServiceTests` pass.
- [x] **Task 3.2**: Fix `ModelShadowEvaluations` orphan leak in `AnalyzerService.PredictionGeneration` + `MarketPredictionModelService`, switch shadow promotion to `EvaluateMeanLoss`, log `PromotionHistory`, and persist `Candidate` rows for all 8 markets. → Verify: `MarketPredictionModelServiceIntegrationTests` pass.
- [x] **Task 4.1**: Fix `ErrorAttributionService` (auto-recover zombie `ColdPocketSuppressionProfiles`, filter `ColdPockets` to `MarketLeague`, fix `<50%` band sort, fix `ThinStatisticalHistory` taxonomy priority). → Verify: `ErrorAttributionServiceTests` pass.
- [x] **Task 4.2**: Add market-stratified selection to `PredictionRiskAuditorService` (within `MaxCandidatesPerRun = 48`) and move `lineup-refresh-job` to `HangfireRecurringJobs.LegacyRecurringJobIds`. → Verify: unit & Hangfire registration tests pass.
- [x] **Task 4.3**: Update `Analytics.cshtml` (show `LastUpdatedUtc`, `Exp` on Disagreement Regimes, real `PromotionPValue` on Isotonic, priced/CLV counts on Backtest Trend, and `Candidate` ML status). → Verify: `dotnet build` & smoke tests pass.

## Phase X: Final Verification
- [x] `dotnet test MatchPredictor.Tests.Unit` (613/613 passed)
- [x] `dotnet test MatchPredictor.Tests.Integration` (74/74 affected integration tests passed)
- [ ] Verify EF Core migration applies cleanly and commit/push to `ai-plan`
- [ ] Post-deploy Neon verification of cold pockets, calibration profiles, backtest summary, and shadow evaluations
