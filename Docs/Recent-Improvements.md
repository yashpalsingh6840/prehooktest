# Recent improvements: SsisUi and the generator tool

Period covered: 2026-12-06 to 2026-12-11. Sections marked **(not yet committed)** are in the working
tree and have passed their tests, but are not in git history yet.

## 1. SsisUi

### 1.1 AI Advisory (new pipeline step)
A step that reads the generated output and the validation results, asks an AI to propose improvements,
lets a person approve them, and then has the AI apply only the approved ones.

- **Flow:** run the pack (no AI), AI writes a plan, you approve chunks, AI implements. Each chunk names a
  home (appsettings or a fill), a model (haiku or sonnet; the opus tier was removed), the files it
  touches, the test that proves it, and the expected coverage impact.
- **Scope:** one package or all packages. Works with Claude or Copilot (a toggle, with assistant-specific
  prompts). Focus areas include coverage and maintainability.
- **Context pack:** per-package context now includes outstanding Validation findings and an
  "unconsumed attributes" list (settings in the packages that the tool never reads).
- **Visibility:** the card shows findings, plan and coverage details with refresh buttons. The popup has
  Context, Plan, Results, Runs and Files tabs. Runs are snapshotted with a ledger and usage figures.
- **Stale plans:** a plan made against older findings is flagged.
- **Client-safe by default (not yet committed):** the plan and implement prompts only allow `fill` and
  `appsettings` chunks, so a client's AI never reads or edits the tool's own source. Chunks that need a
  generator change are listed under "For the tool maintainer" instead. A developer can switch the old
  behaviour back on with `SSISUI_ADVISORY_ALLOW_TOOL_EDITS=1`. The implement prompt also forbids using the
  shell to read or edit files, and the run log tells the AI to write `null` rather than guess a value such
  as a session id.
- **Benchmark parked (not yet committed):** the plan no longer requires benchmark numbers. A perf finding
  is verified by a no-output-diff check or the existing tests. The "Bench proves it" step, the Results-tab
  Benchmark section and the dashboard Benchmark card are hidden. The code is commented out, not deleted,
  so it can return later.

### 1.2 AI Resolve findings (new pipeline step)
Turns Validation findings into approved, applied fixes.

- **Flow:** Plan and Prompt tabs, Claude and Copilot sub-tabs, per-chunk details, Approve and Skip
  per chunk, and a **Refresh findings** button (it also runs the Final Summary, so the separate Final
  Summary card was removed).
- **Routes:** each chunk is a fill, decision, config note, tool-gap request, validator rule, accepted note
  or a re-run-review. The AI applies the first four itself. A person finishes the validator-rule, accept
  and rerun-review chunks in the popup or on the Validation page.
- **Apply and build:** the implement step runs `apply-fills`, `apply-tests`, the build, tests, coverage and
  the deterministic re-validation itself. A failing test ends the run. Only the independent AI review is
  left to the user.
- **Safety:** a stale final summary refreshes automatically; the Plan prompt is blocked until findings
  have AI verdicts; plans carry a per-package hash and the server refuses a stale plan (409), resets
  approvals and blocks implement. "Plan anyway" is recorded with who and why.
- **Audit log:** named identity is recorded for approve, accept, Plan anyway, approval reset and
  rules-file changes.
- **Fixed today (not yet committed):** once the AI review has run for a package, components it left
  without a verdict (plain sources, destinations, converters) are no longer counted as "unreviewed". Before
  this, the "run the AI review first" banner could never clear.

### 1.3 Validation triage
- Findings are sorted into new, known (explained by a generator gap), by design, and unreviewed, with
  per-finding status (open, fixed, accepted) and stale detection.
- Marking a finding fixed no longer hides it. Only a current accepted decision with a reason does.
- The Final Summary records a SHA-256 of each input it read, so staleness is a hash mismatch and an
  incomplete review is never merged.
- Validator false alarms fixed: multi-line failure-handler SQL no longer shows as missing, and row-shape
  classes are skipped in the component lookup.

### 1.4 Coverage reporting
- Coverage now includes Etl.Core and its shipped tests in each package's figure.
- The report and UI show Overall line % and Overall branch %, with a note explaining how it is calculated.

