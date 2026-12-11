import path from "node:path";
import type { Workspace } from "../routes/workspaces.js";
import {
  ADVISORY_COVERAGE_TARGET,
  ADVISORY_FOCUS,
  type AdvisoryFocus,
  type AdvisoryPlan,
} from "../parsers/advisoryPlan.js";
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

/** Every review dimension; the default focus. */
export const ALL_ADVISORY_FOCUS: readonly AdvisoryFocus[] = ADVISORY_FOCUS;

/**
 * Parses `?focus=perf,test` (a comma list, or a repeated query key). Absent or
 * empty means every dimension. An unknown name is refused (null) rather than
 * silently dropped, so a typo never narrows or widens the review unnoticed.
 */
export function parseAdvisoryFocus(raw: unknown): AdvisoryFocus[] | null {
  if (raw === undefined) return [...ALL_ADVISORY_FOCUS];
  let parts: string[];
  if (typeof raw === "string") parts = [raw];
  else if (Array.isArray(raw) && raw.every((r) => typeof r === "string")) parts = raw as string[];
  else return null;
  const names = parts
    .flatMap((p) => p.split(","))
    .map((p) => p.trim())
    .filter((p) => p.length > 0);
  if (names.length === 0) return [...ALL_ADVISORY_FOCUS];
  const out: AdvisoryFocus[] = [];
  for (const name of names) {
    if (!(ADVISORY_FOCUS as readonly string[]).includes(name)) return null;
    if (!out.includes(name as AdvisoryFocus)) out.push(name as AdvisoryFocus);
  }
  return out;
}

const FOCUS_LABEL: Record<AdvisoryFocus, string> = {
  perf: "perf",
  robustness: "robustness",
  maintainability: "maintainability",
  test: "test",
};

function focusRule(focus: readonly AdvisoryFocus[]): string {
  return `2. Review ONLY these dimensions: ${focus.map((f) => FOCUS_LABEL[f]).join(", ")}. Do not propose a chunk in any other category, even if you notice a problem in one.`;
}

/**
 * Whether the AI may plan and implement changes to the ssisx tool itself (the generator
 * emitter and Etl.Core). Off by default: a client works on their SSIS packages, so every
 * chunk must land in a fill or appsettings. The tool's own developers set
 * SSISUI_ADVISORY_ALLOW_TOOL_EDITS=1 to get the old behaviour.
 */
export function toolEditsAllowed(): boolean {
  return process.env.SSISUI_ADVISORY_ALLOW_TOOL_EDITS === "1";
}

const MODEL_PICKER_GUIDE =
  'for "haiku" pick a small, fast model; for "sonnet" a mid-tier model. Never use opus';

