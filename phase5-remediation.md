# Phase 5 Remediation & Hardening Plan

## Goal
Fix all bugs, weak tests, duplicated rules, observability gaps, and build/verification omissions identified in the post-Phase 5 audit of MatchPredictor's self-awareness pipeline.

**Project Type:** WEB / BACKEND (.NET 10 Razor Pages + EF Core + PostgreSQL + Hangfire)

## Tasks
- [x] **Task 1 (P0):** Make `LineupAvailabilityService.ProcessUpcomingConfirmedLineupsAsync` idempotent (`appliedLineupSnapshotId` + always compute from `preLineup*` baseline) to fix 5x shift stacking from the 15-minute Hangfire job (`HangfireRecurringJobs.cs:245`). → **Verify:** Integration test runs 3x with same snapshot (zero drift) and 4th time with newer snapshot (recalculates from pre-lineup baseline).
- [x] **Task 2 (P1):** Extract `LineupThrottlePolicy.Evaluate(BiasSliceReport?)` in `MatchPredictor.Domain/Helpers/LineupThrottlePolicy.cs` and use it in both `LineupAvailabilityService.cs` and `Analytics.cshtml`. → **Verify:** Unit boundary tests + `WebApplicationFactorySmokeTests`.
- [x] **Task 3 (P1):** Add deterministic auto-unblock guardrail in `PredictionRiskAuditorService.ApplyAndLogAuditResults` when 30d `Blocked` slice has `SampleCount >= 20` and `HitRate > 0.65` (forces `RecommendPublish = true`, appends `auditor_auto_unblocked`). → **Verify:** Unit tests for over-aggressive vs well-calibrated blocked slices.
- [x] **Task 4 (P1):** Strengthen weak tests: paired control (with vs without degrading odds) in `ThresholdTuningServiceTests`, and concrete fallback weight equality assertions in `EnsembleWeightTuningServiceTests`. → **Verify:** Both tests pass and fail when their respective guards are inverted.
- [x] **Task 5 (P1):** Audit `LeagueEfficiencyTierClassifier` against real distinct `League` values from Neon `Production` (`br-cool-snow-axdo2rd8`), add `FormD` diacritic normalization + tests for all observed production league names, and surface 30d tier counts in Diagnostics. → **Verify:** Unit tests covering observed production league names + Diagnostics render test.
- [x] **Task 6 (P2):** Add Pipeline Layer Brier Progression (`Raw Blend → Corrected → Calibrated → Post-Lineup`) and League Efficiency Tier Coverage in `ErrorAttributionService.GetSelfAwarenessSummaryAsync` + Diagnostics UI, plus captured 30-day live Neon baseline metrics. → **Verify:** Integration test + Diagnostics render assertion.
- [x] **Task 7 (P2):** Resolve `MSB3277` EF Core Relational (`10.0.0` vs `10.0.3`) build warning in `MatchPredictor.Infrastructure.csproj` and verify idempotent SQL script for `AddLeagueTierToEnsembleAndShrinkageProfiles`. → **Verify:** Zero `MSB3277` warnings on `dotnet build` + clean `dotnet ef migrations script --idempotent`.
- [x] **Task 8 (Phase X):** Run `python3 .agent/scripts/checklist.py .`, `dotnet ef migrations script --idempotent`, `dotnet test MatchPredictor.Tests.Unit`, and `dotnet test MatchPredictor.Tests.Integration` sequentially; commit and push to `origin/ai-plan`. → **Verify:** All checks and tests green, clean git push.

## Done When
- [x] All 8 tasks checked off, `checklist.py` passes, unit + integration suites pass with 0 failures, and changes are pushed to `origin/ai-plan`.

## ✅ PHASE X COMPLETE
- Checklist (`checklist.py`): ✅ 6/6 Passed (Security, Lint, Schema, Test Runner, UX, SEO)
- Migration SQL (`--idempotent`): ✅ Verified clean PostgreSQL transaction
- Build (`MSB3277`): ✅ Zero EF Core Relational version-conflict warnings
- Unit Tests: ✅ 573/573 Passed
- Integration Tests: ✅ 575/575 Passed
- Date: 2026-12-10
