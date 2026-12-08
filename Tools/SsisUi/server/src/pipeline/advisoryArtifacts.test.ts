import { test } from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import {
  ADVISORY_ARTIFACTS,
  detectStale,
  listAdvisoryFiles,
  parseBenchSummary,
  readBenchSummary,
} from "./advisoryArtifacts.js";

function tempGen(): string {
  return fs.mkdtempSync(path.join(os.tmpdir(), "advisory-artifacts-"));
}

function write(gen: string, rel: string, text: string) {
  const file = path.join(gen, rel);
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, text, "utf8");
}

test("listAdvisoryFiles lists every known artifact with exists flags, in order", () => {
  const gen = tempGen();
  write(gen, "advisory/findings.json", '{"inputHash":"h1","findings":[]}');
  write(gen, "advisory/bench/bench-latest.json", "{}");

  const files = listAdvisoryFiles(gen);
  const fixed = files.slice(0, ADVISORY_ARTIFACTS.length);
  assert.deepEqual(
    fixed.map((f) => f.path),
    ADVISORY_ARTIFACTS.map((a) => a.path),
  );

  const findings = fixed.find((f) => f.path === "advisory/findings.json")!;
  assert.equal(findings.exists, true);
  assert.equal(findings.writtenBy, "ssisx advisory-pack");
  assert.equal(findings.sizeBytes, Buffer.byteLength('{"inputHash":"h1","findings":[]}'));
  assert.match(findings.modifiedAt ?? "", /^\d{4}-\d{2}-\d{2}T/);

  const plan = fixed.find((f) => f.path === "advisory/plan.json")!;
  assert.equal(plan.exists, false);
  assert.equal(plan.sizeBytes, null);
  assert.equal(plan.modifiedAt, null);
  assert.equal(plan.writtenBy, "AI review");

  const latest = fixed.find((f) => f.path === "advisory/bench/bench-latest.json")!;
  assert.equal(latest.exists, true);
  assert.equal(latest.writtenBy, "bench step");

  for (const f of fixed) assert.ok(f.purpose.length > 0, `${f.path} has no purpose`);
});

test("listAdvisoryFiles adds one context entry per package and never lists PORTFOLIO.md twice", () => {
  const gen = tempGen();
  write(gen, "advisory/context/PORTFOLIO.md", "# portfolio");
  write(gen, "advisory/context/Package_B.md", "b");
  write(gen, "advisory/context/Package_A.md", "a");
  write(gen, "advisory/context/notes.txt", "ignored");

  const files = listAdvisoryFiles(gen);
  const extra = files.slice(ADVISORY_ARTIFACTS.length);
  assert.deepEqual(
    extra.map((f) => f.path),
    ["advisory/context/Package_A.md", "advisory/context/Package_B.md"],
  );
  for (const f of extra) {
    assert.equal(f.exists, true);
    assert.equal(f.writtenBy, "ssisx advisory-pack");
  }
  const portfolio = files.find((f) => f.path === "advisory/context/PORTFOLIO.md")!;
  assert.equal(portfolio.exists, true);
});

test("listAdvisoryFiles on an empty gen folder reports everything as missing", () => {
  const files = listAdvisoryFiles(tempGen());
  assert.equal(files.length, ADVISORY_ARTIFACTS.length);
  assert.ok(files.every((f) => f.exists === false));
});

test("detectStale is true when plan and findings inputHash differ", () => {
  const gen = tempGen();
  write(gen, "advisory/findings.json", '{"inputHash":"new"}');
  write(gen, "advisory/plan.json", '{"generatedAt":"x","inputHash":"old","chunks":[]}');
  const r = detectStale(gen);
  assert.equal(r.stale, true);
  assert.match(r.staleReason ?? "", /findings\.json has changed/);
});

test("detectStale is false when the hashes match", () => {
  const gen = tempGen();
  write(gen, "advisory/findings.json", '{"inputHash":"same"}');
  write(gen, "advisory/plan.json", '{"generatedAt":"x","inputHash":"same","chunks":[]}');
  assert.deepEqual(detectStale(gen), { stale: false, staleReason: null });
});

test("detectStale is false when there is no plan, or no findings to compare with", () => {
  const noPlan = tempGen();
  write(noPlan, "advisory/findings.json", '{"inputHash":"h"}');
  assert.deepEqual(detectStale(noPlan), { stale: false, staleReason: null });

  const noFindings = tempGen();
  write(noFindings, "advisory/plan.json", '{"inputHash":"h","chunks":[]}');
  assert.deepEqual(detectStale(noFindings), { stale: false, staleReason: null });

  const malformed = tempGen();
  write(malformed, "advisory/findings.json", "not json");
  write(malformed, "advisory/plan.json", '{"inputHash":"h"}');
  assert.deepEqual(detectStale(malformed), { stale: false, staleReason: null });
});

const LATEST = JSON.stringify({
  generated: "2026-12-07T10:00:00",
  packages: [
    {
      package: "Package_A",
      status: "ok",
      medianMs: 1200,
      peakMemMb: 88.5,
      stepRows: { LoadCustomers: 500, LoadOrders: 40 },
    },
    {
      package: "Package_B",
      status: "skipped-or-failed",
      medianMs: null,
      peakMemMb: null,
      stepRows: {},
    },
  ],
});

