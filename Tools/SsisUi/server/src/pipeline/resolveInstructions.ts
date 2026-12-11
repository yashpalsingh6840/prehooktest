import path from "node:path";
import type { Workspace } from "../routes/workspaces.js";
import type { ResolvePlan } from "../parsers/resolvePlan.js";
import type { ResolveFinding } from "./resolveContext.js";
import { buildAiInstructions, type AiInstructions, type InstructionFrame } from "./aiInstructions.js";
import { implementExecution, planExecution, type AdvisoryAssistant } from "./advisoryInstructions.js";
import { buildCommands } from "./commands.js";
import { ssisxCommandLine } from "./aiInstructions.js";

/**
 * The prompt for the Resolve step: AI acts on validation findings. Two phases, like AI Advisory:
 *  - plan: read the findings, write RESOLVE-PLAN.md + plan.json (one chunk per fix), then STOP.
 *  - implement: after a human approves chunks, do only those, one at a time.
 * Either can be scoped to one package. The header, paths and scope line come from aiInstructions.ts.
 */

export type ResolvePhase = "plan" | "implement";

export type ResolvePackageSummary = {
  name: string;
  open: { new: number; unreviewed: number; known: number };
  /** Chunks for this package still awaiting a human decision. */
  pending: number;
  /** Chunks for this package a human approved. */
  approved: number;
};

export type ResolveInstructions = AiInstructions<ResolvePackageSummary>;

export function summarizeResolve(
  packageNames: string[],
  findings: ResolveFinding[],
  plan: ResolvePlan | null,
): ResolvePackageSummary[] {
  const rows = new Map<string, ResolvePackageSummary>();
  const row = (name: string) => {
    let r = rows.get(name);
    if (!r) {
      r = { name, open: { new: 0, unreviewed: 0, known: 0 }, pending: 0, approved: 0 };
      rows.set(name, r);
    }
    return r;
  };
  for (const n of packageNames) row(n);
  for (const f of findings) row(f.package).open[f.category as "new" | "unreviewed" | "known"]++;
  for (const c of plan?.chunks ?? []) {
    if (c.status === "pending") row(c.package).pending++;
    if (c.status === "approved") row(c.package).approved++;
  }
  return [...rows.values()].sort((a, b) => a.name.localeCompare(b.name));
}

/** Every route, and the only paths a chunk on that route may write. Shown in both phases. */
function routeRules(fills: string, resolveDir: string): string[] {
  return [
    "Each chunk has exactly one route. A route decides what it may write, and nothing else may be written:",
    `   - fill: a ported Script / fill is wrong. Write only under ${fills}\\<Package>\\ (the fill, plus its companion test under ${fills}\\<Package>\\Tests\\).`,
    `   - decision: a missing datum (join key, secret acknowledgement). Add ONE entry to ${fills}\\<Package>.decisions.json WITHOUT a ConfirmedBy value. A person confirms it.`,
    "   - accept: the difference is real and intended (for example whole-package rollback instead of per-task commits). Write NOTHING. Put the written reason in the chunk's proposedNote; a person accepts it in the popup.",
    `   - config: fixed by a runtime setting (for example GETDATE -> Package:TimeZoneId). Write ONLY ${resolveDir}\\config-changes.md: the setting, the value, and why.`,
    `   - tool-gap: the generator itself is wrong or cannot model this shape. NEVER edit generated code. Write ONLY two files under ${resolveDir}\\tool-gaps\\: (1) <chunkId>.md: which emitter, what SSIS does (cite the finding's evidence), the fixture that should prove it, and where the port below plugs in. (2) <chunkId>.port.cs: the PORT, the missing SSIS behaviour written as C#, translated from the SSIS evidence (the package's own expression, SQL, component settings or script source in the finding and its context; never from memory or guesswork). Make it self-contained and compilable (the generated project's namespace, row types and Etl.Core types, a header comment naming the package, component and finding keys), and mark anything the evidence does not settle with a TODO that names the missing fact instead of guessing. The port is the starting code for the emitter fix and for a person wiring the package by hand; the finding stays open until the generator emits it.`,
    "   - validator-rule: a validator false alarm, such as a construct folded into another on purpose. Write NOTHING. Put a TriageRule-shaped object in proposedRule; a person adds it.",
    "   - rerun-review: the finding has no AI verdict yet. Write NOTHING. Say that the Validation AI review must run first.",
  ];
}

