import { useEffect, useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  ADVISORY_FOCUS_ALL,
  createAdvisoryRun,
  getAdvisory,
  setAdvisoryChunkStatus,
  startRun,
  type AdvisoryArtifactWriter,
  type AdvisoryChunk,
  type AdvisoryCategory,
  type AdvisoryCoverage,
  type AdvisoryFocus,
  type AdvisoryChunkWritableStatus,
  type AdvisoryFileEntry,
  type AdvisoryModel,
  type AdvisoryPackageRow,
  type AdvisoryResult,
  type AdvisoryChunkStatus,
  type BenchSummary,
  type Workspace,
} from "../api/client";
import Badge, { type BadgeColor } from "./Badge";
import CodeBlock from "./CodeBlock";
import ErrorState from "./ErrorState";
import LoadingState from "./LoadingState";
import { invocationFor, type Assistant } from "./AiPromptModal";
import { formatDateTime } from "../utils/formatDateTime";
import AdvisoryRunsTab from "./AdvisoryRunsTab";
import Select from "./Select";

/** localStorage key for the package the popup is scoped to, per workspace. */
function scopeStorageKey(workspaceId: string): string {
  return `ssisui.advisoryScope.${workspaceId}`;
}

/**
 * The package the AI Advisory popup is scoped to, or null for every package. The
 * dashboard's benchmark cards read this too, so a selection made in the popup
 * also scopes Benchmark and Save as baseline.
 */
export function readAdvisoryScope(workspaceId: string): string | null {
  try {
    return localStorage.getItem(scopeStorageKey(workspaceId)) || null;
  } catch {
    return null;
  }
}

function writeAdvisoryScope(workspaceId: string, pkg: string | null): void {
  try {
    if (pkg) localStorage.setItem(scopeStorageKey(workspaceId), pkg);
    else localStorage.removeItem(scopeStorageKey(workspaceId));
  } catch {
    // localStorage unavailable -- the selection simply does not persist.
  }
}

/** localStorage key for the Copilot | Claude choice. Global, not per workspace. */
const ASSISTANT_STORAGE_KEY = "ssisui.advisoryAssistant";

/** The remembered assistant, defaulting to Copilot (the first tab, as in the other AI popup). */
export function readAdvisoryAssistant(): Assistant {
  try {
    const v = localStorage.getItem(ASSISTANT_STORAGE_KEY);
    return v === "claude" || v === "copilot" ? v : "copilot";
  } catch {
    return "copilot";
  }
}

function writeAdvisoryAssistant(a: Assistant): void {
  try {
    localStorage.setItem(ASSISTANT_STORAGE_KEY, a);
  } catch {
    // localStorage unavailable -- the choice simply does not persist.
  }
}

/** localStorage key for the review dimensions the popup asks the AI to cover, per workspace. */
function focusStorageKey(workspaceId: string): string {
  return `ssisui.advisoryFocus.${workspaceId}`;
}

/**
 * Parses a stored focus value ("perf,test"). Anything unrecognised is dropped, and
 * an empty result falls back to every dimension, so a bad value never leaves the
 * review with nothing to look at.
 */
export function parseStoredFocus(raw: string | null): AdvisoryFocus[] {
  const known = new Set<string>(ADVISORY_FOCUS_ALL);
  const names = (raw ?? "")
    .split(",")
    .map((s) => s.trim())
    .filter((s) => known.has(s));
  const unique = ADVISORY_FOCUS_ALL.filter((f) => names.includes(f));
  return unique.length > 0 ? unique : [...ADVISORY_FOCUS_ALL];
}

export function readAdvisoryFocus(workspaceId: string): AdvisoryFocus[] {
  try {
    return parseStoredFocus(localStorage.getItem(focusStorageKey(workspaceId)));
  } catch {
    return [...ADVISORY_FOCUS_ALL];
  }
}

function writeAdvisoryFocus(workspaceId: string, focus: AdvisoryFocus[]): void {
  try {
    localStorage.setItem(focusStorageKey(workspaceId), focus.join(","));
  } catch {
    // localStorage unavailable -- the selection simply does not persist.
  }
}

const FOCUS_OPTIONS: { id: AdvisoryFocus; label: string }[] = [
  { id: "perf", label: "Performance" },
  { id: "robustness", label: "Robustness" },
  { id: "maintainability", label: "Maintainability" },
  { id: "test", label: "Tests" },
];

const CATEGORY_COLOR: Record<AdvisoryCategory, BadgeColor> = {
  perf: "blue",
  robustness: "red",
  maintainability: "purple",
  test: "amber",
};

/** The coverage target shown by the Coverage section when the server has none. */
const DEFAULT_COVERAGE_TARGET = 80;

type Tab = "context" | "plan" | "results" | "runs" | "files";

const TABS: { id: Tab; label: string }[] = [
  { id: "context", label: "Context" },
  { id: "plan", label: "Plan" },
  { id: "results", label: "Results" },
  { id: "runs", label: "Runs" },
  { id: "files", label: "Files" },
];

/** The five stages of the advisory flow, in order, for the "How this works" strip. */
const STAGES = [
  "Run pack (no AI)",
  "AI writes plan",
  "You approve chunks",
  "AI implements",
  // Benchmark stage hidden for now; restore with the Benchmark card in PipelineDashboard:
  // "Bench proves it",
] as const;

