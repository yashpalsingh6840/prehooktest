import { test } from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import {
  parseAdvisoryPlan,
  readAdvisoryFindings,
  readAdvisoryPlan,
  updateAdvisoryChunkStatus,
} from "./advisoryPlan.js";

const VALID_CHUNK = {
  id: "C1",
  title: "Cache the lookup",
  package: "Package_Transforms",
  category: "perf",
  severity: "warning",
  estimatedGain: "~20% on 1M rows",
  risk: "low",
  behaviourPreserving: true,
  needsDecision: false,
  home: "emitter",
  model: "sonnet",
  files: ["Tools/SsisExtractor/src/Ssis.Extract.Codegen/LookupCacheEmitter.cs"],
  instruction: "Preload once.",
  verification: "Re-run bench; no golden diff.",
  status: "pending",
};

const VALID_PLAN = {
  generatedAt: "2026-12-08T10:00:00Z",
  inputHash: "abc123",
  chunks: [VALID_CHUNK],
};

test("parseAdvisoryPlan accepts a valid plan", () => {
  const r = parseAdvisoryPlan(JSON.stringify(VALID_PLAN));
  assert.equal(r.ok, true);
  if (r.ok) {
    assert.equal(r.plan.chunks.length, 1);
    assert.equal(r.plan.chunks[0].home, "emitter");
  }
});

test("parseAdvisoryPlan reports invalid JSON as a malformed error, without throwing", () => {
  const r = parseAdvisoryPlan("{ not json");
  assert.equal(r.ok, false);
  if (!r.ok) {
    assert.equal(r.error.kind, "malformed");
    assert.match(r.error.message, /not valid JSON/);
    assert.deepEqual(r.error.issues, []);
  }
});

test("parseAdvisoryPlan lists schema issues with their field paths", () => {
  const bad = { ...VALID_PLAN, chunks: [{ ...VALID_CHUNK, home: "wherever", status: "done" }] };
  const r = parseAdvisoryPlan(JSON.stringify(bad));
  assert.equal(r.ok, false);
  if (!r.ok) {
    const paths = r.error.issues.map((i) => i.path);
    assert.ok(paths.includes("chunks.0.home"));
    assert.ok(paths.includes("chunks.0.status"));
  }
});

test("parseAdvisoryPlan rejects a chunk missing a required field", () => {
  const { verification: _omit, ...noVerification } = VALID_CHUNK;
  const r = parseAdvisoryPlan(JSON.stringify({ ...VALID_PLAN, chunks: [noVerification] }));
  assert.equal(r.ok, false);
  if (!r.ok) assert.ok(r.error.issues.some((i) => i.path === "chunks.0.verification"));
});

test("readAdvisoryPlan returns available:false when plan.json is absent", () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "advplan-missing-"));
  const r = readAdvisoryPlan(dir);
  assert.deepEqual(r, { available: false, plan: null, error: null });
  fs.rmSync(dir, { recursive: true, force: true });
});

test("readAdvisoryPlan reads and validates advisory/plan.json under outDir", () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "advplan-ok-"));
  fs.mkdirSync(path.join(dir, "advisory"));
  fs.writeFileSync(path.join(dir, "advisory", "plan.json"), JSON.stringify(VALID_PLAN));
  const r = readAdvisoryPlan(dir);
  assert.equal(r.available, true);
  assert.equal(r.plan?.inputHash, "abc123");
  assert.equal(r.error, null);
  fs.rmSync(dir, { recursive: true, force: true });
});

test("readAdvisoryPlan surfaces a malformed file as an error, not a crash", () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "advplan-bad-"));
  fs.mkdirSync(path.join(dir, "advisory"));
  fs.writeFileSync(path.join(dir, "advisory", "plan.json"), "[]");
  const r = readAdvisoryPlan(dir);
  assert.equal(r.available, true);
  assert.equal(r.plan, null);
  assert.equal(r.error?.kind, "malformed");
  fs.rmSync(dir, { recursive: true, force: true });
});

function tempOut(planJson?: string, findingsJson?: string): string {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "advisory-test-"));
  fs.mkdirSync(path.join(dir, "advisory"));
  if (planJson !== undefined) fs.writeFileSync(path.join(dir, "advisory", "plan.json"), planJson);
  if (findingsJson !== undefined) fs.writeFileSync(path.join(dir, "advisory", "findings.json"), findingsJson);
  return dir;
}

test("updateAdvisoryChunkStatus flips one chunk and keeps unknown fields", () => {
  const withExtra = { ...VALID_PLAN, notes: "kept", chunks: [{ ...VALID_CHUNK, aiNote: "kept too" }] };
  const dir = tempOut(JSON.stringify(withExtra));
  const r = updateAdvisoryChunkStatus(dir, "C1", "approved");
  assert.equal(r.ok, true);
  if (r.ok) assert.equal(r.chunk.status, "approved");
  const onDisk = JSON.parse(fs.readFileSync(path.join(dir, "advisory", "plan.json"), "utf8"));
  assert.equal(onDisk.chunks[0].status, "approved");
  assert.equal(onDisk.notes, "kept");
  assert.equal(onDisk.chunks[0].aiNote, "kept too");
  assert.equal(fs.existsSync(path.join(dir, "advisory", "plan.json.tmp")), false);
});

