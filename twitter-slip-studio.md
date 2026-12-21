# Implementation Plan: Diagnostics-Gated Twitter Slip Studio (`/Admin/TwitterStudio`)

> **Project Type:** `WEB` (ASP.NET Core / .NET 10, EF Core + PostgreSQL/Neon, Razor Pages, Client-Side Canvas Card Renderer)  
> **Plan Slug:** `twitter-slip-studio.md`  
> **Status:** ✅ Implemented & Verified (Ready for Deployment / Migration)

---

## 1. Overview & Locked Product Decisions

### Goal
Build a private, owner-only **Twitter Slip Studio** (`/Admin/TwitterStudio`) inside MatchPredictor that turns live Diagnostics telemetry (30-day confidence calibration, bookmaker disagreement regimes, cold/hot league slices, risk auditor flags, and statistical signal coverage) into **3 daily curated promotional tickets**, books them cleanly on SportyBet, tracks settled Twitter ticket P&L & streaks, and outputs **copy-paste tweet text + downloadable/copyable high-contrast PNG slip cards** (pre-match and post-match "GREEN TICKET ✅" recaps).

### Locked Decisions (From Discovery)
1. **Daily Ticket Menu (Trust & Growth Mix):**
   - **Daily Safe (`2.0x–3.0x`)** — 3 to 5 legs, highest hit-rate showcase ticket.
   - **Smart Acca (`5.0x–10.0x`)** — 5 to 8 legs, balanced engagement/retweet ticket.
   - **Value Single (`2.2x–3.8x`)** — 1 leg, taps positive-ROI `<50%` / Draw & value-edge pockets.
2. **Hosting & Access:** Built into MatchPredictor as an owner-only Admin cockpit page (`/Admin/TwitterStudio`) gated by `[PrivateSelectionsAuth]` (invisible 404 without valid passkey/cookie), integrated into the existing owner nav switch alongside `/Admin/Operations` and `/Admin/Selections`.
3. **Publishing Mode:** Manual posting workflow — one-click **Copy Tweet**, **Download PNG Card**, **Copy PNG to Clipboard**, and **Weekly Verified Recap** generator (no X API keys or automated posting required).

---

## 2. Success Criteria

1. **Zero Diagnostics Leaks:** Generated tickets strictly exclude `RecommendPublish == false`, `RiskLevel == "High"`, active `ColdPocketSuppressionProfiles`, 30d `IsColdPocket` `(Market, League)` slices, and `HighDivergence (> +10%)` or `ModelBelowBookmaker (< -5%)` accumulator legs.
2. **Deterministic & Fast:** Slate curation runs deterministically in `< 500ms` (excluding SportyBet HTTP booking) with zero LLM API cost and full explainability ("Diagnostics Receipt" stored per ticket).
3. **Clean SportyBet Booking:** Auto-books all 3 tickets via `ISportyBetBookingService`, with safe 1-pass alias-override retry (`ConfirmedSportyBetEventId`) on token-matched unresolved fixtures so booked slips target `0` skipped legs.
4. **Independent Ledger & Auto-Settlement:** Persisted in dedicated `TwitterPromoTickets` / `TwitterPromoTicketLegs` tables (zero interference with `OperationsTicketRecords` / AI Tipster memory) and auto-settled nightly inside `ErrorAttributionService` plus an on-demand **Settle Pending** button.
5. **Share-Ready Social Assets:** Crisp `@2x` HiDPI PNG cards (`1200px` wide) rendered client-side via HTML5 Canvas (zero server native graphics dependencies) with pre-match and settled-win states, strict Purple Ban compliance (obsidian `#0B0F14`, emerald `#10B981`, amber `#F59E0B`, coral `#F97316`), and copy-ready tweet drafts (`≤ 280` chars compact mode + full breakdown mode).

---

## 3. Architecture & Data Flow

