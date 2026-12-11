import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import type { GapSpec } from "./gaps.js";
import {
  DEFAULT_TRIAGE_RULES,
  buildValidationTriage,
  classify,
  componentClassIds,
  isDecided,
  isOmissionSubject,
  mergeItems,
  setTriageStatus,
} from "./validationTriage.js";

function gap(p: Partial<GapSpec>): GapSpec {
  return {
    GapId: p.GapId ?? "G",
    Package: p.Package ?? "P",
    Kind: p.Kind ?? "Unclassified",
    Tier: p.Tier ?? "Advisory",
    Location: p.Location ?? "",
    Reason: p.Reason ?? "",
    IsBlocking: false,
    PacketPath: null,
    EvidenceSha256: null,
    EvidenceRefId: p.EvidenceRefId ?? null,
    ExpectedFileName: null,
    TransformClassName: null,
  };
}

const ROWCOUNT_REASON =
  "Lookup 'LKP_Country' output 'Lookup No Match Output' counts rows into 'User::UnmatchedRows' via RowCount 'RC_UnmatchedRows', which nothing else in this package reads -- this count is not reproduced in generated code";

function merged(name: string, cls: string | null, t1: string, t2: string | null = null, rationale: string | null = null) {
  return mergeItems(
    "P",
    [{ gate: "Gate2", objectName: name, tier1Verdict: t1, tier2Verdict: t2, tier2Rationale: rationale }],
    new Map(cls ? [[name, cls]] : []),
  )[0];
}

test("mergeItems folds the Gate 2 and Gate 3 entries for one component into one item", () => {
  const items = mergeItems(
    "P",
    [
      { gate: "Gate2", scope: "DataFlow:DFT", objectName: "DER_X", tier1Verdict: "Unverifiable", tier2Verdict: null },
      { gate: "Gate3", scope: "InternalTransform", objectName: "DER_X", tier1Verdict: "Unverifiable", tier2Verdict: "AiSuspectedDiscrepancy", tier2Rationale: "r" },
    ],
    new Map([["DER_X", "Microsoft.DerivedColumn"]]),
  );
  assert.equal(items.length, 1);
  assert.deepEqual(items[0].gates, ["Gate2", "Gate3"]);
  assert.equal(items[0].tier2Verdict, "AiSuspectedDiscrepancy");
  assert.equal(items[0].componentClassId, "Microsoft.DerivedColumn");
});

test("isOmissionSubject picks the component the omission is about, not one mentioned in passing", () => {
  const g = gap({ Location: "DFT_LookupAndAggregate", Reason: ROWCOUNT_REASON });
  assert.equal(isOmissionSubject(g, "RC_UnmatchedRows"), true);
  assert.equal(isOmissionSubject(g, "LKP_Country"), false);
  assert.equal(isOmissionSubject(gap({ Location: "X.Performance", Reason: "LKP_Country: strategy at runtime" }), "LKP_Country"), false);
});

test("classify: LeftOnly + a generator gap that reports it not reproduced is known", () => {
  const g = gap({ Location: "DFT_LookupAndAggregate", Reason: ROWCOUNT_REASON });
  const t = classify(merged("RC_UnmatchedRows", "Microsoft.RowCount", "LeftOnly"), [g], DEFAULT_TRIAGE_RULES);
  assert.equal(t.category, "known");
  assert.equal(t.relatedGaps[0].location, "DFT_LookupAndAggregate");
});

test("classify: a passing mention in another gap does not make it known", () => {
  const g = gap({ Location: "DFT_LookupAndAggregate", Reason: ROWCOUNT_REASON });
  const t = classify(merged("LKP_Country", "Microsoft.Lookup", "LeftOnly"), [g], DEFAULT_TRIAGE_RULES);
  assert.equal(t.category, "new");
  assert.equal(t.relatedGaps.length, 1, "still shown as related");
});

test("classify: a Sort the validator cannot find is by design", () => {
  const t = classify(merged("SORT_A", "Microsoft.Sort", "LeftOnly", "AiConfirmedGap"), [], DEFAULT_TRIAGE_RULES);
  assert.equal(t.category, "byDesign");
  assert.equal(t.ruleId, "sort-folded-into-merge");
});

