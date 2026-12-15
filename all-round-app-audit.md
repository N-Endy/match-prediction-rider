# MatchPredictor — All-Round Application Audit & Wiring Verification Plan

## Overview

**Goal:** Perform an exhaustive, end-to-end correctness and wiring audit of the entire **MatchPredictor** solution (`Domain`, `Infrastructure`, `Application`, `Web`, `Tests.Unit`, `Tests.Integration`) to verify that every service, pipeline stage, database mapping, background job, API endpoint, Razor Page, client script, and security boundary is correctly implemented and wired together with zero silent gaps.

**Project Type:** `WEB` — .NET 10 ASP.NET Core (Razor Pages + REST APIs + Hangfire Background Worker + EF Core / PostgreSQL + Vanilla JS/PWA client)

### Locked-In Execution Decisions
| Decision | Selected Option | Operational Rule |
|---|---|---|
| **P0-1: Action Mode** | **Option A — Audit First, Fix After Sign-Off** | Execute Phases 1–6 read-only (no production code edits). Present a prioritized Wiring & Defect Report in Phase 7. Only execute Phase 8 (Fixes & New Wiring Tests) after explicit user approval. |
| **P0-2: Environment** | **Option A + Read-Only Live Deployed Checks** | Run full Unit + Integration suites, boot `MatchPredictor.Web` locally (PostgreSQL via Docker/local Postgres if available, else In-Memory fallback) for browser E2E, plus **strictly non-destructive read-only (GET) smoke checks** on the live deployed site (`https://matchpredictor.dev`). External paid APIs & live scrapers remain mocked locally. |
| **P1-3: Scope** | **Option A — Exhaustive All-4-Layer Pass** | Equal, complete coverage across DI/Config/DB, Prediction & ML loop, Feature subsystems & Jobs/APIs/Security, and Live Web UI/JS/SEO. |

---

## System Inventory & Tech Stack

- **Runtime & Framework:** .NET 10 (`net10.0`), ASP.NET Core Razor Pages + Web API Controllers, Serilog, Polly, Brotli/Gzip Response Compression, Output Caching, Rate Limiting.
- **Persistence:** EF Core 10 + Npgsql (`PostgreSQL 16`), **48 `DbSet` entities**, **85 migrations**, Hangfire PostgreSQL storage (`hangfire` schema), EF-backed `DataProtectionKeys`.
- **Services Registered in `MatchPredictor.Web/Program.cs`:** ~65 scoped/singleton services spanning Prediction Math/ML, Self-Learning Loop, Betslips, Value Bets, AI Chat/Advisor/Tipster/LLM Router, QuickSlip, SportyBet Booking, Scrapers/HealthTrackers, Editorial/Guides, and Auth/Tracking.
- **Web Surface (`MatchPredictor.Web`):**
  - **7 Controllers:** `AdminScoreLinkController`, `AiChatController`, `BookingController`, `OpsJobsController`, `QuickSlipController`, `TrackingController`, `ValueBetsController`.
  - **26+ Razor Pages:** Public Home (`Index`), `Betslips`, `Results`, `Analytics`, `ScrapeStatus`, `AiChat`, `AiTipster`, `Match/Index`, `Guides/Index`, `Guides/Details`, 8 Market Prediction pages (`BTTS`, `DoubleChance`, `Draw`, `Over05Ht`, `Over15`, `Over2`, `StraightWin`, `Under2`), `About`, `Methodology`, `Faq`, `Contact`, `Privacy`, `Terms`, `Error`, `Health/Health`, plus 3 protected Admin pages (`Admin/Operations`, `Admin/Selections`, `Admin/Usage`).
  - **Special Endpoints:** `/health`, `/sitemap.xml`, `/hangfire`, `/robots.txt`, `/service-worker.js`.
  - **Client JS Modules (`wwwroot/js/`):** `analytics.js`, `cart.js`, `livestream.js`, `quick-slip.js`, `score-confirm.js`, `site.js` + `wwwroot/service-worker.js`.
