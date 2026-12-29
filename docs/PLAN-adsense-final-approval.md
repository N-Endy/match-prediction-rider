# Implementation Plan: Full Google AdSense Compliance, Interactive Tools & Approval Roadmap

**Plan File:** `docs/PLAN-adsense-final-approval.md`  
**Audit Baseline Commit:** `08f07bc` (`ai-plan`)  
**Project Type:** WEB (ASP.NET Core .NET 10 Razor Pages + PostgreSQL)  
**Primary Agents:** `project-planner`, `seo-specialist`, `frontend-specialist`, `backend-specialist`  
**Key Skills:** `seo-fundamentals`, `frontend-design`, `clean-code`, `api-patterns`

---

## 1. Executive Audit Diagnosis (Why the Resubmission Was Rejected)

Google AdSense rejected `matchpredictor.dev` again under **"Low value content"** with three explicit criteria:
1. *Provides authentic, high-quality information, tools, or services.*
2. *Exhibits ongoing curation and structural maintenance.*
3. *Generates and sustains genuine user interest.*

A full code-level audit of `MatchPredictor.Web` on `HEAD` (`08f07bc`) combined with your live GA4 metrics (**21 active users, -4.5%; 13 new users, -7.1%; 88 sessions, -44.1%; 410 views, -41.4%**) reveals **five concrete blockers** — several of which were still active in production HTML on every single page:

| # | Severity | Blocker Found in Live Code / Metrics | Exact Location |
|---|---|---|---|
| **1** | **P0 (Fatal)** | **Unlicensed live sports streaming embed (`sportsrc.org`) loaded on every page** — direct Google Publisher Policy violation (copyright-infringing stream facilitation). | [`_Layout.cshtml#L284-L285`](../MatchPredictor.Web/Pages/Shared/_Layout.cshtml), [`_StreamModal.cshtml`](../MatchPredictor.Web/Pages/Shared/_StreamModal.cshtml), [`livestream.js`](../MatchPredictor.Web/wwwroot/js/livestream.js), [`_PredictionCard.cshtml#L107-L115`](../MatchPredictor.Web/Pages/Shared/_PredictionCard.cshtml), [`Privacy.cshtml#L157`](../MatchPredictor.Web/Pages/Privacy.cshtml) |
| **2** | **P0 (Fatal)** | **Personal bank account transfer modal + *"help you win today"* / *"cash out today"* copy embedded on every page** via navbar "Tip Creator" button — major YMYL / tipster red flag. | [`_Layout.cshtml#L198-L250`](../MatchPredictor.Web/Pages/Shared/_Layout.cshtml), [`_SupportModal.cshtml`](../MatchPredictor.Web/Pages/Shared/_SupportModal.cshtml), [`_SupportCard.cshtml`](../MatchPredictor.Web/Pages/Shared/_SupportCard.cshtml) |
| **3** | **P0 (High)** | **Open `/aichat` welcome screen still contains betting/rollover copy + unprotected `/aitipster` URL:** With AI Chat password turned off on Railway, visitors & reviewers now land directly on `AiChat.cshtml` copy reading *"Your grounded AI betting analyst"*, *"Slip & Acca Builder"*, *"₦1k → ₦100k Rollover Plan"*, and *"Safe 2.0-Odds Banker Slip"*. Separately, `/aitipster` is publicly reachable without auth and advertises *"AI Tipster Pro · Institutional Betslips & Bankroll Engine"* and *"SportyBet Booking Code"*. | [`AiChat.cshtml#L94-L115`](../MatchPredictor.Web/Pages/AiChat.cshtml), [`_Layout.cshtml#L193`](../MatchPredictor.Web/Pages/Shared/_Layout.cshtml), [`AiTipster.cshtml`](../MatchPredictor.Web/Pages/AiTipster.cshtml), [`AdminUsageBasicAuthMiddleware.cs`](../MatchPredictor.Web/Middleware/AdminUsageBasicAuthMiddleware.cs) |
| **4** | **P0 (High)** | **Premature manual `<ins class="adsbygoogle">` ad slots & empty `"Advertisement"` placeholder boxes active in Production** (`EnableAdUnits: true`), including on empty market pages; plus `<head>` verification script is incorrectly coupled to `EnableAdUnits`. | [`appsettings.Production.json#L28`](../MatchPredictor.Web/appsettings.Production.json), [`appsettings.json#L20`](../MatchPredictor.Web/appsettings.json), [`_Layout.cshtml#L127`](../MatchPredictor.Web/Pages/Shared/_Layout.cshtml), [`_AdBanner.cshtml`](../MatchPredictor.Web/Pages/Shared/_AdBanner.cshtml), [`Index.cshtml#L238`](../MatchPredictor.Web/Pages/Index.cshtml) |
| **5** | **P0/P1** | **Gambling/tipster terminology still prominent on `/betslips` even in review-safe mode** (`Rollover`, `Banker`, `Smart Acca (8x–20x)`, `Bet Builder (SGM)`, `Ladder`, `Booked`, raw booking codes, `SportyBet` in Privacy/Manifest). | [`Betslips.cshtml`](../MatchPredictor.Web/Pages/Betslips.cshtml), [`_BetslipCard.cshtml`](../MatchPredictor.Web/Pages/Shared/_BetslipCard.cshtml), [`_BetslipRecordCard.cshtml`](../MatchPredictor.Web/Pages/Shared/_BetslipRecordCard.cshtml), [`Privacy.cshtml`](../MatchPredictor.Web/Pages/Privacy.cshtml), [`manifest.webmanifest`](../MatchPredictor.Web/wwwroot/manifest.webmanifest) |
| **6** | **P1** | **Thin/empty market pages, sitemap duplication, and short guides (~450–500 words each):** `Over15`, `Over05Ht`, and `DoubleChance` have zero explainer text; `MatchResult` and `Goals` duplicate cards/explainers in `sitemap.xml`; 15 guides average ~450–500 words with no interactive tools or visual data tables. | [`Over15.cshtml`](../MatchPredictor.Web/Pages/Predictions/Over15.cshtml), [`Over05Ht.cshtml`](../MatchPredictor.Web/Pages/Predictions/Over05Ht.cshtml), [`DoubleChance.cshtml`](../MatchPredictor.Web/Pages/Predictions/DoubleChance.cshtml), [`Program.cs#L549-L558`](../MatchPredictor.Web/Program.cs), [`GuideContentService.cs`](../MatchPredictor.Web/Services/GuideContentService.cs) |
| **7** | **P1 (Non-Code)** | **Very low & declining user interest (21 active users / 28 days) + overly broad GA4 Consent Mode default:** GA4 defaults `analytics_storage: 'denied'` globally (under-counting non-EEA users), and overall organic search demand is currently too low to pass Google's *"sustained genuine user interest"* threshold. | [`_Layout.cshtml#L92-L100`](../MatchPredictor.Web/Pages/Shared/_Layout.cshtml), Google Search Console, GA4, Distribution/Content Strategy |

