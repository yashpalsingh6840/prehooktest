import { operatorHeaders } from "./operator";

export type Framework = "net8.0" | "net10.0";

export type Workspace = {
  id: string;
  name: string;
  inputPath: string;
  outputPath: string;
  fillsPath: string;
  framework: Framework;
  createdAt: string;
  updatedAt: string;
  /** When any step last started in this workspace; null if it never ran. */
  lastRunAt?: string | null;
};

export type WorkspaceInput = {
  name: string;
  inputPath: string;
  outputPath: string;
  fillsPath: string;
  framework: Framework;
};

async function handle<T>(res: Response): Promise<T> {
  if (!res.ok) {
    let message = `HTTP ${res.status}`;
    try {
      const body = await res.json();
      if (body?.error) {
        message =
          typeof body.error === "string"
            ? body.error
            : JSON.stringify(body.error);
      }
    } catch {
      // ignore, fall back to the plain status message
    }
    throw new Error(message);
  }
  if (res.status === 204) {
    return undefined as T;
  }
  return res.json() as Promise<T>;
}

export function listWorkspaces(): Promise<Workspace[]> {
  return fetch("/api/workspaces").then((r) => handle<Workspace[]>(r));
}

export function getWorkspace(id: string): Promise<Workspace> {
  return fetch(`/api/workspaces/${id}`).then((r) => handle<Workspace>(r));
}

export function createWorkspace(data: WorkspaceInput): Promise<Workspace> {
  return fetch("/api/workspaces", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(data),
  }).then((r) => handle<Workspace>(r));
}

export function updateWorkspace(
  id: string,
  data: WorkspaceInput,
): Promise<Workspace> {
  return fetch(`/api/workspaces/${id}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(data),
  }).then((r) => handle<Workspace>(r));
}

/** Removes the workspace entry. With `deleteOutput`, also deletes its output
 * folder from disk -- the server never deletes the input or fills folders. */
export function deleteWorkspace(id: string, deleteOutput = false): Promise<void> {
  const qs = deleteOutput ? "?deleteOutput=true" : "";
  return fetch(`/api/workspaces/${id}${qs}`, { method: "DELETE" }).then((r) =>
    handle<void>(r),
  );
}

/** Opens the native folder dialog on the server's desktop. `path` is null when
 * the user cancelled. `initialPath` is where the dialog starts, if given. */
export function pickFolder(initialPath?: string): Promise<{ path: string | null }> {
  return fetch("/api/fs/pick-folder", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ initialPath: initialPath ?? "" }),
  }).then((r) => handle<{ path: string | null }>(r));
}

export const STEPS = [
  "extract",
  "walkthrough",
  "sampledata",
  "generate",
  "apply-fills",
  "apply-tests",
  "build",
  "coverage",
  "advisory",
  "bench",
  "bench-baseline",
  "validate",
  "ai-context",
  "final-summary",
  "validation",
  "rebuild",
  "build-coverage",
  "all",
] as const;

export type Step = (typeof STEPS)[number];
export type RunStatus = "running" | "success" | "warning" | "failed" | "cancelled";

export type Run = {
  id: string;
  workspaceId: string;
  step: Step;
  package: string | null;
  status: RunStatus;
  exitCode: number | null;
  startedAt: string;
  finishedAt: string | null;
  logPath: string;
  /** Human-readable reason for a non-success status, computed server-side
   * from (step, exitCode) -- null for success/running/cancelled. */
  statusDetail: string | null;
};

export function startRun(
  workspaceId: string,
  step: Step,
  pkg?: string,
): Promise<Run> {
  return fetch("/api/runs", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ workspaceId, step, package: pkg }),
  }).then((r) => handle<Run>(r));
}

export function listRuns(workspaceId: string): Promise<Run[]> {
  return fetch(`/api/runs?workspaceId=${encodeURIComponent(workspaceId)}`).then(
    (r) => handle<Run[]>(r),
  );
}

export function getRun(id: string): Promise<Run> {
  return fetch(`/api/runs/${id}`).then((r) => handle<Run>(r));
}

export function cancelRun(id: string): Promise<Run> {
  return fetch(`/api/runs/${id}/cancel`, { method: "POST" }).then((r) => handle<Run>(r));
}

/** Opens a step's output folder in Windows Explorer, on the machine running
 * this server (a local, single-developer tool -- see Tools/SsisUi/README.md). */
export function openStepFolder(workspaceId: string, step: Step): Promise<{ ok: boolean; path: string }> {
  return fetch(`/api/workspaces/${encodeURIComponent(workspaceId)}/system/open-folder`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ step }),
  }).then((r) => handle<{ ok: boolean; path: string }>(r));
}

/** Opens an arbitrary folder (restricted server-side to one of this
 * workspace's own configured roots) in Windows Explorer. */
export function openPath(workspaceId: string, path: string): Promise<{ ok: boolean; path: string }> {
  return fetch(`/api/workspaces/${encodeURIComponent(workspaceId)}/system/open-path`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ path }),
  }).then((r) => handle<{ ok: boolean; path: string }>(r));
}

/** Opens one generated file (relative to `<out>/gen/generate/`, same shape
 * getGeneratedFileContent takes) in VS Code via its `code` CLI. */
export function openFileInVsCode(
  workspaceId: string,
  relPath: string,
): Promise<{ ok: boolean; path: string }> {
  return fetch(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/system/open-file/${relPath
      .split("/")
      .map(encodeURIComponent)
      .join("/")}`,
    { method: "POST" },
  ).then((r) => handle<{ ok: boolean; path: string }>(r));
}

// --- Phase 3: read-only artifact viewers ----------------------------------

export type GapKind =
  | "Unclassified"
  | "ScriptTask"
  | "ScriptComponentColumn"
  | "LookupJoinKey"
  | "ConditionalConstraint"
  | "EncryptedConnectionManagerSecret"
  | "TestOracle"
  | "LocalFileSourceData";