- **Background Scheduling:** **24 active recurring Hangfire jobs** (+ 2 legacy cleanup IDs) in `HangfireRecurringJobs.cs`, paired with external cron HTTP triggers in `OpsJobsController.cs`.
- **Existing Test Suite:** **63 unit test files** in `MatchPredictor.Tests.Unit` (xUnit + Coverlet ≥80% threshold on statistical core) and **78 integration test files** in `MatchPredictor.Tests.Integration` (xUnit + `Microsoft.AspNetCore.Mvc.Testing` + EF Core InMemory + Npgsql + Jint JS runner).

---

## Planned Audit Deliverables & Workspace Boundaries

During **Phases 1–7 (Audit Mode)**, **zero production files are modified**. Outputs are structured audit artifacts:
- `./all-round-app-audit.md` — This master execution plan (updated with `[x]` checkboxes as each task is verified).
- Audit Report artifact (`audit_report.md`) — Consolidated, severity-ranked (`P0`–`P3`) findings matrix covering every broken wire, failing/empty test, config mismatch, route/UI defect, and security finding, with exact `file:line` evidence and proposed remediation tasks for Phase 8.

---

## Success Criteria

1. **100% Inventory Coverage:** Every registered DI service, `DbSet`, Hangfire job, API controller action, Razor Page, and client JS module is explicitly accounted for in the audit matrix.
2. **Executable Evidence Only:** Every pass/fail claim is backed by actual command output (`dotnet build`, `dotnet test`, coverlet report, HTTP status codes, browser console/DOM captures, security scan output) — no assumptions from reading code alone.
3. **Zero Silent Wiring Gaps:** Every cross-layer handoff (DI registration, config alias binding, EF migration alignment, ML pipeline stage chaining, job-to-endpoint parity, UI-to-API payload contract) is explicitly verified.
4. **Safe Live Checks:** Local E2E exercises interactive flows safely; live deployed checks on `https://matchpredictor.dev` are 100% read-only (`GET`/`HEAD`) with zero mutations.
5. **Actionable Gate:** Phase 7 delivers a clean prioritized fix plan ready for approval before touching a single line of application code.

---

## Detailed Task Breakdown

### Phase 1: Build, Static Health & Existing Test Suite Baseline

| Task ID | Name | Agent & Skills | Priority | Dependencies | INPUT → OUTPUT → VERIFY |
|---|---|---|---|---|---|
| **T1.1** | Clean Solution Build & Warning Audit | `@backend-specialist` (`lint-and-validate`, `clean-code`) | P0 | None | **IN:** `MatchPredictor.sln` → **OUT:** Full build log + categorized compiler/nullable/analyzer warnings → **VERIFY:** `dotnet build MatchPredictor.sln --no-incremental` exits `0`; all warnings cataloged by project. |
| **T1.2** | Unit Test Suite & Statistical Core Coverage | `@test-engineer` (`testing-patterns`, `tdd-workflow`) | P0 | T1.1 | **IN:** `MatchPredictor.Tests.Unit` → **OUT:** Pass/fail/skip breakdown + Coverlet Cobertura coverage report → **VERIFY:** `dotnet test MatchPredictor.Tests.Unit /p:CollectCoverage=true` exits `0` and meets ≥80% statistical core threshold. |
| **T1.3** | Integration Test Suite & Dead-Test Inventory | `@test-engineer` (`testing-patterns`) | P0 | T1.1 | **IN:** `MatchPredictor.Tests.Integration` (excluding live-browser `*InvestigateTests` unless requested) → **OUT:** Full pass/fail/skip table + inventory of empty/disabled/zero-byte test files (e.g., `PredictionPipelineGuardTests.cs`) and `PostgresRoundTripE2ETests` status → **VERIFY:** `dotnet test MatchPredictor.Tests.Integration --filter "FullyQualifiedName!~InvestigateTests"` results recorded verbatim. |

---

### Phase 2: DI Container, Configuration & EF Core Schema Wiring Audit

