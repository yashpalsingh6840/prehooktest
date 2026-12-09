import { Router, type Request, type Response } from "express";
import path from "node:path";
import { z } from "zod";
import { findWorkspace, type Workspace } from "./workspaces.js";
import { readResolvePlan, updateResolveChunkStatus } from "../parsers/resolvePlan.js";
import { parseAdvisoryAssistant } from "../pipeline/advisoryInstructions.js";
import { listPackages } from "../pipeline/commands.js";
import { resolveScope, scopeChunks } from "../pipeline/advisoryScope.js";
import { buildResolveContext, writeResolveContext } from "../pipeline/resolveContext.js";
import { ensureFreshSummary } from "../pipeline/summaryRefresh.js";
import { resetApprovals, stalePlanPackages } from "../pipeline/planStale.js";
import { getRun, listRuns, startRun } from "../pipeline/runner.js";
import { blockedBody, computeResolveBlock, planAnywayNote } from "../pipeline/resolveGate.js";
import {
  buildResolveInstructions,
  summarizeResolve,
  type ResolvePhase,
} from "../pipeline/resolveInstructions.js";

// Mounted at /api/workspaces/:id/resolve. Everything lives under <outputPath>/gen/resolve.
const router = Router({ mergeParams: true });

function genOut(outputPath: string) {
  return path.join(outputPath, "gen");
}

function requireWorkspace(req: Request, res: Response): Workspace | undefined {
  const ws = findWorkspace(req.params.id);
  if (!ws) {
    res.status(404).json({ error: "Workspace not found" });
    return undefined;
  }
  return ws;
}

// A human can only set these; "applied" and "failed" are written by the AI.
const ChunkStatusBody = z.object({ status: z.enum(["pending", "approved", "skipped"]) });