export type GapTier =
  | "Advisory"
  | "MissingDatum"
  | "MissingLogic"
  | "MissingToolSupport";

export type GapSpec = {
  GapId: string;
  Package: string;
  Kind: GapKind;
  Tier: GapTier;
  Location: string;
  Reason: string;
  IsBlocking: boolean;
  PacketPath: string | null;
  EvidenceSha256: string | null;
  EvidenceRefId: string | null;
  ExpectedFileName: string | null;
  TransformClassName: string | null;
};

export type GapsResult = { available: boolean; gaps: GapSpec[] };

export type FillStatus = "Applied" | "Unattributed" | "Stale" | "Orphaned";

export type FillRecordSpec = {
  Package: string;
  FileName: string;
  Seam: string;
  GapId: string | null;
  Status: FillStatus;
  Author: string | null;
  Date: string | null;
  RecordedEvidenceSha256: string | null;
  CurrentEvidenceSha256: string | null;
  ConformanceRuleId: string | null;
  Synthetic: boolean;
};

export type FillsAppliedResult = { available: boolean; fills: FillRecordSpec[] };

export type MarkdownResult = { available: boolean; markdown: string };

export type WalkthroughResult = {
  available: boolean;
  packages: { package: string; markdown: string }[];
};

function artifactUrl(workspaceId: string, suffix: string) {
  return `/api/workspaces/${encodeURIComponent(workspaceId)}/artifacts${suffix}`;
}

export function getGaps(workspaceId: string): Promise<GapsResult> {
  return fetch(artifactUrl(workspaceId, "/gaps")).then((r) => handle<GapsResult>(r));
}

export function getGapPacket(
  workspaceId: string,
  gapId: string,
): Promise<{ markdown: string }> {
  return fetch(artifactUrl(workspaceId, `/gaps/${encodeURIComponent(gapId)}/packet`)).then(
    (r) => handle<{ markdown: string }>(r),
  );
}

export function getPackagePaths(workspaceId: string): Promise<{ paths: Record<string, string> }> {
  return fetch(artifactUrl(workspaceId, "/package-paths")).then((r) =>
    handle<{ paths: Record<string, string> }>(r),
  );
}

export function getAiDocs(
  workspaceId: string,
): Promise<{ docs: { key: string; title: string; markdown: string }[] }> {
  return fetch(artifactUrl(workspaceId, "/ai-docs")).then((r) =>
    handle<{ docs: { key: string; title: string; markdown: string }[] }>(r),
  );
}

export function getFillsStatus(workspaceId: string): Promise<FillsAppliedResult> {
  return fetch(artifactUrl(workspaceId, "/fills-status")).then((r) =>
    handle<FillsAppliedResult>(r),
  );
}

/** One row of tests-applied.json: what apply-tests did with one MoreTests file. */
export type MoreTestStatus = "Applied" | "Rejected" | "Unverified";

export type MoreTestRecordSpec = {
  Package: string;
  FileName: string;
  Status: MoreTestStatus;
  Attributed: boolean;
  Author: string | null;
  Date: string | null;
  Targets: string | null;
  CompilerErrors: string[] | null;
};

export type TestsAppliedResult = { available: boolean; tests: MoreTestRecordSpec[] };

export function getTestsApplied(workspaceId: string): Promise<TestsAppliedResult> {
  return fetch(artifactUrl(workspaceId, "/tests-applied")).then((r) =>
    handle<TestsAppliedResult>(r),
  );
}

/** Which pipeline steps have produced their output, for hiding menus until
 * their step has run. */
export type StepKey =
  | "extract"
  | "walkthrough"
  | "sampledata"
  | "generate"
  | "applyFills"
  | "applyTests"
  | "coverage"
  | "advisory"
  | "bench"
  | "validate"
  | "aiContext"
  | "aiReview"
  | "resolve"
  | "finalSummary";

export type StepStatus = {
  /** Whether each step has produced its output. */
  done: Record<StepKey, boolean>;
  /** When each step's output was last written (ISO), or null if it hasn't run. */
  completedAt: Record<StepKey, string | null>;
};

export function getStepStatus(workspaceId: string): Promise<StepStatus> {
  return fetch(artifactUrl(workspaceId, "/step-status")).then((r) => handle<StepStatus>(r));
}

// ---- Validation (SSIS_RewriteValidationTool output, read-only) ----

export type VerdictCounts = Record<string, number>;

export type ValidationStages = {
  validated: boolean;
  packet: boolean;
  review: boolean;
  finalSummary: boolean;
};

export type ValidationOverview = {
  package: string;
  bucketCounts: {
    toolVerified: number;
    exception: number;
    aiVerified: number;
    humanNeedsReview: number;
  };
  gateCounts: Record<"1" | "2" | "3", VerdictCounts | null>;
  stages: ValidationStages;
};

export type GateFinding = {
  objectName?: string;
  scope?: string;
  verdict?: string;
  detail?: string;
  [key: string]: unknown;
};

export type GateReport = {
  package: string;
  gate: 1 | 2 | 3;
  counts: VerdictCounts;
  findings: GateFinding[];
};

export type SummaryItem = {
  gate: number | string;
  scope?: string;
  objectName?: string;
  componentPath?: string | null;
  tier1Verdict?: string;
  tier2Verdict?: string | null;
  tier2Rationale?: string | null;
  reason?: string;
};

export type FinalSummary = {
  package: string;
  toolVerified: SummaryItem[];
  exception: SummaryItem[];
  aiVerified: SummaryItem[];
  humanNeedsReview: SummaryItem[];
};

export type PackageValidation = {
  package: string;
  gates: Record<"1" | "2" | "3", GateReport | null>;
  finalSummary: FinalSummary | null;
  aiReview: unknown | null;
  packetMarkdown: string | null;
  stages: ValidationStages;
};