const BASELINE = JSON.stringify({
  generated: "2026-12-01T09:00:00",
  packages: [
    {
      package: "Package_A",
      status: "ok",
      medianMs: 1000,
      peakMemMb: 80,
      stepRows: { LoadCustomers: 500, LoadOrders: 40 },
    },
  ],
});

test("parseBenchSummary computes deltaPct and outputDiff against the baseline", () => {
  const s = parseBenchSummary(LATEST, BASELINE, {
    latestAt: "2026-12-07T10:00:00",
    baselineAt: "2026-12-01T09:00:00",
  });
  assert.ok(s);
  assert.equal(s.latestAt, "2026-12-07T10:00:00");
  assert.equal(s.baselineAt, "2026-12-01T09:00:00");
  assert.deepEqual(s.packages[0], {
    name: "Package_A",
    status: "ok",
    medianMs: 1200,
    peakMemMb: 88.5,
    deltaPct: 20,
    outputDiff: false,
  });
  // Package_B has no baseline entry: no delta, no diff to report.
  assert.deepEqual(s.packages[1], {
    name: "Package_B",
    status: "skipped-or-failed",
    medianMs: null,
    peakMemMb: null,
    deltaPct: null,
    outputDiff: false,
  });
});

test("parseBenchSummary flags outputDiff when rows per step differ", () => {
  const changed = JSON.stringify({
    packages: [{ package: "Package_A", status: "ok", medianMs: 900, stepRows: { LoadCustomers: 499, LoadOrders: 40 } }],
  });
  const s = parseBenchSummary(changed, BASELINE, { latestAt: null, baselineAt: null });
  assert.ok(s);
  assert.equal(s.packages[0].outputDiff, true);
  assert.equal(s.packages[0].deltaPct, -10);
});

test("parseBenchSummary prefers explicit deltaPct/outputDiff fields when the file has them", () => {
  const explicit = JSON.stringify({
    packages: [{ package: "P", medianMs: 5, deltaPct: 3.5, outputDiff: true }],
  });
  const s = parseBenchSummary(explicit, BASELINE, { latestAt: null, baselineAt: null });
  assert.ok(s);
  assert.equal(s.packages[0].deltaPct, 3.5);
  assert.equal(s.packages[0].outputDiff, true);
});

test("parseBenchSummary is tolerant of missing and wrongly typed fields", () => {
  const sparse = JSON.stringify({
    packages: [
      { package: "Only_Name" },
      { package: "", medianMs: 1 },
      { medianMs: 2 },
      { package: "Bad_Types", status: 7, medianMs: "fast", peakMemMb: null, stepRows: ["x"] },
    ],
  });
  const s = parseBenchSummary(sparse, null, { latestAt: null, baselineAt: null });
  assert.ok(s);
  assert.deepEqual(
    s.packages.map((p) => p.name),
    ["Only_Name", "Bad_Types"],
  );
  assert.deepEqual(s.packages[0], {
    name: "Only_Name",
    status: null,
    medianMs: null,
    peakMemMb: null,
    deltaPct: null,
    outputDiff: false,
  });
  assert.equal(s.packages[1].status, null);
  assert.equal(s.packages[1].medianMs, null);
});

test("parseBenchSummary returns null for malformed latest JSON or a non-object document", () => {
  assert.equal(parseBenchSummary("{not json", null, { latestAt: null, baselineAt: null }), null);
  assert.equal(parseBenchSummary("[1,2,3]", null, { latestAt: null, baselineAt: null }), null);
  assert.equal(parseBenchSummary("null", null, { latestAt: null, baselineAt: null }), null);
});

test("parseBenchSummary treats a malformed baseline as no baseline", () => {
  const s = parseBenchSummary(LATEST, "{broken", {
    latestAt: "2026-12-07T10:00:00",
    baselineAt: "2026-12-01T09:00:00",
  });
  assert.ok(s);
  assert.equal(s.baselineAt, null);
  assert.ok(s.packages.every((p) => p.deltaPct === null && p.outputDiff === false));
});

test("readBenchSummary returns null when no latest file exists", () => {
  assert.equal(readBenchSummary(tempGen()), null);
});

test("readBenchSummary reads both files from gen/advisory/bench", () => {
  const gen = tempGen();
  write(gen, "advisory/bench/bench-latest.json", LATEST);
  write(gen, "advisory/bench/bench-baseline.json", BASELINE);
  const s = readBenchSummary(gen);
  assert.ok(s);
  assert.equal(s.latestAt, "2026-12-07T10:00:00");
  assert.equal(s.baselineAt, "2026-12-01T09:00:00");
  assert.equal(s.packages[0].deltaPct, 20);
});

test("readBenchSummary falls back to the file mtime when the generated stamp is missing", () => {
  const gen = tempGen();
  write(gen, "advisory/bench/bench-latest.json", '{"packages":[]}');
  const s = readBenchSummary(gen);
  assert.ok(s);
  assert.match(s.latestAt ?? "", /^\d{4}-\d{2}-\d{2}T/);
  assert.equal(s.baselineAt, null);
  assert.deepEqual(s.packages, []);
});

test("parseBenchSummary tolerates a UTF-8 BOM (PowerShell writes one)", () => {
  const s = parseBenchSummary("\uFEFF" + LATEST, "\uFEFF" + BASELINE, { latestAt: null, baselineAt: null });
  assert.ok(s && s.packages.length > 0);
});
