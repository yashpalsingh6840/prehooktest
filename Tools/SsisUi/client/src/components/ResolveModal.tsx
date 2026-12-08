import { Fragment, useEffect, useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  getResolve,
  setResolveChunkStatus,
  setValidationTriageStatus,
  type ResolveChunk,
  type ResolveChunkStatus,
  type ResolveFinding,
  type ResolveResult,
  type ResolveRoute,
  type Workspace,
} from "../api/client";
import Badge, { type BadgeColor } from "./Badge";
import CodeBlock from "./CodeBlock";
import ErrorState from "./ErrorState";
import LoadingState from "./LoadingState";
import { CopyButton, invocationFor, type Assistant } from "./AiPromptModal";
import { readAdvisoryAssistant } from "./AdvisoryModal";

const RESOLVE_SLASH = "/ssisx-resolve";

function scopeStorageKey(workspaceId: string): string {
  return `ssisui.resolveScope.${workspaceId}`;
}

function readScope(workspaceId: string): string | null {
  try {
    return localStorage.getItem(scopeStorageKey(workspaceId)) || null;
  } catch {
    return null;
  }
}

function writeScope(workspaceId: string, pkg: string | null): void {
  try {
    if (pkg) localStorage.setItem(scopeStorageKey(workspaceId), pkg);
    else localStorage.removeItem(scopeStorageKey(workspaceId));
  } catch {
    // localStorage unavailable -- the selection simply does not persist.
  }
}

// The shared Badge has a fixed palette; these are the nearest matches to the
// route and status vocabulary (no indigo, teal or orange available).
const ROUTE_COLOR: Record<ResolveRoute, BadgeColor> = {
  fill: "blue",
  decision: "purple",
  accept: "green",
  config: "blue",
  "tool-gap": "amber",
  "validator-rule": "purple",
  "rerun-review": "gray",
};

const STATUS_COLOR: Record<ResolveChunkStatus, BadgeColor> = {
  pending: "gray",
  approved: "blue",
  skipped: "gray",
  applied: "green",
  failed: "red",
};

const CATEGORY_COLOR: Record<ResolveFinding["category"], BadgeColor> = {
  new: "red",
  unreviewed: "amber",
  known: "gray",
  byDesign: "green",
};

type Phase = "plan" | "implement";

