# SSIS to C# pipeline: user guide

Written for: the person running the pipeline in the SsisUi app (not a developer of the tool).

## The idea in one minute

You give the tool SSIS packages. It writes C# that does the same job, then checks its own work.

Two loops:

1. **Build loop (Phase 1)**: turn the packages into C# that builds and passes its tests.
2. **Check loop (Phase 2)**: prove the C# matches the original SSIS, and fix whatever does not.

Most steps are **automatic**. A few need an **AI assistant** (Claude or Copilot) because they need judgement. You always make three decisions yourself: which fills to trust, which fix plans to approve, and which differences to accept.

## Who does what

| Step | What it does | Who runs it |
|---|---|---|
| Extract | Reads the .dtsx files into a clean description | Button |
| Generate | Writes the C# project and lists the gaps it could not do alone | Button |
| Fill the gaps | Ports the Script Tasks and Script Components by hand | **AI**, you review |
| Apply & Build | Apply fills, Apply tests, Build, then run the tests with Coverage, in one click | Button |
| AI Advisory (optional) | AI reviews the generated code for quality and speed | **AI**, you approve |
| Run Validation | Validate against the .dtsx, build the evidence packets, merge the summary | Button |
| AI Review | An independent AI judges each evidence packet | **AI** |
| Findings refresh | Re-merges everything when a review or validation changes | **Automatic** |
| Resolve findings | AI plans fixes, you approve, AI applies them | **AI**, you approve |

## Part A: Build loop

1. **Extract**, then **Generate**. Open the Gaps tab. A gap is something the tool refused to guess.
2. **Fill the gaps.** Run `/ssisx-rewrite` in your assistant. It writes fills into your Fills folder. Read what it wrote.
3. Press **Apply & Build** (top of Phase 1). It applies the fills and tests, builds, and runs the tests with coverage. If a step fails it stops there and says which one, so you never see coverage numbers for a broken build.

Changed a fill? Press **Apply & Build** again. Nothing else is needed.

## Part B: Check loop

1. Press **Run Validation** (Phase 2). It validates, builds the evidence packets and writes the summary.
2. **AI Review.** Open the AI Review card and paste its prompt into your assistant. The reviewer must be a separate session from whoever writes fixes. That separation is the point.
3. **Wait a few seconds.** When the review file is written the app refreshes the findings by itself. You do not press anything.
4. **Resolve findings.**
   - If some findings still have no AI review verdict, Resolve tells you which packages need the review and does not offer a plan yet. Run the review for them first.
   - **Plan** tab shows the plan. No plan yet, or the banner says "Plan may be out of date": open the **Prompt** tab, set Phase to **Plan**, paste into your assistant.
   - Back on the **Plan** tab, open **Details** on each row, then **Approve** or **Skip**.
   - **Prompt** tab, Phase **Implement**, paste into your assistant. It applies your approved chunks, rebuilds, re-tests and re-validates by itself. If the findings changed since the plan was made, it refuses to implement and asks for a new plan, because your approvals were given against different evidence.
5. Run the **AI Review** once more, open the Validation page, and check the package. A finding is fixed only when it no longer shows there.

## What the Resolve chunk types mean

| Type | Meaning | Who finishes it |
|---|---|---|
| fill | AI writes C# for a script | AI |
| decision | AI records a choice such as a Lookup key | AI |
| accept | The difference is fine; recorded with a note | **You** (Accept button) |
| validator-rule | Teach the validator that this finding is by design | **You** (copy the rule in) |
| config | A setting, not code | You |
| tool-gap | The generator cannot do this yet | Tool backlog |
| rerun-review | No AI verdict yet | **You**: run the AI Review first |

## Messages you may see

| You see | Meaning | Do this |
|---|---|---|
| "Updating findings..." in Resolve | The app is re-merging the latest review. Takes seconds. | Wait |
| "Run the Validation AI review first" | Some findings have no AI verdict | Run the AI Review for the listed packages. "Plan anyway" asks for a reason, records it against your name, and leaves those findings out of the plan |
| "Findings could not be refreshed" | Final Summary failed | Open the run log from the Pipeline page, fix the cause, press Refresh findings |
| "Plan may be out of date" or "Plan is out of date" | Findings for a package changed after its plan was made | Run the Plan phase again. Approvals for that package are reset and approving is refused until then; applied fixes stay |
| "Marked fixed - re-validate" | Someone noted a fix, but the finding is still reported | It stays open until Validation stops reporting it. Only "Accept difference" (with a reason) closes it |
| Build fails with CS8795 | A script fill is missing | Fill it, then Apply & Build |
| Apply & Build stopped at a step | That step failed | Open its log; later steps were deliberately skipped |

## Golden rules

1. Never edit files under `generate\`. They are rewritten on every Generate. Your work lives in the Fills folder.
2. Nothing in Fills, TestData or generated output is ever deleted unless you say so.
3. The AI that fixes must not be the AI that reviews.
4. If the assistant is unsure it asks you in the chat. Answer, and it continues.
5. Decisions are recorded. The app asks for your name once (kept in the browser) and writes every approve, accept and "Plan anyway" to `audit.jsonl` in the output folder, with the evidence hashes it was made against. Nothing is removed from that file.
6. Do not run a build in a second window while an assistant is mid-run: the two can lock each other's files.