const NEVER_WRITE = (genOut: string, outputPath: string): string =>
  `NEVER write to: ${genOut}\\generate\\ (it is regenerated, so the change would vanish), ${outputPath}\\gate_reports\\ (the validator's own output), validation-triage-status.json, or validation-triage-rules.json. Never commit.`;

function planFrame(
  scope: string | undefined,
  assistant: AdvisoryAssistant,
): InstructionFrame<ResolvePackageSummary> {
  const scoped = scope !== undefined;
  return {
    title: scoped ? `Resolve validation findings: plan for package ${scope}` : "Resolve validation findings: plan",
    noPackagesLine: scoped
      ? `- ${scope}: no open validation findings. Nothing to plan, then stop.`
      : "- No package has open validation findings. Nothing to plan, then stop.",
    packageLine: (p) =>
      `- ${p.name}: ${p.open.new} new, ${p.open.unreviewed} unreviewed, ${p.open.known} known${p.pending > 0 ? `, ${p.pending} chunk(s) pending` : ""}`,
    rules: ({ ws, genOut }) => {
      const dir = path.join(genOut, "resolve");
      return [
        `0. FIRST read ${path.join(dir, "findings.json")} and check two fields. If "summaryStale" is not empty, the validation summary is older than the latest review: write NO plan and tell the user the findings are refreshing (the app does this by itself; "Refresh findings" forces it), then try again. If "unreviewed" is not empty, some findings have no AI review verdict yet: write NO plan, list those packages, and tell the user to run the Validation AI review for them first. Only continue when both are empty, or when the user told you in this chat to plan before the review.`,
        scoped
          ? `1. Read ONLY ${path.join(dir, "context", `${scope}.md`)} and the findings in ${path.join(dir, "findings.json")} whose "package" is ${scope}. Open an evidence file (validator packet, work packet, fill, generated code) only when a finding points at it and you need it.`
          : `1. Read ONLY ${path.join(dir, "context")}\\*.md and ${path.join(dir, "findings.json")}. Open an evidence file (validator packet, work packet, fill, generated code) only when a finding points at it and you need it.`,
        "2. You decide how to RESOLVE a finding, not whether the generated code matches SSIS. If a finding has no AI verdict (tier 2 \"none yet\") and the user told you to plan anyway, its chunk is route rerun-review. Do not judge it yourself.",
        scoped
          ? `3. Write RESOLVE-PLAN.md (for the human, one section per chunk) and plan.json in ${dir}. plan.json is shared by every package: APPEND the chunks for ${scope} and replace only existing chunks whose package is ${scope}. Never delete, edit or reorder another package's chunks. Every chunk starts "pending".`
          : `3. Write RESOLVE-PLAN.md (for the human, one section per chunk) and plan.json in ${dir}. Every chunk starts "pending".`,
        "4. " + routeRules(ws.fillsPath, dir)[0],
        ...routeRules(ws.fillsPath, dir).slice(1),
        "5. Every chunk lists the finding keys it answers, copied exactly from findings.json (\"findingKeys\"). Every open finding must be covered by a chunk, or named in your final report with the reason it was left out.",
        "6. Choose the model per chunk: haiku for a one-file config or note, sonnet for everything else (a fill fix, a tool-gap write-up and port, anything touching transactions or concurrency). Never use opus.",
        "7. Every chunk gives a \"verification\": for a fill, the test that proves the fix; for others, how the Validation re-run will show it.",
        `8. ${NEVER_WRITE(genOut, ws.outputPath)}`,
        "9. STOP after writing RESOLVE-PLAN.md and plan.json. Do not implement any chunk in this phase. Wait for a human to approve chunks.",
        "",
        "plan.json shape:",
        '{ "generatedAt": "<ISO time>", "packageHashes": { "<package>": "<hash copied from findings.json packageHashes>" }, "chunks": [ { "id", "title", "package", "findingKeys": [], "route": "fill|decision|accept|config|tool-gap|validator-rule|rerun-review", "model": "haiku|sonnet", "files": [], "instruction", "verification", "proposedNote", "proposedRule", "status": "pending" } ] }. Leave out proposedNote / proposedRule unless the route uses them; never write null. packageHashes: copy the hash of every package you plan; when plan.json already exists keep the entries and chunks of packages you are not re-planning.',
      ];
    },
    execution: () => planExecution(assistant),
    steps: ({ genOut }) => [
      scoped
        ? `1. Read ${path.join(genOut, "resolve", "context", `${scope}.md`)} and the ${scope} findings in ${path.join(genOut, "resolve", "findings.json")}.`
        : `1. Read ${path.join(genOut, "resolve", "context")}\\*.md and ${path.join(genOut, "resolve", "findings.json")}.`,
      "2. For each finding choose a route and group findings that share one fix into one chunk.",
      `3. Write ${path.join(genOut, "resolve", "RESOLVE-PLAN.md")} and ${path.join(genOut, "resolve", "plan.json")}, every chunk "pending"${scoped ? `, leaving other packages' chunks as they are` : ""}.`,
      "4. Report the chunk count by route and model, and any finding you left out with the reason. Then stop and wait for approval.",
    ],
  };
}