export default function ResolveModal({
  workspace,
  onClose,
}: {
  workspace: Workspace;
  onClose: () => void;
}) {
  const queryClient = useQueryClient();
  const [scope, setScopeState] = useState<string | null>(() => readScope(workspace.id));
  const [assistant, setAssistant] = useState<Assistant>(() => readAdvisoryAssistant());
  const [phaseOverride, setPhaseOverride] = useState<Phase | null>(null);
  const [expanded, setExpanded] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);

  function setScope(pkg: string | null) {
    setScopeState(pkg);
    writeScope(workspace.id, pkg);
  }

  const query = useQuery({
    queryKey: ["resolve", workspace.id, scope ?? "all", assistant, phaseOverride ?? "auto"],
    queryFn: () => getResolve(workspace.id, scope, assistant, phaseOverride ?? undefined),
    refetchInterval: 5000,
  });
  const data = query.data;

  // A remembered package that no longer exists would fail every load.
  useEffect(() => {
    if (scope && query.error instanceof Error && query.error.message.startsWith("Unknown package")) {
      setScope(null);
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [scope, query.error]);

  useEffect(() => {
    function onKey(e: KeyboardEvent) {
      if (e.key === "Escape") onClose();
    }
    document.addEventListener("keydown", onKey);
    return () => document.removeEventListener("keydown", onKey);
  }, [onClose]);

  function refresh() {
    queryClient.invalidateQueries({ queryKey: ["resolve", workspace.id] });
    queryClient.invalidateQueries({ queryKey: ["validation-triage", workspace.id] });
    queryClient.invalidateQueries({ queryKey: ["step-status", workspace.id] });
  }

  const chunkMutation = useMutation({
    mutationFn: ({ chunkId, status }: { chunkId: string; status: "pending" | "approved" | "skipped" }) =>
      setResolveChunkStatus(workspace.id, chunkId, status),
    onSuccess: () => {
      setActionError(null);
      queryClient.invalidateQueries({ queryKey: ["resolve", workspace.id] });
    },
    onError: (e: unknown) => setActionError(e instanceof Error ? e.message : String(e)),
  });

  const chunks = data?.plan.plan?.chunks ?? [];
  const invocation = invocationFor(assistant, RESOLVE_SLASH, RESOLVE_SLASH);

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
        aria-label="Resolve validation findings"
        className="flex max-h-[90vh] w-full min-w-0 max-w-4xl flex-col rounded-lg border border-gray-200 bg-white shadow-xl"
      >
        <div className="flex shrink-0 items-center justify-between border-b border-gray-200 px-4 py-3">
          <h2 className="text-base font-semibold text-gray-800">Resolve validation findings</h2>
          <div className="flex items-center gap-1">
            <button
              type="button"
              aria-label="Refresh"
              title="Re-read the resolve files from disk"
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
          <p className="mb-3 text-gray-500">
            AI turns validation findings into fixes: plan first, you approve chunks, then it applies
            only those. It never edits generated code; fixes go to fills, decisions, config notes or
            tool-gap requests.
          </p>

          {query.isLoading && <LoadingState />}
          {query.error && <ErrorState error={query.error} />}

          {data && (
            <>
              <div className="mb-3 flex flex-wrap items-center gap-3">
                <label htmlFor="resolve-package" className="text-xs font-semibold text-gray-600">
                  Package
                </label>
                <select
                  id="resolve-package"
                  value={scope ?? ""}
                  onChange={(e) => setScope(e.target.value || null)}
                  className="cursor-pointer rounded border border-gray-300 bg-white px-2 py-1 text-sm"
                >
                  <option value="">
                    {`All packages (${data.instructions.allPackages.reduce(
                      (n, p) => n + p.open.new + p.open.unreviewed + p.open.known,
                      0,
                    )} open)`}
                  </option>
                  {data.packages.map((p) => (
                    <option key={p.name} value={p.name}>
                      {`${p.name} - ${p.open.new} new, ${p.open.unreviewed} unreviewed, ${p.open.known} known`}
                    </option>
                  ))}
                </select>

                <div role="group" aria-label="Phase" className="flex items-center gap-1">
                  {([null, "plan", "implement"] as (Phase | null)[]).map((p) => (
                    <button
                      key={p ?? "auto"}
                      type="button"
                      aria-pressed={phaseOverride === p}
                      className={`cursor-pointer rounded border px-2 py-0.5 text-xs ${
                        phaseOverride === p
                          ? "border-blue-600 bg-blue-50 font-semibold text-blue-700"
                          : "border-gray-300 bg-white text-gray-600 hover:bg-gray-50"
                      }`}
                      onClick={() => setPhaseOverride(p)}
                    >
                      {p === null ? "Auto" : p === "plan" ? "Plan" : "Implement"}
                    </button>
                  ))}
                </div>
                <Badge color={data.phase === "plan" ? "blue" : "purple"}>
                  {data.phase === "plan" ? "Plan phase" : "Implement phase"}
                </Badge>
              </div>

              {data.stale && <StaleBanner reason={data.staleReason} />}

              <div role="tablist" aria-label="AI assistant" className="mb-2 flex gap-1 border-b border-gray-200">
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
                    onClick={() => setAssistant(a)}
                  >
                    {invocationFor(a, RESOLVE_SLASH, RESOLVE_SLASH).heading}
                  </button>
                ))}
              </div>
              <p className="mb-2 text-xs text-gray-600">{invocation.line}</p>

              {data.findingsCount === 0 && chunks.length === 0 ? (
                <p className="mb-3 rounded border border-gray-200 bg-gray-50 p-3 text-gray-600">
                  No open validation findings. Run Validation (and its AI review) first.
                </p>
              ) : (
                <div className="relative mb-4">
                  <div className="absolute right-2 top-4 z-10">
                    <CopyButton text={data.instructions.body} label="Copy instructions" />
                  </div>
                  <CodeBlock language="markdown">{data.instructions.body}</CodeBlock>
                </div>
              )}

              <h3 className="mb-2 text-xs font-semibold uppercase tracking-wide text-gray-500">Plan</h3>
              <PlanSection
                data={data}
                chunks={chunks}
                expanded={expanded}
                onToggle={(id) => setExpanded((cur) => (cur === id ? null : id))}
                busyChunk={chunkMutation.isPending ? chunkMutation.variables?.chunkId ?? null : null}
                onSetStatus={(chunkId, status) => chunkMutation.mutate({ chunkId, status })}
                workspaceId={workspace.id}
              />

              {chunks.some((c) => c.status === "applied") && (
                <p className="mt-3 rounded border border-green-200 bg-green-50 p-2 text-xs text-green-800">
                  Next: re-run Validation (validate, ai-context, the AI review, final-summary). A
                  finding is fixed only when it stops being reported on the Validation page.
                </p>
              )}
            </>
          )}
        </div>

        <div className="flex shrink-0 flex-col gap-2 border-t border-gray-200 px-4 py-3">
          {actionError && <ErrorState error={actionError} />}
          <div className="flex items-center justify-end">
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

