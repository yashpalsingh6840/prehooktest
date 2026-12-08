import path from "node:path";
import type { Workspace } from "../routes/workspaces.js";
import type { AdvisoryPlan } from "../parsers/advisoryPlan.js";
import { resolveSsisx } from "./toolResolver.js";
import {
  buildAiInstructions,
  type AiInstructions,
  type InstructionFrame,
} from "./aiInstructions.js";

/**
 * Builds the instruction bodies for the AI Advisory popup. Two phases:
 *  - plan: read the advisory context, write PLAN.md + plan.json, then STOP.
 *  - implement: after a human approves chunks, implement only those, one at a time.
 * Either phase can be scoped to one package (`scopePackage`); omitted means every
 * package. The header, paths, scope, and command line come from aiInstructions.ts.
 */

export type AdvisoryPackageSummary = {
  name: string;
  findings: number;
  /** Chunks for this package that are still awaiting a human decision. */
  pending: number;
  /** Chunks for this package a human has approved for implementation. */
  approved: number;
};

export type AdvisoryInstructions = AiInstructions<AdvisoryPackageSummary>;

/**
 * Which AI assistant will run the instructions. Only the "## Execution" section
 * differs between them; every shared rule and step is identical.
 */
export type AdvisoryAssistant = "claude" | "copilot";

/** Absent means claude (the default). Anything else is rejected by the route. */
export function parseAdvisoryAssistant(raw: unknown): AdvisoryAssistant | null {
  if (raw === undefined) return "claude";
  return raw === "claude" || raw === "copilot" ? raw : null;
}

const MODEL_PICKER_GUIDE =
  'for "haiku" pick a small, fast model; for "sonnet" a mid-tier model; for "opus" the strongest model available';

function planExecution(assistant: AdvisoryAssistant): string[] {
  if (assistant === "claude") {
    return [
      "Planning runs in this session. Do not spawn subagents for this phase: write PLAN.md and plan.json yourself.",
    ];
  }
  return [
    "This chat cannot spawn agents, so write the whole plan in this one message.",
    "The plan decides each chunk's model, so before you start, select the strongest model available in the Copilot model picker.",
  ];
}

function implementExecution(assistant: AdvisoryAssistant): string[] {
  if (assistant === "claude") {
    return [
      'Delegate each selected chunk to a subagent. For each chunk, in order, start ONE subagent with the Agent tool and choose its model from the chunk\'s "model" field (haiku, sonnet or opus). Give it the chunk\'s full plan.json entry, the Rules above and the verification it must run.',
      "Wait for each subagent to finish, check its result yourself, build, then set the chunk's status. Never run two chunks in parallel.",
    ];
  }
  return [
    "This chat cannot spawn agents, so process ONE chunk per chat message.",
    `For the chunk you take now, first tell the user which model to select in the Copilot model picker, using the chunk's "model" field: ${MODEL_PICKER_GUIDE}.`,
    'Implement it, build, run its verification and set its status. Then STOP and wait for the user to reply "next". Do not start the next chunk in the same message.',
  ];
}

// `ssisx advisory-pack` takes --out and --package, not --fills, so the shared
// builder's default command line (which appends --fills) would be wrong here.
function advisoryCommand(genOut: string): string {
  const { command, baseArgs } = resolveSsisx();
  const quote = (p: string) => (p.includes(" ") ? `"${p}"` : p);
  return [quote(command), ...baseArgs.map(quote), "advisory-pack", "--out", quote(genOut)].join(" ");
}

function summarize(
  packageNames: string[],
  findingsByPackage: Map<string, number>,
  plan: AdvisoryPlan | null,
): AdvisoryPackageSummary[] {
  const rows = new Map<string, AdvisoryPackageSummary>();
  for (const name of packageNames) {
    rows.set(name, { name, findings: findingsByPackage.get(name) ?? 0, pending: 0, approved: 0 });
  }
  for (const chunk of plan?.chunks ?? []) {
    let row = rows.get(chunk.package);
    if (!row) {
      row = { name: chunk.package, findings: 0, pending: 0, approved: 0 };
      rows.set(chunk.package, row);
    }
    if (chunk.status === "pending") row.pending++;
    if (chunk.status === "approved") row.approved++;
  }
  return [...rows.values()].sort((a, b) => a.name.localeCompare(b.name));
}

/**
 * The plan frame. Unscoped it reviews every package. Scoped to one package it
 * reads only that package's context and writes only that package's chunks,
 * leaving every other package's chunks and PLAN.md section untouched.
 */