---

## 2. Success Criteria (Definition of Ready for Re-Submission)

- [ ] **Zero Policy Violations in Rendered HTML:** Zero references to `sportsrc.org`, live stream modals, personal bank accounts (`1401602266`, `1100979917`), *"help you win"*, or *"cash out"* anywhere in public views or JS.
- [ ] **100% Open, Clean Public Navigation:** Every navbar & footer link resolves to a rich, publicly accessible HTTP 200 page (automatically hide `/aichat` from nav if password-gated, and sanitize `/aichat` welcome/chips in review-safe mode when open; `/aitipster` gated behind admin auth).
- [ ] **Bet Builder Removed:** All public Bet Builder / SGM jump pills, board sections, record tabs, and card badges removed from `/betslips`.
- [ ] **Clean AdSense Verification Setup:** `<meta name="google-adsense-account">` and `<head>` `adsbygoogle.js` script load cleanly while `EnableAdUnits = false` suppresses all manual `<ins>` slots and `.mp-ad-fallback` boxes until approval.
- [ ] **Review-Safe Selections UX:** In `ReviewSafePublicUi` mode, `/betslips` uses neutral, beginner-friendly analytics labels with zero booking codes, zero `Booked` badges, and zero `SportyBet` mentions.
- [ ] **3 Interactive Public Tools Live at `/tools`:** Poisson/Dixon-Coles Scoreline Calculator, No-Vig Fair Odds & Margin Calculator (Proportional / Power / Shin), and Brier Score & Calibration Evaluator — each with Schema.org `WebApplication` + `FAQPage` markup and full educational walkthroughs.
- [ ] **Zero Thin/Duplicate Indexed Pages:** All 8 market pages have unique explainers + rich `_EmptyMarketFallback.cshtml`; `/predictions/matchresult` and `/predictions/goals` excluded from `sitemap.xml` with `noindex, follow`; top evergreen guides expanded to 1,100–1,500+ words with data tables and cross-links to `/tools`.
- [ ] **Traffic & Crawl Readiness Gate Cleared:** Wait **3–4 weeks** post-deployment; confirm Google Search Console shows **25+ indexed URLs** (including `/tools/*` and `/guides/*`) with zero crawl/policy errors and measurable upward organic traffic before clicking **Request Review**.

