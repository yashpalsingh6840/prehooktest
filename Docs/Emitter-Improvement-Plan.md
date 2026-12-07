# Emitter Improvement Plan: scale, one-unit-per-component, tests to 80%, Linux, AI review

Created 2026-12-06 in a planning session that did the investigation and measurement up front.
**How it is meant to run:** a Sonnet session reads Part I, then works through Part II chunk by chunk,
handing each chunk to a Haiku subagent with the dispatch template. Sonnet's job is mechanical: dispatch
a chunk, run its Verify commands, tick the ledger, commit. Design questions were settled in Part I, and
where a measurement could go either way the chunk carries a decision table. If something is still
genuinely ambiguous, a STOP condition fires and Sonnet escalates to the user rather than guessing.

---

# PART I — Context (Sonnet reads this once)

## 1. Decisions (final; do not re-open)

| # | Topic | Decision |
|---|---|---|
| D1 | The client's 80% coverage gate | Measures each package's **own generated code only**. `Etl.Core` is excluded from the measurement and has its own test suite. |
| D2 | Transactions at 10–20M rows (amended by D10) | **Honour the SSIS settings, unless that would make a rerun unsafe.** If ANY executable, or the package itself, has `TransactionOption=Required` → **WholePackage** (today's behaviour). Otherwise, if **every** destination is rerun-safe (D10) → **PerTask**: each task autocommits, and each OLE DB Destination commits every `FastLoadMaxInsertCommitSize` rows. Otherwise → **WholePackage**, plus an advisory naming the unsafe destinations. `appsettings` `Package:TransactionMode` can override either way. |
| D10 | Idempotency | (a) **Generator:** running `generate` → `apply-fills` → `apply-tests` twice on the same inputs gives byte-identical output (apart from `generate.log` and `TestResults/`). Every new emitter must be deterministic: no timestamps, GUIDs, machine names, absolute `--out` paths, or dictionary/hash-set enumeration order in emitted text. (b) **Runtime:** a rerun after a failed run must not duplicate data. WholePackage mode guarantees that by rollback. PerTask mode is chosen only when every destination is **rerun-safe**: truncated or fully deleted earlier in the same package; an SCD; a Lookup no-match "insert-if-new" route against its own target table; or a Flat File destination with overwrite on. Each package README carries a "Rerun safety" table. (c) **Append destinations keep SSIS semantics (user decision, 2026-12-06):** running a *successful* job twice on an append-only destination inserts the rows twice, exactly as SSIS does; with a primary key it fails, as SSIS does. The generator adds **no** key-based deduplication or "insert where not exists". It only reports such destinations (Verdict Unsafe in the README table, and in the review packet). |
| D3 | Naming | **Domain names plus a trace tag** (`CustomerCsvRow`, `ValidCustomerTransform`, `[SsisComponent("FF_SRC_Customers")]`). Deterministic rules come first; an AI-proposed, human-confirmed `fills/<Package>/naming.json` is applied by the emitter. Nobody hand-edits generated `.cs`. Behind `--naming ssis|domain` until P3.9 flips the default. |
| D4 | Executors | Sonnet orchestrates and Haiku implements in this repo. At the client, the AI steps (naming proposals, more tests, AI review) run in **GitHub Copilot** from prompt files plus packets. |
| D5 | Lookups | Never one SELECT per incoming row by default. Strategies are FullCache, KeySet (when nothing is copied) and Batched (OPENJSON keyset), chosen by the SSIS `CacheType` plus a memory guard (`Auto`). A push-down join is a human-confirmed Tier-1 decision only. Detail in Appendix E. |
| D6 | One unit per SSIS component | Every data-flow component **with row-level logic** gets its own named, directly callable, dependency-free C# unit (a static class or a small class with injected data) plus at least one generated starter test. Components without row-level logic (Multicast; Union All with an identity mapping) are named in the README with "no logic, covered by the flow test". Detail in §4 and Wave U. |
| D7 | Empty source | **SSIS parity:** a source with zero rows logs a warning and the step succeeds with 0 rows. Today `DataFlowStep` and friends throw. The old behaviour stays available through `Pipeline:FailOnEmptySource=true`. |
| D8 | Target platform | The generated jobs run on **OpenShift 4 (Linux containers)**. Every chunk must keep the generated code OS-neutral, and Wave X adds the Linux guards, a Dockerfile, an OCP CronJob template, and a Linux test run. |
| D9 | `GETDATE()` | SSIS returns the **server's local time**; the generated code returns UTC today. Fix: `GETDATE()` → `ctx.LoadedAtLocal`, where the local zone comes from the required config `Package:TimeZoneId` (an IANA or Windows id; .NET resolves both on Linux with ICU). `GETUTCDATE()` stays UTC. |

## 2. Measured facts (from `.\SQLFORPOC_2022`, 2026-12-06; do not re-measure)

| # | Probe | Result | Consequence |
|---|---|---|---|
| M1 | User transaction → `SAVE TRAN s1` → `SqlBulkCopy` with `CheckConstraints` fails on a CHECK constraint | Error raised; `XACT_STATE()=1`; `ROLLBACK TRAN s1` OK; a later INSERT plus COMMIT succeed; rows before the savepoint kept | Batched error redirect with savepoints is safe (P1.5). |
| M2 | `SqlBulkCopy` **without** `CheckConstraints`, one row violating a CHECK | No error. The bad row lands and the constraint becomes `is_not_trusted=1`. | SSIS's designer default fast-load options are `TABLOCK,CHECK_CONSTRAINTS`, and generated code never sets CheckConstraints today: **a correctness bug** (P2.1). |
| M3 | No user transaction, `BatchSize=1000` (with or without `UseInternalTransaction`), failure at row 2,500 | 2,000 rows persisted | PerTask mode reproduces SSIS commit-size behaviour (P1.8, P2.2). |
| M4 | No user transaction, `BatchSize=0`, failure at row 2,500 | 0 rows persisted | `MaxInsertCommitSize` 0 or 2147483647 means all-or-nothing per destination. |

## 3. Findings (each one is closed by the chunk named in the last column)

### 3.1 Scale and robustness (10–20M rows)
| # | Finding | Location | Severity | Chunk |
|---|---|---|---|---|
| S1 | Conditional Split, Multicast and SCD branches buffer **every** row and flush only at the end, and the buffers are **never cleared** | `Pipeline/ConditionalSplitBranch.cs`, `MulticastStep.cs`, `ScdBranch.cs` | Critical (OOM) | P1.2, P2.4 |
| S2 | Error-redirect destination inserts row by row through EF | `Data/RedirectingSqlSink.cs` | Critical (hours) | P1.4, P1.5 |
| S3 | Fast-load options ignored; one shared `BulkCopyOptions` | `PackageClassEmitter.cs` (6× `Opt<BulkCopyOptions>()`) | High + correctness (M2) | P1.1, P2.1 |
| S4 | Always one whole-package transaction | generated `RunAsync` | High | P1.8, P2.2 |
| S5 | Aggregate holds every source row per group | `Data/AggregateRowSource.cs`, `PackageClassEmitter.EmitAggregateFunctionExpression` | High | P1.3, U4 |
| S6 | Sort and Merge Join fully materialize both inputs | `Data/MergeJoinRowSource.cs`, `SortingRowSource.cs` | High | P2.6 |
| S7 | Per-row commands rebuild an EF command each time | `OleDbCommandStep.cs`, `ScdBranch.cs` | Medium | P1.4 |
| S8 | `PropertyInfo.GetValue` and a per-cell `await` on hot paths | `Data/FlatFileBulkSink.cs`, `Csv/CsvRowSource.cs` | Medium | P1.6 |
| S9 | Lookup loads every column the query returns; FullCache only | `LookupCacheEmitter.cs` | High | P1.9, P2.5 |
| S10 | Log flooding (`NotifyAfter=10_000`, one warning per redirected row) | `BulkCopyOptions.cs`, `RedirectingSqlSink.cs` | Low | P1.1, P1.7 |
| S11 | An empty source throws (SSIS succeeds) | `DataFlowStep.cs` and 6 more steps | Medium (parity) | P1.10 |
| S12 | Once flushes are chunked, `FlatFileBulkSink` with `overwrite=true` would truncate its own earlier chunks (it reopens the file on every `WriteAsync`) | `Data/FlatFileBulkSink.cs` | Critical once S1 is fixed | P1.2 |

### 3.2 Correctness found during review
| # | Finding | Chunk |
|---|---|---|
| C1 | CHECK constraints never checked (M2), and FIRE_TRIGGERS, KeepIdentity, KeepNulls never honoured | P1.1, P2.1 |
| C2 | `GETDATE()` translated as UTC (D9) | X4 |
| C3 | Generated `Mapping/{Lookup}Cache.cs` still carries a doc comment saying "NOT referenced by Program.cs -- SSIS does not persist a Lookup's join key", which has been false since 2026-08-31 | P2.5 step 1 |
| C4 | `FlatFileBulkSink` always writes UTF-8 without a BOM; SSIS writes the connection manager's code page (1252, or Unicode UTF-16 LE with a BOM) | P1.6 |

### 3.3 Readability (generated code should read as hand-written)
Evidence: RBC `Package_Transforms.cs`.
- Types are named after SSIS components (`DFT_DerivedAndSplitCsvRow`, `CSPLIT_Validity_Valid`, `FF_SRC_Customers4`) and a field after the SSIS name (`lKP_CountryCache`).
- File keys are task names.
- Factories are nested local functions.
- `new SqlBulkSink<X>(Opt<BulkCopyOptions>(), Log<SqlBulkSink<X>>())` is repeated in every branch.
- Some lines run past 200 characters.
- Step methods have no summary.
- The `startedAtUtc` truncation sits inline.

Closed by Wave 3.

### 3.4 Platform (OCP4/Linux)
| # | Finding | Chunk |
|---|---|---|
| X-a | `LocalFileStore.ListAsync` uses `Directory.EnumerateFiles(folder, pattern)`, which is case-sensitive on Linux; SSIS on Windows matches `*.csv` against `A.CSV` | X1 |
| X-b | `FileSourceEntry.ResolvedPath = Path.Combine(SourceFolder, SourceFileName)`: a `D:\data` or `\\server\share` default from the `.dtsx` yields a silently wrong path on Linux | X2 |
| X-c | Generated `Program.cs` passes `CancellationToken.None`, so OCP's SIGTERM is not turned into cancellation and rollback | X3 |
| X-d | No guard against invariant-globalization images (Alpine): culture-aware comparisons used by the router translation silently become ordinal, and `Microsoft.Data.SqlClient` crashes (trap 17 in CLAUDE.md) | X5 |
| X-e | `AuthMode=Windows` (Integrated) needs Kerberos on Linux | X6 |
| X-f | No Dockerfile or OCP manifest; nothing runs the generated tests on Linux | X7, X8 |
| X-g | A file-name case mismatch ("customers.csv" vs "Customers.csv") works on Windows and fails on Linux with a bare FileNotFound | X2 |

### 3.5 Validation coverage (feeds Wave 5)
| Gate | Proves | Does not prove |
|---|---|---|
| Gate 1 conformance | every obligation is accounted for | that it is implemented correctly |
| Gate 2 testgen | Derived Column expressions match measured SSIS behaviour | Script ports, joins, routing |
| Build, starter tests, coverage | compiles; deterministic parts behave | that an **AI-written** Script port is faithful |
| Gate 3 golden corpus (`Validation/`) | data equals real SSIS output | it needs a captured SSIS run, so it is often skipped |

→ An AI review is worth adding as an **advisory** gate (the faithfulness of AI-written fills, performance,
security, readability, Linux hazards). It **does not replace gate 3.**

## 4. "One C# function per SSIS component": the measured situation (RBC `D:\Out\RBC_Demo_ETL`, generated 2026-10-18)

The script lives in this session's scratchpad. P4.10 turns it into `ssisx` output (`component-map.md`).

| SSIS component type (RBC count) | Own callable C# unit today? | Tested directly? | Target (Wave U) |
|---|---|---|---|
| Control-flow tasks (25) | ✅ one `internal` method each | 23/25 | Unchanged |
| Flat File / OLE DB / Excel / ADO source, top-level (≈10) | ✅ `internal IRowSource<T> X()` | yes | Unchanged |
| Source **inside** a Merge Join/Union/Aggregate (FF_SRC_Contacts, FF_SRC_Customers2/3) | ❌ local function inside the owner | no | U1: sibling method + FakeOverride |
| Destination (9) | partly (top-level `IBulkSink<T> X()`); split/multicast branch sinks are inline | 3/9 | U2: one method per destination plus a `DestinationOptions` test |
| Derived Column (3+) | ✅ static class `DER_X`, one method per column | only through the transform | U3: a direct per-column test file per DER |
| Data Conversion (4) | ❌ inline `SsisFn.ToNullableI4(row.X)` in the transform | no | U3: static class `DCONV_X`, one method per column, plus tests |
| Conditional Split (2) | ✅ router class | yes | Unchanged |
| Lookup (1) | partly (cache loader only; the join is inline indexer code) | no | U5: `LKP_X` class over an injected cache plus tests |
| Aggregate (1) | partly (internal static helpers) | no | U4: `X_Accumulator` class plus tests |
| Sort (4) / Merge (1) | ❌ comparer is an inline lambda | no | U6: static `X.Compare(a, b)` plus tests |
| Union All (1) | ❌ | no | U6: per-input mapping only when columns are renamed; otherwise README "no logic" |
| Merge Join (1) | ✅ mapper class (LeftKey/RightKey/Map) | yes | Unchanged |
| OLE DB Command (1) | ❌ inline in the step | no | U7: static `X.Sql` and `X.Parameters(row)` plus tests |
| Multicast (2), Row Count (2) | ❌ (no row logic) | no | README "no logic"; Row Count gets a counted-variable test when the variable is read |
| Script Component (2) | ✅ partial seam methods | through LLM fills | Unchanged (LLM tests, Wave 4) |

Summary: **every control-flow task already gets its own function, but only about half of the data-flow
components get a unit you can call and test without a database.** Wave U closes this. The test doubles
the units rely on already exist: `FakeUnitOfWork`, an in-memory `IFileStore`, a fixed `TimeProvider`,
`FakeRowSource`, `PackageVariables`. Wave U adds an injected Lookup cache and per-component overrides.

---

## 5. How Sonnet executes this plan

### 5.1 Setup (once)
```powershell
cd d:\PoC\SSIS
git switch storage-abstraction
git switch -c emitter-improvements
Copy-Item Docs\Emitter-Improvement-Plan.md Docs\Emitter-Improvement-Progress.md   # then reduce it to the ledger in Appendix D
dotnet build Tools/SsisExtractor/SsisExtractor.slnx -c Debug -nodeReuse:false
& Tools\SsisExtractor\scripts\Run-Tests.ps1     # record the baseline pass/fail counts in the ledger
```

### 5.2 Loop for every chunk, in the order of §5.4
1. Dispatch it to Haiku with the template below. Use Sonnet as the subagent model only where the chunk
   header says **[Sonnet]**; there are four such chunks, all of them verification sweeps.
2. When Haiku reports back, Sonnet runs the chunk's **Verify** block itself and compares the output with
   the chunk's **Done when** list.
3. If it passes: append a row to the ledger and commit:
   `git add -A; git commit -m "emitter-improvements: <ID> <title>" -m "Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"`.
4. If it fails once: send the failure output back to the same Haiku agent with SendMessage
   ("Verify failed: <paste>. Fix within the chunk's scope."). If it fails a second time, or a STOP fired:
   revert the chunk (`git restore -SW :/` and delete any new untracked files from that chunk), write the
   STOP text into the ledger, and **ask the user**. Do not redesign.
5. Never run two chunks at once that are both marked 🔥 (they share `PackageGenerator.cs`/`PackageClassEmitter.cs`).

### 5.3 Dispatch template
```
Agent(model: "haiku", subagent_type: "general-purpose", description: "<ID> <short title>",
 prompt: """
Repo d:\PoC\SSIS, branch emitter-improvements. Implement chunk <ID> of Docs/Emitter-Improvement-Plan.md.
Read ONLY: §6 (standing rules + commands) and chunk <ID> (plus any appendix the chunk names).
Do not read CLAUDE.md or other chunks. Follow Read/Do/Tests/Verify literally.
If a STOP condition triggers, stop immediately and report it; do not improvise.
Reply in the §6.3 report format.
""")
```

### 5.4 Order (⇉ means the chunks may run in parallel)
```
Wave 0  : P0.1 ⇉ P0.2 ⇉ P0.3 ⇉ X1 ⇉ X3 ⇉ X5
Wave 1  : P1.1 ⇉ P1.2 ⇉ P1.3 ⇉ P1.6 ⇉ P1.10 ⇉ X2 ;  then P1.4 → P1.5 → P1.7 ;  then P1.8 ;  then P1.9
Wave 2🔥: P2.1 → P2.2 → P2.2b → P2.3 → P2.4 → P2.5 → P2.6 → P2.7 → X4 → X6
Wave U🔥: U1 → U2 → U3 → U4 → U5 → U6 → U7 → U8
Wave 3🔥: P3.1 (⇉ P3.8) → P3.2 → P3.3 → P3.4 → P3.5 → P3.6 → P3.7 → [Sonnet] P3.9
Wave 4  : P4.1🔥 → P4.2🔥 → P4.3🔥 → P4.4🔥 ;  P4.6 ⇉ P4.7 ⇉ P4.10 ;  then P4.8 → [Sonnet] P4.9
Wave X  : X7 ⇉ X8 (any time after Wave 2) → [Sonnet] X9
Wave 5  : P5.1 → P5.2 ⇉ P5.3 → [Sonnet] FINAL
```
After each wave, Sonnet runs **CMD-WAVE-GATE** (§6.2) and appends the numbers to the ledger.

---

## 6. Standing rules and shared commands (every Haiku chunk reads this)

### 6.1 Rules
1. Use the **PowerShell tool** for anything involving a Windows path. Never pass a Windows path through a
   Bash heredoc, because Bash halves the backslashes. For multi-line edits, write a `.ps1` to the
   scratchpad and run it.
2. Pass `-nodeReuse:false` to every `dotnet build` and `dotnet test`.
3. **Known pre-existing failure:** `GenerateGoldenFileTests` fails for `LoadEmployees` with a CRLF/LF
   mismatch. It is not yours. Any **other** new failure is yours.
4. **Golden files:** regenerate them only if the chunk says "Golden: expected changes in …", using
   CMD-GOLDEN. Then run
   `git diff --stat -- Tools/SsisExtractor/tests/Ssis.Extract.Codegen.Tests/Golden` and confirm that only
   the listed files changed. If others changed, STOP.
5. Never edit `.dtsx` with `sed` or with anything that changes line endings. Use a byte-preserving
   PowerShell read, replace and write.
6. Never put `--` inside an XML comment (`.csproj`, `.props`, `.slnx`, `.runsettings`, `.dtsx`).
7. **Etl.Core:** edit `Tools/Etl.Core`. Then copy each changed file to the same relative path under
   `D:\PoC\SSIS_Rewrite\src\Etl.Core` (the two trees are byte-identical apart from the props files,
   checked 2026-12-06). Before copying, check that the target file's hash equals the original's hash
   from before your edit (`git show HEAD:Tools/Etl.Core/<rel>`); if it doesn't, STOP. Put the runtime
   tests in `D:\PoC\SSIS_Rewrite\tests\Etl.Core.Tests\<same folder>\<Class>Tests.cs`.
8. `IUnitOfWork` has two implementations: `Tools/Etl.Core/Data/UnitOfWork.cs`, and the generated fake
   emitted by `TestDoublesEmitter.cs` (string lines around `"    public Task BeginAsync("`). Any
   interface change updates both, and the goldens
   `Golden/Generated/*/…Tests/TestDoubles/FakeUnitOfWork.cs.txt`.
9. Nothing under `Tools/` may contain a dev-machine path (`D:\PoC`, `OneDrive`).
10. **Cross-platform rule (D8):** generated code and Etl.Core may not use `Microsoft.Win32`,
    `System.Data.OleDb`, `Environment.NewLine` for file content, hard-coded `\` path separators, a drive
    letter, or case-sensitive file-mask matching. Use `Path.Combine` and explicit delimiters.
11. **STOP when:** a grep anchor isn't found; you would need to edit a file the chunk doesn't list; a test
    you didn't touch fails; a measurement contradicts the chunk's decision table; or you are unsure which
    of two behaviours is right.
12. Do not refactor, rename or reformat anything outside the chunk's scope.
13. **Determinism (D10a):** emitted text must not contain timestamps, `Guid.NewGuid()` values computed at
    generation time, machine or user names, the absolute `--out` path, or anything enumerated from a
    `Dictionary`/`HashSet` without sorting. Sort with `StringComparer.Ordinal`, or by RefId.
    `Guid.NewGuid()` *inside emitted runtime code* (for example `LoadContext`) is fine.

### 6.2 Commands (copy exactly)
```powershell
# CMD-BUILD
dotnet build Tools/SsisExtractor/SsisExtractor.slnx -c Debug -nodeReuse:false 2>&1 | Select-Object -Last 3
# CMD-TEST (focused)
dotnet test Tools/SsisExtractor/SsisExtractor.slnx -c Debug -nodeReuse:false --no-build --filter "FullyQualifiedName~<Name>" 2>&1 | Select-Object -Last 6
# CMD-TEST-ALL
& Tools\SsisExtractor\scripts\Run-Tests.ps1 2>&1 | Select-Object -Last 25
# CMD-CORE-TEST (after copying changed Etl.Core files, rule 7)
dotnet test D:\PoC\SSIS_Rewrite\tests\Etl.Core.Tests -nodeReuse:false 2>&1 | Select-Object -Last 4
# CMD-GOLDEN (only when the chunk allows it)
$env:SSISX_REGENERATE_GOLDEN='1'; dotnet test Tools/SsisExtractor/SsisExtractor.slnx -c Debug -nodeReuse:false --no-build --filter "FullyQualifiedName~GenerateGoldenFileTests" | Out-Null; Remove-Item Env:SSISX_REGENERATE_GOLDEN
git diff --stat -- Tools/SsisExtractor/tests/Ssis.Extract.Codegen.Tests/Golden
# CMD-FIXTURE <Fixture> <chunkId>   (generate + build + unit-test one fixture)
$x='<Fixture>'; $o="D:\tmp\eip-<chunkId>-$x"; $ssisx='Tools\SsisExtractor\src\Ssis.Extract.Cli\bin\Debug\net8.0\ssisx.exe'
& $ssisx generate --input "Tools\SsisExtractor\tests\Ssis.Extract.Tests\Fixtures\$x.dtsx" --out $o --etl-core Tools\Etl.Core 2>&1 | Select-Object -Last 3
dotnet build "$o\generate\Generated.slnx" -nodeReuse:false 2>&1 | Select-Object -Last 3
dotnet test "$o\generate\Generated.slnx" -nodeReuse:false --no-build --filter "Category!=Integration" 2>&1 | Select-Object -Last 4
# CMD-RBC <chunkId>   (the real 5-package portfolio, with the existing fills)
$o="D:\tmp\eip-<chunkId>-rbc"; $ssisx='Tools\SsisExtractor\src\Ssis.Extract.Cli\bin\Debug\net8.0\ssisx.exe'; $f='D:\Out\RBC_Demo_ETL\fills'
& $ssisx generate --input D:\PoC\SSIS_Packages\SSIS_From_Sandeep\RBC_Demo_ETL\RBC_Demo_ETL --recursive --out $o --etl-core Tools\Etl.Core --fills $f 2>&1 | Select-Object -Last 3
& $ssisx apply-fills --out $o --fills $f 2>&1 | Select-Object -Last 3
& $ssisx apply-tests --out $o --fills $f 2>&1 | Select-Object -Last 3
dotnet build "$o\generate\Generated.slnx" -nodeReuse:false 2>&1 | Select-Object -Last 3
dotnet test "$o\generate\Generated.slnx" -nodeReuse:false --no-build --filter "Category!=Integration" 2>&1 | Select-String "Passed!|Failed!|error"
# CMD-COVERAGE <dir>
& Tools\SsisExtractor\scripts\Run-Coverage.ps1 -GeneratePath "<dir>\generate" 2>&1 | Select-Object -Last 12
# CMD-MUTATION (Sonnet only, wave gates)
& Tools\SsisExtractor\scripts\Run-MutationSuite.ps1 2>&1 | Select-Object -Last 6
# CMD-DETERMINISM <chunkId>   (D10a: two generations must be byte-identical)
& Tools\SsisExtractor\scripts\Test-Determinism.ps1 -OutA "D:\tmp\eip-<chunkId>-detA" -OutB "D:\tmp\eip-<chunkId>-detB" 2>&1 | Select-Object -Last 5
# CMD-WAVE-GATE (Sonnet only)
#   CMD-BUILD; CMD-TEST-ALL; CMD-CORE-TEST; CMD-RBC wave<N>; CMD-COVERAGE D:\tmp\eip-wave<N>-rbc; CMD-MUTATION; CMD-DETERMINISM wave<N>
#   pass = no new test failures, RBC build 0 errors and every test project green, mutation >= 14/18, determinism exit 0
```
If `Run-Coverage.ps1` names its path parameter differently, run `Get-Help` on the script and use that
name. That is a lookup, not a STOP.

### 6.3 Report format (at most 15 lines)
```
CHUNK <ID>: DONE | STOPPED(<reason>)
Files changed: ...
Tests added: <Class.Method>, ...
Verify: <command> -> <pass/fail counts>
Golden diff stat: <paste or "none">
Notes: <anything surprising, <= 3 lines>
```

---

# PART II — Chunks

## Wave 0: baseline, gate, quick Linux guards

### P0.1 Scale benchmark harness
- **Create** `Tools/SsisExtractor/scripts/perf/Run-Benchmark.ps1` with these parameters:
  `-Fixture <string> -Rows <int=1000000> -Server '.\SQLFORPOC_2022' -Database 'SsisPoC' -OutputPath 'D:\tmp\perf' -SkipDtexec -Framework 'net10.0'`.
- **Create** one seed file per fixture, `Tools/SsisExtractor/scripts/perf/seed/<Fixture>.sql`, for:
  `SyntheticOleDbSourceTransform`, `SyntheticConditionalSplit`, `SyntheticMulticast`,
  `SyntheticLookupSingle`, `SyntheticAggregate`, `SyntheticOleDbCommand`, and the error-redirect fixture
  (find it with `Get-ChildItem Tools\SsisExtractor\tests\Ssis.Extract.Tests\Fixtures -Filter *Redirect*.dtsx`;
  if there are several, use the first that has a matching `synthetic-*-tables.sql`).
  - Each seed file first runs the fixture's own `synthetic-*-tables.sql` (its path is in a comment at the
    top of the seed file), then `TRUNCATE`s the **source** table (the table that file's own INSERTs seed)
    and inserts `$(Rows)` rows:
    ```sql
    ;WITH n AS (SELECT TOP ($(Rows)) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
               FROM sys.all_objects a CROSS JOIN sys.all_objects b CROSS JOIN sys.all_objects c)
    INSERT dbo.<SourceTable> (<cols>) SELECT <exprs of i> FROM n;
    ```
  - Choose the expressions so every branch receives rows:
    - split on `Amount > 1000`: `Amount = (i % 2000)`;
    - lookup key: cycle through the reference keys with `CHOOSE((i % <n>) + 1, ...)`, adding one
      non-matching key every 100th row;
    - aggregate group key: `(i % 50)`;
    - error-redirect fixture: one bad row per 100.
  - Run it with
    `sqlcmd -S $Server -d $Database -E -b -v Rows=$Rows -i <seed.sql>`.
- **Script steps:**
  1. Seed.
  2. `ssisx generate --input <fixture>.dtsx --out "$OutputPath\$Fixture" --etl-core Tools\Etl.Core --framework $Framework`.
  3. `dotnet publish "$OutputPath\$Fixture\generate\$Fixture\$Fixture.csproj" -c Release -o "$OutputPath\$Fixture\bin" -nodeReuse:false`.
  4. Truncate the target tables. For each, run
     `SELECT name FROM sys.tables WHERE name LIKE '%Target%' OR name LIKE '%Output%'` scoped to that
     fixture's tables file; to keep it simple, parse the `CREATE TABLE dbo.X` names from the fixture's
     tables SQL and truncate every one that isn't the source table.
  5. Run the exe. Set the environment variables `DOTNET_ENVIRONMENT=Production` and the connection
     settings the generated `appsettings.json` already contains. Use
     `$p = Start-Process -PassThru -NoNewWindow -FilePath <exe>` and loop
     `while(-not $p.HasExited){ $peak = [Math]::Max($peak, (Get-Process -Id $p.Id -EA SilentlyContinue).PeakWorkingSet64); log sample; Start-Sleep -Milliseconds 500 }`.
  6. Sample the log with
     `SELECT used_log_space_in_bytes/1048576.0 FROM sys.dm_db_log_space_usage` every 2 s (do it in the
     same loop, every 4th tick), and record the max.
  7. Count the rows written in each target table.
  8. Unless `-SkipDtexec`: truncate the targets, then run
     `& "C:\Program Files\Microsoft SQL Server\160\DTS\Binn\DTExec.exe" /File <fixture>.dtsx` and
     measure the same things.
  9. Append to `$OutputPath\perf-report.md`:
     `| Fixture | Rows | Engine | Seconds | PeakMB | MaxLogMB | RowsWritten | Exit |`.
- **Verify:** `Run-Benchmark.ps1 -Fixture SyntheticOleDbSourceTransform -Rows 100000` and
  `-Fixture SyntheticConditionalSplit -Rows 100000`. Both engines exit 0 and RowsWritten are equal.
- **Done when:** both commands pass, and `perf-report.md` has 4 rows.
- **STOP if** a fixture's source table can't be identified, or dtexec fails on a fixture (report which
  one, then continue with the others using `-SkipDtexec`).
- **Sonnet afterwards:** run all 7 fixtures at `-Rows 1000000`, plus Conditional Split and Multicast at
  `-Rows 10000000 -SkipDtexec`. Copy `perf-report.md` to `Docs/perf/baseline-2026-12.md` and commit it.

### P0.2 Coverage gate in the generated solution (D1)
- **Read:**
  - `Tools/SsisExtractor/src/Ssis.Extract.Cli/GenerateCommand.cs` (grep `WriteFixedFiles`)
  - `Tools/SsisExtractor/scripts/Run-Coverage.ps1` (whole file)
  - `Tools/SsisExtractor/scripts/tests/Run-Coverage.Tests.ps1`
- **Do:**
  1. In `WriteFixedFiles`, also write `<out>/generate/coverage.runsettings`. Note that it must not
     contain `--`:
     ```xml
     <?xml version="1.0" encoding="utf-8"?>
     <RunSettings>
       <DataCollectionRunSettings>
         <DataCollectors>
           <DataCollector friendlyName="XPlat Code Coverage">
             <Configuration>
               <Format>cobertura</Format>
               <Exclude>[Etl.Core]*,[*.Tests]*</Exclude>
               <ExcludeByAttribute>GeneratedCodeAttribute,CompilerGeneratedAttribute,ExcludeFromCodeCoverageAttribute</ExcludeByAttribute>
             </Configuration>
           </DataCollector>
         </DataCollectors>
       </DataCollectionRunSettings>
     </RunSettings>
     ```
  2. `Run-Coverage.ps1` gains `[double]$Threshold = 0`. When `coverage.runsettings` exists at the
     generate root, pass `--settings <it>` to `dotnet test`. After building the table, if `$Threshold -gt 0`
     and any row's own-code line % is below it, print `COVERAGE GATE FAILED: <pkg> <pct>% < <Threshold>%`
     and `exit 4`. Exit codes 0, 1 and 2 keep their meaning; check order: 1 (test failure) beats 4.
  3. Create `Tools/SsisExtractor/templates/package-ci.yml`. It is a template for the client's
     generated-code repo, with a matrix of `ubuntu-latest` and `windows-latest`:
     ```yaml
     name: generated-packages-ci
     on: [push, pull_request]
     jobs:
       test:
         strategy: { matrix: { os: [ubuntu-latest, windows-latest] } }
         runs-on: ${{ matrix.os }}
         steps:
           - uses: actions/checkout@v4
           - uses: actions/setup-dotnet@v4
             with: { dotnet-version: '10.0.x' }
           - run: dotnet build generate/Generated.slnx -c Release -nodeReuse:false
           - run: dotnet test generate/Generated.slnx -c Release --no-build -nodeReuse:false --filter "Category!=Integration" --settings generate/coverage.runsettings --collect "XPlat Code Coverage" --results-directory cov
           - run: dotnet tool install -g dotnet-reportgenerator-globaltool
           - run: reportgenerator -reports:"cov/**/coverage.cobertura.xml" -targetdir:covreport -reporttypes:TextSummary
           - shell: pwsh
             run: |
               $line = (Get-Content covreport/Summary.txt | Select-String 'Line coverage').Line
               $pct = [double]([regex]::Match($line,'([\d\.]+)%').Groups[1].Value)
               if ($pct -lt 80) { Write-Error "Coverage $pct% < 80%"; exit 1 }
     ```
- **Tests:** add a case to `Run-Coverage.Tests.ps1` mirroring its existing cases: a fake generate root
  whose cobertura is at 50% with `-Threshold 80` must exit 4.
- **Golden:** none.
- **Verify:** `& Tools\SsisExtractor\scripts\tests\Run-Coverage.Tests.ps1; $LASTEXITCODE` → 0, then
  CMD-BUILD, then CMD-TEST `GenerateCommand`.
- **Done when:** all pass, and `CMD-FIXTURE SyntheticOleDbSourceTransform P0.2` produces
  `generate\coverage.runsettings`.

### P0.3 Determinism check (D10a)
- **Create** `Tools/SsisExtractor/scripts/Test-Determinism.ps1` with parameters
  `-OutA <dir> -OutB <dir> [-Input D:\PoC\SSIS_Packages\SSIS_From_Sandeep\RBC_Demo_ETL\RBC_Demo_ETL] [-Fills D:\Out\RBC_Demo_ETL\fills]`.
- **Steps:**
  1. For each of OutA and OutB (sequentially, in that order): delete the folder if it exists (it is the
     script's own scratch output; refuse to run if the path is not under `D:\tmp\`), then run
     `ssisx generate --input $Input --recursive --out <dir> --etl-core Tools\Etl.Core --fills $Fills`,
     `ssisx apply-fills --out <dir> --fills $Fills`, and `ssisx apply-tests --out <dir> --fills $Fills`.
     Use the Debug `ssisx.exe` path from CMD-RBC.
  2. Compare the two trees file by file with `Get-FileHash`. Exclude `generate.log`, `apply-fills.log`,
     any `bin`, `obj` or `TestResults` folder, and `fills-applied.json` (it records run dates, if it
     does; check first, and exclude it only if a date field is the sole difference). Before hashing,
     replace every occurrence of the literal OutA or OutB path inside a file with the token `<OUT>`, so
     the two different output folders don't count as a difference.
  3. Print `DETERMINISTIC (<n> files)` and exit 0, or list up to 20 differing relative paths, with the
     first differing line of each, and exit 1.
- **Verify:** run it once on the current code.
- **Decision table:**

| Result | Action |
|---|---|
| exit 0 | done |
| differences, and every one is the `--out` path appearing in a generated file (for example `HOW-TO-FILL-GAPS.md`) | done; the token replacement in step 2 should already cover this, so fix the script if it doesn't |
| any other difference | report the files in the ledger as pre-existing non-determinism. Do NOT fix it in this chunk; Sonnet asks the user whether to add a fix chunk |

### X1 Case-insensitive file masks (X-a)
- **File:** `Tools/Etl.Core/Storage/LocalFileStore.cs`, method `ListAsync`.
- **Do:** replace the enumeration with
  ```csharp
  var options = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, RecurseSubdirectories = recurse, IgnoreInaccessible = true };
  IReadOnlyList<string> files = Directory.EnumerateFiles(folder, pattern, options).OrderBy(p => p, StringComparer.Ordinal).ToList();
  ```
  Then check `Storage/S3FileStore.cs`'s `ListAsync`. If it matches the pattern with a case-sensitive
  comparison, make that comparison `StringComparison.OrdinalIgnoreCase` (the same rule). If it already
  ignores case, leave it.
- **Tests:** `Etl.Core.Tests/Storage/LocalFileStoreTests.cs`, method
  `ListAsync_MatchesExtension_CaseInsensitively`: create a temp directory containing `a.CSV` and `b.csv`;
  `ListAsync(dir, "*.csv", false)` returns both.
- **Verify:** CMD-CORE-TEST. **Done when:** green.

### X3 SIGTERM becomes cancellation, and rollback (X-c)
- **Read:** `Tools/SsisExtractor/src/Ssis.Extract.Codegen/ProgramEmitter.cs` (grep `CancellationToken.None`),
  and `Golden/Generated/LoadEmployees/Program.cs.txt`.
- **Do:** make the emitted `Program.cs` end like this (the package and namespace names follow the
  existing template):
  ```csharp
  using var host = builder.Build();
  using var shutdown = new CancellationTokenSource();
  Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
  using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
      System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; shutdown.Cancel(); });
  return await new LoadEmployeesPackage(host.Services).RunAsync(shutdown.Token);
  ```
  (`PosixSignalRegistration` exists on net8 and net10, and handles SIGTERM on Windows too.) The rollback
  in the generated catch block already passes `CancellationToken.None`, so a cancelled run still rolls
  back; nothing changes there.
- **Golden:** expected changes in `LoadEmployees/Program.cs.txt` and `LoadReferenceData/Program.cs.txt` only.
- **Verify:** CMD-BUILD, CMD-GOLDEN, CMD-TEST `GenerateGoldenFileTests`,
  CMD-FIXTURE `SyntheticOleDbSourceTransform X3`.
- **Done when:** the golden diff shows only those 2 files, and the fixture builds and its tests pass.

### X5 Globalization guard (X-d)
- **Files:** `Tools/Etl.Core/Hosting/EtlHost.cs`, `Tools/SsisExtractor/src/Ssis.Extract.Codegen/ProjectEmitter.cs`.
- **Do:**
  1. At the top of `EtlHost.Create`, before anything else:
     ```csharp
     if (AppContext.TryGetSwitch("System.Globalization.Invariant", out var invariant) && invariant
         || Environment.GetEnvironmentVariable("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT") is "1" or "true")
         throw new InvalidOperationException(
             "Globalization-invariant mode is on. Generated packages need ICU: culture-aware comparisons translated from SSIS " +
             "would silently become ordinal, and Microsoft.Data.SqlClient fails. Use a non-Alpine base image " +
             "(mcr.microsoft.com/dotnet/runtime:<ver>) or install ICU and set DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false.");
     ```
  2. `ProjectEmitter`: in the generated main `.csproj` `<PropertyGroup>`, add
     `<InvariantGlobalization>false</InvariantGlobalization>`.
- **Tests:** `Etl.Core.Tests/Hosting/EtlHostTests.cs`. Set the environment variable to `"1"` inside a
  try/finally and assert that `Create` throws `InvalidOperationException`. Mark the class
  `[Collection("EnvVar")]` so it doesn't run in parallel with other environment-variable tests.
- **Golden:** expected changes in `LoadEmployees/LoadEmployees.csproj.txt` and
  `LoadReferenceData/LoadReferenceData.csproj.txt`.
- **Verify:** CMD-CORE-TEST, CMD-BUILD, CMD-GOLDEN.

---

## Wave 1: Etl.Core runtime

### P1.1 Complete `BulkCopyOptions`
- **Files:** `Tools/Etl.Core/Data/BulkCopyOptions.cs`, `Tools/Etl.Core/Data/UnitOfWork.cs` (`BulkInsertAsync`).
- **Do:**
  1. Add `public bool KeepIdentity { get; init; }`, `public bool KeepNulls { get; init; }` and
     `public bool FireTriggers { get; init; }`, and change the `NotifyAfter` default to `100_000`.
  2. In `BulkInsertAsync`, after the existing flags:
     ```csharp
     if (options.KeepIdentity) bulkOptions |= SqlBulkCopyOptions.KeepIdentity;
     if (options.KeepNulls)    bulkOptions |= SqlBulkCopyOptions.KeepNulls;
     if (options.FireTriggers) bulkOptions |= SqlBulkCopyOptions.FireTriggers;
     ```
  3. `UseTableLock` keeps its default `true`. `CheckConstraints` stays `false` by default here; P2.1
     sets it per destination from the `.dtsx`.
- **Tests:** in `Etl.Core.Tests/Data/UnitOfWorkBulkOptionsTests.cs`, a fake `ISqlBulkCopyFactory` records
  the `SqlBulkCopyOptions` it receives. Calling `BulkInsertAsync` requires an active transaction, so
  begin one on an EF InMemory/SQLite context. **If that isn't feasible** (the method casts to
  `SqlTransaction`), extract a `internal static SqlBulkCopyOptions ToSqlBulkCopyOptions(BulkCopyOptions o)`
  in `UnitOfWork`, use it from `BulkInsertAsync`, and unit-test that static method instead. Add
  `InternalsVisibleTo("Etl.Core.Tests")` to `Etl.Core.csproj` if it's missing. Write 5 cases, one per flag
  plus all flags combined.
- **Verify:** CMD-CORE-TEST, CMD-BUILD.

### P1.2 Bounded branch buffers (S1, S12)
- **Files:**
  - `Abstractions/IConditionalSplitBranch.cs`, `Abstractions/IScdBranch.cs`
  - `Pipeline/ConditionalSplitBranch.cs`, `ConditionalSplitStep.cs`, `MulticastStep.cs`, `ScdBranch.cs`, `SlowlyChangingDimensionStep.cs`
  - `Data/FlatFileBulkSink.cs`
- **Do:** apply the code in **Appendix A.1** exactly. In summary:
  - a `BufferedCount` property;
  - `FlushAsync` and `ExecuteCommandsAsync` **clear** what they flushed;
  - the steps take `int flushThreshold = 100_000` and flush a branch as soon as its count reaches it;
  - `FlatFileBulkSink` remembers that it has already written, and appends (without a second header) on
    any later `WriteAsync` call on the same instance.
- **Tests** (`Etl.Core.Tests/Pipeline/BranchFlushTests.cs`), with a recording `IBulkSink` fake that keeps
  each `WriteAsync` batch:
  1. `ConditionalSplit_FlushesInChunks`: threshold 3, 10 rows all routed to branch 0 → batches `[3,3,3,1]`,
     10 distinct rows, no duplicates.
  2. `Multicast_FlushesEachBranchIndependently`: threshold 4, 10 rows, 2 branches → each branch `[4,4,2]`.
  3. `Scd_ExecutesCommandsBeforeInsertsPerChunk`: threshold 2, rows routed to ChangingAttributeUpdates
     (command) and New (insert). The recorded call order alternates in command-then-insert pairs.
  4. `FlatFileBulkSink_SecondWriteAppends_NoSecondHeader`: write twice with `overwrite:true` and a
     header. The file holds the header once, then all rows from both writes. Use the generated harness's
     `InMemoryFileStore` pattern, or a temp directory with `LocalFileStore`.
  5. `FlushThresholdDefault_Is100000`: construct the step with no threshold and add 5 rows → exactly one
     flush, at the end.
- **Verify:** CMD-CORE-TEST, CMD-BUILD (the emitter still compiles because the new parameters are
  optional), `CMD-FIXTURE SyntheticConditionalSplit P1.2`.
- **Done when:** all pass. Sonnet then runs
  `Run-Benchmark.ps1 -Fixture SyntheticConditionalSplit -Rows 2000000` and the same for
  `SyntheticMulticast`. Both must show PeakMB clearly below the P0.1 baseline (at least 50% lower) and
  RowsWritten equal to dtexec.
- **Decision table for the benchmark:**

| Observation | Action |
|---|---|
| Peak memory down, rows equal | done |
| It hangs or times out during a mid-stream flush (a bound session conflicts while the source is still reading) | Change the steps so they flush only when the **source is a non-SQL source** (CSV/Excel/XML/fixed-width) or the package is in PerTask mode. Check with a new optional constructor flag `bool canFlushMidStream = true` that the emitter sets to `false` for a bound SQL source in WholePackage mode. Record this in the ledger. Do not try anything else. |
| Rows differ from dtexec | STOP |

### P1.3 Accumulator-based Aggregate (S5)
- **Files:** new `Tools/Etl.Core/Data/AggregateAccumulators.cs` and
  `Tools/Etl.Core/Data/AccumulatingAggregateRowSource.cs`. Leave `AggregateRowSource.cs` unchanged.
- **Do:** create both files exactly as in **Appendix A.2**.
- **Tests** (`Etl.Core.Tests/Data/AggregateAccumulatorTests.cs`): an **equivalence** test for each of the
  7 AggregationTypes. Over the same 200 random nullable rows (seed 42), assert that the accumulator's
  result equals the LINQ expression the emitter used until now, copied from
  `PackageClassEmitter.EmitAggregateFunctionExpression`:
  - `Count(r=>r.X!=null)`
  - `Count`
  - `Select(..).Where(v=>v!=null).Distinct().Count()`
  - `All(null)?null:Sum`
  - `Average`
  - `Min`
  - `Max`

  Do this for `int?`, `long?`, `decimal?` and `double?` where the LINQ overload exists. Also add a
  grouping test for `AccumulatingAggregateRowSource`, checking first-seen key order and that each group
  is projected once.
- **Verify:** CMD-CORE-TEST.

### P1.4 Prepared per-row commands (S7)
- **Files:** `Abstractions/IUnitOfWork.cs`, `Data/UnitOfWork.cs`, `Pipeline/OleDbCommandStep.cs`,
  `Pipeline/ScdBranch.cs`, `Tools/SsisExtractor/src/Ssis.Extract.Codegen/TestDoublesEmitter.cs`.
- **Do:** apply **Appendix A.3**: `IPreparedSql`, `IUnitOfWork.PrepareAsync`, its implementation in
  `UnitOfWork`, the fake in `TestDoublesEmitter`, and both callers switched over.
- **Golden:** expected changes in `LoadEmployees/LoadEmployees.Tests/TestDoubles/FakeUnitOfWork.cs.txt`
  and `LoadReferenceData/LoadReferenceData.Tests/TestDoubles/FakeUnitOfWork.cs.txt` only.
- **Tests** (`Etl.Core.Tests/Data/PreparedSqlTests.cs`):
  - `ConvertPlaceholders`: `"UPDATE t SET a={0} WHERE b={1}"` → `"UPDATE t SET a=@p0 WHERE b=@p1"`;
    `{10}` → `@p10`.
  - Null is passed as `DBNull`.
  - `OleDbCommandStep` with a fake uow prepares once for N rows.
  - Run the existing `OleDbCommandStep` and `ScdBranch` tests, which must stay green (update any that
    assert the `ExecuteSqlAsync` call shape, so they assert the fake's recorded `(sql, params)` instead).
- **Verify:** CMD-CORE-TEST, CMD-BUILD, CMD-GOLDEN, `CMD-FIXTURE SyntheticOleDbCommand P1.4`.

### P1.5 Batched error redirect (S2) (after P1.4)
- **File:** `Tools/Etl.Core/Data/RedirectingSqlSink.cs`.
- **Do:** replace `WriteAsync` with **Appendix A.4** (chunked bulk insert under a savepoint; on failure,
  roll back to the savepoint and replay that chunk row by row through a prepared statement). Measurement
  M1 proves this is safe. Add the constructor parameter `int chunkSize = 10_000`. Add
  `Task SavepointAsync(string name, CancellationToken ct)` and
  `Task RollbackToSavepointAsync(string name, CancellationToken ct)` to `IUnitOfWork` (Appendix A.4
  includes the `UnitOfWork` implementation and the fake: record the calls, no-op) and update the fake in
  `TestDoublesEmitter`.
- **Golden:** the same two FakeUnitOfWork goldens.
- **Tests** (`Etl.Core.Tests/Data/RedirectingSqlSinkTests.cs`, with a fake uow whose `BulkInsertAsync`
  throws `InvalidOperationException` when the chunk contains a poisoned entity):
  - 25 rows, chunk 10, poison at row 13 → `BulkInsertAsync` is called for chunks 1 and 3 (successfully)
    and for chunk 2 (failing); `RollbackToSavepointAsync` is called once; the 10 rows of chunk 2 are
    replayed one by one through the prepared fake; exactly 1 row goes to the error sink.
  - No poison → zero prepared executions.
- Run the existing redirect fixture test: `CMD-FIXTURE <redirect fixture> P1.5`.
- **Verify:** CMD-CORE-TEST, CMD-BUILD, CMD-GOLDEN, CMD-FIXTURE.
- **Sonnet afterwards:** `Run-Benchmark.ps1 -Fixture <redirect fixture> -Rows 1000000` must finish in
  under 10 minutes, with the same redirected count as dtexec.

### P1.6 Hot-path reflection and flat-file encoding (S8, C4)
- **Files:** `Data/FlatFileBulkSink.cs`, `Data/FlatFileColumnFormat.cs`, `Csv/CsvRowSource.cs`.
- **Do:** apply **Appendix A.5**: compiled getters, one `StringBuilder` per row, a synchronous buffered
  `Write`, an optional `int codePage = 65001` and `bool unicode = false` (UTF-16 LE with a BOM when
  `unicode`), and compiled width-check getters in `CsvRowSource`. P2.1 wires the encoding parameters.
- **Tests:**
  - `FlatFileBulkSinkTests`: byte-exact output for one delimited and one fixed-width case, identical
    before and after (write the expected bytes as literals); `codePage: 1252` writes `é` as the single
    byte 0xE9; `unicode: true` starts with FF FE.
  - The existing `CsvRowSource` truncation tests stay green.
- **Verify:** CMD-CORE-TEST.

### P1.7 Log flooding (S10) (after P1.5)
- **File:** `Data/RedirectingSqlSink.cs`.
- **Do:** log the first 10 redirected rows at Warning; after that only count them. The final summary
  already exists.
- **Tests:** a test with 15 failures and a capturing `ILogger` sees exactly 10 warnings.
- **Verify:** CMD-CORE-TEST.

### P1.8 PerTask transaction mode in the runtime (S4, D2, M3, M4)
- **Files:** `Abstractions/IUnitOfWork.cs`, `Data/UnitOfWork.cs`, `Data/SqlRowSource.cs`,
  `Data/SqlBulkSink.cs` (no change expected), `TestDoublesEmitter.cs`.
- **Do:** apply **Appendix A.6**. In summary:
  - `BulkInsertAsync` and `ExecuteSqlAsync` work with no active transaction.
  - With no transaction and `BatchSize > 0`, the bulk copy uses `UseInternalTransaction` and a null
    transaction (M3).
  - With no transaction and `BatchSize == 0`, it runs as one batch (M4).
  - Add `bool HasActiveTransaction`.
  - `SqlRowSource` gains `ReadIsolation isolation = ReadIsolation.ReadUncommitted`, used only when
    `uow` is null.
- **Golden:** the two FakeUnitOfWork goldens.
- **Tests** (`Etl.Core.Tests/Data/PerTaskModeTests.cs`): use the P1.1 static `ToSqlBulkCopyOptions`
  plus a new static `ResolveTransactionForBulk(bool hasTx, int batchSize)` that returns
  `(SqlBulkCopyOptions extraFlags, bool passTransaction)`. Cases:
  - `(false, 1000)` → `UseInternalTransaction`, no transaction passed
  - `(false, 0)` → no flags, no transaction
  - `(true, 1000)` → no flags, transaction passed
- **Verify:** CMD-CORE-TEST, CMD-BUILD, CMD-GOLDEN.

### P1.9 Lookup strategies in the runtime (S9, D5) (after P1.4)
- **New files:** `Data/ILookupCache.cs`, `Data/DictionaryLookupCache.cs`, `Data/KeySetLookup.cs`,
  `Data/BatchedLookupPrefetchSource.cs`, `Data/LookupStrategy.cs`. All the code is in **Appendix E.2**.
- **Tests** (`Etl.Core.Tests/Data/LookupStrategyTests.cs`):
  1. `DictionaryLookupCache`: the indexer throws `KeyNotFoundException` on a miss; `TryGetValue`;
     `ContainsKey`.
  2. `KeySetLookup`: `Contains` is ordinal ("Canada" ≠ "canada").
  3. `BatchedLookupPrefetchSource` with a fake `fetch` delegate (no SQL):
     - batch 3, 10 rows with 6 distinct keys → `fetch` is called 4 times with the distinct keys of each
       batch;
     - each row's key is resolvable from the shared cache exactly while that row is yielded;
     - when `ordinalRecheck: true`, a fetched reference key "canada" does NOT satisfy incoming "Canada";
     - with `ordinalRecheck: false` (incoming-key mode), it does.
  4. `LookupStrategySelector.Choose`:
     - `(CacheType 0, est 100 MB, max 1024)` → FullCache
     - `(0, 5000 MB, 1024)` → Batched
     - `(1, any)` → Batched
     - `(2, any)` → Batched
     - `(0, est 100 MB, copiesNothing: true)` → KeySet
     - forced setting `"FullCache"` beats Auto
  5. One `[Trait("Category","Integration")]` test, using a real `SqlConnection` to `.\SQLFORPOC_2022`,
     for the OPENJSON query builder. It creates `#ref` and asserts the correct rows come back for 3 keys.