// Optional `?package=Name` scopes the prompt, counts and plan to one package; absent = every package.
// Optional `?assistant=claude|copilot` (default claude) picks the Execution guidance.
// Optional `?phase=plan|implement` overrides the automatic choice (implement once a chunk in scope is approved).
// Optional `?allowUnreviewed=1` lets the Plan prompt through while findings still lack an AI review verdict.
router.get("/", (req, res) => {
  const ws = requireWorkspace(req, res);
  if (!ws) return;
  const assistant = parseAdvisoryAssistant(req.query.assistant);
  if (!assistant) {
    res.status(400).json({ error: "assistant must be claude or copilot" });
    return;
  }
  const phaseQuery = req.query.phase;
  if (phaseQuery !== undefined && phaseQuery !== "plan" && phaseQuery !== "implement") {
    res.status(400).json({ error: "phase must be plan or implement" });
    return;
  }

  const gen = genOut(ws.outputPath);
  // The findings come from the final summary, which goes stale when an AI review or a re-validation
  // lands after it. Bring it up to date here (once per change) rather than rely on a button press.
  const scopeQuery = typeof req.query.package === "string" && req.query.package ? req.query.package : null;
  const refresh = ensureFreshSummary(ws, { startRun, getRun, listRuns }, scopeQuery ? (p) => p === scopeQuery : undefined);
  // Rebuilt on every request so the findings (and inputHash) are never older than the Validation page.
  const ctx = writeResolveContext(
    { outputPath: ws.outputPath, genOut: gen, fillsPath: ws.fillsPath },
    { summaryStale: refresh.stale.map((s) => s.package) },
  );
  let planState = readResolvePlan(gen);
  // Approvals were given against specific evidence. Where that evidence changed, put them back to pending now,
  // so a copied implement prompt can never act on them.
  const stalePkgs = stalePlanPackages(planState.plan, ctx);
  if (resetApprovals(gen, stalePkgs).length > 0) planState = readResolvePlan(gen);
  const allChunks = planState.plan?.chunks ?? [];

  const names = [...new Set([...listPackages(ws), ...ctx.byPackage.keys(), ...allChunks.map((c) => c.package)])].sort(
    (a, b) => a.localeCompare(b),
  );
  const resolved = resolveScope(req.query.package, names);
  if (!resolved.ok) {
    res.status(404).json({ error: resolved.message });
    return;
  }
  const scope = resolved.scope;

  const scopedChunks = scopeChunks(allChunks, scope);
  const phase: ResolvePhase =
    (phaseQuery as ResolvePhase | undefined) ?? (scopedChunks.some((c) => c.status === "approved") ? "implement" : "plan");

  // Only packages that have something to do are offered in the selector and the prompt.
  const summary = summarizeResolve(names, ctx.findings, planState.plan).filter(
    (p) => p.open.new + p.open.unreviewed + p.open.known > 0 || p.pending + p.approved > 0,
  );
  const scopedFindings = scope === null ? ctx.findings : (ctx.byPackage.get(scope) ?? []);
  const block = computeResolveBlock({
    phase,
    refresh,
    findings: scopedFindings,
    allowUnreviewed: req.query.allowUnreviewed === "1",
    stalePackages: stalePkgs.filter((p) => scope === null || p === scope),
  });
  const built = buildResolveInstructions(ws, gen, phase, summary, scope ?? undefined, assistant);
  const anywayNote = !block && phase === "plan" && req.query.allowUnreviewed === "1" ? planAnywayNote(scopedFindings) : null;
  const instructions = block ? { ...built, body: blockedBody(block) } : anywayNote ? { ...built, body: built.body + anywayNote } : built;

  const stale = stalePkgs.length > 0;
  res.json({
    scope: { package: scope },
    phase,
    findingsCount: scope === null ? ctx.findings.length : (ctx.byPackage.get(scope)?.length ?? 0),
    inputHash: ctx.inputHash,
    plan: planState.plan ? { ...planState, plan: { ...planState.plan, chunks: scopedChunks } } : planState,
    planTotal: allChunks.length,
    packages: summary,
    instructions,
    blocked: block,
    refresh: { state: refresh.state, message: refresh.message, runId: refresh.runId, packages: refresh.stale.map((x) => x.package) },
    stale,
    stalePackages: stalePkgs,
    packageHashes: ctx.packageHashes,
    staleReason: stale
      ? `plan.json was built from earlier validation findings for ${stalePkgs.join(", ")}: they have changed since, and any approvals there were reset to pending. Re-run the plan phase for them before approving chunks.`
      : null,
    // The findings themselves, so the popup can show what a chunk answers and record an accept.
    findings: scopedFindings,
  });
});

router.put("/plan/chunks/:chunkId", (req, res) => {
  const ws = requireWorkspace(req, res);
  if (!ws) return;
  const parsed = ChunkStatusBody.safeParse(req.body);
  if (!parsed.success) {
    res.status(400).json({ error: "body.status must be one of pending, approved, skipped" });
    return;
  }
  if (parsed.data.status === "approved") {
    // An approval is only valid against the findings it was made from.
    const state = readResolvePlan(genOut(ws.outputPath));
    const chunk = state.plan?.chunks.find((c) => c.id === req.params.chunkId);
    if (state.plan && chunk) {
      const ctx = buildResolveContext({ outputPath: ws.outputPath, genOut: genOut(ws.outputPath), fillsPath: ws.fillsPath });
      if (stalePlanPackages(state.plan, ctx).includes(chunk.package)) {
        res.status(409).json({
          error: `The findings for ${chunk.package} changed after this plan was made. Run the plan phase again, then approve the new chunks.`,
          code: "stale-plan",
        });
        return;
      }
    }
  }
  const result = updateResolveChunkStatus(genOut(ws.outputPath), req.params.chunkId, parsed.data.status);
  if (result.ok) {
    res.json({ chunk: result.chunk });
    return;
  }
  switch (result.reason) {
    case "no-plan":
    case "chunk-not-found":
      res.status(404).json({ error: result.message });
      return;
    case "chunk-applied":
      res.status(409).json({ error: result.message });
      return;
    case "malformed":
      res.status(422).json({ error: result.message });
      return;
  }
});

export default router;