/** Pipeline order for the Files tab's grouping. */
const WRITER_ORDER: AdvisoryArtifactWriter[] = [
  "ssisx advisory-pack",
  "AI review",
  "AI implement",
  "bench step",
  "advisory copy",
  "AI run log",
  "Runs tab",
];

/**
 * Which stage (1-5) the flow is on, from the server state alone. `complete` is
 * true only once a bench run exists, so every stage is then done.
 */
function currentStage(result: AdvisoryResult): { stage: number; complete: boolean } {
  const complete = result.bench !== null;
  if (!result.packAvailable) return { stage: 1, complete };
  const plan = result.plan.available && result.plan.plan ? result.plan.plan : null;
  if (!plan) return { stage: 2, complete };
  if (complete) return { stage: 5, complete };
  const approved = plan.chunks.filter((c) => c.status === "approved").length;
  const applied = plan.chunks.filter((c) => c.status === "applied").length;
  if (approved > 0) return { stage: 4, complete };
  if (applied > 0) return { stage: 5, complete };
  return { stage: 3, complete };
}

const MODEL_COLOR: Record<AdvisoryModel, BadgeColor> = {
  haiku: "green",
  sonnet: "blue",


};

const STATUS_COLOR: Record<AdvisoryChunkStatus, BadgeColor> = {
  pending: "gray",
  approved: "amber",
  applied: "green",
  failed: "red",
  skipped: "gray",
};

/** Summary line for the AI Advisory card, shared so the card and popup agree. */
export function advisoryStatusText(result: AdvisoryResult | undefined): string {
  const plan = result?.plan;
  if (!plan || !plan.available) return "No plan yet";
  if (!plan.plan) return "Plan file unreadable";
  const chunks = plan.plan.chunks;
  const applied = chunks.filter((c) => c.status === "applied").length;
  const planned = `${chunks.length} ${chunks.length === 1 ? "chunk" : "chunks"} planned`;
  return applied > 0 ? `${planned}, ${applied} applied` : planned;
}

/** Short detail lines for the AI Advisory card once the pack has run. */
export function advisoryDetailLines(result: AdvisoryResult | undefined): string[] {
  if (!result || !result.packAvailable) return [];
  const lines: string[] = [`${result.findingsCount} findings`];
  const chunks = result.plan.available ? result.plan.plan?.chunks ?? [] : [];
  if (chunks.length > 0) {
    const approved = chunks.filter((c) => c.status === "approved").length;
    const applied = chunks.filter((c) => c.status === "applied").length;
    lines.push(`Plan: ${chunks.length} chunks, ${approved} approved, ${applied} applied`);
  }
  const cov = result.coverage.packages.filter((p) => p.ownLinePct != null);
  if (result.coverage.available && cov.length > 0) {
    const below = cov.filter((p) => !p.meetsTarget).length;
    const min = Math.min(...cov.map((p) => p.ownLinePct as number));
    lines.push(
      below === 0
        ? `Coverage: all ${cov.length} at or above ${result.coverage.target}%`
        : `Coverage: ${below} of ${cov.length} below ${result.coverage.target}% (lowest ${min.toFixed(1)}%)`,
    );
  }
  if (result.stale) lines.push("Plan is stale: re-run the pack");
  return lines;
}

/**
 * The AI Advisory popup. The AI builds the context pack and proposes a plan; the
 * human approves or skips each chunk here, and only then is anything implemented.
 */
