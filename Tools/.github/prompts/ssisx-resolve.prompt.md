---
mode: agent
description: Resolve validation findings. Phase "plan" writes RESOLVE-PLAN.md + plan.json and stops; phase "implement" applies only human-approved chunks, one per message.
---

# ssisx: resolve validation findings (plan, then implement approved chunks)

Paste the block from the SSIS UI's **Resolve findings** popup as your message. It names the exact
paths, the package scope, the phase and the rules for this run, and it is authoritative. This
file only states the rules that never change.

`<gen>` is the workspace's `gen` folder. Everything this flow reads and writes is under
`<gen>/resolve/` (plus fills and decisions under the workspace's fills folder).

## Ground rules (both phases)

- **You decide how to resolve a finding, not whether the generated code matches SSIS.** A finding
  with no AI verdict gets route `rerun-review`; the Validation AI review judges it, not you. That
  review is independent on purpose.
- Each chunk has one route and may write only that route's paths:
  `fill` -> fills folder; `decision` -> `<fills>/<Package>.decisions.json` without `ConfirmedBy`;
  `config` -> `<gen>/resolve/config-changes.md`; `tool-gap` -> `<gen>/resolve/tool-gaps/<chunkId>.md` (the write-up) plus `<chunkId>.port.cs` (the missing SSIS behaviour ported to C# from the finding's evidence, compilable, TODO where the evidence is silent);
  `accept`, `validator-rule`, `rerun-review` -> write nothing (a person completes them).
- **Never edit `<gen>/generate/`** (regenerated, the change would vanish), `<out>/gate_reports/`,
  `validation-triage-status.json` or `validation-triage-rules.json`. Never patch generated code to
  hide a generator gap: write a `tool-gap` request instead.
- Do not commit anything.
- **Run logging:** if the block you were given has a "Run logging" section, follow it.

## Phase `plan` -- write the plan, then STOP

Before anything else read `<gen>/resolve/findings.json`. If `summaryStale` is not empty the validation summary is older than the latest review: write **no plan**, tell the user the findings are refreshing (the app does this by itself; "Refresh findings" forces it) and try again. If `unreviewed` is not empty some findings have no AI review verdict yet: write **no plan**, list those packages and tell the user to run the Validation AI review for them first. Continue only when both are empty, or when the user told you in this chat to plan before the review.

Read only `<gen>/resolve/context/<package>.md` and `<gen>/resolve/findings.json`. Write
`<gen>/resolve/RESOLVE-PLAN.md` and `<gen>/resolve/plan.json`, every chunk `"pending"`, writing
`packageHashes` (each planned package's hash copied from `findings.json` `packageHashes`; keep the entries and chunks of packages you are not re-planning). Report the chunk count by route and model and any finding left
out. **Then stop.**

## Phase `implement` -- approved chunks only, one per message

Before any chunk, compare, per package, its entry in `packageHashes` in `findings.json` with its entry in `plan.json`. If they differ (or plan.json has none) the findings changed after this plan was made, so its approvals were given against different evidence: implement **nothing** for that package and tell the user to run the plan phase again. Never edit chunk statuses yourself.

This chat cannot spawn agents. Take ONE approved chunk per message, tell the user which model to
select, do only what its route allows, YOURSELF run `ssisx apply-fills` (and `apply-tests` if a\ntest was written), build, the package tests and the coverage step (compare own-code coverage with before) for `fill`/`decision` chunks, then set `applied`\nor `failed` with a one-line `result`. Never ask the user to run these. Stop on the first failure.\nWhen all are applied, YOURSELF re-run the deterministic Validation stages (`validate`, `ai-context`)\nusing the commands in the generated prompt. If blocked or unsure, ASK the user in this chat and wait; never guess. Do NOT run the Validation AI review or final-summary; it\nmust stay independent. Finish by telling the user to run the Validation AI review.