export function planExecution(assistant: AdvisoryAssistant): string[] {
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

export function implementExecution(assistant: AdvisoryAssistant): string[] {
  if (assistant === "claude") {
    return [
      'Delegate each selected chunk to a subagent. For each chunk, in order, start ONE subagent with the Agent tool and choose its model from the chunk\'s "model" field (haiku or sonnet). Give it the chunk\'s full plan.json entry, the Rules above and the verification it must run.',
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

function homeRules(fillsPath: string, genOut: string): string[] {
  const never = `   NEVER propose editing only ${genOut}\\generate\\ to fix something. That tree is regenerated from scratch, so the change would vanish.`;
  if (toolEditsAllowed()) {
    return [
      "4. Classify every finding's home. Each chunk's \"home\" must be one of:",
      "   - emitter: a change to the generator's own emitter code (Ssis.Extract.Codegen). Use this for generated-code improvements.",
      "   - appsettings: a runtime configuration value in appsettings.json.",
      `   - fill: a hand-written fill under ${fillsPath}.`,
      "   - etl-core: the shared runtime library Tools/Etl.Core.",
      `${never} Every fix to generated code must go through the emitter, appsettings, a fill, or Etl.Core.`,
    ];
  }
  return [
    "4. Classify every finding's home. These packages are being fixed, not the ssisx tool, so every chunk's \"home\" must be one of:",
    "   - appsettings: a runtime configuration value in appsettings.json.",
    `   - fill: a hand-written fill under ${fillsPath}. Tests for a package go here too, as fills under ${path.join(fillsPath, "<Package>", "Tests")}.`,
    `${never} Every fix must go through appsettings or a fill.`,
    "   Do NOT create a chunk whose home is \"emitter\" or \"etl-core\", and do not read the ssisx tool's own source to plan one. If a finding can only be fixed by changing the generator or Etl.Core, list it under a \"For the tool maintainer\" heading in PLAN.md with the finding and why, and leave it out of plan.json.",
  ];
}

/**
 * The plan frame. Unscoped it reviews every package. Scoped to one package it
 * reads only that package's context and writes only that package's chunks,
 * leaving every other package's chunks and PLAN.md section untouched.
 */
function planFrame(
  scope: string | undefined,
  assistant: AdvisoryAssistant,
  focus: readonly AdvisoryFocus[],
): InstructionFrame<AdvisoryPackageSummary> {
  const scoped = scope !== undefined;
  const testFocus = focus.includes("test");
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
        ? `3. Write two files in ${advisoryDir}: PLAN.md (for the human, explaining each chunk and why) and plan.json (machine-readable, schema below). Every chunk you write starts with status "pending". plan.json is shared by every package: APPEND the new chunks for ${scope} and replace only the existing chunks whose package is ${scope}. Never delete, edit or reorder another package's chunks. In PLAN.md, replace only the section for ${scope} and keep every other section.`
        : `3. Write two files in ${advisoryDir}: PLAN.md (for the human, explaining each chunk and why) and plan.json (machine-readable, schema below). Every chunk in plan.json starts with status "pending".`;
      const coverageRule = `8. Test coverage: read the "## Test coverage" section of ${scoped ? path.join(advisoryDir, "context", `${scope}.md`) : path.join(advisoryDir, "context", "<Package>.md")} and ${path.join(advisoryDir, "coverage.json")} (target ${ADVISORY_COVERAGE_TARGET}%). For every package whose ownLinePct is below ${ADVISORY_COVERAGE_TARGET}, propose test chunks (category "test", model "haiku") that name the exact uncovered methods from that package's lowestMethods, one chunk per package. A package with no coverage number yet (null) gets no chunk; say so in PLAN.md. When coverage is blocked structurally (a script seam, real file I/O, a Lookup preload with no fake override), do NOT pile on tests: ${toolEditsAllowed() ? 'propose an EMITTER chunk (home "emitter") that removes the blocker instead.' : 'record the blocker under "For the tool maintainer" in PLAN.md instead of a chunk.'}`;
      const testsRule = `9. Every chunk that adds or changes code must fill "tests": {"required": true, "description": "which test proves the change", "files": [the test files it adds or updates]} and "coverageImpact": a one-line prediction of the package's own-code coverage change. A chunk that changes no code sets tests.required to false.`;
      return [
        contextRule,
        focusRule(focus),
        outputRule,
        ...homeRules(ws.fillsPath, genOut),
        "5. Split the work into small, independent chunks. Each chunk must be buildable and testable on its own. Choose the model per chunk (haiku or sonnet only. Never use opus):",
        "   - haiku: mechanical, single-file edits with no judgement (renames, config values, comments).",
        "   - sonnet: emitter changes or anything spanning several files.",
        "   - Semantic changes, such as anything touching the transaction model, concurrency, or data-loss paths, also use sonnet, but set needsDecision true so a human confirms them first.",
        // Benchmark requirement parked for now; re-enable when the benchmark environment is part of the advisory flow:
        // "6. Every perf finding needs a verification method in its chunk: a benchmark re-run with the before/after numbers recorded, or a no-output-diff check against the golden files. A perf claim with no verification is not acceptable.",
        "6. Every perf finding needs a verification method in its chunk: a no-output-diff check against the golden files, or the package's existing tests passing. Do NOT require benchmark numbers or a benchmark run; state the expected gain as an estimate only. A perf claim with no verification is not acceptable.",
        "7. Set behaviourPreserving=false only when the chunk intentionally changes observable behaviour, and then needsDecision must be true.",
        ...(testFocus ? [coverageRule] : []),
        testsRule,
        "10. STOP after writing PLAN.md and plan.json. Do not implement any chunk in this phase. Wait for a human to set chunk statuses to \"approved\".",
        "11. Do not commit anything.",
        "",
        "plan.json shape:",
        `{ "generatedAt": "<ISO time>", "inputHash": "<copied from findings.json>", "chunks": [ { "id", "title", "package", "category": "perf|robustness|maintainability|test", "severity": "info|warning|high", "estimatedGain", "risk": "low|medium|high", "behaviourPreserving", "needsDecision", "home": "${toolEditsAllowed() ? "emitter|appsettings|fill|etl-core" : "appsettings|fill"}", "model": "haiku|sonnet", "files": [], "instruction", "verification", "tests": { "required": true, "description", "files": [] }, "coverageImpact", "status": "pending" } ] }`,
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

function implementHomeRules(fillsPath: string, genOut: string): string[] {
  if (toolEditsAllowed()) {
    return [
      "4. Edit only the files the chunk lists, plus any file you explicitly justify. Respect its \"home\": a generator change goes in the emitter, a fill goes under " + fillsPath + ", never a hand edit under generate\\ alone.",
    ];
  }
  return [
    "4. Edit only the files the chunk lists, plus any file you explicitly justify. Respect its \"home\": implement chunks whose home is \"fill\" (under " + fillsPath + ") or \"appsettings\". Never hand-edit under generate\\ alone, because it is regenerated.",
    "   A chunk whose home is \"emitter\" or \"etl-core\" changes the tool itself, not these packages. Do NOT open, search or edit any file under the ssisx tool folder (Ssis.Extract.Codegen, Etl.Core, or any other Tools\\ source) to implement it. Leave its status \"approved\", skip it, and list it in your report as \"needs the tool maintainer\". Read only the chunk's listed files, the package files under " + genOut + ", and the fills folder.",
    "   Never use the shell to read or edit files. Use your file Read, Grep and Edit tools, and use the shell only to build and run tests.",
  ];
}

/**
 * The implement frame. Unscoped it implements approved chunks for every package;
 * scoped it implements only the approved chunks whose package is `scope`.
 */
function implementFrame(
  scope: string | undefined,
  assistant: AdvisoryAssistant,
  focus: readonly AdvisoryFocus[],
): InstructionFrame<AdvisoryPackageSummary> {
  const scoped = scope !== undefined;
  const focusNames = focus.map((f) => FOCUS_LABEL[f]).join(", ");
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
      `2. Only chunks whose category is in this focus: ${focusNames}. An approved chunk outside it stays approved and is reported, not implemented.`,
      "3. One chunk at a time, in the order listed. Finish and verify a chunk before starting the next.",
      ...implementHomeRules(ws.fillsPath, genOut),
      "5. A chunk that adds or changes code MUST add or update the tests named in its \"tests\" field in the same chunk. Then build, run the package's tests, and re-run the coverage step for the touched package. Record its ownLinePct before and after in the chunk's result note in PLAN.md.",
      "6. Set the chunk's status to \"applied\" ONLY if the build is clean, the tests pass AND the package's own coverage did not drop. Otherwise set it to \"failed\" and write the reason into PLAN.md. Perf chunks also record their before and after numbers.",
      "7. STOP on the first failure. Do not continue to later chunks, and do not try to repair a failed chunk by widening its scope.",
      "8. Do not commit anything. Leave the changes for the human to review.",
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
  focus: readonly AdvisoryFocus[] = ALL_ADVISORY_FOCUS,
): AdvisoryInstructions {
  return {
    ...buildAiInstructions(
      ws,
      genOut,
      "advisory-pack",
      summarize(packageNames, findingsByPackage, plan),
      scopePackage === undefined ? undefined : [scopePackage],
      planFrame(scopePackage, assistant, focus),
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
  focus: readonly AdvisoryFocus[] = ALL_ADVISORY_FOCUS,
): AdvisoryInstructions {
  return {
    ...buildAiInstructions(
      ws,
      genOut,
      "advisory-pack",
      // Only packages with approved chunks are in scope for implementation.
      summarize(packageNames, new Map(), plan).filter((p) => p.approved > 0),
      scopePackage === undefined ? undefined : [scopePackage],
      implementFrame(scopePackage, assistant, focus),
    ),
    command: advisoryCommand(genOut),
  };
}
