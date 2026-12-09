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
import { blockedBody, computeResolveBlock, planAnywayNote, plannedWithUnreviewedNote } from "../pipeline/resolveGate.js";
import { actorFrom, appendAudit, evidenceHashes, NAME_REQUIRED, readAudit, recordRulesVersion } from "../pipeline/audit.js";
import { grantCovers, MIN_REASON_LENGTH, readGrant, stampPlan, unreviewedKeys, writeGrant } from "../pipeline/planAnyway.js";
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
  recordRulesVersion(ws.outputPath);
  const grant = readGrant(gen);
  // The recorded "Plan anyway" choice goes into plan.json by the server, not by the assistant.
  if (stampPlan(gen, grant, ctx.findings)) {
    appendAudit(ws.outputPath, {
      who: grant!.by,
      osUser: null,
      host: null,
      action: "plan-stamped-with-unreviewed",
      result: "recorded",
      details: { keys: grant!.keys, reason: grant!.reason },
    });
  }
  let planState = readResolvePlan(gen);
  // Approvals were given against specific evidence. Where that evidence changed, put them back to pending now,
  // so a copied implement prompt can never act on them.
  const stalePkgs = stalePlanPackages(planState.plan, ctx);
  const reset = resetApprovals(gen, stalePkgs);
  if (reset.length > 0) {
    // Not a person's decision, but it changes what is approved, so it is written down too.
    for (const pkg of stalePkgs) {
      const ids = (planState.plan?.chunks ?? []).filter((c) => c.package === pkg && reset.includes(c.id)).map((c) => c.id);
      if (ids.length === 0) continue;
      appendAudit(ws.outputPath, {
        who: "(the app)",
        osUser: null,
        host: null,
        action: "approvals-reset",
        package: pkg,
        result: "findings-changed",
        hashes: evidenceHashes(ws, pkg, ctx.packageHashes[pkg] ?? null),
        details: { chunks: ids, planHash: planState.plan?.packageHashes?.[pkg] ?? null },
      });
    }
    planState = readResolvePlan(gen);
  }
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
    // The flag only counts when a recorded choice (who, why) covers every unreviewed finding in scope.
    allowUnreviewed: req.query.allowUnreviewed === "1" && grantCovers(grant, scopedFindings),
    stalePackages: stalePkgs.filter((p) => scope === null || p === scope),
  });
  const built = buildResolveInstructions(ws, gen, phase, summary, scope ?? undefined, assistant);
  const anywayNote =
    !block && phase === "plan" && req.query.allowUnreviewed === "1" && grant && grantCovers(grant, scopedFindings)
      ? planAnywayNote(scopedFindings, grant)
      : null;
  const planned = planState.plan?.plannedWithUnreviewed;
  const plannedNote = !block && phase === "implement" && planned ? plannedWithUnreviewedNote(planned) : null;
  const instructions = block
    ? { ...built, body: blockedBody(block) }
    : anywayNote
      ? { ...built, body: built.body + anywayNote }
      : plannedNote
        ? { ...built, body: built.body + plannedNote }
        : built;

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
    /** The recorded "Plan anyway" choice, and whether it covers every unreviewed finding in scope right now. */
    planAnyway: grant ? { ...grant, covers: grantCovers(grant, scopedFindings) } : null,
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

const PlanAnywayBody = z.object({
  package: z.string().nullish(),
  reason: z.string().trim().min(MIN_REASON_LENGTH, `Say why in at least ${MIN_REASON_LENGTH} characters.`),
});

