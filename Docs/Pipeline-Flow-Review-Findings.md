# Pipeline flow review: findings

Review of [Pipeline-Flow-Review-Prompt.md](Pipeline-Flow-Review-Prompt.md), checked against the code in commit `d58d577`, not only against the prompt's description. Read-only: no tests were run and no code was changed.

## 0. Where the code and the prompt disagree

1. **Apply & Build carries on with failing tests.** In [exitCodes.ts:78-84](../Tools/SsisUi/server/src/pipeline/exitCodes.ts#L78-L84), coverage exit 1 ("a test failed") counts as `warning`. The chain only stops on `failed`, so a red test suite ends the chain yellow. `apply-fills` exit 1 (orphaned fill) and exit 3 (stale fill) are also warnings, so the chain continues past them too.
2. **"Approvals reset when findings change" is not built.** `PUT /plan/chunks/:id` ([resolve.ts](../Tools/SsisUi/server/src/routes/resolve.ts), via `updateResolveChunkStatus` in [resolvePlan.ts](../Tools/SsisUi/server/src/parsers/resolvePlan.ts)) accepts `approved` on a stale plan. [resolveGate.ts](../Tools/SsisUi/server/src/pipeline/resolveGate.ts) never blocks the implement phase. The only guard is the AI reading two hashes, and nothing resets an approval.
3. **A person can hide a finding by marking it `fixed`.** The Validation page allows `fixed`, and `isDecided` in [validationTriage.ts](../Tools/SsisUi/server/src/parsers/validationTriage.ts) then removes the finding from Resolve and from the counts until its `tier1|tier2|category` signature changes. If the fix did nothing and the validator reports the same thing, the finding stays hidden. That breaks the rule "a finding is fixed only when it stops being reported".
4. **The hash is too narrow and is shared across packages.** `inputHash` in [resolveContext.ts:85-89](../Tools/SsisUi/server/src/pipeline/resolveContext.ts#L85-L89) covers only the finding key, category and the two verdicts. The Tier 1 detail, the AI's reasoning and the packet itself are not in it. `plan.json` holds one hash for all packages, so a plan written for package B overwrites it and silently re-approves package A's chunks against new findings.
5. **`findings.json` is only refreshed when the UI loads Resolve.** A slash command run with the UI closed reads an old snapshot. If both files are old, the two hashes match and the stale-plan check passes.

## 1. The six changes

1. **Auto-refreshing a stale summary** ([summaryRefresh.ts](../Tools/SsisUi/server/src/pipeline/summaryRefresh.ts), `staleSummaries` in [gateReports.ts](../Tools/SsisUi/server/src/parsers/gateReports.ts)).
   - **Race:** the merge reads the review at t0, the assistant rewrites the review at t1, and the merge writes its output at t2. The summary then looks newer than the review even though it is missing it.
   - **Partial file:** a half-written `ai-review.json` triggers the merge on partial JSON.
   - **Blind spot:** "never alongside another run" only covers runs the UI started, not the assistant.
   - **Polling:** the refresh only happens while someone has the dashboard or the Resolve popup open.
   - **Stuck state:** a failed attempt keeps its old message until the inputs change.
   - **Fix:** the summary should record a SHA-256 of each input it read, and staleness should mean a hash mismatch. A review that does not parse should be reported as "incomplete" and not merged.
   - **Tests:** rewrite the review while a slowed merge is running and check it still reads stale afterwards; give it a truncated review and check no merge starts.
2. **Plan gate.** Blocking is the right direction, but "Plan anyway" leaves no record: `plan.json` does not say it happened and no reason is asked for. Its `rerun-review` chunks are noise.
   - **Fix:** leave unreviewed findings out of the plan instead, and record `plannedWithUnreviewed` (keys, who, when, reason) in `plan.json`.
   - **Test:** after "Plan anyway", that field is present and the implement prompt shows it.
3. **Stale-plan refusal.** This is enforced by prompt text only.
   - **Fix:** the server should reject an approval with 409, block the implement prompt, and reset approvals to pending. The hash should be per package.
   - **Test:** change one AI verdict, then try to approve a chunk and expect a 409.
4. **Apply & Build chain.** Fix item 0.1 first.
   - **Unsure:** whether Apply & Build refuses to start while the assistant is building in the same folder; not checked.
   - **Test:** a failing generated test ends the chain as `failed`.
5. **Validation writes the final summary.** This is fine: findings that have no review yet correctly show as `unreviewed`.
   - **Unsure:** whether one package's merge failing marks the other packages' runs too.
6. **Final Summary card removed.** Fine, as long as "Refresh findings" also clears an old failure record (see 1.1).

## 2. Why operators get confused

- Freshness is guessed from file times and UI polling, not recorded with the data.
- A package's state is spread over five files (summary, `findings.json`, `plan.json`, triage status, decisions). There is no single "package state", so the operator has to work out what comes next.
- Rules the server could enforce sit in prompt text instead.
- "Fixed" means two different things: marked fixed by a person, or no longer reported.
- An assistant in a separate chat window is invisible to the app.

## 3. Next design steps

- **Merging Plan and Implement into one session:** No. The human approval between them is the control that matters. Keep two phases and enforce the hash check on the server. Correctness risk if merged: high.
- **Review then Plan in one orchestrated session:** No. The orchestrator would write the reviewer's instructions and see its output before planning, and the planner chooses `accept` routes. Run the review alone, with a fixed prompt, and hash the review file as soon as it is written. Risk: medium-high.
- **Letting the review ask for more evidence:** Yes. The reviewer writes `evidence-requests.json` saying what it needs and why. A mechanical tool, not AI, fills requests from an allow-list (a named generated file, sample rows, a gate detail) into the packet's `extra/` folder with hashes, and the review runs again. Risk: low, because nothing outside the allow-list can be fetched.
- **One "Next step" control:** Yes. Drive it from a server-side state machine for each package and keep the cards as a detail view. Risk: low.
- **Automatic re-review after fixes:** The server cannot start an assistant, so this means offering the review prompt automatically once implement finishes.
- **What "done" should mean** for a business-critical package:
  - gates pass;
  - every remaining finding is accepted against its current signature and evidence hash;
  - the AI review covered the current packet;
  - no manual "fixed" marks;
  - tests green.

  (Final sign-off by a named person is out of scope for now.)

## 4. Human gates

- Approving each `fill`, `decision` or `config` chunk.
- **Accept: needs a second person.** It is a deliberate difference from SSIS behaviour.
- **Validator-rule: needs a second person, ideally the tool owner.** The rules file applies to the whole workspace, so one change can hide a whole class of findings.
- Deferring a `tool-gap`.
- Using "Plan anyway".

Mechanical runs and refreshes need no person.

## 5. Audit trail

An append-only `audit.jsonl` with one line per event:

- who (a named person, not just the machine);
- when;
- the action (chunk or finding key);
- evidence hashes: findings, packet, review, final summary, the generated tree and the fills;
- which assistant, model and session did the review and which did the fix, so independence can be shown;
- the result.

Missing today:

- No identity is recorded anywhere.
- Chunk status is overwritten in place, with no history.
- Triage status keeps only the latest entry and has no "who".
- Acceptances are tied to verdicts only, not to evidence.
- "Plan anyway" leaves no trace.
- Rule changes are not versioned (unsure whether that file is under git).

## 6. Order of work (smallest first)

1. A failing test ends Apply & Build. *Done when* a failing test gives a `failed` chain and the steps after it are skipped.
2. Server-side stale-plan guard. *Done when* approving a chunk on a stale plan returns 409, the implement prompt is blocked, and approvals reset.
3. Remove the manual `fixed` status, or stop it hiding findings. *Done when* marking a finding fixed changes no count.
4. Per-package hash that includes the details and the packet. *Done when* editing one package's AI reasoning makes only that package's plan stale.
5. Content-hash provenance in the summary instead of file times. *Done when* the race test from 1.1 passes.
6. Audit log with identity. *Done when* every approve, accept or rule change writes a line with hashes.
7. Record "Plan anyway" with a reason. *Done when* `plan.json` carries it.
8. "Next step" control. *Done when* a new user reaches a finished state without opening another card.
9. Evidence requests (from section 3). *Done when* an inconclusive review leads to a fulfilled request and a re-review.

## 7. Operator flow, after these changes

1. Open the package. Press **Next step** and follow it.
2. **Generate.** If it lists gaps, copy the fill prompt into an assistant and wait until it finishes.
3. **Apply & Build.** It must end green. Red means stop and read the log.
4. **Run Validation.** It finishes on its own.
5. **AI Review.** Paste the review prompt into a new assistant session, never the one that wrote fixes.
6. **Resolve → Plan.** Read each chunk and approve or skip it. Accepts and rule changes go to a second person.
7. **Resolve → Implement.** Paste the prompt. The app refuses it if the findings changed after you approved.
8. Repeat from step 5 until nothing is unexplained. That is the end of the flow.