```text
Live Neon DB (Predictions + PredictionOddsSnapshots + ForecastObservations
              + ColdPocketSuppressionProfiles + BiasSliceReports)
        │
        ▼
ITwitterSlipCurationService (Deterministic Diagnostics-Gated Engine)
  ├── 1. Hard Diagnostics Filter (Risk, Cold Pockets, Disagreement Bounds, Kickoff Buffer, Steam Check)
  ├── 2. Signal Scoring (Calibrated Prob, Stat/Dixon-Coles Backing, Hot-League Bonus, Calibration Weight)
  ├── 3. Ticket Optimizers (DP Log-Odds Optimizer for Safe 2x–3x & Smart Acca 5x–10x; Value Edge Ranker for Single)
  ├── 4. ISportyBetBookingService (+ 1-pass safe alias retry)
  ├── 5. Persist to TwitterPromoTickets / TwitterPromoTicketLegs
  └── 6. Generate Pre-Match & Post-Match Tweet Templates + Diagnostics Receipt
        │
        ├──► ErrorAttributionService (Nightly) + Studio "Settle Now" → Auto-settles pending legs/tickets
        └──► /Admin/TwitterStudio (Razor Page + twitter-card-renderer.js)
               ├── Live Pre-Match Cards + Copy Tweet + Download/Copy PNG
               ├── Diagnostics Filter Audit Strip (shows how many traps were stripped)
               └── 30-Day Twitter Ledger + Streak Stats + Weekly Recap Tweet Generator
```

---

## 4. Database Schema Design (`database-architect`)

One additive, reversible EF Core migration: `AddTwitterPromoTickets`.

### `TwitterPromoTickets`
| Column | Type | Notes |
|---|---|---|
| `Id` | `int` (PK) | Identity |
| `SlateDate` | `DateOnly` | Indexed (`IX_TwitterPromoTickets_SlateDate_SlotKind`) |
| `SlotKind` | `varchar(32)` | `"DailySafe"`, `"SmartAcca"`, `"ValueSingle"` |
| `Title` | `varchar(120)` | e.g., `"Daily Safe · 2.42x"` |
| `Status` | `varchar(24)` | `"Pending"`, `"Won"`, `"Lost"`, `"Void"`, `"Skipped"` (Indexed) |
| `CombinedOdds` | `decimal(10,3)` | Product of leg decimal odds |
| `EstimatedHitProbability` | `decimal(6,4)` | Joint calibrated hit probability |
| `LegCount` | `int` | Number of legs |
| `BookingCode` | `varchar(32)` | Nullable SportyBet code |
| `BookingUrl` | `varchar(256)` | Nullable SportyBet share URL |
| `BookedCount` | `int` | Legs confirmed on SportyBet |
| `DiagnosticsReceiptJson` | `text` | JSON summary of gates passed (cold pockets blocked, max bookmaker gap, stat coverage %, hot slices used) |
| `PreMatchTweetText` | `text` | Persisted snapshot of generated tweet |
| `IsPostedToTwitter` | `bool` | Manual toggle so you can mark which slips you actually tweeted (filters your public Twitter track record accurately!) |
| `PostedAtUtc` | `timestamptz?` | Timestamp when marked posted |
| `CreatedAtUtc` | `timestamptz` | Generation timestamp |
| `SettledAtUtc` | `timestamptz?` | Settlement timestamp |
| `RealizedUnitsPnl` | `decimal(10,2)?` | Flat 1.0u P&L (`+(odds - 1)` on Won, `-1.00` on Lost, `0` on Void) |

