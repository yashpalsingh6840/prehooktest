import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { buildResolveContext, writeResolveContext } from "./resolveContext.js";
import { setTriageStatus } from "../parsers/validationTriage.js";

function write(file: string, value: unknown) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, typeof value === "string" ? value : JSON.stringify(value));
}

/** A workspace with: a Tier 1 mismatch (new), a Sort the validator cannot find (by design), and an
 * undecided Unverifiable component (unreviewed). */
function makeWs() {
  const out = fs.mkdtempSync(path.join(os.tmpdir(), "resolve-"));
  const gr = path.join(out, "gate_reports", "P");
  write(path.join(gr, "gates", "P.gate1.json"), {
    package: "P",
    gate: 1,
    counts: {},
    findings: [{ objectName: "SQL_X", verdict: "Mismatch", detail: "statement differs: a vs b" }],
  });
  write(path.join(gr, "gates", "P.gate2.json"), {
    package: "P",
    gate: 2,
    counts: {},
    findings: [
      { objectName: "SORT_A", scope: "DataFlow:D", verdict: "LeftOnly" },
      { objectName: "DER_Q", scope: "DataFlow:D", verdict: "Unverifiable" },
    ],
  });
  write(path.join(gr, "gates", "P.gate3.json"), { package: "P", gate: 3, counts: {}, findings: [] });
  write(path.join(out, "extract", "packages", "P.spec.json"), { Components: [{ Name: "SORT_A", ComponentClassId: "Microsoft.Sort" }] });
  const gen = path.join(out, "gen");
  return { out, gen, fills: path.join(out, "fills") };
}

test("context lists only findings that still need a person", () => {
  const w = makeWs();
  const ctx = buildResolveContext({ outputPath: w.out, genOut: w.gen, fillsPath: w.fills });
  assert.deepEqual(ctx.findings.map((f) => [f.component, f.category]).sort(), [
    ["DER_Q", "unreviewed"],
    ["SQL_X", "new"],
  ]);
  const sql = ctx.findings.find((f) => f.component === "SQL_X")!;
  assert.equal(sql.tier1Detail, "statement differs: a vs b");
  assert.ok(sql.paths.validatorPacket.endsWith(path.join("ai_context", "P.ai-context.md")));
  assert.equal(sql.paths.fills, path.join(w.fills, "P"));
});

test("inputHash changes when a finding is decided", () => {
  const w = makeWs();
  const a = buildResolveContext({ outputPath: w.out, genOut: w.gen, fillsPath: w.fills });
  assert.equal(setTriageStatus(w.out, w.gen, "P|SQL_X", "accepted", "intended"), true);
  const b = buildResolveContext({ outputPath: w.out, genOut: w.gen, fillsPath: w.fills });
  assert.notEqual(a.inputHash, b.inputHash);
  assert.deepEqual(b.findings.map((f) => f.component), ["DER_Q"]);
});

test("writeResolveContext writes a file per package and removes a resolved package's file", () => {
  const w = makeWs();
  const ctx = writeResolveContext({ outputPath: w.out, genOut: w.gen, fillsPath: w.fills });
  const md = fs.readFileSync(path.join(w.gen, "resolve", "context", "P.md"), "utf8");
  assert.match(md, /## SQL_X {2}\[new\]/);
  assert.match(md, /Key: `P\|SQL_X`/);
  const json = JSON.parse(fs.readFileSync(path.join(w.gen, "resolve", "findings.json"), "utf8"));
  assert.equal(json.inputHash, ctx.inputHash);

  setTriageStatus(w.out, w.gen, "P|SQL_X", "accepted", "n");
  setTriageStatus(w.out, w.gen, "P|DER_Q", "accepted", "n");
  writeResolveContext({ outputPath: w.out, genOut: w.gen, fillsPath: w.fills });
  assert.equal(fs.existsSync(path.join(w.gen, "resolve", "context", "P.md")), false);
});

test("findings.json records stale summaries and unreviewed findings for assistants run outside the UI", () => {
  const w = makeWs();
  writeResolveContext({ outputPath: w.out, genOut: w.gen, fillsPath: w.fills }, { summaryStale: ["P"] });
  const json = JSON.parse(fs.readFileSync(path.join(w.gen, "resolve", "findings.json"), "utf8"));
  assert.deepEqual(json.summaryStale, ["P"]);
  assert.deepEqual(json.unreviewed, ["P|DER_Q"]);
});
