import type { Workspace } from "../routes/workspaces.js";
import { staleSummaries, type SummaryFreshness } from "../parsers/gateReports.js";
import type { RunRow } from "./runner.js";

/** The run bookkeeping this needs, passed in so it can be tested without a database or a process. */
export type RefreshDeps = {
  startRun: (ws: Workspace, step: "final-summary", pkg: undefined) => RunRow;
  getRun: (id: string) => Pick<RunRow, "status"> | undefined;
  listRuns: (workspaceId: string) => Pick<RunRow, "status">[];
};

// Keeps the final summary current without a person remembering to press a button.
//
// The Resolve findings are read from the final summary. When an AI review (or a re-validation)
// lands after it, the summary no longer reflects them, so Resolve would see "no AI verdict yet" for
// findings that were in fact reviewed. This starts Final Summary (a mechanical merge, no AI) for the
// workspace when that happens, once per distinct staleness, and reports what it is doing.

export type RefreshState = {
  /** fresh: nothing to do. refreshing: Final Summary is running. waiting: another run is in
   * progress, so it will start after. failed: it ran or could not start, and the summary is still old. */
  state: "fresh" | "refreshing" | "waiting" | "failed";
  stale: SummaryFreshness[];
  message: string | null;
  runId: string | null;
};

type Attempt = { signature: string; runId: string | null; startError: string | null };
const attempts = new Map<string, Attempt>();

function signatureOf(stale: SummaryFreshness[]): string {
  return stale.map((s) => `${s.package}:${s.signature}`).join("|");
}

/** `inScope` limits which packages count (the Resolve popup can be scoped to one package). */
export function ensureFreshSummary(ws: Workspace, deps: RefreshDeps, inScope?: (pkg: string) => boolean): RefreshState {
  const all = staleSummaries(ws.outputPath);
  const stale = inScope ? all.filter((s) => inScope(s.package)) : all;
  if (all.length === 0) {
    attempts.delete(ws.id);
    return { state: "fresh", stale: [], message: null, runId: null };
  }
  if (stale.length === 0) return { state: "fresh", stale: [], message: null, runId: null };

  // A review or gate report that is not complete JSON yet (an assistant is still writing it) is not merged:
  // the merge would fail or use partial data. This clears by itself once the file is complete.
  const incomplete = stale.find((s) => s.reason === "incomplete");
  if (incomplete) {
    return {
      state: "failed",
      stale,
      message: `${incomplete.package}: ${incomplete.detail ?? "an input file"} is not complete JSON yet, so findings were not refreshed. Wait for the assistant to finish writing it; this clears by itself.`,
      runId: null,
    };
  }

  // The attempt covers every stale package in the workspace, so one run brings them all up to date.
  const signature = signatureOf(all);
  const prior = attempts.get(ws.id);
  if (prior && prior.signature === signature) {
    if (prior.startError) {
      return { state: "failed", stale, message: `Final Summary could not start: ${prior.startError}`, runId: null };
    }
    const run = prior.runId ? deps.getRun(prior.runId) : undefined;
    if (run?.status === "running") {
      return { state: "refreshing", stale, message: "Updating findings from the latest validation and AI review.", runId: prior.runId };
    }
    return {
      state: "failed",
      stale,
      message: `Final Summary finished (${run?.status ?? "unknown"}) but the summary is still older than the latest review. Open the run log, fix the cause, then press Refresh findings.`,
      runId: prior.runId,
    };
  }

  // Another run (a build, a validation) may be writing the same folders; start after it, never alongside.
  if (deps.listRuns(ws.id).some((r) => r.status === "running")) {
    return {
      state: "waiting",
      stale,
      message: "Another run is in progress. Findings refresh automatically when it finishes.",
      runId: null,
    };
  }

  try {
    const run = deps.startRun(ws, "final-summary", undefined);
    attempts.set(ws.id, { signature, runId: run.id, startError: null });
    return { state: "refreshing", stale, message: "Updating findings from the latest validation and AI review.", runId: run.id };
  } catch (e) {
    const startError = e instanceof Error ? e.message : String(e);
    attempts.set(ws.id, { signature, runId: null, startError });
    return { state: "failed", stale, message: `Final Summary could not start: ${startError}`, runId: null };
  }
}
