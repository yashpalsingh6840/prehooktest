# SSIS → C# Migration Toolkit — Consolidated PoV Context

**Purpose:** one source document for building a Point-of-View deck. Consolidated from the non-plan
docs in `Docs/` (`Tool-Handover-Overview.md`, `PoC-Architecture-Overview.md`,
`Independent-Review-Report-2026-09-25.md`, `Gate-Report-Findings-2026-09-09.md`,
`Gate-Report-Findings-2026-09-13.md`). Plan and review-prompt files were deliberately excluded.
A short UI section (section 4) lists the options visible in the SsisUi Pipeline screen; the
per-card detail is filled in from the UI source review.

Evidence tags: **[RUN]** = built/ran and observed; **[CODE]** = reasoned from source.

---

## 1. The story in one paragraph

Organisations running SSIS packages face a migration to modern, testable, source-controlled C#.
We built a toolchain that reads the packages' raw XML (no SSIS install, no SSISDB, no VPN),
understands control flow, data flow, expressions and SQL, and **generates a buildable C# project
plus a starter test project** per package. Whatever cannot be translated mechanically is not
guessed: it is reported as a **tiered gap**, and only the gaps that genuinely need judgement go to
an AI, with a human sign-off before anything lands in the code. A second phase **validates** the
generated code against the original `.dtsx` with independent gates.

**Headline messages**
- **Deterministic by design.** Same input gives byte-identical output; extract, generate, build,
  test and coverage make zero LLM calls.
- **"Measure, don't guess".** Where SSIS behaviour is undocumented (float-to-int rounding, Lookup
  duplicate keys, Merge Join type codes, disabled-task semantics), small packages were run through
  the real SSIS engine (`dtexec`) and the measured behaviour was reproduced in C#.
- **"Gaps, not guesses".** An unmeasured or unsupported shape becomes a named, tiered gap, never
  silent wrong output.
- **AI cost scales with gaps, not packages.** A clean package costs zero AI tokens.
- **Runs anywhere.** Works on a client laptop or CI agent with only .NET installed.

---

## 2. What was built — the toolkit

| Tool | Role |
|---|---|
| **`ssisx`** | Core CLI: extractor + C# generator. Reads `.dtsx`/`.dtproj`/`.ispac`, writes runnable C#. |
| **`Etl.Core`** | Hand-written C# runtime library the generated code calls (bulk SQL write, CSV/Excel read, run host). Written once, referenced by every generated project. |
| **`svk`** | Optional, read-only review kit: plain-English **walkthrough** and deterministic **sample data**. Never edits, never writes C#. |
| **SsisUi** | Web UI that drives the pipeline step by step and shows results (section 4). |
| **Rewrite Validator** | Separate, independently built validator that checks the generated rewrite against the original `.dtsx` (section 6). |

**Tech stack:** C#/.NET (CLI on .NET 8; generated output targets .NET 8 or .NET 10 by flag, with
EF Core 9.0.15 vs 10.0.11 respectively); EF Core; Microsoft's real T-SQL parser (ScriptDom); a
hand-built SSIS expression parser/evaluator verified against the real SSIS evaluator;
`ExcelDataReader` (no Windows-only Excel driver); xUnit + coverlet.

### Why extraction is portable (the key design decision)
Raw XML is parsed directly: not through the SSIS object model, GAC, a live SSIS install or SSISDB.
Therefore: any machine with .NET, any SSIS version, deterministic output. One canonical `spec.json`
per package feeds every other command; nothing re-parses the XML.

### Commands
| Command | Input | Output |
|---|---|---|
| `ssisx extract` | folder or `.dtsx` | spec, inventory, complexity/readiness report, lineage, conformance obligations, generated expression tests |
| `ssisx generate` | same + `Etl.Core` + fills folder | buildable C# project, starter test project, gap work packets |
| `ssisx apply-fills` | human/AI answers to gaps | copies validated answers into generated code; reports outstanding |
| `ssisx apply-tests` | optional extra hand-picked tests | copies in and builds each file; non-compiling files are rejected and removed |
| `svk walkthrough` | extract output | execution-order plain-English description |
| `svk sampledata` | extract output | deterministic, schema-correct CSV/TXT/XLSX/SQL sample data |

Typical flow: `extract` (cheap, read-only, whole portfolio) then `generate` (usually per package
or small batch) then `dotnet build` / `dotnet test`.

---

## 3. The tiered gap model (the trust mechanism)

