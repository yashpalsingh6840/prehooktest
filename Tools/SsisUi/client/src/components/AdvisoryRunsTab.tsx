import { useState, type FormEvent } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  getAdvisoryRun,
  listAdvisoryRuns,
  putAdvisoryRunUsage,
  type AdvisoryRunContextFile,
  type AdvisoryRunDetail,
  type AdvisoryRunSummary,
  type AdvisoryRunUsageInput,
} from "../api/client";
import ErrorState from "./ErrorState";
import LoadingState from "./LoadingState";

// The Runs tab: every AI Advisory prompt that was copied, with what it sent and
// what the AI reported back. Every figure says whether it is "estimated" (chars / 4)
// or "measured" (a tool or a person reported it). Nothing is invented.

function fmt(n: number): string {
  return n.toLocaleString();
}

function TokenFigure({ run }: { run: AdvisoryRunSummary }) {
  if (run.tokenBasis === "measured") {
    const parts: string[] = [];
    if (run.measuredInputTokens !== null) parts.push(`${fmt(run.measuredInputTokens)} in`);
    if (run.measuredOutputTokens !== null) parts.push(`${fmt(run.measuredOutputTokens)} out`);
    return (
      <span title={`Reported by ${run.tokenSource}`}>
        {parts.length > 0 ? parts.join(" / ") : "measured"}{" "}
        <span className="text-xs text-emerald-700">(measured)</span>
      </span>
    );
  }
  return (
    <span>
      {fmt(run.estPromptTokens)} <span className="text-xs text-amber-700">(estimated, prompt only)</span>
    </span>
  );
}

function toolTotals(run: AdvisoryRunSummary): string {
  const entries = Object.entries(run.ledger.tools);
  if (entries.length === 0) return "none reported";
  return entries.map(([t, n]) => `${t} ${fmt(n)}`).join(", ");
}

/** Hints for improving the advisory, computed from one run and the list of all runs. */
export function advisoryHints(detail: AdvisoryRunDetail, all: AdvisoryRunSummary[]) {
  const largest = [...detail.run.contextFiles].sort((a, b) => b.chars - a.chars).slice(0, 5);

  // A file read by two or more separate ledger entries (chunks or phases) is a candidate to pre-digest.
  const readBy = new Map<string, number>();
  for (const e of detail.ledger.entries) {
    const files = Array.isArray(e.filesRead) ? e.filesRead : [];
    const seen = new Set<string>();
    for (const f of files) {
      if (f && typeof f === "object" && typeof (f as { path?: unknown }).path === "string") {
        seen.add((f as { path: string }).path);
      }
    }
    for (const p of seen) readBy.set(p, (readBy.get(p) ?? 0) + 1);
  }
  const repeatedReads = [...readBy.entries()]
    .filter(([, n]) => n >= 2)
    .sort((a, b) => b[1] - a[1]);

  // Runs where nothing measured the tokens: the server cannot tell their real cost.
  const unmeasured = all.filter((r) => r.tokenBasis === "estimated");
  return { largest, repeatedReads, unmeasuredCount: unmeasured.length, totalRuns: all.length };
}

