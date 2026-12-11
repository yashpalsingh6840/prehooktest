import { test } from "node:test";
import assert from "node:assert/strict";
import type { Workspace } from "../routes/workspaces.js";
import type { AdvisoryPlan } from "../parsers/advisoryPlan.js";
import {
  buildAdvisoryImplementInstructions,
  buildAdvisoryPlanInstructions,
} from "./advisoryInstructions.js";

const ws = {
  id: "ws1",
  name: "RBC",
  inputPath: "D:\\in",
  outputPath: "D:\\out",
  fillsPath: "D:\\fills",
  framework: "net10.0",
  createdAt: "",
  updatedAt: "",
} as unknown as Workspace;

const GEN_OUT = "D:\\out";

const PLAN: AdvisoryPlan = {
  generatedAt: "2026-12-08T10:00:00Z",
  inputHash: "abc",
  chunks: [
    {
      id: "C1", title: "t", package: "Package_A", category: "perf", severity: "info",
      estimatedGain: "x", risk: "low", behaviourPreserving: true, needsDecision: false,
      home: "emitter", model: "haiku", files: [], instruction: "i", verification: "v",
      tests: { required: false, description: "", files: [] },
      status: "approved",
    },
    {
      id: "C2", title: "t", package: "Package_B", category: "robustness", severity: "high",
      estimatedGain: "x", risk: "high", behaviourPreserving: false, needsDecision: true,
      home: "etl-core", model: "sonnet", files: [], instruction: "i", verification: "v",
      tests: { required: true, description: "round trip", files: ["Package_B.Tests/X.cs"] },
      status: "pending",
    },
  ],
};

test("plan instructions carry the key advisory rules", () => {
  const body = buildAdvisoryPlanInstructions(ws, GEN_OUT, ["Package_A", "Package_B"], new Map([["Package_A", 3]]), PLAN).body;
  assert.match(body, /ONLY .*advisory\\context/);
  assert.match(body, /findings\.json/);
  assert.match(body, /PLAN\.md/);
  assert.match(body, /plan\.json/);
  assert.match(body, /NEVER propose editing only/);
  assert.match(body, /generate\\/);
  assert.match(body, /emitter/);
  assert.match(body, /appsettings/);
  assert.match(body, /etl-core/);
  assert.match(body, /haiku/);
  assert.match(body, /sonnet/);
  assert.match(body, /Never use opus/);
  assert.match(body, /verification method/);
  assert.match(body, /STOP after writing/);
  assert.match(body, /Do not implement/);
});

function withToolEdits<T>(value: string | undefined, fn: () => T): T {
  const prev = process.env.SSISUI_ADVISORY_ALLOW_TOOL_EDITS;
  if (value === undefined) delete process.env.SSISUI_ADVISORY_ALLOW_TOOL_EDITS;
  else process.env.SSISUI_ADVISORY_ALLOW_TOOL_EDITS = value;
  try {
    return fn();
  } finally {
    if (prev === undefined) delete process.env.SSISUI_ADVISORY_ALLOW_TOOL_EDITS;
    else process.env.SSISUI_ADVISORY_ALLOW_TOOL_EDITS = prev;
  }
}

test("by default the plan keeps the AI off the tool's own code", () => {
  const body = withToolEdits(undefined, () =>
    buildAdvisoryPlanInstructions(ws, GEN_OUT, ["Package_A"], new Map(), PLAN).body);
  assert.match(body, /Do NOT create a chunk whose home is "emitter" or "etl-core"/);
  assert.match(body, /For the tool maintainer/);
  assert.match(body, /"home": "appsettings\|fill"/);
  assert.doesNotMatch(body, /emitter\|appsettings\|fill\|etl-core/);
});

