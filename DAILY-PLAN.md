# Watch This for Me — Daily Plan & Progress Tracker

This file tracks daily progress against the 5–6 week build plan in
`watch-this-for-me-project.md`. Weekends are intentionally excluded.
Dates are a *target guide*, not a hard deadline — if a day runs long
or short, just shift the remaining checkboxes rather than the dates.

For a plain-English explanation of what each piece actually does and why,
see `PROJECT-NOTES.md` — updated alongside this file as new concepts land.

**Available time:** 2 hours on Mondays, 3 hours Tuesday–Friday (14 hours/week).
Each day's description is scoped to fit that session, not a full workday —
treat it as "what to get done this session," and it's fine to roll the
last bit into the next session if something runs over.

---

## Current Status

- **Active week:** Week 6 — Polish (Azure deploy deferred until just before interviews)
- **Active branch:** `feature/week6-polish`
- **Last updated:** 2026-12-09
- **Week 1 status:** Complete and merged to `master` (PR #2)
- **Week 2 status:** Complete and merged to `master` (PR #3)
- **Week 3 status:** Complete and merged to `master` (PR #4)
- **Week 4 status:** Complete and merged to `master` (PR #5)
- **Week 5 status:** Merged to `master` (PR #6) — everything except the Azure deploy, which is deferred

### Done so far
**Week 1** — GitHub repo, solution scaffold, `Watch` domain model, Cosmos DB storage, Watch CRUD API, web page connector, observation storage + change detection, scheduler, NL→watch via OpenAI, basic Blazor UI. (Full detail in the Week 1 section below.)

**Week 2** — Content normalization, document snapshot history, basic textual diff, LLM semantic classification, full pipeline wired end-to-end and verified against a simulated .NET release notes scenario (trivial wording change → not meaningful; breaking change + security fix → meaningful). (Full detail in the Week 2 section below.)

**Week 3** — Own MCP server (`get_web_page`, `get_previous_observation`, `save_observation`) plus GitHub tools (`get_github_release`, `get_github_issues`); an agent investigation loop that decides on its own which tools to call (capped at 5); grounded notification generation that can only cite evidence actually gathered during investigation; proved end-to-end against a real GitHub repo watch, fixing a real null-reference bug along the way. (Full detail in the Week 3 section below.)

**Week 4** — Vector store + embeddings (local/in-process cosine similarity, not Azure AI Search); RAG retrieval feeding similar past observations into classification/investigation for judgment consistency (not a dedup filter); a user interest profile that colors explanations without overriding each watch's own criteria; retries/timeouts on all outbound HTTP calls via `Microsoft.Extensions.Http.Resilience`; per-watch idempotency locking; execution state tracking and automatic dead-lettering after 3 consecutive failures. (Full detail in the Week 4 section below.)

**Week 5**
- [x] Build evaluation dataset — `eval/dataset.json`: 97 labeled ground-truth examples (55 meaningful / 42 not) across 8 realistic domains (GitHub releases, pricing, security advisories, API docs, job listings, blog, status pages, general). Checked our own Cosmos history first - only 8 real diffs existed (rest pruned by the 10-per-watch cap) and all 8 turned out to be 100% GitHub nav-boilerplate with zero lines showing the actual release change, so using them as ground truth would have been circular (testing the classifier against its own past guesses). Went fully authored instead, each example labeled by reading the diff text alone, with similar-looking meaningful/not-meaningful pairs per domain so the eval tests judgment at the boundary, not just obvious cases. Reviewed and approved by the user before being locked in.
- [x] Run evaluation — `eval/WatchThisForMe.Evaluation`: a console project that runs the real `IChangeClassifier` against every example in the dataset and reports precision/recall/F1/per-domain accuracy/misclassified list. Baseline: 96.9% accuracy, 96.4% precision, 98.2% recall - all 3 misses genuinely instructive (a C# signature type-vs-name misread, prose misread as a type change, and a vulnerability-reporting *process* change misread as a new vulnerability). Added two targeted instructions to `OpenAiChangeClassifier` addressing the first and third; re-ran: 99.0% accuracy, 98.2% precision, 100% recall, 1 remaining miss acknowledged as a genuinely ambiguous ground-truth label (not pursued further to avoid overfitting the prompt to one debatable example) - stopped here per the user's call. Results saved to `eval/results.json`.
- [x] Observability — OpenTelemetry tracing + metrics in the Api project: ASP.NET Core/HttpClient auto-instrumentation (captures every outbound call - OpenAI, GitHub, the watched page, Cosmos - for free) plus a custom `WatchThisForMe` ActivitySource/Meter for business-level spans. `WatchCheckService` wraps each run in a `WatchCheck` root span (tagged watch id/execution id/attempt number) with child spans per pipeline step (fetch/diff/embed/classify/save), each timed via both span duration and a step-duration histogram; `OpenAiResponsesClient`/`OpenAiEmbeddingGenerator` parse OpenAI's real `usage` block into token-count tags and a counter. On failure the span gets Error status + the real exception recorded, and a failures counter increments. Exports to console in Development (no live Azure resource yet) and to Application Insights once a connection string exists - ready for Friday's deploy. Verified live: a real check showed the full nested trace with real token counts (1683 input/54 output) and real per-step latencies; a forced failure against an unreachable source showed Error status, the real exception + stack trace, and the failure counter incrementing.
- [x] Security — Three separate locks. *Entra ID sign-in:* the Web UI signs users in via `Microsoft.Identity.Web` and calls the Api with the user's access token through a new scoped `ApiClient` (scoped per Blazor circuit, because a `DelegatingHandler` on the named client can't see who's signed in); the Api requires an authenticated caller with the `access_as_user` scope on *every* endpoint via a fallback policy, so a controller added later is locked by default rather than open by omission. *Key Vault:* `AzureKeyVaultConfiguration` adds Key Vault as one more configuration layer when a vault URI is configured, so no code that reads the OpenAI key changed. *Managed Identity:* Cosmos connects with the app's own identity when `AccountEndpoint` is set instead of a connection string - no key exists to leak; since identity-based Cosmos access is data-plane only, database/container creation at startup now only runs against the emulator and must be done by the deployment script in Azure. Safety rule: with no Entra config both apps run anonymously in Development (with a loud warning) and *refuse to start* anywhere else. Verified locally in anonymous Development mode (Api returned watches without a token, Watches page loaded real data through `ApiClient`); the refuse-to-start rule also fired for real when the Api was accidentally launched as Production. Also fixed a pre-existing port mismatch (Web expected the Api on 5280, its launch profile uses 5003). The Azure-side paths are built but unproven until Friday's deploy creates the real resources.
- [~] CI/CD + deploy — **CI done, deploy deliberately deferred** until just before interviews (avoids paying for idle Azure resources; keeps the live demo fresh). CI: `.github/workflows/ci.yml` builds the solution in Release and runs all 20 tests on every push/PR, with Microsoft's Linux Cosmos DB emulator as a Docker container so the Cosmos and MCP tests run too, and the workflow's own `GITHUB_TOKEN` passed as `GitHub:Token` so the GitHub tests aren't rate-limited. Passed first time (all 20). Prep for deploy, also done: the investigation agent located the MCP server by walking up to a folder literally named `WatchThisForMe` and hardcoding `bin/Debug`, and always ran it as Development - broken in CI (checked out as `watch-this-for-me`), in Release, and in Azure. `McpServerLocator` now checks an `Mcp:ServerDirectory` override, then an `mcp/` folder next to the app (publishing the Api now publishes the MCP server there), then the source tree found via `WatchThisForMe.slnx` in the app's own configuration; the subprocess runs in the host's environment. Verified by running a Release publish from outside the repo and completing a real investigation with MCP tool calls. Still to do at deploy time: Bicep, Entra app registrations, a manual first deploy, and the CD half of the pipeline.

**Week 6** (in progress on `feature/week6-polish`)
- [x] Dashboard UI polish — health badges, last important change per watch, Check now, product-purpose copy; plus a scheduler retry bug fix found while testing failure (details in the Week 6 section below)
- [x] Extra (Nov 17): failure & load testing — 19 pipeline tests (50 total), 40-watch load test, Api-down handling (friendly message, `/health`, scheduler no longer crashes the Api on a database error)
- [x] Extra (Nov 17): Resume button for stopped/paused watches (fresh set of 3 attempts after resuming); test proving a recovered site is compared against its last pre-outage snapshot
- [x] Extra (Nov 18): fixed the critical diff bug (AI never saw the real change on real pages); moved/broken pages flagged + Edit button; cost audit fixes; full testing plan in `TESTING.md`
- [x] Execution history view (Nov 25): every check records its steps (fetch, comparison, AI analysis, investigation, notice) with times and outcomes; History page per watch; a failed run shows the step it stopped at — 205 tests
- [x] Extra (Nov 24): an OpenAI outage no longer stops watches — 196 tests
- [x] Extra (Nov 23): prompt-injection defenses, measured before/after with the real AI (fake alarm & data leak 5/5 → 0/5) — 188 tests
- [x] Extra (Nov 19): SSRF protection (attacks shown working, then blocked); in-app notifications (never lost, never twice); fixed a false "page moved" alarm on the real Microsoft watch — 155 tests
- [~] Demo prep (Dec 1): Demo 2 rehearsed end to end on the fake site (5 releases → exactly 2 notices); fixes found by rehearsing: "Check now" now shows each step live as it happens (spinner + timer during the AI/investigation wait), fake site 2 s fetch delay and crash fixed — 208 tests. Still to do: Demo 1 on a real GitHub repo (app can't yet turn "owner/repo" into a page address, and skips the address check for "GitHub" watches), Demo 3, DEMO-SCRIPT.md
- [x] Weird inputs (Dec 1): a JavaScript-only page, a PDF and an image were "Healthy" while watching nothing; a 3 MB page broke every check — all fixed, plain wording for redirect loops/timeouts/dropped connections — 225 tests (TESTING.md Scenario 16)
- [x] Real watches (Dec 2): 10 real pages added by sentence, each first check compared with the real page by hand — "healthy" didn't always mean "watching the right thing" (OpenAI pricing redirected to a page with no API prices). Fixed: RSS feeds (broken by Dec 1's file-type check), new "What we see" panel on the History page (the text a watch reads), GitHub counter/reaction noise (no more daily AI call per GitHub watch) — 245 tests (TESTING.md Scenario 17). Tidied to 7 useful watches, all 🟢
- [x] Create Watch (Dec 3): guessed addresses now flagged (note after creating + ⚠️ on the row until saved from Edit), "critical" no longer becomes "notify on every change" (the AI still did it once after being told, so the code now overrules it), nonsense sentences get a plain message, owner/repo → its /releases page, GitHub/RSS addresses checked like web pages — 267 tests (TESTING.md Scenario 18)
- [x] Dec 3 leftovers: Api log flood fixed (console telemetry now opt-in); "garbled emoji" turned out to be the inspection script, not the app (stored text is correct - guard test added); new "is this the right page?" AI check on each new address (first check, new redirect, edited address) - a page broken from day one is now 🟡, a harmless redirect stays 🟢 with a note, a redirect to the wrong page is 🟡 with the reason; verified on 4 real sites — 278 tests (TESTING.md Scenario 19)
- [x] Investigation agent & MCP tools (Dec 8): new `investigation` eval runs the real agent + real tools on made-up changes, several times each. Fixed 5 problems: reported the repo's newest release instead of the one the page added (0/3 → 3/3; new `tag` lookup), a crashed tool server broke every later investigation (now reconnects), link-only release notes (VS Code) never opened (now hinted + opened, 3/3), a circular "history" tool hidden from the agent, a startup race in the MCP handshake (protocol version pinned). GitHub fully down: 5/5 still sent a correct notice from the diff alone. Also: the quick check now sends "can't tell from the page alone" (a new version + a bare link) on to the investigation - an AI flag plus a narrow code rule, since rewording alone made plain releases worse; 100-example eval 97.3% → 99.1%/100%, no extra agent runs on the old 97. The investigation's "not important" now also clears the dashboard highlight — 295 tests (TESTING.md Scenario 20)
- [x] Correctness (Dec 9): new `correctness` eval runs real page before/after through the app's own comparison, 5x per case. Redesign false alarm was 0/5 (worse than Nov 18's 2/5) - the comparison is line by line, so a release moved onto one line looked new; fixed in code (text that is only split into lines differently is left out), checked on all 40 saved real changes, which tightened the rule twice. Canary release, big page, trivial edit, look-alike: 5/5. Dashboard now shows the investigation's verdict and "what changed" line once it confirms (fixed confirmed "can't tell" changes staying needs_closer_look). 4 real diffs in the eval (104 examples, 97-99%); run-to-run variation noted (AI temperature 1) — 303 tests (TESTING.md Scenario 21)
- [ ] Next: Demo 1/3 prep, DEMO-SCRIPT.md; maybe measure a lower AI temperature

---

## Week 1 — Foundation + basic monitoring (Oct 5 – Oct 9)
Goal: a working end-to-end system, almost no AI yet.

| Date | Day | Hrs | Focus | Status |
|---|---|---|---|---|
| Oct 5 | Mon | 2h | Verify Cosmos DB Emulator connection | [x] |
| Oct 6 | Tue | 3h | Watch CRUD API endpoints | [x] |
| Oct 7 | Wed | 3h | Web page connector | [x] |
| Oct 8 | Thu | 3h | Observation storage + basic change detection | [x] |
| Oct 9 | Fri | 3h | Scheduler + minimal AI + basic UI | [x] |

**Mon Oct 5 — Verify Cosmos DB Emulator connection.** Get the local
emulator running and confirm the storage layer actually works.
- Start Docker Desktop and run the Cosmos DB Emulator container
- Run the Api project and confirm `CosmosDbInitializer` creates the database/container without errors
- Manually create and read back one test `Watch` to prove the repository works

**Tue Oct 6 — Watch CRUD API endpoints.** Expose the repository
through a controller so watches can be managed over HTTP.
- Add a `WatchesController` with Create/Get/List/Update/Delete endpoints
- Add a request/response DTO for creating a watch (don't expose the domain model directly)
- Smoke-test each endpoint via the `.http` file or the OpenAPI UI

**Wed Oct 7 — Web page connector.** Build the first source connector:
fetch a URL and produce a comparable snapshot of it.
- Add a web page fetcher in Infrastructure that downloads a page's HTML
- Normalize the content (strip scripts/styles/whitespace) so trivial noise isn't mistaken for a change
- Compute a content hash of the normalized text

**Thu Oct 8 — Observation storage + basic change detection.** Persist
what we've seen before so we can tell if anything changed.
- Add an `Observation` entity + Cosmos container/repository (same pattern as `Watch`)
- Compare each new hash against the last stored observation
- Store a new observation when the hash differs; otherwise just update `LastCheckedAt`

**Fri Oct 9 — Scheduler + minimal AI + basic UI.** Close the loop:
automatic checks, natural-language watch creation, and a page to see it all.
- Add a background service that checks active watches on their `CheckFrequency`
- Add one LLM call that turns a natural-language request into a structured `Watch`
- Add a bare-bones Blazor page listing watches and a form to create one

## Week 2 — Semantic change detection (Oct 12 – Oct 16)
Goal: tell "page changed" apart from "something important changed."

| Date | Day | Hrs | Focus | Status |
|---|---|---|---|---|
| Oct 12 | Mon | 2h | Content normalization | [x] |
| Oct 13 | Tue | 3h | Document snapshot history | [x] |
| Oct 14 | Wed | 3h | Basic textual diff | [x] |
| Oct 15 | Thu | 3h | LLM semantic classification | [x] |
| Oct 16 | Fri | 3h | Wire pipeline end-to-end | [x] |

**Mon Oct 12 — Content normalization.** Make the "did it change" signal
less noisy before AI even gets involved.
- Strip HTML/scripts/nav boilerplate, keep just the meaningful text
- Normalize whitespace and dynamic bits (timestamps, counters) that shouldn't count as changes

**Tue Oct 13 — Document snapshot history.** Keep a short history of
versions, not just the latest, so we can diff and reason about trends.
- Extend the Observation model/container to keep a handful of recent snapshots per watch
- Add a way to fetch "the last N observations for a watch"

**Wed Oct 14 — Basic textual diff.** Compute what actually changed
between two snapshots, in a form an LLM (and a human) can read.
- Add a line/word-level diff between previous and current content
- Produce a compact diff summary — don't pass huge raw diffs downstream

**Thu Oct 15 — LLM semantic classification.** Ask the LLM whether the
diff is actually meaningful, not just "text changed."
- Design a prompt using the diff + the watch's `MeaningfulChangeCriteria`
- Return structured output: changed/meaningful/category/confidence/summary

**Fri Oct 16 — Wire pipeline end-to-end.** Put normalize → diff →
classify together and prove it on a real scenario.
- Run the full pipeline against real or simulated .NET release notes
- Confirm a trivial change comes back "not meaningful" and a security fix comes back "meaningful"

## Week 3 — Agent + MCP (Oct 19 – Oct 23)
Goal: turn the system into a genuine multi-step agent. Most important week for the AI story.

| Date | Day | Hrs | Focus | Status |
|---|---|---|---|---|
| Oct 19 | Mon | 2h | MCP server: initial tools | [x] |
| Oct 20 | Tue | 3h | GitHub connector as MCP tools | [x] |
| Oct 21 | Wed | 3h | Agent investigation loop | [x] |
| Oct 22 | Thu | 3h | Grounded notification generation | [x] |
| Oct 23 | Fri | 3h | End-to-end agentic demo test | [x] |

**Mon Oct 19 — MCP server: initial tools.** Stand up your own MCP
server with the first couple of tools.
- Scaffold an MCP server project
- Implement `get_web_page()` and `get_previous_observation()`/`save_observation()` as MCP tools wrapping existing Infrastructure code

**Tue Oct 20 — GitHub connector as MCP tools.** Add GitHub as a second
source type, exposed as MCP tools.
- Implement `get_github_release()` and `get_github_issues()` via GitHub's REST API
- Register them alongside the web page tools

**Wed Oct 21 — Agent investigation loop.** Let the agent decide what
to look at next instead of following a fixed sequence.
- Loop: agent sees a change, decides if it needs more info, calls a tool, inspects the result, repeats or finalizes
- Cap the number of tool calls per investigation so it can't run away

**Thu Oct 22 — Grounded notification generation.** Turn investigation
findings into the evidence-backed notification format from the spec.
- Prompt for "what changed / why it matters / confidence / evidence" using only facts gathered via tool calls
- Make sure every claim links back to a real source

**Fri Oct 23 — End-to-end agentic demo test.** Prove Demo 3 (agentic
investigation) actually works.
- Run the full flow against a real GitHub repo release
- Fix rough edges — this is the week the AI story depends on most

## Week 4 — RAG + production workflow (Oct 26 – Oct 30)
Goal: give the agent memory and make it production-sturdy.

| Date | Day | Hrs | Focus | Status |
|---|---|---|---|---|
| Oct 26 | Mon | 2h | Vector store + embeddings | [x] |
| Oct 27 | Tue | 3h | RAG retrieval | [x] |
| Oct 28 | Wed | 3h | User interest profile | [x] |
| Oct 29 | Thu | 3h | Retries, timeouts, idempotency | [x] |
| Oct 30 | Fri | 3h | Execution state + dead-letter handling | [x] |

**Mon Oct 26 — Vector store + embeddings.** Get the infrastructure in
place to store and search embeddings.
- Set up Azure AI Search (or a simpler local vector store to start)
- Generate and store embeddings for each observation's summary

**Tue Oct 27 — RAG retrieval.** Let the agent ask "have I seen
something like this before?"
- Add retrieval of semantically similar past observations for a watch
- Feed the top matches into the classification/investigation prompt as context

**Wed Oct 28 — User interest profile.** Let a user's stated interests
shape relevance judgments.
- Add a simple interest profile (technologies, languages, things to care about)
- Use it as extra context in the relevance/meaningful-change prompt

**Thu Oct 29 — Retries, timeouts, idempotency.** Make the pipeline
resilient to transient failures.
- Add retry policies around external calls (fetches, LLM calls)
- Make watch execution idempotent so a retried run doesn't double-notify

**Fri Oct 30 — Execution state + dead-letter handling.** Make failures
visible and recoverable instead of silent.
- Track execution state per watch run (started/succeeded/failed/retrying)
- Add a dead-letter path for runs that fail repeatedly

## Week 5 — Evaluation + productionization (Nov 2 – Nov 6)
Goal: prove it actually works, and make it deployable. Don't skip this week.

| Date | Day | Hrs | Focus | Status |
|---|---|---|---|---|
| Nov 2 | Mon | 2h | Build evaluation dataset | [x] |
| Nov 3 | Tue | 3h | Run evaluation | [x] |
| Nov 4 | Wed | 3h | Observability | [x] |
| Nov 5 | Thu | 3h | Security | [x] |
| Nov 6 | Fri | 3h | CI/CD + deploy | [~] CI done; deploy deferred |

**Mon Nov 2 — Build evaluation dataset.** Start collecting labeled
examples to measure the system against.
- Gather ~100 historical changes (a mix of meaningful and not) from sources you're already watching
- Label each one (meaningful: yes/no) to create a ground-truth set

**Tue Nov 3 — Run evaluation.** Measure how good the relevance filter
actually is.
- Run the classifier against the labeled set; compute precision/recall/false positives/negatives
- Tune the prompt or thresholds based on results; re-run until it's reasonably good

**Wed Nov 4 — Observability.** Make the system's behavior visible,
not just its output.
- Add Application Insights/OpenTelemetry tracing across fetch → diff → LLM → notify
- Track tokens, latency, and failures per watch execution

**Thu Nov 5 — Security.** Lock down secrets and access before
deploying anywhere public.
- Move connection strings/API keys to Key Vault
- Add Entra ID auth and use Managed Identity for Azure resource access

**Fri Nov 6 — CI/CD + deploy.** Get the app into Azure for real.
- Write Bicep for the core resources (Cosmos DB, Container Apps/Functions, Key Vault, App Insights)
- Set up a GitHub Actions pipeline that builds and deploys on push to master

## Week 6 — Polish (optional stretch) (Nov 9 – Nov 13)
Goal: make the existing product excellent — don't add new features.

| Date | Day | Hrs | Focus | Status |
|---|---|---|---|---|
| Nov 9 | Mon | 2h | Dashboard UI polish (done Nov 17) | [x] |
| Nov 10 | Tue | 3h | Execution history view | [x] Nov 25 |
| Nov 11 | Wed | 3h | Prepare Demo 1 + Demo 2 | [ ] |
| Nov 12 | Thu | 3h | Prepare Demo 3 | [ ] |
| Nov 13 | Fri | 3h | Final polish | [ ] |

**Mon Nov 9 — Dashboard UI polish.** Make the watch list look like a
real product.
- Add status indicators (🟢/🟡) and "last checked"/"last important change" summaries per watch

  **Done (Nov 17):** Health badges (🟢 Healthy / 🟡 Needs attention / 🔴 Stopped / Paused / Waiting for first check) computed by `WatchHealthEvaluator` from watch status + latest run, with the failure reason shown under the badge. New `GET api/watches/summaries` assembles one row per watch (health, last error, last change, last important change with category + AI summary). Relative times, friendly frequencies, a Check now button, and copy on the Home and Watches pages explaining the product is for changes that need *interpreting*, not price/threshold alerts. **Bug found by deliberately testing failure:** the scheduler judged "due" by last *successful* check, so a failing watch was retried every polling tick and dead-lettered within ~30s — any brief network blip could permanently stop every watch. Fixed with `Watch.LastAttemptAt` + `WatchSchedule.IsDue`; verified live (1 attempt in 70s instead of 3 in 30s). 31 tests pass (11 new). Added a real "Microsoft Investor Relations Key Updates" watch and kept "Broken Source Test 2" as a ready-made failure example for demos.

  **Also Nov 17 — failure & load testing:** 19 fast in-memory tests for the check pipeline, dashboard rows and scheduler (fakes in `tests/.../Fakes/TestDoubles.cs`; 50 tests total). Load test (40 watches, every check a meaningful change, real OpenAI, separate Api + database): 0 failures, but only ~16 checks/min — sequential scheduler is the bottleneck (each watch checked every ~160s vs 60s target); dashboard up to 1.1s at 40 watches; no OpenAI rate limits, Cosmos emulator throttled. Api-down test led to: friendly "can't reach the monitoring service" banner on the Watches page, anonymous `/health` liveness endpoint, and a fix so a database error while the scheduler lists watches no longer shuts down the whole Api. Remaining known issues (AI outages count toward dead-lettering, sequential scheduler, dashboard over-reads, multi-instance duplicates, orphaned records on delete) deferred — candidates for Fri "Final polish".

**Wed Nov 18 — Critical diff bug + page-moved fixes + cost audit (done).**
Found Nov 17 (see `TESTING.md`): the HTML cleanup flattened every real page onto one line,
so every diff was "whole old page / whole new page", cut off at 4,000 characters — the AI
never saw the actual change on real pages.
- [x] Fix: keep line structure in `HtmlNormalizer` (one line per heading, paragraph, list item, etc.) — 39e9848
- [x] End-to-end test: real-looking HTML → cleanup → diff → contains only the new release
- [x] Old one-line snapshots get a fresh baseline instead of one false alert (snapshots now carry a format version)
- [x] Scenario 8 — page moved or broken: redirects and "page not found"-style pages now show 🟡 with the reason; friendly fetch errors (404, 403, 5xx, unknown domain); Edit button in the UI; after a broken spell the diff is against the last *real* page — 3f14c73
- [x] Cost audit (Scenario 9): random ids (e.g. Microsoft's trace id) no longer count as changes; run records expire after 30 days; deleting a watch deletes its history — 11b8962 (97 tests)
- [x] Full prioritized testing plan written in `TESTING.md` (13 areas, incl. concurrency and upgrade testing) — 2f9837f

**Thu Nov 19 (done):**
- [x] 1. SSRF — the server could be made to read its own private data (`localhost`, disguised forms, cloud metadata); now refused at connect time (every redirect hop, no DNS rebinding) and when saving a watch — 4b6a6d6
- [x] Notifications (small version): meaningful change → automatic investigation → notice on a new Notifications page; never lost (pending + retry), never twice (notice Id = change Id); first live notice produced — 87b32fb. Real email waits for the Azure deploy.
- [x] Real-data bug: Microsoft watch wrongly shown as "moved" (`/investor` → `/investor/default`) — 24f7705

**Fri Nov 20:** no session.

**Mon Nov 23 (done, late start):**
- [x] 2. Prompt injection — new eval mode (`-- injection`) runs planted-text pages through the real classifier + agent. Before: fake alarm 5/5, data leak 5/5 (the agent sent the user's criteria to an attacker address). Fixed: page text fenced as untrusted, AI-aimed lines removed before judging + warning on the notice, agent may only open the watched page or links on it, off-site links stripped from notices. After: 0/5 on every attack; classifier eval still 97/97 — 765ac8d (188 tests)
- [x] Real bug: `get_github_issues` said "no open issues" on busy repos (newest 10 items were all pull requests) — the "flaky" test — a1c7481

**Tue Nov 24 (done):**
- [x] 5. AI-outage resilience — an AI failure (outage, bad key, no credit) no longer counts toward stopping a watch; the dashboard explains it in plain language; the change is analysed and notified once when the AI is back. Live test with a deliberately wrong API key: 5 failed checks, still Active, then recovered with one notice — 3574fbd (196 tests)

**Next, agreed order:**
- [x] Execution history view (below) — done Nov 25 (9d0f00b, 205 tests, TESTING.md Scenario 14)
- [~] Demo prep (below) — Demo 2 rehearsed Dec 1 (2c044d7, TESTING.md Scenario 15)
- [ ] 3. Correctness/grounding — redesign false alarm (2 of 5 runs); "canary" releases; add real-page examples to the evaluation
- [ ] 4. Weird inputs — page over 2 MB, JavaScript-only page, non-English, PDF/image URL, redirect loop, slow page, nonsense watch request
- [ ] 7. Cost limits — minimum check frequency; daily AI budget

**Tue Nov 10 — Execution history view.** Let a user see what the
agent actually did, step by step.
- Add a timeline view per watch: fetch → change detected → AI analysis → investigation → notification, with timestamps

**Wed Nov 11 — Prepare Demo 1 + Demo 2.** Get the simple and
filtering demos interview-ready.
- Script and rehearse "watch this repo for releases" and "only notify me about security/breaking changes," with sample data lined up

**Thu Nov 12 — Prepare Demo 3.** Get the agentic investigation demo
interview-ready.
- Script and rehearse the full detect → investigate → report flow, with the UI showing the agent's steps

**Fri Nov 13 — Final polish.** Spend the last session fixing things,
not adding anything new.
- Fix whatever broke during demo rehearsal
- Re-read notifications/UI copy for clarity; cut anything confusing