---

## 3. Tech Stack & Architecture Notes

- **Framework:** ASP.NET Core (.NET 10) Razor Pages (`MatchPredictor.Web`)
- **Interactive Tools (`/tools/*`):** Server-rendered Razor Pages with zero-dependency, instant client-side TypeScript/Vanilla JS math (mirroring the exact algorithms in [`DixonColesModel.cs`](../MatchPredictor.Infrastructure/Statistics/DixonColesModel.cs), [`OddsMath.cs`](../MatchPredictor.Infrastructure/Statistics/OddsMath.cs), and [`SourceMarketDeVig.cs`](../MatchPredictor.Infrastructure/Statistics/SourceMarketDeVig.cs)) so tools work instantaneously, remain cacheable via `PublicPageOutputCachePolicy`, and incur zero server/DB load.
- **Configuration Flags:** Decouple `AdSense:ClientId` (verification `<head>` script + `<meta>`) from `AdSense:EnableAdUnits` (manual `<ins>` display slots).

---

## 4. Target File Structure Changes

```text
MatchPredictor.Web/
├── Pages/
│   ├── Tools/                                # NEW: High-value interactive utility hub
│   │   ├── Index.cshtml / .cs                # /tools — Football Analytics Tools Hub
│   │   ├── PoissonCalculator.cshtml / .cs    # /tools/poisson-calculator
│   │   ├── FairOddsCalculator.cshtml / .cs   # /tools/fair-odds-calculator
│   │   └── CalibrationCalculator.cshtml / .cs# /tools/calibration-calculator
│   ├── Shared/
│   │   ├── _Layout.cshtml                    # Remove stream modal, Tip Creator; only show /aichat in nav when login not required; decouple head AdSense script; region-scope GA consent; add Tools nav link
│   │   ├── _AdBanner.cshtml                  # Remove .mp-ad-fallback placeholder; keep EnableAdUnits gate
│   │   ├── _PredictionCard.cshtml            # Remove Watch Live stream button
│   │   ├── _BetslipCard.cshtml               # Complete reviewSafe sanitization (hide booking code/Booked/betting jargon)
│   │   ├── _BetslipRecordCard.cshtml         # Complete reviewSafe sanitization
│   │   ├── _EmptyMarketFallback.cshtml       # NEW: Rich settled recap + calculator/guide CTA when 0 active picks
│   │   ├── _ExplainerOver15.cshtml           # NEW: Original explainer for Over 1.5 Goals
│   │   ├── _ExplainerOver05Ht.cshtml         # NEW: Original explainer for Over 0.5 Half-Time
│   │   ├── _ExplainerDoubleChance.cshtml     # NEW: Original explainer for Double Chance
│   │   ├── _StreamModal.cshtml               # DELETE
│   │   ├── _SupportModal.cshtml              # DELETE / remove bank transfer solicitation
│   │   └── _SupportCard.cshtml               # DELETE / remove bank transfer solicitation
│   ├── Predictions/
│   │   ├── Over15.cshtml / Over05Ht.cshtml / DoubleChance.cshtml  # Add explainers + empty fallback + HideAds on empty
│   │   ├── BTTS.cshtml / StraightWin.cshtml / Over2.cshtml / Under2.cshtml / Draw.cshtml # Add empty fallback + HideAds on empty
│   │   └── MatchResult.cshtml / Goals.cshtml # Add ViewData["Robots"] = "noindex, follow"
│   ├── AiChat.cshtml                         # Sanitize welcome hero, prompt chips, and in-play copy in reviewSafe mode
│   ├── Betslips.cshtml                       # Remove Bet Builder section/pill/tab; sanitize remaining headings/pills/tabs in reviewSafe mode + add explainer
│   ├── Index.cshtml                          # Remove manual _AdBanner; feature Tools hub + clean CTAs
│   ├── Privacy.cshtml / Terms.cshtml / Faq.cshtml # Remove SportSRC, SportyBet, AI Chat public refs; update dates
│   └── Guides/Details.cshtml                 # Move AI-assisted disclosure to clean footer methodology note
├── Middleware/
│   └── AdminUsageBasicAuthMiddleware.cs      # Protect /aitipster behind admin auth
├── Services/
│   └── GuideContentService.cs                # Deepen top guides to 1,200+ words with tables, worked examples, tool links
├── Program.cs                                # Update /sitemap.xml (add /tools/*, remove duplicate hub URLs)
├── appsettings.json & appsettings.Production.json # Set AdSense:EnableAdUnits = false until approved
└── wwwroot/
    ├── js/
    │   ├── livestream.js                     # DELETE
    │   └── tools-calculators.js              # NEW: Dixon-Coles, Shin/Power/Proportional de-vig, Brier/Reliability engine
    ├── robots.txt                            # Disallow /aichat, /aitipster, /ScrapeStatus
    └── manifest.webmanifest                  # Update description ("Daily football analytics, probability models, and statistical tools.")
```