### `TwitterPromoTicketLegs`
| Column | Type | Notes |
|---|---|---|
| `Id` | `int` (PK) | Identity |
| `TwitterPromoTicketId` | `int` (FK) | Cascade delete to `TwitterPromoTickets` |
| `PredictionId` | `int` | Link to `Predictions.Id` |
| `FixtureKey` | `varchar(200)` | Used for sibling-revision settlement fallback |
| `HomeTeam` / `AwayTeam` / `League` | `varchar(...)` | Display metadata |
| `KickoffUtc` | `timestamptz?` | Kickoff time |
| `KickoffLocalLabel` | `varchar(16)` | Local `HH:mm` |
| `MarketCategory` | `varchar(48)` | e.g., `DoubleChance`, `Over1.5Goals` |
| `PredictedOutcome` | `varchar(64)` | e.g., `1X`, `Over 1.5`, `Draw` |
| `DecimalOdds` | `decimal(10,3)` | Quoted odds |
| `CalibratedProbability` | `decimal(6,4)` | Model calibrated probability |
| `BookmakerProbability` | `decimal(6,4)?` | De-vigged bookmaker probability |
| `HasStatisticalSignal` | `bool` | Whether Dixon-Coles/Statistical signal backed this leg |
| `IsHotLeagueSlice` | `bool` | Whether `(Market, League)` had positive 30d ROI (`n ≥ 15`) |
| `Status` | `varchar(24)` | `"Pending"`, `"Won"`, `"Lost"`, `"Void"` |
| `SettledScore` | `varchar(32)?` | Final score (or `HT x:y (FT a:b)` for `Over0.5HT`) |
| `SettledAtUtc` | `timestamptz?` | Leg settlement timestamp |

---

## 5. Diagnostics-Gated Selection Rules (`backend-specialist`)

| Ticket Slot | Target Odds | Legs | Probability Floor | Allowed Markets | Diagnostics Gates |
|---|---|---|---|---|---|
| **Daily Safe** | `2.00x – 3.00x` | `3 – 5` | `≥ 78%` (fallback `≥ 75%`) | `DoubleChance`, `Over1.5Goals`, `StraightWin`, max 1 `Over0.5HT` | Zero cold pockets; Risk ≠ High/Blocked; Bookmaker gap `-3%..+7%`; No negative steam (`> +8%` odds drift); Prefer statistical backing + hot slices; DP optimizer maximizes `∏ p_est` inside `[2.00x, 3.00x]`. |
| **Smart Acca** | `5.00x – 10.00x` | `5 – 8` | `≥ 72%` (fallback `≥ 68%`) | Anchor markets + `Under2.5Goals`; `Over2.5Goals` / `BothTeamsScore` **only** if in a positive-ROI 30d slice (`n ≥ 15`) | Same hard gates as Daily Safe; max 2 legs overlap with Daily Safe when slate allows; DP optimizer maximizes `∏ p_est` inside `[5.00x, 10.00x]`. |
| **Value Single** | `2.20x – 3.80x` | `1` | `≥ 30%` (`Draw`) or `≥ 45%` (other markets) | `Draw`, `StraightWin`, `Under2.5Goals`, `BothTeamsScore`, `Over2.5Goals` | Zero cold pockets; Risk ≠ High/Blocked; Positive model edge vs bookmaker (`+2%` to `+9.5%`, avoiding `> +10%` `HighDivergence` trap); Strong bonus for positive-ROI 30d `Market\|League` slice (`n ≥ 15`) and statistical backing. |

- **No-Force Discipline:** If today's board has too few clean fixtures to satisfy a slot honestly (e.g., quiet midweek slate), that slot records `"Skipped"` with a clear reason instead of padding with cold-pocket or low-confidence traps.

---

## 6. File Structure & Task Breakdown