export default function AdvisoryModal({
  workspace,
  onClose,
}: {
  workspace: Workspace;
  onClose: () => void;
}) {
  const queryClient = useQueryClient();
  const [tab, setTab] = useState<Tab>("context");
  const [copied, setCopied] = useState(false);
  const [runError, setRunError] = useState<string | null>(null);
  // null = every package. Persisted per workspace (see readAdvisoryScope).
  const [scope, setScopeState] = useState<string | null>(() => readAdvisoryScope(workspace.id));
  // Which assistant the instructions are written for. The server returns a different
  // Execution section for each; everything else in the body is identical.
  const [assistant, setAssistantState] = useState<Assistant>(() => readAdvisoryAssistant());
  // Which review dimensions the AI is asked to cover. Persisted per workspace.
  const [focus, setFocusState] = useState<AdvisoryFocus[]>(() => readAdvisoryFocus(workspace.id));

  function setScope(pkg: string | null) {
    setScopeState(pkg);
    writeAdvisoryScope(workspace.id, pkg);
  }

  function setAssistant(a: Assistant) {
    setAssistantState(a);
    writeAdvisoryAssistant(a);
  }

  function setFocus(next: AdvisoryFocus[]) {
    // At least one dimension must stay ticked; an empty review has nothing to ask for.
    if (next.length === 0) return;
    const ordered = ADVISORY_FOCUS_ALL.filter((f) => next.includes(f));
    setFocusState(ordered);
    writeAdvisoryFocus(workspace.id, ordered);
  }

  const query = useQuery({
    queryKey: ["advisory", workspace.id, scope ?? "all", assistant, focus.join(",")],
    queryFn: () => getAdvisory(workspace.id, scope, assistant, focus),
    refetchInterval: 5000,
  });
  const fetched = query.data;

  // A remembered package that no longer exists would fail every load; fall back
  // to every package instead of showing a permanent error.
  useEffect(() => {
    if (scope && query.error instanceof Error && query.error.message.startsWith("Unknown package")) {
      setScope(null);
    }
  }, [scope, query.error]);

  // The benchmark is workspace-wide on the server; show only the selected package's rows.
  const data = fetched && {
    ...fetched,
    bench:
      fetched.bench && scope
        ? { ...fetched.bench, packages: fetched.bench.packages.filter((p) => p.name === scope) }
        : fetched.bench,
  };

  function refresh() {
    queryClient.invalidateQueries({ queryKey: ["advisory", workspace.id] });
    queryClient.invalidateQueries({ queryKey: ["step-status", workspace.id] });
    queryClient.invalidateQueries({ queryKey: ["runs", workspace.id] });
  }

  const runMutation = useMutation({
    mutationFn: () => startRun(workspace.id, "advisory", scope ?? undefined),
    onSuccess: () => {
      setRunError(null);
      refresh();
    },
    onError: (e: unknown) => setRunError(e instanceof Error ? e.message : String(e)),
  });

  const chunkMutation = useMutation({
    mutationFn: ({ chunkId, status }: { chunkId: string; status: AdvisoryChunkWritableStatus }) =>
      setAdvisoryChunkStatus(workspace.id, chunkId, status),
    onSuccess: () => {
      setRunError(null);
      queryClient.invalidateQueries({ queryKey: ["advisory", workspace.id] });
    },
    onError: (e: unknown) => setRunError(e instanceof Error ? e.message : String(e)),
  });

  useEffect(() => {
    function onKey(e: KeyboardEvent) {
      if (e.key === "Escape") onClose();
    }
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [onClose]);

  // Records the run first, then copies the body the server returns (it carries the
  // runId and the Run logging section). The phase follows the same rule as the preview:
  // implement once any chunk in scope is approved, otherwise plan.
  async function copyInstructions() {
    if (!data) return;
    const inScope = data.plan.available && data.plan.plan
      ? data.plan.plan.chunks.filter((c) => scope === null || c.package === scope)
      : [];
    const phase = inScope.some((c) => c.status === "approved") ? "implement" : "plan";
    try {
      const run = await createAdvisoryRun(workspace.id, { phase, assistant, package: scope, focus });
      await navigator.clipboard.writeText(run.body);
      setRunError(null);
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
      queryClient.invalidateQueries({ queryKey: ["advisory-runs", workspace.id] });
    } catch (e) {
      // Either the run could not be recorded or the clipboard is unavailable; say which.
      setRunError(e instanceof Error ? e.message : String(e));
    }
  }

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-gray-900/40 p-4"
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) onClose();
      }}
    >
      <div
        role="dialog"
        aria-modal="true"
        aria-label="AI Advisory"
        className="flex max-h-[90vh] w-full min-w-0 max-w-4xl flex-col rounded-lg border border-gray-200 bg-white shadow-xl"
      >
        <div className="flex shrink-0 items-center justify-between border-b border-gray-200 px-4 py-3">
          <h2 className="text-base font-semibold text-gray-800">AI Advisory</h2>
          <div className="flex items-center gap-1">
          <button
            type="button"
            aria-label="Refresh"
            title="Re-read the advisory files from disk"
            className="cursor-pointer rounded px-2 py-1 text-sm text-gray-500 hover:bg-gray-100 disabled:opacity-50"
            onClick={refresh}
            disabled={query.isFetching}
          >
            <span className={query.isFetching ? "inline-block animate-spin" : "inline-block"}>⟳</span>
          </button>
          <button
            type="button"
            aria-label="Close"
            className="cursor-pointer rounded px-2 py-1 text-sm text-gray-500 hover:bg-gray-100"
            onClick={onClose}
          >
            ✕
          </button>
          </div>
        </div>

        <div className="min-h-[14rem] min-w-0 flex-1 overflow-y-auto px-4 py-3 text-sm text-gray-700">
          <div className="mb-3 flex flex-wrap items-center justify-between gap-2">
            {data && (
              <PackageSelector packages={data.packages} scope={scope} onChange={setScope} />
            )}
            <FocusPicker focus={focus} onChange={setFocus} />
          </div>
          {data && <HowItWorks result={data} />}

          <div role="tablist" className="mb-3 flex gap-1 border-b border-gray-200">
            {TABS.map((t) => (
              <button
                key={t.id}
                type="button"
                role="tab"
                aria-selected={tab === t.id}
                className={`cursor-pointer -mb-px border-b-2 px-3 py-1.5 text-sm ${
                  tab === t.id
                    ? "border-blue-600 font-semibold text-blue-700"
                    : "border-transparent text-gray-500 hover:text-gray-700"
                }`}
                onClick={() => setTab(t.id)}
              >
                {t.label}
              </button>
            ))}
          </div>

          {query.isLoading && <LoadingState />}
          {query.error && <ErrorState error={query.error} />}

          {data && tab === "context" && (
            <ContextTab
              result={data}
              scope={scope}
              running={runMutation.isPending}
              onRun={() => runMutation.mutate()}
            />
          )}

          {data && tab === "plan" && (
            <>
              {data.stale && <StaleBanner reason={data.staleReason} />}
              <PlanTab
                result={data}
                pendingChunk={chunkMutation.isPending ? chunkMutation.variables?.chunkId ?? null : null}
                onSetStatus={(chunkId, status) => chunkMutation.mutate({ chunkId, status })}
                copied={copied}
                onCopy={copyInstructions}
                assistant={assistant}
                onAssistantChange={setAssistant}
              />
            </>
          )}

          {data && tab === "results" && <ResultsTab result={data} />}

          {data && tab === "runs" && <AdvisoryRunsTab workspaceId={workspace.id} />}

          {data && tab === "files" && <FilesTab files={data.files} />}
        </div>

        <div className="flex shrink-0 flex-col gap-2 border-t border-gray-200 px-4 py-3">
          {runError && <ErrorState error={runError} />}
          <div className="flex items-center justify-between gap-2">
            <p className="text-xs leading-snug text-gray-500">
              Nothing is changed until you approve a chunk and paste the implement instructions into
              an AI assistant.
            </p>
            <button
              type="button"
              className="cursor-pointer rounded border border-gray-300 bg-white px-3 py-1.5 text-sm font-medium text-gray-700 hover:bg-gray-50"
              onClick={onClose}
            >
              Close
            </button>
          </div>
        </div>
      </div>
    </div>
  );
}

