# Live Tracker, In-Play Model & Source-vs-App Comparison

> **Status:** PHASES 0–4 & 6 IMPLEMENTED — Phase 5 (optional SportyBet live odds) awaits manual discovery spike S2
> **Owner agents:** `backend-specialist` (data, jobs, model), `frontend-specialist` (admin pages), `test-engineer` (verification)
> **Visibility:** PRIVATE ONLY (passkey-gated `/Admin/*`, `noindex`). Public release is a separate, later decision (Phase 7).
> **Cost constraint:** Free data sources only. No paid APIs. Minimal extra Railway CPU / RAM / DB / egress.

---

## 0. Goal

1. **Source vs App comparison**: for every match, show the source's (sports-ai.dev) initial prediction next to the app's own final prediction, highlight any disagreement, and keep an honest scoreboard of who was right.
2. **Live tracker**: track the app's published picks during the match (score, minute, pick status).
3. **In-play model**: compute honest live probabilities from the pre-match model plus the live game state. Run it in **shadow** (logged and settled, not shown as picks) until it proves calibrated.
4. **Live SportyBet odds (optional, last)**: attach live prices to in-play picks where SportyBet allows it, with a hard stop if access is refused.

---

## 1. Decisions Log

| # | Decision | Rationale |
|---|---|---|
| D1 | **Source pick** = what the raw sports-ai.dev Excel probabilities imply, using `MatchData.TryGetNormalizedOneX2 / TryGetNormalizedOver25Pair / TryGetNormalizedBttsPair`. | This is the "initial full list" before any app processing. It is not the `ProbabilityCalculator`-shaped signal, which is already partly ours. |
| D2 | **App pick** = argmax of the final `CalibratedProbability` (post-correction, calibration, shrinkage and simplex normalization) from `forecastCandidates` within the same market group. | This is the app's best-informed probability per outcome. |
| D3 | Compare three **market groups**: `Result` (H/D/A), `Goals25` (Over/Under 2.5), `Btts` (Yes/No). | These are the markets the source covers natively. O1.5, DC and HT are derived and mostly always "yes", so a comparison there adds noise. |
| D4 | Show **every match** with the source prediction, highlight disagreements, and offer a "Disagreements only" filter toggle. | User requirement. |
| D5 | Comparison rows are **upserted until kickoff, then frozen**. | Regenerated revisions can't rewrite history. One row per fixture × group keeps the DB small. |
| D6 | Live polling runs in an **in-process `BackgroundService` on the worker**, not as a per-minute Hangfire job. | Per-minute Hangfire jobs write about 1,440 job and state rows per day to Postgres. A `PeriodicTimer` loop costs nothing when idle. |
| D7 | The poller is **window-gated**: it only runs while a tracked fixture is in `[kickoff − 5m, kickoff + 135m]`, and otherwise sleeps until the next window. | No outbound traffic when idle, so Railway app-sleeping still works and CPU stays near zero. |
| D8 | Live score source = **LiveScore public JSON** (already used as a fallback in `WebScraperService.FetchFromLiveScoreAsync`). One request returns all matches. | Free, and costs 1 request per minute regardless of how many matches are tracked. |
| D9 | Live state is **persisted to DB on change only**, and the admin page reads from the DB. | Web and worker can be separate processes (Render/Railway split), so in-memory state on the worker isn't visible to web. |
| D10 | The in-play model is a **time-decayed bivariate Poisson** seeded from pre-match goal expectations (λ_home, λ_away) implied by the app's own final probabilities. | Reuses existing math, needs no extra data, and is testable and explainable. |
| D11 | In-play output stays **shadow-only** until a per-market promotion gate passes (§6.6). | Avoids repeating the hardcoded-confidence problem in `LiveInPlayResearchEngine`. |
| D12 | Live SportyBet odds are **optional and gated behind a discovery spike** that shares the existing 19411 rate-limit cooldown, with a **hard stop on block / anti-bot / geo-restriction**. | `SportyBetBookingService` already notes that SportyBet rejects a second consecutive page from datacenter IPs. Live access from Railway may be impossible, so the model must work without odds. We never work around a block. |
| D13 | Admin page refresh uses **plain `fetch` polling every 30–60s** (no SignalR / WebSockets). | No persistent connections, no extra RAM, and only one user. |
| D14 | All new features sit behind env flags. Source comparison defaults **on**; everything live defaults **off**. | Safe deploys, with instant kill switches. |

---

## 2. Architecture Overview

```mermaid
flowchart TD
    subgraph Existing["Existing nightly/daily pipeline"]
        EX["sports-ai.dev Excel → MatchData"] --> GEN["AnalyzerService.GeneratePredictionsAsync"]
        GEN --> FC["forecastCandidates (calibrated)"]
        GEN --> PUB["Published Predictions"]
        SET["RunScoreUpdaterAsync (settlement)"]
    end

    subgraph F2["Feature 2 — Source vs App"]
        FC --> CAP["SourceComparisonService.CaptureAsync"]
        EX --> CAP
        CAP --> SCT[("SourceComparisons")]
        SET --> SCS["SourceComparisonService.SettlePendingAsync"]
        SCS --> SCT
        SCT --> P2["/Admin/SourceComparison"]
    end

    subgraph F1["Feature 1 — Live"]
        PUB --> POL["LiveMatchPollingService (BackgroundService, worker only)"]
        LS["LiveScore public JSON (1 req/min, window-gated)"] --> POL
        POL --> LMT[("LiveMatchTracks")]
        POL --> IPM["InPlayProbabilityModel (pure)"]
        IPM --> LMS[("LiveModelSamples (shadow calibration data)")]
        IPM --> LRS["LiveRecommendationService"]
        LRS --> LR[("LiveRecommendations")]
        SBL["SportyBet live odds (optional, gated)"] -.-> LRS
        SBL -.-> LOS[("LiveOddsSnapshots")]
        LMT --> P1["/Admin/Live"]
        LR --> P1
        LMS --> P1
    end
```

---

## 3. Railway Cost Budget (hard limits)

| Resource | Budget | How it's achieved |
|---|---|---|
| **CPU** | < 2% average on the worker | Poller idle outside match windows; one JSON parse per minute in windows; the in-play model is cheap Poisson math, about 121 cells × ~10 markets per match per evaluation. |
| **RAM** | < 30 MB extra | No Selenium, no SignalR, no caches beyond the current tracked set (≤ 60 matches). |
| **DB writes** | < 5k rows/day total | Comparison rows: ~3 per fixture (upserts). Live tracks: 1 row per tracked match, updated only on change. Samples: every 15 min per match per market. Odds: on change only. |
| **DB storage** | < 100 MB after 1 year | Retention: samples 120d, odds 14d, comparisons 365d, live tracks/recs 365d. |
| **Network (egress)** | Negligible (ingress is free on Railway) | 1 LiveScore request per minute only during windows. Prefer the small live-only endpoint if the spike confirms it. |
| **Hangfire** | **0 new recurring jobs** | Settlement and retention piggyback on the existing `score-update-job` and `cleanup-old-predictions`. The poller is a hosted service. |
| **Paid APIs** | **None** | LiveScore public feed, existing SofaScore fallback, SportyBet web API (optional). |

---

