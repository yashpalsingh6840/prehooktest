# Prompt — SSIS-to-C# Migration Toolkit PoV deck (Claude for PowerPoint)

Paste everything below the line into the Claude add-in in PowerPoint. It is self-contained: the
add-in has no access to the repo, so every fact it needs is included here. Before presenting,
replace each `[TBD: ...]` placeholder with the real RBC figures, or delete it.

---

## Your task

Build an **8–10 slide Point-of-View deck** in this PowerPoint file for **internal leadership**.
The goal is to secure approval and investment to take our SSIS-to-C# migration toolkit from a
proven, promising tool to a hardened, repeatable delivery capability.

**The story in one line:** we built a toolkit that converts SSIS packages into tested, buildable
C#. A deterministic engine does almost all of the work, and AI is used only where human judgement
is genuinely needed. We have already run it against RBC's SSIS packages with promising results.
We now want to strengthen it, mainly with stronger unit tests plus a short list of known fixes,
before scaling it to client engagements.

**Audience:** internal executives (delivery, practice and technology leadership). They are smart
but not SSIS specialists. Keep every slide to one clear message. Put technical depth in the
speaker notes, not on the slide.

---

## Rules (follow strictly)

1. **Use only the facts in this prompt.** Do not invent numbers, client names, savings
   percentages, timelines or customer quotes. Where a number is missing, insert a visible
   placeholder such as `[TBD: RBC package count]`. Do not estimate one.