---

## 5. Prioritized Task Breakdown

### Phase 1: Hard Policy Blocker Removal (P0 — Do First)
*Goal: Eliminate every policy violation that can trigger automatic or manual AdSense rejection.*

- **Task 1.1: Remove `sportsrc.org` Live-Streaming Widget Completely**
  - **Agent:** `frontend-specialist` · **Skills:** `clean-code` · **Priority:** P0 · **Deps:** None
  - **INPUT:** `_Layout.cshtml`, `_PredictionCard.cshtml`, `_StreamModal.cshtml`, `wwwroot/js/livestream.js`, `Privacy.cshtml`
  - **OUTPUT:** Remove `_StreamModal` partial & `livestream.js` script from `_Layout.cshtml`; remove `.btn-watch-stream` from `_PredictionCard.cshtml`; delete `_StreamModal.cshtml` and `livestream.js`; remove `SportSRC` bullet from `Privacy.cshtml`.
  - **VERIFY:** `grep -ri "sportsrc\|livestream\|btn-watch-stream" MatchPredictor.Web` returns 0 matches.

- **Task 1.2: Remove Personal Bank Transfer "Tip Creator" Modal & Solicitation Copy**
  - **Agent:** `frontend-specialist` · **Skills:** `clean-code` · **Priority:** P0 · **Deps:** None
  - **INPUT:** `_Layout.cshtml`, `_SupportModal.cshtml`, `_SupportCard.cshtml`, `wwwroot/js/site.js` (any modal click handlers)
  - **OUTPUT:** Remove `#openSupportModalBtn` and `<partial name="_SupportModal" />` from `_Layout.cshtml`; delete `_SupportModal.cshtml` and `_SupportCard.cshtml`; remove dead support modal JS listeners in `site.js`.
  - **VERIFY:** `grep -ri "1401602266\|1100979917\|help you win\|cash out today\|openSupportModalBtn" MatchPredictor.Web` returns 0 matches.

- **Task 1.3: Guard `/aichat` Nav Link & Sanitize Open AI Chat + Lock Down `/aitipster`**
  - **Agent:** `backend-specialist` & `frontend-specialist` · **Skills:** `clean-code` · **Priority:** P0 · **Deps:** None
  - **INPUT:** `_Layout.cshtml`, `AiChat.cshtml`, `AdminUsageBasicAuthMiddleware.cs`, `wwwroot/robots.txt`
  - **OUTPUT:**
    1. In `_Layout.cshtml`, inject `IAiChatAuthTicketService` and only render the `/aichat` nav link when `!authTicketService.IsLoginRequired` (so if password gating is ever re-enabled, crawlers/reviewers never hit a login wall from the navbar; when open via Railway env vars, visitors can use it freely).
    2. In `AiChat.cshtml`, apply `reviewSafe` copy sanitization when `ReviewSafePublicUi == true`: replace *"Your grounded AI betting analyst"* → *"Your grounded AI football statistics analyst"*, *"Slip & Acca Builder"* → *"Match & Market Explorer"*, remove *"₦1k → ₦100k Rollover Plan"* and *"Safe 2.0-Odds Banker Slip"* chips in favor of analytical match/market exploration prompts, and replace *"Bet live directly on bookmaker"* with *"Live In-Play · Match currently underway"*.
    3. Gate `"/aitipster"` in `AdminUsageBasicAuthMiddleware` behind the `AiTipsterRequireLogin` Railway env var (default `true`, matching `AiChatRequireLogin`, supporting aliases `AI_TIPSTER_REQUIRE_LOGIN`, `AITIPSTER_REQUIRE_LOGIN`, `AiTipster__RequireLogin`).
    4. Add `Disallow: /aitipster` and `Disallow: /ScrapeStatus` to `wwwroot/robots.txt` (keep `/aichat` as `noindex, follow`).
  - **VERIFY:** Integration test confirms `GET /aitipster` returns `401 Unauthorized` anonymously; rendered `/aichat` in `ReviewSafePublicUi=true` mode contains zero occurrences of `betting analyst`, `Rollover Plan`, `Banker Slip`, or `bookmaker`.