| Tier | Meaning | Example | Who resolves | What lands in code |
|---|---|---|---|---|
| **1 Missing Datum** | One fact absent from the `.dtsx` | Lookup join key not saved | AI proposes, **human confirms** | Nothing AI-written; a datum in JSON, deterministic emitter writes the C# |
| **2 Missing Logic** | Logic exists but is not mechanically translatable | Script Task / Script Component | AI drafts port, **human reviews** | Provenance-stamped C# in a `fills` file |
| **3 Missing Tool Support** | Tool has no model for the shape | Unsupported component combo | **Nobody via AI, deliberately** | Nothing; becomes a tool-builder backlog item |

**Why Tier 3 is refused:** AI patching would hide a systemic tool gap behind one-off workarounds.

**Mechanics**
- Every gap gets a self-contained **work packet** (markdown: question, evidence, answer format).
- Answers live in **`fills-library/`**, outside the disposable output folder and tracked in git.
- `apply-fills` reports each answer **Applied / Stale / Orphaned**. Stale (evidence hash changed)
  and orphaned answers are refused, never silently applied.
- **Compile-time enforcement:** an unfilled Tier-2 gap generates an empty `partial` method, so the
  build fails with one clear error (`CS8795`) per open gap. No silently dropped logic.

### Tests
- **Starter tests (A):** auto-generated with every `generate`, no AI. One test per generated
  method (SQL statements, sources/sinks, transforms, routers, loops). Expected values come from the
  oracle-verified expression engine. `dotnet test --filter Category!=Integration` is an
  always-green baseline needing no DB, files or client connection.
- **AI test gaps (B):** `TEST-ORACLE` (test for ported script logic or complex split) and
  `LOCAL-DATA` (realistic sample file for a real source).
- **Optional enrichment (C):** `apply-tests` adds voluntary extra coverage to a green package;
  not gap-related.

### Sample and test data
- `svk sampledata`: seeded (hash of package, component, column, seed, row), byte-identical per
  seed, ~10% NULLs (not Excel), schema-correct not business-realistic; Lookup reference tables
  seeded ~70% match / ~30% no-match.
- Generated test project: **Tier A** synthetic reference sample (not read at runtime) and
  **Tier B** real `TestData/` file (supplied via `LOCAL-DATA` fill) that makes the
  `Category=Integration` real-read test pass.

---

## 4. UI options (SsisUi → Pipeline screen)

Left navigation: **Phase 1 — Extract/Generate:** Dashboard, Extracted Data, Generate (submenu),
Applied Fills, Applied Tests, Coverage, Sample Data, Package Explorer (submenu).
**Phase 2 — Validation:** Dashboard, Report (submenu).

Pipeline page — each card runs one real `ssisx`/`svk` step against the workspace Input Path and
streams output live; every card has an info icon, a folder shortcut and a Rerun button with
last-run timestamp/status.