export function getValidation(workspaceId: string): Promise<ValidationOverview[]> {
  return fetch(artifactUrl(workspaceId, "/validation")).then((r) =>
    handle<ValidationOverview[]>(r),
  );
}

export function getPackageValidation(
  workspaceId: string,
  pkg: string,
): Promise<PackageValidation> {
  return fetch(artifactUrl(workspaceId, `/validation/${encodeURIComponent(pkg)}`)).then((r) =>
    handle<PackageValidation>(r),
  );
}

export type TriageCategory = "new" | "known" | "byDesign" | "unreviewed";

export type TriageItem = {
  key: string;
  package: string;
  objectName: string;
  componentClassId: string | null;
  gates: string[];
  scopes: string[];
  tier1Verdict: string | null;
  tier2Verdict: string | null;
  tier2Rationale: string | null;
  category: TriageCategory;
  categoryReason: string;
  ruleId: string | null;
  relatedGaps: { gapId: string; location: string; reason: string }[];
  /** A reviewer's decision; `stale` when the finding changed since it was made. */
  status?: TriageStatus | null;
};

export type ValidationTriage = {
  packages: string[];
  counts: Record<TriageCategory, number>;
  countsByPackage: Record<string, Record<TriageCategory, number>>;
  /** Findings with a current fixed/accepted decision (excluded from `counts`). */
  decided: number;
  items: TriageItem[];
  rulesSource: "default" | "workspace";
};

export type TriageStatusValue = "open" | "fixed" | "accepted";
export type TriageStatus = {
  status: TriageStatusValue;
  note: string;
  signature: string;
  updatedAt: string;
  by?: string;
  stale: boolean;
};

export function setValidationTriageStatus(
  workspaceId: string,
  body: { key: string; status: TriageStatusValue; note: string },
): Promise<ValidationTriage> {
  return fetch(artifactUrl(workspaceId, "/validation-triage/status"), {
    method: "PUT",
    headers: operatorHeaders(),
    body: JSON.stringify(body),
  }).then((r) => handle<ValidationTriage>(r));
}

export function getValidationTriage(workspaceId: string): Promise<ValidationTriage> {
  return fetch(artifactUrl(workspaceId, "/validation-triage")).then((r) =>
    handle<ValidationTriage>(r),
  );
}

export type OutputFileName ="gaps" | "fills-applied" | "apply-fills-log";

export type OutputFileResult = {
  available: boolean;
  markdown: string;
  path: string;
  kind: "markdown" | "json" | "text";
};

/** One of the generate/apply-fills output files, read raw from the gen folder. */
export function revealOutputFile(workspaceId: string, name: OutputFileName): Promise<{ ok: true; path: string }> {
  return fetch(artifactUrl(workspaceId, `/output-file/${name}/reveal`), { method: "POST" }).then((r) =>
    handle<{ ok: true; path: string }>(r),
  );
}

export function getOutputFile(
  workspaceId: string,
  name: OutputFileName,
): Promise<OutputFileResult> {
  return fetch(artifactUrl(workspaceId, `/output-file/${name}`)).then((r) =>
    handle<OutputFileResult>(r),
  );
}

export type ApplyFillsPackage ={ name: string; tier2: number; tier1: number; testsAndData: number };

export type ApplyFillsInstructions = {
  command: string;
  allPackages: ApplyFillsPackage[];
  packages: ApplyFillsPackage[];
  body: string;
};

/** `packages` scopes the instruction body to those names; omitted = all. */
export function getApplyFillsInstructions(
  workspaceId: string,
  packages?: string[],
): Promise<ApplyFillsInstructions> {
  const qs = packages ? `?packages=${encodeURIComponent(packages.join(","))}` : "";
  return fetch(artifactUrl(workspaceId, `/apply-fills-instructions${qs}`)).then((r) =>
    handle<ApplyFillsInstructions>(r),
  );
}

export type ApplyTestsPackageSummary = { name: string; existing: number };

export type ApplyTestsInstructions = {
  command: string;
  allPackages: ApplyTestsPackageSummary[];
  packages: ApplyTestsPackageSummary[];
  body: string;
};

export function getApplyTestsInstructions(
  workspaceId: string,
  packages?: string[],
): Promise<ApplyTestsInstructions> {
  const qs = packages ? `?packages=${encodeURIComponent(packages.join(","))}` : "";
  return fetch(artifactUrl(workspaceId, `/apply-tests-instructions${qs}`)).then((r) =>
    handle<ApplyTestsInstructions>(r),
  );
}

// ---- AI Advisory (ssisx advisory-pack, then an AI-proposed chunked plan) ----
// Mirrors server/src/parsers/advisoryPlan.ts. The AI proposes chunks; a human
// approves or skips them here. "applied" and "failed" are written only by the AI.

export type AdvisoryChunkStatus = "pending" | "approved" | "applied" | "failed" | "skipped";
export type AdvisoryChunkWritableStatus = "pending" | "approved" | "skipped";
export type AdvisoryCategory = "perf" | "robustness" | "maintainability" | "test";
/** The review dimensions the popup can focus on. */
export type AdvisoryFocus = "perf" | "robustness" | "maintainability" | "test";
export const ADVISORY_FOCUS_ALL: AdvisoryFocus[] = ["perf", "robustness", "maintainability", "test"];
export type AdvisorySeverity = "info" | "warning" | "high";
export type AdvisoryRisk = "low" | "medium" | "high";
export type AdvisoryHome = "emitter" | "appsettings" | "fill" | "etl-core";
export type AdvisoryModel = "haiku" | "sonnet";

