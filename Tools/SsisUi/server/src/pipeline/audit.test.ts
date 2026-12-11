import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { actorFrom, appendAudit, auditPath, evidenceHashes, readAudit, recordRulesVersion, treeHash } from "./audit.js";
import { grantCovers, readGrant, stampPlan, writeGrant } from "./planAnyway.js";
import { parseResolvePlan, resolvePlanPath } from "../parsers/resolvePlan.js";
import type { ResolveFinding } from "./resolveContext.js";

function tmp(prefix: string) {
  return fs.mkdtempSync(path.join(os.tmpdir(), prefix));
}

function finding(pkg: string, name: string, category: ResolveFinding["category"]): ResolveFinding {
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

test("the audit log is append-only JSON lines and a damaged line is skipped, not repaired", () => {
  const out = tmp("audit-");
  appendAudit(out, { who: "Asha", osUser: "a", host: "h", action: "chunk-approved", result: "ok", target: "c1" });
  fs.appendFileSync(auditPath(out), "not json\n");
  appendAudit(out, { who: "Ravi", osUser: "r", host: "h", action: "finding-accepted", result: "ok", target: "P|X", note: "by design" });
  const entries = readAudit(out);
  assert.deepEqual(entries.map((e) => [e.who, e.action]), [["Asha", "chunk-approved"], ["Ravi", "finding-accepted"]]);
  assert.ok(entries.every((e) => !Number.isNaN(Date.parse(e.ts))));
  // The first line is still exactly what was written.
  assert.match(fs.readFileSync(auditPath(out), "utf8").split("\n")[0], /"who":"Asha"/);
});

test("no name is needed: the actor defaults to the machine account, and a sent name is used", () => {
  const h = (v?: string) => ({ header: (n: string) => (n.toLowerCase() === "x-ssisui-user" ? v : undefined) });
  assert.equal(actorFrom(h()).name, actorFrom(h()).osUser);
  assert.equal(actorFrom(h("   ")).name, actorFrom(h()).osUser);
  const a = actorFrom(h(encodeURIComponent("  Asha   Rao ")));
  assert.equal(a.name, "Asha Rao");
  assert.ok(a.osUser && a.host);
});

test("evidence hashes cover the packet, review, summary, generated tree and fills, and move when any changes", () => {
  const out = tmp("ev-");
  const fills = path.join(out, "fills");
  const w = (f: string, t: string) => {
    fs.mkdirSync(path.dirname(f), { recursive: true });
    fs.writeFileSync(f, t);
  };
  w(path.join(out, "gate_reports", "P", "ai_context", "P.ai-context.md"), "packet");
  w(path.join(out, "gate_reports", "P", "ai_context", "P.ai-review.json"), "[]");
  w(path.join(out, "gate_reports", "P", "final_review", "P.final-summary.json"), "{}");
  w(path.join(out, "gen", "generate", "P", "A.cs"), "class A {}");
  w(path.join(fills, "P", "F.cs"), "class F {}");
  const a = evidenceHashes({ outputPath: out, fillsPath: fills }, "P", "fh");
  assert.equal(a.findings, "fh");
  for (const k of ["packet", "review", "finalSummary", "generated", "fills"] as const) assert.match(a[k] ?? "", /^[0-9a-f]{64}$/);

  w(path.join(fills, "P", "F.cs"), "class F { int x; }");
  const b = evidenceHashes({ outputPath: out, fillsPath: fills }, "P", "fh");
  assert.notEqual(b.fills, a.fills);
  assert.equal(b.generated, a.generated);
  assert.equal(evidenceHashes({ outputPath: out, fillsPath: fills }, "Q", null).packet, null);
  assert.equal(treeHash(path.join(out, "nope")), null);
});

test("a change to the by-design rules file is noticed once, with the version kept", () => {
  const out = tmp("rules-");
  recordRulesVersion(out);
  recordRulesVersion(out);
  assert.deepEqual(readAudit(out).map((e) => e.action), ["rules-observed"]);

  fs.writeFileSync(path.join(out, "validation-triage-rules.json"), "[]");
  recordRulesVersion(out);
  recordRulesVersion(out);
  const entries = readAudit(out);
  assert.deepEqual(entries.map((e) => e.action), ["rules-observed", "rules-changed"]);
  assert.equal(entries[1].who, "(edited outside the app)");
  const kept = fs.readdirSync(path.join(out, "audit", "rules"));
  assert.equal(kept.length, 1);
  assert.equal(fs.readFileSync(path.join(out, "audit", "rules", kept[0]), "utf8"), "[]");

  fs.writeFileSync(path.join(out, "validation-triage-rules.json"), '[{"x":1}]');
  recordRulesVersion(out);
  assert.equal(fs.readdirSync(path.join(out, "audit", "rules")).length, 2);
  assert.equal(readAudit(out).length, 3);
});

const grant = { keys: ["A|y", "A|z"], by: "Asha", at: "2026-12-09T10:00:00.000Z", reason: "review is a day away", scope: null };

test("a plan-anyway grant covers a scope only while every unreviewed finding was named in it", () => {
  const f = [finding("A", "y", "unreviewed"), finding("A", "z", "unreviewed")];
  assert.equal(grantCovers(grant, f), true);
  assert.equal(grantCovers(grant, [...f, finding("A", "w", "unreviewed")]), false);
  assert.equal(grantCovers(grant, [finding("A", "y", "new")]), false);
  assert.equal(grantCovers(null, f), false);
});

test("the grant is stamped into plan.json as plannedWithUnreviewed, with who, when and why", () => {
  const gen = tmp("anyway-");
  writeGrant(gen, grant);
  assert.deepEqual(readGrant(gen), grant);
  const planFile = resolvePlanPath(gen);
  fs.mkdirSync(path.dirname(planFile), { recursive: true });
  fs.writeFileSync(planFile, JSON.stringify({ note: "kept", chunks: [] }));
  const unreviewed = [finding("A", "y", "unreviewed")];

  // A plan older than the choice is not stamped.
  const old = new Date(Date.parse(grant.at) - 60_000);
  fs.utimesSync(planFile, old, old);
  assert.equal(stampPlan(gen, grant, unreviewed), false);

  const newer = new Date(Date.parse(grant.at) + 60_000);
  fs.utimesSync(planFile, newer, newer);
  assert.equal(stampPlan(gen, grant, [finding("A", "y", "new")]), false); // review has since covered it
  assert.equal(stampPlan(gen, grant, unreviewed), true);
  const raw = JSON.parse(fs.readFileSync(planFile, "utf8"));
  assert.equal(raw.note, "kept");
  assert.deepEqual(raw.plannedWithUnreviewed, { keys: ["A|y"], by: "Asha", at: grant.at, reason: grant.reason, scope: null });
  assert.equal(stampPlan(gen, grant, unreviewed), false); // only once

  const parsed = parseResolvePlan(fs.readFileSync(planFile, "utf8"));
  assert.ok(parsed.ok);
  assert.equal(parsed.ok && parsed.plan.plannedWithUnreviewed?.by, "Asha");
});
