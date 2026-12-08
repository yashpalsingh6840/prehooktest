import { test } from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { parseAdvisoryCoverage, readAdvisoryCoverage } from "./advisoryCoverage.js";

test("parseAdvisoryCoverage reads per-package own-code coverage and the target", () => {
  const r = parseAdvisoryCoverage(
    JSON.stringify({
      generatedAt: "2026-12-08T10:00:00Z",
      target: 80,
      packages: [
        { name: "Package_A", ownLinePct: 91.2, ownBranchPct: 84.0, meetsTarget: true, lowestMethods: [] },
        { name: "Package_B", ownLinePct: 32.3, ownBranchPct: 20.1, meetsTarget: false, reason: "script seams" },
      ],
    }),
  );
  assert.equal(r.available, true);
  assert.equal(r.target, 80);
  assert.deepEqual(r.packages, [
    { name: "Package_A", ownLinePct: 91.2, ownBranchPct: 84, meetsTarget: true, reason: null },
    { name: "Package_B", ownLinePct: 32.3, ownBranchPct: 20.1, meetsTarget: false, reason: "script seams" },
  ]);
});

test("parseAdvisoryCoverage is BOM-tolerant and keeps a null number as null, not zero", () => {
  const r = parseAdvisoryCoverage(
    "﻿" + JSON.stringify({ packages: [{ name: "Package_C", ownLinePct: null, ownBranchPct: null, meetsTarget: false }] }),
  );
  assert.equal(r.available, true);
  assert.equal(r.target, 80);
  assert.equal(r.packages[0].ownLinePct, null);
  assert.equal(r.packages[0].ownBranchPct, null);
});

test("parseAdvisoryCoverage derives meetsTarget from the line number when the field is missing", () => {
  const r = parseAdvisoryCoverage(JSON.stringify({ target: 80, packages: [{ name: "P", ownLinePct: 85 }] }));
  assert.equal(r.packages[0].meetsTarget, true);
});

test("parseAdvisoryCoverage skips malformed entries and never throws", () => {
  const r = parseAdvisoryCoverage(
    JSON.stringify({ packages: [null, 7, { ownLinePct: 50 }, { name: "", ownLinePct: 50 }, { name: "Ok", ownLinePct: "x" }] }),
  );
  assert.equal(r.available, true);
  assert.deepEqual(r.packages.map((p) => p.name), ["Ok"]);
  assert.equal(r.packages[0].ownLinePct, null);
});

test("parseAdvisoryCoverage treats invalid JSON or a non-object as unavailable", () => {
  for (const text of ["not json", "[]", "null", ""]) {
    const r = parseAdvisoryCoverage(text);
    assert.equal(r.available, false, text);
    assert.deepEqual(r.packages, []);
    assert.equal(r.target, 80);
  }
});

test("readAdvisoryCoverage reports unavailable when advisory/coverage.json is absent", () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "advisory-coverage-"));
  const r = readAdvisoryCoverage(dir);
  assert.equal(r.available, false);
  assert.equal(r.target, 80);
});

test("readAdvisoryCoverage reads advisory/coverage.json under the output folder", () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "advisory-coverage-"));
  fs.mkdirSync(path.join(dir, "advisory"), { recursive: true });
  fs.writeFileSync(
    path.join(dir, "advisory", "coverage.json"),
    JSON.stringify({ target: 80, packages: [{ name: "Package_D", ownLinePct: 70, ownBranchPct: 60, meetsTarget: false }] }),
    "utf8",
  );
  const r = readAdvisoryCoverage(dir);
  assert.equal(r.available, true);
  assert.equal(r.packages[0].name, "Package_D");
});