function StaleBanner({ reason }: { reason: string | null }) {
  return (
    <div role="alert" className="mb-3 rounded border border-amber-300 bg-amber-50 p-3 text-amber-900">
      <p className="font-semibold">Plan may be out of date</p>
      {reason && <p className="mt-1 text-xs">{reason}</p>}
      <p className="mt-1 text-xs">
        The findings changed since this plan was made - ask the assistant for a fresh plan before
        approving.
      </p>
    </div>
  );
}

function PlanSection({
  data,
  chunks,
  expanded,
  onToggle,
  busyChunk,
  onSetStatus,
  workspaceId,
}: {
  data: ResolveResult;
  chunks: ResolveChunk[];
  expanded: string | null;
  onToggle: (id: string) => void;
  busyChunk: string | null;
  onSetStatus: (chunkId: string, status: "pending" | "approved" | "skipped") => void;
  workspaceId: string;
}) {
  const plan = data.plan;
  if (plan.error) {
    return (
      <div className="flex flex-col gap-1">
        <ErrorState
          error={`${plan.error.message}${plan.error.issues.length > 0 ? "\n" + plan.error.issues.join("\n") : ""}`}
        />
      </div>
    );
  }
  if (!plan.plan) {
    return (
      <p className="text-xs text-gray-500">
        No plan yet. Copy the prompt above into your assistant, let it write the plan, then refresh.
      </p>
    );
  }
  if (chunks.length === 0) {
    return <p className="text-xs text-gray-500">The plan has no chunks.</p>;
  }
  return (
    <div className="overflow-x-auto">
      <table className="min-w-full border-collapse text-left text-xs">
        <thead>
          <tr className="border-b border-gray-200 text-gray-500">
            <th className="px-2 py-1.5 font-semibold">Id</th>
            <th className="px-2 py-1.5 font-semibold">Route</th>
            <th className="px-2 py-1.5 font-semibold">Model</th>
            <th className="px-2 py-1.5 font-semibold">Title</th>
            <th className="px-2 py-1.5 font-semibold">Findings</th>
            <th className="px-2 py-1.5 font-semibold">Status</th>
            <th className="px-2 py-1.5 font-semibold">Decision</th>
          </tr>
        </thead>
        <tbody>
          {chunks.map((c) => {
            const locked = c.status === "applied" || c.status === "failed";
            const busy = busyChunk === c.id;
            const open = expanded === c.id;
            return (
              <Fragment key={c.id}>
                <tr
                  className="cursor-pointer border-b border-gray-100 align-top hover:bg-gray-50"
                  onClick={() => onToggle(c.id)}
                >
                  <td className="px-2 py-1.5 font-mono text-[11px]">{c.id}</td>
                  <td className="px-2 py-1.5">
                    <Badge color={ROUTE_COLOR[c.route] ?? "gray"}>{c.route}</Badge>
                  </td>
                  <td className="px-2 py-1.5">
                    <Badge color={c.model === "haiku" ? "green" : c.model === "sonnet" ? "blue" : "purple"}>
                      {c.model}
                    </Badge>
                  </td>
                  <td className="px-2 py-1.5 font-medium text-gray-800">{c.title}</td>
                  <td className="px-2 py-1.5">{c.findingKeys.length}</td>
                  <td className="px-2 py-1.5">
                    <Badge color={STATUS_COLOR[c.status]}>{c.status}</Badge>
                  </td>
                  <td className="px-2 py-1.5 whitespace-nowrap" onClick={(e) => e.stopPropagation()}>
                    <button
                      type="button"
                      disabled={locked || busy}
                      className={`mr-1 cursor-pointer rounded border px-2 py-0.5 disabled:cursor-not-allowed disabled:opacity-50 ${
                        c.status === "approved"
                          ? "border-blue-600 bg-blue-50 font-semibold text-blue-700"
                          : "border-gray-300 bg-white text-gray-700 hover:bg-gray-50"
                      }`}
                      onClick={() => onSetStatus(c.id, c.status === "approved" ? "pending" : "approved")}
                    >
                      Approve
                    </button>
                    <button
                      type="button"
                      disabled={locked || busy}
                      className={`cursor-pointer rounded border px-2 py-0.5 disabled:cursor-not-allowed disabled:opacity-50 ${
                        c.status === "skipped"
                          ? "border-gray-500 bg-gray-100 font-semibold text-gray-700"
                          : "border-gray-300 bg-white text-gray-700 hover:bg-gray-50"
                      }`}
                      onClick={() => onSetStatus(c.id, c.status === "skipped" ? "pending" : "skipped")}
                    >
                      Skip
                    </button>
                  </td>
                </tr>
                {open && (
                  <tr className="border-b border-gray-100 bg-gray-50">
                    <td colSpan={7} className="px-3 py-2">
                      <ChunkDetail chunk={c} findings={data.findings} workspaceId={workspaceId} />
                    </td>
                  </tr>
                )}
              </Fragment>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

function ChunkDetail({
  chunk,
  findings,
  workspaceId,
}: {
  chunk: ResolveChunk;
  findings: ResolveFinding[];
  workspaceId: string;
}) {
  const queryClient = useQueryClient();
  const [note, setNote] = useState(chunk.proposedNote ?? "");
  const [accepted, setAccepted] = useState(false);

  const acceptMutation = useMutation({
    mutationFn: () =>
      Promise.all(
        chunk.findingKeys.map((key) =>
          setValidationTriageStatus(workspaceId, { key, status: "accepted", note: note.trim() }),
        ),
      ),
    onSuccess: () => {
      setAccepted(true);
      queryClient.invalidateQueries({ queryKey: ["resolve", workspaceId] });
      queryClient.invalidateQueries({ queryKey: ["validation-triage", workspaceId] });
    },
  });

  const answered = chunk.findingKeys
    .map((k) => findings.find((f) => f.key === k))
    .filter((f): f is ResolveFinding => !!f);

  return (
    <div className="flex flex-col gap-2 text-xs">
      <div>
        <div className="font-semibold text-gray-600">Instruction</div>
        <p className="whitespace-pre-wrap">{chunk.instruction}</p>
      </div>
      <div>
        <div className="font-semibold text-gray-600">Verification</div>
        <p className="whitespace-pre-wrap">{chunk.verification}</p>
      </div>
      {chunk.files.length > 0 && (
        <div>
          <div className="font-semibold text-gray-600">Files</div>
          <ul className="list-disc pl-5 font-mono text-[11px]">
            {chunk.files.map((f) => (
              <li key={f} className="break-all">
                {f}
              </li>
            ))}
          </ul>
        </div>
      )}
      {chunk.result && (
        <div>
          <div className="font-semibold text-gray-600">Result</div>
          <p className="whitespace-pre-wrap">{chunk.result}</p>
        </div>
      )}
      {answered.length > 0 && (
        <div>
          <div className="font-semibold text-gray-600">Findings answered</div>
          <ul className="flex flex-col gap-0.5">
            {answered.map((f) => (
              <li key={f.key} className="flex flex-wrap items-center gap-1">
                <span className="font-mono text-[11px]">{f.component}</span>
                <Badge color={CATEGORY_COLOR[f.category]}>{f.category}</Badge>
                {f.tier1Verdict && <span className="text-gray-500">T1: {f.tier1Verdict}</span>}
                {f.tier2Verdict && <span className="text-gray-500">T2: {f.tier2Verdict}</span>}
              </li>
            ))}
          </ul>
        </div>
      )}

      {chunk.route === "accept" && chunk.proposedNote !== undefined && (
        <div className="flex flex-col gap-1 rounded border border-green-200 bg-green-50 p-2">
          <label className="font-semibold text-gray-600" htmlFor={`note-${chunk.id}`}>
            Acceptance note
          </label>
          <textarea
            id={`note-${chunk.id}`}
            value={note}
            onChange={(e) => setNote(e.target.value)}
            rows={3}
            className="w-full rounded border border-gray-300 bg-white p-1 text-xs"
          />
          <div className="flex items-center gap-2">
            <button
              type="button"
              disabled={!note.trim() || acceptMutation.isPending}
              className="cursor-pointer rounded border border-green-600 bg-white px-2 py-1 font-medium text-green-700 hover:bg-green-100 disabled:cursor-not-allowed disabled:opacity-50"
              onClick={() => acceptMutation.mutate()}
            >
              Accept with this note
            </button>
            {accepted && (
              <span className="text-green-700">
                Accepted - these findings are now Decided on the Validation page.
              </span>
            )}
          </div>
          {acceptMutation.error && <ErrorState error={acceptMutation.error} />}
        </div>
      )}

      {chunk.route === "validator-rule" && chunk.proposedRule && (
        <div className="flex flex-col gap-1">
          <p>
            Add this object to the array in validation-triage-rules.json in your output folder (create
            the file as [ ... ] if it does not exist), then refresh.
          </p>
          <div className="relative">
            <div className="absolute right-2 top-4 z-10">
              <CopyButton text={JSON.stringify(chunk.proposedRule, null, 2)} label="Copy rule" />
            </div>
            <CodeBlock language="json">{JSON.stringify(chunk.proposedRule, null, 2)}</CodeBlock>
          </div>
        </div>
      )}
    </div>
  );
}