- **Task 1.4: Fix AdSense Script Coupling & Suppress Manual Ad Units Until Approval**
  - **Agent:** `frontend-specialist` · **Skills:** `clean-code`, `seo-fundamentals` · **Priority:** P0 · **Deps:** None
  - **INPUT:** `_Layout.cshtml`, `_AdBanner.cshtml`, `Index.cshtml`, `appsettings.json`, `appsettings.Production.json`
  - **OUTPUT:**
    1. In `_Layout.cshtml`, emit `<script async src="https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js?client=@adClientId" crossorigin="anonymous"></script>` whenever `!string.IsNullOrWhiteSpace(adClientId)` (NOT gated on `enableAdUnits`).
    2. Set `"EnableAdUnits": false` in `appsettings.json` and `appsettings.Production.json` (remember to also set `ENABLE_AD_UNITS=false` in Railway env vars).
    3. Remove `<div class="mp-ad-fallback"><span>Advertisement</span></div>` from `_AdBanner.cshtml` and remove the redundant manual `<partial name="_AdBanner" />` block from `Index.cshtml`.
    4. Set `ViewData["HideAds"] = true;` on prediction pages whenever `Model.VisibleMatchCount == 0`.
  - **VERIFY:** Rendered HTML on `/`, `/guides`, and `/predictions/btts` contains the `<head>` verification `<meta>` and `adsbygoogle.js` script, and **zero** `<ins class="adsbygoogle">` or `"Advertisement"` fallback elements.

---

### Phase 2: Complete Review-Safe Sanitization of `/betslips`, Homepage & Legal Pages (P0/P1)
*Goal: Ensure every visible page reads as an authentic sports statistics & probability modeling publication — intuitive for beginners, free of tipster/bookmaker red flags.*

- **Task 2.1: Remove Bet Builder & Full Review-Safe Sanitization of `/betslips`, `_BetslipCard`, and `_BetslipRecordCard`**
  - **Agent:** `frontend-specialist` · **Skills:** `frontend-design`, `clean-code` · **Priority:** P0 · **Deps:** None
  - **INPUT:** `Betslips.cshtml`, `Betslips.cshtml.cs`, `_BetslipCard.cshtml`, `_BetslipRecordCard.cshtml`, `BetslipDisplayHelper.cs`, `Index.cshtml`
  - **OUTPUT:**
    1. **Remove Bet Builder** from public `/betslips`: remove the `Bet Builder` jump pill, `#section-bet-builder` board section, `Bet Builder` Records tab, and `BetBuilderSlip` loading on `Betslips.cshtml` / `Betslips.cshtml.cs`, plus remove `Bet Builder Guide` UI from `_BetslipCard.cshtml`.
    2. When `reviewSafe == true` (or `enableBooking == false`):
       - Hide `Model.BookingCode` / Copy button / `"Booked"` metric & badge / `"Open in SportyBet"` completely.
       - Replace betting jargon headings & jump pills with plain-English analytics labels (`Rollover` → `Top Anchor Pick`, `Banker` → `High-Confidence Consensus`, `Smart Acca` → `Multi-Match Portfolio`, `Ladder` → `Tiered Probability Lists`, `AI Draws` → `Draw Value Watchlist`, `total odds` → `combined index`).
       - Replace `"Slip won"` / `"Slip lost"` with `"All legs landed"` / `"Missed leg"` in record cards.
    3. Add a concise **How Selection Lists Work** explainer section at the bottom of `Betslips.cshtml` so the page has permanent editorial context even between runs.
    4. Update `Index.cshtml` Hero CTA from `"View Curated Slips"` → `"Interactive Tools"` and `"Selection Lists"`, and update `manifest.webmanifest` description.
  - **VERIFY:** Smoke test `GET /betslips` in default (`ReviewSafePublicUi=true, EnableBooking=false`) mode confirms zero occurrences of `SportyBet`, `Bet Builder`, `Smart Acca`, `Banker`, `Rollover`, or `BookingCode`.

