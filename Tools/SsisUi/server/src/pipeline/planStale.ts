import fs from "node:fs";
import type { ResolvePlan } from "../parsers/resolvePlan.js";
import { resolvePlanPath } from "../parsers/resolvePlan.js";

// A Resolve plan is checked against the findings it was made from, one package at a time. Approvals are
// given against specific evidence; when that evidence changes the approval no longer means anything, so
// the server refuses new approvals, blocks the implement prompt, and puts approved chunks back to pending.

type HashSource = { inputHash: string; packageHashes: Record<string, string> };

/**
 * Packages with open (pending or approved) chunks whose findings changed after the plan was written.
 * A plan carrying `packageHashes` is compared per package and a package missing from it counts as
 * stale (nothing proves what it was approved against). An older plan with only `inputHash` is compared
 * as a whole. A plan with neither cannot be judged and is left alone.
 */
export function stalePlanPackages(plan: ResolvePlan | null | undefined, ctx: HashSource): string[] {
  if (!plan) return [];
  const open = [...new Set(plan.chunks.filter((c) => c.status === "pending" || c.status === "approved").map((c) => c.package))];
  const stale: string[] = [];
  for (const pkg of open) {
    if (plan.packageHashes) {
      const recorded = plan.packageHashes[pkg];
      if (recorded === undefined || recorded !== (ctx.packageHashes[pkg] ?? "")) stale.push(pkg);
    } else if (plan.inputHash !== undefined && plan.inputHash !== ctx.inputHash) {
      stale.push(pkg);
    }
  }
  return stale.sort((a, b) => a.localeCompare(b));
}

const BOM = String.fromCharCode(0xfeff);

/** Puts approved chunks of the given packages back to pending. Returns the ids changed. */
export function resetApprovals(gen: string, packages: string[]): string[] {
  if (packages.length === 0) return [];
  const file = resolvePlanPath(gen);
  let text: string;
  try {
    text = fs.readFileSync(file, "utf8");
  } catch {
    return [];
  }
  let raw: { chunks?: { id: string; package: string; status: string }[] };
  try {
    raw = JSON.parse(text.startsWith(BOM) ? text.slice(1) : text);
  } catch {
    return [];
  }
  const changed: string[] = [];
  for (const c of raw.chunks ?? []) {
    if (c.status === "approved" && packages.includes(c.package)) {
      c.status = "pending";
      changed.push(c.id);
    }
  }
  if (changed.length === 0) return [];
  const tmp = `${file}.tmp`;
  fs.writeFileSync(tmp, JSON.stringify(raw, null, 2) + "\n", "utf8");
  fs.renameSync(tmp, file);
  return changed;
}