**Phase 1 — Extract/Generate** (turns SSIS packages into a generated C# solution, builds and tests)

| Card | What it does | Underlying step | AI? |
|---|---|---|---|
| Extract | Parse packages into spec, inventory, readiness, lineage | `ssisx extract` | No |
| Walkthrough | Plain-English execution-order description | `svk walkthrough` | No |
| Sample Data | Deterministic schema-correct sample data | `svk sampledata` | No |
| Generate | Write buildable C# project, starter tests, gap packets | `ssisx generate` | No |
| Apply Fills | Apply reviewed Tier-1/2 + test/data answers | `ssisx apply-fills` | AI-authored input, human-reviewed |
| Apply Tests | Add optional extra tests, each verified by build | `ssisx apply-tests` | AI-authored input |
| Build | Compile generated solution | `dotnet build` | No |
| Coverage | Run non-Integration tests with coverage, own-code vs `Etl.Core` split | `Run-Coverage.ps1` | No |

**Phase 2 — Validation** (checks each generated package against its `.dtsx`, summarises what needs a human)

| Card | What it does | AI? |
|---|---|---|
| Validate | Run the independent gates (SQL parity, graph parity, schema parity) | No |
| Evidence Packets | Build per-component evidence for items gates cannot prove | No |
| AI Review | Tier-2 AI adjudication over evidence packets (business-logic equivalence) | Yes |
| Final Summary | Per-package rollup: Tool-Verified / AI-Verified / Human-Needs-Review | No |

**What the app is:** "SSIS Rewrite Studio", a local, single-developer, Windows-only UI (React/Vite
client on :5173, Express + SQLite server on :5174 streaming process output over SSE; run history
stored locally; no auth). It only runs the CLIs and shows their artifacts; it makes **no AI calls**
itself and is not part of the client deliverable. Source: `Tools/SsisUi/README.md`.

**Step-to-command mapping and outputs**

| Card | Command | Key outputs |
|---|---|---|
| Extract | `ssisx extract --recursive` | `packages/<Pkg>.spec.json` (deterministic, redacted), inventory, findings, portfolio digest, generation-readiness, lineage, conformance rules, generated expression tests |
| Walkthrough | `svk walkthrough` | `<Pkg>.walkthrough.md` plus a claims file; optional, read-only, does not block Generate |
| Sample Data | `svk sampledata` | CSV/TXT/XLSX/SQL/DDL samples, Lookup reference tables; synthetic, not client data |
| Generate | `ssisx generate --etl-core --framework --fills` | buildable C# + starter xUnit tests per package, `gaps/<Pkg>/*.md` work packets, `gaps.json`, `generate-report.md`, `HOW-TO-FILL-GAPS.md`. Exit 3 = gaps remain (normal) |
| Apply Fills | `ssisx apply-fills` (popup with instructions first) | `fills-applied.json`: Applied / Stale / Orphaned. Fills are written outside the app by a human or AI session (`/ssisx-fill`) |
| Apply Tests | `ssisx apply-tests` (optional) | `tests-applied.json`; each extra test file build-checked, non-compiling files removed |
| Build | `dotnet build Generated.slnx -c Release` | console output |
| Coverage | `Run-Coverage.ps1` | `coverage-report.md` (line/branch %, unit tests only, Integration excluded) |
| Validate | `ssis_validator validate` | `gate_reports/<Pkg>/gates/*`; verdicts Match / NormalizedMatch / Mismatch / LeftOnly / RightOnly / Unrecognized / Unverifiable. Gate 1 SQL parity, Gate 2 control/data-flow graph parity, Gate 3 per-component column schema parity. About half of findings are Unverifiable by design |
| Evidence Packets | `ssis_validator ai-context` | `ai_context/<Pkg>.ai-context.md/json`; pure extraction, packages only the Unverifiable/LeftOnly judgement items |
| AI Review | manual, in Claude/Copilot (`/ssis-tier2-review`) | `<Pkg>.ai-review.md/json`; AiConfirmedMatch / AiSuspectedDiscrepancy / AiInconclusive / AiNotApplicable. **The only AI step in Phase 2**, advisory, never promotes a deterministic verdict; the UI records completion with a Done button |
| Final Summary | `ssis_validator final-summary` | `final_review/<Pkg>.final-summary.md/json`; four buckets: Tool-Verified, Exception, AI-Verified, Human-Needs-Review (no AI call itself) |

Phase 2 is blocked until Generate has run. A teal "Run Validate + Packets" button runs validate and
evidence packets for every package (Final Summary is intentionally excluded; run it after AI Review).

**Sidebar pages (appear once their step has run)**
- **Dashboard (Phase 1):** live portfolio rollup from spec files and `gaps.json`.
- **Extracted Data:** raw spec viewer per package; opens Package Explorer drawer.
- **Generate > Report:** per-package view of every gap that stopped full generation.
- **Generate > Gaps:** gap explorer with each work packet and a **fill editor** (structured form for
  Tier-1 decisions; Monaco editor for Tier-2, test-oracle and local-data fills).
- **Applied Fills / Applied Tests:** what the last run found and whether each file was usable.
- **Coverage:** renders `coverage-report.md`.
- **Sample Data:** browser for synthetic samples.
- **Package Explorer (per package):** Walkthrough narrative ("not AI-written") and an editable
  **Rule Reviews** table (status NotValidated / Validated / Blocked).
- **Phase 2 Dashboard:** per-package validation status summary.
- **Report (per package):** gate stages, evidence packet, AI review and final summary.
- Also: Settings (tool paths), in-app Guide.

**Validator example (sample data, not client evidence):** `Package` final summary was
22 Tool-Verified, 0 Exception, 0 AI-Verified, 6 Human-Needs-Review; the six are all Tier-2
AiSuspectedDiscrepancy on Script Components (e.g. `DateTime.Now` per row in local time vs a single
UTC `ctx.LoadedAtUtc`). The validator's Phase A+B work resolved 10 of 82 originally Unverifiable
Gate-3 findings.

**Deck cautions**
- "Gate 3" means two things: the validator's per-component schema parity, and the separate
  dev-only `Validation/` golden-corpus data comparison harness (2 corpus entries; mechanism proven,
  not a full golden corpus).
- `Docs/Exec-Deck/*.html` is an RBC-wide executive briefing whose figures are mostly TBD
  placeholders; no numbers there can be cited.
- The UI README still mentions a "Test" step; the current UI has Apply Tests (optional) only.
- Nothing is executed against real data: generated code is built and unit-tested, not run against
  client runtime data.

---

## 5. Capability coverage

| Category | Supported | Limits |
|---|---|---|
| **Control flow** | Execute SQL (incl. cross-database), Data Flow, nested Sequence Containers, ForEach Loop (file enumerator; SQL or Data-Flow body), For Loop, File System Task, Script Task (reviewed seam), Expression Task, `OnError` handlers, disabled-task skipping, real concurrent branches, precedence constraints (Success, Success+Expression, Failure, plus narrow Completion/Expression-only) | Other constraint combinations are gaps |
| **Sources** | Flat File (delimited + fixed-width), OLE DB, ADO NET, Excel, XML Source | Excel query mode: whole sheet or simple AND-ed WHERE |
| **Transforms** | Derived Column, Data Conversion (9 targets), Conditional Split (incl. multi-hop remerge), Lookup (full cache, match/no-match), Multicast, Sort, Merge/Union All, Merge Join, Aggregate (Count, CountAll, CountDistinct, Sum, Avg, Min, Max), Row Count, OLE DB Command, SCD, Percentage Sampling, Copy Map, Script Component (reviewed seam), numeric coercions (6 measured pairings) | Lookup full-cache only; Character Map is a Tier-3 gap |
| **Destinations** | OLE DB, ADO NET, Flat File (real padding/truncation) | — |

Anything outside is an honest Tier-3 gap. (The older handover doc understates Aggregate, Completion
constraints, Excel WHERE, For Loop, Copy Map, Pct Sampling and XML Source, and overstates Character
Map; the review report corrects this.)

### Runtime behaviour matched to SSIS
- **Streaming:** sources yield rows one at a time; SQL destination uses native bulk copy via a
  streaming reader; flat-file destination writes row by row. Aggregate, Merge Join and
  Split-then-remerge buffer by nature. Bad-row redirection is row-by-row, not bulk.
- **Parallelism:** independent SSIS branches run concurrently (`Task.WhenAll`); sequential stays
  sequential; a single data flow is never auto-partitioned (faithful, not a perf rewrite).
- **Transactions:** sequential work shares one all-or-nothing transaction; each concurrent branch
  gets its own (sibling commits stand if another fails, as in SSIS); failure handlers run after
  rollback outside the transaction; secondary databases get a separate autocommit connection;
  later reads of earlier uncommitted writes use `sp_bindsession` to avoid a self-deadlock.

---

## 6. Validation (Phase 2) — independent confirmation

A separately built `RewriteValidator` checks the generated rewrite against the real `.dtsx`
through three gates:
1. **Gate 1 — SQL/schema parity**
2. **Gate 2 — control-flow / data-flow graph parity**
3. **Gate 3 — schema parity** (plus construct presence)

Each item is rolled up as **Tool-Verified / AI-Verified / Human-Needs-Review**.

**Evidence from the real third-party portfolio (RBC_Demo_ETL, 5 packages, 15 gate reports)**
- 2026-09-09: all 15 reports clean after a validator bug (destination "declared shape" read from
  buffer type instead of the target-table column) was fixed. **Zero real bugs in `ssisx`/`Etl.Core`.**
- 2026-09-13: Package_Transforms (35 Tool / 12 AI / 30 Human-Review) and Package_Legacy (10 / 2 / 3):
  all ~33 review items traced to three root causes, none a translation bug:
  1. Gate 2 text search found no trace of correctly folded components. **Fixed** by emitting an
     inline comment per pipeline component above each generated Data Flow method.
  2. Gate 3 expected one wrapper class per Sort/Merge/Union All/Row Count, but pass-through
     translation inside Conditional Split remerge is correct by design.
  3. A disabled task's rollup disagreed with its own per-item conclusion.
- A real orphaned-file defect in `Etl.Core` was also found and fixed (standalone build restored).

---

## 7. Automation and AI ergonomics

- **Scripts:** `Run-Pipeline.ps1` (full mechanical pipeline, no chat needed), `Run-Survey.ps1`
  (portfolio survey zip for clients), `Publish-Survey.ps1` (self-contained `ssisx.exe`),
  `Verify-GeneratedBuild.ps1`, `Run-Coverage.ps1`; dev-only `Run-Tests.ps1`.
- **Chat commands** (identical sets for Claude Code and GitHub Copilot): `/ssisx-extract`,
  `-walkthrough`, `-generate`, `-fill` (AI), `-test` (AI), `-more-tests`, `-rewrite`
  (orchestrator, stops at both AI boundaries), plus unattended batch (`/ssisx-batch`).
- **Token efficiency:** AI only at the two judgement points; prompts name exactly one thing to
  read; work packets per component; `-Quiet` redirects subprocess noise to a log; unattended batch
  splits the mechanical phase from the judgement phase.

---

## 8. Origin PoC (SSISDB execution framework) — context only

The project began as two SSIS packages (`LoadEmployees`, `LoadReferenceData`) deployed to an SSISDB
catalog and driven by a thin T-SQL control API (`ctl.usp_StartPackage/StartRun/PollRun/
PollCorrelation`) so an app passes just a package name and a flat parameter bag.
- Stable values via SSISDB environments, volatile values via per-execution overrides
  (concurrency-safe).
- Connection credentials protected end to end by SSISDB sensitive values, proven with a live
  login (only legal consumer is a connection-manager property).
- Open PoC-to-production items: unsigned `ctl` procedures (need certificate signing, not
  `TRUSTWORTHY`), no cross-package concurrency limiter/timeout, one environment, default 365-day
  retention (verbose logging ~769 vs ~34 messages), master-key password in a doc, execution
  identity / file-share ACL design.

Useful as the "why migrate" backdrop: SSISDB hosting, build needing Windows + SSDT, and
identity/ACL complexity are all things a C# job removes.

---

## 9. Honest findings and limitations (independent review, 2026-09-25)

**Strengths [RUN]:** 840/840 main-suite tests (997 via `Run-Tests.ps1`); all in-scope generated
code builds 0 warnings/0 errors; extraction fast and linear (50 x 341 KB packages in 5.5 s);
malformed input fails loudly and cleanly; `apply-fills` refuses stale/orphaned fills; compile-time
seam enforcement holds; no passwords in generated config; every component type in the real RBC
portfolio is modelled.

**Weaknesses to be upfront about**
- **Starter tests are weaker than they look:** a mutation test planted 18 realistic bugs; only
  **4/18 (22%)** failed any non-Integration test (**0/9** on real RBC packages). Own-code coverage
  on real packages is **33–64%**, not 90%+ (the 90%+ figure holds only for CSV-sourced packages
  with the fakes-only happy path). Recommended deterministic strengthening targets >60% kill rate.
- **Three silent-wrong-output paths** contradicted "gaps, not guesses": precedence cycles /
  dangling constraints, column-less Script Components, and ignored `.dtsConfig`.
- Identifier-collision handling can compile into wrong data (latent).
- Pipeline scripts under-report or over-abort in places (coverage exit code, one bad package
  aborting a portfolio, stale files surviving a regenerate); `Run-Survey.ps1` calls a retired verb.
- Portfolio digest leaks names despite claiming client-safety; default redaction strips only
  passwords.
- Work packets ~67% duplicated; some not truly self-contained; the 24.6K-char Copilot instructions
  file (sent every turn) is the biggest token cost, roughly 5x the whole packet corpus.
- Readiness headline misleading ("0 of 5 generatable" is driven by 8 encrypted-password
  acknowledgements; 4/5 are otherwise ready). No CI in the repo.
- Code health: `PackageGenerator.cs` 4,677 lines.

**Ranked remediation (about 10–12 engineer-days total):** (1) fix pipeline-honesty bugs, ~1 day;
(2) close silent-wrong-output holes, ~3 days; (3) shrink AI standing context and auto-close
LOCAL-DATA/ENCRYPTED-SECRET, ~2 days, ~130K+ tokens saved per session; (4) make packets
self-contained, ~1.5 days; (5) raise starter-test strength, ~4 days.

Note: this review described a working tree with 41 uncommitted changes; confirm which items are
since fixed before quoting them as open.

---

## 10. Deck skeleton suggestion

1. Problem: why SSIS migrations stall (risk, opacity, undocumented semantics)
2. Approach: parse raw XML, deterministic spec, generate C#
3. Trust model: measure-don't-guess and the three tiers
4. Where AI fits (and where it deliberately does not) — human sign-off diagram
5. The pipeline in the UI: Phase 1 cards then Phase 2 validation
6. Coverage of components and runtime fidelity (parallelism, transactions, streaming)
7. Proof: real third-party portfolio results, independent validator, zero translation bugs found
8. Honest gaps and the remediation roadmap
9. Cost model: AI cost scales with gaps, not packages
10. Next steps

Diagram sources: Mermaid pipeline and command-map diagrams in `Tool-Handover-Overview.md` §10.