export type AdvisoryChunk = {
  id: string;
  title: string;
  package: string;
  category: AdvisoryCategory;
  severity: AdvisorySeverity;
  estimatedGain: string;
  risk: AdvisoryRisk;
  behaviourPreserving: boolean;
  needsDecision: boolean;
  home: AdvisoryHome;
  model: AdvisoryModel;
  files: string[];
  instruction: string;
  verification: string;
  /** Required for a code-changing chunk; legacy plans read as required:false. */
  tests: { required: boolean; description: string; files: string[] };
  coverageImpact?: string;
  status: AdvisoryChunkStatus;
};

export type AdvisoryPlan = {
  generatedAt: string;
  inputHash: string;
  chunks: AdvisoryChunk[];
};

export type AdvisoryPlanError = {
  kind: "malformed";
  message: string;
  issues: { path: string; message: string }[];
};

/** Mirrors the server's readAdvisoryPlan result: absent, usable, or unusable. */
export type AdvisoryPlanState =
  | { available: false; plan: null; error: null }
  | { available: true; plan: AdvisoryPlan; error: null }
  | { available: true; plan: null; error: AdvisoryPlanError };

export type AdvisoryInstructions = {
  command: string;
  allPackages: { name: string }[];
  packages: { name: string }[];
  /** The text to paste into the AI assistant. */
  body: string;
};

/** One row per package, for the popup's package selector. Never scoped. */
export type AdvisoryPackageRow = {
  name: string;
  hasContext: boolean;
  findings: number;
  chunks: number;
  applied: number;
};

export type AdvisoryResult = {
  /** The selected package, or null for every package. */
  scope: { package: string | null };
  packAvailable: boolean;
  /** Findings for the scope (one package, or the whole workspace). */
  findingsCount: number;
  /** Chunks are filtered to the scope; `planTotal` is the whole plan's count. */
  plan: AdvisoryPlanState;
  planTotal: number;
  packages: AdvisoryPackageRow[];
  instructions: AdvisoryInstructions;
  /** Every file the advisory flow writes, in pipeline order. */
  files: AdvisoryFileEntry[];
  /** True when plan.json was written from a scan that has since changed. */
  stale: boolean;
  /** Packages whose plan was made against findings that have changed since. */
  stalePackages: string[];
  staleReason: string | null;
  /** Null until a bench run has written bench-latest.json. */
  bench: BenchSummary | null;
  /** Own-code coverage per package vs the target; filtered to the scope. */
  coverage: AdvisoryCoverage;
  /** The review dimensions the instruction body was built for. */
  focus: AdvisoryFocus[];
};

export type AdvisoryCoveragePackage = {
  name: string;
  ownLinePct: number | null;
  ownBranchPct: number | null;
  meetsTarget: boolean;
  reason: string | null;
};

export type AdvisoryCoverage = {
  target: number;
  /** False until the Coverage step has written advisory/coverage.json. */
  available: boolean;
  packages: AdvisoryCoveragePackage[];
};

/** Who writes an advisory artifact. Listed in pipeline order. */
export type AdvisoryArtifactWriter =
  | "ssisx advisory-pack"
  | "AI review"
  | "AI implement"
  | "bench step"
  | "advisory copy"
  | "AI run log"
  | "Runs tab";

// ---- AI Advisory run log (server/src/pipeline/advisoryRuns.ts) ----
// Figures are "estimated" unless a tool or a person reported them.

export type AdvisoryRunPhase = "plan" | "implement";
export type AdvisoryRunContextFile = { path: string; chars: number; estTokens: number };
export type AdvisoryRunUsage = {
  source: string;
  inputTokens?: number | null;
  outputTokens?: number | null;
  cacheReadTokens?: number | null;
  cacheWriteTokens?: number | null;
  premiumRequests?: number | null;
  notes?: string | null;
  recordedAt?: string;
};
export type AdvisoryLedgerSummary = {
  entries: number;
  malformedLines: number;
  filesReadCount: number;
  filesReadChars: number;
  tools: Record<string, number>;
  ok: number;
  failed: number;
  skipped: number;
  tokens: { input: number; output: number } | null;
};
export type AdvisoryRunSummary = {
  runId: string;
  createdAt: string;
  phase: AdvisoryRunPhase;
  assistant: "claude" | "copilot";
  scope: { package: string | null };
  focus: string[];
  promptChars: number;
  estPromptTokens: number;
  contextFiles: AdvisoryRunContextFile[];
  ledger: AdvisoryLedgerSummary;
  usage: AdvisoryRunUsage | null;
  tokenBasis: "measured" | "estimated";
  tokenSource: string;
  measuredInputTokens: number | null;
  measuredOutputTokens: number | null;
};
export type AdvisoryRunList = { runs: AdvisoryRunSummary[]; skippedRuns: number };
export type AdvisoryRunDetail = {
  runId: string;
  run: {
    runId: string;
    createdAt: string;
    phase: AdvisoryRunPhase;
    assistant: "claude" | "copilot";
    scope: { package: string | null };
    focus: string[];
    promptSha256: string;
    promptChars: number;
    estPromptTokens: number;
    contextFiles: AdvisoryRunContextFile[];
    planInputHash: string | null;
  };
  prompt: string;
  ledger: { entries: Record<string, unknown>[]; malformedLines: number };
  usage: AdvisoryRunUsage | null;
};
export type AdvisoryRunUsageInput = {
  inputTokens?: number | null;
  outputTokens?: number | null;
  cacheReadTokens?: number | null;
  cacheWriteTokens?: number | null;
  premiumRequests?: number | null;
  notes?: string | null;
};

/** One file in the advisory flow: what it is for and whether it exists yet. */
export type AdvisoryFileEntry = {
  /** Relative to the gen folder, forward slashes. */
  path: string;
  purpose: string;
  writtenBy: AdvisoryArtifactWriter;
  exists: boolean;
  sizeBytes: number | null;
  modifiedAt: string | null;
};