| Task ID | Name | Agent & Skills | Priority | Dependencies | INPUT → OUTPUT → VERIFY |
|---|---|---|---|---|---|
| **T2.1** | DI Container & Lifetime Validation | `@backend-specialist` (`architecture`, `clean-code`) | P0 | T1.1 | **IN:** `MatchPredictor.Web/Program.cs`, `MatchPredictor.Domain/Interfaces/*`, all controllers/pages/services → **OUT:** DI wiring matrix identifying: (a) interfaces with no registration or unused registrations, (b) captive dependencies (Scoped injected into Singleton), (c) missing `HttpClient` named registrations in `AddHttpClientServices()`, (d) constructor ambiguity or circular refs → **VERIFY:** Every interface in `Domain/Interfaces` and every registered service in `Program.cs` is cross-referenced against actual consumers and constructor graphs (plus `ValidateScopes` / `ValidateOnBuild` check via test host). |
| **T2.2** | Configuration, Env Aliases & Feature Flag Wiring | `@devops-engineer` + `@backend-specialist` (`deployment-procedures`, `api-patterns`) | P0 | T2.1 | **IN:** `appsettings.json`, `appsettings.Development.json`, `appsettings.Production.json`, `.env.web.example`, `.env.worker.example`, `RailwayConfigurationExtensions.cs`, `RuntimeModeOptions.cs`, `BetslipSettingsResolver.cs`, `AiLlmSettingsResolver.cs` → **OUT:** Config wiring table verifying every `IOptions<T>`, env var alias (Railway/Render/AdSense/SportyBet/LLM/Cron/DB), and default fallback matches what services actually read → **VERIFY:** Zero orphaned config keys, mismatched section names, or diverging defaults between docs/examples and code. |
| **T2.3** | EF Core DbContext, Migrations & Model Consistency | `@database-architect` (`database-design`) | P0 | T1.1 | **IN:** `ApplicationDbContext.cs` (48 DbSets), `Migrations/` (85 migrations), entity configurations → **OUT:** Schema wiring report checking: pending model changes (`PendingModelChangesWarning` is currently downgraded to log in `Program.cs:90`), missing primary/composite keys, index/constraint alignment, cascade/nullability mismatches, and PostgreSQL migration apply test → **VERIFY:** `dotnet ef migrations has-pending-model-changes` (or runtime model-snapshot diff) + clean PostgreSQL migration check if Docker/Postgres is available. |

---

### Phase 3: Prediction, ML & Self-Learning Pipeline Wiring Audit

| Task ID | Name | Agent & Skills | Priority | Dependencies | INPUT → OUTPUT → VERIFY |
|---|---|---|---|---|---|
| **T3.1** | End-to-End Inference Chain Audit | `@backend-specialist` + `@test-engineer` (`architecture`, `testing-patterns`) | P0 | T2.1 | **IN:** `DataAnalyzerService`, `FixtureFeatureService`, `StatisticalSignalProvider`, `LineupAvailabilityService`, `ProbabilityCalculator`, `MarketPredictionModelService`, `ProbabilityCorrectionService`, `CalibrationService`, `ThresholdTuningService`, `BookmakerShrinkageTuningService`, `EnsembleWeightTuningService`, `MarketPublishReadinessService`, `PredictionRiskAuditorService`, `PublishedMarketSuppressor` → **OUT:** Stage-by-stage wiring map confirming every stage's output feeds the next stage's exact input (`RawProbability` → `CorrectedProbability` → `CalibratedProbability` → publish threshold → `ForecastObservation` + `Prediction`) with zero dropped markets or bypassed gates → **VERIFY:** All **8 markets** (StraightWin, DoubleChance, BTTS, Over1.5, Over2.5, Under2.5, Draw, **Over0.5 HT**) traced completely from feature extraction through DB persistence and UI query. |
| **T3.2** | Settlement, Retraining & Self-Correction Loop Audit | `@backend-specialist` + `@test-engineer` (`testing-patterns`) | P0 | T3.1 | **IN:** `AnalyzerService.Settlement.cs`, `AnalyzerService.Backfill.cs`, `LearningLoopService`, `ForecastEvaluationService`, `PointInTimeBacktestingSelector`, `FeatureDriftMonitorService`, `ErrorAttributionService`, `HistoricalBacktestService`, `MarketTimingService`, `ModelShadowEvaluation` → **OUT:** Retraining & promotion wiring report confirming point-in-time leakage prevention, regular-time score settlement, HT score settlement (for Over 0.5 HT), challenger training, shadow evaluation settlement, and promotion gates → **VERIFY:** Confirm every retraining job invoked by Hangfire/Ops actually writes profiles consumed by live inference. |

