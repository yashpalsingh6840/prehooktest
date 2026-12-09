import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { staleSummaries } from "./gateReports.js";

function write(file: string, text: string, mtimeMs: number) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, text);
  const t = new Date(mtimeMs);
  fs.utimesSync(file, t, t);
}

const T = 1_700_000_000_000;

function ws() {
  const out = fs.mkdtempSync(path.join(os.tmpdir(), "stale-"));
  const gr = path.join(out, "gate_reports", "P");
  write(path.join(gr, "gates", "P.gate1.json"), "{}", T);
  return { out, gr };
}

test("a package with gates and no final summary is stale (missing)", () => {
  const { out } = ws();
  assert.deepEqual(
    staleSummaries(out).map((s) => [s.package, s.reason]),
    [["P", "missing"]],
  );
});

test("a final summary newer than every input is fresh", () => {
  const { out, gr } = ws();
  write(path.join(gr, "final_review", "P.final-summary.json"), "{}", T + 1000);
  assert.deepEqual(staleSummaries(out), []);
});

test("an AI review written after the final summary makes it stale (the case that hid reviews from Resolve)", () => {
  const { out, gr } = ws();
  write(path.join(gr, "final_review", "P.final-summary.json"), "{}", T + 1000);
  write(path.join(gr, "ai_context", "P.ai-review.json"), "[]", T + 5000);
  const stale = staleSummaries(out);
  assert.equal(stale.length, 1);
  assert.equal(stale[0].reason, "older");
  assert.equal(stale[0].inputsAt, T + 5000);
});

test("re-validating (a newer gate report) also makes the summary stale", () => {
  const { out, gr } = ws();
  write(path.join(gr, "final_review", "P.final-summary.json"), "{}", T + 1000);
  write(path.join(gr, "gates", "P.gate2.json"), "{}", T + 2000);
  assert.equal(staleSummaries(out)[0].reason, "older");
});

test("a workspace with no validated package has nothing stale", () => {
  const out = fs.mkdtempSync(path.join(os.tmpdir(), "stale-"));
  assert.deepEqual(staleSummaries(out), []);
});