// Record the choice to plan before the AI review has covered every finding: who, when, why, which findings.
router.post("/plan-anyway", (req, res) => {
  const ws = requireWorkspace(req, res);
  if (!ws) return;
  const actor = actorFrom(req);
  if (!actor) {
    res.status(400).json({ error: NAME_REQUIRED });
    return;
  }
  const parsed = PlanAnywayBody.safeParse(req.body);
  if (!parsed.success) {
    res.status(400).json({ error: parsed.error.issues.map((i) => i.message).join("; ") });
    return;
  }
  const gen = genOut(ws.outputPath);
  const ctx = buildResolveContext({ outputPath: ws.outputPath, genOut: gen, fillsPath: ws.fillsPath });
  const scope = parsed.data.package || null;
  const inScope = scope === null ? ctx.findings : (ctx.byPackage.get(scope) ?? []);
  const keys = unreviewedKeys(inScope);
  if (keys.length === 0) {
    res.status(400).json({ error: "No finding is waiting for an AI review, so there is nothing to plan anyway." });
    return;
  }
  const grant = { keys, by: actor.name, at: new Date().toISOString(), reason: parsed.data.reason, scope };
  writeGrant(gen, grant);
  const pkgs = [...new Set(inScope.filter((f) => f.category === "unreviewed").map((f) => f.package))];
  for (const pkg of pkgs) {
    appendAudit(ws.outputPath, {
      who: actor.name,
      osUser: actor.osUser,
      host: actor.host,
      action: "plan-anyway",
      package: pkg,
      result: "recorded",
      note: grant.reason,
      hashes: evidenceHashes(ws, pkg, ctx.packageHashes[pkg] ?? null),
      details: { keys: keys.filter((k) => k.startsWith(`${pkg}|`)), scope },
    });
  }
  res.json({ grant });
});

// The newest audit lines, oldest first.
router.get("/audit", (req, res) => {
  const ws = requireWorkspace(req, res);
  if (!ws) return;
  const limit = Math.min(Math.max(Number(req.query.limit) || 200, 1), 2000);
  res.json({ entries: readAudit(ws.outputPath, limit) });
});

router.put("/plan/chunks/:chunkId", (req, res) => {
  const ws = requireWorkspace(req, res);
  if (!ws) return;
  const actor = actorFrom(req);
  if (!actor) {
    res.status(400).json({ error: NAME_REQUIRED });
    return;
  }
  const parsed = ChunkStatusBody.safeParse(req.body);
  if (!parsed.success) {
    res.status(400).json({ error: "body.status must be one of pending, approved, skipped" });
    return;
  }
  const gen = genOut(ws.outputPath);
  const before = readResolvePlan(gen);
  const existing = before.plan?.chunks.find((c) => c.id === req.params.chunkId);
  const ctx = buildResolveContext({ outputPath: ws.outputPath, genOut: gen, fillsPath: ws.fillsPath });
  // Every decision is written down with the evidence it was made against, including a refused one.
  const record = (action: string, result: string, note?: string) => {
    if (!existing) return;
    appendAudit(ws.outputPath, {
      who: actor.name,
      osUser: actor.osUser,
      host: actor.host,
      action,
      package: existing.package,
      target: existing.id,
      result,
      note,
      hashes: evidenceHashes(ws, existing.package, ctx.packageHashes[existing.package] ?? null),
      details: {
        route: existing.route,
        model: existing.model,
        title: existing.title,
        findingKeys: existing.findingKeys,
        from: existing.status,
        to: parsed.data.status,
        plannedWithUnreviewed: before.plan?.plannedWithUnreviewed?.keys.some((k) => existing.findingKeys.includes(k)) ?? false,
      },
    });
  };
  if (parsed.data.status === "approved" && before.plan && existing) {
    // An approval is only valid against the findings it was made from.
    if (stalePlanPackages(before.plan, ctx).includes(existing.package)) {
      record("chunk-approve", "refused-stale-plan");
      res.status(409).json({
        error: `The findings for ${existing.package} changed after this plan was made. Run the plan phase again, then approve the new chunks.`,
        code: "stale-plan",
      });
      return;
    }
  }
  const result = updateResolveChunkStatus(gen, req.params.chunkId, parsed.data.status);
  if (result.ok) {
    record(`chunk-${parsed.data.status}`, "ok");
    res.json({ chunk: result.chunk });
    return;
  }
  switch (result.reason) {
    case "no-plan":
    case "chunk-not-found":
      res.status(404).json({ error: result.message });
      return;
    case "chunk-applied":
      record(`chunk-${parsed.data.status}`, "refused-applied");
      res.status(409).json({ error: result.message });
      return;
    case "malformed":
      res.status(422).json({ error: result.message });
      return;
  }
});

export default router;