function ContextFilesTable({ files }: { files: AdvisoryRunContextFile[] }) {
  if (files.length === 0) return <p className="text-xs text-gray-500">No context files were recorded.</p>;
  return (
    <table className="min-w-full border-collapse text-left text-xs">
      <thead>
        <tr className="border-b border-gray-200 text-gray-500">
          <th className="px-2 py-1">File</th>
          <th className="px-2 py-1 text-right">Size (measured, chars)</th>
          <th className="px-2 py-1 text-right">Tokens (estimated)</th>
        </tr>
      </thead>
      <tbody>
        {files.map((f) => (
          <tr key={f.path} className="border-b border-gray-100">
            <td className="px-2 py-1 font-mono">{f.path}</td>
            <td className="px-2 py-1 text-right">{fmt(f.chars)}</td>
            <td className="px-2 py-1 text-right">{fmt(f.estTokens)}</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

function LedgerTimeline({ entries }: { entries: Record<string, unknown>[] }) {
  if (entries.length === 0) {
    return (
      <p className="text-xs text-gray-500">
        No ledger entries yet. The AI appends one line per phase or chunk to ledger.jsonl.
      </p>
    );
  }
  return (
    <ol className="flex flex-col gap-2">
      {entries.map((e, i) => {
        const files = Array.isArray(e.filesRead) ? e.filesRead.length : 0;
        const tools = e.toolsUsed && typeof e.toolsUsed === "object" ? Object.entries(e.toolsUsed as Record<string, unknown>) : [];
        const tokens = e.tokens && typeof e.tokens === "object" ? (e.tokens as { input?: unknown; output?: unknown }) : null;
        return (
          <li key={i} className="rounded border border-gray-200 bg-white px-3 py-2 text-xs">
            <div className="flex flex-wrap gap-x-3 gap-y-1">
              <span className="font-mono text-gray-500">{String(e.ts ?? "no time")}</span>
              <span>{String(e.phase ?? "?")}</span>
              <span>chunk {e.chunkId == null ? "(none)" : String(e.chunkId)}</span>
              <span className="font-semibold">{String(e.result ?? "no result")}</span>
            </div>
            <div className="mt-1 text-gray-600">
              Files read: {fmt(files)} (measured) · Tools:{" "}
              {tools.length === 0 ? "none reported" : tools.map(([t, n]) => `${t} ${String(n)}`).join(", ")} (reported)
            </div>
            <div className="text-gray-600">
              Tokens:{" "}
              {tokens && typeof tokens.input === "number" && typeof tokens.output === "number"
                ? `${fmt(tokens.input)} in / ${fmt(tokens.output)} out (measured, reported by the AI)`
                : "not reported (cannot measure)"}
            </div>
            {typeof e.notes === "string" && e.notes.length > 0 && <div className="mt-1 text-gray-500">{e.notes}</div>}
          </li>
        );
      })}
    </ol>
  );
}

function UsageForm({
  workspaceId,
  runId,
  current,
}: {
  workspaceId: string;
  runId: string;
  current: AdvisoryRunDetail["usage"];
}) {
  const queryClient = useQueryClient();
  const [values, setValues] = useState<Record<string, string>>({
    inputTokens: current?.inputTokens != null ? String(current.inputTokens) : "",
    outputTokens: current?.outputTokens != null ? String(current.outputTokens) : "",
    cacheReadTokens: current?.cacheReadTokens != null ? String(current.cacheReadTokens) : "",
    cacheWriteTokens: current?.cacheWriteTokens != null ? String(current.cacheWriteTokens) : "",
    premiumRequests: current?.premiumRequests != null ? String(current.premiumRequests) : "",
    notes: current?.notes ?? "",
  });
  const [formError, setFormError] = useState<string | null>(null);

  const save = useMutation({
    mutationFn: (input: AdvisoryRunUsageInput) => putAdvisoryRunUsage(workspaceId, runId, input),
    onSuccess: () => {
      setFormError(null);
      queryClient.invalidateQueries({ queryKey: ["advisory-runs", workspaceId] });
      queryClient.invalidateQueries({ queryKey: ["advisory-run", workspaceId, runId] });
    },
    onError: (e: unknown) => setFormError(e instanceof Error ? e.message : String(e)),
  });

  const numericFields = ["inputTokens", "outputTokens", "cacheReadTokens", "cacheWriteTokens", "premiumRequests"] as const;

  function submit(e: FormEvent) {
    e.preventDefault();
    const input: AdvisoryRunUsageInput = {};
    for (const k of numericFields) {
      const raw = values[k].trim();
      if (raw === "") {
        input[k] = null;
        continue;
      }
      const n = Number(raw);
      if (!Number.isFinite(n) || n < 0) {
        setFormError(`${k} must be a non-negative number, or left empty.`);
        return;
      }
      input[k] = n;
    }
    input.notes = values.notes.trim() === "" ? null : values.notes;
    save.mutate(input);
  }

  return (
    <form onSubmit={submit} className="flex flex-col gap-2 rounded border border-gray-200 bg-gray-50 p-3 text-xs">
      <div className="font-semibold text-gray-700">Enter usage by hand (saved as manual, not estimated)</div>
      <div className="grid grid-cols-2 gap-2 sm:grid-cols-3">
        {numericFields.map((k) => (
          <label key={k} className="flex flex-col gap-0.5">
            <span className="text-gray-600">{k}</span>
            <input
              inputMode="decimal"
              className="rounded border border-gray-300 px-2 py-1"
              value={values[k]}
              onChange={(e) => setValues({ ...values, [k]: e.target.value })}
            />
          </label>
        ))}
      </div>
      <label className="flex flex-col gap-0.5">
        <span className="text-gray-600">notes</span>
        <input
          className="rounded border border-gray-300 px-2 py-1"
          value={values.notes}
          onChange={(e) => setValues({ ...values, notes: e.target.value })}
        />
      </label>
      {formError && <ErrorState error={formError} />}
      <div>
        <button
          type="submit"
          disabled={save.isPending}
          className="cursor-pointer rounded border border-gray-300 bg-white px-3 py-1 font-medium text-gray-700 hover:bg-gray-100 disabled:opacity-50"
        >
          {save.isPending ? "Saving..." : "Save usage"}
        </button>
      </div>
    </form>
  );
}

function RunDetailPanel({
  workspaceId,
  summary,
  all,
}: {
  workspaceId: string;
  summary: AdvisoryRunSummary;
  all: AdvisoryRunSummary[];
}) {
  const detail = useQuery({
    queryKey: ["advisory-run", workspaceId, summary.runId],
    queryFn: () => getAdvisoryRun(workspaceId, summary.runId),
  });
  if (detail.isLoading) return <LoadingState />;
  if (detail.error) return <ErrorState error={detail.error} />;
  const d = detail.data;
  if (!d) return null;
  const hints = advisoryHints(d, all);

  return (
    <div className="flex flex-col gap-4 border-t border-gray-200 bg-gray-50/60 px-3 py-3">
      <details>
        <summary className="cursor-pointer font-semibold text-gray-700">
          Exact prompt ({fmt(d.run.promptChars)} chars, sha256 {d.run.promptSha256.slice(0, 12)}...)
        </summary>
        <pre className="mt-2 max-h-96 overflow-auto whitespace-pre-wrap rounded border border-gray-200 bg-white p-2 font-mono text-xs">
          {d.prompt}
        </pre>
      </details>

      <section>
        <h3 className="mb-1 text-xs font-semibold uppercase text-gray-500">Context files sent</h3>
        <ContextFilesTable files={d.run.contextFiles} />
      </section>

      <section>
        <h3 className="mb-1 text-xs font-semibold uppercase text-gray-500">Ledger (what the AI reported)</h3>
        {d.ledger.malformedLines > 0 && (
          <p className="mb-1 text-xs text-amber-700">{d.ledger.malformedLines} malformed ledger line(s) were skipped.</p>
        )}
        <LedgerTimeline entries={d.ledger.entries} />
      </section>

      <UsageForm workspaceId={workspaceId} runId={summary.runId} current={d.usage} />

      <section className="rounded border border-blue-200 bg-blue-50 p-3 text-xs text-gray-700">
        <h3 className="mb-1 font-semibold text-blue-800">Improve the advisory</h3>
        <ul className="flex list-disc flex-col gap-1 pl-4">
          <li>
            Largest context files sent (measured size):{" "}
            {hints.largest.length === 0
              ? "none"
              : hints.largest.map((f) => `${f.path} (${fmt(f.chars)} chars)`).join("; ")}
          </li>
          <li>
            Files read by two or more ledger entries:{" "}
            {hints.repeatedReads.length === 0
              ? "none"
              : hints.repeatedReads.map(([p, n]) => `${p} (${n}x)`).join("; ")}
          </li>
          <li>
            Runs whose tokens cannot be measured: {fmt(hints.unmeasuredCount)} of {fmt(hints.totalRuns)} (no tool or
            person reported tokens for them).
          </li>
        </ul>
      </section>
    </div>
  );
}

export default function AdvisoryRunsTab({ workspaceId }: { workspaceId: string }) {
  const [expanded, setExpanded] = useState<string | null>(null);
  const list = useQuery({
    queryKey: ["advisory-runs", workspaceId],
    queryFn: () => listAdvisoryRuns(workspaceId),
    refetchInterval: 5000,
  });

  if (list.isLoading) return <LoadingState />;
  if (list.error) return <ErrorState error={list.error} />;
  const runs = list.data?.runs ?? [];
  const skipped = list.data?.skippedRuns ?? 0;

  if (runs.length === 0) {
    return (
      <p className="text-sm text-gray-600">
        No runs yet. Press "Copy instructions for AI" on the Plan tab; each copy is recorded here.
        {skipped > 0 && ` (${skipped} run folder(s) had no readable run.json and were skipped.)`}
      </p>
    );
  }

  return (
    <div className="flex flex-col gap-3">
      {skipped > 0 && (
        <p className="text-xs text-amber-700">{skipped} run folder(s) had no readable run.json and were skipped.</p>
      )}
      <div className="overflow-x-auto">
        <table className="min-w-full border-collapse text-left text-xs">
          <thead>
            <tr className="border-b border-gray-200 text-gray-500">
              <th className="px-2 py-1">Time (UTC)</th>
              <th className="px-2 py-1">Phase</th>
              <th className="px-2 py-1">Assistant</th>
              <th className="px-2 py-1">Scope</th>
              <th className="px-2 py-1">Prompt tokens</th>
              <th className="px-2 py-1">Tokens used</th>
              <th className="px-2 py-1">Tools</th>
              <th className="px-2 py-1">Chunks ok / failed</th>
            </tr>
          </thead>
          <tbody>
            {runs.map((r) => {
              const open = expanded === r.runId;
              return (
                <RunRows
                  key={r.runId}
                  run={r}
                  open={open}
                  onToggle={() => setExpanded(open ? null : r.runId)}
                  workspaceId={workspaceId}
                  all={runs}
                />
              );
            })}
          </tbody>
        </table>
      </div>
    </div>
  );
}

function RunRows({
  run,
  open,
  onToggle,
  workspaceId,
  all,
}: {
  run: AdvisoryRunSummary;
  open: boolean;
  onToggle: () => void;
  workspaceId: string;
  all: AdvisoryRunSummary[];
}) {
  return (
    <>
      <tr
        className={`cursor-pointer border-b border-gray-100 hover:bg-gray-50 ${open ? "bg-blue-50/40" : ""}`}
        onClick={onToggle}
        aria-expanded={open}
      >
        <td className="px-2 py-1 font-mono">{run.createdAt.replace("T", " ").replace(/\.\d+Z$/, "Z")}</td>
        <td className="px-2 py-1">{run.phase}</td>
        <td className="px-2 py-1">{run.assistant}</td>
        <td className="px-2 py-1">{run.scope.package ?? "all packages"}</td>
        <td className="px-2 py-1"><TokenFigure run={run} /></td>
        <td className="px-2 py-1">
          {run.tokenBasis === "measured" ? "measured" : <span className="text-amber-700">estimated</span>}
        </td>
        <td className="px-2 py-1">{toolTotals(run)} <span className="text-xs text-gray-400">(reported)</span></td>
        <td className="px-2 py-1">
          {run.ledger.ok} / {run.ledger.failed}
          {run.ledger.entries === 0 && <span className="text-gray-400"> (no entries)</span>}
        </td>
      </tr>
      {open && (
        <tr>
          <td colSpan={8} className="p-0">
            <RunDetailPanel workspaceId={workspaceId} summary={run} all={all} />
          </td>
        </tr>
      )}
    </>
  );
}
