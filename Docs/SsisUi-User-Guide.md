# SSIS to C# pipeline: user guide

Written for: the person running the pipeline in the SsisUi app. You do not need to know how the tool is built.

## What this does

You give the app SSIS packages. It writes C# that does the same job, then checks its own work against the original.

There are two loops:

1. **Build loop**: turn the packages into C# that builds and passes its tests.
2. **Check loop**: prove the C# matches the SSIS package, and fix whatever does not.

Most steps run from a button. A few need an **AI assistant** (Claude or Copilot) because they need judgement. The AI never decides for you. You decide three things:

- which AI-written fills to trust,
- which fix plans to approve,
- which differences to accept as intended.

## The steps at a glance

| Step | What it does | Who runs it |
|---|---|---|
| Extract | Reads the .dtsx files into a clean description | Button |
| Generate | Writes the C# project and lists the **gaps** it would not guess | Button |
| Fill the gaps | Ports Script Tasks and Script Components | **AI**, you read the result |
| Apply & Build | Applies fills and tests, builds, runs the tests with coverage | Button |
| AI Advisory (optional) | AI reviews the generated code for quality and speed | **AI**, you approve |
| Validate | Validates against the .dtsx, builds evidence packets, writes the summary (one card, one run) | Card button |
| AI Review | An independent AI judges each evidence packet | **AI** |
| Findings refresh | Brings the findings up to date when a review or validation changes | Automatic |
| Resolve findings | AI plans fixes, you approve, AI applies them | **AI**, you approve |

## Build loop

1. Press **Extract**, then **Generate**. Open the Gaps tab. A gap is something the tool refused to guess.
2. **Fill the gaps.** Run `/ssisx-rewrite` in your assistant. It writes fills into your Fills folder. Read what it wrote.
3. Press **Apply & Build** at the top of Phase 1. It runs four steps in order and stops at the first one that fails:
   1. apply the fills,
   2. apply the extra tests,
   3. build,
   4. run the tests with coverage.

   The run only shows green if the build is clean and every generated test passes. A failing test shows the run as **failed**, so you never read coverage numbers for code that is wrong.

You changed a fill? Press **Apply & Build** again. Nothing else is needed.

## Check loop

1. Press **Validate** (Phase 2). It validates, builds the evidence packets and writes the summary.
2. **AI Review.** Open the AI Review card and paste its prompt into a **new** assistant session. The reviewer must not be the session that wrote fixes. That separation is the point of the check.
3. **Wait a few seconds.** When the review file is complete, the app refreshes the findings by itself. If the file is still being written, the app says so and waits; it does not use half a file.
4. Open **Resolve findings**.

### Resolve: planning

- If some findings have no AI verdict yet, Resolve says which packages need the review and does not offer a plan. Run the review for them first.
- You can press **Plan anyway**. It leaves those findings out of the plan. Use it only when waiting is not an option.
- On the **Prompt** tab, set Phase to **Plan** and paste the prompt into your assistant. It writes the plan and stops.

### Resolve: approving

- On the **Plan** tab, open **Details** on each row to see what it does and what it affects. Then press **Approve** or **Skip** (a chunk you approved reads **Approved**), or **Approve all** to approve every pending chunk at once.
- Approval only works while the findings are the ones the plan was made from (checked per package). If they changed, the app refuses and tells you to plan again.

### Resolve: implementing

- On the **Prompt** tab, set Phase to **Implement** and paste. The assistant applies only the chunks you approved, then rebuilds, re-tests and re-validates.
- If the findings for a package changed after you approved, its approvals are put back to pending and the Implement prompt is replaced by a notice. Run the Plan phase again.
- If the plan was made with **Plan anyway**, the Implement prompt carries a note saying so.

### Finishing

Run the **AI Review** once more and open the Validation page. A finding is fixed only when it **no longer appears** there.

## What the Resolve chunk types mean

| Type | Meaning | Who finishes it |
|---|---|---|
| fill | AI writes C# for a script | AI |
| decision | AI records a choice such as a Lookup key | AI |
| accept | The difference is fine; recorded with a reason | **You** (Accept button) |
| validator-rule | Teach the validator this finding is by design | **You** (add the rule to `validation-triage-rules.json`) |
| config | A setting, not code | You |
| tool-gap | The generator cannot do this yet | Tool backlog: a write-up plus the missing SSIS behaviour ported to C# (`tool-gaps/<id>.port.cs`) |
| rerun-review | No AI verdict yet | **You**: run the AI Review first |

## Fixed, accepted, open

A finding is in one of three states, and only two of them close it.

| State | Meaning | Closes the finding? |
|---|---|---|
| Open | Still reported by the validator | No |
| Noted as fixed | Someone believes the cause was corrected | **No.** It stays open until Validation stops reporting it |
| Accepted | A real, intended difference, with a written reason | Yes, until the finding changes |

An accepted finding that changes (a different verdict) shows as stale and counts again.

## Messages you may see

| You see | Meaning | Do this |
|---|---|---|
| "Updating findings..." | The app is merging the latest review | Wait a few seconds |
| "Run the Validation AI review first" | Some findings have no AI verdict | Run the AI Review for the listed packages, or use Plan anyway |
| "Findings could not be refreshed" | The merge failed, or a review file is not complete JSON yet | Open the run log from the Pipeline page. If an assistant is still writing the file, wait. Then press Refresh findings |
| "Plan is out of date" | A package's findings changed after its plan was made | Run the Plan phase again. Approvals for that package were reset; applied fixes stay |
| "Marked fixed - re-validate" | A fix was noted but the finding is still reported | Run Validate again. Only Accept (with a reason) closes it |
| Build fails with CS8795 | A script fill is missing | Write the fill, then Apply & Build |
| Apply & Build stopped at a step | That step failed | Open its log. Later steps were skipped on purpose |
| Apply & Build shows failed after the tests | A generated test failed | Open the log or `coverage-report.md` to see which one |

## What is recorded

This is a single-user tool, so the app asks for no name and no comment. Decisions are still written to `audit.jsonl` in the output folder, one line each, under the machine's account:

- approving, skipping or reopening a chunk (including attempts the app refused),
- accepting, noting as fixed, or reopening a finding,
- Plan anyway,
- the app resetting approvals because findings changed,
- a change to `validation-triage-rules.json`. You edit that file by hand, so the app can only notice the change; it keeps a copy of each version under `audit\rules\`.

Each line holds the account, when, what, and hashes of the evidence at that moment (findings, packet, AI review, summary, generated code, fills). Nothing is ever removed from the file.

## Golden rules

1. Never edit files under `generate\`. They are rewritten on every Generate. Your work lives in the Fills folder.
2. Nothing in Fills, TestData or generated output is deleted unless you say so.
3. The AI that fixes must not be the AI that reviews.
4. If the assistant is unsure it asks you in the chat. Answer, and it continues.
5. Do not edit statuses in `plan.json` by hand. Use Approve and Skip, so the decision is recorded.
6. Do not run a build in a second window while an assistant is mid-run. The two can lock each other's files.