test("classify: a by-design rule never hides an AI-suspected discrepancy", () => {
  const t = classify(merged("SORT_A", "Microsoft.Sort", "LeftOnly", "AiSuspectedDiscrepancy"), [], DEFAULT_TRIAGE_RULES);
  assert.equal(t.category, "new");
});

test("classify: GETDATE discrepancy links to the generator's .GetDate advisory", () => {
  const g = gap({ Location: "P.GetDate", Reason: "GETDATE() is server-local time in SSIS" });
  const t = classify(
    merged("DER_Enrich", "Microsoft.DerivedColumn", "Unverifiable", "AiSuspectedDiscrepancy", "SSIS uses GETDATE() while generated uses ctx.LoadedAtUtc"),
    [g],
    DEFAULT_TRIAGE_RULES,
  );
  assert.equal(t.category, "known");
  assert.equal(t.ruleId, "getdate-timezone");
});

test("classify: GETDATE rule without the generator advisory stays new", () => {
  const t = classify(
    merged("DER_Enrich", "Microsoft.DerivedColumn", "Unverifiable", "AiSuspectedDiscrepancy", "GETDATE vs LoadedAtUtc"),
    [],
    DEFAULT_TRIAGE_RULES,
  );
  assert.equal(t.category, "new");
});

test("classify: Unverifiable with no AI verdict is unreviewed; a Tier 1 Mismatch is new", () => {
  assert.equal(classify(merged("DCONV", "Microsoft.DataConvert", "Unverifiable"), [], DEFAULT_TRIAGE_RULES).category, "unreviewed");
  assert.equal(classify(merged("SQL_X", null, "Mismatch"), [], DEFAULT_TRIAGE_RULES).category, "new");
});

test("classify: once the AI review has run, a component it gave no verdict is new, not unreviewed", () => {
  const t = classify(merged("DCONV", "Microsoft.DataConvert", "Unverifiable"), [], DEFAULT_TRIAGE_RULES, true);
  assert.equal(t.category, "new");
});

test("classify: TestOracle / LocalFileSourceData gaps are never evidence", () => {
  const g = gap({ Kind: "TestOracle", Location: "RC_X", Reason: "'RC_X' not generated" });
  assert.equal(classify(merged("RC_X", "Microsoft.RowCount", "LeftOnly"), [g], DEFAULT_TRIAGE_RULES).category, "new");
});

test("componentClassIds walks a spec generically", () => {
  const m = componentClassIds({ Executables: [{ Pipeline: { Components: [{ Name: "SORT_A", ComponentClassId: "Microsoft.Sort" }] } }] });
  assert.equal(m.get("SORT_A"), "Microsoft.Sort");
});

function write(file: string, value: unknown) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, typeof value === "string" ? value : JSON.stringify(value));
}

test("buildValidationTriage uses gate reports + ai-review when no final summary exists", () => {
  const out = fs.mkdtempSync(path.join(os.tmpdir(), "triage-"));
  const gr = path.join(out, "gate_reports", "P");
  write(path.join(gr, "gates", "P.gate1.json"), { package: "P", gate: 1, counts: {}, findings: [{ objectName: "SQL_X", verdict: "Mismatch" }, { objectName: "SQL_Y", verdict: "Match" }] });
  write(path.join(gr, "gates", "P.gate2.json"), {
    package: "P",
    gate: 2,
    counts: {},
    findings: [
      { objectName: "SORT_A", scope: "DataFlow:D", verdict: "LeftOnly" },
      { objectName: "DER_OK", scope: "DataFlow:D", verdict: "Unverifiable" },
      { objectName: "DER_Q", scope: "DataFlow:D", verdict: "Unverifiable" },
    ],
  });
  write(path.join(gr, "gates", "P.gate3.json"), { package: "P", gate: 3, counts: {}, findings: [] });
  write(path.join(gr, "ai_context", "P.ai-review.json"), [{ component: "DER_OK", verdict: "AiConfirmedMatch", rationale: "ok" }]);
  write(path.join(out, "extract", "packages", "P.spec.json"), { Components: [{ Name: "SORT_A", ComponentClassId: "Microsoft.Sort" }] });

  const t = buildValidationTriage(out, path.join(out, "gen"));
  // The AI review ran for P (ai-review.json is non-empty), so DER_Q is no longer "unreviewed".
  assert.deepEqual(t.counts, { new: 2, known: 0, byDesign: 1, unreviewed: 0 });
  assert.deepEqual(t.items.map((i) => i.objectName), ["DER_Q", "SQL_X", "SORT_A"]);
  assert.equal(t.rulesSource, "default");

  // A workspace rules file replaces the defaults.
  write(path.join(out, "validation-triage-rules.json"), []);
  const t2 = buildValidationTriage(out, path.join(out, "gen"));
  assert.equal(t2.rulesSource, "workspace");
  assert.equal(t2.items.find((i) => i.objectName === "SORT_A")?.category, "new");
});

