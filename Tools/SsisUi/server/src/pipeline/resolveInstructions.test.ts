import test from "node:test";
import assert from "node:assert/strict";
import type { Workspace } from "../routes/workspaces.js";
import type { ResolvePlan } from "../parsers/resolvePlan.js";
import type { ResolveFinding } from "./resolveContext.js";
import { buildResolveInstructions, summarizeResolve } from "./resolveInstructions.js";

const ws = {
  id: "w",
  name: "demo",
  outputPath: "D:\\out",
  fillsPath: "D:\\out\\fills",
  framework: "net10.0",
} as unknown as Workspace;
const GEN = "D:\\out\\gen";

function finding(pkg: string, component: string, category: ResolveFinding["category"]): ResolveFinding {
  return {
    key: `${pkg}|${component}`,
    package: pkg,
    component,
    componentClassId: null,
    category,
    categoryReason: "r",
    tier1Verdict: "Unverifiable",
    tier1Detail: null,
    tier2Verdict: null,
    tier2Rationale: null,
    relatedGaps: [],
    paths: { validatorPacket: "p", generated: "g", fills: "f" },
  };
}

const plan = (chunks: Partial<ResolvePlan["chunks"][number]>[]): ResolvePlan => ({
  chunks: chunks.map((c, i) => ({
    id: `c${i}`,
    title: "t",
    package: "A",
    findingKeys: [],
    route: "fill",
    model: "sonnet",
    files: [],
    instruction: "",
    verification: "",
    status: "pending",
    ...c,
  })) as ResolvePlan["chunks"],
});

const findings = [finding("A", "X", "new"), finding("A", "Y", "unreviewed"), finding("B", "Z", "known")];

test("summarizeResolve counts open findings by category and chunks by status", () => {
  const rows = summarizeResolve(["A", "B", "C"], findings, plan([{ status: "approved" }, { package: "B" }]));
  const a = rows.find((r) => r.name === "A")!;
  assert.deepEqual(a.open, { new: 1, unreviewed: 1, known: 0 });
  assert.equal(a.approved, 1);
  assert.equal(rows.find((r) => r.name === "B")!.pending, 1);
});

test("plan prompt: every route and the never-write list are present", () => {
  const sum = summarizeResolve(["A", "B"], findings, null);
  const body = buildResolveInstructions(ws, GEN, "plan", sum, undefined, "claude").body;
  for (const route of ["fill", "decision", "accept", "config", "tool-gap", "validator-rule", "rerun-review"]) {
    assert.match(body, new RegExp(`- ${route}:`));
  }
  assert.match(body, /NEVER write to: D:\\out\\gen\\generate\\/);
  assert.match(body, /gate_reports/);
  // a tool-gap chunk also carries the C# port of the missing SSIS behaviour
  assert.match(body, /<chunkId>\.port\.cs/);
  assert.match(body, /Do not implement any chunk in this phase/);
  assert.match(body, /Scope: all packages/);
});

test("plan prompt scoped to one package reads only that package's context", () => {
  const sum = summarizeResolve(["A", "B"], findings, null);
  const body = buildResolveInstructions(ws, GEN, "plan", sum, "A", "copilot").body;
  assert.match(body, /Scope: work ONLY on the packages listed below/);
  assert.match(body, /resolve\\context\\A\.md/);
  assert.doesNotMatch(body, /- B:/);
  assert.match(body, /APPEND the chunks for A/);
  assert.match(body, /cannot spawn agents/); // copilot execution
});

test("implement prompt lists only packages with approved chunks and leaves human routes alone", () => {
  const sum = summarizeResolve(["A", "B"], findings, plan([{ status: "approved" }, { package: "B" }]));
  const body = buildResolveInstructions(ws, GEN, "implement", sum, undefined, "claude").body;
  assert.match(body, /- A: 1 approved chunk\(s\)/);
  assert.doesNotMatch(body, /- B: /);
  assert.match(body, /routes accept, validator-rule and rerun-review are completed by a person/);
  assert.match(body, /apply-fills/);
  assert.match(body, /re-run Validation/);
});

test("implement prompt with nothing approved says so", () => {
  const sum = summarizeResolve(["A"], findings, plan([{}]));
  const body = buildResolveInstructions(ws, GEN, "implement", sum, undefined, "claude").body;
  assert.match(body, /No chunks are approved/);
});

test("plan prompt checks findings.json first: no plan while the summary is stale or findings are unreviewed", () => {
  const sum = summarizeResolve(["A", "B"], findings, null);
  const body = buildResolveInstructions(ws, GEN, "plan", sum, undefined, "claude").body;
  assert.match(body, /0\. FIRST read D:\\out\\gen\\resolve\\findings\.json/);
  assert.match(body, /"summaryStale" is not empty/);
  assert.match(body, /"unreviewed" is not empty/);
  assert.match(body, /write NO plan/);
});

test("implement prompt refuses a plan whose findings hash no longer matches", () => {
  const sum = summarizeResolve(["A"], findings, plan([{ status: "approved" }]));
  const body = buildResolveInstructions(ws, GEN, "implement", sum, undefined, "claude").body;
  assert.match(body, /"packageHashes" in D:\\out\\gen\\resolve\\findings\.json with its entry in "packageHashes" in D:\\out\\gen\\resolve\\plan\.json/);
  assert.match(body, /implement NOTHING/);
  assert.doesNotMatch(body, /then final-summary/);
});