export type BenchPackageSummary = {
  name: string;
  status: string | null;
  medianMs: number | null;
  peakMemMb: number | null;
  /** Percent change of medianMs against the baseline; null when there is no baseline. */
  deltaPct: number | null;
  /** True when rows-per-step differ from the baseline. */
  outputDiff: boolean;
};

export type BenchSummary = {
  latestAt: string | null;
  baselineAt: string | null;
  packages: BenchPackageSummary[];
};

/** `pkg` scopes the result to one package; omitted or null means every package. */
export function getAdvisory(
  workspaceId: string,
  pkg?: string | null,
  assistant: "claude" | "copilot" = "claude",
  focus: AdvisoryFocus[] = ADVISORY_FOCUS_ALL,
): Promise<AdvisoryResult> {
  const params = new URLSearchParams({ assistant });
  if (pkg) params.set("package", pkg);
  // Sending every dimension is the same as sending none; only narrow it when needed.
  if (focus.length > 0 && focus.length < ADVISORY_FOCUS_ALL.length) params.set("focus", focus.join(","));
  return fetch(`/api/workspaces/${encodeURIComponent(workspaceId)}/advisory?${params}`).then((r) =>
    handle<AdvisoryResult>(r),
  );
}

export function setAdvisoryChunkStatus(
  workspaceId: string,
  chunkId: string,
  status: AdvisoryChunkWritableStatus,
): Promise<{ chunk: AdvisoryChunk }> {
  return fetch(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/advisory/plan/chunks/${encodeURIComponent(chunkId)}`,
    {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ status }),
    },
  ).then((r) => handle<{ chunk: AdvisoryChunk }>(r));
}

// ---- Resolve findings ----

export type ResolveRoute =
  | "fill"
  | "decision"
  | "accept"
  | "config"
  | "tool-gap"
  | "validator-rule"
  | "rerun-review";

export type ResolveChunkStatus = "pending" | "approved" | "skipped" | "applied" | "failed";

export type ResolveChunk = {
  id: string;
  title: string;
  package: string;
  findingKeys: string[];
  route: ResolveRoute;
  model: "haiku" | "sonnet";
  files: string[];
  instruction: string;
  verification: string;
  proposedNote?: string;
  proposedRule?: Record<string, unknown>;
  status: ResolveChunkStatus;
  result?: string;
};

export type ResolveFinding = {
  key: string;
  package: string;
  component: string;
  componentClassId: string | null;
  category: "new" | "known" | "byDesign" | "unreviewed";
  categoryReason: string;
  tier1Verdict: string | null;
  tier1Detail: string | null;
  tier2Verdict: string | null;
  tier2Rationale: string | null;
  relatedGaps: { gapId: string; location: string; reason: string; packet: string | null }[];
  paths: { validatorPacket: string; generated: string; fills: string };
};

export type ResolvePackageRow = {
  name: string;
  open: { new: number; unreviewed: number; known: number };
  pending: number;
  approved: number;
};

export type ResolveResult = {
  scope: { package: string | null };
  phase: "plan" | "implement";
  findingsCount: number;
  inputHash: string;
  plan: {
    available: boolean;
    plan: { generatedAt?: string; inputHash?: string; packageHashes?: Record<string, string>; plannedWithUnreviewed?: { keys: string[]; by: string; at: string; reason: string; scope: string | null }; chunks: ResolveChunk[] } | null;
    error: { message: string; issues: string[] } | null;
  };
  planTotal: number;
  packages: ResolvePackageRow[];
  instructions: {
    command: string;
    allPackages: ResolvePackageRow[];
    packages: ResolvePackageRow[];
    body: string;
  };
  stale: boolean;
  staleReason: string | null;
  /** Why the Plan prompt is not offered yet (findings refreshing, or no AI review verdict), or null. */
  blocked: ResolveBlock | null;
  /** The recorded "Plan anyway" choice, and whether it covers every unreviewed finding in scope now. */
  planAnyway: (PlanAnywayGrant & { covers: boolean }) | null;
  /** Whether the validation summary the findings are read from is current. */
  refresh: { state: "fresh" | "refreshing" | "waiting" | "failed"; message: string | null; runId: string | null; packages: string[] };
  findings: ResolveFinding[];
};

export type ResolveBlock = {
  code: "refreshing" | "refresh-failed" | "needs-ai-review" | "stale-plan";
  message: string;
  packages: { name: string; count: number }[];
};

export function getResolve(
  workspaceId: string,
  pkg?: string | null,
  assistant: "claude" | "copilot" = "claude",
  phase?: "plan" | "implement",
  allowUnreviewed = false,
): Promise<ResolveResult> {
  const params = new URLSearchParams({ assistant });
  if (pkg) params.set("package", pkg);
  if (phase) params.set("phase", phase);
  if (allowUnreviewed) params.set("allowUnreviewed", "1");
  return fetch(`/api/workspaces/${encodeURIComponent(workspaceId)}/resolve?${params}`).then((r) =>
    handle<ResolveResult>(r),
  );
}

export function setResolveChunkStatus(
  workspaceId: string,
  chunkId: string,
  status: "pending" | "approved" | "skipped",
): Promise<{ chunk: ResolveChunk }> {
  return fetch(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/resolve/plan/chunks/${encodeURIComponent(chunkId)}`,
    {
      method: "PUT",
      headers: operatorHeaders(),
      body: JSON.stringify({ status }),
    },
  ).then((r) => handle<{ chunk: ResolveChunk }>(r));
}

export type PlanAnywayGrant = { keys: string[]; by: string; at: string; reason: string; scope: string | null };