test("a recorded decision is counted as decided, and goes stale when the finding changes", () => {
  const out = fs.mkdtempSync(path.join(os.tmpdir(), "triage-"));
  const gr = path.join(out, "gate_reports", "P");
  const gate1 = (verdict: string) =>
    write(path.join(gr, "gates", "P.gate1.json"), { package: "P", gate: 1, counts: {}, findings: [{ objectName: "SQL_X", verdict }] });
  gate1("Mismatch");
  const gen = path.join(out, "gen");

  assert.equal(setTriageStatus(out, gen, "P|NOPE", "fixed", ""), false);
  assert.equal(setTriageStatus(out, gen, "P|SQL_X", "accepted", "whole-package rollback by design"), true);
  let t = buildValidationTriage(out, gen);
  assert.equal(t.decided, 1);
  assert.equal(t.counts.new, 0);
  assert.equal(t.items[0].status?.status, "accepted");
  assert.equal(t.items[0].status?.stale, false);

  // The validator now reports something different for the same component -> stale, counted again.
  gate1("LeftOnly");
  t = buildValidationTriage(out, gen);
  assert.equal(t.items[0].status?.stale, true);
  assert.equal(t.decided, 0);
  assert.equal(t.counts.new, 1);
});

test("marking a finding fixed changes no count; the finding leaves the list only when it is no longer reported", () => {
  const out = fs.mkdtempSync(path.join(os.tmpdir(), "triage-"));
  const gr = path.join(out, "gate_reports", "P");
  const gate1 = (findings: unknown[]) => write(path.join(gr, "gates", "P.gate1.json"), { package: "P", gate: 1, counts: {}, findings });
  gate1([{ objectName: "SQL_X", verdict: "Mismatch" }]);
  const gen = path.join(out, "gen");
  const before = buildValidationTriage(out, gen);

  assert.equal(setTriageStatus(out, gen, "P|SQL_X", "fixed", "changed the fill"), true);
  const after = buildValidationTriage(out, gen);
  assert.deepEqual(after.counts, before.counts);
  assert.equal(after.decided, 0);
  assert.equal(after.items[0].status?.status, "fixed");
  assert.equal(isDecided(after.items[0]), false);

  // The validator reports the same thing again: still counted. Once it stops reporting it, it is gone.
  gate1([]);
  assert.equal(buildValidationTriage(out, gen).counts.new, 0);
});

test("buildValidationTriage prefers final-summary humanNeedsReview when present", () => {
  const out = fs.mkdtempSync(path.join(os.tmpdir(), "triage-"));
  const gr = path.join(out, "gate_reports", "P");
  write(path.join(gr, "gates", "P.gate1.json"), { package: "P", gate: 1, counts: {}, findings: [{ objectName: "SQL_X", verdict: "Mismatch" }] });
  write(path.join(gr, "final_review", "P.final-summary.json"), {
    package: "P",
    toolVerified: [],
    exception: [],
    aiVerified: [],
    humanNeedsReview: [{ gate: "Gate2", objectName: "DER_Z", tier1Verdict: "Unverifiable", tier2Verdict: "AiInconclusive" }],
  });
  const t = buildValidationTriage(out, path.join(out, "gen"));
  assert.deepEqual(t.items.map((i) => [i.objectName, i.category]), [["DER_Z", "new"]]);
});
