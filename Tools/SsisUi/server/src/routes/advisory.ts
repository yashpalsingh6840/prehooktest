import { Router, type Request, type Response } from "express";
import path from "node:path";
import { z } from "zod";
import { findWorkspace, type Workspace } from "./workspaces.js";
import {
  readAdvisoryFindings,
  readAdvisoryPlan,
  updateAdvisoryChunkStatus,
} from "../parsers/advisoryPlan.js";
import {
  buildAdvisoryImplementInstructions,
  buildAdvisoryPlanInstructions,
  parseAdvisoryAssistant,
  parseAdvisoryFocus,
} from "../pipeline/advisoryInstructions.js";
import { readAdvisoryCoverage, type AdvisoryCoveragePackage } from "../parsers/advisoryCoverage.js";
import { listPackages } from "../pipeline/commands.js";
import { detectStale, listAdvisoryFiles, readBenchSummary } from "../pipeline/advisoryArtifacts.js";
import {
  knownPackageNames,
  packageRows,
  resolveScope,
  scopeChunks,
  scopeFiles,
  scopeFindingsCount,
} from "../pipeline/advisoryScope.js";

// Mounted at /api/workspaces/:id/advisory (mergeParams so :id from the parent
// mount is visible here). Everything lives under <outputPath>/gen/advisory,
// the folder `ssisx advisory-pack --out <gen>` writes.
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

// A human can only set these. "applied" and "failed" are written by the AI
// during implementation and are never accepted from the UI.
const ChunkStatusBody = z.object({
  status: z.enum(["pending", "approved", "skipped"]),
});

// Optional `?package=Name` scopes the counts, files, plan chunks and instructions
// to one package. Without it everything is workspace-wide, as before.
// Optional `?assistant=claude|copilot` (default claude) picks the execution guidance
// in the instructions body; every other field is the same for both.
router.get("/", (req, res) => {
  const ws = requireWorkspace(req, res);
  if (!ws) return;
  const assistant = parseAdvisoryAssistant(req.query.assistant);
  if (!assistant) {
    res.status(400).json({ error: "assistant must be claude or copilot" });
    return;
  }
  // Optional `?focus=perf,robustness,maintainability,test` limits the review
  // dimensions; absent means every dimension.
  const focus = parseAdvisoryFocus(req.query.focus);
  if (!focus) {
    res.status(400).json({ error: "focus must be a comma list of perf, robustness, maintainability, test" });
    return;
  }
  const gen = genOut(ws.outputPath);
  const plan = readAdvisoryPlan(gen);
  const findings = readAdvisoryFindings(gen);
  const allChunks = plan.plan?.chunks ?? [];

  const extracted = listPackages(ws);
  const names = knownPackageNames(extracted, findings.findingsByPackage, allChunks);
  const resolved = resolveScope(req.query.package, names);
  if (!resolved.ok) {
    res.status(404).json({ error: resolved.message });
    return;
  }
  const scope = resolved.scope;

  // Implement instructions only once a human has approved at least one chunk
  // in scope; otherwise the plan phase is what the user needs next.
  const scopedChunks = scopeChunks(allChunks, scope);
  const anyApproved = scopedChunks.some((c) => c.status === "approved");
  const instructions = anyApproved
    ? buildAdvisoryImplementInstructions(ws, gen, names, plan.plan, scope ?? undefined, assistant, focus)
    : buildAdvisoryPlanInstructions(
        ws,
        gen,
        names,
        findings.findingsByPackage,
        plan.plan,
        scope ?? undefined,
        assistant,
        focus,
      );

  const stale = detectStale(gen);
  const coverage = readAdvisoryCoverage(gen);
  const coverageScoped: AdvisoryCoveragePackage[] = scope === null
    ? coverage.packages
    : coverage.packages.filter((p) => p.name === scope);

  res.json({
    // The selected scope, or null for every package.
    scope: { package: scope },
    packAvailable: findings.packAvailable,
    findingsCount: scopeFindingsCount(findings.findingsCount, findings.findingsByPackage, scope),
    // Chunks are filtered to the scope; planTotal is always the whole plan's count.
    plan:
      plan.plan && scope !== null
        ? { ...plan, plan: { ...plan.plan, chunks: scopedChunks } }
        : plan,
    planTotal: allChunks.length,
    instructions,
    // Every file the advisory flow writes, with what it is for and whether it exists yet.
    files: scopeFiles(listAdvisoryFiles(gen), scope),
    // One row per package, for the selector in the popup.
    packages: packageRows(names, gen, findings.findingsByPackage, allChunks),
    // True when plan.json was written from a scan that has since changed.
    stale: stale.stale,
    staleReason: stale.staleReason,
    // Null until a bench run has written bench-latest.json. Not scoped: the
    // client filters it to the selected package.
    bench: readBenchSummary(gen),
    // Own-code coverage vs the target, filtered to the scope. available=false
    // (and no packages) until the Coverage step has written advisory/coverage.json.
    coverage: { target: coverage.target, available: coverage.available, packages: coverageScoped.map((p) => ({
      name: p.name,
      ownLinePct: p.ownLinePct,
      ownBranchPct: p.ownBranchPct,
      meetsTarget: p.meetsTarget,
      reason: p.reason,
    })) },
    // The review dimensions this instruction body was built for.
    focus,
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

  const result = updateAdvisoryChunkStatus(
    genOut(ws.outputPath),
    req.params.chunkId,
    parsed.data.status,
  );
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