/** Package selector at the top of the popup: "All packages" plus one row per package, with counts. */
function PackageSelector({
  packages,
  scope,
  onChange,
}: {
  packages: AdvisoryPackageRow[];
  scope: string | null;
  onChange: (pkg: string | null) => void;
}) {
  return (
    <div className="mb-3 flex flex-wrap items-center gap-2">
      <label htmlFor="advisory-package" className="text-xs font-semibold text-gray-600">
        Package
      </label>
      <Select
        id="advisory-package"
        value={scope ?? ""}
        onChange={(e) => onChange(e.target.value || null)}
        className="cursor-pointer rounded border border-gray-300 bg-white px-2 py-1 text-sm"
      >
        <option value="">All packages</option>
        {packages.map((p) => (
          <option key={p.name} value={p.name}>
            {`${p.name} -- ${p.findings} ${p.findings === 1 ? "finding" : "findings"}, ${p.chunks} ${
              p.chunks === 1 ? "chunk" : "chunks"
            }`}
          </option>
        ))}
      </Select>
    </div>
  );
}

/** Review-dimension checkboxes. Every dimension is on by default; at least one stays ticked. */
function FocusPicker({ focus, onChange }: { focus: AdvisoryFocus[]; onChange: (next: AdvisoryFocus[]) => void }) {
  return (
    <fieldset className="flex flex-wrap items-center gap-x-3 gap-y-1">
      <legend className="mr-1 text-xs font-semibold text-gray-600">Focus</legend>
      {FOCUS_OPTIONS.map((opt) => {
        const on = focus.includes(opt.id);
        // Refuse to untick the last dimension; onChange would ignore it anyway.
        const lastOne = on && focus.length === 1;
        return (
          <label key={opt.id} className="flex cursor-pointer items-center gap-1 text-xs text-gray-700">
            <input
              type="checkbox"
              checked={on}
              disabled={lastOne}
              onChange={(e) =>
                onChange(e.target.checked ? [...focus, opt.id] : focus.filter((f) => f !== opt.id))
              }
              className="cursor-pointer disabled:cursor-not-allowed"
            />
            {opt.label}
          </label>
        );
      })}
    </fieldset>
  );
}

/**
 * Package code coverage per package against the target. Packages come from the
 * workspace list (so a package with no coverage number still shows, as "no
 * coverage run yet"); the numbers come from advisory/coverage.json.
 */
function CoverageSection({ result, scope }: { result: AdvisoryResult; scope: string | null }) {
  const coverage: AdvisoryCoverage = result.coverage ?? {
    target: DEFAULT_COVERAGE_TARGET,
    available: false,
    packages: [],
  };
  const target = coverage.target ?? DEFAULT_COVERAGE_TARGET;
  const byName = new Map(coverage.packages.map((p) => [p.name, p]));
  const names = scope ? [scope] : result.packages.map((p) => p.name);
  return (
    <section className="flex flex-col gap-2 rounded border border-gray-200 p-3" aria-label="Test coverage">
      <h3 className="text-xs font-semibold uppercase tracking-wide text-gray-500">
        Package code coverage (target {target}%)
      </h3>
      {names.length === 0 ? (
        <p className="text-xs text-gray-500">No packages in this workspace yet.</p>
      ) : (
        names.map((name) => {
          const row = byName.get(name);
          const pct = row?.ownLinePct ?? null;
          return (
            <div key={name} className="flex flex-col gap-0.5">
              <div className="flex items-center justify-between gap-2 text-xs">
                <span className="font-mono text-gray-700">{name}</span>
                <span className="text-gray-600">
                  {pct === null ? "no coverage run yet" : `${pct.toFixed(1)}%`}
                </span>
              </div>
              {pct !== null && (
                <div
                  className="relative h-2 w-full overflow-hidden rounded bg-gray-100"
                  role="img"
                  aria-label={`${name} own-code line coverage ${pct.toFixed(1)} percent, target ${target} percent`}
                >
                  <div
                    className={`h-full ${
                      pct >= target ? "bg-green-500" : pct >= target * 0.6 ? "bg-amber-400" : "bg-red-500"
                    }`}
                    style={{ width: `${Math.max(0, Math.min(100, pct))}%` }}
                  />
                  <div
                    className="absolute top-0 h-full w-px bg-gray-600"
                    style={{ left: `${Math.max(0, Math.min(100, target))}%` }}
                    aria-hidden="true"
                  />
                </div>
              )}
              {row?.reason && <p className="text-[11px] text-gray-500">{row.reason}</p>}
            </div>
          );
        })
      )}
      <p className="text-[11px] text-gray-500">
        {coverage.available
          ? "Run the Coverage step first for fresh numbers."
          : "No coverage numbers yet. Run the Coverage step first for fresh numbers."}
      </p>
    </section>
  );
}