- **Task 2.2: Align `Privacy.cshtml`, `Terms.cshtml`, and `Faq.cshtml` With Current Product**
  - **Agent:** `frontend-specialist` · **Skills:** `seo-fundamentals`, `clean-code` · **Priority:** P1 · **Deps:** Tasks 1.1, 1.3, 2.1
  - **INPUT:** `Privacy.cshtml`, `Terms.cshtml`, `Faq.cshtml`
  - **OUTPUT:**
    1. Remove `SportSRC` completely; condition or remove `SportyBet` and public `AI Chat` sections in `Privacy.cshtml` when booking/public chat is disabled; update effective date to December 2026.
    2. Update `Faq.cshtml` and `Terms.cshtml` to highlight the `/tools` calculators, `/guides` library, and neutral selection-list terminology.
  - **VERIFY:** Read rendered `/Privacy`, `/terms`, `/faq` — 100% consistent with live features, zero stale SportSRC/SportyBet promises.

---

### Phase 3: Build High-Value Interactive Public Tools (`/tools`) (P1 — Core Value & SEO Traffic Engine)
*Goal: Provide genuine, free, login-free interactive football analytics tools that satisfy AdSense's "authentic tools/services" standard and capture evergreen Google Search traffic.*

- **Task 3.1: Build Client-Side Quantitative Math Engine (`wwwroot/js/tools-calculators.js`)**
  - **Agent:** `frontend-specialist` & `backend-specialist` · **Skills:** `clean-code` · **Priority:** P1 · **Deps:** None
  - **INPUT:** Math logic from `DixonColesModel.cs`, `OddsMath.cs`, `SourceMarketDeVig.cs`
  - **OUTPUT:** Pure, well-tested JS module implementing:
    1. Bivariate Poisson + Dixon-Coles ($\tau$ low-score correction with configurable $\rho$) 7×7 scoreline probability matrix, 1X2, Over/Under 1.5/2.5/3.5, BTTS Yes/No, Double Chance, and fair decimal odds.
    2. 2-way & 3-way Margin / Overround calculation + **Proportional**, **Power**, and **Shin's Method** (iterative root-finder) de-vigged fair probabilities + optional Model Edge & EV% calculator.
    3. **Brier Score**, **Log Loss**, **Expected Calibration Error (ECE)**, and reliability-bin statistics from user-entered or preset forecast rows.
  - **VERIFY:** Add Jint-based unit tests in `MatchPredictor.Tests.Integration` (matching existing `CartJsTests.cs` pattern) verifying numerical parity against `DixonColesModel` and `OddsMath`.

- **Task 3.2: Create `/tools` Hub & 3 Dedicated Tool Pages**
  - **Agent:** `frontend-specialist` & `seo-specialist` · **Skills:** `frontend-design`, `seo-fundamentals` · **Priority:** P1 · **Deps:** Task 3.1
  - **INPUT:** New Razor Pages under `MatchPredictor.Web/Pages/Tools/`, `_Layout.cshtml`, `Index.cshtml`, `site.css`
  - **OUTPUT:**
    1. `/tools` (`Tools/Index.cshtml`) — Clean tools directory card grid with clear descriptions and methodology links.
    2. `/tools/poisson-calculator` — Interactive **Football Poisson & Dixon-Coles Scoreline Calculator** with league presets (Premier League, La Liga, Bundesliga, Serie A, Ligue 1), 6×6 color-coded probability heatmap, derived market cards, worked example, and FAQ (`WebApplication` + `FAQPage` JSON-LD).
    3. `/tools/fair-odds-calculator` — Interactive **No-Vig Fair Odds & Shin Margin Calculator** (2-way & 3-way toggle, Proportional vs. Power vs. Shin comparison table, EV/Edge readout, worked example, FAQ + JSON-LD).
    4. `/tools/calibration-calculator` — Interactive **Brier Score & Calibration Evaluator** with editable sample match dataset, live reliability chart bars, interpretation guide, and FAQ + JSON-LD.
    5. Add **Tools** link prominently to `_Layout.cshtml` navbar & footer, and feature a "Free Football Analytics Tools" section on `Index.cshtml`.
  - **VERIFY:** Build succeeds; all 4 `/tools*` routes return HTTP 200 with valid JSON-LD and responsive mobile layout.