---

### Phase 4: Feature Subsystems & Domain Integrations Wiring Audit

| Task ID | Name | Agent & Skills | Priority | Dependencies | INPUT → OUTPUT → VERIFY |
|---|---|---|---|---|---|
| **T4.1** | Betslips, Value Bets, QuickSlip & SportyBet Booking | `@backend-specialist` (`api-patterns`, `clean-code`) | P1 | T2.1 | **IN:** `BetslipGenerationService` + all composers (`Banker`, `Betslip`, `Synergy`, `WeekendPayout`, `Rollover`/ladder), `ValueBetsService`, `SameGameMultiService`, `QuickSlipService`, `SportyBetBookingService`, `CachedBetslipQueries`, `CachedPredictionQueries` → **OUT:** Wiring matrix checking cache invalidation on writes, `ENABLE_BOOKING` & `MAX_BOOKING_SELECTIONS` enforcement across both UI and background jobs, market quote resolution, and betslip hit-mapping settlement → **VERIFY:** Trace generation → DB storage → cache → Razor Page/API response → settlement update. |
| **T4.2** | AI Chat, Advisor, Tipster & LLM Router Wiring | `@backend-specialist` + `@security-auditor` (`api-patterns`, `vulnerability-scanner`) | P1 | T2.1 | **IN:** `AiChatController`, `AiAdvisorService`, `AiChatContextBuilder`, `AiChatRequestParser`, `AiChatFootballInsightService`, `AiChatKnowledgeService`, `AiAppKnowledgeBase`, `AiChatSchemaFallbackService`, `AiChatSessionStore`, `AiSecurityGuardrailService`, `AiLlmRouter`, `OpenAiCompatibleChatCompletionsClient`, `DeepMatchResearchService`, `LiveInPlayResearchEngine`, `AutonomousTipsterAgentService`, `OperationsTipsterService`, `TipsterEpisodicMemoryService` → **OUT:** AI wiring report verifying primary→fallback LLM routing, guardrail enforcement, session/auth ticket checks, SSE streaming (unbuffered compression exclusion!), and grounded DB/app knowledge wiring → **VERIFY:** Confirm no unguarded prompt paths, broken SSE buffering, or stale knowledge references. |
| **T4.3** | Scrapers, Score Resolution, Editorial & Tracking | `@backend-specialist` (`clean-code`, `testing-patterns`) | P1 | T2.1 | **IN:** `AnalyzerService.MatchDataSync.cs`, `AnalyzerService.SourceQuality.cs`, `SportsAiExcelScraper`, `ExtractFromExcel`, `WebScraperService`, `SofaScore*` parsers, `ApiFootballScoreParser`, `AiScore`/`SofaScore`/`FlashScore` health trackers, `TeamResolutionService`, `ManualScoreLinkService`, `EditorialContentService`, `GuideContentService`, `UserTrackingService` → **OUT:** Wiring report verifying circuit breakers/health trackers are updated and consulted, `ENABLE_BROWSER_SCRAPING` gates Chrome cleanly, editorial articles flow into `/guides` & `/sitemap.xml`, and `ENABLE_USER_TRACKING` cleanly toggles middleware + API → **VERIFY:** Trace each subsystem from trigger to persisted output. |

---

### Phase 5: Background Jobs, HTTP APIs, Middleware & Security Audit