test("with SSISUI_ADVISORY_ALLOW_TOOL_EDITS=1 the plan may target the emitter and Etl.Core", () => {
  const body = withToolEdits("1", () =>
    buildAdvisoryPlanInstructions(ws, GEN_OUT, ["Package_A"], new Map(), PLAN).body);
  assert.match(body, /- emitter: a change to the generator's own emitter code/);
  assert.match(body, /emitter\|appsettings\|fill\|etl-core/);
  assert.doesNotMatch(body, /For the tool maintainer/);
});

test("by default implement skips tool chunks and forbids shell file reads", () => {
  const body = withToolEdits(undefined, () =>
    buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A"], PLAN).body);
  assert.match(body, /Do NOT open, search or edit any file under the ssisx tool folder/);
  assert.match(body, /needs the tool maintainer/);
  assert.match(body, /Never use the shell to read or edit files/);
});

test("with SSISUI_ADVISORY_ALLOW_TOOL_EDITS=1 implement may edit the emitter", () => {
  const body = withToolEdits("1", () =>
    buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A"], PLAN).body);
  assert.match(body, /a generator change goes in the emitter/);
  assert.doesNotMatch(body, /needs the tool maintainer/);
});

test("plan instructions summarise per-package counts", () => {
  const body = buildAdvisoryPlanInstructions(ws, GEN_OUT, ["Package_A", "Package_B"], new Map([["Package_A", 3]]), PLAN).body;
  assert.match(body, /- Package_A: 3 finding\(s\)$/m);
  assert.match(body, /Package_B: 0 finding\(s\), 1 chunk\(s\) pending/);
});

test("plan instructions with no packages say so and tell the user to stop", () => {
  const body = buildAdvisoryPlanInstructions(ws, GEN_OUT, [], new Map(), null).body;
  assert.match(body, /No packages have advisory findings/);
});

test("plan command line uses advisory-pack with --out and no --fills", () => {
  const { command } = buildAdvisoryPlanInstructions(ws, GEN_OUT, [], new Map(), null);
  assert.match(command, /advisory-pack --out/);
  assert.doesNotMatch(command, /--fills/);
});

test("implement instructions only touch approved chunks and stop on failure", () => {
  const body = buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A", "Package_B"], PLAN).body;
  assert.match(body, /ONLY chunks whose status is "approved"/);
  assert.match(body, /One chunk at a time/);
  assert.match(body, /build and run its verification|build, run its verification/);
  assert.match(body, /STOP on the first failure/);
  assert.match(body, /set its status to|status in plan\.json to "applied"/);
  assert.match(body, /Do not commit anything/);
  assert.match(body, /Package_A: 1 approved chunk\(s\)/);
});

test("implement instructions with nothing approved tell the user to approve first", () => {
  const body = buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A"], { ...PLAN, chunks: [] }).body;
  assert.match(body, /No chunks are approved/);
});

test("scoped plan instructions review only that package and append only its chunks", () => {
  const body = buildAdvisoryPlanInstructions(ws, GEN_OUT, ["Package_A", "Package_B"], new Map([["Package_A", 3], ["Package_B", 1]]), PLAN, "Package_A").body;
  assert.match(body, /Review ONLY package Package_A/);
  assert.match(body, /context\\Package_A\.md/);
  assert.match(body, /APPEND the new chunks for Package_A/);
  assert.match(body, /Never delete, edit or reorder another package's chunks/);
  assert.doesNotMatch(body, /Read ONLY .*context\\\*\.md/);
  assert.match(body, /Package_A: 3 finding\(s\)/);
  assert.doesNotMatch(body, /Package_B/);
});

test("unscoped plan instructions keep the all-packages wording", () => {
  const body = buildAdvisoryPlanInstructions(ws, GEN_OUT, ["Package_A", "Package_B"], new Map(), PLAN).body;
  assert.match(body, /Read ONLY .*context\\\*\.md/);
  assert.doesNotMatch(body, /Review ONLY package/);
  assert.match(body, /Package_B: 0 finding\(s\)/);
});

test("scoped implement instructions only implement approved chunks of that package", () => {
  const body = buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A", "Package_B"], PLAN, "Package_B").body;
  assert.match(body, /whose package is Package_B/);
  assert.match(body, /whose package is Package_B/);
  assert.doesNotMatch(body, /Package_A/);
});

test("scoped implement with no approved chunk in scope says so", () => {
  const body = buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A", "Package_B"], PLAN, "Package_B").body;
  assert.match(body, /no chunks are approved/);
});

test("scoped implement instructions list only the scoped package's approved count", () => {
  const body = buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A", "Package_B"], PLAN, "Package_A").body;
  assert.match(body, /Package_A: 1 approved chunk\(s\)/);
  assert.doesNotMatch(body, /Package_B/);
});

// --- Assistant-specific execution guidance -----------------------------------

const CORE_PLAN_RULES = [
  /ONLY .*advisory\\context/,
  /NEVER propose editing only/,
  /STOP after writing PLAN\.md and plan\.json/,
  /Do not implement any chunk/,
  /Do not commit anything/,
];
const CORE_IMPLEMENT_RULES = [
  /ONLY chunks whose status is "approved"/,
  /One chunk at a time/,
  /STOP on the first failure/,
  /Do not commit anything/,
];

test("parseAdvisoryAssistant defaults to claude and rejects unknown values", async () => {
  const { parseAdvisoryAssistant } = await import("./advisoryInstructions.js");
  assert.equal(parseAdvisoryAssistant(undefined), "claude");
  assert.equal(parseAdvisoryAssistant("claude"), "claude");
  assert.equal(parseAdvisoryAssistant("copilot"), "copilot");
  assert.equal(parseAdvisoryAssistant("gpt"), null);
  assert.equal(parseAdvisoryAssistant(["copilot"]), null);
});

test("plan instructions: both assistants share every core rule and differ only in Execution", () => {
  const claude = buildAdvisoryPlanInstructions(ws, GEN_OUT, ["Package_A"], new Map([["Package_A", 1]]), PLAN, undefined, "claude").body;
  const copilot = buildAdvisoryPlanInstructions(ws, GEN_OUT, ["Package_A"], new Map([["Package_A", 1]]), PLAN, undefined, "copilot").body;
  for (const rule of CORE_PLAN_RULES) {
    assert.match(claude, rule);
    assert.match(copilot, rule);
  }
  assert.match(claude, /## Execution/);
  assert.match(copilot, /## Execution/);
  assert.doesNotMatch(claude, /model picker/);
  assert.match(copilot, /Copilot model picker/);
  assert.notEqual(claude, copilot);
});

test("implement instructions: Claude delegates per chunk to subagents, Copilot does one chunk per message", () => {
  const claude = buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A", "Package_B"], PLAN, undefined, "claude").body;
  const copilot = buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A", "Package_B"], PLAN, undefined, "copilot").body;
  for (const rule of CORE_IMPLEMENT_RULES) {
    assert.match(claude, rule);
    assert.match(copilot, rule);
  }
  // Claude: subagent per chunk, chosen by the chunk's model.
  assert.match(claude, /subagent/);
  assert.match(claude, /Never run two chunks in parallel/);
  assert.doesNotMatch(claude, /reply "next"/);
  // Copilot: one chunk per message, model picker guidance, wait for "next".
  assert.match(copilot, /ONE chunk per chat message/);
  assert.match(copilot, /Copilot model picker/);
  assert.match(copilot, /reply "next"/);
  assert.doesNotMatch(copilot, /subagent/);
  // Vendor model names are never hardcoded in either body.
  assert.doesNotMatch(copilot, /GPT|Gemini|Claude [A-Za-z]+ \d/);
});

test("the default assistant is claude", () => {
  const implicit = buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A"], PLAN).body;
  const explicit = buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A"], PLAN, undefined, "claude").body;
  assert.equal(implicit, explicit);
});

// --- Focus dimensions, coverage and the tests-with-code rule ------------------

test("parseAdvisoryFocus: absent or empty means every dimension; unknown names are refused", async () => {
  const { parseAdvisoryFocus } = await import("./advisoryInstructions.js");
  const all = ["perf", "robustness", "maintainability", "test"];
  assert.deepEqual(parseAdvisoryFocus(undefined), all);
  assert.deepEqual(parseAdvisoryFocus(""), all);
  assert.deepEqual(parseAdvisoryFocus("perf,test"), ["perf", "test"]);
  assert.deepEqual(parseAdvisoryFocus(["perf", "test,robustness", "perf"]), ["perf", "test", "robustness"]);
  assert.equal(parseAdvisoryFocus("readability"), null);
  assert.equal(parseAdvisoryFocus([1]), null);
});

test("plan instructions with a narrowed focus review ONLY those dimensions and skip the coverage rule", () => {
  const body = buildAdvisoryPlanInstructions(ws, GEN_OUT, ["Package_A"], new Map(), PLAN, undefined, "claude", ["perf"]).body;
  assert.match(body, /Review ONLY these dimensions: perf\./);
  assert.doesNotMatch(body, /Test coverage: read/);
});

test("plan instructions with every dimension include the coverage rule and name the 80% target", () => {
  const body = buildAdvisoryPlanInstructions(ws, GEN_OUT, ["Package_A"], new Map(), PLAN).body;
  assert.match(body, /Review ONLY these dimensions: perf, robustness, maintainability, test\./);
  assert.match(body, /8\. Test coverage: read the "## Test coverage" section/);
  assert.match(body, /below 80/);
  assert.match(body, /lowestMethods/);
  assert.match(body, /category "test", model "haiku"/);
  assert.match(body, /record the blocker under "For the tool maintainer"/);
  const dev = withToolEdits("1", () =>
    buildAdvisoryPlanInstructions(ws, GEN_OUT, ["Package_A"], new Map(), PLAN).body);
  assert.match(dev, /EMITTER chunk/);
});

test("plan instructions require every code-changing chunk to fill tests and coverageImpact", () => {
  const body = buildAdvisoryPlanInstructions(ws, GEN_OUT, ["Package_A"], new Map(), PLAN, undefined, "claude", ["robustness"]).body;
  assert.match(body, /must fill "tests"/);
  assert.match(body, /coverageImpact/);
  assert.match(body, /"category": "perf\|robustness\|maintainability\|test"/);
  assert.doesNotMatch(body, /readability/);
});

test("implement instructions: a code-changing chunk must add its tests and may only be applied if coverage did not drop", () => {
  const body = buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A"], PLAN).body;
  assert.match(body, /MUST add or update the tests named in its "tests" field/);
  assert.match(body, /own coverage did not drop/);
  assert.match(body, /ONLY if the build is clean/);
  assert.match(body, /Record its ownLinePct before and after/);
});

test("implement instructions limit approved chunks to the focused categories", () => {
  const body = buildAdvisoryImplementInstructions(ws, GEN_OUT, ["Package_A"], PLAN, undefined, "claude", ["test"]).body;
  assert.match(body, /category is in this focus: test\./);
  assert.match(body, /stays approved and is reported/);
});