- **Verify:** CMD-CORE-TEST (the Integration test may be skipped in CI, but it must pass locally).

### P1.10 Empty source follows SSIS (S11, D7)
- **Files:** every Etl.Core step containing
  `refusing to commit an empty load` (`DataFlowStep.cs`, `ConditionalSplitStep.cs`, `MulticastStep.cs`,
  `OleDbCommandStep.cs`, `SlowlyChangingDimensionStep.cs`, `ForEachFileDataFlowStep.cs`,
  `ForLoopStep.cs`; confirm the list with
  `Select-String -Path Tools\Etl.Core\**\*.cs -Pattern 'refusing to commit an empty load'`).
- **Do:**
  1. Add `public sealed class PipelineOptions { public bool FailOnEmptySource { get; init; } public int BranchFlushRows { get; init; } = 100_000; }`
     in `Tools/Etl.Core/Pipeline/PipelineOptions.cs`.
  2. Each step gains an optional constructor parameter `bool failOnEmptySource = false`.
  3. Replace each throw with: if `failOnEmptySource`, throw as before; otherwise
     `logger.LogWarning("{Step}: source '{Source}' produced zero rows", name, source.Name)` and return a
     normal result.
  4. `EtlHost.Create`: `builder.Services.Configure<PipelineOptions>(builder.Configuration.GetSection("Pipeline"));`.