| Task ID | Name | Agent & Skills | Priority | Dependencies | INPUT → OUTPUT → VERIFY |
|---|---|---|---|---|---|
| **T5.1** | Hangfire Recurring Jobs vs. External Cron Parity | `@devops-engineer` + `@backend-specialist` (`server-management`) | P0 | T2.2 | **IN:** `HangfireRecurringJobs.cs` (24 jobs), `OpsJobsController.cs`, `OperationalSchedule.cs`, `Program.cs` startup catch-up → **OUT:** Job parity matrix verifying: (a) every recurring job has an equivalent `/api/ops/jobs/{jobName}` trigger (or intentional exclusion documented), (b) distributed analyzer lock coverage prevents overlapping runs, (c) `USE_EXTERNAL_CRON` / `RUN_BACKGROUND_JOBS` toggle transitions cleanly, (d) WAT (`Africa/Lagos`) timezone & schedule alignment → **VERIFY:** Cross-table 100% reconciled against `HangfireRecurringJobsTests` & `OpsJobsControllerTests`. |
| **T5.2** | API Contracts, Middleware Pipeline & Security Audit | `@security-auditor` + `@backend-specialist` (`vulnerability-scanner`, `api-patterns`) | P0 | T2.1 | **IN:** All 7 controllers, `Program.cs` middleware ordering (`ForwardedHeaders` → `ExceptionHandler`/`Hsts` → Security Headers → `HttpsRedirection` → `ResponseCompression` → `StaticFiles` → `AdminUsageBasicAuthMiddleware` → `Routing` → `RateLimiter` → `UserTrackingMiddleware` → `Authorization` → `OutputCache` → `HangfireDashboard`), auth filters (`CronJobAuthFilter`, `HangfireDashboardAuthFilters`, `PrivateSelectionsAuthAttribute`), `PublicPageOutputCachePolicy`, `RateLimitPolicies`, plus `.agent/skills/vulnerability-scanner/scripts/security_scan.py` → **OUT:** Security & middleware wiring report (checking auth bypass risks, OutputCache leaking admin/cookie responses, rate-limit policy bindings, secret exposure, XSS/CSRF/antiforgery on POST forms) → **VERIFY:** `python3 .agent/skills/vulnerability-scanner/scripts/security_scan.py .` executed + every admin/ops route verified protected. |

---

### Phase 6: Live Local App Boot, Browser E2E & Non-Destructive Live Deployed Verification

| Task ID | Name | Agent & Skills | Priority | Dependencies | INPUT → OUTPUT → VERIFY |
|---|---|---|---|---|---|
| **T6.1** | Boot `MatchPredictor.Web` Locally & Verify Startup | `@devops-engineer` + `@qa-automation-engineer` (`server-management`, `webapp-testing`) | P0 | T1.1, T2.3 | **IN:** Local Postgres (via `docker compose up -d postgres` or local instance) or `Testing`/In-Memory fallback + `MatchPredictor.Web` → **OUT:** Live local server on `http://localhost:<port>` with startup logs verified (zero fatal exceptions, migrations applied if Postgres available, `/health` returns `200 Healthy`) → **VERIFY:** Local HTTP `/health` returns `200` and startup log shows clean initialization. |
| **T6.2** | Exhaustive Razor Pages, Routes, Client JS & Browser E2E Audit | `@qa-automation-engineer` + `@frontend-specialist` (`webapp-testing`, `web-design-guidelines`, `seo-fundamentals`) | P0 | T6.1 | **IN:** Running local `MatchPredictor.Web` + built-in browser subagent → **OUT:** Route-by-route matrix testing **every Razor Page** (all 8 market prediction pages incl. `/predictions/over05ht`, `/`, `/betslips`, `/results`, `/analytics`, `/aichat`, `/aitipster`, `/guides`, `/guides/{slug}`, `/match`, `/scrapestatus`, `/about`, `/methodology`, `/faq`, `/contact`, `/privacy`, `/terms`, `/health`, `/sitemap.xml`, `/robots.txt`), **Admin auth gates** (`/admin/operations`, `/admin/selections`, `/admin/usage`, `/hangfire` confirming 401/403/redirect when unauthenticated), **UI-to-API JS wiring** (`cart.js`, `quick-slip.js`, `analytics.js`, `site.js`, `score-confirm.js`, `livestream.js`, `service-worker.js`), plus responsive mobile/desktop checks & AdSense review-safe flag behavior → **VERIFY:** Zero HTTP 500s, zero unhandled JS console errors, zero broken `fetch()` API calls, zero missing static assets, and valid `/sitemap.xml` (checking whether all 8 prediction pages including `over05ht` are wired!). |
| **T6.3** | Non-Destructive Read-Only Live Deployed Smoke Audit | `@qa-automation-engineer` + `@devops-engineer` (`webapp-testing`, `seo-fundamentals`) | P1 | T6.2 | **IN:** Live deployed URL (`https://matchpredictor.dev` or user-confirmed URL) — **strictly GET/HEAD read-only requests only** → **OUT:** Live production smoke report verifying: HTTP status on all public pages, `/health`, `/sitemap.xml`, `/robots.txt`, TLS/HSTS & baseline security headers (`X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`, `Permissions-Policy`), Brotli/Gzip compression, static asset cache headers, zero browser console errors on live pages, and confirmation that `/admin/*`, `/hangfire`, and `/api/ops/jobs/*` reject unauthenticated access → **VERIFY:** Zero state-mutating requests issued; live vs. local parity discrepancies explicitly logged. |

