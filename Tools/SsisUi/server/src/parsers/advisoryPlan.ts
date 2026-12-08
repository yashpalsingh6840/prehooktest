import fs from "node:fs";
import path from "node:path";
import { z } from "zod";

// Mirrors `<out>/advisory/plan.json`, written by the AI Advisory step (see
// pipeline/advisoryInstructions.ts). The AI proposes chunks; a human flips
// `status` to "approved" before anything is implemented.

export const ADVISORY_CATEGORIES = ["perf", "robustness", "maintainability", "test"] as const;
/** The review dimensions a user can focus the AI on (the popup's checkboxes). */
export const ADVISORY_FOCUS = ["perf", "robustness", "maintainability", "test"] as const;
export type AdvisoryFocus = (typeof ADVISORY_FOCUS)[number];
/** Target own-code line coverage, as set by ssisx advisory-pack. */
export const ADVISORY_COVERAGE_TARGET = 80;

// plan.json written before "maintainability" existed says "readability". Map it on read
// so older plans still load and render; the value is never written back as readability.
const CategorySchema = z.preprocess(
  (v) => (v === "readability" ? "maintainability" : v),
  z.enum(ADVISORY_CATEGORIES),
);

export const AdvisoryTestsSchema = z.object({
  required: z.boolean(),
  description: z.string(),
  files: z.array(z.string()),
});

/** Legacy plans have no tests field; they read as "no tests stated". */
export const NO_TESTS: AdvisoryTests = { required: false, description: "", files: [] };
export const ADVISORY_SEVERITIES = ["info", "warning", "high"] as const;
export const ADVISORY_RISKS = ["low", "medium", "high"] as const;
export const ADVISORY_HOMES = ["emitter", "appsettings", "fill", "etl-core"] as const;
export const ADVISORY_MODELS = ["haiku", "sonnet", "opus"] as const;
export const ADVISORY_STATUSES = ["pending", "approved", "applied", "failed", "skipped"] as const;

export const AdvisoryChunkSchema = z.object({
  id: z.string().min(1),
  title: z.string(),
  package: z.string(),
  category: CategorySchema,
  severity: z.enum(ADVISORY_SEVERITIES),
  estimatedGain: z.string(),
  risk: z.enum(ADVISORY_RISKS),
  behaviourPreserving: z.boolean(),
  needsDecision: z.boolean(),
  home: z.enum(ADVISORY_HOMES),
  model: z.enum(ADVISORY_MODELS),
  files: z.array(z.string()),
  instruction: z.string(),
  verification: z.string(),
  // Required for any chunk that adds or changes code (the implement phase enforces it);
  // optional here so legacy plan.json files without it still parse.
  tests: AdvisoryTestsSchema.default(NO_TESTS),
  /** What the chunk is expected to do to the package's own-code coverage. */
  coverageImpact: z.string().optional(),
  status: z.enum(ADVISORY_STATUSES),
});

export const AdvisoryPlanSchema = z.object({
  generatedAt: z.string(),
  inputHash: z.string(),
  chunks: z.array(AdvisoryChunkSchema),
});

export type AdvisoryChunk = z.infer<typeof AdvisoryChunkSchema>;
export type AdvisoryPlan = z.infer<typeof AdvisoryPlanSchema>;
export type AdvisoryChunkStatus = AdvisoryChunk["status"];
export type AdvisoryTests = z.infer<typeof AdvisoryTestsSchema>;

/** Returned instead of a plan when the file exists but cannot be used. */
export type AdvisoryPlanError = {
  kind: "malformed";
  message: string;
  issues: { path: string; message: string }[];
};

export type ParseAdvisoryPlanResult =
  | { ok: true; plan: AdvisoryPlan }
  | { ok: false; error: AdvisoryPlanError };

/**
 * Parses plan.json text. Never throws: invalid JSON or a schema mismatch comes
 * back as a `malformed` error object with per-field issues, so the UI can show
 * exactly what the AI got wrong.
 */
export function parseAdvisoryPlan(text: string): ParseAdvisoryPlanResult {
  let raw: unknown;
  try {
    raw = JSON.parse(text.replace(/^﻿/, ""));
  } catch (e) {
    return {
      ok: false,
      error: {
        kind: "malformed",
        message: `plan.json is not valid JSON: ${(e as Error).message}`,
        issues: [],
      },
    };
  }
  const result = AdvisoryPlanSchema.safeParse(raw);
  if (!result.success) {
    const issues = result.error.issues.map((i) => ({
      path: i.path.join(".") || "(root)",
      message: i.message,
    }));
    return {
      ok: false,
      error: {
        kind: "malformed",
        message: `plan.json does not match the advisory plan schema (${issues.length} issue(s))`,
        issues,
      },
    };
  }
  return { ok: true, plan: result.data };
}