- **Tests:** update the Etl.Core tests that assert the throw (`DataFlowStepTests.cs:90`,
  `ForEachFileDataFlowStepTests.cs:75`, `ForLoopStepTests.cs:130`, plus any found by
  `Select-String 'zero rows'`) so they pass `failOnEmptySource: true`. Add one test per step asserting
  that the default **does not throw** and returns 0 rows written.
- **Verify:** CMD-CORE-TEST, CMD-BUILD, CMD-TEST-ALL. Generated starter tests that asserted a throw on an
  empty source must be found with
  `Select-String -Path Tools\SsisExtractor\src\Ssis.Extract.Codegen\*.cs -Pattern 'zero rows|empty load'`.
  **If any emitter emits such an assertion, STOP** and report the sites; P2.4 handles them.

### X2 Path validation and a case-mismatch hint (X-b, X-g)
- **Files:** `Tools/Etl.Core/Hosting/FileSourceOptions.cs`, `Hosting/EtlHost.cs`, `Csv/CsvRowSource.cs`,
  `Csv/FixedWidthRowSource.cs`, `Excel/ExcelRowSource.cs`, `Xml/XmlRowSource.cs`.
- **Do:**
  1. Add a `FileSourceOptionsValidator : IValidateOptions<FileSourceOptions>`. On a non-Windows OS
     (`!OperatingSystem.IsWindows()`), fail any entry whose `SourceFolder` matches `^[A-Za-z]:` or starts
     with `\\`, or whose `SourceFolder`/`SourceFileName` contains `\`. The message is:
     `FileSource:Files:<key>:SourceFolder is a Windows path ('<value>'). Override it for Linux (env var FileSource__Files__<key>__SourceFolder=/data/...).`
     Skip validation when an S3 store is configured (`StorageOptions` mode is S3; read
     `Storage/StorageOptions.cs` for the property name).
  2. Register it in `EtlHost.Create` with
     `builder.Services.AddSingleton<IValidateOptions<FileSourceOptions>, FileSourceOptionsValidator>()`
     plus `builder.Services.AddOptions<FileSourceOptions>().ValidateOnStart()`.
  3. In each row source's "file not found" path, before throwing, if the parent folder exists, look for
     a file whose name matches case-insensitively and append
     ` Did you mean '<actual name>'? Linux file names are case-sensitive.` to the message.
     Put a small `FileNameHints.CaseInsensitiveMatch(string path)` helper in `Storage/FileNameHints.cs`
     (it returns `string?`; local file system only).
- **Tests:** a validator test that runs only on non-Windows
  (`if (OperatingSystem.IsWindows()) return;` at the top, which is the documented skip pattern); a
  `FileNameHints` test with a temp directory containing `Customers.csv`, queried as `customers.csv`.
- **Verify:** CMD-CORE-TEST.

---

## Wave 2 🔥: emitter wiring (run one at a time)

### P2.1 Per-destination bulk-copy settings from the `.dtsx` (S3, C1)
- **Read:**
  - `Tools/SsisExtractor/src/Ssis.Extract.Model/Pipeline/ComponentPayloads.cs` (`class OleDbDestinationPayload`, about 15 lines)
  - `Ssis.Extract.Codegen/AdoNetSupport.cs`
  - `PackageClassEmitter.cs` (`EmitSinkConstruction`; the 6 `Opt<BulkCopyOptions>()` sites:
    `Select-String -Path PackageClassEmitter.cs -Pattern 'Opt<BulkCopyOptions>'`)
  - `ProjectEmitter.cs` (how `appsettings.json` sections are written)
  - `PackageGenerator.cs` (grep `FlatFileFlowSink(` to see where the flat-file sink spec is built)
- **Do:**
  1. New file `Ssis.Extract.Codegen/BulkCopySettings.cs`:
     ```csharp
     internal sealed record BulkCopySettings(bool TableLock, bool CheckConstraints, bool FireTriggers,
         bool KeepIdentity, bool KeepNulls, int BatchSize, IReadOnlyList<string> IgnoredTokens)
     {
         public static BulkCopySettings Parse(OleDbDestinationPayload? p)
         {
             var tokens = (p?.FastLoadOptions ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
             bool Has(string t) => tokens.Any(x => x.Equals(t, StringComparison.OrdinalIgnoreCase));
             var ignored = tokens.Where(x => !(x.Equals("TABLOCK", StringComparison.OrdinalIgnoreCase) || x.Equals("CHECK_CONSTRAINTS", StringComparison.OrdinalIgnoreCase)
                 || x.Equals("FIRE_TRIGGERS", StringComparison.OrdinalIgnoreCase) || x.StartsWith("ROWS_PER_BATCH", StringComparison.OrdinalIgnoreCase))).ToList();
             var commit = p?.FastLoadMaxInsertCommitSize ?? 0;
             var batch = commit is <= 0 or int.MaxValue ? 0 : commit;
             return new(Has("TABLOCK"), Has("CHECK_CONSTRAINTS"), Has("FIRE_TRIGGERS"),
                 p?.FastLoadKeepIdentity ?? false, p?.FastLoadKeepNulls ?? false, batch, ignored);
         }
     }
     ```
     `ROWS_PER_BATCH` is a server hint with no `SqlBulkCopy` equivalent, so it is accepted silently and
     not reported. Any other unknown token is reported as a non-blocking advisory gap
     (`"{dest}.FastLoadOptions"`, "token '{t}' has no SqlBulkCopy equivalent; ignored").
  2. Thread one `BulkCopySettings` per SQL destination into the `Program*` request records that carry a
     `SqlFlowSink`. Add an optional `BulkCopySettings? Bulk = null` to `SqlFlowSink` (find its declaration
     with `Select-String -Path *.cs -Pattern 'record SqlFlowSink'`) and set it at every construction site
     of `SqlFlowSink` in `PackageGenerator.cs`.
  3. `ProjectEmitter`: write the section
     `"Destinations": { "<DestinationComponentName>": { "UseTableLock": .., "CheckConstraints": .., "FireTriggers": .., "KeepIdentity": .., "KeepNulls": .., "BatchSize": .. } }`
     into the package `appsettings.json`.
  4. `PackageClassEmitter`:
     - add a helper to the generated class, emitted only when there is at least one SQL sink:
       ```csharp
       internal IOptions<BulkCopyOptions> Destination(string name) =>
           Options.Create(services.GetRequiredService<IConfiguration>().GetSection($"Destinations:{name}").Get<BulkCopyOptions>()
               ?? Opt<BulkCopyOptions>().Value);
       ```
       This needs `using Microsoft.Extensions.Configuration;`; check whether
       `Microsoft.Extensions.Configuration.Binder` is referenced in the generated csproj (it comes
       transitively with `Microsoft.Extensions.Hosting`).
     - replace each `Opt<BulkCopyOptions>()` inside a sink expression with `Destination("<name>")`.
  5. Flat-file sinks: pass the CM code page and unicode flag (from P1.6) through `FlatFileFlowSink`
     (fields `CodePage`, `Unicode`), read from the connection manager's `FlatFileFormatSpec`
     (find the property names with `Select-String -Path ..\Ssis.Extract.Model\**\*.cs -Pattern 'class FlatFileFormatSpec' -Context 0,30`).
- **Tests:**
  - `BulkCopySettingsTests`: `""`, `"TABLOCK"`, `"TABLOCK,CHECK_CONSTRAINTS"`, `" tablock , fire_triggers "`,
    `"ROWS_PER_BATCH = 5000"`, `"KILOBYTES_PER_BATCH=10"` (ignored list),
    commit 2147483647 → BatchSize 0, commit 1000 → 1000, null payload → all false/0.
  - `PackageGeneratorTests.Generate_EmitsPerDestinationBulkSettings`: on `SyntheticOleDbSourceTransform`,
    assert `appsettings.json` contains `"Destinations"` with the fixture's own values, and the package
    class contains `Destination("`.
- **Golden:** expected changes in `LoadEmployees.cs.txt`, `LoadReferenceData.cs.txt`, and both
  `appsettings.json.txt`.
- **Verify:** CMD-BUILD, CMD-TEST `BulkCopySettings`, CMD-TEST `PackageGeneratorTests`, CMD-GOLDEN,
  CMD-TEST-ALL, CMD-RBC P2.1.
- **Done when:** RBC builds with 0 errors and every test project is green, and the RBC
  `Package_Transforms\appsettings.json` contains a `Destinations` section.

### P2.2 Transaction mode wiring (D2) (after P1.8)
- **Read:**
  - `Ssis.Extract.Model/ExecutableSpec.cs` and `PackageSpec.cs` (`TransactionOption`)
  - `PackagePlanner.cs` (grep `record PackagePlan`)
  - `PackageClassEmitter.cs` lines found by `Select-String -Pattern 'BeginAsync|GetBindTokenAsync|RollbackAsync|RunBranchAsync'`
  - `RunAsyncFailureTestEmitter.cs`
- **Do:**
  1. Find the raw values with
     `Select-String -Path Tools\SsisExtractor\tests\Ssis.Extract.Tests\Fixtures\*.dtsx,D:\PoC\SSIS_Packages\SSIS_From_Sandeep\RBC_Demo_ETL\RBC_Demo_ETL\*.dtsx -Pattern 'TransactionOption="' | ForEach-Object { $_.Matches }`.
     SSIS stores `0`=NotSupported, `1`=Supported (usually omitted), `2`=Required. Treat `"2"` or
     `"Required"` (case-insensitive) as Required, and anything else, including null, as not Required.
  2. Add `PackagePlan.TransactionMode` (`enum PackageTransactionMode { WholePackage, PerTask }`). It is
     `WholePackage` if the package or ANY executable, at any depth, is Required; otherwise `PerTask`
     **for now**. P2.2b then demotes PerTask to WholePackage for any package that is not rerun-safe
     (D10b); leave a `// P2.2b` marker comment where the mode is computed.
     When an executable below the package root is Required but the package is not, add a non-blocking
     advisory gap: `"{Package}.TransactionMode"`, "'<exe>' requires a transaction; the whole package
     runs in one transaction (stronger than SSIS's container-scoped transaction)".
  3. Emit `"Package": { "TransactionMode": "<mode>" }` into `appsettings.json`.
  4. `PackageClassEmitter`: emit **both** code paths, chosen at runtime, so the override works. The
     generated `RunAsync` reads
     `var wholePackage = Config()["Package:TransactionMode"] is not "PerTask";` (add a `Config()` helper
     returning `IConfiguration` if none exists). Then:
     - `if (wholePackage) { await uow.BeginAsync(...); uowActive = true; await uow.GetBindTokenAsync(ct); }`
       wraps the existing begin block.
     - The existing `if (uowActive) await uow.RollbackAsync(...)` already does the right thing in
       PerTask mode, because `uowActive` stays false.
     - In `RunBranchAsync` (concurrent waves), wrap the `branchUow.BeginAsync`/`GetBindTokenAsync`/
       `CommitAsync`/`RollbackAsync` calls in `if (wholePackage)`. Pass `wholePackage` as a parameter.
     - The re-begin logic after a concurrent wave runs only `if (wholePackage)`.
     - The final `await uow.CommitAsync(ct);` becomes `if (uowActive) await uow.CommitAsync(ct);`.
     - SQL source methods: where they pass `uow` to `SqlRowSource`, pass
       `wholePackage ? uow : null` and `isolation: ReadIsolation.ReadCommitted`. `wholePackage` becomes a
       private field set at the top of `RunAsync`, so source methods can read it. The direct-call starter
       tests use `SetLoadContextForTests`, so add a `internal void SetTransactionModeForTests(bool wholePackage)`
       next to it.
     - Failure handlers: they already use `ExecuteSqlWithoutTransactionAsync`, which is valid when no
       transaction is active. No change.
  5. `RunAsyncFailureTestEmitter`: the generated tests construct the harness with an in-memory
     configuration. Make `PackageHarness` (`TestDoublesEmitter`) register an `IConfiguration` containing
     `Package:TransactionMode=WholePackage`, so the existing assertions keep holding. Add one new
     generated test per package, `RunAsync_PerTaskMode_NeverBeginsATransaction`: set the config value to
     `PerTask` through a new harness constructor argument `string transactionMode = "WholePackage"`, run
     the happy path (only when `supportsFakeHappyPath`), and assert that no created fake uow has
     `BeginCalled`.
- **Golden:** expected changes in `LoadEmployees.cs.txt`, `LoadReferenceData.cs.txt`, both
  `appsettings.json.txt`, both `PackageHarness.cs.txt` and both `RunAsyncTests.cs.txt`.
- **Verify:** CMD-BUILD, CMD-GOLDEN, CMD-TEST-ALL, CMD-RBC P2.2. Then Sonnet runs
  `Run-Benchmark.ps1 -Fixture SyntheticOleDbSourceTransform -Rows 5000000`: MaxLogMB must be clearly
  below the baseline, and the rows must equal dtexec.
- **STOP if** a fixture's mode doesn't match the rule in step 2. Report the fixture and its raw value.

### P2.2b Rerun safety: idempotent reruns (D10b) (after P2.2)
- **Read:** `PackagePlanner.cs` (the `// P2.2b` marker from P2.2, and `record PackagePlan`, `SqlStep`,
  `FlowStep`); `Ssis.Extract.Model` `ExecuteSqlTaskPayload` (statement text field) and
  `OleDbDestinationPayload` (`OpenRowset`/table name); `AdoNetSupport.cs` (`DestinationInfo`, which
  normalizes a destination's table name).
- **Do:**
  1. New `Ssis.Extract.Codegen/RerunSafety.cs`:
     ```csharp
     internal enum RerunVerdict { Safe, Unsafe }
     internal sealed record DestinationRerunSafety(string DestinationName, string Target, RerunVerdict Verdict, string Reason);
     internal static class RerunSafety
     {
         // Table names normalized: strip [ ] and " quotes, default schema dbo, compare OrdinalIgnoreCase.
         internal static string NormalizeTable(string raw) { /* "[dbo].[X]" / "dbo.X" / "X" -> "dbo.x" */ }
         // Full reset statements in one Execute SQL Task's text: split on ';' and GO lines; a segment is a reset of T when it
         // matches ^\s*TRUNCATE\s+TABLE\s+(<name>) or ^\s*DELETE\s+(FROM\s+)?(<name>)\s*$ (no WHERE). Return the set of normalized names.
         internal static IReadOnlySet<string> ResetTables(string sql) { ... }
     }
     ```
  2. In `PackagePlanner`, after the plan's steps are built: walk `plan.Steps` in execution order, keeping
     a running set `resetSoFar` (the `ResetTables` of every SQL step, including pre-load statements,
     seen so far). For every SQL destination of every flow step, decide:
     - **Safe** "truncated by <task>" if its normalized table is in `resetSoFar` when its flow step is reached;
     - **Safe** "SCD compares against the dimension" if the flow is an SCD flow;
     - **Safe** "insert-if-new Lookup against its own target" if the flow's source is a Lookup no-match
       route (`LookupNoMatchFilteredFlowSource`, or the planner's equivalent) and the Lookup's
       SqlCommand contains the destination's table name (normalized, comparing the bare table name too);
     - Flat File destination: **Safe** if overwrite is on, otherwise **Unsafe** "appends to the file";
     - OLE DB Command sink: **Unsafe** "per-row command; rerun effect unknown";
     - otherwise **Unsafe** "appends without truncating".
     A destination inside a ForEach or For loop body is **Unsafe** unless truncated before the loop.
  3. Mode: if the mode is PerTask and any destination is Unsafe → set WholePackage, and add a
     non-blocking advisory gap at `"{Package}.RerunSafety"`:
     "Per-task commits (SSIS behaviour) would leave partial data after a failed run, and a rerun would
     duplicate rows in: <names>. Running as one transaction instead (larger transaction log). Set
     Package:TransactionMode=PerTask to accept SSIS behaviour."
  4. `PackageReadmeEmitter`: add a `## Rerun safety` section with a table of
     Destination | Target | Verdict | Reason, plus one line giving the chosen mode and why.
  5. Keep `DestinationRerunSafety` in the plan (`PackagePlan.RerunSafety`) so the README and the review
     packet (P5.1) can read it. P5.1's checklist already says "transaction mode vs SSIS TransactionOption";
     extend that line with "and rerun safety (README table)".
- **Tests:**
  - `RerunSafetyTests.ResetTables` cases:

    | SQL | Reset tables |
    |---|---|
    | `TRUNCATE TABLE dbo.A;` | `dbo.a` |
    | `TRUNCATE TABLE [dbo].[A]; TRUNCATE TABLE B` | `dbo.a`, `dbo.b` |
    | `DELETE FROM dbo.A` | `dbo.a` |
    | `DELETE dbo.A` | `dbo.a` |
    | `DELETE FROM dbo.A WHERE X=1` | none |
    | `UPDATE dbo.A SET x=1` | none |
    | `"TRUNCATE TABLE dbo.A\nGO\nINSERT ..."` | `dbo.a` |
    | `truncate table a` (lowercase) | `dbo.a` |

  - `PackagePlannerTests`:
    - real PoC LoadEmployees (`SQL_TruncateTarget` precedes the load) → Safe, mode PerTask;
    - `SyntheticOleDbSourceTransform` (no truncate) → Unsafe, mode WholePackage, advisory present;
    - `SyntheticLookupNoMatchIsLive` → Safe;
    - `SyntheticScd` → Safe;
    - `SyntheticFlatFileDestination` → check its overwrite flag and assert accordingly.
- **Golden:** expected changes in both PoC README files only (new section). Their mode stays PerTask
  because both truncate first. If the golden diff shows a mode change in `appsettings.json`, STOP.
- **Verify:** CMD-BUILD, CMD-TEST `RerunSafety`, CMD-TEST `PackagePlannerTests`, CMD-GOLDEN, CMD-RBC P2.2b.
  Read each RBC package README's "Rerun safety" section and paste the verdict counts into the report.

### P2.3 Accumulator Aggregate emission (after P1.3)
- **Read:** `PackageClassEmitter.cs`, `case AggregateFlowSource agg:` and `EmitAggregateFunctionExpression`
  (around 60 lines); `ComponentTestEmitter.cs`, grep `groupedRows.Count`.
- **Do:** generate `new AccumulatingAggregateRowSource<TSrc, TKey, {Agg}Accumulator, TRow>(name, source, keySelector, () => new {Agg}Accumulator(), (acc, r) => { acc.Add(r); return acc; }, (key, acc) => acc.ToRow(key))`.
  Emit the accumulator class itself into `Mapping/{Agg}Accumulator.cs`; the exact shape is in Appendix B.2.
  - Each AggregationType maps to an Appendix A.2 helper: 1 `CountNonNull`, 2 `CountAll`,
    3 `CountDistinct<T>`, 4 `Sum<T>`, 5 `Average` (`AverageDouble`, or `AverageDecimal` for a decimal
    source), 6 `Min<T>`, 7 `Max<T>`.
  - `T` is the source property's CLR type without `?`. Find where the source row's property types are
    available: the planner has an `AggregateFunctionFieldSpec`; grep it for a type field. **If the type is
    not available on the spec, STOP.**
  - Update `ComponentTestEmitter`'s aggregate test to build the accumulator directly: add two rows and
    assert `ToRow` (see Appendix C.4).
  - Remove `EmitAggregateFunctionExpression`; it is now unused.
- **Golden:** none (no PoC package has an Aggregate).
- **Verify:** CMD-BUILD, CMD-TEST-ALL, `CMD-FIXTURE SyntheticAggregate P2.3`,
  `CMD-FIXTURE SyntheticLookupThenAggregate P2.3`, CMD-RBC P2.3.
- **Sonnet afterwards:** `Run-Benchmark.ps1 -Fixture SyntheticAggregate -Rows 5000000`: PeakMB far below
  the baseline, and group counts equal dtexec.

### P2.4 Pipeline options wiring (after P1.2 and P1.10)
- **Do:**
  1. Emit `"Pipeline": { "BranchFlushRows": 100000, "FailOnEmptySource": false }` into `appsettings.json`.
  2. In `PackageClassEmitter`, add the helper `private PipelineOptions Pipeline() => Opt<PipelineOptions>().Value;`.
  3. Pass `flushThreshold: Pipeline().BranchFlushRows` to `ConditionalSplitStep`, `MulticastStep` and
     `SlowlyChangingDimensionStep`, and `failOnEmptySource: Pipeline().FailOnEmptySource` to every step
     that has the parameter.
  4. `TestDoublesEmitter`: `PackageHarness` registers `Options.Create(new PipelineOptions())`.
  5. If P1.10 stopped with emitter sites asserting a throw on empty, change those generated assertions:
     assert the warning path instead (no throw, 0 rows written).
- **Golden:** expected changes in `LoadEmployees.cs.txt`, `LoadReferenceData.cs.txt`, both
  `appsettings.json.txt` and both `PackageHarness.cs.txt`.
- **Verify:** CMD-BUILD, CMD-GOLDEN, CMD-TEST-ALL, CMD-RBC P2.4.

### P2.5 Lookup strategy emission (C3, D5) (after P1.9)
- **Read:** `LookupCacheEmitter.cs` (whole file, 141 lines); `PackageClassEmitter.cs`
  (`Select-String -Pattern 'LoadAsync<|lookupFieldNames|LookupNoMatchFilteredFlowSource'`);
  Appendix E.
- **Do:**
  1. In `LookupCacheEmitter`, replace the stale doc comment with:
     `/// <summary>Reference data for the '{name}' Lookup ({cacheTypeText}). Holds only the join key and the copied columns.</summary>`.
  2. Emit only the key column and the copied columns in `ReferenceRow`. The copied columns are the
     `CopyFromReferenceColumn` values on the Lookup's match output, already computed in
     `PackageGenerator` as `outputToReference`; pass them in as a new `IReadOnlyCollection<string> keepColumns`
     parameter. Keep the read-by-position reader, but select only the needed ordinals.
  3. Add `public const long EstimatedBytesPerRow = <n>;` computed at generate time as
     `48 + Σ(per column: string → 2*length + 26; int/float → 4; long/double/DateTime → 8; decimal → 16; bool → 1; Guid → 16)`.
  4. Add `public static string BatchQuery(string keySqlType) =>` following the E.3 template.
  5. Emit `"Lookups": { "<LookupName>": { "Strategy": "Auto", "BatchSize": 10000, "MaxCacheMegabytes": 1024 } }`.
  6. In the generated `RunAsync` (replacing the current `LoadAsync` line), call
     `LookupStrategySelector.ChooseAsync(...)` and build the cache field from `ILookupCache<TKey, ReferenceRow>`,
     following **Appendix E.4**.
  7. When the strategy is Batched, the flow's source method wraps its raw source in
     `BatchedLookupPrefetchSource` **before** any `FilteringRowSource` or transform (Appendix E.4).
  8. The transform keeps `lookup[row.X].Col`, now typed as `ILookupCache<TKey, ReferenceRow>`.
  9. A Lookup whose match output copies no columns emits a `KeySetLookup` (as an `ILookupCache` whose
     values are unused).
  10. `CacheType` 1 or 2 no longer reports the "not supported" gap; use Batched with
      `ordinalRecheck: false`. Find that gap with `Select-String -Pattern 'CacheType' -Path PackageGenerator.cs,PackagePlanner.cs,*.cs`.
  11. A composite key, or a key CLR type outside int/long/short/string/Guid/DateTime/bool/decimal, uses
      FullCache only. Strategy `Batched` is then rejected at startup with a clear message.
- **Tests:**
  - `LookupCacheEmitterTests`: the new doc comment, only the kept columns, `EstimatedBytesPerRow` for a
    known fixture.
  - `PackageGeneratorTests` on `SyntheticLookupSingle`: appsettings has `"Lookups"`, and the generated
    code contains `LookupStrategySelector`.
  - `CMD-FIXTURE SyntheticLookupSingle P2.5` and `CMD-FIXTURE SyntheticLookupThenAggregate P2.5`.
- **Dtexec parity probe** (Haiku runs it; no design needed):
  1. Add the fixture-builder mode `lookup-case-probe` by copying `lookup-single` in
     `Tools/SsisExtractor/src/Ssis.Extract.FixtureBuilder` (grep `"lookup-single"`). The reference table
     holds `canada` (lowercase); the input holds `Canada`; CacheType=0; fail on no-match is replaced by
     redirect to a second destination.
  2. Build it.
  3. Run dtexec.
  4. Read which destination got the row.
  5. Run the generated exe twice, once with `Lookups:<name>:Strategy=FullCache` and once with `Batched`
     (environment variable `Lookups__<name>__Strategy`).

| dtexec result | Expected generated result | If different |
|---|---|---|
| Row goes to no-match (case-sensitive) | Both strategies: no-match | STOP |
| Row matches (case-insensitive) | Ordinal recheck is wrong for CacheType=0: set `ordinalRecheck: false` everywhere and rerun | Record in the ledger |

- **Golden:** none (no PoC Lookup).
- **Verify:** CMD-BUILD, CMD-TEST-ALL, CMD-RBC P2.5 (Package_Transforms has a Lookup).

### P2.6 Sort and Merge Join without full materialization (S6)
- **Step A (extract):** `Ssis.Extract.Dtsx/PipelineReader.cs` reads the `isSorted` attribute on an
  `<output>` and the `sortKeyPosition` attribute on an `<outputColumn>` (SSIS writes both as XML
  attributes). Check with
  `Select-String -Path D:\PoC\SSIS_Packages\SSIS_From_Sandeep\RBC_Demo_ETL\RBC_Demo_ETL\*.dtsx,Tools\SsisExtractor\tests\Ssis.Extract.Tests\Fixtures\*.dtsx -Pattern 'isSorted="true"|sortKeyPosition="[1-9]'`.
  Add `bool IsSorted` to `PipelineOutputSpec` and `int SortKeyPosition` to `PipelineOutputColumnSpec`.
  The golden `spec.json` files gain fields, so patch them **byte-preservingly** (rule 5), inserting
  `"IsSorted": false,` and `"SortKeyPosition": 0,` in **alphabetical** position (the JSON writer sorts
  properties alphabetically).
- **Step B (runtime):** add `Tools/Etl.Core/Data/StreamingMergeJoinRowSource.cs`: the same merge loop as
  `MergeJoinRowSource`, but reading both inputs as streams with a one-row lookahead and buffering only
  the current key's duplicates on the right side. It assumes the inputs are already sorted, and throws
  `InvalidOperationException("input not sorted")` if a key decreases. Add a matching
  `StreamingMergeInterleaveRowSource` for the sorted Merge only if `MergeInterleaveRowSource.cs`
  materializes (check it first; if it already streams, skip).
- **Step C (emit):** when both Merge Join inputs come straight from a SQL source whose output `IsSorted`
  with key positions equal to the join keys, or from a SQL source in OpenRowset mode (generator-built
  SELECT, so append `ORDER BY <join key columns>` and treat it as sorted), emit
  `StreamingMergeJoinRowSource`. **Never** append `ORDER BY` to an author's SqlCommand text. Otherwise
  keep `MergeJoinRowSource` and add an advisory (P2.7).
- **Tests:**
  - Etl.Core: the streaming join equals `MergeJoinRowSource` on 200 random sorted rows, for all 3 join
    types; out-of-order input throws.
  - Codegen: a new fixture is not needed. Add a hand-built `PipelineSpec` unit test in
    `MergeJoinEmitterTests` with `IsSorted=true`.
- **Verify:** CMD-CORE-TEST, CMD-BUILD, CMD-TEST-ALL, `CMD-FIXTURE SyntheticMergeJoin P2.6`, CMD-RBC P2.6.

### P2.7 Performance advisories and a README table
- **Do:**
  1. In `PackageGenerator.cs`, after each flow is wired, add a non-blocking `GenerationGap` with
     `Location = "<Flow>.Performance"` for each of these:
     - an in-memory Sort or MergeJoinRowSource ("both inputs held in memory; for >5M rows sort in the source query");
     - an OLE DB Command ("one round trip per row");
     - a RedirectingSqlSink ("bad rows replayed row by row; chunk size Pipeline...");
     - a Lookup ("strategy chosen at runtime; see appsettings Lookups:<name>");
     - a Multicast with more than 2 branches;
     - an Aggregate CountDistinct ("distinct values held per group").
  2. `PackageReadmeEmitter` adds a `## Performance decisions` section: a table with columns
     Component | Behaviour | Memory | Setting, filled from these gaps.
- **Tests:** a README test on `SyntheticMulticast`, `SyntheticAggregate` and `SyntheticLookupSingle`
  (the section exists, with the expected rows).
- **Golden:** expected change in `LoadEmployees/README.md.txt` only if LoadEmployees triggers one of the
  rows (it shouldn't); otherwise none.
- **Verify:** CMD-BUILD, CMD-TEST-ALL.

### X4 `GETDATE()` is local time (C2, D9)
- **Files:**
  - `Tools/Etl.Core/Abstractions/RowContext.cs`, `Abstractions/ILoadTask.cs` (find `LoadContext`)
  - `Ssis.Extract.Codegen/ExpressionTranslator.cs` (lines matching `"GETUTCDATE" or "GETDATE"`)
  - `ExpressionTaskEmitter.cs`, `ForEachLoopEmitter.cs` (grep `GETDATE`)
  - `PackageClassEmitter.cs` (where `LoadContext` is built)
  - `ProjectEmitter.cs`, `TestDoublesEmitter.cs`
- **Do:**
  1. `LoadContext` gains `DateTime StartedAtLocal`; `RowContext` gains `LoadedAtLocal`. Add them as new
     optional record members so existing construction sites keep compiling (check both records' shapes;
     if they're positional, add a trailing optional parameter).
  2. Translate `GETDATE()` to `ctx.LoadedAtLocal` (`load.StartedAtLocal` in control-flow translators);
     `GETUTCDATE()` stays `ctx.LoadedAtUtc`.
  3. Generated `RunAsync`:
     ```csharp
     var tzId = Config()["Package:TimeZoneId"];
     var tz = string.IsNullOrWhiteSpace(tzId) ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(tzId);
     var startedAtLocal = TimeZoneInfo.ConvertTimeFromUtc(startedAtUtc, tz);
     ```
     Pass it into `LoadContext`.
  4. When the package uses `GETDATE` anywhere (the generator knows), emit `"Package": { "TimeZoneId": "" }`
     plus an advisory gap: "GETDATE() is server-local time in SSIS; set Package:TimeZoneId (e.g.
     America/Toronto) or the container's TZ, or results shift by the UTC offset."
  5. `PackageHarness` uses a fixed `TimeProvider` and passes `TimeZoneId=UTC`, so the existing tests keep
     their values.
- **Tests:**
  - `ExpressionTranslatorTests`: `GETDATE()` → `ctx.LoadedAtLocal`; `GETUTCDATE()` → `ctx.LoadedAtUtc`.
  - Update the expected strings in existing tests that asserted `GETDATE` → `LoadedAtUtc`
    (`Select-String -Path Tools\SsisExtractor\tests\**\*.cs -Pattern 'GETDATE'`).
  - Etl.Core: none.
- **Golden:** LoadEmployees and LoadReferenceData use `GETUTCDATE()` only, so expect changes only in
  `*.cs.txt` (the `LoadContext` construction) and `PackageHarness.cs.txt`.
- **Verify:** CMD-BUILD, CMD-GOLDEN, CMD-TEST-ALL, CMD-CORE-TEST, CMD-RBC X4
  (`Package_Transforms` uses `GETDATE` in `TenureDays`).

### X6 Integrated security on Linux (X-e)
- **Do:**
  1. In `Etl.Core/Hosting/SqlConnectionStringFactory.cs`, `case SqlAuthMode.Windows`, when
     `!OperatingSystem.IsWindows()`, keep `IntegratedSecurity = true` (it works with Kerberos) but log
     nothing (it's a static factory). Instead, the generated `RunAsync` logs a warning at startup if
     `Db().AuthMode == SqlAuthMode.Windows && !OperatingSystem.IsWindows()`:
     "Integrated security on Linux needs a Kerberos ticket (kinit/keytab); prefer AuthMode=SqlServer with
     the password from an OCP Secret."
  2. In the README, the "Running on OCP4/Linux" section (X7) lists this too.
- **Tests:** none at runtime. A `PackageGeneratorTests` assertion that the warning line is emitted.
- **Golden:** expected in `LoadEmployees.cs.txt` and `LoadReferenceData.cs.txt`.
- **Verify:** CMD-BUILD, CMD-GOLDEN, CMD-TEST-ALL.

---

## Wave U 🔥: one testable unit per SSIS component (D6)

Shared rule for every U chunk: the new unit is `internal` or `public` in the generated namespace and
has **no** dependency on `IServiceProvider`, `IUnitOfWork`, a connection or the file system. The generated
`{Package}.Tests` project calls it directly (`InternalsVisibleTo` is already set). Each chunk adds one
starter test file per unit, following **Appendix C**, and registers each unit in the README "Data flow
detail" table's **C# unit** column (new column, added in U1).

### U1 Composite-source sides become methods, and a README unit column
- **Do:**
  1. In `PackageClassEmitter.EmitSource`, for `MergeJoinFlowSource`, `UnionFlowSource`,
     `AggregateFlowSource` and `LookupNoMatchFilteredFlowSource`, every nested raw source currently built
     inside a local function (`BuildLeft`, `BuildRight`, `BuildRawSource`, `BuildAggregateSource`)
     becomes its own `internal IRowSource<T> <SsisSourceName>(...)` method. Name it with the same
     `Reserve(SanitizeIdentifier(componentName))` the top-level sources use, emit it through the existing
     `EmitSourceMethod`, and give it its own `FakeOverride` (the Phase 6.9 pattern, already in
     `EmitSourceMethod`). The composite method calls the sibling methods.
  2. `supportsFakeHappyPath`: drop `hasUnfakeableCompositeSource` from the conjunction (around line 234),
     now that every side is overridable.
  3. `RunAsyncFailureTestEmitter` / the happy-path test: set the `FakeOverride` of every **leaf** source
     (the inventory entries with `Kind == "Source"` that carry a `FakeOverrideNamespaceSuffix`).
  4. `PackageReadmeEmitter`: add a column `C# unit` to the per-Data-Flow "Data flow detail" table, filled
     from `methodInventory` (source and sink methods), for now. The later U chunks fill in the rest.
- **Golden:** expected changes in `LoadEmployees/README.md.txt` and `LoadReferenceData/README.md.txt`
  (the new column).
- **Verify:** CMD-BUILD, CMD-GOLDEN, CMD-TEST-ALL, `CMD-FIXTURE SyntheticMergeJoin U1`,
  `CMD-FIXTURE SyntheticUnionTwoSources U1`, `CMD-FIXTURE SyntheticLookupThenAggregate U1`, CMD-RBC U1.
- **Done when:** RBC `Package_Transforms.cs` contains `internal IRowSource<...> FF_SRC_Contacts(` and has
  no local function named `BuildLeft`, and RBC is green.

### U2 One method per destination, and a destination-options test
- **Do:**
  1. Every SQL destination, including Conditional Split, Multicast and SCD branch destinations, gets its
     own `internal IBulkSink<TEntity> <DestName>()` method, generated once per destination component and
     **reused** by every branch that targets it. Branch construction calls that method instead of
     constructing `new SqlBulkSink<...>(...)` inline.
  2. Add a starter test per destination (Appendix C.2): `package.<DestName>()` returns an
     `SqlBulkSink<T>`. `Destination("<name>")` values equal the `.dtsx` settings (assert `CheckConstraints`,
     `UseTableLock`, `BatchSize`, from the `BulkCopySettings` known at generate time, written as literals).
- **Golden:** expected in `LoadEmployees/LoadEmployees.Tests/EmployeeSinkTests.cs.txt` and the
  LoadReferenceData sink tests (assertions extended).
- **Verify:** CMD-BUILD, CMD-GOLDEN, CMD-TEST-ALL, CMD-RBC U2.

### U3 Data Conversion and Derived Column: one static unit each, with direct tests
- **Read:** `TransformEmitter.cs`; grep `TranslateDataConversion`, `WrapDataConversion`, and the place
  where `DER_` static classes are emitted (`Select-String -Pattern 'internal static class' -Path TransformEmitter.cs,*.cs`).
- **Do:**
  1. For each `Microsoft.DataConvert` component, emit `Mapping/<DCONV name>.cs`, an
     `internal static class` with one method per converted column:
     `public static int? CustomerID_i4(<RowType> row) => SsisFn.ToNullableI4(row.CustomerID);`.
     Same row-parameter shape as the existing DER classes. The transform, router and other call sites
     call `DCONV_Types.CustomerID_i4(row)` instead of inlining the wrap: change the string
     `TranslateDataConversion` returns. Where a Data Conversion's source is a Derived Column (the
     SCD-attribute case), keep the inline form and record "folded" in the README unit column.
  2. Starter tests (Appendix C.3): for each converted column, 3 facts per target type (valid input,
     invalid input → null, null → null; for `wstr`/`str`, the exact width and width+1 is truncated),
     using the **measured** `SsisFn` semantics already documented in `SsisFnEmitter`.
  3. DER: generate `<DER name>Tests.cs` that calls `DER_X.<Col>(row, ctx)` directly, reusing
     `TransformTestEmitter`'s oracle values. If `TransformTestEmitter` already produces equivalent
     assertions through the transform, generate the direct test anyway; it is cheap and names the
     component.
- **Golden:** expected new `LoadEmployees.Tests/DER_MergeColumnsTests.cs.txt` (and the
  LoadReferenceData equivalents), plus README column changes.
- **Verify:** CMD-BUILD, CMD-GOLDEN, CMD-TEST-ALL, `CMD-FIXTURE SyntheticDataConversion U3`,
  `CMD-FIXTURE SyntheticDataConversionSplit U3`, CMD-RBC U3.

### U4 Aggregate accumulator tests (after P2.3)
- **Do:** per Aggregate, `Mapping/<Agg>Accumulator.cs` already exists (from P2.3). Generate
  `<Agg>AccumulatorTests.cs` with these facts:
  - an empty accumulator gives the documented empty result (Count 0, Sum null, Min null);
  - two rows, one of which has a null in each source column, give the exact counts and sums (oracle:
    compute them in the generator with the same Appendix A.2 semantics, by hand: count non-null, etc.);
  - CountDistinct with a duplicate counts it once.
- **Verify:** `CMD-FIXTURE SyntheticAggregate U4`, CMD-RBC U4.

### U5 Lookup as a unit over an injected cache (after P2.5)
- **Do:**
  1. Generate `Mapping/<Lookup name>.cs`:
     ```csharp
     internal sealed class LKP_Country(ILookupCache<string, LKP_CountryCache.ReferenceRow> cache)
     {
         public bool IsMatch(<RowType> row) => cache.ContainsKey(row.Country);
         public LKP_CountryCache.ReferenceRow Match(<RowType> row) => cache[row.Country];
     }
     ```
  2. The transform's `lookup[row.X].Col` becomes `lookup.Match(row).Col`; the filter's
     `ContainsKey(...)` becomes `lookup.IsMatch(row)`.
  3. Starter tests: build an `ILookupCache` with `new DictionaryLookupCache<,>(new Dictionary<,> { ... })`
     and cover a match, a no-match (`IsMatch` false, `Match` throws `KeyNotFoundException`), and a
     case-differing key (no match, CacheType 0).
  4. The Lookup cache **loader** gets a fake-override seam for the happy path:
     `internal Func<ILookupCache<TKey, ReferenceRow>>? <field>FakeOverride`, checked before
     `LookupStrategySelector`.
  5. `supportsFakeHappyPath` drops `!usesLookupPreload`. The happy path seeds one reference row whose key
     equals the default value of the join property on a `new TRow()` (the default for string is `""`,
     so a key of `""`).
- **Keep:** the existing Lookup preload **failure** test. Mutation `F2-lookupCountryCodeFromRegion` must
  stay killed (checked at the wave gate).
- **Verify:** `CMD-FIXTURE SyntheticLookupSingle U5`, `CMD-FIXTURE SyntheticLookupThenAggregate U5`,
  `CMD-FIXTURE SyntheticLookupNoMatchIsLive U5`, CMD-RBC U5, CMD-COVERAGE on the RBC output
  (Package_Transforms must be above 63.4%).

### U6 Sort, Merge and Union All units
- **Do:**
  - Sort: emit
    `internal static class SORT_X { public static int Compare(<Row> a, <Row> b) { var c = <key1 compare>; if (c != 0) return c; ... return 0; } }`.
    Use `string.CompareOrdinal` for string keys, `Comparer<T>.Default.Compare` otherwise, negated for
    descending keys (`SortPayload` key flags). Pass `Comparer<Row>.Create(SORT_X.Compare)` to
    `SortingRowSource`.
  - Merge: the same comparer pattern, named after the Merge component.
  - Union All: only when an input's output column names differ from that input's names (the per-input
    mapping is not identity), emit `internal static <OutRow> FromInput<N>(<InRow> row) => new() { ... }`.
    Otherwise put "no logic (identity union)" in the README unit column.
  - Tests: Sort/Merge give ordering facts (less, greater, equal, nulls first, descending); Union mapping
    copies each column.
- **Verify:** `CMD-FIXTURE SyntheticSortMergeRemerge U6`, `CMD-FIXTURE SyntheticUnionTwoSources U6`,
  CMD-RBC U6.

### U7 OLE DB Command and SCD selectors as units
- **Do:**
  - OLE DB Command: `internal static class OLECMD_X { public const string Sql = "..."; public static object?[] Parameters(<Row> row) => [ row.A, row.B ]; }`.
    The step uses `OLECMD_X.Sql` and `OLECMD_X.Parameters`. Tests: `Sql` equals the literal text, and
    `Parameters(row)` returns the values in parameter order.
  - SCD: `internal static class SCD_X { public static <TKey> Key(<Row> r) => ...; public static object?[] Attributes(<Row> r) => [...]; }`.
    The step uses them. Tests: key and attribute arrays for a representative row.
- **Verify:** `CMD-FIXTURE SyntheticOleDbCommand U7`, `CMD-FIXTURE SyntheticScd U7`, CMD-RBC U7.

### U8 `component-map.md` and the unit-coverage gate
- **Do:**
  1. New `Ssis.Extract.Codegen/ComponentMapEmitter.cs`. After generation, for every package write
     `<out>/generate/<Package>/component-map.md`: a table with columns
     Seq | SSIS component | Type | C# unit | Starter test file(s) | Status. Build it from
     `PipelineFlowOrder` (`Ssis.Extract.Dtsx`), the method inventory, and the list of generated test files.
     Status is one of `unit+test`, `unit only`, `no logic`, `folded (<reason>)`, `gap (<GapId>)`.
  2. Add `Generated.slnx`-level `component-map.md` totals to `generate-report.md`.
  3. Add a codegen unit test `ComponentMapTests.EveryComponentWithLogic_HasAUnit` that runs over these
     fixtures:
     `SyntheticOleDbSourceTransform, SyntheticConditionalSplit, SyntheticMulticast, SyntheticLookupSingle,
      SyntheticAggregate, SyntheticMergeJoin, SyntheticSortMergeRemerge, SyntheticDataConversion,
      SyntheticOleDbCommand, SyntheticScd`.

     For every row it asserts that the status is not `unit only` and not missing, for types other than
     Multicast, RowCount and an identity UnionAll.
- **Verify:** CMD-BUILD, CMD-TEST `ComponentMapTests`, CMD-RBC U8. Read
  `D:\tmp\eip-U8-rbc\generate\Package_Transforms\component-map.md`: no `unit only` rows.

---

## Wave 3 🔥: readable, hand-written code (D3)

### P3.1 `NamingService` (pure; no call sites changed)
- **New file:** `Ssis.Extract.Codegen/NamingService.cs`. Implement **Appendix F** exactly (rules, prefix
  list, singularization, collisions).
- **Tests:** `NamingServiceTests` with the 40 cases listed in Appendix F.4 (input → expected output).
- **Verify:** CMD-BUILD, CMD-TEST `NamingServiceTests`.

### P3.2 to P3.5: migrate call sites behind `--naming domain`
- **Common setup (P3.2 does it):**
  - Add `--naming ssis|domain` to `GenerateCommand`, default `ssis`, with a line in the `--help` text.
  - Thread a `NamingService` instance (or `null` for ssis mode) into `PackageGenerator.Generate` as an
    optional parameter, and from there into `PackageGenContext` (as `ctx.Naming`) and into
    `PackageClassEmitter.Emit` through `ProgramRequest` (a new optional property).
  - Every site below becomes `ctx.Naming?.X(...) ?? <existing expression>`, so ssis mode stays
    byte-identical.
- Each sub-chunk adds one test, `DomainNaming_<Group>`, that generates
  `SyntheticConditionalSplitRemerge` and `SyntheticLookupThenAggregate` with
  `--naming domain` and asserts the expected names from Appendix F.5.
- **Golden:** none (the default is still ssis).

| Chunk | Sites (grep in `PackageGenerator.cs` unless noted) |
|---|---|
| P3.2 Row types | `rowTypeBaseName + "CsvRow"`, `+ "SqlRow"`, the Excel/XML/Aggregate/MergeJoin/Union row-type names (`Select-String -Pattern 'RowTypeName\s*=|rowTypeName\s*='`) |
| P3.3 Transforms and routers | `+ "Router"`, the `{SplitComponent}_{OutputName}` transform names, `TransformClassName` assignments |
| P3.4 Package-class members | `PackageClassEmitter.cs`: every `Reserve(` caller, the Lookup cache field names (`lookupFieldNames`), the unit class names introduced in Wave U |
| P3.5 Config keys | `FileSourceKey` producers (`Select-String -Pattern 'FileSourceKey' -Path PackageGenerator.cs,ProjectEmitter.cs,TestDoublesEmitter.cs,PackageClassEmitter.cs`) |

- **STOP if** one sub-chunk needs more than 20 edited sites. Report the list instead.

### P3.6 Trace tag and structure
- **Do:**
  1. Add `Tools/Etl.Core/Ssis/SsisComponentAttribute.cs`:
     ```csharp
     namespace Etl.Core.Ssis;
     [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
     public sealed class SsisComponentAttribute(string name, string? kind = null) : Attribute
     { public string Name { get; } = name; public string? Kind { get; } = kind; }
     ```
  2. In domain mode, emit `[SsisComponent("<ssis name>", "<componentClassId short>")]` on every
     generated component method and unit class. In ssis mode, emit nothing.
  3. In both modes, every task method gets
     `/// <summary><ComponentInsight sentence>. <SSIS Description if set></summary>`, using
     `Ssis.Extract.Dtsx.ComponentInsight.Describe` (the same text as the README).
  4. Move the millisecond truncation of `startedAtUtc` into Etl.Core as
     `public static class LoadClock { public static DateTime UtcNowToMillisecond(TimeProvider tp) { var t = tp.GetUtcNow().UtcDateTime; return new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc); } }`
     (`Tools/Etl.Core/Hosting/LoadClock.cs`), and emit
     `var startedAtUtc = LoadClock.UtcNowToMillisecond(sp.GetRequiredService<TimeProvider>());`.
  5. `CodeWriter` gains `CallWithArgs(string prefix, IReadOnlyList<string> args, string suffix)`: it
     writes `prefix(` and then each argument on its own indented line when the single-line form would
     exceed 120 characters. Use it for every `new DataFlowStep<`, `new ConditionalSplitStep<`,
     `new MulticastStep<` and `new SlowlyChangingDimensionStep<` emission.
- **Golden:** expected changes in `LoadEmployees.cs.txt`, `LoadReferenceData.cs.txt` and both README files.
- **Verify:** CMD-BUILD, CMD-GOLDEN, CMD-TEST-ALL, CMD-RBC P3.6.

### P3.7 `naming.json` (AI-proposed, emitter-applied)
- **Do:**
  1. Add `Ssis.Extract.Codegen/NamingOverrides.cs`, which reads `<fills>/<Package>.naming.json`:
     ```json
     { "names": { "<SSIS component name>": { "identifier": "CustomerEnrichment", "summary": "optional one sentence",
       "proposedBy": "copilot", "confirmedBy": "<human>", "evidenceSha256": "<from naming packet>" } } }
     ```
     An entry applies only when all of these hold:
     - `confirmedBy` is non-empty;
     - `identifier == PackageGenerator.SanitizeIdentifier(identifier)`;
     - it is not a C# keyword;
     - it is unique among applied names of the same kind;
     - `evidenceSha256` matches (compute it over the component's own XML spec slice, exactly as
       `GapSpec.EvidenceSha256` is computed; grep it).

     Report each entry as Applied, Unconfirmed, Invalid, Collision or Stale in `generate-report.md`.
     `NamingService` consults the overrides first.
  2. Packet: `<out>/naming/<Package>.naming-packet.md` lists every component with its current domain
     name, insight sentence, columns and `evidenceSha256`.
  3. Prompt: `Tools/.github/prompts/ssisx-naming.prompt.md`. It reads the packet and writes
     `fills/<Package>.naming.json` entries with `confirmedBy` left empty. It never edits `.cs`.
- **Tests:** `NamingOverridesTests`: applied, unconfirmed, invalid identifier, keyword, collision, stale.
- **Verify:** CMD-BUILD, CMD-TEST `NamingOverrides`.

### P3.8 Style gate for the generated solution (may run in parallel with P3.1)
- **Do:**
  1. `GenerateCommand.WriteFixedFiles` writes `<out>/generate/.editorconfig`:
     ```
     root = true
     [*.cs]
     indent_style = space
     indent_size = 4
     end_of_line = lf
     charset = utf-8
     csharp_style_namespace_declarations = file_scoped:suggestion
     csharp_style_var_when_type_is_apparent = true:suggestion
     dotnet_sort_system_directives_first = true
     max_line_length = 140
     ```
  2. New `Tools/SsisExtractor/scripts/Check-GeneratedStyle.ps1 -GeneratePath <dir> [-Naming domain]`
     does the following:
     - runs `dotnet format whitespace <dir>\Generated.slnx --verify-no-changes` (report but don't fail);
     - fails (exit 1) on any line over 160 characters in `<dir>\*\*.cs`, excluding `*.Tests`;
     - with `-Naming domain`, fails on any `public|internal (sealed )?(class|record|static class) (FF_SRC|OLEDST|DFT|DER|CSPLIT|LKP|AGG|MRG|DCONV|SORT)_`;
     - fails on `[A-Za-z]:\\` or `\\\\` path literals inside any `.cs` (D8).
  3. Add it to `Run-Pipeline.ps1` as a non-fatal step after build. Print its summary line.
- **Verify:** `& Tools\SsisExtractor\scripts\Check-GeneratedStyle.ps1 -GeneratePath D:\tmp\eip-P3.6-rbc\generate`
  runs and prints its counts.

### P3.9 [Sonnet] Flip the default to domain naming
- **Do:**
  1. Change the `--naming` default to `domain`.
  2. Run CMD-GOLDEN and review the whole diff: every change must be a rename, an attribute or a summary.
     Any logic change is a STOP.
  3. Update `Run-MutationSuite.ps1` mutation targets if they address methods by SSIS name. Find them
     with `Select-String -Path Tools\SsisExtractor\scripts\Run-MutationSuite.ps1,Tools\SsisExtractor\scripts\Run-Mutation.ps1 -Pattern 'DER_|LKP_|CSPLIT_|DFT_'`,
     and map each through the generated `component-map.md`.
  4. Run CMD-RBC, CMD-MUTATION (at least 14/18) and `Check-GeneratedStyle.ps1 -Naming domain`
     (0 failures).
  5. Update the docs that show C# names: `Tools/COPILOT_GUIDE.md`, `Tools/COPILOT_TESTING_GUIDE.md`,
     `Tools/README.md`, `Tools/.github/prompts/*.prompt.md`. Replace only the examples, using
     `component-map.md` to find the new names.

---

## Wave 4: tests to 80% own-code coverage

The current baseline for each package is in the ledger. The target is at least 80% own-code line
coverage on all 5 RBC packages.

### P4.1 🔥 Happy path for File System Tasks
- **Do:** `PackageHarness` already contains an in-memory `IFileStore` (look in `TestDoublesEmitter.cs`
  for `"    public Task CopyAsync("`). Confirm that the generated `FileSystemStep` construction passes
  `Files()` (`Select-String -Path PackageClassEmitter.cs -Pattern 'new FileSystemStep'`; it does,
  as of 2026-12-06). Drop `!usesFileSystemTask` from `supportsFakeHappyPath`. The happy path must seed
  the in-memory store with every File System Task source path:
  `harness.WriteFileAsync(package.FileSystemTaskPath("<key>"), "x")`. Check that the helper exists
  (`FileSystemTaskPath`), and emit one such line per File System Task's source key.
- **Verify:** `CMD-FIXTURE SyntheticFileSystemTask P4.1`, CMD-RBC P4.1, CMD-COVERAGE
  (Package_Advanced must rise).

### P4.2 🔥 Script Task fake override
- **Do:** each Script Task gets
  `internal Func<ScriptTaskContext, CancellationToken, Task>? <Task>FakeOverride { get; set; }`, checked
  in the task method before the filled class is constructed. When it is set, the task method builds the
  same `ScriptTaskContext` and awaits the override. Drop `!usesScriptTasks`. The happy path sets every
  override to `(_, _) => Task.CompletedTask`. The Script bodies themselves are covered by the LLM's
  more-tests (P4.8), not by this.
- **Verify:** `CMD-FIXTURE SyntheticScriptTaskSeams P4.2` (it needs fills; if it can't build without
  them, verify on CMD-RBC only), CMD-RBC P4.2, CMD-COVERAGE (Package must rise).

### P4.3 🔥 Secondary connections
- **Do:** a secondary-connection `SqlFlowSource` gets the same `FakeOverride` as a primary one (today it
  is excluded in `EmitSourceMethod`'s `fakeOverrideNamespace` switch; include it). A
  `ProgramSecondaryConnectionSqlStep` method gets
  `internal Func<CancellationToken, Task<int>>? <Step>FakeOverride`. Drop
  `secondaryConnectionNames.Count == 0` from `supportsFakeHappyPath`.
- **Verify:** `CMD-FIXTURE SyntheticSecondConnectionSql P4.3`, `CMD-FIXTURE SyntheticCrossDatabaseSource P4.3`,
  CMD-RBC P4.3 (Package_Legacy must rise).

### P4.4 🔥 XML source, SCD and loops on the happy path
- **Do:**
  - XML source: give it a `FakeOverride` like the Excel one.
  - SCD: its reference loader becomes overridable as
    `internal Func<Dictionary<TKey, object?[]>>? <Scd>ReferenceFakeOverride`.
  - ForEach and For loops: their per-iteration enumeration already uses `IFileStore` and
    `PackageVariables`, so seed one file in the in-memory store.

  Drop each corresponding condition from `supportsFakeHappyPath` **only** for the shapes you made
  overridable. If one of them turns out to need more than an override (for example the loop body reads a
  real path), leave its condition in place and record that in the report.
- **Verify:** `CMD-FIXTURE SyntheticScd P4.4`, `CMD-FIXTURE SyntheticForEachDataFlowLoop P4.4`, CMD-RBC P4.4.

### P4.6 `ssisx coverage-gaps` (may run in parallel with P4.7 and P4.10)
- **New** `Ssis.Extract.Cli/CoverageGapsCommand.cs`, registered in `Program.cs` next to `apply-tests`,
  with help text:
  `ssisx coverage-gaps --out <dir> [--package <name>] [--target 80]`.
- **Algorithm:**
  1. For each `<out>/generate/<Package>.Tests`, find the newest
     `TestResults/*/coverage.cobertura.xml` by `LastWriteTimeUtc`.
  2. Parse it with `XDocument`. Keep `<class>` elements whose `filename` is under `<out>/generate/<Package>/`
     (not `Etl.Core`, not `.Tests`).
  3. Compute own-code line % = covered/total over those classes. If it is at least the target, write
     nothing for this package.
  4. Otherwise collect `<method>` elements that have lines with `hits="0"`. Sort them by uncovered line
     count, descending, and take the top 15.
  5. For each: read the source file and cut the method's line range (min..max `number`), adding
     `// <-- uncovered` to each uncovered line. Read `component-map.md` to find the SSIS component that
     owns the file or class (match on the C# unit name).
  6. Write `<out>/coverage-gaps/<Package>.md` with these sections:
     - Header (package, own %, target, uncovered lines needed)
     - "How to answer": one file per target at `fills/<Package>/MoreTests/<Target>MoreTests.cs`, first
       line `// ssisx-more-test: Author=<model> Date=<yyyy-mm-dd> Targets=<Class.Method>`, applied with
       `ssisx apply-tests --out <out> --fills <fills>`. Read `generate/<Package>/README.md` and
       `gaps/TESTING-API.md` first.
     - One section per method: SSIS component, file, existing tests touching the class (grep the test
       project for the class name), the code block.
     - Cap the packet at 12,000 characters; when the cap is hit, truncate the remaining methods to their
       signature line plus `… (N lines)`.
- **Tests** (`Ssis.Extract.Cli.Tests/CoverageGapsCommandTests.cs`): a temp `--out` with a hand-written
  cobertura (2 classes, one at 100%, one at 40%), source files and a `component-map.md`. Assert that
  only the 40% class appears, the markers sit on the right lines, the ordering holds, the cap holds, and
  a package already at target writes nothing.
- **Verify:** CMD-BUILD, CMD-TEST `CoverageGapsCommandTests`. Then run it on CMD-RBC output after
  CMD-COVERAGE and check that the packets exist for every package below 80%.

### P4.7 Test quality guard in `apply-tests --strict`
- **File:** `Ssis.Extract.Cli/ApplyTestsCommand.cs`.
- **Do:** add `--strict`. For every `[Fact]`/`[Theory]` method in each applied more-test file (a regex over
  method bodies is fine), report and, under `--strict`, exit 1 when:
  - (a) it contains none of `Assert.`, `.Should`, `Verify(`;
  - (b) its only assertion is `Assert.True(true)`;
  - (c) it uses `GetMethod(`, `GetField(`, `BindingFlags.NonPublic` or `Activator.CreateInstance`;
  - (d) it calls `Thread.Sleep` or `Task.Delay(` with a literal of 100 or more;
  - (e) it references `SqlConnection`, `File.`, `Directory.` or `new LocalFileStore` and the method or
    class is not tagged `[Trait("Category", "Integration")]`;
  - (f) its `Targets=` names a class that does not appear in `component-map.md` or the README.
- **Tests:** one per rule, in `Ssis.Extract.Cli.Tests`.
- **Verify:** CMD-BUILD, CMD-TEST `ApplyTestsCommand`.

### P4.10 `component-map` check in the extended pipeline (may run in parallel)
- **Do:** after `apply-tests`, `Run-Pipeline.ps1` also runs `ssisx coverage-gaps` when the coverage step
  reports a package below `-CoverageTarget` (a new parameter, default 80). It prints the packet paths.
  It is non-fatal.
- **Verify:** run `Run-Pipeline.ps1` on the `SSIS` folder with `-Quiet` and confirm it completes.

### P4.8 The "more tests" loop prompt (after P4.6 and P4.7)
- **New** `Tools/.github/prompts/ssisx-more-tests.prompt.md` (Copilot). Its content is fixed; write
  exactly:
  ```
  ---
  mode: agent
  description: Raise a generated package's own-code coverage to the target by writing behaviour-asserting unit tests.
  ---
  Inputs: out folder (default .\out), fills folder (default .\fills-library), package (blank = all), target (default 80).
  Loop at most 3 rounds:
   1. Run: .\SsisExtractor\scripts\Run-Coverage.ps1 -GeneratePath <out>\generate
   2. Run: ssisx coverage-gaps --out <out> --target <target> [--package <p>]
   3. If no packet was written: stop, report coverage table.
   4. For each <out>\coverage-gaps\<Package>.md: read it whole, then read <out>\generate\<Package>\README.md
      method table and <out>\gaps\TESTING-API.md once. Write one test file per target method under
      <fills>\<Package>\MoreTests\, first line exactly as the packet says.
   5. Run: ssisx apply-tests --out <out> --fills <fills> --strict ; fix any reported rule violation.
   6. Run: dotnet test <out>\generate\Generated.slnx --filter Category!=Integration ; fix failing NEW tests only.
  Rules: never edit anything under <out>\generate; never delete or weaken an existing test; every test asserts a
  concrete value (rows written, values mapped, SQL text, routed branch, variable set); use FakeUnitOfWork /
  PackageHarness / FakeRowSource / InMemoryFileStore, never a real database or file; a test that needs real I/O is
  [Trait("Category","Integration")] and does not count. If a method cannot be tested without changing generated
  code, list it under "Needs a seam" in the final report instead of hacking around it.
  Final report: per package before/after %, tests added, "Needs a seam" list.
  ```
- Add the same loop as **Step 8.5** in `Tools/.github/prompts/ssisx-rewrite.prompt.md` (after coverage)
  and in `.claude/skills/ssisx-rewrite/` if that skill exists in the repo
  (`Get-ChildItem -Recurse -Filter SKILL.md .claude`), referencing the new prompt rather than copying it.
- **Verify:** the files exist. No build is needed.

### P4.9 [Sonnet] Acceptance on RBC
- **Do:**
  1. Regenerate RBC (CMD-RBC P4.9).
  2. Run the P4.8 loop **with Haiku as the test writer**: for each `coverage-gaps` packet, dispatch Haiku
     with "Answer this packet exactly as its 'How to answer' section says. Read only the packet, the
     package README, and gaps/TESTING-API.md."
  3. Run `apply-tests --strict`, then CMD-COVERAGE.
- **Done when:** all 5 packages are at least 80% own-code line coverage, `--strict` is clean, and
  CMD-MUTATION is at least 14/18.
- **If a package stalls below 80%** after 3 rounds, record its "Needs a seam" list in the ledger and ask
  the user. Do not hand-edit generated code.
- Copy the accepted more-tests into `D:\Out\RBC_Demo_ETL\fills` only if the user agrees.

---

## Wave X: OCP4/Linux deliverables

### X7 Dockerfile, OCP CronJob template, Linux README section
- **Do:**
  1. New `Ssis.Extract.Codegen/DeploymentEmitter.cs`, called from `GenerateCommand` per package. It writes:
     - `generate/<Package>/Dockerfile`:
       ```dockerfile
       FROM mcr.microsoft.com/dotnet/sdk:<ver> AS build
       WORKDIR /src
       COPY . .
       RUN dotnet publish <Package>/<Package>.csproj -c Release -o /app --nologo
       FROM mcr.microsoft.com/dotnet/runtime:<ver>
       ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
           DOTNET_gcServer=0 \
           DOTNET_GCHeapHardLimitPercent=0x4B \
           TZ=UTC
       WORKDIR /app
       COPY --from=build --chown=1001:0 /app .
       RUN chmod -R g=u /app
       USER 1001
       ENTRYPOINT ["dotnet", "<Package>.dll"]
       ```
       `<ver>` is `8.0` or `10.0` from `--framework`. The build context is `generate/`, because
       `Etl.Core` and `Shared` are siblings. The image is Debian-based, never Alpine (X5). The comment
       line above `FROM` is
       `# Build from the generate/ folder: docker build -f <Package>/Dockerfile -t <package-lower> .`.
     - `generate/<Package>/deploy/cronjob.yaml`:
       ```yaml
       apiVersion: batch/v1
       kind: CronJob
       metadata: { name: <package-lower> }
       spec:
         schedule: "0 2 * * *"
         concurrencyPolicy: Forbid
         jobTemplate:
           spec:
             backoffLimit: 0
             template:
               spec:
                 restartPolicy: Never
                 terminationGracePeriodSeconds: 300
                 containers:
                   - name: <package-lower>
                     image: <registry>/<package-lower>:latest
                     resources: { requests: { memory: "1Gi", cpu: "500m" }, limits: { memory: "4Gi" } }
                     env:
                       - { name: DOTNET_ENVIRONMENT, value: Production }
                       - { name: Package__TimeZoneId, value: "America/Toronto" }
                       - name: TargetDatabase__Password
                         valueFrom: { secretKeyRef: { name: <package-lower>-db, key: password } }
                     volumeMounts: [ { name: data, mountPath: /data } ]
                 volumes: [ { name: data, persistentVolumeClaim: { claimName: <package-lower>-data } } ]
       ```
       Each secondary connection adds a `SecondaryConnections__<cm>__Password` secretKeyRef env entry.
       Each FileSource entry adds a comment line
       `# set FileSource__Files__<key>__SourceFolder=/data/<key>`.
  2. `PackageReadmeEmitter` adds `## Running on OCP4/Linux`, covering:
     - the image build command;
     - which appsettings keys must be overridden for Linux (each FileSource folder with its current
       Windows value, `Package:TimeZoneId` when GETDATE is used, `TargetDatabase:AuthMode` when Windows);
     - SIGTERM behaviour (rollback, grace period of 300 s);
     - memory sizing (the advisories from P2.7);
     - the rule "no Alpine".
- **Tests:** `DeploymentEmitterTests` (the Dockerfile uses `runtime:10.0` for net10 and `runtime:8.0` for
  net8; the CronJob has one secret env entry per secondary connection) and a README section test.
- **Golden:** expected new `LoadEmployees/Dockerfile.txt`, `LoadEmployees/deploy/cronjob.yaml.txt`, the
  same pair for LoadReferenceData, plus both README files. Add the new files to the golden file list if
  `GenerateGoldenFileTests` enumerates explicitly; check it.
- **Verify:** CMD-BUILD, CMD-GOLDEN, CMD-TEST-ALL.

### X8 Linux job in this repo's CI
- **File:** `.github/workflows/ci.yml`.
- **Do:** add a second job, `linux-generated`, on `runs-on: ubuntu-latest` with these steps:
  1. checkout
  2. setup-dotnet 8.0.x and 10.0.x
  3. `dotnet build Tools/SsisExtractor/src/Ssis.Extract.Cli/Ssis.Extract.Cli.csproj -c Release -nodeReuse:false`
  4. for each of `LoadEmployees`, `SyntheticOleDbSourceTransform`, `SyntheticConditionalSplit`,
     `SyntheticLookupSingle`, `SyntheticAggregate`, `SyntheticFlatFileDestination`: run
     `dotnet Tools/SsisExtractor/src/Ssis.Extract.Cli/bin/Release/net8.0/ssisx.dll generate --input <path> --out out/<name> --etl-core Tools/Etl.Core`.
     Paths: `SSIS/LoadEmployees.dtsx` no longer exists in this repo; use
     `Tools/SsisExtractor/tests/Ssis.Extract.Tests/Fixtures/<name>.dtsx` for all of them. Drop
     `LoadEmployees` if no fixture copy exists (check with `Get-ChildItem -Recurse -Filter LoadEmployees.dtsx`).
  5. For each: `dotnet build out/<name>/generate/Generated.slnx` and
     `dotnet test ... --filter "Category!=Integration"`.
  6. Run the shell steps with `shell: bash`. Forward slashes only.
- **STOP if** `ssisx` itself fails to build on Linux. Report the project; it is likely a net48/GAC
  project pulled in by reference. Do not change the tool's target frameworks.
- **Verify:** push the branch, then `gh run watch` (or ask Sonnet to check the Actions run). The
  `linux-generated` job is green.

### X9 [Sonnet] Real Linux run (prerequisite: Docker Desktop running)
- **Ask the user** to start Docker Desktop (`docker version` must show `Server: linux`).
- **Then:**
  1. `cd D:\tmp\eip-wave2-rbc\generate`.
  2. `docker build -f Package_Exports/Dockerfile -t pkg-exports .`
  3. Run it against the host SQL instance with
     `docker run --rm -e TargetDatabase__Server=host.docker.internal,1433 -e TargetDatabase__AuthMode=SqlServer -e TargetDatabase__UserId=... -e TargetDatabase__Password=... pkg-exports`.
     The RBC packages target the `ssisdemo-sqlserver` container from 2026-09-01; start it with
     `SSIS_From_Sandeep/docker-compose.yml` and seed it with its `sql/*.sql`.
  4. Compare the target tables with a Windows run of the same exe.
  5. Also run `docker run --rm -v ${PWD}:/src -w /src mcr.microsoft.com/dotnet/sdk:10.0 dotnet test Generated.slnx --filter "Category!=Integration"`.
- **Done when:** the Linux run gives identical row counts and values to the Windows run, and all unit
  tests pass inside the Linux SDK container.

---

## Wave 5: AI review (advisory)

### P5.1 `ssisx review-packet`
- **New** `Ssis.Extract.Cli/ReviewPacketCommand.cs`: `ssisx review-packet --out <dir> --fills <dir> [--package X]`.
  It writes `<out>/review/<Package>.review-packet.md`, capped at 20,000 characters, truncating sections 1
  and 6 first. Sections:
  1. **Fills vs original:** for each applied Tier-2 fill (read `<out>/fills-applied.json`, Status Applied
     or Unattributed), the original script source (from the matching `gaps/<Package>/<GapId>.md`
     evidence block) and the fill's code.
  2. **Conformance:** counts by claim status (`<out>/conformance/claims`, if present).
  3. **Performance decisions:** the README table from P2.7, plus each Lookup's configured strategy.
  4. **Coverage:** the `coverage-report.md` row for this package, plus the `apply-tests --strict` findings.
  5. **Hazards found by regex in fills:**
     - SQL built by concatenation (`"\s*\+\s*\w` near `SELECT|INSERT|UPDATE|DELETE|EXEC`, or `$"` with
       those keywords);
     - `DateTime.Now`;
     - `Environment.NewLine`;
     - drive-letter or UNC literals;
     - `catch { }` / `catch (Exception) { }`;
     - `Thread.Sleep`;
     - hard-coded passwords (`Password=`).
  6. **Checklist (fixed text):**
     - NULL handling vs SSIS;
     - culture and InvariantCulture;
     - UTC vs local time (GETDATE);
     - integer vs decimal arithmetic;
     - the row-count invariant (rows in = sum of branches + redirected);
     - transaction mode vs SSIS TransactionOption, and rerun safety (README table);
     - Lookup strategy vs reference size;
     - no secrets;
     - Linux paths;
     - names read as domain language;
     - tests assert values.
- **Tests:** `ReviewPacketCommandTests` with a temp out folder containing one fill with a concatenated
  SQL string, which must appear under Hazards.
- **Verify:** CMD-BUILD, CMD-TEST `ReviewPacketCommandTests`.

### P5.2 Review prompt, findings file and acknowledgement
- **New** `Tools/.github/prompts/ssisx-review.prompt.md`. It tells the reviewer to read only the packet;
  for each checklist item and hazard, decide OK or Finding; and write `<out>/review/<Package>.review.md`
  (human-readable) plus `<Package>.review.json` in this shape:
  `{ "findings": [ { "id": "R1", "severity": "High|Medium|Low", "file": "...", "evidence": "...", "suggestion": "..." } ] }`.
  Rules in the prompt:
  - **use a different session/model than the one that wrote the fills**;
  - never edit code;
  - High means a likely data difference vs SSIS, a security issue, or a Linux failure.
- `Run-Pipeline.ps1` gains `-RequireReviewAck`. Without the switch it prints the count of High findings
  per package. With it, it exits 5 when a High finding has no entry in
  `<fills>/<Package>/review-ack.json` (`{ "R1": { "decision": "fixed|accepted", "by": "...", "reason": "..." } }`).
- **Verify:** run `Run-Pipeline.ps1` on a folder with a hand-made `review.json` holding one High finding:
  without the switch it exits 0 and prints the count; with the switch and no ack it exits 5; with an ack
  it exits 0.

### P5.3 Go-live checklist
- **New** `Tools/GO-LIVE-CHECKLIST.md`, which a human ticks per package:
  1. Gate 3: the `Validation/` harness run against a corpus captured from the real SSIS package at
     production-like volume. PASS.
  2. The `Run-Benchmark.ps1` equivalent at the client's real row count: duration and peak memory
     recorded, within the OCP limit.
  3. Coverage at least 80% own code (CI green on ubuntu and windows).
  4. The AI review has no unacknowledged High finding.
  5. Secrets live in OCP Secrets; there are no `Password=` literals.
  6. Linux overrides are set (FileSource folders, TimeZoneId, AuthMode).
  7. The transaction mode is deliberate (PerTask = SSIS parity; WholePackage = all-or-nothing). Every
     destination in the README's "Rerun safety" table is Safe, or the package runs WholePackage. A rerun
     after a forced mid-run failure (kill the pod during the largest flow) produces the same final table
     contents as a clean run.
  8. The Lookup strategies have been reviewed against reference-table sizes.

### FINAL [Sonnet]
CMD-WAVE-GATE, then run the P0.1 benchmark set at 1M rows and write `Docs/perf/after-2026-12.md`. Append
a summary to the ledger containing:
- a before/after table (time, peak MB, log MB, per fixture);
- RBC coverage per package;
- the mutation score;
- the Linux job status;
- any STOPs still open.

Then add a short section to `CLAUDE.md` pointing to this plan and the ledger. Do not copy the content.

---

# PART III — Appendices

## Appendix A — Runtime code (Etl.Core)

### A.1 Bounded branch buffers (P1.2)
```csharp
// Abstractions/IConditionalSplitBranch.cs
public interface IConditionalSplitBranch<in TRow>
{
    string Name { get; }
    int BufferedCount { get; }
    void Add(TRow row, in RowContext ctx);
    /// <summary>Writes and CLEARS everything buffered since the last flush.</summary>
    Task<long> FlushAsync(IUnitOfWork uow, CancellationToken ct);
}

// Pipeline/ConditionalSplitBranch.cs
public sealed class ConditionalSplitBranch<TRow, TEntity>(
    string name, IRowTransform<TRow, TEntity> transform, IBulkSink<TEntity> sink) : IConditionalSplitBranch<TRow>
    where TEntity : class
{
    private List<TEntity> _buffer = [];
    public string Name => name;
    public int BufferedCount => _buffer.Count;
    public void Add(TRow row, in RowContext ctx) => _buffer.Add(transform.Map(row, in ctx));
    public async Task<long> FlushAsync(IUnitOfWork uow, CancellationToken ct)
    {
        if (_buffer.Count == 0) return 0;
        var batch = _buffer;
        _buffer = new List<TEntity>(Math.Min(batch.Count, 100_000));
        return await sink.WriteAsync(uow, ToAsyncEnumerable(batch), ct);
    }
    private static async IAsyncEnumerable<TEntity> ToAsyncEnumerable(List<TEntity> items)
    {
        foreach (var item in items) yield return item;
        await Task.CompletedTask;
    }
}

// Pipeline/ConditionalSplitStep.cs: constructor gains `int flushThreshold = 100_000`; the loop becomes:
long written = 0;
await foreach (var row in source.ReadAsync(ct))
{
    var rowCtx = new RowContext(++read, load.StartedAtUtc, source.Name);
    var branch = branches[router.SelectBranch(row, in rowCtx)];
    branch.Add(row, in rowCtx);
    if (branch.BufferedCount >= flushThreshold)
        written += await FlushAsync(branch, uow, ct);
}
// (keep the existing empty-source check; P1.10 changes it)
foreach (var branch in branches) written += await FlushAsync(branch, uow, ct);
// helper in the class:
private async Task<long> FlushAsync(IConditionalSplitBranch<TRow> branch, IUnitOfWork uow, CancellationToken ct)
{
    var n = await branch.FlushAsync(uow, ct);
    if (n > 0) logger.LogInformation("{Step}/{Branch}: {Rows:N0} rows written", name, branch.Name, n);
    return n;
}
// MulticastStep: identical pattern, but Add to every branch and check every branch's count after each row.

// Abstractions/IScdBranch.cs: add `int BufferedCount { get; }`.
// Pipeline/ScdBranch.cs
public int BufferedCount => _commandBuffer.Count + (sink?.BufferedCount ?? 0);
public async Task<long> ExecuteCommandsAsync(IUnitOfWork uow, CancellationToken ct)
{
    if (commandSql is null || _commandBuffer.Count == 0) return 0;
    long affected = 0;
    foreach (var parameters in _commandBuffer) affected += await uow.ExecuteSqlAsync(commandSql, parameters, ct); // P1.4 switches to PrepareAsync
    _commandBuffer.Clear();
    return affected;
}
// SlowlyChangingDimensionStep: constructor gains `int flushThreshold = 100_000`. After Route(...) calls for a row:
//   foreach (var b in branches.All()) if (b.BufferedCount >= flushThreshold) { affected += await b.ExecuteCommandsAsync(uow, ct); written += await b.FlushAsync(uow, ct); }
// After the loop: the existing two loops (commands, then flushes) stay; they now only see the remainders.

// Data/FlatFileBulkSink.cs: add a field and use it
private bool _hasWritten;
// in WriteAsync:
var append = !overwrite || _hasWritten;
await using var stream = await store.OpenWriteAsync(filePath, append, ct);
...
if (!_hasWritten && !string.IsNullOrEmpty(headerLine)) await writer.WriteAsync(headerLine);
...
_hasWritten = true;
```

### A.2 Aggregate accumulators (P1.3)
```csharp
// Data/AggregateAccumulators.cs
using System.Numerics;
namespace Etl.Core.Data;

/// <summary>Incremental equivalents of the LINQ aggregate expressions the generator used to emit over a
/// materialized group. Each type's result equals the LINQ form exactly (pinned by AggregateAccumulatorTests).</summary>
public sealed class CountNonNull { public long Value { get; private set; } public void Add(object? v) { if (v is not null) Value++; } }
public sealed class CountAll { public long Value { get; private set; } public void Add() => Value++; }
public sealed class CountDistinct<T> where T : notnull
{
    private readonly HashSet<T> _seen = new();
    public long Value => _seen.Count;
    public void Add(T? v) { if (v is not null) _seen.Add(v); }
}
public sealed class Sum<T> where T : struct, INumber<T>
{
    public T? Value { get; private set; }
    public void Add(T? v) { if (v is { } x) Value = checked((Value ?? T.Zero) + x); }
}
public sealed class AverageDouble<T> where T : struct, INumber<T>
{
    private double _sum; private long _n;
    public double? Value => _n == 0 ? null : _sum / _n;
    public void Add(T? v) { if (v is { } x) { _sum += double.CreateChecked(x); _n++; } }
}
public sealed class AverageDecimal
{
    private decimal _sum; private long _n;
    public decimal? Value => _n == 0 ? null : _sum / _n;
    public void Add(decimal? v) { if (v is { } x) { _sum += x; _n++; } }
}
public sealed class Min<T> where T : struct, IComparable<T>
{
    public T? Value { get; private set; }
    public void Add(T? v) { if (v is { } x && (Value is null || x.CompareTo(Value.Value) < 0)) Value = x; }
}
public sealed class Max<T> where T : struct, IComparable<T>
{
    public T? Value { get; private set; }
    public void Add(T? v) { if (v is { } x && (Value is null || x.CompareTo(Value.Value) > 0)) Value = x; }
}
public sealed class MinRef<T> where T : class, IComparable<T>   // string Min/Max
{
    public T? Value { get; private set; }
    public void Add(T? v) { if (v is not null && (Value is null || string.CompareOrdinal(v.ToString(), Value.ToString()) < 0)) Value = v; }
}
public sealed class MaxRef<T> where T : class, IComparable<T>
{
    public T? Value { get; private set; }
    public void Add(T? v) { if (v is not null && (Value is null || string.CompareOrdinal(v.ToString(), Value.ToString()) > 0)) Value = v; }
}
```
**Notes for the equivalence test.**
- LINQ `Sum` over `int?` returns `int?` and throws on overflow; the `checked` addition matches. LINQ's
  `All(null) ? null : Sum` returns `null` for an empty or all-null group; `Sum<T>.Value` does the same.
- LINQ `Average(int?)` returns `double?` and ignores nulls, matching `AverageDouble`. `Average(decimal?)`
  returns `decimal?`, matching `AverageDecimal`.
- LINQ `Min`/`Max` on `string` use `Comparer<string>.Default`, which is **culture-aware**, not ordinal.
  If the equivalence test shows a difference for strings, change `MinRef`/`MaxRef` to
  `Comparer<T>.Default.Compare` (pure LINQ parity) and note it in the report; that is not a STOP.

```csharp
// Data/AccumulatingAggregateRowSource.cs
namespace Etl.Core.Data;
public sealed class AccumulatingAggregateRowSource<TSourceRow, TKey, TAcc, TRow>(
    string name, IRowSource<TSourceRow> source, Func<TSourceRow, TKey> keySelector,
    Func<TAcc> seed, Func<TAcc, TSourceRow, TAcc> accumulate, Func<TKey, TAcc, TRow> project,
    IEqualityComparer<TKey>? keyComparer = null) : IRowSource<TRow> where TKey : notnull
{
    public string Name => name;
    public async IAsyncEnumerable<TRow> ReadAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var groups = new Dictionary<TKey, TAcc>(keyComparer ?? EqualityComparer<TKey>.Default);
        var order = new List<TKey>();
        await foreach (var row in source.ReadAsync(ct))
        {
            var key = keySelector(row);
            if (!groups.TryGetValue(key, out var acc)) { acc = seed(); order.Add(key); }
            groups[key] = accumulate(acc, row);
        }
        foreach (var key in order) yield return project(key, groups[key]);
    }
}
```

### A.3 Prepared SQL (P1.4)
```csharp
// Abstractions/IUnitOfWork.cs: add
Task<IPreparedSql> PrepareAsync(string sqlTemplate, int parameterCount, CancellationToken ct);
// new file Abstractions/IPreparedSql.cs
public interface IPreparedSql : IAsyncDisposable { Task<int> ExecuteAsync(object?[] values, CancellationToken ct); }

// Data/UnitOfWork.cs: add
internal static string ToNamedParameters(string template) =>
    System.Text.RegularExpressions.Regex.Replace(template, @"\{(\d+)\}", "@p$1");

public Task<IPreparedSql> PrepareAsync(string sqlTemplate, int parameterCount, CancellationToken ct)
{
    var command = Connection.CreateCommand();
    command.Transaction = Transaction;            // null in PerTask mode (P1.8) is fine
    command.CommandText = ToNamedParameters(sqlTemplate);
    for (var i = 0; i < parameterCount; i++) command.Parameters.Add(new SqlParameter($"@p{i}", DBNull.Value));
    return Task.FromResult<IPreparedSql>(new PreparedSql(command));
}
private sealed class PreparedSql(SqlCommand command) : IPreparedSql
{
    private bool _prepared;
    public async Task<int> ExecuteAsync(object?[] values, CancellationToken ct)
    {
        for (var i = 0; i < values.Length; i++) command.Parameters[i].Value = values[i] ?? DBNull.Value;
        if (!_prepared) { await command.PrepareAsync(ct); _prepared = true; }
        return await command.ExecuteNonQueryAsync(ct);
    }
    public ValueTask DisposeAsync() => command.DisposeAsync();
}
```
`SqlCommand.Prepare` requires each parameter to have an explicit type and size for variable-length types.
Because the values are set before the first prepare, `SqlParameter` infers them from the first value. If
the first execute throws "Prepare requires parameters to have an explicitly set size" or a similar
message, **skip the prepare**: keep the reused command without calling `PrepareAsync`, and record that in
the report. A reused command still avoids EF's per-call overhead. This is the decided fallback, not a STOP.

```csharp
// OleDbCommandStep.RunAsync
await using var prepared = await uow.PrepareAsync(sqlTemplate, CountPlaceholders(sqlTemplate), ct);
await foreach (var row in source.ReadAsync(ct)) { read++; written += await prepared.ExecuteAsync(parameterValues(row), ct); }
// static int CountPlaceholders(string s) => Regex.Matches(s, @"\{(\d+)\}").Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(-1).Max() + 1;
// ScdBranch.ExecuteCommandsAsync: same: prepare once per call, execute per buffered parameter array.
```
**Generated fake (`TestDoublesEmitter`).** Add these string lines to `FakeUnitOfWork`. The fake records
into the same `ExecutedSql` list the existing parameterized overload uses (check its field name next to
`"    public Task<int> ExecuteSqlAsync(string sql, object?[] parameters, CancellationToken ct)"`) so the
existing generated assertions keep working:
```csharp
public Task<IPreparedSql> PrepareAsync(string sqlTemplate, int parameterCount, CancellationToken ct) =>
    Task.FromResult<IPreparedSql>(new FakePreparedSql(this, sqlTemplate));
private sealed class FakePreparedSql(FakeUnitOfWork owner, string sql) : IPreparedSql
{
    public Task<int> ExecuteAsync(object?[] values, CancellationToken ct) => owner.ExecuteSqlAsync(sql, values, ct);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
```

### A.4 Batched error redirect (P1.5)
```csharp
// IUnitOfWork: add
Task SavepointAsync(string name, CancellationToken ct);
Task RollbackToSavepointAsync(string name, CancellationToken ct);
// UnitOfWork
public Task SavepointAsync(string name, CancellationToken ct) { (Transaction ?? throw NoTransaction()).Save(name); return Task.CompletedTask; }
public Task RollbackToSavepointAsync(string name, CancellationToken ct) { (Transaction ?? throw NoTransaction()).Rollback(name); return Task.CompletedTask; }
// Fake: record the calls in a public List<string> SavepointCalls; both no-op.

// RedirectingSqlSink.WriteAsync (constructor gains int chunkSize = 10_000)
public async Task<long> WriteAsync(IUnitOfWork uow, IAsyncEnumerable<TEntity> rows, CancellationToken ct)
{
    var map = EntityTableMap.For(uow.Context, typeof(TEntity));
    var mappings = map.Columns.Select(c => new BulkColumnMapping(c.PropertyName, c.ColumnName)).ToArray();
    var insertSql = BuildInsertSql(map);
    long written = 0; var redirected = 0; var chunkNo = 0;
    List<TErrorEntity>? errorRows = null;
    var chunk = new List<TEntity>(chunkSize);

    async Task FlushChunkAsync()
    {
        if (chunk.Count == 0) return;
        var savepoint = $"redir{++chunkNo}";
        var inTx = uow.HasActiveTransaction;                  // from P1.8; if P1.8 not done yet, use `true`
        if (inTx) await uow.SavepointAsync(savepoint, ct);
        try
        {
            await using var reader = new ObjectDataReader<TEntity>(ToAsync(chunk), map.Columns, ct);
            written += await uow.BulkInsertAsync(map.QuotedName, reader, mappings, bulkOptions, ct);
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            if (inTx) await uow.RollbackToSavepointAsync(savepoint, ct);
            await using var prepared = await uow.PrepareAsync(insertSql, map.Columns.Count, ct);
            foreach (var entity in chunk)
            {
                try { written += await prepared.ExecuteAsync(map.Columns.Select(c => c.GetValue(entity)).ToArray(), ct); }
                catch (DbException rowEx)
                {
                    if (++redirected <= 10) logger.LogWarning(rowEx, "{Table}: row redirected ({Message})", map.Table, rowEx.Message);
                    (errorRows ??= []).Add(mapToError(entity, rowEx));
                }
            }
        }
        chunk.Clear();
    }

    await foreach (var entity in rows.WithCancellation(ct))
    {
        chunk.Add(entity);
        if (chunk.Count >= chunkSize) await FlushChunkAsync();
    }
    await FlushChunkAsync();
    if (errorRows is { Count: > 0 }) await errorSink.WriteAsync(uow, ToAsyncEnumerable(errorRows), ct);
    logger.LogInformation("{Table}: {Rows:N0} row(s) written, {Errors:N0} redirected", map.Table, written, redirected);
    return written;
}
```
`bulkOptions` is a new constructor parameter, `IOptions<BulkCopyOptions> bulkOptions`. The emitter
passes `Destination("<name>")` (P2.1); until then it passes `Opt<BulkCopyOptions>()`. Update the
emitter's `new RedirectingSqlSink<` construction (`Select-String -Path PackageClassEmitter.cs -Pattern 'RedirectingSqlSink'`)
in this same chunk. **Golden:** none (no PoC redirect).

One issue to handle in the chunk: `ObjectDataReader` needs an `IAsyncEnumerable` over the list, so add
`private static async IAsyncEnumerable<TEntity> ToAsync(List<TEntity> l) { foreach (var x in l) yield return x; await Task.CompletedTask; }`.

### A.5 Flat-file sink and CSV width checks (P1.6)
```csharp
// FlatFileBulkSink: constructor gains `int codePage = 65001, bool unicode = false`
private static readonly Dictionary<(Type, string), Func<object, object?>> Getters = new();
private static Func<object, object?> Getter(Type t, string property)
{
    lock (Getters)
    {
        if (Getters.TryGetValue((t, property), out var g)) return g;
        var pi = t.GetProperty(property, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{t.Name} has no public property '{property}'");
        var p = Expression.Parameter(typeof(object));
        g = Expression.Lambda<Func<object, object?>>(Expression.Convert(Expression.Property(Expression.Convert(p, t), pi), typeof(object)), p).Compile();
        Getters[(t, property)] = g; return g;
    }
}
// WriteAsync body:
var getters = columns.Select(c => (Format: c, Get: Getter(typeof(TEntity), c.PropertyName))).ToArray();
CodePageSupport.EnsureRegistered();
Encoding encoding = unicode ? new UnicodeEncoding(bigEndian: false, byteOrderMark: !_hasWritten) // BOM only on first write
                            : codePage == 65001 ? new UTF8Encoding(false) : Encoding.GetEncoding(codePage);
await using var stream = await store.OpenWriteAsync(filePath, append, ct);
await using var writer = new StreamWriter(stream, encoding, bufferSize: 1 << 16);
var line = new StringBuilder(256);
await foreach (var row in rows.WithCancellation(ct))
{
    line.Clear();
    foreach (var (format, get) in getters)
    {
        var raw = get(row!)?.ToString() ?? "";
        line.Append(format.FixedWidth is { } w ? (raw.Length >= w ? raw[..w] : raw.PadRight(w)) : raw);
        line.Append(format.Delimiter);
    }
    writer.Write(line);          // synchronous into the 64 KB buffer; the stream flushes asynchronously below
    written++;
}
await writer.FlushAsync(ct);
```
`CodePageSupport` is `internal` in `Etl.Core.Csv`, in the same assembly, so it is accessible. In
`CsvRowSource`, replace `(PropertyInfo Property, int MaxWidth)[]` with `(string Name, Func<TRow, string?> Get, int MaxWidth)[]`,
built with the same expression-compile pattern over `typeof(TRow)`. The `EnforceWidths` loop calls `Get(row)`.

### A.6 PerTask transaction mode (P1.8)
```csharp
// IUnitOfWork: add
bool HasActiveTransaction { get; }
// UnitOfWork
public bool HasActiveTransaction => _tx is not null;
internal static (SqlBulkCopyOptions Extra, bool PassTransaction) ResolveTransactionForBulk(bool hasTx, int batchSize) =>
    hasTx ? (SqlBulkCopyOptions.Default, true)
          : (batchSize > 0 ? SqlBulkCopyOptions.UseInternalTransaction : SqlBulkCopyOptions.Default, false);
// BulkInsertAsync: replace the "requires an active UnitOfWork transaction" throw with
var (extra, passTx) = ResolveTransactionForBulk(Transaction is not null, options.BatchSize);
var bulkOptions = ToSqlBulkCopyOptions(options) | extra;   // ToSqlBulkCopyOptions from P1.1
if (Connection.State != ConnectionState.Open) await Connection.OpenAsync(ct);   // no BeginAsync opened it in PerTask mode
await using var bulk = bulkCopyFactory.Create(Connection, bulkOptions, passTx ? Transaction! : null!);
// ExecuteSqlAsync: EF's ExecuteSqlRawAsync already works without a transaction (autocommit). No change.
// ExecuteSqlWithoutTransactionAsync: unchanged.
// GetBindTokenAsync: unchanged (throws if called without a tx; the emitter never calls it in PerTask mode).
// ISqlBulkCopyFactory.Create: the transaction parameter becomes `SqlTransaction? transaction` (SqlBulkCopy accepts null).

// Data/SqlRowSource.cs
public enum ReadIsolation { ReadUncommitted, ReadCommitted }
// constructor: add `ReadIsolation isolation = ReadIsolation.ReadUncommitted` as the LAST optional parameter
// unbound branch:
isolationCommand.CommandText = isolation == ReadIsolation.ReadCommitted
    ? "SET TRANSACTION ISOLATION LEVEL READ COMMITTED;" : "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;";
```
**Fake (`TestDoublesEmitter`).** Add `public bool HasActiveTransaction => BeginCalled && !CommitCalled && !RollbackCalled;`.
Its `BulkInsertAsync` must no longer throw when `!BeginCalled`; check the generated fake's body for such
a throw and remove it.

## Appendix B — Target generated shapes

### B.1 Package class: before vs after (domain naming, Waves 2, U and 3)
```csharp
/// <summary>Loads validated customers, split into valid and invalid sets, into dbo.CustomerEnriched.</summary>
[SsisComponent("DFT_DerivedAndSplit", "Pipeline")]
internal async Task LoadEnrichedCustomers(IUnitOfWork uow, CancellationToken ct)
{
    var step = new ConditionalSplitStep<CustomerCsvRow>(
        "DFT_DerivedAndSplit",
        ReadCustomers(),
        new ValidityRouter(),
        [
            new ConditionalSplitBranch<CustomerCsvRow, CustomerEnriched>("Valid", new ValidCustomerEnrichedTransform(), WriteCustomerEnriched()),
            new ConditionalSplitBranch<CustomerCsvRow, CustomerEnriched>("Invalid", new InvalidCustomerEnrichedTransform(), WriteCustomerEnriched()),
        ],
        Log<ConditionalSplitStep<CustomerCsvRow>>(),
        flushThreshold: Pipeline().BranchFlushRows);
    _results.Add(await step.RunAsync(uow, _load, ct));
}

[SsisComponent("FF_SRC_Customers", "FlatFileSource")]
internal IRowSource<CustomerCsvRow> ReadCustomers() => ReadCustomersFakeOverride?.Invoke()
    ?? new CsvRowSource<CustomerCsvRow>("FF_SRC_Customers", new CsvSourceOptions { FilePath = File("Customers") }, new CustomerCsvRowMap(), Files());

[SsisComponent("OLEDST_CustomerEnriched", "OLEDBDestination")]
internal IBulkSink<CustomerEnriched> WriteCustomerEnriched() =>
    new SqlBulkSink<CustomerEnriched>(Destination("OLEDST_CustomerEnriched"), Log<SqlBulkSink<CustomerEnriched>>());
```
(Wrapping the source in `ReadCustomersFakeOverride?.Invoke() ?? …` is optional styling. Keep the existing
`if (fake) return fake();` form if that is simpler to emit.)

### B.2 Aggregate accumulator (P2.3)
```csharp
namespace Package_Transforms.Mapping;

/// <summary>Running totals for SSIS Aggregate 'AGG_ByRegion' (GROUP BY Region).</summary>
[SsisComponent("AGG_ByRegion", "Aggregate")]
internal sealed class RegionSummaryAccumulator
{
    private readonly CountNonNull _customerCount = new();     // AggregationType 1 over CustomerID

    public void Add(RegionSourceCsvRow row) => _customerCount.Add(row.CustomerID);

    public RegionSummaryAggregateRow ToRow(string region) => new()
    {
        Region = region,
        CustomerCount = checked((int)_customerCount.Value),   // cast to the output property's CLR type
    };
}
```
Cast rules: for a Count output, `checked((<outType>)x.Value)` when the output type isn't `long`. For
Sum/Min/Max, `.Value` already has the right nullable type. For Average, `.Value` is `double?`/`decimal?`;
cast it to the output type if that differs.

## Appendix C — Starter test templates (Wave U)

### C.1 General shape
```csharp
using Xunit;
namespace <Package>.Tests;

public sealed class <UnitName>Tests
{
    [Fact]
    public void <Member>_<Scenario>() { /* arrange literal row, act on the unit, assert literal */ }
}
```
Rules:
- no `PackageHarness` unless the unit is a package method (sources and sinks);
- literal expected values computed at generate time (oracle or measured semantics);
- one behaviour per `[Fact]`.

### C.2 Destination
```csharp
[Fact]
public void WriteCustomerEnriched_UsesTheDtsxFastLoadSettings()
{
    var package = new PackageHarness().CreatePackage();
    var options = package.Destination("OLEDST_CustomerEnriched").Value;
    Assert.True(options.UseTableLock);
    Assert.True(options.CheckConstraints);
    Assert.Equal(0, options.BatchSize);
}
```
`CreatePackage` is whatever the existing generated harness exposes for constructing the package; look at
`DFT_LoadEmployeesStepDataFlowTests.cs.txt` for the exact call.

### C.3 Data Conversion
```csharp
[Theory]
[InlineData("123", 123)]
[InlineData("  45 ", 45)]
public void CustomerID_i4_ParsesValidText(string input, int expected) =>
    Assert.Equal(expected, DCONV_Types.CustomerID_i4(new CustomerCsvRow { CustomerID = input }));
[Fact] public void CustomerID_i4_InvalidTextIsNull() => Assert.Null(DCONV_Types.CustomerID_i4(new CustomerCsvRow { CustomerID = "abc" }));
[Fact] public void CustomerID_i4_NullIsNull() => Assert.Null(DCONV_Types.CustomerID_i4(new CustomerCsvRow { CustomerID = null }));
```

### C.4 Aggregate accumulator
```csharp
[Fact]
public void ToRow_CountsNonNullCustomers()
{
    var acc = new RegionSummaryAccumulator();
    acc.Add(new RegionSourceCsvRow { CustomerID = 1 });
    acc.Add(new RegionSourceCsvRow { CustomerID = null });
    var row = acc.ToRow("East");
    Assert.Equal("East", row.Region);
    Assert.Equal(1, row.CustomerCount);
}
```

### C.5 Lookup unit
```csharp
[Fact]
public void Match_ReturnsTheReferenceRow_ForAnExactKey()
{
    var cache = new DictionaryLookupCache<string, LKP_CountryCache.ReferenceRow>(new() { ["Canada"] = new() { CountryName = "Canada", Region = "North America" } });
    var lookup = new LKP_Country(cache);
    Assert.Equal("North America", lookup.Match(new CustomerCsvRow { Country = "Canada" }).Region);
}
[Fact] public void IsMatch_IsCaseSensitive() { /* "canada" -> false */ }
[Fact] public void Match_ThrowsOnMiss() { /* Assert.Throws<KeyNotFoundException> */ }
```

## Appendix D — Ledger (`Docs/Emitter-Improvement-Progress.md`)
```markdown
# Emitter improvement — progress ledger
Baseline (P0): suite <pass/fail>; RBC own-code % : Package _, Advanced _, Exports _, Legacy _, Transforms _; mutation _/18
| Chunk | Status | Commit | Verify summary | Notes / STOP text |
|---|---|---|---|---|
```

## Appendix E — Lookup strategy (D5), in full

### E.1 Why not one SELECT per row, and why not always load everything
| Strategy | When chosen | Memory | Round trips per 20M rows | Semantics |
|---|---|---|---|---|
| FullCache | CacheType 0 and the estimate is at or under `MaxCacheMegabytes` | O(reference) | 1 | exact (ordinal) |
| KeySet | CacheType 0, **no columns copied** (pure validity check, e.g. "does this bank account exist?"), and the estimate is at or under the limit | O(keys) | 1 | exact |
| Batched | the estimate is over the limit, OR CacheType 1 or 2 | O(batch) | rows ÷ BatchSize (≈2,000) | CacheType 0: exact via an ordinal recheck. CacheType 1/2: SQL collation, which is what SSIS itself did. |
| Per-row SELECT | **never automatic** | O(1) | 20M (≈1.5–5.5 h) | only if a human forces `Strategy=PerRow` (not built; listed for completeness) |
| Push-down join | **never automatic** | none | 0 | rewrites the author's SQL, so a human-confirmed Tier-1 decision only (future) |

A 20M-row bank-account reference table with 12-character keys is about 20M × (48 + 2×12 + 26) ≈ 1.9 GB.
That exceeds the 1,024 MB default, so `Auto` picks Batched.

### E.2 Runtime types (P1.9)
```csharp
// Data/ILookupCache.cs
public interface ILookupCache<TKey, TValue> where TKey : notnull
{
    TValue this[TKey key] { get; }               // KeyNotFoundException on miss (fail-on-no-match parity)
    bool ContainsKey(TKey key);
    bool TryGetValue(TKey key, out TValue value);
}
// Data/DictionaryLookupCache.cs
public sealed class DictionaryLookupCache<TKey, TValue>(Dictionary<TKey, TValue> inner) : ILookupCache<TKey, TValue> where TKey : notnull
{
    public TValue this[TKey key] => inner[key];
    public bool ContainsKey(TKey key) => inner.ContainsKey(key);
    public bool TryGetValue(TKey key, out TValue value) => inner.TryGetValue(key, out value!);
    public int Count => inner.Count;
}
// Data/KeySetLookup.cs
public sealed class KeySetLookup<TKey, TValue>(HashSet<TKey> keys) : ILookupCache<TKey, TValue> where TKey : notnull
{
    public TValue this[TKey key] => keys.Contains(key) ? default! : throw new KeyNotFoundException($"Lookup key '{key}' not found.");
    public bool ContainsKey(TKey key) => keys.Contains(key);
    public bool TryGetValue(TKey key, out TValue value) { value = default!; return keys.Contains(key); }
}
// Data/BatchedLookupPrefetchSource.cs
/// Reads `batchSize` rows, fetches the reference rows for their distinct keys in ONE query, publishes them
/// into the shared cache, then yields those rows. Downstream (filter/transform) reads the same cache object.
public sealed class BatchedLookupCache<TKey, TValue> : ILookupCache<TKey, TValue> where TKey : notnull
{
    private Dictionary<TKey, TValue> _current = new();
    internal void Publish(Dictionary<TKey, TValue> batch) => _current = batch;
    public TValue this[TKey key] => _current[key];
    public bool ContainsKey(TKey key) => _current.ContainsKey(key);
    public bool TryGetValue(TKey key, out TValue value) => _current.TryGetValue(key, out value!);
}
public sealed class BatchedLookupPrefetchSource<TRow, TKey, TValue>(
    string name, IRowSource<TRow> inner, Func<TRow, TKey?> incomingKey,
    Func<IReadOnlyCollection<TKey>, CancellationToken, Task<IReadOnlyList<(TKey Key, TValue Value)>>> fetch,
    BatchedLookupCache<TKey, TValue> cache, int batchSize) : IRowSource<TRow> where TKey : notnull
{
    public string Name => name;
    public async IAsyncEnumerable<TRow> ReadAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new List<TRow>(batchSize);
        await foreach (var row in inner.ReadAsync(ct))
        {
            buffer.Add(row);
            if (buffer.Count < batchSize) continue;
            await PublishAsync(buffer, ct);
            foreach (var r in buffer) yield return r;
            buffer.Clear();
        }
        if (buffer.Count > 0) { await PublishAsync(buffer, ct); foreach (var r in buffer) yield return r; }
    }
    private async Task PublishAsync(List<TRow> rows, CancellationToken ct)
    {
        var keys = rows.Select(incomingKey).Where(k => k is not null).Select(k => k!).Distinct().ToList();
        var dict = new Dictionary<TKey, TValue>();
        if (keys.Count > 0) foreach (var (k, v) in await fetch(keys, ct)) dict.TryAdd(k, v);   // first duplicate wins (measured)
        cache.Publish(dict);
    }
}
```
`ordinalRecheck` is decided by **which key the fetch returns**. For CacheType 0, `fetch` returns the
**reference row's own key** (`r.[RefKey]`), so an over-match such as "canada" is published under
"canada" and incoming "Canada" misses: ordinal semantics. For CacheType 1/2, `fetch` returns the
**incoming key** (`k.k` from OPENJSON), so the SQL collation decides. The emitter picks the query per
the E.3 templates. That is the whole mechanism; there is no separate flag.

```csharp
// Data/LookupStrategy.cs
public enum LookupStrategy { Auto, FullCache, KeySet, Batched }
public sealed class LookupOptions { public string Strategy { get; init; } = "Auto"; public int BatchSize { get; init; } = 10_000; public int MaxCacheMegabytes { get; init; } = 1024; }
public static class LookupStrategySelector
{
    public static LookupStrategy Choose(int cacheTypeRaw, double estimatedMegabytes, LookupOptions options, bool copiesNothing, bool batchedSupported)
    {
        if (Enum.TryParse<LookupStrategy>(options.Strategy, ignoreCase: true, out var forced) && forced != LookupStrategy.Auto)
            return forced == LookupStrategy.Batched && !batchedSupported
                ? throw new InvalidOperationException("Strategy=Batched is not supported for this Lookup (composite or unsupported key type).")
                : forced;
        if ((cacheTypeRaw is 1 or 2 || estimatedMegabytes > options.MaxCacheMegabytes) && batchedSupported) return LookupStrategy.Batched;
        return copiesNothing ? LookupStrategy.KeySet : LookupStrategy.FullCache;
    }
    public static async Task<long> CountAsync(string connectionString, string lookupQuery, CancellationToken ct)
    {
        await using var c = new SqlConnection(connectionString); await c.OpenAsync(ct);
        await using var cmd = c.CreateCommand(); cmd.CommandText = $"SELECT COUNT_BIG(*) FROM ({lookupQuery}) AS q";
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }
}
```
If `estimatedMegabytes > MaxCacheMegabytes` and Batched is not supported, choose FullCache anyway and
**log a warning** (the emitter emits the log call).

### E.3 Query templates (built by the generated `{Cache}.BatchQuery`)
```sql
-- CacheType 0 (ordinal recheck: key = reference key)
SELECT r.* FROM (<Lookup SqlCommand verbatim>) AS r
WHERE r.[<RefKeyColumn>] IN (SELECT k FROM OPENJSON(@keys) WITH (k <sqlType> '$'));
-- CacheType 1/2 (SQL semantics: key = incoming key)
SELECT k.k AS __incoming_key, r.* FROM OPENJSON(@keys) WITH (k <sqlType> '$') AS k
JOIN (<Lookup SqlCommand verbatim>) AS r ON r.[<RefKeyColumn>] = k.k;
```
`@keys` is a `nvarchar(max)` JSON array built with `System.Text.Json.JsonSerializer.Serialize(keys)`.

The `<sqlType>` map:

| CLR type | SQL type |
|---|---|
| int | int |
| long | bigint |
| short | smallint |
| string | nvarchar(4000) |
| Guid | uniqueidentifier |
| DateTime | datetime2 |
| bool | bit |
| decimal | decimal(38,10) |

Any other type is not batch-supported. The fetch delegate opens its own `SqlConnection`
(READ COMMITTED) and reads `ReferenceRow`s with the same ordinal reader the full loader uses. For
CacheType 1/2, it reads `__incoming_key` as ordinal 0 and shifts the rest by one.

### E.4 Generated wiring
```csharp
// RunAsync (replaces the single LoadAsync line):
var lkpCountryOptions = Config().GetSection("Lookups:LKP_Country").Get<LookupOptions>() ?? new LookupOptions();
var lkpCountryRows = await LookupStrategySelector.CountAsync(SqlConnectionStringFactory.Build(Db()), LKP_CountryCache.Query, ct);
var lkpCountryStrategy = LookupStrategySelector.Choose(0, lkpCountryRows * LKP_CountryCache.EstimatedBytesPerRow / 1048576.0,
    lkpCountryOptions, copiesNothing: false, batchedSupported: true);
logger.LogInformation("LKP_Country: {Strategy} ({Rows:N0} reference rows)", lkpCountryStrategy, lkpCountryRows);
_countryLookup = _countryLookupFakeOverride?.Invoke() ?? lkpCountryStrategy switch
{
    LookupStrategy.Batched => new BatchedLookupCache<string, LKP_CountryCache.ReferenceRow>(),
    _ => new DictionaryLookupCache<string, LKP_CountryCache.ReferenceRow>(
            await LKP_CountryCache.LoadAsync<string>(SqlConnectionStringFactory.Build(Db()), r => r.CountryName, ct)),
};
// Source method of the flow: when _countryLookup is BatchedLookupCache b, wrap:
//   source = new BatchedLookupPrefetchSource<Row, string, LKP_CountryCache.ReferenceRow>("LKP_Country", source, r => r.Country,
//       (keys, c) => LKP_CountryCache.FetchAsync(SqlConnectionStringFactory.Build(Db()), keys, c), b, lkpCountryOptions.BatchSize);
// before any FilteringRowSource / AccumulatingAggregateRowSource.
```
Skip `CountAsync` (and use the configured strategy directly) when the option is not `Auto`. The emitter
generates `LKP_CountryCache.Query` (a const holding the SqlCommand) and `FetchAsync` (E.3) next to
`LoadAsync`.

## Appendix F — Naming rules (P3.1)

### F.1 Prefix stripping
Strip one leading prefix, case-insensitive, when it is followed by `_` or `-`:
`FF_SRC, FFSRC, FF_DST, FFDST, OLESRC, OLE_SRC, OLEDST, OLE_DST, ADO_SRC, ADO_DST, EXCEL_SRC, XML_SRC, DFT, DER, DCONV, DC, CSPLIT, CS, LKP, AGG, MRG, MJ, MCAST, UNION, UA, SORT, SCR, SQL, EST, FST, SEQ, FEL, FLC, EXPR, CNT, RC, SCD, OLECMD`.
Match the longest prefix first (`FF_SRC` before `FF`). Then PascalCase the remainder: split on `_`, `-`,
space and camel boundaries, and capitalise each part (`CustomerID` stays `CustomerID`).

### F.2 Role-specific names
| Role | Rule | Example |
|---|---|---|
| Source method | `Read` + Noun | `FF_SRC_Customers` → `ReadCustomers` |
| Destination method | `Write` + Entity | `OLEDST_CustomerEnriched` → `WriteCustomerEnriched` |
| Task method | the stripped name; prefix a verb only for SQL tasks: `Run`+name | `SQL_TruncateEnriched` → `TruncateEnriched`; `DFT_DerivedAndSplit` → `DerivedAndSplit` |
| Row type | Singular(noun of source file stem or table) + `CsvRow`/`SqlRow`/`ExcelRow`/`XmlRow` | `Customers.csv` → `CustomerCsvRow`; `dbo.StagingCustomers` → `StagingCustomerSqlRow` |
| Split branch transform | OutputName + Entity + `Transform` | `Valid` + `CustomerEnriched` → `ValidCustomerEnrichedTransform` |
| Router | stripped split name + `Router` | `CSPLIT_Validity` → `ValidityRouter` |
| Lookup cache class | stripped + `Lookup` | `LKP_Country` → `CountryLookup` |
| Lookup field | `_` + camel(stripped) + `Lookup` | `_countryLookup` |
| Unit classes (Wave U) | stripped + role suffix | `DCONV_Types` → `TypesConversion`, `AGG_ByRegion` → `ByRegionAccumulator`, `SORT_Canada` → `CanadaSortOrder` |
| Config file key | stripped source name | `FF_SRC_Customers` → `Customers` |

The source-file noun comes from the connection manager's file name without its extension (for
`FF_SRC_*`) or the table name without its schema (for SQL). When the stripped component name is an SSIS
default ("OLE DB Source", "Flat File Source", "OLE DB Destination") or empty, use that noun.

### F.3 Singularization and collisions
- Singular: `ies`→`y` (`Countries`→`Country`); `sses`→`ss`; `xes`→`x`; a trailing `s` is dropped when
  the word doesn't end in `ss`, `us` or `is`; otherwise unchanged.
- Collisions, resolved within one identifier namespace per kind (types; members of the package class):
  1. if two different components produce the same name, append a qualifier from the owning Data Flow
     Task's stripped name (`CustomerCsvRow` → `DerivedAndSplitCustomerCsvRow`);
  2. if that still collides, append `2`, `3`, … in RefId order.
- Every result goes through `PackageGenerator.SanitizeIdentifier` (keywords become `@kw`) and is
  memoized by RefId.

### F.4 Required test cases (`NamingServiceTests`, input → output)
1. `FF_SRC_Customers` (source, file `Customers.csv`) → `ReadCustomers`, row type `CustomerCsvRow`
2. `FF_SRC_Customers4` (file `Customers.csv`, colliding with #1 in another DFT, `DFT_MergeSortedBranches`) → row type `MergeSortedBranchesCustomerCsvRow`
3. `OLEDST_CustomerEnriched` → `WriteCustomerEnriched`
4. `CSPLIT_Validity` → `ValidityRouter`
5. `CSPLIT_Validity` + output `Valid` + entity `CustomerEnriched` → `ValidCustomerEnrichedTransform`
6. `LKP_Country` → class `CountryLookup`, field `_countryLookup`
7. `AGG_ByRegion` → `ByRegionAccumulator`
8. `DCONV_Types` → `TypesConversion`
9. `SORT_Canada` → `CanadaSortOrder`
10. `MRG_CustomerContacts` → `CustomerContacts` (mapper `CustomerContactsMapper`)
11. `SQL_TruncateEnriched` → `TruncateEnriched`
12. `DFT_LookupAndAggregate` → `LookupAndAggregate`
13. `OLE DB Source` (default name, table `dbo.Orders`) → `ReadOrders`, `OrderSqlRow`
14. `Flat File Source` (default name, file `sales-jan.csv`) → `ReadSalesJan`, `SalesJanCsvRow`
15. `ff_src_customers` (lowercase) → `ReadCustomers`
16. `FF-SRC-Customers` (hyphens) → `ReadCustomers`
17. `SCR_CleanseCustomerRow` → `CleanseCustomerRow`
18. `SEQ_Prepare` → `Prepare`
19. `FST_ArchiveWorkbook` → `ArchiveWorkbook`
20. `class` (as a stripped name) → `@class`
21. `1stLoad` → `_1stLoad` (SanitizeIdentifier's leading-digit rule; check its actual output and use that)
22. `Countries` → singular `Country`
23. `Addresses` → `Address`
24. `Status` → `Status` (ends in `us`)
25. `Analysis` → `Analysis` (ends in `is`)
26. `Glass` → `Glass`
27. `Boxes` → `Box`
28. `dbo.StagingCustomers` → `StagingCustomer`
29. `[dbo].[Customer Export Log]` → `CustomerExportLog`
30. `Customer Export Log.csv` → `CustomerExportLog`
31. Two components both stripping to `Customers` in the same DFT with different RefIds → `Customers`, `Customers2` (RefId order)
32. `LKP_CountryCache` (already ends in `Cache`) → class `CountryCacheLookup`; do not strip the inner word
33. `DER_TagValid` → `TagValid`
34. `MCAST_Matched` → `Matched`
35. `RC_UnmatchedRows` → `UnmatchedRows`
36. `OLECMD_SetFlag` → `SetFlag` (unit class `SetFlagCommand`)
37. `SCD_DimCustomer` → `DimCustomer` (unit class `DimCustomerScd`)
38. `UNION_Recombine` → `Recombine`
39. `EXCEL_SRC_Drip` (sheet `DripEligibility$`) → `ReadDrip`, row type `DripEligibilityExcelRow`
40. `XML_SRC_Orders` (file `orders.xml`) → `ReadOrders`, `OrderXmlRow`

### F.5 Expected domain names for the P3.2–P3.5 tests
- `SyntheticConditionalSplitRemerge`: router `AmountRouter`; transforms `HighSyntheticRemergeTargetTransform` and `LowSyntheticRemergeTargetTransform`; source method `Read<noun from the fixture's SqlCommand table>`.
- `SyntheticLookupThenAggregate`: field `_<camel>Lookup`; accumulator `<Stripped>Accumulator`.

The exact strings depend on the fixture's component names: **read them from the fixture's README
"Data flow detail" table, apply F.1–F.3, and assert the result.** This is a mechanical application of the
rules, not a design choice.

### F.6 Rules for identifiers F.1–F.5 did not cover (P3.9a)
Conservative: each rule reuses F.1's `Stripped` name and adds one role suffix. Nothing here changes an F.1–F.5
result. `NamingService` implements every rule (`DerivationClass`, `MergeJoinRow`, `LookupUnit`, `FlatFileRecord`,
`BranchOutputTransform`, `SamplingRouterName`, and the batch `ResolveUnitNames`).

| Kind | Rule | Example |
|---|---|---|
| F.6.1 Derived Column static holder class (`DER_*`) | `Stripped` + `Derivation` | `DER_Enrich` → `EnrichDerivation` |
| F.6.2 Merge Join row type (mapper keeps F.4 #10) | `Stripped` + `Row` | `MRG_CustomerContacts` → `CustomerContactsRow`, mapper `CustomerContactsMapper` |
| F.6.3 Lookup unit class (cache class keeps F.2) | `Stripped` + `LookupUnit`; cache class = F.2 `Stripped` + `Lookup` | `LKP_Country` → unit `CountryLookupUnit`, cache `CountryLookup` |
| F.6.4 Flat-file destination entity (its `{Entity}Transform` follows) | `Stripped(DataFlowTask)` + `Record` | `DFT_ExportCustomers` → `ExportCustomersRecord` |
| F.6.5 Multicast branch transform | `Stripped(Multicast)` + `Pascal(OutputName)` + `Transform` | `MCAST_FixedRows`, output `Output 1` → `FixedRowsOutput1Transform` |
| F.6.6 SCD branch transform | `Stripped(SCD)` + `Pascal(OutputName)` + `Transform` | `SCD_DimCustomer`, output `Changing Attribute Updates` → `DimCustomerChangingAttributeUpdatesTransform` |
| F.6.7 PctSampling router | `Stripped` + `Router` | `PCT_Sample` → `PCTSampleRouter`. `PCT` and `MC` are NOT in the F.1 prefix list, so they survive stripping (`MC_Fanout` → `MCFanout...`). Extending F.1 is a separate decision. |
| F.6.8 Collisions (batch) | F.3 applied by `ResolveUnitNames`: lowest RefId keeps the name; others take their Data Flow qualifier, then `2`, `3`, ... | ordinal RefId order, so the result is independent of input order |

Scope of P3.9a: the static helpers and `ResolveUnitNames` are implemented and unit-tested. Call sites under
`--naming domain`: F.6.1 and F.6.2 (holder names via `ComponentHolderRegistry.Naming`; F.6.2 at the Merge Join
generator), F.6.3 (Lookup unit classes, both Lookup flows), F.6.4 (flat-file entity, both sites), F.6.5 (Multicast),
F.6.6 (SCD branch transforms), F.6.7 (PctSampling router). `component-map.md` maps the F.6.3 Lookup unit and the
F.6.7 PctSampling router (domain only; ssis mode unchanged). Not yet done: `ResolveUnitNames` is not threaded into
the per-package generation sites. Each site uses its single-name helper plus the existing emitter-level
`Reserve`/`ReserveName`, so a cross-DFT collision of two new names in one package is still open.
