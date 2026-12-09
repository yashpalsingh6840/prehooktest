import fs from "node:fs";
import path from "node:path";
import { z } from "zod";
import { updatePlanChunkStatusAt, type ChunkStatusUpdate } from "./planStatus.js";

// Mirrors `<gen>/resolve/plan.json`, written by the AI during the Resolve step's plan phase (see
// pipeline/resolveInstructions.ts). The AI proposes chunks; a human flips `status` to "approved"
// before anything is implemented.

/** What a chunk does about a validation finding. Each route may write only its own paths. */
export const RESOLVE_ROUTES = [
  "fill",
  "decision",
  "accept",
  "config",
  "tool-gap",
  "validator-rule",
  "rerun-review",
] as const;
export type ResolveRoute = (typeof RESOLVE_ROUTES)[number];

// The AI often writes `null` for a field that does not apply; treat null like absent.
const opt = <T extends z.ZodTypeAny>(s: T) => s.nullish().transform((v) => v ?? undefined);

const ChunkSchema = z.object({
  id: z.string().min(1),
  title: z.string(),
  package: z.string(),
  /** TriageItem.key values ("<package>|<component>") this chunk answers. */
  findingKeys: z.array(z.string()).default([]),
  route: z.enum(RESOLVE_ROUTES),
  // Older plans may say "opus"; Resolve only uses haiku or sonnet, so treat it as sonnet.
  model: z.preprocess((v) => (v === "opus" ? "sonnet" : v), z.enum(["haiku", "sonnet"])),
  files: z.array(z.string()).default([]),
  instruction: z.string().default(""),
  verification: z.string().default(""),
  /** For route "accept": the written reason a human is asked to approve. */
  proposedNote: opt(z.string()),
  /** For route "validator-rule": a TriageRule-shaped object the human copies into the rules file. */
  proposedRule: opt(z.record(z.unknown())),
  status: z.enum(["pending", "approved", "skipped", "applied", "failed"]),
  /** Written by the AI when it applies or fails the chunk. */
  result: opt(z.string()),
});

/** Recorded when the plan was made while some findings had no AI review verdict yet ("Plan anyway"). */
const PlannedWithUnreviewedSchema = z.object({
  keys: z.array(z.string()),
  by: z.string(),
  at: z.string(),
  reason: z.string(),
  scope: z.string().nullish().transform((v) => v ?? null),
});
export type PlannedWithUnreviewed = z.infer<typeof PlannedWithUnreviewedSchema>;

const PlanSchema = z.object({
  generatedAt: z.string().optional(),
  inputHash: z.string().optional(),
  /** package -> hash from findings.json at plan time; staleness is judged per package against this. */
  packageHashes: z.record(z.string()).optional(),
  plannedWithUnreviewed: PlannedWithUnreviewedSchema.optional(),
  chunks: z.array(ChunkSchema),
});

export type ResolveChunk = z.infer<typeof ChunkSchema>;
export type ResolvePlan = z.infer<typeof PlanSchema>;
export type ResolveChunkStatus = ResolveChunk["status"];

export type ResolvePlanError = { message: string; issues: string[] };

export type ResolvePlanResult =
  | { available: false; plan: null; error: null }
  | { available: true; plan: ResolvePlan; error: null }
  | { available: true; plan: null; error: ResolvePlanError };

export function resolvePlanPath(gen: string): string {
  return path.join(gen, "resolve", "plan.json");
}

export function parseResolvePlan(
  text: string,
): { ok: true; plan: ResolvePlan } | { ok: false; error: ResolvePlanError } {
  let raw: unknown;
  try {
    raw = JSON.parse(text.charCodeAt(0) === 0xfeff ? text.slice(1) : text);
  } catch (e) {
    return { ok: false, error: { message: `resolve plan.json is not valid JSON: ${(e as Error).message}`, issues: [] } };
  }
  const r = PlanSchema.safeParse(raw);
  if (r.success) return { ok: true, plan: r.data };
  const issues = r.error.issues.map((i) => `${i.path.join(".") || "(root)"}: ${i.message}`);
  return { ok: false, error: { message: "resolve plan.json does not match the Resolve plan schema.", issues } };
}

/** Absent is a normal state (the plan phase has not run); a present but unusable file reports why. */
export function readResolvePlan(gen: string): ResolvePlanResult {
  let text: string;
  try {
    text = fs.readFileSync(resolvePlanPath(gen), "utf8");
  } catch {
    return { available: false, plan: null, error: null };
  }
  const parsed = parseResolvePlan(text);
  return parsed.ok
    ? { available: true, plan: parsed.plan, error: null }
    : { available: true, plan: null, error: parsed.error };
}

/** A human can only set pending / approved / skipped; applied / failed are written by the AI. */
export function updateResolveChunkStatus(
  gen: string,
  chunkId: string,
  status: "pending" | "approved" | "skipped",
): ChunkStatusUpdate<ResolveChunk> {
  return updatePlanChunkStatusAt<ResolveChunk>(
    resolvePlanPath(gen),
    chunkId,
    status,
    "No Resolve plan exists yet.",
    (text) => {
      const parsed = parseResolvePlan(text);
      return parsed.ok ? { ok: true, chunks: parsed.plan.chunks } : { ok: false, message: parsed.error.message };
    },
  );
}