/** The deterministic validator stages (validate, ai-context) for the packages being resolved, as shell lines. */
function stepLines(ws: Workspace, step: "validation" | "coverage", packages: string[]): string[] {
  const lines: string[] = [];
  const q = (s: string) => (/\s/.test(s) ? `"${s}"` : s);
  for (const name of packages) {
    try {
      for (const c of buildCommands(ws, step, name, { allowPublish: false })) {
        if (c.bootstrap) continue;
        lines.push(`   - (in ${c.cwd ?? "the workspace"}) ${[c.command, ...c.args].map(q).join(" ")}`);
      }
    } catch (e) {
      lines.push(`   - ${name}: could not build the command (${(e as Error).message}); tell the user to re-run Validation.`);
    }
  }
  return lines;
}

function implementFrame(
  scope: string | undefined,
  assistant: AdvisoryAssistant,
  approvedPackages: string[],
): InstructionFrame<ResolvePackageSummary> {
  const scoped = scope !== undefined;
  return {
    title: scoped
      ? `Resolve validation findings: implement approved chunks for package ${scope}`
      : "Resolve validation findings: implement approved chunks",
    noPackagesLine: scoped
      ? `- ${scope}: no chunks are approved. Approve its chunks in the Resolve popup first, then stop.`
      : "- No chunks are approved. Approve chunks in the Resolve popup first, then stop.",
    packageLine: (p) => `- ${p.name}: ${p.approved} approved chunk(s)`,
    rules: ({ ws, genOut, applyCommand }) => {
      const dir = path.join(genOut, "resolve");
      const gen = path.join(genOut, "generate");
      return [
        scoped
          ? `1. Implement ONLY chunks whose status is "approved" and whose package is ${scope} in ${path.join(dir, "plan.json")}. Ignore every other chunk.`
          : `1. Implement ONLY chunks whose status is "approved" in ${path.join(dir, "plan.json")}. Ignore every other chunk, even if it looks obvious.`,
        `1b. FIRST, for each package you would implement, compare its entry in "packageHashes" in ${path.join(dir, "findings.json")} with its entry in "packageHashes" in ${path.join(dir, "plan.json")}. If they differ, or plan.json has no entry for it, the findings changed after this plan was made, so its approvals were given against different evidence: implement NOTHING for that package, and tell the user to run the plan phase again. (The app also resets those approvals; never edit plan.json statuses yourself.)`,
        "2. One chunk at a time, in the order listed. Finish and verify a chunk before starting the next.",
        "3. " + routeRules(ws.fillsPath, dir)[0],
        ...routeRules(ws.fillsPath, dir).slice(1),
        "4. Chunks on routes accept, validator-rule and rerun-review are completed by a person (the Resolve popup or the Validation page). Leave them untouched and list them in your report.",
        `5. You run the follow-up steps yourself with your shell tool. Do NOT ask the user to run them, and do not report "not built" or "not tested". After a fill or decision chunk: run \`${applyCommand}\`; if the chunk also wrote or changed a test (a file under the fills Tests or TestData folder), run \`${ssisxCommandLine(ws, genOut, "apply-tests")}\`; then build ${gen}\\Generated.slnx; then run the package's tests: dotnet test on ${gen}\\<Package>.Tests --filter "Category!=Integration"; then run coverage for the package (commands under rule 9b) and compare its own-code coverage with before. If a command cannot run in your environment, say exactly which one and why.`,
        "6. Set the chunk's status to \"applied\" ONLY if what it wrote exists and (for fill/decision) the build is clean and the tests pass. For a tool-gap chunk both files (<chunkId>.md and <chunkId>.port.cs) must exist, and the port must compile: copy it into a scratch project OUTSIDE generate\\ that references the generated project and Etl.Core, build it there, and say exactly what you could not build and why. Otherwise set \"failed\". In both cases write one line into the chunk's \"result\".",
        "7. STOP on the first failure. Do not continue to later chunks and do not widen a failed chunk's scope.",
        `8. ${NEVER_WRITE(genOut, ws.outputPath)}`,
        "9. When every chunk you are implementing is applied, re-run the deterministic Validation stages for each affected package, yourself, with these commands:",
        ...stepLines(ws, "validation", approvedPackages),
        "9b. Coverage commands (run after the build and tests pass, and again at the end):",
        ...stepLines(ws, "coverage", approvedPackages),
        "9c. If you are blocked or unsure (an ambiguous fix, a missing value only the user knows, a command that cannot run), ASK the user in this chat and wait for the answer, then continue. Do not guess and do not stop silently.",
        "10. Do NOT run the Validation AI review yourself: it must stay independent of the AI that made the fix. The app refreshes the findings by itself once the review is written. End by telling the user the ONE remaining step: run the Validation AI review, then check the Validation page. A finding is fixed only when it stops being reported there.",
      ];
    },
    execution: () => implementExecution(assistant),
    steps: ({ genOut }) => [
      scoped
        ? `1. Read ${path.join(genOut, "resolve", "plan.json")} and select the chunks with status "approved" whose package is ${scope}.`
        : `1. Read ${path.join(genOut, "resolve", "plan.json")} and select the chunks with status "approved".`,
      "2. Process them as described under Execution: write only what the route allows, verify, then set applied or failed.",
      "3. Stop on the first failed chunk and report it.",
      "4. Report: chunks applied, chunks failed (with the reason), chunks left for a person, the apply/build/test/validate results, and the one remaining step (the Validation AI review).",
    ],
  };
}

export function buildResolveInstructions(
  ws: Workspace,
  genOut: string,
  phase: ResolvePhase,
  packages: ResolvePackageSummary[],
  scopePackage: string | undefined,
  assistant: AdvisoryAssistant,
): ResolveInstructions {
  const frame = phase === "plan" ? planFrame(scopePackage, assistant) : implementFrame(scopePackage, assistant, packages.filter((p) => p.approved > 0).map((p) => p.name));
  const list = phase === "implement" ? packages.filter((p) => p.approved > 0) : packages;
  return buildAiInstructions(
    ws,
    genOut,
    "apply-fills",
    list,
    scopePackage === undefined ? undefined : [scopePackage],
    frame,
  );
}
