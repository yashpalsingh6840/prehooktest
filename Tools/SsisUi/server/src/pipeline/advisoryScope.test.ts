import { test } from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import type { AdvisoryChunk } from "../parsers/advisoryPlan.js";
import type { AdvisoryFileEntry } from "./advisoryArtifacts.js";
import {
  knownPackageNames,
  packageRows,
  resolveScope,
  scopeChunks,
  scopeFiles,
  scopeFindingsCount,
} from "./advisoryScope.js";

function chunk(id: string, pkg: string, status: AdvisoryChunk["status"]): AdvisoryChunk {
  return {
    id, title: id, package: pkg, category: "perf", severity: "info", estimatedGain: "x",
    risk: "low", behaviourPreserving: true, needsDecision: false, home: "emitter",
    model: "haiku", files: [], instruction: "i", verification: "v",
    tests: { required: false, description: "", files: [] }, status,
  };
}

function file(p: string): AdvisoryFileEntry {
  return { path: p, purpose: "p", writtenBy: "ssisx advisory-pack", exists: true, sizeBytes: 1, modifiedAt: null };
}

const CHUNKS: AdvisoryChunk[] = [
  chunk("C1", "Package_A", "applied"),
  chunk("C2", "Package_A", "pending"),
  chunk("C3", "Package_B", "approved"),
];

test("resolveScope: absent or empty means every package", () => {
  assert.deepEqual(resolveScope(undefined, ["Package_A"]), { ok: true, scope: null });
  assert.deepEqual(resolveScope("", ["Package_A"]), { ok: true, scope: null });
});

test("resolveScope: a known package is kept, an unknown one is refused", () => {
  assert.deepEqual(resolveScope("Package_A", ["Package_A", "Package_B"]), { ok: true, scope: "Package_A" });
  const bad = resolveScope("Nope", ["Package_A"]);
  assert.equal(bad.ok, false);
});

test("knownPackageNames unions extracted packages, findings and chunks, sorted", () => {
  const names = knownPackageNames(["Package_B"], new Map([["Package_A", 2]]), CHUNKS);
  assert.deepEqual(names, ["Package_A", "Package_B"]);
});

test("scopeChunks filters to one package and keeps everything unscoped", () => {
  assert.deepEqual(scopeChunks(CHUNKS, "Package_A").map((c) => c.id), ["C1", "C2"]);
  assert.equal(scopeChunks(CHUNKS, null).length, 3);
});

test("scopeFindingsCount uses the per-package count when scoped", () => {
  const byPkg = new Map([["Package_A", 3], ["Package_B", 1]]);
  assert.equal(scopeFindingsCount(4, byPkg, "Package_A"), 3);
  assert.equal(scopeFindingsCount(4, byPkg, "Package_C"), 0);
  assert.equal(scopeFindingsCount(4, byPkg, null), 4);
});

test("scopeFiles keeps only the package's own context file, drops PORTFOLIO and other packages", () => {
  const files = [
    file("advisory/findings.json"),
    file("advisory/context/PORTFOLIO.md"),
    file("advisory/context/Package_A.md"),
    file("advisory/context/Package_B.md"),
  ];
  assert.deepEqual(
    scopeFiles(files, "Package_A").map((f) => f.path),
    ["advisory/findings.json", "advisory/context/Package_A.md"],
  );
  assert.equal(scopeFiles(files, null).length, 4);
});

test("packageRows reports context presence, findings, chunks and applied counts", () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "advisory-scope-"));
  try {
    fs.mkdirSync(path.join(dir, "advisory", "context"), { recursive: true });
    fs.writeFileSync(path.join(dir, "advisory", "context", "Package_A.md"), "x");
    const rows = packageRows(["Package_A", "Package_B"], dir, new Map([["Package_A", 3]]), CHUNKS);
    assert.deepEqual(rows[0], { name: "Package_A", hasContext: true, findings: 3, chunks: 2, applied: 1 });
    assert.deepEqual(rows[1], { name: "Package_B", hasContext: false, findings: 0, chunks: 1, applied: 0 });
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});
