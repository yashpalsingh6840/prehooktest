import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { parseResolvePlan, readResolvePlan, resolvePlanPath, updateResolveChunkStatus } from "./resolvePlan.js";

const chunk = (over: Record<string, unknown> = {}) => ({
  id: "c1",
  title: "Fix the tenure fill",
  package: "P",
  findingKeys: ["P|DER_Enrich"],
  route: "fill",
  model: "sonnet",
  files: ["P/DER_Enrich.Fills.cs"],
  instruction: "do it",
  verification: "tests pass",
  status: "pending",
  ...over,
});

function planDir(plan: unknown) {
  const gen = fs.mkdtempSync(path.join(os.tmpdir(), "rplan-"));
  fs.mkdirSync(path.join(gen, "resolve"), { recursive: true });
  fs.writeFileSync(resolvePlanPath(gen), typeof plan === "string" ? plan : JSON.stringify(plan));
  return gen;
}

test("parseResolvePlan accepts a well-formed plan and rejects an unknown route", () => {
  assert.equal(parseResolvePlan(JSON.stringify({ chunks: [chunk()] })).ok, true);
  const bad = parseResolvePlan(JSON.stringify({ chunks: [chunk({ route: "patch-generated-code" })] }));
  assert.equal(bad.ok, false);
  assert.equal(parseResolvePlan("not json").ok, false);
});

test("readResolvePlan: absent is not an error", () => {
  const gen = fs.mkdtempSync(path.join(os.tmpdir(), "rplan-"));
  assert.deepEqual(readResolvePlan(gen), { available: false, plan: null, error: null });
});

test("readResolvePlan reports a malformed plan instead of throwing", () => {
  const r = readResolvePlan(planDir({ chunks: [{ id: "x" }] }));
  assert.equal(r.available, true);
  assert.equal(r.plan, null);
  assert.ok(r.error && r.error.issues.length > 0);
});

test("updateResolveChunkStatus changes only the chunk's status and keeps unknown fields", () => {
  const gen = planDir({ extra: 1, chunks: [chunk({ future: "kept" }), chunk({ id: "c2" })] });
  const r = updateResolveChunkStatus(gen, "c1", "approved");
  assert.equal(r.ok, true);
  const raw = JSON.parse(fs.readFileSync(resolvePlanPath(gen), "utf8"));
  assert.equal(raw.extra, 1);
  assert.equal(raw.chunks[0].status, "approved");
  assert.equal(raw.chunks[0].future, "kept");
  assert.equal(raw.chunks[1].status, "pending");
});

test("updateResolveChunkStatus refuses an applied chunk and an unknown one", () => {
  const gen = planDir({ chunks: [chunk({ status: "applied" })] });
  const applied = updateResolveChunkStatus(gen, "c1", "pending");
  assert.equal(applied.ok === false && applied.reason, "chunk-applied");
  const missing = updateResolveChunkStatus(gen, "nope", "approved");
  assert.equal(missing.ok === false && missing.reason, "chunk-not-found");
  const none = updateResolveChunkStatus(fs.mkdtempSync(path.join(os.tmpdir(), "rplan-")), "c1", "approved");
  assert.equal(none.ok === false && none.reason, "no-plan");
});

test("parseResolvePlan treats null optional fields as absent", () => {
  const r = parseResolvePlan(
    JSON.stringify({ chunks: [{ ...chunk(), proposedNote: null, proposedRule: null, result: null }] }),
  );
  assert.equal(r.ok, true);
  if (r.ok) {
    assert.equal(r.plan.chunks[0].proposedNote, undefined);
    assert.equal(r.plan.chunks[0].proposedRule, undefined);
  }
});