/** Records, against the person's name, the choice to plan before the AI review covers every finding. */
export function postPlanAnyway(workspaceId: string, pkg: string | null, reason: string): Promise<{ grant: PlanAnywayGrant }> {
  return fetch(`/api/workspaces/${encodeURIComponent(workspaceId)}/resolve/plan-anyway`, {
    method: "POST",
    headers: operatorHeaders(),
    body: JSON.stringify({ package: pkg, reason }),
  }).then((r) => handle<{ grant: PlanAnywayGrant }>(r));
}

export type AuditEntry = {
  ts: string;
  who: string;
  osUser: string | null;
  host: string | null;
  action: string;
  package?: string | null;
  target?: string | null;
  result: string;
  note?: string;
  hashes?: Record<string, string | null>;
  details?: Record<string, unknown>;
};

export function getAudit(workspaceId: string, limit = 200): Promise<{ entries: AuditEntry[] }> {
  return fetch(`/api/workspaces/${encodeURIComponent(workspaceId)}/resolve/audit?limit=${limit}`).then((r) =>
    handle<{ entries: AuditEntry[] }>(r),
  );
}

/** Records a run for the prompt about to be copied; the returned body is the text to copy. */
export function createAdvisoryRun(
  workspaceId: string,
  input: {
    phase: AdvisoryRunPhase;
    assistant: "claude" | "copilot";
    package: string | null;
    focus: AdvisoryFocus[];
  },
): Promise<{ runId: string; body: string }> {
  return fetch(`/api/workspaces/${encodeURIComponent(workspaceId)}/advisory/runs`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(input),
  }).then((r) => handle<{ runId: string; body: string }>(r));
}

export function listAdvisoryRuns(workspaceId: string): Promise<AdvisoryRunList> {
  return fetch(`/api/workspaces/${encodeURIComponent(workspaceId)}/advisory/runs`).then((r) =>
    handle<AdvisoryRunList>(r),
  );
}

export function getAdvisoryRun(workspaceId: string, runId: string): Promise<AdvisoryRunDetail> {
  return fetch(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/advisory/runs/${encodeURIComponent(runId)}`,
  ).then((r) => handle<AdvisoryRunDetail>(r));
}

export function putAdvisoryRunUsage(
  workspaceId: string,
  runId: string,
  usage: AdvisoryRunUsageInput,
): Promise<{ usage: AdvisoryRunUsage }> {
  return fetch(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/advisory/runs/${encodeURIComponent(runId)}/usage`,
    {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(usage),
    },
  ).then((r) => handle<{ usage: AdvisoryRunUsage }>(r));
}

export function getGenerateReport(workspaceId: string): Promise<MarkdownResult> {
  return fetch(artifactUrl(workspaceId, "/report")).then((r) => handle<MarkdownResult>(r));
}

export type GeneratePackageRow = {
  package: string;
  filesWritten: number;
  starterTests: number;
  gaps: number;
};
export type CrashedPackageRow = { package: string; diagnosticPath: string };
export type Tier1DecisionRow = { package: string; status: string; gapId: string; detail: string };
export type FailedToLoadRow = { path: string; kind: string; reason: string };

export type GenerateSummary = {
  available: boolean;
  totalFiles: number;
  totalPackages: number;
  totalGaps: number;
  crashedCount: number;
  packages: GeneratePackageRow[];
  crashedPackages: CrashedPackageRow[];
  tier1Decisions: Tier1DecisionRow[];
  failedToLoad: FailedToLoadRow[];
};

export function getGenerateSummary(workspaceId: string): Promise<GenerateSummary> {
  return fetch(artifactUrl(workspaceId, "/generate-summary")).then((r) =>
    handle<GenerateSummary>(r),
  );
}

export function getGeneratedFiles(
  workspaceId: string,
  pkg: string,
): Promise<{ available: boolean; productionFiles: string[]; testFiles: string[] }> {
  return fetch(artifactUrl(workspaceId, `/generate/${encodeURIComponent(pkg)}/files`)).then((r) =>
    handle<{ available: boolean; productionFiles: string[]; testFiles: string[] }>(r),
  );
}

/** `relPath` is a path relative to `<out>/gen/generate/` as returned by
 * getGeneratedFiles, e.g. "SyntheticAggregate/Mapping/Foo.cs". */
export function getGeneratedFileContent(
  workspaceId: string,
  relPath: string,
): Promise<{ content: string }> {
  return fetch(
    artifactUrl(
      workspaceId,
      `/generate-file/${relPath.split("/").map(encodeURIComponent).join("/")}`,
    ),
  ).then((r) => handle<{ content: string }>(r));
}

export function getHowToFillGaps(workspaceId: string): Promise<MarkdownResult> {
  return fetch(artifactUrl(workspaceId, "/how-to-fill-gaps")).then((r) =>
    handle<MarkdownResult>(r),
  );
}

export function getCoverageReport(workspaceId: string): Promise<MarkdownResult> {
  return fetch(artifactUrl(workspaceId, "/coverage")).then((r) => handle<MarkdownResult>(r));
}

export function getLoadFailures(workspaceId: string): Promise<MarkdownResult> {
  return fetch(artifactUrl(workspaceId, "/load-failures")).then((r) =>
    handle<MarkdownResult>(r),
  );
}

export function getPortfolioDigest(workspaceId: string): Promise<MarkdownResult> {
  return fetch(artifactUrl(workspaceId, "/portfolio-digest")).then((r) =>
    handle<MarkdownResult>(r),
  );
}

export function getWalkthrough(workspaceId: string): Promise<WalkthroughResult> {
  return fetch(artifactUrl(workspaceId, "/walkthrough")).then((r) =>
    handle<WalkthroughResult>(r),
  );
}

export type WalkthroughStatus = "NotValidated" | "Validated" | "Blocked";

export type WalkthroughClaim = {
  RuleId: string;
  Status: WalkthroughStatus;
  Reviewer: string | null;
  ReviewedDate: string | null;
  Note: string | null;
};