function planFrame(scope: string | undefined, assistant: AdvisoryAssistant): InstructionFrame<AdvisoryPackageSummary> {
  const scoped = scope !== undefined;
  return {
    title: scoped ? `AI advisory: plan for package ${scope}` : "AI advisory: plan",
    noPackagesLine: scoped
      ? `- ${scope}: no advisory findings. Run the advisory pack for it, then stop.`
      : "- No packages have advisory findings. Run the advisory pack, then stop.",
    packageLine: (p) =>
      `- ${p.name}: ${p.findings} finding(s)${p.pending > 0 ? `, ${p.pending} chunk(s) pending` : ""}`,
    rules: ({ ws, genOut }) => {
      const advisoryDir = path.join(genOut, "advisory");
      const contextRule = scoped
        ? `1. Review ONLY package ${scope}: read ONLY ${path.join(advisoryDir, "context", `${scope}.md`)} and the findings in ${path.join(advisoryDir, "findings.json")} whose "package" is ${scope}. Do not open any other package's context file or findings. Open any other file only when you explicitly justify why in PLAN.md.`
        : `1. Read ONLY ${path.join(advisoryDir, "context")}\\*.md (one per package, plus PORTFOLIO.md) and the files listed in ${path.join(advisoryDir, "findings.json")}. Open any other file only when you explicitly justify why in PLAN.md.`;
      const outputRule = scoped
        ? `2. Write two files in ${advisoryDir}: PLAN.md (for the human, explaining each chunk and why) and plan.json (machine-readable, schema below). Every chunk you write starts with status "pending". plan.json is shared by every package: APPEND the new chunks for ${scope} and replace only the existing chunks whose package is ${scope}. Never delete, edit or reorder another package's chunks. In PLAN.md, replace only the section for ${scope} and keep every other section.`
        : `2. Write two files in ${advisoryDir}: PLAN.md (for the human, explaining each chunk and why) and plan.json (machine-readable, schema below). Every chunk in plan.json starts with status "pending".`;
      return [
        contextRule,
        outputRule,
        "3. Classify every finding's home. Each chunk's \"home\" must be one of:",
        "   - emitter: a change to the generator's own emitter code (Ssis.Extract.Codegen). Use this for generated-code improvements.",
        "   - appsettings: a runtime configuration value in appsettings.json.",
        `   - fill: a hand-written fill under ${ws.fillsPath}.`,
        "   - etl-core: the shared runtime library Tools/Etl.Core.",
        `   NEVER propose editing only ${genOut}\\generate\\ to fix something. That tree is regenerated from scratch, so the change would vanish. Every fix to generated code must go through the emitter, appsettings, a fill, or Etl.Core.`,
        "4. Split the work into small, independent chunks. Each chunk must be buildable and testable on its own. Choose the model per chunk:",
        "   - haiku: mechanical, single-file edits with no judgement (renames, config values, comments).",
        "   - sonnet: emitter changes or anything spanning several files.",
        "   - opus: semantic changes, such as anything touching the transaction model, concurrency, or data-loss paths. Also set needsDecision true for these so a human confirms them first.",
        "5. Every perf finding needs a verification method in its chunk: a benchmark re-run with the before/after numbers recorded, or a no-output-diff check against the golden files. A perf claim with no verification is not acceptable.",
        "6. Set behaviourPreserving=false only when the chunk intentionally changes observable behaviour, and then needsDecision must be true.",
        "7. STOP after writing PLAN.md and plan.json. Do not implement any chunk in this phase. Wait for a human to set chunk statuses to \"approved\".",
        "8. Do not commit anything.",
        "",
        "plan.json shape:",
        '{ "generatedAt": "<ISO time>", "inputHash": "<copied from findings.json>", "chunks": [ { "id", "title", "package", "category": "perf|robustness|readability|test", "severity": "info|warning|high", "estimatedGain", "risk": "low|medium|high", "behaviourPreserving", "needsDecision", "home": "emitter|appsettings|fill|etl-core", "model": "haiku|sonnet|opus", "files": [], "instruction", "verification", "status": "pending" } ] }',
      ];
    },
    execution: () => planExecution(assistant),
    steps: ({ genOut }) => [
      scoped
        ? `1. Read the context ${path.join(genOut, "advisory", "context", `${scope}.md`)} and the ${scope} findings in ${path.join(genOut, "advisory", "findings.json")}.`
        : `1. Read the context under ${path.join(genOut, "advisory", "context")} and the findings in ${path.join(genOut, "advisory", "findings.json")}.`,
      "2. Justify and group the findings into chunks. Classify each chunk's home and model as described in the rules.",
      `3. Write ${path.join(genOut, "advisory", "PLAN.md")} and ${path.join(genOut, "advisory", "plan.json")} with every new chunk status set to "pending"${scoped ? `, appending ${scope}'s chunks and leaving other packages' chunks as they are` : ""}.`,
      "4. Report the chunk count by category and model, and any findings you deliberately left out with the reason. Then stop and wait for approval.",
    ],
  };
}