test("updateAdvisoryChunkStatus returns chunk-not-found for an unknown id and leaves the file alone", () => {
  const dir = tempOut(JSON.stringify(VALID_PLAN));
  const before = fs.readFileSync(path.join(dir, "advisory", "plan.json"), "utf8");
  const r = updateAdvisoryChunkStatus(dir, "NOPE", "approved");
  assert.equal(r.ok, false);
  if (!r.ok) assert.equal(r.reason, "chunk-not-found");
  assert.equal(fs.readFileSync(path.join(dir, "advisory", "plan.json"), "utf8"), before);
});

test("updateAdvisoryChunkStatus refuses to change an applied chunk", () => {
  const applied = { ...VALID_PLAN, chunks: [{ ...VALID_CHUNK, status: "applied" }] };
  const dir = tempOut(JSON.stringify(applied));
  const r = updateAdvisoryChunkStatus(dir, "C1", "skipped");
  assert.equal(r.ok, false);
  if (!r.ok) assert.equal(r.reason, "chunk-applied");
  const onDisk = JSON.parse(fs.readFileSync(path.join(dir, "advisory", "plan.json"), "utf8"));
  assert.equal(onDisk.chunks[0].status, "applied");
});

test("updateAdvisoryChunkStatus reports no-plan and malformed without throwing", () => {
  const none = tempOut();
  const a = updateAdvisoryChunkStatus(none, "C1", "approved");
  assert.equal(a.ok, false);
  if (!a.ok) assert.equal(a.reason, "no-plan");

  const bad = tempOut("{ not json");
  const b = updateAdvisoryChunkStatus(bad, "C1", "approved");
  assert.equal(b.ok, false);
  if (!b.ok) assert.equal(b.reason, "malformed");
});

test("readAdvisoryFindings counts findings and groups them by package", () => {
  const findings = {
    inputHash: "abc",
    findings: [
      { id: "1", package: "Package_A" },
      { id: "2", package: "Package_A" },
      { id: "3", package: "Package_B" },
    ],
  };
  const dir = tempOut(undefined, JSON.stringify(findings));
  const s = readAdvisoryFindings(dir);
  assert.equal(s.packAvailable, true);
  assert.equal(s.findingsCount, 3);
  assert.equal(s.findingsByPackage.get("Package_A"), 2);
  assert.equal(s.findingsByPackage.get("Package_B"), 1);
});

test("readAdvisoryFindings reports packAvailable:false when findings.json is absent", () => {
  const s = readAdvisoryFindings(tempOut());
  assert.equal(s.packAvailable, false);
  assert.equal(s.findingsCount, 0);
});

test("a legacy 'readability' category is read back as maintainability", () => {
  const legacy = { ...VALID_PLAN, chunks: [{ ...VALID_CHUNK, category: "readability" }] };
  const r = parseAdvisoryPlan(JSON.stringify(legacy));
  assert.equal(r.ok, true);
  if (r.ok) assert.equal(r.plan.chunks[0].category, "maintainability");
});

test("maintainability and test are accepted categories; an unknown one is rejected", () => {
  for (const category of ["maintainability", "test"]) {
    const r = parseAdvisoryPlan(JSON.stringify({ ...VALID_PLAN, chunks: [{ ...VALID_CHUNK, category }] }));
    assert.equal(r.ok, true, category);
  }
  const bad = parseAdvisoryPlan(JSON.stringify({ ...VALID_PLAN, chunks: [{ ...VALID_CHUNK, category: "style" }] }));
  assert.equal(bad.ok, false);
});

test("a legacy chunk with no tests field defaults to tests.required=false; coverageImpact stays optional", () => {
  const r = parseAdvisoryPlan(JSON.stringify(VALID_PLAN));
  assert.equal(r.ok, true);
  if (r.ok) {
    assert.deepEqual(r.plan.chunks[0].tests, { required: false, description: "", files: [] });
    assert.equal(r.plan.chunks[0].coverageImpact, undefined);
  }
});

test("tests and coverageImpact are read when present", () => {
  const chunk = {
    ...VALID_CHUNK,
    tests: { required: true, description: "round trip", files: ["X.Tests/A.cs"] },
    coverageImpact: "+4 lines",
  };
  const r = parseAdvisoryPlan(JSON.stringify({ ...VALID_PLAN, chunks: [chunk] }));
  assert.equal(r.ok, true);
  if (r.ok) {
    assert.equal(r.plan.chunks[0].tests.required, true);
    assert.deepEqual(r.plan.chunks[0].tests.files, ["X.Tests/A.cs"]);
    assert.equal(r.plan.chunks[0].coverageImpact, "+4 lines");
  }
});