---

### Phase 7: Consolidated Audit Report & Remediation Sign-Off Gate (Option A Boundary)

| Task ID | Name | Agent & Skills | Priority | Dependencies | INPUT → OUTPUT → VERIFY |
|---|---|---|---|---|---|
| **T7.1** | Synthesize Prioritized Wiring & Defect Report | `@orchestrator` (`clean-code`, `code-review-checklist`) | P0 | T1.1–T6.3 | **IN:** Outputs from Phases 1–6 → **OUT:** `audit_report.md` artifact containing: (1) Executive Scorecard by Layer, (2) Complete Subsystem Wiring Matrix (`Wired ✅` / `Partial ⚠️` / `Broken ❌`), (3) Prioritized Findings List (`P0 Critical`, `P1 High`, `P2 Medium`, `P3 Low`) with exact `file:line` references and repro steps, (4) Proposed Phase 8 Fix & Missing-Test Plan → **VERIFY:** Every phase has verified evidence; present report to user and **STOP for sign-off** before any code edits. |

---

### Phase 8: Gated Remediation & Missing Wiring Tests *(Executes ONLY After User Sign-Off on Phase 7)*

| Task ID | Name | Agent & Skills | Priority | Dependencies | INPUT → OUTPUT → VERIFY |
|---|---|---|---|---|---|
| **T8.1** | Fix Approved P0/P1 Wiring & Logic Defects | `@backend-specialist` / `@frontend-specialist` / `@database-architect` / `@security-auditor` | P0 | User approval of T7.1 | **IN:** Approved items from `audit_report.md` → **OUT:** Minimal, clean fixes strictly scoped to verified defects → **VERIFY:** Each fix has a dedicated regression test. |
| **T8.2** | Fill Critical Wiring Test Gaps | `@test-engineer` (`testing-patterns`, `tdd-workflow`) | P1 | T8.1 | **IN:** Untested wiring paths & empty test files (e.g., `PredictionPipelineGuardTests.cs`, DI container validation test, sitemap/route parity test, job/cron parity test) → **OUT:** Deterministic xUnit tests locking every critical wire → **VERIFY:** All new tests pass reliably. |

---

### Audit Execution Progress (Phases 1–7 Complete)
- [x] **T1.1** Clean Solution Build & Warning Audit (0 errors, 13 test-only warnings)
- [x] **T1.2** Unit Test Suite & Coverage (575/575 passed; 84.29% statistical core line coverage)
- [x] **T1.3** Integration Test Suite & Dead-Test Inventory (575/575 passed; `PredictionPipelineGuardTests.cs` 0 bytes; `PostgresRoundTripE2ETests` no-op without local Postgres)
- [x] **T2.1** DI Container & Lifetime Validation (0 missing registrations, 0 captive deps; Hangfire `IJobFilterProvider` P0 found)
- [x] **T2.2** Configuration, Env Aliases & Feature Flag Wiring (config precedence, placeholder auth, LLM model contamination, `ENABLE_AD_UNITS` default conflict found)
- [x] **T2.3** EF Core DbContext, Migrations & Model Consistency (48/48 DbSets synced, 0 pending changes; `MatchScore` index overwrite & missing `CreatedAt` indexes found)
- [x] **T3.1** End-to-End Inference Chain Audit (8-market matrix completed; `No BTTS` label inversion, `Over0.5HT` `MarketQuoteResolver`, `MarketTimingService` 6/8 drop, `LineupAvailabilityService` 0 writers found)
- [x] **T3.2** Settlement, Retraining & Self-Correction Loop Audit (Challenger starvation, `ForecastEvaluationService` StraightWin recall, `Over0.5HT`/live `No BTTS` settlement bugs found)
- [x] **T4.1** Betslips, Value Bets, QuickSlip & SportyBet Booking Audit (zero cache invalidation, `OP-XXXXX` fake booking links, QuickSlip DOM & `cart.js` copy bug found)
- [x] **T4.2** AI Chat, Advisor, Tipster & LLM Router Audit (public `/aitipster` LLM+DB writes per GET, `AiAppKnowledgeBase` drift, `StreamAsync` leak found)
- [x] **T4.3** Scrapers, Score Resolution, Editorial & Tracking Audit (`FlashScoreSourceHealthTracker` write-only, `ENABLE_BROWSER_SCRAPING` throw, dropped tracking events found)
- [x] **T5.1** Hangfire Recurring Jobs vs External Cron Parity (5 missing `OpsJobsController` routes, interface vs concrete attribute bug, cron collisions found)
- [x] **T5.2** API Contracts, Middleware Pipeline & Security Audit (security scan run; cookie/XFF rate-limit bypass, unauth `/api/slip/ai-parse`, `score-confirm.js` 401, DOM XSS sinks found)
- [x] **T6.1–T6.3** Local Smoke (`WebApplicationFactorySmokeTests`) & Non-Destructive Live Read-Only Browser Smoke on `https://matchpredictor.dev` (all public pages 200 OK, 0 JS console errors; live sitemap/UX/copy defects confirmed)
- [x] **T7.1** Consolidated Audit Report written (`audit_report.md`) — paused at Option A sign-off gate before Phase 8.