| Task ID | Name | Agent & Skills | Files | Verification (`INPUT → OUTPUT → VERIFY`) |
|---|---|---|---|---|
| **T1** | Domain models, DTOs & interfaces | `backend-specialist` (`clean-code`) | `MatchPredictor.Domain/Models/TwitterPromoModels.cs`, `MatchPredictor.Domain/Interfaces/ITwitterSlipCurationService.cs` | Models compile cleanly with full XML/typing; zero coupling to `OperationsTicketRecord`. |
| **T2** | EF Core DbSets, fluent config & migration | `database-architect` (`database-design`) | `MatchPredictor.Infrastructure/Persistence/ApplicationDbContext.cs`, `MatchPredictor.Infrastructure/Migrations/*_AddTwitterPromoTickets.cs` | `dotnet ef migrations add` / build succeeds; indexes on `(SlateDate, SlotKind)` and `Status`; reversible `Down()`. |
| **T3** | Diagnostics-gated curation, booking & settlement service | `backend-specialist` (`clean-code`) | `MatchPredictor.Application/Services/TwitterSlipCurationService.cs`, `MatchPredictor.Application/Helpers/TwitterTweetFormatter.cs`, `MatchPredictor.Infrastructure/Services/ErrorAttributionService.cs`, `MatchPredictor.Web/Program.cs` | Deterministic curation respects all diagnostics filters; safe 1-pass alias retry books cleanly; settlement handles sibling revisions, `Over0.5HT` HT score display, and void odds recalculation. |
| **T4** | Admin auth wiring & Razor Page backend | `backend-specialist` (`api-patterns`) | `MatchPredictor.Web/Middleware/AdminUsageBasicAuthMiddleware.cs`, `MatchPredictor.Web/Pages/Admin/TwitterStudio.cshtml.cs`, `MatchPredictor.Web/Pages/Admin/Operations.cshtml`, `MatchPredictor.Web/Pages/Admin/Selections.cshtml` | `/Admin/TwitterStudio` protected by `[PrivateSelectionsAuth]` (404 unauthenticated); handlers for `Generate`, `RegenerateSlot`, `TogglePosted`, `SettlePending`. |
| **T5** | Twitter Studio UI + Canvas Shareable PNG Card Renderer | `frontend-specialist` (`frontend-design`, `clean-code`) | `MatchPredictor.Web/Pages/Admin/TwitterStudio.cshtml`, `MatchPredictor.Web/wwwroot/js/twitter-card-renderer.js` | Pre-match & Won recap `@2x` PNG export + Copy Image + Copy Tweet + Weekly Record Recap; zero purple/violet hues; responsive mobile/desktop layout; `prefers-reduced-motion` compliant. |
| **T6** | Unit & Integration Tests | `test-engineer` (`testing-patterns`) | `MatchPredictor.Tests.Unit/TwitterSlipCurationServiceTests.cs`, `MatchPredictor.Tests.Integration/TwitterStudioIntegrationTests.cs` | Tests verify: cold pocket exclusion, `> +10%` divergence exclusion, High-Risk exclusion, DP target-odds accuracy, Value Single edge gate, sibling-revision settlement, and 404 auth guard. |

---

## 7. Phase X: Final Verification Checklist

- [x] `dotnet build MatchPredictor.Web/MatchPredictor.Web.csproj` succeeds with 0 errors and 0 warnings.
- [x] `dotnet test MatchPredictor.Tests.Unit` passes 100% (**593 / 593 passed**, including `TwitterTweetFormatterTests`).
- [x] `dotnet test MatchPredictor.Tests.Integration` targeted suite passes 100% (**18 / 18 passed**, including `TwitterStudioIntegrationTests`, `AdminUsageBasicAuthMiddlewareTests`, `OperationsPageTests`, and `ErrorAttributionServiceTests`).
- [x] Security & Quality audit (`python3 .agent/skills/vulnerability-scanner/scripts/security_scan.py .`) passes with zero new vulnerabilities, zero `innerHTML` usage in `twitter-card-renderer.js`, and zero leaked secrets.
- [x] Design compliance check: Purple Ban CLEAN (`#090D12` obsidian, `#10B981` emerald, `#F59E0B` amber, `#F97316` coral), `node --check twitter-card-renderer.js` syntax verified, responsive mobile & desktop layout, `prefers-reduced-motion` compliant.
- [x] EF Core migration (`20261221160220_AddTwitterPromoTickets`) generated and reviewed (reversible `Down()`, unique `(SlateDate, SlotKind)` index, FK cascade delete).

## ✅ PHASE X COMPLETE
- Build: ✅ Pass (0 errors, 0 warnings)
- Unit Tests: ✅ Pass (593/593)
- Integration Tests: ✅ Pass (18/18)
- Security & Purple Ban: ✅ Pass
- Date: 2026-12-21