function ContextTab({
  result,
  scope,
  running,
  onRun,
}: {
  result: AdvisoryResult;
  scope: string | null;
  running: boolean;
  onRun: () => void;
}) {
  const runLabel = scope ? `Run for ${scope}` : "Run for all packages";
  const scopedPackage = scope ? result.packages.find((p) => p.name === scope) : undefined;
  return (
    <div className="flex flex-col gap-3">
      <dl className="grid grid-cols-[max-content_1fr] gap-x-4 gap-y-2">
        <dt className="font-semibold text-gray-600">Context pack</dt>
        <dd>
          {result.packAvailable ? (
            <Badge color="green">Built</Badge>
          ) : (
            <Badge color="gray">Not built yet</Badge>
          )}
        </dd>
        <dt className="font-semibold text-gray-600">Scope</dt>
        <dd>
          {scope ? (
            <span className="font-mono text-xs">
              {scope}
              {scopedPackage && !scopedPackage.hasContext ? " (no context file yet)" : ""}
            </span>
          ) : (
            "All packages"
          )}
        </dd>
        <dt className="font-semibold text-gray-600">Findings</dt>
        <dd>{result.findingsCount}</dd>
        <dt className="font-semibold text-gray-600">Plan</dt>
        <dd>{advisoryStatusText(result)}</dd>
      </dl>

      <CoverageSection result={result} scope={scope} />

      <div className="rounded border border-violet-200 bg-violet-50 p-3">
        <p className="mb-2 text-gray-700">
          {!result.packAvailable
            ? "The context pack has not been built. "
            : ""}
          {scope
            ? `Running the AI Advisory step writes the context and findings for ${scope} only.`
            : "Running the AI Advisory step writes the context and findings for every package."}{" "}
          Nothing is changed by this step.
        </p>
        <button
          type="button"
          className="cursor-pointer rounded border border-violet-500 bg-white px-3 py-1.5 text-sm font-medium text-violet-700 hover:bg-violet-100 disabled:cursor-not-allowed disabled:opacity-50"
          onClick={onRun}
          disabled={running}
        >
          {running ? "Starting..." : runLabel}
        </button>
      </div>
    </div>
  );
}

/** The Copilot | Claude toggle, with the one-line invocation above the copy block. */
function AssistantPicker({ assistant, onChange }: { assistant: Assistant; onChange: (a: Assistant) => void }) {
  const invocation = invocationFor(assistant);
  return (
    <div className="flex flex-col gap-2">
      <div role="tablist" aria-label="AI assistant" className="flex gap-1 border-b border-gray-200">
        {(["copilot", "claude"] as Assistant[]).map((a) => (
          <button
            key={a}
            type="button"
            role="tab"
            aria-selected={assistant === a}
            className={`cursor-pointer -mb-px border-b-2 px-3 py-1.5 text-sm ${
              assistant === a
                ? "border-blue-600 font-semibold text-blue-700"
                : "border-transparent text-gray-500 hover:text-gray-700"
            }`}
            onClick={() => onChange(a)}
          >
            {invocationFor(a).heading}
          </button>
        ))}
      </div>
      <p className="text-xs text-gray-600">{invocation.line}</p>
    </div>
  );
}

/** Plan tab: the assistant picker, then the plan body. */
function PlanTab({
  assistant,
  onAssistantChange,
  ...rest
}: { assistant: Assistant; onAssistantChange: (a: Assistant) => void } & Parameters<typeof PlanBody>[0]) {
  return (
    <div className="flex flex-col gap-3">
      <AssistantPicker assistant={assistant} onChange={onAssistantChange} />
      <PlanBody {...rest} />
    </div>
  );
}

