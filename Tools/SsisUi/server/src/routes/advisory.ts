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
import { ADVISORY_FOCUS } from "../parsers/advisoryPlan.js";
import {
  allocateRunId,
  estTokens,
  getRunDetail,
  isValidRunId,
  listRuns,
  readRunMeta,
  runDirOf,
  UsageBodySchema,
  withRunLogging,
  writeRunFiles,
  writeUsage,
  type RunContextFile,
} from "../pipeline/advisoryRuns.js";
import fs from "node:fs";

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

// ---- Run log (see pipeline/advisoryRuns.ts) ----

const RunBody = z.object({
  phase: z.enum(["plan", "implement"]),
  assistant: z.enum(["claude", "copilot"]).optional(),
  package: z.string().min(1).nullable().optional(),
  focus: z.array(z.enum(ADVISORY_FOCUS)).optional(),
});

/** Files the AI is pointed at in this scope: context, findings, coverage and the plan. */
const CONTEXT_EXTRA = new Set([
  "advisory/findings.json",
  "advisory/coverage.json",
  "advisory/plan.json",
  "advisory/PLAN.md",
]);

function contextFilesFor(gen: string, scope: string | null): RunContextFile[] {
  return scopeFiles(listAdvisoryFiles(gen), scope)
    .filter((e) => e.exists && (e.path.startsWith("advisory/context/") || CONTEXT_EXTRA.has(e.path)))
    .flatMap((e) => {
      try {
        const chars = fs.readFileSync(path.join(gen, e.path), "utf8").length;
        return [{ path: e.path, chars, estTokens: estTokens(chars) }];
      } catch {
        return [];
      }
    });
}

function inputHashOf(file: string): string | null {
  try {
    const v = JSON.parse(fs.readFileSync(file, "utf8").replace(/^﻿/, "")) as { inputHash?: unknown };
    return typeof v.inputHash === "string" ? v.inputHash : null;
  } catch {
    return null;
  }
}

// Builds the prompt exactly as GET / does for these options, then records it.
// The returned body is what the client copies; it already carries the runId and
// the Run logging section.
router.post("/runs", (req, res) => {
  const ws = requireWorkspace(req, res);
  if (!ws) return;
  const parsed = RunBody.safeParse(req.body);
  if (!parsed.success) {
    res.status(400).json({ error: "body needs phase plan|implement, and optional assistant, package and focus" });
    return;
  }
  const b = parsed.data;
  const assistant = b.assistant ?? "claude";
  const focus = b.focus && b.focus.length > 0
    ? ADVISORY_FOCUS.filter((f) => b.focus!.includes(f))
    : [...ADVISORY_FOCUS];

  const gen = genOut(ws.outputPath);
  const plan = readAdvisoryPlan(gen);
  const findings = readAdvisoryFindings(gen);
  const allChunks = plan.plan?.chunks ?? [];
  const names = knownPackageNames(listPackages(ws), findings.findingsByPackage, allChunks);
  const resolved = resolveScope(b.package ?? undefined, names);
  if (!resolved.ok) {
    res.status(404).json({ error: resolved.message });
    return;
  }
  const scope = resolved.scope;
  const instructions = b.phase === "implement"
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

  const runId = allocateRunId(gen, { phase: b.phase, scope });
  const body = withRunLogging(instructions.body, runId, runDirOf(gen, runId)!);
  writeRunFiles(gen, runId, {
    phase: b.phase,
    assistant,
    scope,
    focus,
    body,
    contextFiles: contextFilesFor(gen, scope),
    planInputHash:
      inputHashOf(path.join(gen, "advisory", "plan.json")) ??
      inputHashOf(path.join(gen, "advisory", "findings.json")),
  });
  res.json({ runId, body });
});

router.get("/runs", (req, res) => {
  const ws = requireWorkspace(req, res);
  if (!ws) return;
  res.json(listRuns(genOut(ws.outputPath)));
});

router.get("/runs/:runId", (req, res) => {
  const ws = requireWorkspace(req, res);
  if (!ws) return;
  if (!isValidRunId(req.params.runId)) {
    res.status(400).json({ error: "invalid run id" });
    return;
  }
  const detail = getRunDetail(genOut(ws.outputPath), req.params.runId);
  if (!detail) {
    res.status(404).json({ error: "run not found" });
    return;
  }
  res.json(detail);
});

router.put("/runs/:runId/usage", (req, res) => {
  const ws = requireWorkspace(req, res);
  if (!ws) return;
  if (!isValidRunId(req.params.runId)) {
    res.status(400).json({ error: "invalid run id" });
    return;
  }
  const dir = runDirOf(genOut(ws.outputPath), req.params.runId);
  if (!dir || !readRunMeta(dir)) {
    res.status(404).json({ error: "run not found" });
    return;
  }
  const body = UsageBodySchema.safeParse(req.body);
  if (!body.success) {
    res.status(400).json({
      error: "usage fields must be non-negative numbers (or null); notes is text up to 2000 characters",
      issues: body.error.issues.map((i) => `${i.path.join(".")}: ${i.message}`),
    });
    return;
  }
  res.json({ usage: writeUsage(dir, body.data) });
});

export default router;
