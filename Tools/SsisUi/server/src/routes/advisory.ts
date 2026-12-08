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
} from "../pipeline/advisoryInstructions.js";
import { listPackages } from "../pipeline/commands.js";
import { detectStale, listAdvisoryFiles, readBenchSummary } from "../pipeline/advisoryArtifacts.js";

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

router.get("/", (req, res) => {
  const ws = requireWorkspace(req, res);
  if (!ws) return;
  const gen = genOut(ws.outputPath);
  const plan = readAdvisoryPlan(gen);
  const findings = readAdvisoryFindings(gen);

  // Implement instructions only once a human has approved at least one chunk;
  // otherwise the plan phase is what the user needs next.
  const anyApproved = plan.plan?.chunks.some((c) => c.status === "approved") ?? false;
  const packageNames = listPackages(ws);
  const instructions = anyApproved
    ? buildAdvisoryImplementInstructions(ws, gen, packageNames, plan.plan)
    : buildAdvisoryPlanInstructions(ws, gen, packageNames, findings.findingsByPackage, plan.plan);

  const stale = detectStale(gen);

  res.json({
    packAvailable: findings.packAvailable,
    findingsCount: findings.findingsCount,
    plan,
    instructions,
    // Every file the advisory flow writes, with what it is for and whether it exists yet.
    files: listAdvisoryFiles(gen),
    // True when plan.json was written from a scan that has since changed.
    stale: stale.stale,
    staleReason: stale.staleReason,
    // Null until a bench run has written bench-latest.json.
    bench: readBenchSummary(gen),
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
