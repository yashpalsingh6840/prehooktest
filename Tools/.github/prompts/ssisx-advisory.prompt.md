---
mode: agent
description: AI Advisory for ssisx-generated code. Phase "plan" writes PLAN.md + plan.json and stops; phase "implement" applies only human-approved chunks, one per message.
---

# ssisx: AI advisory (plan, then implement approved chunks)

- **Package:** `${input:package:Package name, or leave blank for every package}`
- **Phase:** `${input:phase:plan or implement}`

`<gen>` below is the `--out` folder for the generated output (the workspace's `gen` folder).
Everything the advisory flow reads and writes is under `<gen>/advisory/`.

## Ground rules (both phases)

- Scope: if a package is given, touch ONLY that package's context, findings and chunks. Never
  change another package's chunks, PLAN.md section or files.
- **Never edit only `<gen>/generate/` to fix something.** That tree is regenerated from scratch,
  so the change would vanish. Every fix to generated code goes through the emitter
  (`Tools/SsisExtractor/src/Ssis.Extract.Codegen`), `appsettings.json`, a fill under the
  workspace's fills folder, or `Tools/Etl.Core`.
- Do not commit anything. Leave changes for the human to review.
- **Run logging:** if the instructions you were given contain a "Run logging" section, follow it.
  Append one JSON line per phase or chunk to the ledger file named there (`advisory/runs/<runId>/ledger.jsonl`).
  Record only what you actually observed; put tokens in the `tokens` field only if a tool reported them.
- **Economical reading:** open only the files named below. Open anything else only if you state
  why in PLAN.md.

## Phase `plan` -- write the plan, then STOP

1. Read `<gen>/advisory/context/<package>.md` (or every `context/*.md` plus `PORTFOLIO.md` when
   no package is given) and the findings in `<gen>/advisory/findings.json` whose `package`
   matches.
2. Group the findings into small, independent chunks. Each chunk must build and test on its own.
   For each chunk choose:
   - `home`: `emitter` (generator code), `appsettings`, `fill` (under the fills folder) or
     `etl-core` (the shared runtime library).
   - `model`: `haiku` for mechanical single-file edits; `sonnet` for emitter changes or anything
     spanning several files; semantic changes (transactions, concurrency, data loss) also use `sonnet`.
     Such a chunk also gets `needsDecision: true`.
   <!-- Benchmark requirement parked for now; restore when benchmarks join the advisory flow:
   - Perf findings need a verification method (a benchmark re-run with before/after numbers, or a
     no-output-diff check against golden files). A perf claim with no verification is rejected. -->
   - Perf findings need a verification method (a no-output-diff check against golden files, or the
     package's existing tests passing). Do not require a benchmark run; gains are estimates only.
   - Set `behaviourPreserving: false` only for an intentional behaviour change, and then
     `needsDecision` must be `true`.
3. Write `<gen>/advisory/PLAN.md` (for the human: each chunk and why) and
   `<gen>/advisory/plan.json`. Every new chunk starts with `"status": "pending"`. When scoped,
   append the chunks for this package and replace only that package's existing chunks.
   Copy `inputHash` from `findings.json`.

   The shape, in short (one example chunk; the full field list is the server's advisory schema):

   ```json
   { "generatedAt": "<ISO time>", "inputHash": "<from findings.json>",
     "chunks": [ { "id": "C1", "title": "...", "package": "Package_A", "category": "perf",
                   "severity": "info", "risk": "low", "behaviourPreserving": true,
                   "needsDecision": false, "home": "emitter", "model": "sonnet",
                   "files": [], "instruction": "...", "verification": "...", "status": "pending" } ] }
   ```

4. Report the chunk count by category and model, and any findings you left out with the reason.
   **Then stop.** Do not implement anything in this phase. A human sets chunk statuses to
   `approved` in `plan.json`, or uses the advisory popup.

## Phase `implement` -- approved chunks only, one at a time

1. Read `<gen>/advisory/plan.json` and select the chunks whose `status` is `approved` (and whose
   `package` matches, when a package is given). If none, say so and stop.
2. **This chat cannot spawn agents, so process ONE chunk per chat message.** For the chunk you
   take now:
   - Tell the user which model to select in the Copilot model picker: for `haiku` a small, fast
     model; for `sonnet` a mid-tier model.
   - Edit only the files the chunk lists, plus any file you justify. Respect its `home`.
   - Build the solution (`dotnet build`), then run the tests the chunk names (or its
     verification). For perf chunks, record the before and after numbers.
   - Set the chunk's `status` in `plan.json` to `applied` on success, or `failed` on failure, and
     write the reason into PLAN.md.
3. **Then STOP** and wait for the user to reply `next`. Do not start the next chunk in the same
   message.
4. **On the first failure, stop completely.** Do not repair a failed chunk by widening its scope.
5. When every approved chunk is done, report: applied, failed (with the reason), and anything still
   pending or approved.