## 4. Configuration Flags

Add to [ServiceExtension.cs](MatchPredictor.Web/Extensions/ServiceExtension.cs) binding and to the README "Railway & Cloud Operational Flags" table.

| Env var | Aliases | Default | Effect |
|---|---|---|---|
| `SOURCE_COMPARISON_ENABLED` | `SourceComparison__Enabled` | `true` | Capture and settle source-vs-app rows. |
| `LIVE_TRACKER_ENABLED` | `LiveTracker__Enabled` | `false` | Starts `LiveMatchPollingService` (worker only: also requires `RUN_BACKGROUND_JOBS`). |
| `LIVE_POLL_SECONDS` | `LiveTracker__PollSeconds` | `60` | Live score poll interval. Clamp 30–300. |
| `LIVE_MODEL_ENABLED` | `LiveTracker__ModelEnabled` | `false` | Compute in-play probabilities and log shadow samples/recs. |
| `LIVE_PICKS_VISIBLE` | `LiveTracker__PicksVisible` | `false` | Show in-play recs as picks on `/Admin/Live` **only for markets that passed the gate**. |
| `LIVE_ODDS_ENABLED` | `LiveTracker__OddsEnabled` | `false` | Enables the SportyBet live odds client (Phase 5). |
| `LIVE_ODDS_MAX_REQ_PER_MIN` | `LiveTracker__OddsMaxRequestsPerMinute` | `10` | Global cap on live odds requests. Clamp 1–30. |
| `LIVE_LIVESCORE_BASE_URL` | `ScrapingValues__LiveScoreBaseUrl` | existing | Reuse the existing setting. |

---

## 5. Data Model (EF Core, PostgreSQL)

All new entities go in `MatchPredictor.Domain/Models/`, DbSets in `ApplicationDbContext`, and one migration per phase in `MatchPredictor.Infrastructure/Migrations/`.

### 5.1 `SourceComparison` (Phase 1)

| Column | Type | Notes |
|---|---|---|
| `Id` | int PK | |
| `FixtureKey` | string(256) | Canonical identity via `ApplyCanonicalFixtureIdentity`. |
| `MatchLocalDate` | DateOnly | |
| `MatchDateTimeUtc` | DateTime? | Used for the freeze-at-kickoff rule. |
| `League`, `HomeTeam`, `AwayTeam` | string | |
| `MarketGroup` | enum `ComparisonMarketGroup { Result=0, Goals25=1, Btts=2 }` | |
| `SourcePick` | string | `"Home Win"`, `"Draw"`, `"Away Win"`, `"Over 2.5"`, `"Under 2.5"`, `"BTTS"`, `"No BTTS"`. Uses the same labels as `PredictedOutcome`, so settlement helpers can be reused. |
| `SourceP1`, `SourceP2`, `SourceP3` | double? | Result: H/D/A. Binary: P(yes-side), P(no-side), null. |
| `AppPick` | string | |
| `AppP1`, `AppP2`, `AppP3` | double? | Same layout, from `CalibratedProbability`. |
| `AppPublishedPick` | string? | The outcome the app actually **published** in this group, if any. |
| `AgreementType` | enum `ComparisonAgreement { Agree=0, Flip=1, MarginalFlip=2, Weaker=3, Stronger=4, NoSource=5, NoApp=6 }` | See §6.1.3. |
| `ConvictionDeltaPp` | double | `appP(sourcePick) − sourceP(sourcePick)` in percentage points. |
| `PredictionRunId` | Guid | Last run that touched the row before kickoff. |
| `RevisionCount` | int | How many pre-kickoff upserts happened (diagnostic). |
| `IsFrozen` | bool | Set true at the first capture/settle pass after kickoff. |
| `CapturedAtUtc`, `UpdatedAtUtc` | DateTime | |
| `ActualScore` | string? | Regular-time score. |
| `IsVoid` | bool | Postponed / abandoned / cancelled. |
| `SourceCorrect`, `AppCorrect` | bool? | |
| `SourceBrier`, `AppBrier` | double? | Multi-class Brier for Result, binary Brier for others. Computed at settlement. |
| `SettledAtUtc` | DateTime? | |

**Indexes:** unique `(FixtureKey, MatchLocalDate, MarketGroup)`; `(MatchLocalDate)`; `(SettledAtUtc)`; `(AgreementType, SettledAtUtc)`.

### 5.2 `LiveMatchTrack` (Phase 2)

| Column | Type | Notes |
|---|---|---|
| `Id` | int PK | |
| `FixtureKey`, `MatchLocalDate`, `KickoffUtc`, `League`, `HomeTeam`, `AwayTeam` | | Copied from the published Prediction. |
| `LiveScoreEventId` | string? | `livescore:{Eid}`. Cached after the first successful match. |
| `SportyBetEventId` | string? | `sr:match:…`. Resolved pre-kickoff (Phase 5). |
| `Phase` | enum `LivePhase { Scheduled, FirstHalf, HalfTime, SecondHalf, ExtraTime, Finished, Void, Unknown }` | |
| `Minute` | int? | Parsed from `Eps` (`"67'"`, `"45+2'"` → 45, `"90+4'"` → 90). |
| `StoppageMinute` | int? | The `+N` part. |
| `HomeGoals`, `AwayGoals` | int | |
| `HtHomeGoals`, `HtAwayGoals` | int? | |
| `HomeRedCards`, `AwayRedCards` | int | 0 if the feed doesn't expose them (spike S1). |
| `PreMatchLambdaHome`, `PreMatchLambdaAway` | double? | Frozen at first track (§6.4). |
| `LambdaSource` | string | `"ImpliedFromApp"`, `"DixonColes"`, `"ImpliedFromSource"`. |
| `LastFeedUpdateUtc` | DateTime? | Staleness detection. |
| `LastChangeUtc` | DateTime | |
| `FeedFailureCount` | int | |
| `FinalRegularTimeScore` | string? | |
| `CreatedAtUtc` | DateTime | |

**Indexes:** unique `(FixtureKey, MatchLocalDate)`; `(Phase, KickoffUtc)`.

### 5.3 `LiveModelSample` (Phase 3, shadow calibration data)

A lightweight row written every 15 minutes of match time **and** on every goal / red card, per tracked match, per evaluated market.

| Column | Type |
|---|---|
| `Id` | long PK |
| `LiveMatchTrackId` | int FK |
| `Minute`, `HomeGoals`, `AwayGoals`, `HomeRedCards`, `AwayRedCards` | int |
| `Market` | enum `LiveMarket { OverLine, UnderLine, BttsYes, BttsNo, HomeWin, Draw, AwayWin, Dc1X, DcX2, Dc12 }` |
| `Line` | decimal? (e.g. 1.5, 2.5, 3.5) |
| `ModelProbability` | double |
| `BookImpliedProbability` | double? (de-vigged; Phase 5 only) |
| `ModelVersion` | string (e.g. `"inplay-poisson-v1"`) |
| `OutcomeOccurred` | bool? |
| `CreatedAtUtc`, `SettledAtUtc` | DateTime / DateTime? |

**Index:** `(LiveMatchTrackId)`, `(Market, SettledAtUtc)`.

### 5.4 `LiveRecommendation` (Phase 3)

