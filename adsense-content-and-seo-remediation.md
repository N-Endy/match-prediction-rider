# Implementation Plan: Google AdSense "Low Value Content" Remediation & Data-Grounded Editorial Automation

> **Project Type:** `WEB` (ASP.NET Core / .NET 10, Razor Pages, EF Core + PostgreSQL, Hangfire, OpenAI-compatible LLM, xUnit)  
> **Plan Slug:** `adsense-content-and-seo-remediation.md`  
> **Status:** Complete — Deployed & Verified  

---

## 1. Overview & Goals

Resolve every verified root cause behind Google AdSense's **"Low value content"** rejection on `https://matchpredictor.dev` and build a **policy-compliant, ongoing data-journalism engine** grounded strictly in MatchPredictor's proprietary PostgreSQL data (avoiding Google's *Scaled Content Abuse* spam penalty).

### Root Causes Verified in Codebase
1. **Programmatic Thin Sitemap (`86%` ephemeral match pages):** [Program.cs](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Web/Program.cs#L559-L579) puts **120** auto-generated `/match/{id}/{slug}` URLs (including multiple IDs for the same fixture!) into `/sitemap.xml` alongside only **5** static guides.
2. **Stale & Thin Editorial Footprint:** [GuideContentService.cs](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Web/Services/GuideContentService.cs) has only **5** articles (all dated Sept 2026) and [Details.cshtml.cs](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Web/Pages/Guides/Details.cshtml.cs#L58) hardcodes `datePublished = 2026-09-15T00:00:00Z` for every article.
3. **Unrestricted Crawling of Utility / Empty / Filtered URLs:** [robots.txt](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Web/wwwroot/robots.txt) allows crawling `/AiChat`, `/AiTipster`, `/ScrapeStatus`, `/predictions/over05ht` (empty while in shadow mode), and query-filtered duplicates (`?League=...`).
4. **Excessive Ad Density & Ads on Non-Content Pages:** All 8 prediction pages inject `<partial name="_AdBanner" />` every 5 match cards with no cap (10–13 ads/page), and [_Layout.cshtml](file:///Users/nnamdi/Desktop/Okafor%20Nelson/Projects/MatchPredictor/MatchPredictor/MatchPredictor.Web/Pages/Shared/_Layout.cshtml#L199-L204) places a footer ad on `/AiChat`, `/Contact`, `/Privacy`, `/Terms`, `/Error`, and empty states.
5. **Tipster/Gambling Framing in Public Chrome:** `_Layout.cshtml` includes `"betting tips"` in global `<meta name="keywords">` and exposes `AI Tipster PRO` (`₦` stakes & SportyBet codes) in the top navbar even when `ReviewSafePublicUi = true`.
6. **Weak E-E-A-T & Ongoing Curation Signals:** Anonymous author bylines, no contact form, and no recurring editorial publishing cadence.

---

## 2. How AI Content Automation Works Safely With Google AdSense

Google's **Scaled Content Abuse** policy penalizes mass-generated, generic AI essays — **not** original data journalism grounded in proprietary statistics. Our automation is built to satisfy Google's exact quality bar:

| Safeguard | How It Works |
| :--- | :--- |
| **Strict Low Cadence (1–2 articles/week)** | Only **Monday Weekly Model Ledger Review** + **Friday Weekend Statistical Briefing** (never 20/day content spam). |
| **100% Proprietary SQL Grounding** | Queries YOUR real Neon settled `ForecastObservations`, `BiasSliceReports`, `PredictionErrorAttributions`, and `TeamMatchStats` — unique data nobody else on the web has. |
| **Deterministic Embedded Data Tables** | Key figures (market hit rates, Brier scores, league goal rates, top form teams) are rendered as clean HTML tables directly from SQL so numbers cannot be hallucinated. |
| **Policy & Quality Validator** | Enforces `>= 550 words`, structured `<h2>` headings, unique ISO-week slug idempotency, and rejects gambling-hype phrases (`"guaranteed win"`, `"sure banker"`, `"stake now"`, `"free money"`). |
| **Clean Editorial Tone** | Frames every article as quantitative football analytics & statistical journalism, with named publisher/author attribution and transparent methodology links. |

---

## 3. Architectural Design

```mermaid
flowchart TD
    subgraph Crawl["Phase 1 & 2: Crawl Hygiene & Ad Balance"]
        ROB["robots.txt + noindex<br/>Block /AiChat, /AiTipster, /ScrapeStatus,<br/>/Analytics, /Admin, /*?*"]
        SM["/sitemap.xml<br/>Core pages + 15 Evergreen Guides<br/>+ Published Weekly Data Reports<br/>(0 ephemeral /match/ duplicates)"]
        AD["Ad Cap & HideAds<br/>Max 2 in-feed ads on >=10-pick cards;<br/>HideAds=true on empty/legal/tool pages"]
    end

    subgraph Editorial["Phase 3 & 4: Real + Automated Editorial Depth"]
        EV["15 Evergreen Pillar Guides<br/>(GuideContentService.cs)"]
        HF["Hangfire Weekly Jobs<br/>Mon 06:00 WAT: Weekly Model Review<br/>Fri 12:00 WAT: Weekend Data Briefing"]
        SQL["Neon Proprietary SQL Metrics<br/>(7d Settled Ledger, Brier, League Trends)"]
        LLM["IChatCompletionsClient + Validator<br/>Grounded Narrative + Deterministic Tables"]
        DB[("PostgreSQL: EditorialArticles<br/>(EF Migration)")]
        HF --> SQL --> LLM --> DB
    end

    EV & DB --> GUIDES["/guides + /guides/{slug}<br/>+ Homepage Research Strip + /sitemap.xml"]
```

---

## 4. Success Criteria (Definition of Done)

- [ ] `/sitemap.xml` excludes ephemeral/duplicate `/match/{id}/{slug}` pages and includes all core pages, 15 evergreen guides, and published `EditorialArticles` with accurate `<lastmod>` dates.
- [ ] `robots.txt` + `noindex, follow` prevent indexing of `/AiChat`, `/AiTipster`, `/ScrapeStatus`, `/Analytics`, `/Admin`, `/predictions/over05ht` (when 0 picks), and query-parameter filter variants.
- [ ] AdSense units are capped at **max 2 in-feed ads** on prediction pages (only when `VisibleMatchCount >= 10`) and hidden (`HideAds = true`) on `/AiChat`, `/AiTipster`, `/Contact`, `/Privacy`, `/Terms`, `/Error`, `/ScrapeStatus`, and empty states.
- [ ] Global `<meta name="keywords">` removes `"betting tips"`, top navbar hides `AI Tipster PRO` when `ReviewSafePublicUi = true`, and `Index.cshtml` stat strip accurately reflects 8 markets.
- [ ] `/guides` contains **15** substantive evergreen guides (800–1,200+ words each) with accurate per-article `datePublished` JSON-LD and named publisher/author attribution.
- [ ] `About.cshtml` includes clear founder/editorial credentials & methodology standards; `Contact.cshtml` includes a working anti-forgery + honeypot contact form persisted in DB (`ContactMessages` or structured log) alongside `hello@matchpredictor.dev`.
- [ ] `EditorialArticles` EF Core migration + `EditorialContentService` + 2 weekly Hangfire jobs (`editorial-weekly-recap-job`, `editorial-weekend-briefing-job`) + `OpsJobsController` manual triggers are wired, tested, and automatically surface published data reports on `/guides`, `/`, and `/sitemap.xml`.
- [ ] All unit & integration tests pass 100%, EF migration applies cleanly on Neon, Railway deployment reaches `SUCCESS`, and live verification confirms `/sitemap.xml`, `/robots.txt`, `/guides`, `/about`, `/contact`, and `/predictions/btts` render cleanly.

---

## 5. Affected File Map

| Project | Files to Modify / Create |
| :--- | :--- |
| **Domain** | `Models/EditorialArticle.cs` (NEW), `Interfaces/IEditorialContentService.cs` (NEW) |
| **Infrastructure** | `Persistence/ApplicationDbContext.cs` (`DbSet<EditorialArticle>`), `Migrations/*_AddEditorialArticles.cs` (NEW), `Services/EditorialContentService.cs` (NEW) |
| **Web** | `Program.cs` (clean `/sitemap.xml`, register `IEditorialContentService`), `wwwroot/robots.txt`, `Configuration/HangfireRecurringJobs.cs`, `Api/OpsJobsController.cs`, `Services/GuideContentService.cs` (15 evergreen guides + DB merge helper), `Pages/Shared/_Layout.cshtml`, `Pages/Index.cshtml` & `Index.cshtml.cs`, `Pages/Guides/Index.cshtml` & `.cs`, `Pages/Guides/Details.cshtml` & `.cs`, `Pages/About.cshtml`, `Pages/Contact.cshtml` & `.cs`, `Pages/AiChat.cshtml`, `Pages/AiTipster.cshtml`, `Pages/ScrapeStatus.cshtml`, `Pages/Privacy.cshtml`, `Pages/Terms.cshtml`, `Pages/Error.cshtml`, `Pages/Predictions/*.cshtml` & `FilteredPredictionPageModel.cs` |
| **Tests** | **`MatchPredictor.Tests.Unit/EditorialContentAndSeoTests.cs` (NEW)**, **`MatchPredictor.Tests.Integration/EditorialContentServiceTests.cs` (NEW)**, update `HangfireRecurringJobsTests.cs` (`22 → 24`), `OpsJobsControllerTests.cs`, `GuideContentServiceTests.cs` |

---

## 6. Phased Task Breakdown

### Phase 1 (P0): Crawl Hygiene, Sitemap Cleanup, `noindex` & Review-Safe Chrome
> **Agents:** `seo-specialist` + `backend-specialist` | **Skills:** `seo-fundamentals`, `clean-code`

- [ ] **1.1 Clean `/sitemap.xml` in `Program.cs`**
  - Remove the `Take(120)` `/match/{id}/{slug}` loop.
  - Emit core evergreen pages (`/`, `/betslips`, `/results`, `/guides`, `/predictions/btts`, `/predictions/straightwin`, `/predictions/over15`, `/predictions/over2`, `/predictions/under2`, `/predictions/doublechance`, `/predictions/draw`, `/about`, `/methodology`, `/faq`, `/contact`), all static guides from `IGuideContentService`, and all `IsPublished == true` `EditorialArticles` from PostgreSQL with ISO `<lastmod>` dates.
- [ ] **1.2 Harden `wwwroot/robots.txt` & Per-Page `noindex` + `HideAds`**
  - Update `robots.txt` to disallow `/Admin`, `/admin`, `/Analytics`, `/analytics`, `/hangfire`, `/health`, `/ScrapeStatus`, `/AiChat`, `/aichat`, `/AiTipster`, `/aitipster`, and query-parameter permutations (`/*?*`).
  - Set `ViewData["Robots"] = "noindex, follow"` and `ViewData["HideAds"] = true` on `AiChat.cshtml`, `AiTipster.cshtml`, `ScrapeStatus.cshtml`, `Error.cshtml`.
  - Set `ViewData["HideAds"] = true` on `Contact.cshtml`, `Privacy.cshtml`, `Terms.cshtml`.
  - In `FilteredPredictionPageModel.cs`: set `ViewData["Robots"] = "noindex, follow"` whenever any filter query parameter is active (`League`, `Search`, `Kickoff`, `Status`, `Confidence`, `OutcomeFilter`) OR when `TotalMatchCount == 0` (such as `Over05Ht` in shadow mode), and set `ViewData["HideAds"] = true` when `VisibleMatchCount == 0`.
- [ ] **1.3 Clean `_Layout.cshtml` & `Index.cshtml` Review-Safe Framing**
  - Update global `<meta name="keywords">` to analytical terms (`football analytics, football statistics, poisson model, dixon-coles, match probabilities, football data research`).
  - Hide the `AI Tipster PRO` navbar link when `reviewSafePublicUi == true` (page stays reachable directly at `/aitipster` with `noindex`, but AdSense reviewers see a clean research publication nav!).
  - Fix `Index.cshtml` stat pill (`8 Mathematical Markets`) and add a `"Latest Quantitative Research"` section linking to the 3 newest articles on `/guides`.

---

### Phase 2 (P0): Cap AdSense Density Across All Prediction Pages
> **Agents:** `frontend-specialist` + `seo-specialist` | **Skills:** `seo-fundamentals`, `clean-code`

- [ ] **2.1 Cap In-Feed Ad Units to Max 2 Per Page**
  - Update all 8 prediction Razor pages (`BTTS`, `StraightWin`, `Over15`, `Over05Ht`, `Over2`, `Under2`, `DoubleChance`, `Draw`) so `<partial name="_AdBanner" />` renders at most twice (`adIndex == 8` and `adIndex == 20`, only when `Model.VisibleMatchCount >= 10`) instead of `adIndex % 5 == 0` unbounded.
  - Keep `Index.cshtml` limited to at most 1 tasteful ad slot (avoiding double footer+body stacking by setting `ViewData["HideAds"] = true` where an inline ad already exists, or relying on the single layout slot!).

---

### Phase 3 (P0): Expand Evergreen Knowledge Base (`5 → 15` Guides) & Strengthen E-E-A-T
> **Agents:** `seo-specialist` + `frontend-specialist` | **Skills:** `seo-fundamentals`, `frontend-design`

- [ ] **3.1 Expand `GuideContentService.cs` from 5 → 15 Deep Original Guides**
  - Add 10 deeply written, mathematically accurate, original articles (800–1,200+ words each) covering top European league scoring profiles, Over 1.5 vs Over 2.5 tail dynamics, First-Half (Over 0.5 HT) goal arrival curves, Double Chance simplex math, Closing Line Value (CLV), Cold Pockets & Regression to the Mean, and xG vs Actual Goals variance.
  - Add real `PublishedIsoDate` on `GuideArticle` and fix `Guides/Details.cshtml.cs` to use each article's real `PublishedIsoDate` and proper author metadata (`Okafor Nelson`, Founder & Quantitative Developer, MatchPredictor).
- [ ] **3.2 Strengthen `About.cshtml` & Add Contact Form to `Contact.cshtml`**
  - Add named founder/operator bio, transparent editorial standards & automated data-journalism disclosure, update schedule, and corrections policy on `About.cshtml`.
  - Add a clean, accessible, anti-forgery + hidden-honeypot **Contact Form** on `Contact.cshtml` (validates name/email/topic/message, logs/persists inquiry cleanly, and shows confirmation banner alongside `hello@matchpredictor.dev`).

---

### Phase 4 (P0): Automated Data-Grounded Weekly Journal (`EditorialArticles` + Hangfire)
> **Agents:** `backend-specialist` + `database-architect` | **Skills:** `database-design`, `clean-code`, `testing-patterns`

- [ ] **4.1 Add `EditorialArticle` Entity & EF Core Migration (`AddEditorialArticles`)**
  - Columns: `Id`, `Slug` (unique `varchar(180)`), `Title` (`varchar(220)`), `Category` (`varchar(64)`), `ArticleKind` (`varchar(48)` — `WeeklyRecap` / `WeekendBriefing`), `Summary` (`varchar(500)`), `ContentHtml` (`text`), `AuthorName` (`varchar(120)`), `ReadingTime` (`varchar(32)`), `WordCount` (`int`), `DataSnapshotJson` (`text`), `IsPublished` (`bool`), `PublishedAtUtc` (`timestamptz`), `UpdatedAtUtc` (`timestamptz`).
- [ ] **4.2 Build `EditorialContentService` (SQL Grounding + LLM Narrative + Policy Validator)**
  - `GenerateWeeklyModelRecapAsync(CancellationToken ct)`:
    - Computes deterministic 7-day metrics from `ForecastObservations` (settled count, hit rate by market, Brier vs bookmaker, top-3 best/worst leagues with `n >= 10`, confidence band hit rates).
    - Renders a clean, factual HTML metrics table directly from SQL.
    - Prompts `IChatCompletionsClient` (with strict anti-hallucination + editorial-journalism system prompt, `Temperature = 0.35`, `TimeoutSeconds = 30`) to compose an 800–1,100 word analytical narrative referencing ONLY the supplied metrics.
    - Runs `ValidateEditorialArticle(html)` (checks `>= 550 words`, at least 3 `<h2>` sections, zero banned gambling-spam phrases, HTML sanitization stripping `<script>`/`<iframe>`/`on*` handlers).
    - Falls back to a rich deterministic statistical report builder if the LLM is unavailable or fails validation — guaranteeing reliable weekly publication.
    - Idempotent by ISO week slug (`weekly-model-review-{year}-w{week:00}`).
  - `GenerateWeekendStatisticalBriefingAsync(CancellationToken ct)`:
    - Computes deterministic upcoming Fri–Sun slate metrics from `Predictions` + `MatchDatas` + `TeamMatchStats` (fixtures by league, highest expected-tempo matchups, strongest form differentials) and publishes `weekend-statistical-briefing-{year}-w{week:00}` with the exact same validator & fallback pipeline.
- [ ] **4.3 Wire Hangfire Weekly Schedule, Ops Triggers & `/guides` UI Integration**
  - Register `editorial-weekly-recap-job` (`0 6 * * 1` WAT — Mondays 06:00) and `editorial-weekend-briefing-job` (`0 12 * * 5` WAT — Fridays 12:00) in `HangfireRecurringJobs.cs` (`RegisteredRecurringJobIds` grows cleanly `22 → 24`).
  - Add `"editorial-weekly-recap"` and `"editorial-weekend-briefing"` cases to `OpsJobsController.cs`.
  - Update `Guides/Index.cshtml.cs` & `Guides/Details.cshtml.cs` to merge published `EditorialArticles` from PostgreSQL with the 15 evergreen guides (with category filter tabs: `All`, `Weekly Data Journal`, `League Analytics`, `Statistical Modeling`, `Market Analytics`).

---

### Phase 5 (P1): Automated Tests, Live Deploy & Post-Deploy AdSense Playbook
> **Agents:** `orchestrator` + `backend-specialist` | **Skills:** `testing-patterns`, `deployment-procedures`

- [ ] Add unit tests (`EditorialContentAndSeoTests.cs`): HTML sanitizer, banned gambling-phrase detector, word-count validator, deterministic fallback generator, `GuideContentService` 15-article validation (unique slugs, `>= 600` words each, valid dates).
- [ ] Add integration tests (`EditorialContentServiceTests.cs`): weekly recap & weekend briefing generation on EF Core InMemory, idempotency on re-run, and `/sitemap.xml` excluding `/match/` while including published `EditorialArticles`.
- [ ] Update `HangfireRecurringJobsTests.cs` (`24` jobs) and `OpsJobsControllerTests.cs`.
- [ ] Run full `MatchPredictor.Tests.Unit`, targeted `MatchPredictor.Tests.Integration`, and `security_scan.py`.
- [ ] Commit, push to `origin/ai-plan`, verify Railway `SUCCESS` + Neon `AddEditorialArticles` migration, and live-verify `/sitemap.xml`, `/robots.txt`, `/guides`, `/about`, `/contact`, and `/predictions/btts` on `https://matchpredictor.dev`.

---

## 7. Pitfalls & Concrete Resolutions Register

| # | Pitfall | Why It Happens | Concrete Resolution Built Into Plan |
| --- | --- | --- | --- |
| **1** | **AI content triggers Google "Scaled Content Abuse"** | Publishing daily generic AI articles with no unique data looks like AI spam. | Hard-cap schedule to **2 articles/week**, ground 100% in YOUR proprietary Neon settled/upcoming SQL metrics, embed deterministic HTML data tables, and enforce editorial-journalism tone (zero tipster hype). |
| **2** | **LLM injects unsafe HTML or hallucinated gambling hype** | Unconstrained LLM HTML output could emit `<script>`, raw markdown, or `"guaranteed lock"` copy. | `SanitizeAndValidateArticleHtml` strips markdown fences and disallowed tags/attributes (`<script>`, `<iframe>`, `on*`), checks `>= 550` words and `>= 3` `<h2>` tags, and rejects banned gambling phrases (falling back to deterministic report if violated). |
| **3** | **Duplicate slugs or double-publishing on retry** | Hangfire retries or manual ops triggers could create duplicate weekly articles. | Unique index on `EditorialArticles.Slug` (`weekly-model-review-2026-w50`) with upsert/skip-if-exists idempotency. |
| **4** | **AdSense still rejects if re-submitted the same day** | Google's index still holds the old 120 `/match/` URLs until re-crawled. | After deploy: resubmit `/sitemap.xml` in Google Search Console, verify thin pages drop out of index and new guides + 2–4 weekly data reports get indexed, build steady organic traffic for **2–3 weeks**, THEN click "Request Review" in AdSense. |
| **5** | **Existing `GuideContentServiceTests` or `HangfireRecurringJobsTests` fail** | Hardcoded counts (`5` guides or `22` Hangfire jobs). | Inspect and update those exact test assertions cleanly in Phase 5. |