---

### Phase 4: Eliminate Thin/Duplicate Pages & Upgrade Editorial Authority (P1)
*Goal: Guarantee every single indexable URL delivers rich, non-duplicate, deeply researched content.*

- **Task 4.1: Add Missing Market Explainers & Analytical Empty-State Fallback**
  - **Agent:** `frontend-specialist` & `backend-specialist` · **Skills:** `seo-fundamentals`, `frontend-design` · **Priority:** P1 · **Deps:** Task 3.2
  - **INPUT:** `Over15.cshtml`, `Over05Ht.cshtml`, `DoubleChance.cshtml`, plus all 5 existing market pages
  - **OUTPUT:**
    1. Create `_ExplainerOver15.cshtml`, `_ExplainerOver05Ht.cshtml`, and `_ExplainerDoubleChance.cshtml` (each 400–500+ words of unique statistical methodology, calibration notes, and links to `/tools/poisson-calculator` and matching `/guides/*`).
    2. Create `_EmptyMarketFallback.cshtml` showing an analytical schedule note, link to `/results` (settled ledger), and quick cards to relevant interactive tools & guides whenever `VisibleMatchCount == 0`.
    3. Wire `_EmptyMarketFallback` into all 8 market pages.
  - **VERIFY:** Visit every `/predictions/*` page with 0 matches; confirm 500+ words of unique helpful content and zero empty ad slots.

- **Task 4.2: Clean Up Sitemap & Canonical Duplication**
  - **Agent:** `seo-specialist` & `backend-specialist` · **Skills:** `seo-fundamentals` · **Priority:** P1 · **Deps:** Task 3.2
  - **INPUT:** `Program.cs` (`/sitemap.xml`), `MatchResult.cshtml`, `Goals.cshtml`
  - **OUTPUT:**
    1. Add `ViewData["Robots"] = "noindex, follow";` on `MatchResult.cshtml` and `Goals.cshtml` (mobile convenience hubs that duplicate individual market pages).
    2. Remove `/predictions/matchresult` and `/predictions/goals` from `/sitemap.xml` in `Program.cs`.
    3. Add `/tools`, `/tools/poisson-calculator`, `/tools/fair-odds-calculator`, and `/tools/calibration-calculator` to `/sitemap.xml` with priority `0.9`.
  - **VERIFY:** `GET /sitemap.xml` contains all `/tools/*`, all `/guides/*`, and only the 8 unique market pages; zero duplicate hub URLs.

- **Task 4.3: Deepen Core Guides to 1,200+ Words & Refine Journal Disclosure Placement**
  - **Agent:** `seo-specialist` & `frontend-specialist` · **Skills:** `seo-fundamentals`, `clean-code` · **Priority:** P1 · **Deps:** Task 3.2
  - **INPUT:** `GuideContentService.cs`, `Guides/Details.cshtml`, `EditorialContentService.cs`
  - **OUTPUT:**
    1. Expand the top 6 flagship guides in `GuideContentService.cs` from ~450 words to **1,100–1,500+ words each**, adding structured comparison HTML tables, worked numerical match examples, league-by-league benchmarks, and contextual CTAs to `/tools/poisson-calculator`, `/tools/fair-odds-calculator`, and `/tools/calibration-calculator`.
    2. In `Guides/Details.cshtml`, move the top-of-article *"Data Journalism Disclosure (AI-assisted)"* callout into a clean, transparent **Methodology & Data Verification Note** at the bottom of the article (above the author card) so readers see the actual data report first.
    3. Raise `EditorialContentService.MinRequiredWords` from `550` to `850` for future weekly journals so automated weekly articles are consistently substantive.
  - **VERIFY:** `GuideContentServiceTests` asserts flagship guides exceed 1,000 prose words and include structured tables/tool links.

---

### Phase 5: Analytics Accuracy & Traffic Growth Gate (P1 — Non-Code + Measurement Fix)
*Goal: Fix GA4 under-reporting and build genuine organic user interest before re-submitting to AdSense.*

