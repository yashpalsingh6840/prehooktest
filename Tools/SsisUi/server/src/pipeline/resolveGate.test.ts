import test from "node:test";
import assert from "node:assert/strict";
import type { ResolveFinding } from "./resolveContext.js";
import type { RefreshState } from "./summaryRefresh.js";
import { blockedBody, computeResolveBlock, planAnywayNote } from "./resolveGate.js";

const fresh: RefreshState = { state: "fresh", stale: [], message: null, runId: null };

function f(pkg: string, name: string, category: ResolveFinding["category"]): ResolveFinding {
  return {
    key: `${pkg}|${name}`,
    package: pkg,
    component: name,
    componentClassId: null,
    category,
    categoryReason: "",
    tier1Verdict: null,
    tier1Detail: null,
    tier2Verdict: null,
    tier2Rationale: null,
    relatedGaps: [],
    paths: { validatorPacket: "", generated: "", fills: "" },
  };
}

test("the plan is blocked while findings are refreshing or waiting", () => {
  for (const state of ["refreshing", "waiting"] as const) {
    const b = computeResolveBlock({ phase: "plan", refresh: { ...fresh, state, message: "m" }, findings: [], allowUnreviewed: false });
    assert.equal(b?.code, "refreshing");
  }
});

test("the plan is blocked when the refresh failed", () => {
  const b = computeResolveBlock({ phase: "plan", refresh: { ...fresh, state: "failed", message: "boom" }, findings: [], allowUnreviewed: true });
  assert.equal(b?.code, "refresh-failed");
  assert.equal(b?.message, "boom");
});

test("unreviewed findings block the plan and name the packages", () => {
  const b = computeResolveBlock({
    phase: "plan",
    refresh: fresh,
    findings: [f("B", "x", "unreviewed"), f("A", "y", "unreviewed"), f("A", "z", "unreviewed"), f("A", "w", "new")],
    allowUnreviewed: false,
  });
  assert.equal(b?.code, "needs-ai-review");
  assert.deepEqual(b?.packages, [
    { name: "A", count: 2 },
    { name: "B", count: 1 },
  ]);
  assert.match(b?.message ?? "", /3 finding\(s\)/);
});

test("planning anyway is allowed for unreviewed findings, but never while refreshing", () => {
  const findings = [f("A", "y", "unreviewed")];
  assert.equal(computeResolveBlock({ phase: "plan", refresh: fresh, findings, allowUnreviewed: true }), null);
  assert.equal(
    computeResolveBlock({ phase: "plan", refresh: { ...fresh, state: "refreshing" }, findings, allowUnreviewed: true })?.code,
    "refreshing",
  );
});

test("reviewed findings (new/known) do not block; implement is never blocked", () => {
  assert.equal(computeResolveBlock({ phase: "plan", refresh: fresh, findings: [f("A", "y", "new"), f("A", "z", "known")], allowUnreviewed: false }), null);
  assert.equal(
    computeResolveBlock({ phase: "implement", refresh: { ...fresh, state: "failed" }, findings: [f("A", "y", "unreviewed")], allowUnreviewed: false }),
    null,
  );
});

test("the blocked body tells the assistant not to write a plan", () => {
  const b = computeResolveBlock({ phase: "plan", refresh: fresh, findings: [f("A", "y", "unreviewed")], allowUnreviewed: false })!;
  assert.match(blockedBody(b), /Do not write RESOLVE-PLAN\.md or plan\.json/);
});

test("plan anyway adds a note only when findings lack a review, so rule 0 does not stop the assistant", () => {
  const g = { by: "Asha", reason: "review is a day away" };
  assert.equal(planAnywayNote([f("A", "y", "new")], g), null);
  const note = planAnywayNote([f("A", "y", "unreviewed"), f("A", "z", "unreviewed")], g);
  assert.match(note ?? "", /2 finding\(s\)/);
  assert.match(note ?? "", /Asha/);
  assert.match(note ?? "", /review is a day away/);
  // The unreviewed findings are left out of the plan, not given placeholder chunks.
  assert.match(note ?? "", /NO chunk for them/);
});