/**
 * The implement frame. Unscoped it implements approved chunks for every package;
 * scoped it implements only the approved chunks whose package is `scope`.
 */
function implementFrame(scope: string | undefined, assistant: AdvisoryAssistant): InstructionFrame<AdvisoryPackageSummary> {
  const scoped = scope !== undefined;
  return {
    title: scoped ? `AI advisory: implement approved chunks for package ${scope}` : "AI advisory: implement approved chunks",
    noPackagesLine: scoped
      ? `- ${scope}: no chunks are approved. Approve its chunks in plan.json first, then stop.`
      : "- No chunks are approved. Approve chunks in plan.json first, then stop.",
    packageLine: (p) => `- ${p.name}: ${p.approved} approved chunk(s)`,
    rules: ({ genOut, ws }) => [
      scoped
        ? `1. Implement ONLY chunks whose status is "approved" and whose package is ${scope} in ${path.join(genOut, "advisory", "plan.json")}. Ignore every other chunk, including other packages' approved chunks, even if they look obvious.`
        : `1. Implement ONLY chunks whose status is "approved" in ${path.join(genOut, "advisory", "plan.json")}. Ignore every other chunk, even if it looks obvious.`,
      "2. One chunk at a time, in the order listed. Finish and verify a chunk before starting the next.",
      "3. Edit only the files the chunk lists, plus any file you explicitly justify. Respect its \"home\": a generator change goes in the emitter, a fill goes under " + ws.fillsPath + ", never a hand edit under generate\\ alone.",
      "4. After each chunk, build and run its verification. Build the solution with dotnet build, and run the tests named in the chunk. For perf chunks, record the before and after numbers.",
      "5. Update that chunk's status in plan.json to \"applied\" on success, or \"failed\" on failure, and write the reason into PLAN.md.",
      "6. STOP on the first failure. Do not continue to later chunks, and do not try to repair a failed chunk by widening its scope.",
      "7. Do not commit anything. Leave the changes for the human to review.",
    ],
    execution: () => implementExecution(assistant),
    steps: ({ genOut }) => [
      scoped
        ? `1. Read ${path.join(genOut, "advisory", "plan.json")} and select the chunks with status "approved" whose package is ${scope}.`
        : `1. Read ${path.join(genOut, "advisory", "plan.json")} and select the chunks with status "approved".`,
      "2. Process the selected chunks as described under Execution: implement, build, run its verification, then set its status to applied or failed.",
      "3. Stop on the first failed chunk and report it.",
      "4. Report: chunks applied, chunks failed (with the reason), and chunks still pending or approved.",
    ],
  };
}

/**
 * Plan phase: the AI reads the context, writes PLAN.md + plan.json, then stops.
 * `scopePackage` limits the instructions to one package; omitted = every package.
 * `assistant` changes only the Execution section.
 */
export function buildAdvisoryPlanInstructions(
  ws: Workspace,
  genOut: string,
  packageNames: string[],
  findingsByPackage: Map<string, number>,
  plan: AdvisoryPlan | null,
  scopePackage?: string,
  assistant: AdvisoryAssistant = "claude",
): AdvisoryInstructions {
  return {
    ...buildAiInstructions(
      ws,
      genOut,
      "advisory-pack",
      summarize(packageNames, findingsByPackage, plan),
      scopePackage === undefined ? undefined : [scopePackage],
      planFrame(scopePackage, assistant),
    ),
    command: advisoryCommand(genOut),
  };
}

/**
 * Implement phase: only runs after a human approved chunks. The AI re-reads
 * plan.json itself to find them. `scopePackage` limits it to one package.
 */
export function buildAdvisoryImplementInstructions(
  ws: Workspace,
  genOut: string,
  packageNames: string[],
  plan: AdvisoryPlan | null,
  scopePackage?: string,
  assistant: AdvisoryAssistant = "claude",
): AdvisoryInstructions {
  return {
    ...buildAiInstructions(
      ws,
      genOut,
      "advisory-pack",
      // Only packages with approved chunks are in scope for implementation.
      summarize(packageNames, new Map(), plan).filter((p) => p.approved > 0),
      scopePackage === undefined ? undefined : [scopePackage],
      implementFrame(scopePackage, assistant),
    ),
    command: advisoryCommand(genOut),
  };
}