2. **One headline per slide, written as a takeaway sentence** (for example, "AI only touches the
   2–5% of work that needs judgement"). Not a topic label like "AI Usage".
3. **Keep slide text short:** at most about 30–40 words of body text per slide, a maximum of
   3–5 bullets, and no paragraphs. Prefer diagrams, flows, tables and big-number callouts.
4. **Write full speaker notes on every slide** (80–150 words), including the supporting detail
   and the facts below, so the presenter can answer follow-up questions.
5. **Visual style:** clean and corporate, with plenty of white space and one accent colour. Use
   two semantic colours consistently on every slide:
   - **Blue** = deterministic, done by the tool
   - **Amber** = AI-assisted, with human sign-off
6. **Tone:** confident and evidence-led, not hype. Present weaknesses as findings with a fix
   (roadmap), never hidden. That candour is part of the pitch.
7. Use the existing slide master or theme if one is present; otherwise apply a simple modern
   theme. Add slide numbers.

---

## Core facts you can use

### The problem we solve
- SSIS packages are opaque XML. Their runtime behaviour is often undocumented: how a float
  rounds to an int, which duplicate a Lookup keeps, how Merge Join type codes map, whether tasks
  after a disabled task still run.
- SSIS packages need Windows plus Visual Studio/SSDT to build, and an SSISDB catalog to run.
  They are hard to unit test, review or version properly.
- Manual rewrites are slow, inconsistent and risky. Silent behaviour differences show up as bad
  data in production.

### Our approach: deterministic-first, AI at the edges
The pipeline runs in two phases (this is also the layout of our "SSIS Rewrite Studio" UI):

**Phase 1 – Extract / Generate**

| Step | What it does | Who |
|---|---|---|
| **Extract** | Reads the raw `.dtsx`/`.dtproj`/`.ispac` XML directly. No SSIS install, no SSISDB, no VPN; runs on any machine with .NET. Produces one canonical, redacted spec per package, plus an inventory, complexity/readiness report, lineage and conformance "obligations". Deterministic: same input gives byte-identical output. | Tool |
| **Walkthrough** | `svk` writes a plain-English, execution-order description of each package, plus deterministic sample data. Read-only, for a human sanity check. | Tool |
| **Generate / Emit** | Writes a buildable C# (.NET 8 or .NET 10) project per package. It has one method per SSIS task/component, named and numbered exactly like the package and the walkthrough, so a reviewer can map one to the other line by line. It runs on a shared, hand-written runtime library (Etl.Core) that handles streaming reads, SQL bulk copy and transactions. It also writes a starter xUnit test project automatically. | Tool |
| **Fill gaps** | Anything that cannot be translated mechanically becomes a self-contained "work packet". AI drafts the answer and a human confirms it. | AI + human |
| **Apply / Build / Test / Coverage** | Validated answers are copied in; the solution is built and the tests are run with a coverage report. | Tool |

**Phase 2 – Validate**

| Step | What it does | Who |
|---|---|---|
| **Validate** | A separately built validator compares the generated code to the original `.dtsx` through three gates: (1) SQL parity, (2) control-flow and data-flow graph parity, (3) column/schema parity. | Tool |
| **Evidence packets** | For items the gates cannot prove mechanically, packages the exact evidence. No AI involved. | Tool |
| **AI review** | AI judges business-logic equivalence using only the evidence packet. It is advisory and never overrides a deterministic verdict. | AI + human |
| **Final summary** | Each package rolls up into buckets: Tool-Verified, AI-Verified, Exception, Human-Needs-Review. | Tool |

### The UI: "SSIS Rewrite Studio"
A local web app that drives the whole pipeline. It does not run any AI itself. It only runs the
real tool steps and shows their results, so everything it displays is reproducible from the
command line.

- **Pipeline page.** One card per step, arranged in two phases:
  - **Phase 1 – Extract/Generate:** "turns the SSIS packages into a generated C# solution, then
    builds and tests it". Eight cards: Extract, Walkthrough, Sample Data, Generate, Apply Fills,
    Apply Tests, Build, Coverage.
  - **Phase 2 – Validation:** "checks each generated package against its .dtsx and summarises what
    still needs a human". Four cards: Validate, Evidence Packets, AI Review, Final Summary.
- **How a card works.** Each card runs one real step against the workspace's input folder and
  streams the output live. It shows the last run time and a status: ✓ = success, ! = finished with
  gaps or findings to review. Each card also has an info icon explaining the step, a shortcut to
  its output folder, and a Rerun button.
- **AI is visibly marked.** Only three cards carry the AI marker (a purple sparkle with a tinted
  card): **Apply Fills**, **Apply Tests** and **AI Review**. Every other card is deterministic.
  This is the deck's blue/amber idea, built into the product.
- **Run-all buttons.** Phase 2 has a run-all button that validates every package and builds its
  evidence. The AI Review card is a manual "review / review again" step that a human completes in
  Copilot or Claude.
- **Sidebar pages** (each appears once its step has run):
  - **Phase 1 Dashboard:** portfolio rollup.
  - **Extracted Data:** spec viewer.
  - **Generate → Report** and **Generate → Gaps:** each gap with its work packet and an in-app
    **fill editor**. Tier-1 answers use a structured form; Tier-2 and test answers use a code
    editor.
  - **Applied Fills / Applied Tests:** whether each answer was Applied, Stale or Orphaned.
  - **Coverage** and **Sample Data**.
  - **Package Explorer:** the plain-English walkthrough per package, plus an editable rule-review
    checklist.
  - **Phase 2 Dashboard** and **Report:** per package, the gate results, evidence, AI review and
    final summary buckets.
- **Why it matters to executives.** One screen shows exactly where a package is in the migration,
  what the tool proved on its own, what AI suggested, and what still needs a human. Engineers get
  the same steps as scripts and Copilot/Claude commands, so the UI is a cockpit, not a dependency.

### Principles that make it trustworthy
- **"Measure, don't guess."** Where SSIS behaviour is undocumented, we built small packages, ran
  them through the real SSIS engine (`dtexec`), measured the true behaviour, and reproduced it
  exactly in C#. Examples:
  - round-half-to-even when narrowing a float to an int
  - Lookup keeps the first duplicate
  - Merge Join codes run 0 = Full, 1 = Left, 2 = Inner
  - error handlers fire per failure
  - millisecond date maths quantises to 1/300 s

  The expression engine is checked against a corpus measured from the real SSIS evaluator.
- **"Gaps, not guesses."** If a shape is not measured or supported, the tool reports a named gap
  instead of generating something that might be silently wrong.
- **Three-tier gap model** (this decides where AI is allowed):

  | Tier | Meaning | Who resolves it | What lands in the code |
  |---|---|---|---|
  | **Tier 1 – missing fact** | e.g. a Lookup join key that was never saved in the file | AI proposes, a human confirms | Only a confirmed fact; the deterministic generator still writes every line of C# |
  | **Tier 2 – logic to port** | Script Task / Script Component code (C# or VB) | AI drafts the port, a human reviews | Provenance-stamped C# |
  | **Tier 3 – unsupported shape** | A shape the tool cannot model | Deliberately NOT patched by AI | Nothing; it goes on the tool backlog, so systemic gaps stay visible |

- **Safety rails:**
  - An unfilled Tier-2 gap is generated so that the project **will not compile** until it is
    answered (one compiler error per open gap). It is not a silent TODO.
  - Each answer is hash-stamped against its evidence. If the package changes, the answer is
    refused as **Stale**. An answer to a gap that no longer exists is refused as **Orphaned**.
  - All human/AI decisions live in a git-tracked `fills-library`, separate from the disposable
    generated output.
- **AI cost scales with gaps, not packages.** Extract, generate, build, test, coverage and the
  validation gates make zero AI calls. A package with no gaps costs zero AI tokens.
- **Faithful runtime behaviour:**
  - streams rows rather than loading everything into memory
  - independent SSIS branches run concurrently, as SSIS did
  - sequential work shares one all-or-nothing transaction
  - failure handlers log after rollback, as SSIS does
  - a second database uses its own connection
- **Works with the assistants teams already use:** identical slash commands for GitHub Copilot and
  Claude Code (`/ssisx-rewrite` runs the whole pipeline and stops at each AI boundary for human
  review). There is also a PowerShell pipeline for CI with no AI at all, and a self-contained
  survey `.exe` a client can run on their own machine.

### Coverage of SSIS
- **Control flow:** Execute SQL (including cross-database), Data Flow, nested Sequence Containers,
  ForEach / For loops, File System Task, Expression Task, OnError handlers, disabled-task
  handling, concurrent branches, conditional precedence constraints. Script Task is supported as
  a reviewed AI-assisted port.
- **Sources / destinations:** Flat File (delimited and fixed-width), OLE DB, ADO.NET, Excel, XML.
- **Transforms:** Derived Column, Data Conversion (9 target types), Conditional Split, Lookup,
  Multicast, Sort, Merge / Union All, Merge Join, Aggregate (Count / Sum / Avg / Min / Max /
  Distinct), Row Count, OLE DB Command, Slowly Changing Dimension, Percentage Sampling, Copy Map,
  and 6 measured numeric coercions. Script Component is supported as a reviewed AI-assisted port.
- Anything else is reported as an honest Tier-3 gap.

### Evidence and results
- **RBC packages:** already run end to end on RBC's SSIS packages, with promising results.
  `[TBD: number of RBC packages]`, `[TBD: % fully generated with zero blocking gaps]`,
  `[TBD: build/test outcome]`, `[TBD: headline quote or finding from the RBC run]`.
- **Real third-party portfolio (5 packages, about 30 SSIS component types):**
  - We ran the real SSIS packages and the generated C# side by side on the same database. 3 of 5
    matched the SSIS output **byte-for-byte** on the first run.
  - The run exposed 2 real bugs (plus one more found in the follow-up); all were fixed and all
    packages then matched.
  - Every component type in that portfolio is modelled.
- **Independent validator:** across 15 gate reports (5 packages × 3 gates) it found **zero
  translation bugs** in the generated code. The only defect it surfaced was in the validator
  itself, and that was fixed.
- **Breadth:** run against 9 public GitHub SSIS portfolios. All generated code built with
  0 warnings / 0 errors, and every unsupported shape was reported by name. There were no crashes
  or silent guesses.
- **Framework parity:** .NET 8 and .NET 10 targets produced byte-identical data on a real run.
- **Scale and health:** extracts 50 large packages in about 5.5 s and generates them in about
  4.8 s (linear). About 1,000 automated tests guard the toolkit itself.

### Honest findings → roadmap (an independent review, 2026-09-25)
1. **Starter tests are not yet strong enough.** In a mutation test we planted 18 realistic bugs
   in generated code. Only 4 (22%) were caught by the default tests, and coverage of the
   generated code on real packages was 33–64%.
   **Fix:** deterministic test strengthening (distinct values per column, tests of the measured
   coercion rules, exact file-layout checks, per-branch router tests, calling the production code
   directly). Target: more than 60% of planted bugs caught. About 4 days.
2. **A few silent-wrong-output edge cases:** precedence cycles, a Script Component that adds no
   columns, and ignored `.dtsConfig` files.
   **Fix:** turn each into a reported gap. About 3 days.
3. **Pipeline honesty:** some scripts under-report or stop early on edge cases.
   **Fix:** about 1 day.
4. **AI efficiency:** about 67% of work-packet text is duplicated, and an always-loaded Copilot
   instruction file is the largest token cost.
   **Fix:** trim it and auto-close the no-judgement gaps. Saves about 130K tokens per session.
   About 2 days.
5. **Self-contained packets:** some work packets point the AI elsewhere for missing context.
   **Fix:** about 1.5 days.

**Total:** roughly 10–12 engineer-days. Add CI, since the repo has none today.
(`[TBD: confirm which items are already fixed since the review]`)

---

## Slide plan (8–10 slides)

1. **Title.** Headline idea: "Migrating SSIS to tested C#: deterministic engine, AI only where
   judgement is needed." Subtitle: Internal PoV, plus the date. Speaker notes: the one-line story
   and the ask.

2. **The problem.** Why SSIS estates are risky and costly to modernise: opaque XML, undocumented
   runtime behaviour, Windows/SSDT/SSISDB dependency, hard to test, and manual rewrites that risk
   silent data differences. Visual: 3–4 pain-point icons.

3. **Our approach in one picture.** A horizontal two-phase flow, using blue/amber colour coding
   and amber AI touchpoints:
   - **Phase 1:** Extract → Walkthrough → Generate (Emit) → Fill gaps (amber) →
     Build/Test/Coverage
   - **Phase 2:** Validate → Evidence → AI review (amber) → Final summary

   Headline idea: "Deterministic end to end, with two human-reviewed AI checkpoints."
   Lay the flow out to mirror the SSIS Rewrite Studio Pipeline page: two rows of cards, Phase 1
   (8 cards) and Phase 2 (4 cards), with Apply Fills, Apply Tests and AI Review highlighted as the
   only AI-marked steps. Leave a placeholder for a screenshot of the real Pipeline page
   (`[TBD: insert Pipeline screenshot]`). Speaker notes: describe the card statuses (✓ / !), live
   output, the sidebar pages (gaps with fill editor, applied fills, coverage, walkthrough,
   validation report) and that the UI only runs the deterministic tools.

4. **The deterministic engine.** Three columns: Extract (portable, no SSIS install,
   byte-identical spec), Walkthrough (plain-English review), Emit (one method per SSIS component
   on a shared runtime, plus auto-generated tests). Callout: "Measure, don't guess." Use one
   example (e.g. Merge Join codes measured against the real SSIS engine). Notes: list more of the
   measured behaviours.

5. **Where AI helps, and where it is not allowed.** The three-tier table, simplified: Tier 1
   AI + human, Tier 2 AI + human, Tier 3 deliberately not AI. Safety rails as small icons:
   won't-compile-until-answered, stale/orphan refusal, git-tracked decisions. Big-number callout:
   "Zero AI tokens for a package with no gaps."

6. **Independent validation.** The Phase 2 gates as a funnel (3 deterministic gates → evidence →
   advisory AI review → final buckets). Callout: "15 gate reports, zero translation bugs found."

7. **Proof: RBC and beyond.** Big-number tiles: RBC results `[TBD]`, byte-for-byte parity with
   real SSIS, 9 GitHub portfolios with 0 build errors, ~1,000 tests, 50 packages extracted in
   about 5 s. Notes: the side-by-side run story (3 of 5 matched first time, real bugs found and
   fixed, then all matched).

8. **What we learned: hardening roadmap.** A table with three columns (Finding → Fix → Effort)
   for the five review items. Headline idea: "Promising today; about two weeks of focused work to
   make it client-grade." Emphasise unit-test strengthening as the top priority, 22% → >60%
   bug-catch target.

9. **The ask and next steps.** For example:
   - approve about 2 weeks of hardening, including stronger unit tests and CI
   - then a scaled run on the next RBC tranche `[TBD: scope]`
   - then package it as a repeatable offering

   Include success measures: bug-catch rate >60%, % packages generatable,
   `[TBD: timeline/owner]`.

10. *(Optional)* **Appendix – supported SSIS components and how the tool works with GitHub
    Copilot / Claude.** Dense reference slide for Q&A.

---

## Before you finish

- Check every number on the slides appears in this prompt. Flag anything you could not source.
- Keep all `[TBD: ...]` placeholders visible and highlighted (e.g. amber text) so I can fill
  them in.
- Then give me a short list of the placeholders and any slide where you had to cut content for
  space.
