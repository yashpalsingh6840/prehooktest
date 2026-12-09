import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import type { Workspace } from "../routes/workspaces.js";
import { ensureFreshSummary, type RefreshDeps } from "./summaryRefresh.js";

const T = 1_700_000_000_000;

function write(file: string, text: string, mtimeMs: number) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, text);
  const t = new Date(mtimeMs);
  fs.utimesSync(file, t, t);
}

/** A workspace whose AI review is newer than its final summary. */
function staleWs(id: string) {
  const out = fs.mkdtempSync(path.join(os.tmpdir(), "refresh-"));
  const gr = path.join(out, "gate_reports", "P");
  write(path.join(gr, "gates", "P.gate1.json"), "{}", T);
  write(path.join(gr, "final_review", "P.final-summary.json"), "{}", T + 1000);
  write(path.join(gr, "ai_context", "P.ai-review.json"), "[]", T + 5000);
  return { ws: { id, outputPath: out } as unknown as Workspace, gr };
}

function deps(over: Partial<RefreshDeps> & { calls?: string[] } = {}): RefreshDeps {
  const calls = over.calls ?? [];
  return {
    startRun: (_w, step) => {
      calls.push(step);
      return { id: "run1", status: "running" } as never;
    },
    getRun: () => ({ status: "running" }),
    listRuns: () => [],
    ...over,
  };
}

test("a stale summary starts Final Summary once and reports it as refreshing", () => {
  const { ws } = staleWs("w1");
  const calls: string[] = [];
  const d = deps({ calls });
  const a = ensureFreshSummary(ws, d);
  assert.equal(a.state, "refreshing");
  assert.equal(a.runId, "run1");
  // Polled again while it runs: no second run.
  const b = ensureFreshSummary(ws, d);
  assert.equal(b.state, "refreshing");
  assert.deepEqual(calls, ["final-summary"]);
});

test("it waits instead of starting alongside another running run", () => {
  const { ws } = staleWs("w2");
  const calls: string[] = [];
  const r = ensureFreshSummary(ws, deps({ calls, listRuns: () => [{ status: "running" }] }));
  assert.equal(r.state, "waiting");
  assert.deepEqual(calls, []);
});

test("a fresh summary does nothing", () => {
  const { ws, gr } = staleWs("w3");
  write(path.join(gr, "final_review", "P.final-summary.json"), "{}", T + 9000);
  const calls: string[] = [];
  const r = ensureFreshSummary(ws, deps({ calls }));
  assert.equal(r.state, "fresh");
  assert.deepEqual(calls, []);
});

test("when the run ends and the summary is still old it reports failed and does not retry in a loop", () => {
  const { ws } = staleWs("w4");
  const calls: string[] = [];
  const d = deps({ calls });
  ensureFreshSummary(ws, d);
  const after = ensureFreshSummary(ws, { ...d, getRun: () => ({ status: "failed" }) });
  assert.equal(after.state, "failed");
  assert.match(after.message ?? "", /still older/);
  ensureFreshSummary(ws, { ...d, getRun: () => ({ status: "failed" }) });
  assert.deepEqual(calls, ["final-summary"]);
});

test("a start error is reported as failed, once", () => {
  const { ws } = staleWs("w5");
  let n = 0;
  const d = deps({
    startRun: () => {
      n++;
      throw new Error("no validator");
    },
  });
  const a = ensureFreshSummary(ws, d);
  assert.equal(a.state, "failed");
  assert.match(a.message ?? "", /no validator/);
  ensureFreshSummary(ws, d);
  assert.equal(n, 1);
});

test("a different staleness (a newer review) is attempted again", () => {
  const { ws, gr } = staleWs("w6");
  const calls: string[] = [];
  const d = deps({ calls });
  ensureFreshSummary(ws, d);
  write(path.join(gr, "ai_context", "P.ai-review.json"), '[{"component":"X"}]', T + 8000);
  ensureFreshSummary(ws, { ...d, getRun: () => ({ status: "success" }) });
  assert.deepEqual(calls, ["final-summary", "final-summary"]);
});

test("scoping to another package ignores this package's staleness", () => {
  const { ws } = staleWs("w7");
  const calls: string[] = [];
  const r = ensureFreshSummary(ws, deps({ calls }), (p) => p === "Other");
  assert.equal(r.state, "fresh");
  assert.deepEqual(calls, []);
});

test("a review that is not complete JSON is not merged and no run is started; it clears once complete", () => {
  const { ws, gr } = staleWs("w8");
  const review = path.join(gr, "ai_context", "P.ai-review.json");
  write(review, '[{"component":"X","verd', T + 9000);
  const calls: string[] = [];
  const r = ensureFreshSummary(ws, deps({ calls }));
  assert.equal(r.state, "failed");
  assert.match(r.message ?? "", /not complete JSON/);
  assert.deepEqual(calls, []);

  write(review, '[{"component":"X","verdict":"Match"}]', T + 9500);
  const r2 = ensureFreshSummary(ws, deps({ calls }));
  assert.equal(r2.state, "refreshing");
  assert.deepEqual(calls, ["final-summary"]);
});