function PlanBody({
  result,
  pendingChunk,
  onSetStatus,
  copied,
  onCopy,
}: {
  result: AdvisoryResult;
  pendingChunk: string | null;
  onSetStatus: (chunkId: string, status: AdvisoryChunkWritableStatus) => void;
  copied: boolean;
  onCopy: () => void;
}) {
  const plan = result.plan;
  const copyButton = (
    <button
      type="button"
      onClick={onCopy}
      className="cursor-pointer rounded border border-gray-300 bg-white px-3 py-1.5 text-sm font-medium text-gray-700 hover:bg-gray-50"
    >
      {copied ? "Copied" : "Copy instructions for AI"}
    </button>
  );

  if (!plan.available) {
    return (
      <div className="flex flex-col gap-3">
        <p>
          No plan yet. Paste the plan instructions into your AI assistant; it writes the plan to
          the advisory folder, and this list fills in when it is there.
        </p>
        <div>{copyButton}</div>
        <div className="relative">
          <div className="absolute right-2 top-2 z-10">
            <button
              type="button"
              onClick={onCopy}
              title="Copy instructions for AI (recorded on the Runs tab)"
              className="cursor-pointer rounded border border-gray-300 bg-white px-2 py-1 text-xs font-medium text-gray-700 shadow-sm hover:bg-gray-50"
            >
              {copied ? "Copied" : "Copy"}
            </button>
          </div>
          <CodeBlock language="markdown">{result.instructions.body}</CodeBlock>
        </div>
      </div>
    );
  }

  if (!plan.plan) {
    return (
      <div className="flex flex-col gap-3">
        <ErrorState
          error={`${plan.error.message}${
            plan.error.issues.length > 0
              ? "\n" + plan.error.issues.map((i) => `${i.path}: ${i.message}`).join("\n")
              : ""
          }`}
        />
        <div>{copyButton}</div>
      </div>
    );
  }

  const chunks = plan.plan.chunks;
  return (
    <div className="flex flex-col gap-3">
      <div className="flex items-center justify-between gap-2">
        <p className="text-xs text-gray-500">
          Tick Approve to allow a chunk to be implemented, or Skip to drop it. Chunks the AI has
          already applied or failed are locked.
          {result.scope.package
            ? ` Showing ${chunks.length} of ${result.planTotal} chunks in the plan (${result.scope.package} only).`
            : ""}
        </p>
        {copyButton}
      </div>
      {chunks.length === 0 ? (
        <p className="text-gray-500">
          {result.scope.package
            ? `The plan has no chunks for ${result.scope.package} yet. Run it for this package, then paste the instructions.`
            : "The plan has no chunks."}
        </p>
      ) : (
        <div className="overflow-x-auto">
          <table className="min-w-full border-collapse text-left text-xs">
            <thead>
              <tr className="border-b border-gray-200 text-gray-500">
                <th className="px-2 py-1.5 font-semibold">Title</th>
                <th className="px-2 py-1.5 font-semibold">Package</th>
                <th className="px-2 py-1.5 font-semibold">Category</th>
                <th className="px-2 py-1.5 font-semibold">Severity</th>
                <th className="px-2 py-1.5 font-semibold">Est. gain</th>
                <th className="px-2 py-1.5 font-semibold">Risk</th>
                <th className="px-2 py-1.5 font-semibold">Model</th>
                <th className="px-2 py-1.5 font-semibold">Home</th>
                <th className="px-2 py-1.5 font-semibold">Tests</th>
                <th className="px-2 py-1.5 font-semibold">Status</th>
                <th className="px-2 py-1.5 font-semibold">Approve</th>
                <th className="px-2 py-1.5 font-semibold">Skip</th>
              </tr>
            </thead>
            <tbody>
              {chunks.map((c) => (
                <ChunkRow
                  key={c.id}
                  chunk={c}
                  busy={pendingChunk === c.id}
                  onSetStatus={(status) => onSetStatus(c.id, status)}
                />
              ))}
            </tbody>
          </table>
        </div>
      )}
    </div>
  );
}

function ChunkRow({
  chunk,
  busy,
  onSetStatus,
}: {
  chunk: AdvisoryChunk;
  busy: boolean;
  onSetStatus: (status: AdvisoryChunkWritableStatus) => void;
}) {
  // Applied and failed are written by the AI; the human only moves a chunk between
  // pending, approved and skipped. The server enforces the same rule.
  const locked = chunk.status === "applied" || chunk.status === "failed";
  const approved = chunk.status === "approved";
  const skipped = chunk.status === "skipped";
  return (
    <tr className="border-b border-gray-100 align-top">
      <td className="px-2 py-1.5">
        <div className="font-medium text-gray-800">{chunk.title}</div>
        <div className="mt-0.5 font-mono text-[10px] text-gray-400">{chunk.id}</div>
      </td>
      <td className="px-2 py-1.5 font-mono">{chunk.package}</td>
      <td className="px-2 py-1.5">
        <Badge color={CATEGORY_COLOR[chunk.category] ?? "gray"}>{chunk.category}</Badge>
      </td>
      <td className="px-2 py-1.5">{chunk.severity}</td>
      <td className="px-2 py-1.5">{chunk.estimatedGain}</td>
      <td className="px-2 py-1.5">{chunk.risk}</td>
      <td className="px-2 py-1.5">
        <Badge color={MODEL_COLOR[chunk.model]}>{chunk.model}</Badge>
      </td>
      <td className="px-2 py-1.5">{chunk.home}</td>
      <td className="max-w-[14rem] px-2 py-1.5 text-gray-600">
        {chunk.tests?.required ? (
          <>
            <span>{chunk.tests.description || "(no description)"}</span>
            {chunk.tests.files.length > 0 && (
              <div className="mt-0.5 font-mono text-[10px] text-gray-400">{chunk.tests.files.join(", ")}</div>
            )}
          </>
        ) : (
          <span className="text-gray-400">{chunk.tests ? "not required" : "not stated"}</span>
        )}
        {chunk.coverageImpact && (
          <div className="mt-0.5 text-[11px] text-gray-500">Coverage: {chunk.coverageImpact}</div>
        )}
      </td>
      <td className="px-2 py-1.5">
        <Badge color={STATUS_COLOR[chunk.status]}>{chunk.status}</Badge>
      </td>
      <td className="px-2 py-1.5 text-center">
        <input
          type="checkbox"
          aria-label={`Approve ${chunk.title}`}
          checked={approved}
          disabled={locked || busy}
          onChange={(e) => onSetStatus(e.target.checked ? "approved" : "pending")}
          className="cursor-pointer disabled:cursor-not-allowed"
        />
      </td>
      <td className="px-2 py-1.5 text-center">
        <input
          type="checkbox"
          aria-label={`Skip ${chunk.title}`}
          checked={skipped}
          disabled={locked || busy}
          onChange={(e) => onSetStatus(e.target.checked ? "skipped" : "pending")}
          className="cursor-pointer disabled:cursor-not-allowed"
        />
      </td>
    </tr>
  );
}

