import fs from "node:fs";
import path from "node:path";
import { ADVISORY_COVERAGE_TARGET } from "./advisoryPlan.js";

// Mirrors `<out>/advisory/coverage.json`, written by `ssisx advisory-pack`: own
// generated-code line/branch coverage per package against the target. Parsed
// defensively (BOM-tolerant, never throws): a missing or unreadable file is a
// normal state (the Coverage step has not run), and bad fields degrade to null.

export type AdvisoryCoveragePackage = {
  name: string;
  ownLinePct: number | null;
  ownBranchPct: number | null;
  meetsTarget: boolean;
  reason: string | null;
};

export type AdvisoryCoverage = {
  target: number;
  available: boolean;
  packages: AdvisoryCoveragePackage[];
};

function pct(v: unknown): number | null {
  return typeof v === "number" && Number.isFinite(v) ? v : null;
}

/** Parses coverage.json text. Returns an unavailable result for anything unusable. */
export function parseAdvisoryCoverage(text: string): AdvisoryCoverage {
  const empty: AdvisoryCoverage = { target: ADVISORY_COVERAGE_TARGET, available: false, packages: [] };
  let raw: unknown;
  try {
    raw = JSON.parse(text.replace(/^﻿/, ""));
  } catch {
    return empty;
  }
  if (!raw || typeof raw !== "object" || Array.isArray(raw)) return empty;
  const obj = raw as { target?: unknown; packages?: unknown };
  const target = pct(obj.target) ?? ADVISORY_COVERAGE_TARGET;
  const list = Array.isArray(obj.packages) ? obj.packages : [];
  const packages: AdvisoryCoveragePackage[] = [];
  for (const item of list) {
    if (!item || typeof item !== "object") continue;
    const p = item as Record<string, unknown>;
    if (typeof p.name !== "string" || p.name.length === 0) continue;
    const linePct = pct(p.ownLinePct);
    packages.push({
      name: p.name,
      ownLinePct: linePct,
      ownBranchPct: pct(p.ownBranchPct),
      meetsTarget: typeof p.meetsTarget === "boolean" ? p.meetsTarget : linePct !== null && linePct >= target,
      reason: typeof p.reason === "string" && p.reason.length > 0 ? p.reason : null,
    });
  }
  return { target, available: true, packages };
}

/** Reads `<outDir>/advisory/coverage.json`. Absent or unreadable yields available:false. */
export function readAdvisoryCoverage(outDir: string): AdvisoryCoverage {
  let text: string;
  try {
    text = fs.readFileSync(path.join(outDir, "advisory", "coverage.json"), "utf8");
  } catch {
    return { target: ADVISORY_COVERAGE_TARGET, available: false, packages: [] };
  }
  return parseAdvisoryCoverage(text);
}
