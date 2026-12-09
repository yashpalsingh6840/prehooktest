import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { resetApprovals, stalePlanPackages } from "./planStale.js";
import { blockedBody, computeResolveBlock } from "./resolveGate.js";
import { buildResolveContext } from "./resolveContext.js";
import { parseResolvePlan, readResolvePlan, resolvePlanPath, type ResolvePlan } from "../parsers/resolvePlan.js";

function chunk(id: string, pkg: string, status: string) {
  return { id, title: id, package: pkg, findingKeys: [], route: "fill", model: "sonnet", files: [], instruction: "", verification: "", status };
}

function plan(extra: Record<string, unknown>, chunks: ReturnType<typeof chunk>[]): ResolvePlan {
  const r = parseResolvePlan(JSON.stringify({ chunks, ...extra }));
  assert.ok(r.ok);
  return r.plan;
}

const ctx = { inputHash: "all2", packageHashes: { A: "a2", B: "b1" } };

test("a package is stale only when its own hash changed", () => {
  const p = plan({ packageHashes: { A: "a1", B: "b1" } }, [chunk("c1", "A", "approved"), chunk("c2", "B", "approved")]);
  assert.deepEqual(stalePlanPackages(p, ctx), ["A"]);
});

test("a plan written for B does not re-approve A against new findings", () => {
  // The old single hash let B's plan overwrite A's. A's entry is missing here, so A reads as stale.
  const p = plan({ packageHashes: { B: "b1" } }, [chunk("c1", "A", "approved"), chunk("c2", "B", "approved")]);
  assert.deepEqual(stalePlanPackages(p, ctx), ["A"]);
});

test("applied and skipped chunks never make a package stale; a package with no findings left is stale while chunks are open", () => {
  const done = plan({ packageHashes: { A: "old" } }, [chunk("c1", "A", "applied"), chunk("c2", "A", "skipped")]);
  assert.deepEqual(stalePlanPackages(done, ctx), []);
  const open = plan({ packageHashes: { Z: "z1" } }, [chunk("c1", "Z", "pending")]);
  assert.deepEqual(stalePlanPackages(open, ctx), ["Z"]);
});

test("an older plan with only inputHash is compared as a whole; one with neither is left alone", () => {
  assert.deepEqual(stalePlanPackages(plan({ inputHash: "old" }, [chunk("c1", "A", "approved")]), ctx), ["A"]);
  assert.deepEqual(stalePlanPackages(plan({ inputHash: "all2" }, [chunk("c1", "A", "approved")]), ctx), []);
  assert.deepEqual(stalePlanPackages(plan({}, [chunk("c1", "A", "approved")]), ctx), []);
  assert.deepEqual(stalePlanPackages(null, ctx), []);
});

test("resetApprovals puts only approved chunks of the named packages back to pending and keeps other fields", () => {
  const gen = fs.mkdtempSync(path.join(os.tmpdir(), "stale-"));
  const file = resolvePlanPath(gen);
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(
    file,
    JSON.stringify({
      note: "kept",
      packageHashes: { A: "a1" },
      chunks: [chunk("c1", "A", "approved"), chunk("c2", "A", "skipped"), chunk("c3", "B", "approved"), chunk("c4", "A", "applied")],
    }),
  );
  assert.deepEqual(resetApprovals(gen, ["A"]), ["c1"]);
  const raw = JSON.parse(fs.readFileSync(file, "utf8"));
  assert.equal(raw.note, "kept");
  assert.deepEqual(raw.chunks.map((c: { status: string }) => c.status), ["pending", "skipped", "approved", "applied"]);
  assert.equal(readResolvePlan(gen).plan?.chunks[0].status, "pending");
  assert.deepEqual(resetApprovals(gen, []), []);
});

test("the implement prompt is blocked for a stale package and offered when nothing is stale", () => {
  const base = { phase: "implement" as const, refresh: { state: "fresh" as const, message: null, runId: null, stale: [] }, findings: [], allowUnreviewed: false };
  const b = computeResolveBlock({ ...base, stalePackages: ["A"] });
  assert.equal(b?.code, "stale-plan");
  assert.match(blockedBody(b!), /Do not implement any chunk/);
  assert.equal(computeResolveBlock({ ...base, stalePackages: [] }), null);
  assert.equal(computeResolveBlock(base), null);
});

function writeJson(file: string, value: unknown) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, typeof value === "string" ? value : JSON.stringify(value));
}

function twoPackageWs() {
  const out = fs.mkdtempSync(path.join(os.tmpdir(), "pkghash-"));
  for (const pkg of ["A", "B"]) {
    const gr = path.join(out, "gate_reports", pkg);
    writeJson(path.join(gr, "gates", `${pkg}.gate1.json`), {
      package: pkg,
      gate: 1,
      counts: {},
      findings: [{ objectName: "SQL_X", verdict: "Mismatch", detail: "statement differs: a vs b" }],
    });
    writeJson(path.join(gr, "gates", `${pkg}.gate2.json`), { package: pkg, gate: 2, counts: {}, findings: [] });
    writeJson(path.join(gr, "gates", `${pkg}.gate3.json`), { package: pkg, gate: 3, counts: {}, findings: [] });
    fs.mkdirSync(path.join(gr, "ai_context"), { recursive: true });
    fs.writeFileSync(path.join(gr, "ai_context", `${pkg}.ai-context.md`), "packet v1");
  }
  return { out, p: { outputPath: out, genOut: path.join(out, "gen"), fillsPath: path.join(out, "fills") } };
}

test("each package has its own hash, and the packet content and Tier 1 detail are part of it", () => {
  const w = twoPackageWs();
  const a = buildResolveContext(w.p);
  assert.deepEqual(Object.keys(a.packageHashes).sort(), ["A", "B"]);
  assert.notEqual(a.packageHashes.A, undefined);

  // Editing package A's evidence packet makes only A's hash move.
  fs.writeFileSync(path.join(w.out, "gate_reports", "A", "ai_context", "A.ai-context.md"), "packet v2");
  const b = buildResolveContext(w.p);
  assert.notEqual(b.packageHashes.A, a.packageHashes.A);
  assert.equal(b.packageHashes.B, a.packageHashes.B);
  assert.notEqual(b.inputHash, a.inputHash);

  // A different Tier 1 detail for A is also a change, though the verdict is the same.
  writeJson(path.join(w.out, "gate_reports", "A", "gates", "A.gate1.json"), {
    package: "A",
    gate: 1,
    counts: {},
    findings: [{ objectName: "SQL_X", verdict: "Mismatch", detail: "statement differs: a vs c" }],
  });
  const c = buildResolveContext(w.p);
  assert.notEqual(c.packageHashes.A, b.packageHashes.A);
  assert.equal(c.packageHashes.B, a.packageHashes.B);

  // So only A's plan goes stale.
  const p = plan({ packageHashes: a.packageHashes }, [chunk("c1", "A", "approved"), chunk("c2", "B", "approved")]);
  assert.deepEqual(stalePlanPackages(p, c), ["A"]);
});