function ResultsTab({ result }: { result: AdvisoryResult }) {
  return (
    <div className="flex flex-col gap-5">
      <PlanResults result={result} />
      {/* Benchmark section hidden for now; restore with the Benchmark card.
      <BenchSection bench={result.bench} scope={result.scope.package} /> */}
    </div>
  );
}

function PlanResults({ result }: { result: AdvisoryResult }) {
  const plan = result.plan;
  if (!plan.available || !plan.plan) {
    return <p className="text-gray-500">No results yet. Results appear here once a plan has been implemented.</p>;
  }
  const chunks = plan.plan.chunks;
  const packages = [...new Set(chunks.map((c) => c.package))].sort();
  const count = (list: AdvisoryChunk[], s: AdvisoryChunkStatus) => list.filter((c) => c.status === s).length;
  const totalApplied = count(chunks, "applied");
  const totalFailed = count(chunks, "failed");
  const failed = chunks.filter((c) => c.status === "failed");

  return (
    <div className="flex flex-col gap-3">
      <p>
        <span className="font-semibold text-green-700">{totalApplied} applied</span>
        {" · "}
        <span className="font-semibold text-red-700">{totalFailed} failed</span>
      </p>
      <div className="overflow-x-auto">
        <table className="min-w-full border-collapse text-left text-xs">
          <thead>
            <tr className="border-b border-gray-200 text-gray-500">
              <th className="px-2 py-1.5 font-semibold">Package</th>
              <th className="px-2 py-1.5 font-semibold">Applied</th>
              <th className="px-2 py-1.5 font-semibold">Failed</th>
              <th className="px-2 py-1.5 font-semibold">Approved, not yet run</th>
              <th className="px-2 py-1.5 font-semibold">Skipped</th>
            </tr>
          </thead>
          <tbody>
            {packages.map((pkg) => {
              const list = chunks.filter((c) => c.package === pkg);
              return (
                <tr key={pkg} className="border-b border-gray-100">
                  <td className="px-2 py-1.5 font-mono">{pkg}</td>
                  <td className="px-2 py-1.5">{count(list, "applied")}</td>
                  <td className="px-2 py-1.5">{count(list, "failed")}</td>
                  <td className="px-2 py-1.5">{count(list, "approved")}</td>
                  <td className="px-2 py-1.5">{count(list, "skipped")}</td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
      {failed.length > 0 && (
        <div>
          <h3 className="mb-1 font-semibold text-red-700">Failed chunks</h3>
          <ul className="list-disc pl-5">
            {failed.map((c) => (
              <li key={c.id}>
                <span className="font-mono text-xs">{c.package}</span> -- {c.title}
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}

/** The "How this works" strip above the tabs: the five stages, current one highlighted. */
function HowItWorks({ result }: { result: AdvisoryResult }) {
  const { stage, complete } = currentStage(result);
  return (
    <ol className="mb-3 flex flex-wrap items-center gap-1 rounded border border-gray-200 bg-gray-50 p-2 text-xs">
      {STAGES.map((label, i) => {
        const n = i + 1;
        const done = complete || n < stage;
        const current = !complete && n === stage;
        const tone = done
          ? "border-green-300 bg-green-50 text-green-800"
          : current
          ? "border-blue-500 bg-blue-50 font-semibold text-blue-800"
          : "border-gray-200 bg-white text-gray-400";
        return (
          <li key={label} className="flex items-center gap-1">
            {i > 0 && <span className="text-gray-300" aria-hidden="true">{"->"}</span>}
            <span
              aria-current={current ? "step" : undefined}
              className={`rounded border px-2 py-0.5 ${tone}`}
            >
              {n} {label}
            </span>
          </li>
        );
      })}
    </ol>
  );
}

/** Amber banner shown on the Plan tab when the generated code has changed since the plan. */
function StaleBanner({ reason }: { reason: string | null }) {
  return (
    <div role="alert" className="mb-3 rounded border border-amber-300 bg-amber-50 p-3 text-amber-900">
      <p className="font-semibold">Plan may be out of date</p>
      {reason && <p className="mt-1 text-xs">{reason}</p>}
      <p className="mt-1 text-xs">
        Regenerated code changed since this plan was made - re-run the AI review before approving.
      </p>
    </div>
  );
}

/** Files tab: every advisory artifact, grouped by who writes it, in pipeline order. */
function FilesTab({ files }: { files: AdvisoryFileEntry[] }) {
  return (
    <div className="flex flex-col gap-3">
      <p className="text-xs text-gray-500">
        Each file the advisory flow writes, who writes it, and whether it exists yet.
      </p>
      <div className="overflow-x-auto">
        <table className="min-w-full border-collapse text-left text-xs">
          <thead>
            <tr className="border-b border-gray-200 text-gray-500">
              <th className="px-2 py-1.5 font-semibold">File</th>
              <th className="px-2 py-1.5 font-semibold">Written by</th>
              <th className="px-2 py-1.5 font-semibold">Purpose</th>
              <th className="px-2 py-1.5 font-semibold">Status</th>
            </tr>
          </thead>
          <tbody>
            {WRITER_ORDER.map((writer) => {
              const group = files.filter((f) => f.writtenBy === writer);
              if (group.length === 0) return null;
              return (
                <FileGroup key={writer} writer={writer} files={group} />
              );
            })}
          </tbody>
        </table>
      </div>
    </div>
  );
}

function FileGroup({ writer, files }: { writer: AdvisoryArtifactWriter; files: AdvisoryFileEntry[] }) {
  return (
    <>
      <tr className="bg-gray-100">
        <td colSpan={4} className="px-2 py-1 font-semibold text-gray-700">
          {writer}
        </td>
      </tr>
      {files.map((f) => (
        <tr key={f.path} className="border-b border-gray-100 align-top">
          <td className="px-2 py-1.5 font-mono text-[11px] break-all">{f.path}</td>
          <td className="px-2 py-1.5">{f.writtenBy}</td>
          <td className="px-2 py-1.5">{f.purpose}</td>
          <td className="px-2 py-1.5 whitespace-nowrap">
            {f.exists ? (
              <div className="flex flex-col gap-0.5">
                <Badge color="green">Exists</Badge>
                <span className="text-[11px] text-gray-500">
                  {f.sizeBytes !== null ? formatBytes(f.sizeBytes) : "-"}
                  {f.modifiedAt ? ` · ${formatDateTime(f.modifiedAt)}` : ""}
                </span>
              </div>
            ) : (
              <Badge color="gray">not yet</Badge>
            )}
          </td>
        </tr>
      ))}
    </>
  );
}

function formatBytes(n: number): string {
  if (n < 1024) return `${n} B`;
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
  return `${(n / (1024 * 1024)).toFixed(1)} MB`;
}

/** Bench table: time, memory and output check per package, or an explanation when empty. */
// Unused while the Benchmark section is hidden (see ResultsTab).
// eslint-disable-next-line @typescript-eslint/no-unused-vars
export function BenchSection({ bench, scope }: { bench: BenchSummary | null; scope: string | null }) {
  if (!bench || bench.packages.length === 0) {
    return (
      <div className="flex flex-col gap-2 rounded border border-gray-200 bg-gray-50 p-3">
        <h3 className="font-semibold text-gray-800">Benchmark</h3>
        <p className="text-gray-600">
          {scope
            ? `No benchmark row for ${scope} yet. Run Benchmark with this package selected on the pipeline dashboard.`
            : "No benchmark has run yet."}{" "}
          Run <strong>Benchmark</strong> on the pipeline dashboard to time
          each generated package and record its memory and rows per step. To prove a change, first
          press <strong>Save as baseline</strong> before the change, then run Benchmark again after
          it: the table shows the time delta, and a red OUTPUT DIFF badge if the rows changed.
        </p>
      </div>
    );
  }
  return (
    <div className="flex flex-col gap-2">
      <h3 className="font-semibold text-gray-800">Benchmark</h3>
      <p className="text-xs text-gray-500">
        Latest run {bench.latestAt ? formatDateTime(bench.latestAt) : "-"}
        {" · "}
        Baseline {bench.baselineAt ? formatDateTime(bench.baselineAt) : "none saved"}
      </p>
      <div className="overflow-x-auto">
        <table className="min-w-full border-collapse text-left text-xs">
          <thead>
            <tr className="border-b border-gray-200 text-gray-500">
              <th className="px-2 py-1.5 font-semibold">Package</th>
              <th className="px-2 py-1.5 font-semibold">Status</th>
              <th className="px-2 py-1.5 font-semibold">Median ms</th>
              <th className="px-2 py-1.5 font-semibold">Peak mem MB</th>
              <th className="px-2 py-1.5 font-semibold">Delta</th>
              <th className="px-2 py-1.5 font-semibold">Output</th>
            </tr>
          </thead>
          <tbody>
            {bench.packages.map((p) => (
              <tr key={p.name} className="border-b border-gray-100">
                <td className="px-2 py-1.5 font-mono">{p.name}</td>
                <td className="px-2 py-1.5">{p.status ?? "-"}</td>
                <td className="px-2 py-1.5">{p.medianMs !== null ? p.medianMs.toFixed(0) : "-"}</td>
                <td className="px-2 py-1.5">{p.peakMemMb !== null ? p.peakMemMb.toFixed(1) : "-"}</td>
                <td className="px-2 py-1.5">
                  <DeltaCell deltaPct={p.deltaPct} />
                </td>
                <td className="px-2 py-1.5">
                  {p.outputDiff ? <Badge color="red">OUTPUT DIFF</Badge> : <span className="text-gray-400">-</span>}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}

/** Green when faster than the baseline (negative), red when slower; "-" with no baseline. */
function DeltaCell({ deltaPct }: { deltaPct: number | null }) {
  if (deltaPct === null) return <span className="text-gray-400">-</span>;
  const faster = deltaPct < 0;
  const sign = deltaPct > 0 ? "+" : "";
  return (
    <span className={`font-semibold ${faster ? "text-green-700" : deltaPct > 0 ? "text-red-700" : "text-gray-600"}`}>
      {sign}
      {deltaPct.toFixed(1)}%
    </span>
  );
}