export type ClaimsResult = { available: boolean; claims: WalkthroughClaim[] };

export function getWalkthroughClaims(
  workspaceId: string,
  packageName: string,
): Promise<ClaimsResult> {
  return fetch(
    artifactUrl(workspaceId, `/walkthrough/${encodeURIComponent(packageName)}/claims`),
  ).then((r) => handle<ClaimsResult>(r));
}

export function updateWalkthroughClaim(
  workspaceId: string,
  packageName: string,
  update: { ruleId: string; status: WalkthroughStatus; reviewer: string; note: string },
): Promise<ClaimsResult> {
  return fetch(
    artifactUrl(workspaceId, `/walkthrough/${encodeURIComponent(packageName)}/claims`),
    {
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(update),
    },
  ).then((r) => handle<ClaimsResult>(r));
}

// --- Phase 4: authoring a fill -------------------------------------------

function fillsUrl(workspaceId: string, relPath: string) {
  return `/api/workspaces/${encodeURIComponent(workspaceId)}/fills/${relPath
    .split("/")
    .map(encodeURIComponent)
    .join("/")}`;
}

export function suggestFillPath(
  workspaceId: string,
  gapId: string,
): Promise<{ path: string }> {
  return fetch(
    `/api/workspaces/${encodeURIComponent(workspaceId)}/fills/suggest?gapId=${encodeURIComponent(gapId)}`,
  ).then((r) => handle<{ path: string }>(r));
}

/** Returns null (not an error) when the file doesn't exist yet -- a brand-new, unsaved fill. */
export async function getFillContent(
  workspaceId: string,
  relPath: string,
): Promise<string | null> {
  const res = await fetch(fillsUrl(workspaceId, relPath));
  if (res.status === 404) return null;
  const body = await handle<{ content: string }>(res);
  return body.content;
}

export function putFillContent(
  workspaceId: string,
  relPath: string,
  content: string,
): Promise<{ ok: true }> {
  return fetch(fillsUrl(workspaceId, relPath), {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ content }),
  }).then((r) => handle<{ ok: true }>(r));
}

// --- Settings --------------------------------------------------------------

export type ResolutionMode = "override" | "published" | "dotnet-run" | "venv";
export type ResolutionInfo = { mode: ResolutionMode; path: string };

export type SettingsResult = {
  ssisxExePath: string | null;
  svkExePath: string | null;
  validatorExePath: string | null;
  /** Saved Publish-Survey.ps1 path, or null to use the checked-in default. */
  publishScriptPath: string | null;
  /** The script a run will actually execute (saved path, else default), or null if none exists. */
  resolvedPublishScript: string | null;
  defaultPublishScript: string;
  resolution: { ssisx: ResolutionInfo; svk: ResolutionInfo; validator: ResolutionInfo };
  /** The exe each box shows when no override is saved. */
  defaultExePaths: { ssisx: string; svk: string; validator: string };
};

export function getSettings(): Promise<SettingsResult> {
  return fetch("/api/settings").then((r) => handle<SettingsResult>(r));
}

export function updateSettings(data: {
  ssisxExePath?: string | null;
  svkExePath?: string | null;
  validatorExePath?: string | null;
  publishScriptPath?: string | null;
}): Promise<SettingsResult> {
  return fetch("/api/settings", {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(data),
  }).then((r) => handle<SettingsResult>(r));
}

// --- Phase 5: package component inventory + sample data browser ----------

export type ComponentRole = "Source" | "Destination" | "Transform" | "Other";

export type PackageComponent = {
  name: string;
  type: string;
  role: ComponentRole;
  detail: string;
  connection: string | null;
  inputs: string[];
  outputs: string[];
  payload: unknown;
};

export type PackageDataFlow = {
  taskName: string;
  components: PackageComponent[];
  edges: { from: string; to: string }[];
};

export type PackageConnectionManager = {
  name: string;
  type: string;
  server: string | null;
  database: string | null;
  provider: string | null;
  filePath: string | null;
};

export type PackageSummary = {
  package: string;
  connectionManagers: PackageConnectionManager[];
  dataFlows: PackageDataFlow[];
  roleCounts: Record<string, number>;
};

export function getExtractedPackages(workspaceId: string): Promise<{ packages: string[] }> {
  return fetch(artifactUrl(workspaceId, "/packages")).then((r) =>
    handle<{ packages: string[] }>(r),
  );
}

export function getPackageSummary(workspaceId: string, pkg: string): Promise<PackageSummary> {
  return fetch(artifactUrl(workspaceId, `/packages/${encodeURIComponent(pkg)}`)).then((r) =>
    handle<PackageSummary>(r),
  );
}

export type SampleDataFile = { name: string; kind: string; sizeBytes: number };

export function getSampleDataFiles(
  workspaceId: string,
  pkg: string,
): Promise<{ available: boolean; files: SampleDataFile[]; path: string }> {
  return fetch(artifactUrl(workspaceId, `/sampledata/${encodeURIComponent(pkg)}`)).then((r) =>
    handle<{ available: boolean; files: SampleDataFile[]; path: string }>(r),
  );
}

export function getRawPackageSpec(
  workspaceId: string,
  pkg: string,
): Promise<{ json: unknown; path: string }> {
  return fetch(artifactUrl(workspaceId, `/packages/${encodeURIComponent(pkg)}/raw`)).then((r) =>
    handle<{ json: unknown; path: string }>(r),
  );
}

export type PortfolioStats = {
  gapsAvailable: boolean;
  totalGaps: number;
  blockingGaps: number;
  advisoryGaps: number;
  gapsByTier: Record<string, number>;
  gapsByKind: Record<string, number>;
  gapsByPackage: Record<string, number>;
  packageCount: number;
  roleCounts: Record<string, number>;
};