- **Task 5.1: Region-Scope Google Consent Mode v2 Defaults**
  - **Agent:** `frontend-specialist` · **Skills:** `clean-code`, `seo-fundamentals` · **Priority:** P1 · **Deps:** None
  - **INPUT:** `_Layout.cshtml#L90-L100`, `wwwroot/js/site.js`
  - **OUTPUT:** Scope the strict `'denied'` `analytics_storage` default to EEA + UK + Switzerland (`region: ['AT','BE','BG','HR','CY','CZ','DK','EE','FI','FR','DE','GR','HU','IS','IE','IT','LV','LI','LT','LU','MT','NL','NO','PL','PT','RO','SK','SI','ES','SE','GB','CH']`), while keeping `ad_personalization: 'denied'` globally. This complies with EU/UK GDPR & Google Consent Mode v2 while restoring accurate GA4 measurement for non-EEA visitors (including Nigeria, US, etc.).
  - **VERIFY:** Verify `gtag('consent', 'default', ...)` syntax and confirm cookie banner still respects explicit Decline everywhere.

- **Task 5.2: 3–4 Week Organic Traffic & Search Console Pre-Submission Protocol (Manual Ops)**
  - **Do NOT re-submit to AdSense immediately after deploy.** Follow this exact sequence:
    1. Deploy Phases 1–4 to production (`matchpredictor.dev`) and confirm Railway env vars have `ENABLE_AD_UNITS=false`, `ENABLE_BOOKING=false`, `ADSENSE_REVIEW_SAFE_PUBLIC_UI=true`.
    2. In **Google Search Console**:
       - Re-submit `https://matchpredictor.dev/sitemap.xml`.
       - Use URL Inspection → **Request Indexing** on `/tools`, `/tools/poisson-calculator`, `/tools/fair-odds-calculator`, `/tools/calibration-calculator`, `/guides`, `/about`, and 2–3 expanded guides.
       - Confirm old `/aichat` or `/aitipster` URLs are NOT indexed (use GSC Removals if any appear).
    3. **Grow Genuine Organic & Referral Interest for 3–4 Weeks:**
       - Publish 2 weekly data-grounded posts (Monday calibration review + Friday weekend league statistical outlook for Premier League / UCL / La Liga / Serie A).
       - Share concise visual takeaways & free calculator links on `@MatchPredictor_` (X/Twitter) and relevant football analytics communities (no spam — share real league numbers and interactive calculator links).
    4. **Re-Submission Readiness Gate:** Only click **Request Review** in Google AdSense once:
       - At least **21–30 days** have passed since deployment (old cached snapshots flushed),
       - GSC shows **25+ indexed pages** with rising impressions and zero coverage errors,
       - GA4 shows steady upward growth (target **300–500+ monthly active users** / consistent daily sessions across tools, guides, and daily cards).

---

## 6. Phase X: Final Verification Checklist (Run Before Deploy & Re-Submission)

- [x] `dotnet build MatchPredictor.sln` passes with 0 errors.
- [x] `dotnet test MatchPredictor.Tests.Unit` passes 100% (611/611).
- [x] Web, SEO, Tools, Guides, Middleware & Smoke integration suite passes 100% (123/123, including `ToolsCalculatorsJsTests`, `WebApplicationFactorySmokeTests`, and `PredictionPipelineGuardTests`).
- [x] `grep -rni "sportsrc\|1401602266\|1100979917\|help you win\|cash out today"` returns 0 hits across `MatchPredictor.Web`.
- [x] View-source smoke tests on `/`, `/betslips`, `/tools/*`, `/predictions/*`, `/guides`, `/aichat`, `/Privacy` confirm:
  - Zero `<ins class="adsbygoogle">` elements and zero `.mp-ad-fallback` boxes while `EnableAdUnits=false`.
  - `<meta name="google-adsense-account">` and `<head>` `adsbygoogle.js` verification script ARE present.
  - `/aichat` hidden from nav if password-gated, or sanitized with zero betting/rollover copy when open; `GET /aitipster` returns `401`.
  - Zero `Bet Builder` references on `/betslips`.
  - Valid Schema.org JSON-LD (`WebApplication`, `FAQPage`, `Article`, `Organization`).
- [x] Security scan (`python3 .agent/skills/vulnerability-scanner/scripts/security_scan.py MatchPredictor.Web`) passes with 0 critical/high findings.