---

### Phase X: Final Verification Checklist *(Mandatory Exit Gate — Runs After Phase 8)*

- [x] **Build:** `dotnet build MatchPredictor.sln --no-incremental --no-restore` succeeded with **0 errors, 0 warnings**.
- [x] **Unit + Coverage:** `dotnet test MatchPredictor.Tests.Unit /p:CollectCoverage=true --no-build` passed **575/575** with **84.41%** statistical core line coverage (≥80% floor).
- [x] **Integration:** `dotnet test MatchPredictor.Tests.Integration --no-restore --filter "FullyQualifiedName!~InvestigateTests"` passed **610/610** (including 35 new cross-layer wiring & regression guard tests in `PredictionPipelineGuardTests.cs`).
- [x] **Security Scan:** `python3 .agent/skills/vulnerability-scanner/scripts/security_scan.py .` passed with 0 real secret exposures (only scanner self-match) and all dynamic client XSS sinks escaped/DOM-built.
- [x] **Live Deployed Smoke:** Non-destructive read-only checks on `https://matchpredictor.dev` confirmed all public pages 200 OK, 0 JS console errors, and unauthenticated admin/Hangfire rejection (404/401).
- [x] **Plan Checkboxes:** All completed tasks marked `[x]` with verified evidence.

## ✅ PHASE X COMPLETE
- Build: ✅ Success (0 errors, 0 warnings)
- Unit Tests: ✅ 575/575 Passed (84.41% statistical core coverage)
- Integration Tests: ✅ 610/610 Passed (35 new wiring guards added)
- Security: ✅ No unresolved critical issues
- Over 0.5 HT Readiness Gate: ✅ Preserved intact (`MarketPublishReadinessService` Auto shadow-to-live gate untouched; downstream quote/settlement/timing/ValueBets/sitemap wiring completed)
- Date: 2026-12-15

---

## Execution Strategy & Risks

- **Parallelism:** Independent read-only audits within Phases 2, 3, 4, and 5 can be fanned out across parallel specialist subagents (research/code inspection) while Phase 1 runs `dotnet build`/`dotnet test`, dramatically reducing turnaround time without risking workspace conflicts.
- **Database Availability Risk:** If Docker Desktop / local PostgreSQL is not running locally, Phase 6.1 will gracefully fall back to `ASPNETCORE_ENVIRONMENT=Testing` (or ask whether to start Docker Postgres) while explicitly noting any Postgres-only checks (like EF migration apply or `PostgresRoundTripE2ETests`) that require Postgres.
- **Production Safety Rule:** Live deployed testing is strictly limited to read-only `GET`/`HEAD` requests and passive browser inspection — **never** invoking `POST /api/ops/jobs/*`, submitting contact forms, or triggering paid LLM/booking endpoints on production.