export type AdvisoryPlanResult =
  | { available: false; plan: null; error: null }
  | { available: true; plan: AdvisoryPlan; error: null }
  | { available: true; plan: null; error: AdvisoryPlanError };

/**
 * Reads `<outDir>/advisory/plan.json`. Absent is a normal state (the advisory
 * step has not run yet) and yields `available: false`. A present but unusable
 * file yields `available: true` with an error object.
 */
export function readAdvisoryPlan(outDir: string): AdvisoryPlanResult {
  const planPath = path.join(outDir, "advisory", "plan.json");
  let text: string;
  try {
    text = fs.readFileSync(planPath, "utf8");
  } catch {
    return { available: false, plan: null, error: null };
  }
  const parsed = parseAdvisoryPlan(text);
  if (parsed.ok) return { available: true, plan: parsed.plan, error: null };
  return { available: true, plan: null, error: parsed.error };
}

export type AdvisoryFindingsSummary = {
  packAvailable: boolean;
  findingsCount: number;
  /** Finding count per package, for the instruction builder's package list. */
  findingsByPackage: Map<string, number>;
};

/**
 * Reads `<outDir>/advisory/findings.json` (written by `ssisx advisory-pack`).
 * Absent or unreadable is reported as `packAvailable: false`, never thrown.
 */
export function readAdvisoryFindings(outDir: string): AdvisoryFindingsSummary {
  const empty: AdvisoryFindingsSummary = {
    packAvailable: false,
    findingsCount: 0,
    findingsByPackage: new Map(),
  };
  let raw: unknown;
  try {
    raw = JSON.parse(fs.readFileSync(path.join(outDir, "advisory", "findings.json"), "utf8").replace(/^﻿/, ""));
  } catch {
    return empty;
  }
  const findings = (raw as { findings?: unknown })?.findings;
  if (!Array.isArray(findings)) return { ...empty, packAvailable: true };
  const byPackage = new Map<string, number>();
  for (const f of findings) {
    const pkg = (f as { package?: unknown })?.package;
    if (typeof pkg === "string") byPackage.set(pkg, (byPackage.get(pkg) ?? 0) + 1);
  }
  return { packAvailable: true, findingsCount: findings.length, findingsByPackage: byPackage };
}

export type UpdateChunkStatusResult =
  | { ok: true; chunk: AdvisoryChunk }
  | { ok: false; reason: "no-plan" | "malformed" | "chunk-not-found" | "chunk-applied"; message: string };

/**
 * Sets one chunk's status in `<outDir>/advisory/plan.json`. The file is edited
 * as raw JSON so fields this server does not model survive the write, and the
 * write goes to a temp file that is then renamed over plan.json, so a reader
 * never sees a half-written file. A chunk the AI already marked "applied" is
 * refused: that status records work done and must not be silently reverted.
 */
export function updateAdvisoryChunkStatus(
  outDir: string,
  chunkId: string,
  status: "pending" | "approved" | "skipped",
): UpdateChunkStatusResult {
  const planPath = path.join(outDir, "advisory", "plan.json");
  let text: string;
  try {
    text = fs.readFileSync(planPath, "utf8");
  } catch {
    return { ok: false, reason: "no-plan", message: "No advisory plan exists yet." };
  }
  const parsed = parseAdvisoryPlan(text);
  if (!parsed.ok) {
    return { ok: false, reason: "malformed", message: parsed.error.message };
  }
  const existing = parsed.plan.chunks.find((c) => c.id === chunkId);
  if (!existing) {
    return { ok: false, reason: "chunk-not-found", message: `No chunk '${chunkId}' in plan.json.` };
  }
  if (existing.status === "applied") {
    return {
      ok: false,
      reason: "chunk-applied",
      message: `Chunk '${chunkId}' is already applied and its status cannot be changed.`,
    };
  }

  const raw = JSON.parse(text.replace(/^﻿/, "")) as { chunks: { id: string; status: string }[] };
  const target = raw.chunks.find((c) => c.id === chunkId);
  if (!target) {
    return { ok: false, reason: "chunk-not-found", message: `No chunk '${chunkId}' in plan.json.` };
  }
  target.status = status;

  const tmp = `${planPath}.tmp`;
  fs.writeFileSync(tmp, JSON.stringify(raw, null, 2) + "\n", "utf8");
  fs.renameSync(tmp, planPath);
  return { ok: true, chunk: { ...existing, status } };
}
