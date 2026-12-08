import fs from "node:fs";

export type ChunkStatusUpdate<C> =
  | { ok: true; chunk: C }
  | { ok: false; reason: "no-plan" | "malformed" | "chunk-not-found" | "chunk-applied"; message: string };

const BOM = String.fromCharCode(0xfeff);

/**
 * Sets one chunk's status in a plan.json. Shared by the AI Advisory plan and the Resolve plan.
 * The file is edited as raw JSON so fields this server does not model survive the write, and the
 * write goes to a temp file that is then renamed over the plan, so a reader never sees a
 * half-written file. A chunk the AI already marked "applied" is refused: that status records work
 * done and must not be silently reverted.
 *
 * `parse` validates the file with the caller's own schema and returns its chunks, so each plan
 * keeps its own shape and its own "malformed" message.
 */
export function updatePlanChunkStatusAt<C extends { id: string; status: string }>(
  planPath: string,
  chunkId: string,
  status: "pending" | "approved" | "skipped",
  noPlanMessage: string,
  parse: (text: string) => { ok: true; chunks: C[] } | { ok: false; message: string },
): ChunkStatusUpdate<C> {
  let text: string;
  try {
    text = fs.readFileSync(planPath, "utf8");
  } catch {
    return { ok: false, reason: "no-plan", message: noPlanMessage };
  }
  const parsed = parse(text);
  if (!parsed.ok) return { ok: false, reason: "malformed", message: parsed.message };
  const existing = parsed.chunks.find((c) => c.id === chunkId);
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

  const raw = JSON.parse(text.startsWith(BOM) ? text.slice(1) : text) as { chunks: { id: string; status: string }[] };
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
