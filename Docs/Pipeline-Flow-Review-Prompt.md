# Prompt for an independent review of the pipeline flow (paste into Opus)

You are reviewing the operator workflow of an internal tool that will be used on **business-critical SSIS packages**. Wrong output here means a wrong production migration, so favour correctness, auditability and clear failure over convenience. Be critical and concrete. Do not restate the context back. Do not write code.

## What the tool is

A toolchain that converts SSIS packages (.dtsx) into C# console apps and then proves the C# behaves like the SSIS. A web UI (SsisUi: Node server, React client) drives it. Work happens in a workspace folder. An operator (not a developer) runs it. AI assistants (Claude Code or GitHub Copilot, via pasted prompts or slash commands) do the judgement steps.

## Flow today

Phase 1, build: Extract -> Generate (writes C#, lists "gaps" it cannot do) -> AI fills the gaps (Script Tasks and Components ported by hand) -> **Apply & Build** (one click: apply fills, apply tests, build, run tests with coverage; stops at the first failed step) -> optional AI Advisory (AI quality review, operator approves chunks).

Phase 2, validate: **Run Validation** (3 mechanical gates vs the .dtsx, evidence packets for what the gates could not settle, then a merged final summary) -> AI Review (independent AI judges each packet; must be a different session from the fixer) -> findings refresh automatically -> Resolve findings (AI writes a plan of fixes; operator approves chunk by chunk in the UI; AI applies approved chunks, rebuilds, re-tests, re-runs the mechanical validation) -> operator re-runs the AI Review and checks the Validation page. A finding is fixed only when it stops being reported.

Resolve routes: fill, decision, accept, config, tool-gap, validator-rule, rerun-review. The AI never edits generated code; fixes go to a separate fills folder, decisions file, or notes.

## Changes already made (review these critically as well)

1. **Root cause of a real failure fixed.** Resolve reads its findings from the merged final summary. When an AI review landed after that summary, the findings still said "no AI verdict yet", so Resolve produced mostly `rerun-review` chunks, and the plan was stale once the summary was finally refreshed. Now the server detects a summary older than the latest gate report, packet or AI review (file times), and starts the summary merge itself, once per distinct staleness, never alongside another running run. If the merge fails it reports failure and does not retry in a loop.
2. **Plan is gated.** The Plan prompt is not offered (the copy text is replaced by an explanation) while findings are refreshing, or while any finding is in category `unreviewed` (Tier 1 could not decide and there is no AI verdict). "Plan anyway" is an explicit override and appends a note to the prompt. Findings.json also records `summaryStale` and `unreviewed`, and the slash-command prompts check them first, so the rule holds when the assistant is run outside the UI.
3. **Stale plans are refused at implement time.** The implement prompt tells the assistant to compare the findings hash in findings.json with the one stored in plan.json and implement nothing if they differ.
4. **Apply & Build chain.** One button runs apply fills, apply tests, build, coverage. A failed step ends the chain.
5. Validation now also produces the final summary at the end of its chain.
6. The separate Final Summary card was removed; a manual "Refresh findings" button remains as a force option.

## Facts that constrain the design

- The AI review must stay independent of the AI that makes fixes.
- Fills, test data and generated output are never deleted unless the operator says so.
- Generated code is never edited by hand.
- A plan stores a hash of the findings it was built from. Changed findings make it stale and approvals reset.
- Building automatically in the background when files change was rejected on purpose: an assistant that is mid-run also builds, and two builds in one folder lock each other's files.
- Each AI step is still: operator copies a prompt, pastes it into an assistant, waits, comes back.

## Remaining pain

1. Several manual copy-paste hand-offs per package: AI fills, AI review, Resolve Plan, Resolve Implement.
2. Plan and Implement are two prompts with an approval in between.
3. Evidence for the AI review is sometimes missing from packets and the reviewer cannot add it (packet folders are read-only to it), so some reviews come back inconclusive.
4. Many cards; the operator has to know which one is next.
5. After a fix is applied the operator must re-run the AI Review manually to confirm the finding is gone.

## What I want from you

1. **Review of the changes above.** For each of the six: is it correct, is it enough, what could go wrong on real data (clock and file-time assumptions, race with the assistant writing files, a review file written but incomplete, a failed refresh leaving the operator stuck, "Plan anyway" being abused), and what test would you add.
2. **Diagnosis.** Five bullets: the remaining root causes of operator confusion.
3. **Next design steps.** Assess each, with a recommendation and the risk to correctness:
   - collapsing Plan and Implement into one session with one approval gate;
   - running Review then Plan in one orchestrated session using separate subagents so independence is kept;
   - letting the review request extra evidence in a controlled, auditable way;
   - one "Next step" control replacing the card grid;
   - re-running the independent review automatically after fixes, and what "done" should mean for a business-critical package (for example zero unexplained findings plus a signed-off list of accepted ones).
4. **Human gates.** The minimum decisions that must stay with a person on business-critical work, and why. Say whether "accept" and "validator-rule" need a second person.
5. **Audit trail.** What should be recorded so that, months later, someone can see who approved what, against which evidence, and what changed. Say what is missing today.
6. **Order of work.** A ranked list, smallest first, each with a clear "done" test.
7. **A one-page operator flow** in plain language a new user could follow after your changes.

Keep it under 1000 words. Where you are unsure, say so rather than guessing.
