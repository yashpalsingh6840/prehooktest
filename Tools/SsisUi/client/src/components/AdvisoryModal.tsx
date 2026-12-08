import { useEffect, useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  getAdvisory,
  setAdvisoryChunkStatus,
  startRun,
  type AdvisoryChunk,
  type AdvisoryChunkWritableStatus,
  type AdvisoryModel,
  type AdvisoryResult,
  type AdvisoryChunkStatus,
  type Workspace,
} from "../api/client";
import Badge, { type BadgeColor } from "./Badge";
import CodeBlock from "./CodeBlock";
import ErrorState from "./ErrorState";
import LoadingState from "./LoadingState";
import { CopyButton } from "./AiPromptModal";

type Tab = "context" | "plan" | "results";

const TABS: { id: Tab; label: string }[] = [
  { id: "context", label: "Context" },
  { id: "plan", label: "Plan" },
  { id: "results", label: "Results" },
];

const MODEL_COLOR: Record<AdvisoryModel, BadgeColor> = {
  haiku: "green",
  sonnet: "blue",
  opus: "purple",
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

  const query = useQuery({
    queryKey: ["advisory", workspace.id],
    queryFn: () => getAdvisory(workspace.id),
    refetchInterval: 5000,
  });
  const data = query.data;

  function refresh() {
    queryClient.invalidateQueries({ queryKey: ["advisory", workspace.id] });
    queryClient.invalidateQueries({ queryKey: ["step-status", workspace.id] });
    queryClient.invalidateQueries({ queryKey: ["runs", workspace.id] });
  }

  const runMutation = useMutation({
    mutationFn: () => startRun(workspace.id, "advisory"),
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

  async function copyInstructions() {
    if (!data) return;
    try {
      await navigator.clipboard.writeText(data.instructions.body);
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
    } catch {
      // Clipboard unavailable -- the text is still selectable in the preview below.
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
          <button
            type="button"
            aria-label="Close"
            className="cursor-pointer rounded px-2 py-1 text-sm text-gray-500 hover:bg-gray-100"
            onClick={onClose}
          >
            ✕
          </button>
        </div>

        <div className="min-h-[14rem] min-w-0 flex-1 overflow-y-auto px-4 py-3 text-sm text-gray-700">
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
              running={runMutation.isPending}
              onRun={() => runMutation.mutate()}
            />
          )}

          {data && tab === "plan" && (
            <PlanTab
              result={data}
              pendingChunk={chunkMutation.isPending ? chunkMutation.variables?.chunkId ?? null : null}
              onSetStatus={(chunkId, status) => chunkMutation.mutate({ chunkId, status })}
              copied={copied}
              onCopy={copyInstructions}
            />
          )}

          {data && tab === "results" && <ResultsTab result={data} />}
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

function ContextTab({
  result,
  running,
  onRun,
}: {
  result: AdvisoryResult;
  running: boolean;
  onRun: () => void;
}) {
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
        <dt className="font-semibold text-gray-600">Findings</dt>
        <dd>{result.findingsCount}</dd>
        <dt className="font-semibold text-gray-600">Plan</dt>
        <dd>{advisoryStatusText(result)}</dd>
      </dl>

      {!result.packAvailable && (
        <div className="rounded border border-violet-200 bg-violet-50 p-3">
          <p className="mb-2 text-gray-700">
            The context pack has not been built. Running the AI Advisory step writes it from the
            SSIS metadata and generated code. Nothing is changed by this step.
          </p>
          <button
            type="button"
            className="cursor-pointer rounded border border-violet-500 bg-white px-3 py-1.5 text-sm font-medium text-violet-700 hover:bg-violet-100 disabled:cursor-not-allowed disabled:opacity-50"
            onClick={onRun}
            disabled={running}
          >
            {running ? "Starting..." : "Run AI Advisory step"}
          </button>
        </div>
      )}
    </div>
  );
}

function PlanTab({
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
            <CopyButton text={result.instructions.body} label="Copy instructions" />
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
        </p>
        {copyButton}
      </div>
      {chunks.length === 0 ? (
        <p className="text-gray-500">The plan has no chunks.</p>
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
      <td className="px-2 py-1.5">{chunk.category}</td>
      <td className="px-2 py-1.5">{chunk.severity}</td>
      <td className="px-2 py-1.5">{chunk.estimatedGain}</td>
      <td className="px-2 py-1.5">{chunk.risk}</td>
      <td className="px-2 py-1.5">
        <Badge color={MODEL_COLOR[chunk.model]}>{chunk.model}</Badge>
      </td>
      <td className="px-2 py-1.5">{chunk.home}</td>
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