| Column | Type | Notes |
|---|---|---|
| `Id` | int PK | |
| `LiveMatchTrackId` | int FK | |
| `IssuedAtUtc`, `IssuedMinute` | | |
| `ScoreAtIssue` | string | e.g. `"1-0"` |
| `Market`, `Line`, `Outcome` | | Same enums as samples. |
| `ModelProbability`, `FairOdds` | double | `FairOdds = 1/p`. |
| `OfferedOdds` | double? | SportyBet price at issue (Phase 5). |
| `EdgePct` | double? | `p × OfferedOdds − 1`. |
| `ValidUntilUtc` | DateTime | Issue + 3 min, or the next score change. |
| `IsShadow` | bool | True until the market's promotion gate passes. |
| `Rationale` | string | Generated from model inputs, e.g. "1-0 at 62', λ_rem 0.71 (H 0.31 / A 0.40), trailing-side boost". |
| `OutcomeOccurred` | bool? | |
| `IsVoid` | bool | |
| `SettledAtUtc` | DateTime? | |
| `ModelVersion` | string | |

**Index:** unique `(LiveMatchTrackId, Market, Line, Outcome, ScoreAtIssue)`, so there's never a duplicate pick in the same score state.

### 5.5 `LiveOddsSnapshot` (Phase 5)

| Column | Type |
|---|---|
| `Id` | long PK |
| `LiveMatchTrackId` | int FK |
| `SportyBetEventId` | string |
| `Market`, `Line`, `Outcome` | |
| `DecimalOdds` | double? |
| `IsSuspended` | bool |
| `Minute`, `HomeGoals`, `AwayGoals` | int |
| `CapturedAtUtc` | DateTime |

Written **only when the price or suspension state changes**. Retention 14 days.

---

## 6. Detailed Design

### 6.1 Feature 2: Source vs App comparison

#### 6.1.1 Capture (pure builder + service)

- **New pure helper:** `MatchPredictor.Application/Helpers/SourceComparisonBuilder.cs`
  - `IReadOnlyList<SourceComparisonDraft> Build(MatchData match, IReadOnlyList<PredictionCandidate> fixtureCandidates, IReadOnlyList<PredictionCandidate> fixturePublished)`
  - **Result group:** source from `TryGetNormalizedOneX2`; app from candidates `HomeWin`/`Draw`/`AwayWin` (already simplex-normalized by `NormalizeSimplexProbabilities`).
  - **Goals25 group:** source from `TryGetNormalizedOver25Pair`; app from `Over25Goals` and `Under25Goals` candidates (complement-synchronized).
  - **Btts group:** source from `TryGetNormalizedBttsPair`; app from the BTTS candidate and the `"No BTTS"` candidate, falling back to `1 − p(BTTS)` when `EnableBttsNoPredictions` is off.
  - If the source pair is missing → `NoSource`. If the app candidate is missing → `NoApp`.
- **New service:** `MatchPredictor.Application/Services/SourceComparisonService.cs` (+ `ISourceComparisonService` in `Domain/Interfaces`)
  - `Task CaptureAsync(IReadOnlyList<MatchData> generationMatches, IReadOnlyList<PredictionCandidate> forecastCandidates, IReadOnlyList<PredictionCandidate> publishedCandidates, PredictionRun run, CancellationToken ct)`
  - Group candidates by `FixtureKey` (and `MatchLocalDate`).
  - Load existing rows for the target date in **one query**.
  - For each draft: if a row exists and is frozen, or kickoff ≤ `UtcNow` → skip. Otherwise upsert and increment `RevisionCount`.
  - Single `SaveChangesAsync`.
- **Hook:** in [AnalyzerService.PredictionGeneration.cs](MatchPredictor.Application/Services/AnalyzerService.PredictionGeneration.cs), right after `SaveForecastObservations(...)`:
  ```csharp
  if (_sourceComparisonService is not null)
  {
      try { await _sourceComparisonService.CaptureAsync(generationMatches, forecastCandidates, publishedCandidates, predictionRun, CancellationToken.None); }
      catch (Exception ex) { _logger.LogWarning(ex, "Source comparison capture failed for {TargetDate}.", targetDateString); }
  }
  ```
  This is non-fatal and never blocks publishing. Inject as an optional constructor parameter (the same pattern as `_fixtureFeatureService`).

#### 6.1.2 Pick derivation rules

| Group | Source pick | App pick |
|---|---|---|
| Result | argmax(H, D, A) | argmax(H, D, A) of calibrated |
| Goals25 | Over if P(Over) ≥ 0.5, else Under | same on calibrated |
| Btts | BTTS if P(Yes) ≥ 0.5, else No BTTS | same on calibrated |

Ties (equal to 1e-9) resolve in the order Home > Draw > Away, then Over, then Yes. This is deterministic and covered by unit tests.

#### 6.1.3 Agreement classification

Let `s*` = source pick, `a*` = app pick, and `appP(x)` / `srcP(x)` = probabilities for outcome x.

1. If `s* ≠ a*`:
   - **`Flip`** if the app's margin is meaningful:
     - Result: `appP(a*) − appP(s*) ≥ 0.05`
     - Binary: `appP(a*) ≥ 0.55`
   - Otherwise **`MarginalFlip`**: shown, but excluded from the head-to-head scoreboard because it's noise around 50%.
2. If `s* == a*`:
   - **`Weaker`** if `appP(s*) − srcP(s*) ≤ −0.12` (the app is much less sure).
   - **`Stronger`** if `≥ +0.12`.
   - Otherwise **`Agree`**.

All thresholds are constants in `SourceComparisonThresholds` and can be overridden via config (`SourceComparison:FlipMarginResult`, etc.).

#### 6.1.4 Freeze & settlement

- **Freeze:** any capture or settle pass sets `IsFrozen = true` for rows with `MatchDateTimeUtc ≤ UtcNow`.
- **Settle:** `Task<int> SettlePendingAsync(CancellationToken ct)`
  - Pending = `SettledAtUtc == null && MatchLocalDate >= today − 14`.
  - Score lookup: join on `(FixtureKey, MatchLocalDate)` to `ForecastObservations` where `IsSettled && ActualScore != null` (take the first). That reuses the existing, battle-tested settlement and score linking, with no new score matching.
  - Void statuses (`Postp.`, `Canc.`, `Abd.`, `AWD`, `Susp.`) → `IsVoid = true`, nothing scored.
  - Correctness uses a shared pure evaluator `MarketOutcomeEvaluator` (see §6.3.1) on the **regular-time** score.
  - Brier:
    - Result: `Σ (p_k − y_k)²` over H/D/A.
    - Binary: `(p_yes − y)²`.
- **Hook:** at the end of `RunScoreUpdaterAsync` in [AnalyzerService.Settlement.cs](MatchPredictor.Application/Services/AnalyzerService.Settlement.cs), wrapped in try/catch and non-fatal.

#### 6.1.5 Scoreboard metrics (`SourceComparisonQueries`)

Windows 7 / 30 / 90 days, split by market group and overall:

| Metric | Definition |
|---|---|
| **Flip record** | Over settled `Flip` rows: `% AppCorrect`, `% SourceCorrect`, `% BothWrong` (Result only). |
| **Brier edge** | Mean `SourceBrier − AppBrier` over **all** settled non-void rows (positive = app better), plus a 95% bootstrap CI (1,000 resamples, done in memory). |
| **Agreement mix** | Counts by `AgreementType`. |
| **Weaker-signal value** | Hit rate of `s*` on `Weaker` rows vs on `Agree` rows. This shows whether the app's doubt is informative. |
| **Sample size warning** | Show "insufficient data" when N < 30 for any cell. |

Cached in `IMemoryCache` for 10 minutes (private page, a single user).

#### 6.1.6 Page: `/Admin/SourceComparison`

- Files:
  - `MatchPredictor.Web/Pages/Admin/SourceComparison.cshtml`
  - `MatchPredictor.Web/Pages/Admin/SourceComparison.cshtml.cs`
  - `[PrivateSelectionsAuth]`, `ViewData["Robots"] = "noindex, nofollow"`
- **Middleware:** add `/admin/sourcecomparison` and `/admin/live` to the passthrough list in [AdminUsageBasicAuthMiddleware.cs](MatchPredictor.Web/Middleware/AdminUsageBasicAuthMiddleware.cs#L61-L69), so the passkey filter (404 on failure) handles them rather than Basic Auth.
- **Query params:** `date=yyyy-MM-dd` (default today WAT), `filter=all|disagreements|flips`, `group=all|result|goals|btts`, `league=…`.
- **Layout (top → bottom):**
  1. **Scoreboard strip:** Flip record (30d), Brier edge (30d) with CI, agreement mix. A toggle switches 7/30/90d.
  2. **Date navigator:** prev/next day, matching the existing `_BetslipCalendar` style.
  3. **Match list:** one card per fixture, sorted by kickoff.
     - Header: kickoff · league · Home vs Away · score/status once known.
     - Three rows (Result / Goals / BTTS), each with:
       - **Source**: pick + probability (e.g. `Home Win 48%`).
       - **App**: pick + probability + a "Published" badge if the app published in that group.
       - **Badge**: `Agree` (neutral), `Flip` (strong highlight), `Marginal` (muted), `Weaker`/`Stronger` (amber/teal), `No data` (grey).
       - After settlement: a ✅/❌ next to each side.
     - Expandable "Why": the app's signal breakdown from the matching `ForecastObservation.FeatureContributionsJson` (bookmaker / Dixon-Coles / ML / calculator values). This uses existing data, so there's no new storage.
- **Design rules** (from `frontend-specialist`): no purple/violet, reuse the existing site CSS tokens, mobile-first cards, and a highlight that is colour **plus** icon/text for accessibility.

---

### 6.2 Feature 1: Live tracker

#### 6.2.1 Live feed parsing

- **Extend** [LiveScoreFeedParser.cs](MatchPredictor.Infrastructure/Services/LiveScoreFeedParser.cs) with a **new** method (the existing one is unchanged, so settlement isn't affected):
  - `public static List<LiveScoreEventState> ParseLiveStates(string json)`
  - New record `MatchPredictor.Domain/Models/LiveScoreEventState.cs`: `EventId, League, HomeTeam, AwayTeam, KickoffUtc, RawStatus, Phase, Minute, StoppageMinute, HomeGoals, AwayGoals, HtHomeGoals, HtAwayGoals, HomeRedCards, AwayRedCards`.
  - `Eps` → minute: `"67'"` → 67; `"45+2'"` → 45 (+2); `"HT"` → HalfTime/45; `"FT"`/`"AET"`/`"AP"` → Finished; `"ET"`/`"BT"`/`"P"` → ExtraTime.
  - Red cards: parse only if spike S1 confirms the field names (`IR1`/`IR2`-like counters or an incidents array). Otherwise default to 0 and log once.
  - **Golden-file tests:** save 3 real feed snapshots (pre-match, live with stoppage, HT/FT mix) under `MatchPredictor.Tests.Unit/TestData/livescore/`.
- **Fetching:** new `MatchPredictor.Infrastructure/Services/LiveScoreLiveClient.cs` (+ interface)
  - Named `HttpClient` `"LiveScore"` registered via `IHttpClientFactory`, with GZip/Brotli, a 15s timeout and the same UA/headers as `FetchFromLiveScoreAsync`.
  - Preferred endpoint, if spike S1 confirms it: the live-only feed (`/v1/api/app/live/soccer/0`), which returns only in-progress matches and is much smaller. Fallback: the date feed for today (plus yesterday UTC while any tracked match kicked off before 00:00 UTC).
  - Circuit breaker: after 3 consecutive failures, back off 5 min, then 15 min, and write a `ScrapingLog` entry (`ScrapingEventNames.LiveTracker`). The page shows a "feed stale" banner when `LastFeedUpdateUtc` is more than 3 min old.
  - Optional fallback: SofaScore via the existing parsers, **only if** LiveScore is down for more than 10 min. Behind the existing `EnableSofaScoreFallback` flag.

#### 6.2.2 Polling service

- **New:** `MatchPredictor.Web/Services/LiveMatchPollingService.cs : BackgroundService`
- Registered only when `RUN_BACKGROUND_JOBS && LIVE_TRACKER_ENABLED`:
  ```csharp
  if (runBackgroundJobs && liveTrackerEnabled) services.AddHostedService<LiveMatchPollingService>();
  ```
- **Loop** (uses `PeriodicTimer`, creates a DI scope per tick, never holds a DbContext across ticks):
  1. **Refresh tracked set** (every 5 min or on startup): query current-revision published `Predictions` (`IsCurrentRevision && WasPublished`) with `MatchDateTime ∈ [now − 135m, now + 10m]`, grouped by `FixtureKey`. Upsert `LiveMatchTrack` rows. Compute pre-match λ on first insert (§6.4).
  2. **If the tracked set is empty:** compute the next kickoff (from the same query, look-ahead 24h) and `Task.Delay(min(nextKickoff − 5m − now, 15m))`. **No outbound requests.**
  3. **If not empty:** fetch the live feed once, then match events to tracks:
     - If `LiveScoreEventId` is cached → direct lookup.
     - Otherwise, reuse `TeamIdentityMatcher` / `ScoreMatchingHelper` logic (normalized names + kickoff ±20 min + league hint). Persist `LiveScoreEventId` on success.
  4. **Change detection:** compare the new state with the stored state. Persist only if score / phase / red cards changed, or the minute advanced ≥ 5 since the last persist. `SaveChangesAsync` once per tick.
  5. **On change**, if `LIVE_MODEL_ENABLED`: call `LiveModelOrchestrator.OnStateChangedAsync(track, previousState)` (§6.5).
  6. **Finish:** when Phase = Finished → set `FinalRegularTimeScore` and drop it from the tracked set after 10 min. Void → mark void.
  7. Sleep `LIVE_POLL_SECONDS` (default 60).
- **Safety:** catch everything per tick, never crash the host, log with `LogWarning`, and use the exponential back-off from the circuit breaker.
- **Graceful shutdown:** honor `stoppingToken`.

#### 6.2.3 Pick status evaluator (pure)

- **New:** `MatchPredictor.Domain/Helpers/LivePickStatusEvaluator.cs`
- `LivePickStatus Evaluate(string predictedOutcome, PredictionMarket market, LiveScoreState state)` → `{ Status, Headline, GoalsNeeded? }`

| Market | Locked Won | Locked Lost | Otherwise |
|---|---|---|---|
| Over 2.5 | total ≥ 3 | — (FT only) | "Needs N more goal(s)" |
| Under 2.5 | — (FT only) | total ≥ 3 | "Safe while ≤ 2 goals · N goal(s) of room" |
| Over 1.5 | total ≥ 2 | — | "Needs N more" |
| BTTS | both scored | — | "Needs {Team} to score" |
| No BTTS | — | both scored | "Holding · {Team} kept clean so far" |
| Over 0.5 HT | goal in 1H | HT/2H with 0-0 at HT | "Needs a first-half goal (N' left)" |
| Home/Away/Draw | — | — | "Winning / Drawing / Losing" (at FT → Won/Lost) |
| DC 1X/X2/12 | — | — | "Covered / Not covered" |

At Finished, every pick resolves via the shared `MarketOutcomeEvaluator` on the regular-time score.

#### 6.2.4 Page: `/Admin/Live`

- Files:
  - `MatchPredictor.Web/Pages/Admin/Live.cshtml`
  - `Live.cshtml.cs`
  - `MatchPredictor.Web/wwwroot/js/admin-live.js`
- JSON handler `OnGetStateAsync()` (Razor Pages handler `?handler=State`), cached for 15s in `IMemoryCache` so repeated tabs don't hit the DB.
- **Tabs:**
  1. **Live now:** cards for tracked matches with score, minute, phase pill, and each published pick with its status from §6.2.3. When `LIVE_MODEL_ENABLED`, also the **live probability that the pick lands**, labelled "model (unproven)" until the gate passes.
  2. **Upcoming (next 3h):** tracked fixtures with kickoff countdowns.
  3. **Finished today:** final scores with each pick ✅/❌.
  4. **Model lab** (when `LIVE_MODEL_ENABLED`): shadow recommendations log, calibration table per market (§6.6), and gate status per market.
  5. **Live picks** (only when `LIVE_PICKS_VISIBLE`, and only for markets with a passed gate).
- The client polls `?handler=State` every 30s while the tab is visible (`document.visibilityState`) and pauses when hidden. No SignalR.

---

### 6.3 Shared outcome evaluation

#### 6.3.1 `MarketOutcomeEvaluator` (pure, Domain)

- Extract the market → outcome logic from `DetermineForecastOutcomeOccurred` in `AnalyzerService.Settlement.cs` into `MatchPredictor.Domain/Helpers/MarketOutcomeEvaluator.cs`, and **make the settlement method delegate to it**. That gives one source of truth.
- Add the live markets: `OverLine(x.5)`, `UnderLine(x.5)`, `Dc*`.
- **Regression guard:** before the refactor, add characterization tests for the existing `DetermineForecastOutcomeOccurred` across every market × representative score (0-0, 1-0, 1-1, 2-1, 3-0, 2-2, HT variants). Run them before and after.

---

### 6.4 Pre-match goal expectations (λ)

- **New pure:** `MatchPredictor.Infrastructure/Statistics/ImpliedGoalExpectationSolver.cs`
  - `(double Home, double Away, double Error) Solve(double pHome, double pDraw, double pAway, double pOver25)`
  - Independent Poisson score matrix 0..10 × 0..10, with an optional Dixon-Coles ρ correction for low scores using the model's fitted `Rho` when available.
  - Minimize the squared error over (pH, pD, pA, pO25):
    1. Coarse grid λ ∈ [0.15, 4.0], step 0.05.
    2. Then a local refine at step 0.01 within ±0.1.
  - About 6k + 400 matrix evaluations per match, **once per match**. That's microseconds to milliseconds, so negligible.
  - Reject the result if `Error > 0.01` and fall through to the next source.
- **Resolver order** (`PreMatchGoalExpectationResolver`):
  1. **ImpliedFromApp**: from the app's final calibrated H/D/A + O2.5 (current-revision `ForecastObservations` for the fixture). This is the best-informed view.
  2. **DixonColes**: `DixonColesModel.ExpectedGoals(home, away)` when `HasTeam` for both.
  3. **ImpliedFromSource**: from the normalized Excel 1X2 + O2.5.
  4. Otherwise no λ → the track works (status only), but no model output.
- Persist `PreMatchLambdaHome/Away` + `LambdaSource` on the track and never recompute after kickoff.

---

### 6.5 In-play probability model (shadow)

#### 6.5.1 Math: `MatchPredictor.Infrastructure/Statistics/InPlayProbabilityModel.cs` (pure, static)

Inputs: `λH, λA, minute t, phase, stoppage, goals gH/gA, red cards rH/rA, firstHalfShare s` (default 0.44, or the league value from `StatisticalSignalProvider.LeagueFirstHalfShares` when available).

1. **Remaining-time fraction** of expected goals, using piecewise-uniform intensity per half with added-time allowance `a1 = 2`, `a2 = 4` minutes:
   - 1st half (t < 45): `R = s · (45 + a1 − t)/(45 + a1) + (1 − s)`
   - Half-time: `R = 1 − s`
   - 2nd half (45 ≤ t ≤ 90+): `R = (1 − s) · max(90 + a2 − t′, 0)/(45 + a2)`, where `t′ = t + stoppage` (i.e. the true minute)
   - Floor `R ≥ 0.005` before the final whistle.
2. **Score-state multipliers** (config constants, logged in `ModelVersion`; values are literature-informed starting points to be re-fit from samples later):

   | State | Trailing team | Leading team |
   |---|---|---|
   | Level | ×1.00 | ×1.00 |
   | Down 1 | ×1.15 | ×0.92 |
   | Down 2+ | ×1.08 | ×0.95 |

3. **Red cards** (per card, multiplicative, capped at 2): penalized team ×0.70, opponent ×1.18.
4. **Remaining rates:** `μH = λH · R · mH`, `μA = λA · R · mA`.
5. **Final score distribution:** `P(final = (gH + i, gA + j)) = Pois(i; μH) · Pois(j; μA)`, for i, j ∈ 0..10 (renormalize the truncated mass).
6. **Market probabilities** from that matrix:
   - `Over/Under` at lines `T + 0.5`, `T + 1.5`, `T + 2.5` (T = current total) and the fixed 2.5.
   - `BTTS Yes/No`.
   - `H/D/A`.
   - `DC 1X/X2/12`.
   - Also `PickLands(prediction)` for each pre-match published pick (used by the tracker card).

**Invariants (unit tested):**
- At t = 0 with 0-0 and no cards, the market probabilities equal the pre-match Poisson from λ (within 1e-6).
- At Finished, all probabilities are 0 or 1, matching `MarketOutcomeEvaluator`.
- H + D + A = 1, Over + Under = 1, BTTS Yes + No = 1 (within 1e-9).
- Monotonic in time: at fixed score, P(Over T + 0.5) is non-increasing as t increases.
- A red card on Home lowers P(Home Win) vs no card.
- Already-landed markets return exactly 1 (e.g. Over 2.5 at 3-0).

#### 6.5.2 `LiveModelOrchestrator` (Application)

On each persisted state change (and on a 15-min timer bucket):

1. Compute model probabilities for all live markets.
2. **Write `LiveModelSample` rows** at: minute buckets {15, 30, 45 (HT), 60, 75}, plus immediately after any goal or red card (minute ≥ 5 after the event, so the post-goal state is captured). About 6–8 samples × ~10 markets per match.
3. Call `LiveRecommendationService.Evaluate(...)` (§6.5.3).

#### 6.5.3 `LiveRecommendationService` (issuance rules)

A recommendation is issued only if **all** of these hold:

| Rule | Value |
|---|---|
| Minute window | 15' ≤ t ≤ 80' (also allowed at HT) |
| Pre-match λ available | yes |
| Feed fresh | `LastFeedUpdateUtc` ≤ 2 min old |
| Model probability | ≥ `LiveThresholds[market]` (default 0.72; DC 0.80; H/D/A 0.65) |
| Fair odds floor | `1/p ≥ 1.20` (i.e. p ≤ 0.833), so trivial "already almost certain" picks are skipped |
| With odds (Phase 5) | `OfferedOdds ≥ 1.25`, not suspended, price age ≤ 90s, `EdgePct ≥ +4%` |
| De-duplication | No existing rec for the same `(track, market, line, outcome, scoreAtIssue)` |
| Per-match cap | ≤ 2 active recs per match |
| Correlation guard | Don't issue both `Over T + 0.5` and `BTTS Yes` when one implies the other in the current state |

- `IsShadow = !gatePassed(market)`.
- `ValidUntilUtc = issued + 3 min`, or the next score change, whichever comes first. The page greys out expired recs, but they **still settle** (the record stays honest).

#### 6.5.4 Settlement of live rows

- **New:** `LiveSettlementService.SettlePendingAsync()`, called from the same hook as §6.1.4 **and** by the poller when a track reaches Finished.
- Uses `FinalRegularTimeScore` from the track, falling back to the settled `ForecastObservation.ActualScore` for the fixture.
- Settles `LiveModelSample` and `LiveRecommendation` via `MarketOutcomeEvaluator`. Void tracks → void rows.

---

### 6.6 Promotion gate (shadow → visible)

Computed per market by `LiveModelEvaluationService`, shown in the "Model lab" tab, and re-evaluated in the nightly `daily-analysis-job` (a single cheap query; no new Hangfire job).

| Check | Requirement |
|---|---|
| Sample size | ≥ 150 settled **recommendations** AND ≥ 1,000 settled **samples** for the market |
| Calibration | Reliability in 5 buckets (0.5–0.6 … 0.9–1.0): \|mean predicted − hit rate\| ≤ 4pp in every bucket with N ≥ 30 |
| Discrimination | Brier on samples ≤ baseline Brier. Baseline = de-vigged live book probability when available (Phase 5), else a **naive model** (same Poisson, but no score-state or red-card multipliers and a uniform time decay) |
| Stability | Gate must hold on both the first and second halves of the sample window (chronological split) |
| Recency | ≥ 30% of the samples are from the last 30 days |

- A gate pass is stored in `MarketPublishGateState` (existing table) with a new `GateKind = "Live:{Market}"`, so the existing gate infrastructure is reused.
- Demotion: the gate is re-checked nightly. If it fails, the market goes back to shadow automatically.
- **Optional later step (not in v1):** once ≥ 2,000 samples per market exist, fit bucket calibration per market on `LiveModelSample` with the same approach as `CalibrationService`.

---

### 6.7 Live SportyBet odds (optional, Phase 5)

> [!CAUTION]
> Unofficial internal endpoint. Datacenter IPs are already rate-limited (bizCode 19411). **Hard rule:** on a block, geo-restriction, CAPTCHA/anti-bot challenge or repeated 403, disable the feature and move on. Never rotate IPs, never spoof, never work around it.

#### 6.7.1 Discovery spike S2 (manual, done by you in your own browser)

1. Open a live match on sportybet.com/ng in Chrome → DevTools → Network → filter `factsCenter`.
2. Record the request URL(s) that return live markets for **one** event (expected shape: `/api/ng/factsCenter/event?eventId=sr:match:…&productId=1` or similar; `productId=3` is pre-match in our current code).
3. Save 3 response JSONs (early 1H, HT, late 2H with a suspended market) to `MatchPredictor.Tests.Unit/TestData/sportybet-live/`.
4. Read SportyBet's Terms for automated access and record the conclusion in this file.
5. One test request from the **Railway worker** (a temporary admin-only endpoint, removed after) to confirm it isn't blocked from datacenter IPs.

**Spike exit criteria:** the endpoint works from Railway at 1 request/min for 30 min without 19411/403 → proceed. Otherwise → **skip Phase 5** and keep the model probability-only.

#### 6.7.2 Implementation (only if S2 passes)

- **Extract the shared cooldown:** move the `sportybet_ratelimit_until` logic from `SportyBetBookingService` into `ISportyBetRateLimitGate` (Infrastructure). The booking/pricing services and the live client both use it, so live polling can **never** extend a pre-match booking cooldown.
- **New:** `SportyBetLiveOddsClient` (+ pure `SportyBetLiveEventParser`)
  - Named `HttpClient` `"SportyBetLive"`, same headers as `CreateHttpClient`.
  - **Token bucket:** global `LIVE_ODDS_MAX_REQ_PER_MIN` (default 10), stagger ≥ 4s between requests.
  - **Only poll events where a market is "near threshold"** (model p within 0.08 of its threshold), at most every 60s per event. Typically 0–5 events at a time.
  - Any 19411 → set the shared cooldown and stop live odds for that window. 3× 403 or a non-JSON / HTML challenge page → **auto-disable for 6h** + `ScrapingLog` + banner.
- **Event-ID resolution:** at kickoff − 10m, resolve `SportyBetEventId` using the **existing** pre-match fixture cache and `SourceMarketFixtureMatcher.FindBestFixture`. This adds no new requests (the cache is already warmed by `sportybet-cache-warmup-job`).
- **Market mapping:** map SportyBet live market IDs/specifiers (Total `total=x.5`, 1X2, BTTS, DC) to `LiveMarket + Line`. Unknown markets are ignored.
- **De-vig** live prices with the existing `SourceMarketDeVig` / `OddsMath` → `BookImpliedProbability` on samples, and `OfferedOdds` / `EdgePct` on recs.
- **Snapshots:** write `LiveOddsSnapshot` only on change.

---

## 7. Implementation Phases & Tasks

> Every task lists its files and a verification. Phases are sequential, except that Phase 1 and Phase 2 can be built in parallel after Phase 0.

### Phase 0: Spikes & groundwork (½ day)

- [x] **S1 — LiveScore live feed fields:** documented `Eps` formats (`"38'"`, `"45+2'"`, `"90+4'"`, `"HT"`, `"FT"`, `"AET"`, `"Postp."`, `"NS"`), red-card fallbacks (`Tr1R`/`Tr2R`, `T1[0].Rc`/`T2[0].Rc`), and live-only + date-feed client fallback.
  → Verify: 3 golden JSON files saved under `MatchPredictor.Tests.Unit/TestData/livescore/`.
- [ ] **S2 — SportyBet live discovery:** §6.7.1, done manually by you. Can run any time before Phase 5.
  → Verify: decision recorded in §10 (Proceed / Skip).
- [x] **G1 — Characterization tests** for `DetermineForecastOutcomeOccurred` (every market × representative scores).
  → Verify: `dotnet test MatchPredictor.Tests.Unit --filter MarketOutcome` green.
- [x] **G2 — Extract `MarketOutcomeEvaluator`** (Domain/Helpers) and delegate settlement to it.
  → Verify: G1 tests are still green, plus the full existing test suite.

### Phase 1: Source vs App comparison (1.5–2 days)

- [x] **1.1** Add the `SourceComparison` entity, enums (`ComparisonMarketGroup`, `ComparisonAgreement`), DbSet, Fluent config (indexes from §5.1) and migration `AddSourceComparisonAndLiveTrackerTables`.
- [x] **1.2** Add `SourceComparisonBuilder` (pure) + `SourceComparisonThresholds`.
- [x] **1.3** Add `ISourceComparisonService` / `SourceComparisonService.CaptureAsync` (upsert, freeze, single save). Register in DI and wire the optional dependency into `AnalyzerService`.
- [x] **1.4** Hook capture into `GeneratePredictionsAsync` after `SaveForecastObservations` (try/catch, non-fatal).
- [x] **1.5** Add `SettlePendingAsync` + Brier, and hook it into `RunScoreUpdaterAsync`.
- [x] **1.6** Add `SourceComparisonQueries` (scoreboard metrics + bootstrap CI + 10-min cache).
- [x] **1.7** Add the `/Admin/SourceComparison` page + middleware passthrough + `SOURCE_COMPARISON_ENABLED` flag + retention (365d) in `CleanupOldPredictionsAndMatchDataAsync`.

### Phase 2: Live tracker (2 days)

- [x] **2.1** Add the `LiveMatchTrack` entity + `LivePhase` enum + migration.
- [x] **2.2** Add the `LiveScoreEventState` record + `LiveScoreFeedParser.ParseLiveStates` (minute/stoppage/phase/red cards).
- [x] **2.3** Add `LiveScoreLiveClient` (named HttpClient, circuit breaker, live-only endpoint with date-feed fallback).
- [x] **2.4** Add the `ImpliedGoalExpectationSolver` + `PreMatchGoalExpectationResolver` (§6.4).
- [x] **2.5** Add `LivePickStatusEvaluator` (pure, §6.2.3).
- [x] **2.6** Add the `LiveMatchPollingService` (window-gated loop, change-only persistence, event-ID caching, conditional registration).
- [x] **2.7** Add the `/Admin/Live` page (Live now / Upcoming / Finished tabs) + the `?handler=State` JSON + `admin-live.js` visibility-aware polling.
- [x] **2.8** Add the flags `LIVE_TRACKER_ENABLED`, `LIVE_POLL_SECONDS` + README table rows + `ScrapingEventNames.LiveTracker` + a "feed stale" banner.

### Phase 3: In-play model, shadow (2–3 days)

- [x] **3.1** Add the `LiveModelSample` + `LiveRecommendation` entities, `LiveMarket` enum, and migration.
- [x] **3.2** Add `InPlayProbabilityModel` (pure, §6.5.1) + config constants + `ModelVersion = "inplay-poisson-v1"`.
- [x] **3.3** Add `LiveModelOrchestrator` (sample schedule, called from the poller on change).
- [x] **3.4** Add `LiveRecommendationService` (rules in §6.5.3, shadow unless market promoted).
- [x] **3.5** Add `LiveSettlementService` + hook it into the existing settlement path and poller Finished.
- [x] **3.6** Show the "live chance the pick lands" on tracker cards (labelled "model · unproven" until promoted).
- [x] **3.7** Add retention: samples 120d, recs/tracks 365d, in `CleanupOldPredictionsAndMatchDataAsync`.

### Phase 4: Evaluation & promotion gate (1 day)

- [x] **4.1** Add `LiveModelEvaluationService` (reliability buckets, Brier vs naive baseline, stability split, recency) + dedicated `LiveMarketGateStates` table.
- [x] **4.2** Run the nightly re-evaluation inside `RunDailyAnalysisAsync` (non-fatal block).
- [x] **4.3** Add the "Model lab" tab: calibration table, reliability mini-chart (inline SVG, no chart library), gate checklist per market, shadow rec log with outcomes.
- [x] **4.4** Add the `LIVE_PICKS_VISIBLE` flag → a "Live picks" tab showing non-shadow recs for passed markets only.

### Phase 5: Live SportyBet odds (optional; only if S2 = Proceed) (2 days)

- [ ] **5.1** Extract `ISportyBetRateLimitGate` from `SportyBetBookingService` (no behaviour change).
  → Verify: the existing SportyBet tests are green; booking still honors the cooldown.
- [ ] **5.2** Add the `SportyBetLiveEventParser` (pure) from the S2 golden files + market mapping.
  → Verify: golden-file tests: totals lines, 1X2, BTTS, DC, suspended flags.
- [ ] **5.3** Add `SportyBetLiveOddsClient` (token bucket, near-threshold targeting, shared cooldown, auto-disable on block).
  → Verify: unit tests where 19411 → shared cooldown is set; HTML challenge → disabled for 6h; request rate ≤ cap.
- [ ] **5.4** Pre-kickoff `SportyBetEventId` resolution from the existing cache (no new requests).
  → Verify: integration test resolves the event id via `SourceMarketFixtureMatcher`.
- [ ] **5.5** Add the `LiveOddsSnapshot` entity + migration + change-only writes + 14d retention.
  → Verify: a repeated identical price → no new row.
- [ ] **5.6** Wire `OfferedOdds` / `EdgePct` into recs and `BookImpliedProbability` into samples; the gate uses the book baseline when it exists.
  → Verify: the recs table shows the price and edge; Model lab shows the "vs book" Brier.

### Phase 6: Hardening & documentation (½ day)

- [x] **6.1** Update [ARCHITECTURE_PREDICTION_BASELINE.md](ARCHITECTURE_PREDICTION_BASELINE.md) with a new section "In-play model & source comparison" (math, gate, KPIs).
- [x] **6.2** Update the README flags table and the `docker-compose.yml` comments.
- [ ] **6.3** Add a 30-min soak test locally during real matches. Record CPU/RAM/DB-row deltas in §10.
  → Verify: within the §3 budget.

### Phase 7: Public release (future, separate decision — NOT in scope now)

Checklist to revisit later: the AdSense review-safe wording for live content, rate limiting on public state endpoints, CDN caching of the state JSON (15s), removing the "unproven" labels only for gated markets, and the legal wording ("probabilities, not betting advice").

---

## Phase X: Verification (always last)

- [ ] `dotnet build MatchPredictor.sln` → 0 errors, no new warnings.
- [ ] `dotnet test MatchPredictor.Tests.Unit` → green.
- [ ] `dotnet test MatchPredictor.Tests.Integration --filter "FullyQualifiedName!~Investigate"` → green.
- [ ] `python .agent/scripts/checklist.py .` → passes (security → lint → schema → tests → UX).
- [ ] `python .agent/skills/database-design/scripts/schema_validator.py .` after each migration.
- [ ] `python .agent/skills/frontend-design/scripts/ux_audit.py .` and `accessibility_checker.py` after the pages.
- [ ] Manual:
  - `/Admin/SourceComparison` and `/Admin/Live` return **404** without the passkey and render with it.
  - Both pages are `noindex`, and `/Admin` is already disallowed in `robots.txt`.
  - With all `LIVE_*` flags false, the app behaves exactly as before (no hosted service, no new outbound requests).
  - During one real match day: the tracker updates, shadow samples accumulate, and the next morning comparisons + live rows are settled.
- [ ] Railway metrics after 48h: worker CPU/RAM within the §3 budget.

---

## 8. Risks & Mitigations

| Risk | Likelihood | Impact | Mitigation |
|---|---|---|---|
| LiveScore changes or blocks its public JSON | Medium | Tracker stale | Circuit breaker, stale banner, optional SofaScore fallback; parser isolated with golden tests. |
| SportyBet blocks live requests from Railway | **High** | No live odds | Phase 5 is optional; the model works probability-only; hard stop, no workaround. |
| The in-play model is miscalibrated | Medium | Bad picks | Shadow-only + a strict per-market gate + nightly re-check with auto-demotion. |
| Source vs App flips are rare, so the stats are slow to mature | High | Weak signal early | Brier edge uses **all** rows (not just flips); N < 30 warnings. |
| Refactoring settlement logic introduces regressions | Low | Wrong settlements | Characterization tests first (G1), then delegate (G2). |
| A hosted service runs on both web and worker | Low | Double polling | Registered only when `RUN_BACKGROUND_JOBS && LIVE_TRACKER_ENABLED`; the web service has `RUN_BACKGROUND_JOBS=false` in the split deploy. |
| Fixture ↔ live event mismatch (team aliases) | Medium | Missing tracks | Reuse `TeamIdentityMatcher` + `TeamAliases`; cache event IDs; unmatched list visible in Model lab for manual alias fixes. |
| Correlated samples overstate the gate's confidence | Medium | Premature promotion | Gate requires recs *and* samples, plus a chronological stability split and recency. |

---

## 9. File Inventory (new / modified)

**New — Domain**
- `Models/SourceComparison.cs`, `Models/ComparisonEnums.cs`
- `Models/LiveMatchTrack.cs`, `Models/LiveModelSample.cs`, `Models/LiveRecommendation.cs`, `Models/LiveOddsSnapshot.cs`, `Models/LiveEnums.cs`, `Models/LiveScoreEventState.cs`
- `Helpers/MarketOutcomeEvaluator.cs`, `Helpers/LivePickStatusEvaluator.cs`
- `Interfaces/ISourceComparisonService.cs`, `Interfaces/ILiveScoreLiveClient.cs`, `Interfaces/ILiveSettlementService.cs`, `Interfaces/ILiveModelEvaluationService.cs`

**New — Infrastructure**
- `Statistics/ImpliedGoalExpectationSolver.cs`, `Statistics/InPlayProbabilityModel.cs`
- `Services/LiveScoreLiveClient.cs`, `Services/PreMatchGoalExpectationResolver.cs`
- (Phase 5) `Services/SportyBetRateLimitGate.cs`, `Services/SportyBetLiveOddsClient.cs`, `Services/SportyBetLiveEventParser.cs`
- `Migrations/*AddSourceComparisons*`, `*AddLiveMatchTracks*`, `*AddLiveModelTables*`, (Phase 5) `*AddLiveOddsSnapshots*`

**New — Application**
- `Helpers/SourceComparisonBuilder.cs`, `Helpers/SourceComparisonThresholds.cs`
- `Services/SourceComparisonService.cs`, `Services/SourceComparisonQueries.cs`
- `Services/LiveModelOrchestrator.cs`, `Services/LiveRecommendationService.cs`, `Services/LiveSettlementService.cs`, `Services/LiveModelEvaluationService.cs`

**New — Web**
- `Pages/Admin/SourceComparison.cshtml(.cs)`, `Pages/Admin/Live.cshtml(.cs)`
- `Services/LiveMatchPollingService.cs`
- `wwwroot/js/admin-live.js`, `wwwroot/css/admin-live.css` (or additions to the existing admin CSS)

**Modified**
- `Application/Services/AnalyzerService.PredictionGeneration.cs`: capture hook.
- `Application/Services/AnalyzerService.Settlement.cs`: delegate to `MarketOutcomeEvaluator`; settle hooks.
- `Application/Services/AnalyzerService.cs`: optional DI params; nightly gate re-eval; retention.
- `Infrastructure/Services/LiveScoreFeedParser.cs`: `ParseLiveStates`.
- `Infrastructure/Persistence/ApplicationDbContext.cs`: DbSets + configs.
- (Phase 5) `Infrastructure/Services/SportyBetBookingService.cs`: use `ISportyBetRateLimitGate`.
- `Web/Extensions/ServiceExtension.cs`: DI, flags, hosted service, named HttpClients.
- `Web/Middleware/AdminUsageBasicAuthMiddleware.cs`: passthrough for the 2 new paths.
- `Domain/Models/ScrapingEventNames.cs`: `LiveTracker`, `LiveOdds`.
- `README.md`, `ARCHITECTURE_PREDICTION_BASELINE.md`, `docker-compose.yml` comments.

**Tests** (`MatchPredictor.Tests.Unit` / `MatchPredictor.Tests.Integration`)
- `MarketOutcomeEvaluatorTests`, `SourceComparisonBuilderTests`, `SourceComparisonServiceTests`, `SourceComparisonQueriesTests`
- `LiveScoreLiveStateParserTests` (golden), `LiveScoreLiveClientTests`, `LivePickStatusEvaluatorTests`
- `ImpliedGoalExpectationSolverTests`, `InPlayProbabilityModelTests`, `LiveRecommendationServiceTests`
- `LiveMatchPollingServiceTests` (fake clock + fake client), `LiveSettlementServiceTests`, `LiveModelEvaluationServiceTests`
- (Phase 5) `SportyBetLiveEventParserTests` (golden), `SportyBetLiveOddsClientTests`

---

## 10. Spike Results & Soak Notes (fill in during work)

| Item | Result | Date |
|---|---|---|
| S1 — LiveScore live-only endpoint available? Payload size? | _pending_ | |
| S1 — `Eps` formats observed | _pending_ | |
| S1 — Red-card fields present? | _pending_ | |
| S2 — SportyBet live endpoint shape | _pending_ | |
| S2 — Works from Railway at 1 req/min for 30 min? | _pending_ | |
| S2 — Terms review conclusion | _pending_ | |
| Soak — worker CPU / RAM delta | _pending_ | |
| Soak — rows/day per new table | _pending_ | |

---

## Done When

- [ ] `/Admin/SourceComparison` shows every match with the source's initial pick, the app pick, highlighted disagreements, and a settled head-to-head scoreboard.
- [ ] `/Admin/Live` tracks all published picks live with correct statuses, and settles them at full time.
- [ ] The in-play model logs and settles shadow samples/recs daily, with per-market gate status visible.
- [ ] (If S2 passes) live SportyBet prices attach to recs without ever triggering a booking cooldown.
- [ ] All verification in Phase X passes, and Railway usage stays within the §3 budget.
