import fs from "node:fs";
import path from "node:path";
import { resolvePlanPath, type PlannedWithUnreviewed } from "../parsers/resolvePlan.js";
import type { ResolveFinding } from "./resolveContext.js";

// "Plan anyway" lets the Plan prompt through while some findings have no AI review verdict yet. It must
// leave a record: who chose it, when, why, and for which findings. The choice is stored here as a grant
// (<gen>/resolve/plan-anyway.json); the server then stamps it into plan.json so the implement step shows it.

export type PlanAnywayGrant = PlannedWithUnreviewed;

const BOM = String.fromCharCode(0xfeff);

export function grantPath(gen: string): string {
  return path.join(gen, "resolve", "plan-anyway.json");
}

export function readGrant(gen: string): PlanAnywayGrant | null {
  try {
    const v = JSON.parse(fs.readFileSync(grantPath(gen), "utf8").replace(BOM, "")) as Partial<PlanAnywayGrant>;
    if (!Array.isArray(v.keys) || typeof v.by !== "string" || typeof v.at !== "string" || typeof v.reason !== "string") return null;
    return { keys: v.keys.map(String), by: v.by, at: v.at, reason: v.reason, scope: v.scope ?? null };
  } catch {
    return null;
  }
}

export function writeGrant(gen: string, grant: PlanAnywayGrant): void {
  const file = grantPath(gen);
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, JSON.stringify(grant, null, 2) + "\n", "utf8");
}

export const MIN_REASON_LENGTH = 10;

export function unreviewedKeys(findings: ResolveFinding[]): string[] {
  return findings.filter((f) => f.category === "unreviewed").map((f) => f.key);
}

/** The grant covers a scope when every finding still unreviewed in it was named when the choice was made. */
export function grantCovers(grant: PlanAnywayGrant | null, findings: ResolveFinding[]): boolean {
  if (!grant) return false;
  const keys = unreviewedKeys(findings);
  return keys.length > 0 && keys.every((k) => grant.keys.includes(k));
}

/**
 * When a plan was written after the grant and some granted findings are still unreviewed, put the record
 * into plan.json as `plannedWithUnreviewed`, so the person implementing sees that this plan was made before
 * the review covered them. The assistant is not trusted to copy it. Returns true when the file was changed.
 */
export function stampPlan(gen: string, grant: PlanAnywayGrant | null, findings: ResolveFinding[]): boolean {
  if (!grant) return false;
  const file = resolvePlanPath(gen);
  let text: string;
  let mtime: number;
  try {
    text = fs.readFileSync(file, "utf8");
    mtime = fs.statSync(file).mtimeMs;
  } catch {
    return false;
  }
  if (mtime < Date.parse(grant.at)) return false;
  const still = unreviewedKeys(findings).filter((k) => grant.keys.includes(k));
  if (still.length === 0) return false;
  let raw: Record<string, unknown>;
  try {
    raw = JSON.parse(text.replace(BOM, "")) as Record<string, unknown>;
  } catch {
    return false;
  }
  if (raw.plannedWithUnreviewed) return false;
  raw.plannedWithUnreviewed = { keys: still, by: grant.by, at: grant.at, reason: grant.reason, scope: grant.scope ?? null };
  const tmp = `${file}.tmp`;
  fs.writeFileSync(tmp, JSON.stringify(raw, null, 2) + "\n", "utf8");
  fs.renameSync(tmp, file);
  return true;
}