### 1.5 Generate settings **(not yet committed)**
A settings form that feeds `ssisx generate --settings`, for the workspace default or one package.

- **Sections:** logging, storage (local or S3, environment switches), SQL connection, email notifications
  and a new **Time zone**.
- **Time zone:** pick the zone `GETDATE()` is evaluated in. It is written as `Package:TimeZoneId` in the
  generated `appsettings.json`. `GETUTCDATE()` and audit stamps stay UTC, as in SSIS. Unknown zone ids are
  refused when saving.
- **SQL password:** kept only in SsisUi's local database and applied to each generated package's User
  Secrets after a successful generate. It never reaches a settings or generated file.
- **Validation:** unknown keys and any key named like a password are rejected.

## 2. Generator and runtime (ssisx, Etl.Core)

### 2.1 Emitter improvement plan (committed 2026-12-06 to 2026-12-07)
Tracked in `Docs/Emitter-Improvement-Plan.md` and `Docs/Emitter-Improvement-Progress.md`.

- **Runtime (Etl.Core):** prepared per-row commands, batched error redirect, a log cap, per-task
  transaction mode, lookup strategies, a streaming merge join, and SIGTERM as clean cancellation.
  `RedirectingSqlSink` no longer throws in per-task mode.
- **Generated code:** per-destination bulk settings, rerun-safety analysis, accumulator aggregates, and
  performance advisories. `GETDATE()` is treated as local time. A Kerberos warning was added.
- **Units and tests:** every component is now its own testable unit (sources, destinations, data
  conversion, aggregate, lookup, sort and merge, OLE DB command, SCD). A `component-map.md` and a unit
  coverage gate were added. File system, XML, SCD and ForEach are now covered on the happy path.
- **Naming:** a `--naming` flag with a domain-naming mode (now the default), `naming.json` overrides, and a
  style gate script.
- **Linux:** Dockerfile, CronJob and a Linux README.
- **Review:** `ssisx review-packet`, a review prompt with an acknowledgement gate, and a go-live checklist.
- **Coverage loop:** `ssisx coverage-gaps`, an `apply-tests --strict` quality guard, and a coverage-gaps
  step in `Run-Pipeline`.

### 2.2 Generator changes since then
- **Class-level `Logger` (not yet committed):** the generated package class has one `Logger` property
  instead of a local `var logger` plus repeated `Log<T>()` calls.
- **Run tracing (not yet committed):** generated packages log start and end (UTC), a RunId on every line,
  per-step timings, wave headers, and distinguish success, failure and cancellation.
- **SQL hardening (not yet committed):** the ForEach loop no longer splices a file name into SQL text. It
  is passed as a parameter, or escaped where the shape does not allow that. SQL logging shows parameter
  values only when `Pipeline:LogParameterValues` is true.
- **Serilog (not yet committed, opt-in):** a generated package can use Serilog with console and file sinks.
  The code still only uses `ILogger`, and `Etl.Core` has no Serilog dependency.
- **`unconsumed-attributes.md`:** lists package properties and typed model fields that no reader or
  generator uses, so a silently ignored setting is visible.

## 3. How to verify
- SsisUi server: `npm test` (210 passing) and `npx tsc --noEmit`. Client: `npx tsc -b`.
- Generator: `scripts/Run-Tests.ps1` (all suites), or `dotnet test` in `Tools/SsisExtractor`.
- After any generator change, republish with `scripts/Publish-Survey.ps1`. SsisUi runs the published
  `ssisx.exe`, not the source.

## 4. Open items
- Commit the uncommitted work above (run tracing, SQL hardening, settings form, SQL password, Serilog,
  logger, advisory client-safe homes, benchmark parking, triage fix, time zone).
- Apply the same client-safe home restriction to the Copilot prompt
  `Tools/.github/prompts/ssisx-advisory.prompt.md` and `.claude/commands/ssisx-advisory.md`. Both still
  describe emitter homes.
- The AI Advisory and Resolve flows rely on a person approving chunks in the UI. Approving by chat bypasses
  the UI guard.