export function getPortfolioStats(workspaceId: string): Promise<PortfolioStats> {
  return fetch(artifactUrl(workspaceId, "/portfolio-stats")).then((r) =>
    handle<PortfolioStats>(r),
  );
}

export function getSampleDataFileContent(
  workspaceId: string,
  pkg: string,
  fileName: string,
): Promise<{ binary: boolean; content?: string; sizeBytes?: number }> {
  return fetch(
    artifactUrl(
      workspaceId,
      `/sampledata/${encodeURIComponent(pkg)}/file/${encodeURIComponent(fileName)}`,
    ),
  ).then((r) => handle<{ binary: boolean; content?: string; sizeBytes?: number }>(r));
}

export function sampleDataDownloadUrl(workspaceId: string, pkg: string, fileName: string): string {
  return artifactUrl(
    workspaceId,
    `/sampledata/${encodeURIComponent(pkg)}/download/${encodeURIComponent(fileName)}`,
  );
}

export type DecisionFile = Record<string, Record<string, unknown>>;

/** Returns {} when <Package>.decisions.json doesn't exist yet. */
export async function getDecisionsFile(
  workspaceId: string,
  packageName: string,
): Promise<DecisionFile> {
  const text = await getFillContent(workspaceId, `${packageName}.decisions.json`);
  if (text === null) return {};
  try {
    return JSON.parse(text) as DecisionFile;
  } catch {
    return {};
  }
}

export function putDecisionsFile(
  workspaceId: string,
  packageName: string,
  decisions: DecisionFile,
): Promise<{ ok: true }> {
  return putFillContent(
    workspaceId,
    `${packageName}.decisions.json`,
    JSON.stringify(decisions, null, 2),
  );
}

// ---- Benchmark database login (password is held in server memory only) ----

export type DbConnectionState = {
  defaults: { server: string; database: string; user: string };
  set: boolean;
  server: string | null;
  database: string | null;
  user: string | null;
};

export type DbConnectionInput = { server?: string; database?: string; user?: string; password: string };

export function getDbConnection(workspaceId: string): Promise<DbConnectionState> {
  return fetch(`/api/workspaces/${workspaceId}/db-connection`).then((r) => handle<DbConnectionState>(r));
}

export function saveDbConnection(workspaceId: string, c: DbConnectionInput): Promise<{ set: boolean }> {
  return fetch(`/api/workspaces/${workspaceId}/db-connection`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(c),
  }).then((r) => handle<{ set: boolean }>(r));
}

export function clearDbConnection(workspaceId: string): Promise<{ set: boolean }> {
  return fetch(`/api/workspaces/${workspaceId}/db-connection`, { method: "DELETE" }).then((r) =>
    handle<{ set: boolean }>(r),
  );
}

export function testDbConnection(
  workspaceId: string,
  c: DbConnectionInput,
): Promise<{ ok: boolean; message: string }> {
  return fetch(`/api/workspaces/${workspaceId}/db-connection/test`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(c),
  }).then((r) => handle<{ ok: boolean; message: string }>(r));
}

// ---- Generate settings (ssisx generate --settings). Passwords are never stored or accepted here. ----

export type GenerateSettingsScope = {
  logging?: {
    provider?: "ilogger" | "serilog";
    sinks?: ("console" | "file")[];
    filePath?: string;
    level?: "Trace" | "Debug" | "Information" | "Warning" | "Error" | "Critical";
    includeScopes?: boolean;
  };
  storage?: {
    mode?: "local" | "s3";
    bucket?: string;
    region?: string;
    prefix?: string;
    useS3?: boolean;
    serviceUrl?: string;
    forcePathStyle?: boolean;
    local?: { inputFolder?: string; outputFolder?: string };
  };
  sql?: {
    server?: string;
    database?: string;
    authMode?: "Windows" | "SqlServer";
    userId?: string;
    encrypt?: boolean;
    trustServerCertificate?: boolean;
  };
  /** IANA zone GETDATE() is evaluated in (written as Package:TimeZoneId). Unset keeps the machine zone. */
  timeZone?: string;
  notifications?: {
    sendEmail?: boolean;
    onSuccess?: boolean;
    onFailure?: boolean;
    onSuccessRecipients?: string[];
    onFailureRecipients?: string[];
    smtp?: { host?: string; port?: number; senderAddress?: string; useSsl?: boolean };
  };
};

/** One saved row: package '' is the workspace default; any other value is a package override. */
export type GenerateSettingsRow = { package: string; settings: GenerateSettingsScope; hasSqlPassword: boolean };

export function getGenerateSettings(workspaceId: string): Promise<GenerateSettingsRow[]> {
  return fetch(`/api/workspaces/${workspaceId}/generate-settings`).then((r) =>
    handle<GenerateSettingsRow[]>(r),
  );
}

/** Saves one scope. Pass '' for the workspace default. Rejects (with the server's reasons) when invalid.
 * sqlPassword: omit to keep the stored password, '' to clear it, any other text to replace it. */
export function saveGenerateSettings(
  workspaceId: string,
  pkg: string,
  settings: GenerateSettingsScope,
  sqlPassword?: string,
): Promise<GenerateSettingsRow> {
  const seg = pkg === "" ? "_default" : encodeURIComponent(pkg);
  return fetch(`/api/workspaces/${workspaceId}/generate-settings/${seg}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(sqlPassword === undefined ? { settings } : { settings, sqlPassword }),
  }).then((r) => handle<GenerateSettingsRow>(r));
}

export function deleteGenerateSettings(workspaceId: string, pkg: string): Promise<{ removed: boolean }> {
  const seg = pkg === "" ? "_default" : encodeURIComponent(pkg);
  return fetch(`/api/workspaces/${workspaceId}/generate-settings/${seg}`, { method: "DELETE" }).then((r) =>
    handle<{ removed: boolean }>(r),
  );
}
