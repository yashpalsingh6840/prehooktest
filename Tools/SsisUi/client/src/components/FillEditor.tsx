import { useEffect, useState } from "react";
import { useQueryClient } from "@tanstack/react-query";
import Editor from "@monaco-editor/react";
import {
  getFillContent,
  putFillContent,
  startRun,
  suggestFillPath,
  type GapSpec,
  type Workspace,
} from "../api/client";
import LoadingState from "./LoadingState";
import ErrorState from "./ErrorState";
import NavIcon from "./NavIcon";

// Tier-1 decisions (a Lookup join key, a secret acknowledgement) have no form here: the AI writes them
// through the Resolve step, so only file-based fills are edited on this page.
const FILE_BASED_KINDS: ReadonlySet<GapSpec["Kind"]> = new Set([
  "ScriptTask",
  "ScriptComponentColumn",
  "TestOracle",
  "LocalFileSourceData",
]);

export function gapHasFillMechanism(kind: GapSpec["Kind"]): boolean {
  return FILE_BASED_KINDS.has(kind);
}

function languageFor(kind: GapSpec["Kind"]): string {
  return kind === "LocalFileSourceData" ? "plaintext" : "csharp";
}

function todayIso(): string {
  return new Date().toISOString().slice(0, 10);
}

function fillHeader(gap: GapSpec, author: string): string {
  const parts = [`GapId=${gap.GapId}`, `Author=${author || "reviewer"}`, `Date=${todayIso()}`];
  if (gap.EvidenceSha256) parts.push(`EvidenceSha256=${gap.EvidenceSha256}`);
  return `// ssisx-fill: ${parts.join(" ")}\n`;
}

/** Every file-based fill (ScriptTask/ScriptComponentColumn/TestOracle/LocalFileSourceData) is consumed by `apply-fills`. */
function followUpStep(): { step: "apply-fills"; label: string } {
  return { step: "apply-fills", label: "Re-run Apply Fills to pick this up" };
}

export default function FillEditor({
  workspace,
  gap,
  onClose,
}: {
  workspace: Workspace;
  gap: GapSpec;
  onClose: () => void;
}) {
  const queryClient = useQueryClient();

  const [relPath, setRelPath] = useState<string>("");
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [saved, setSaved] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [triggering, setTriggering] = useState(false);
  const [triggered, setTriggered] = useState(false);

  // File-based editor state
  const [content, setContent] = useState("");
  const [author, setAuthor] = useState("");

  useEffect(() => {
    let cancelled = false;
    setLoading(true);
    setError(null);
    setSaved(false);
    setTriggered(false);

    (async () => {
      try {
        const { path: suggested } = await suggestFillPath(workspace.id, gap.GapId);
        if (cancelled) return;
        setRelPath(suggested);
        const existing = await getFillContent(workspace.id, suggested);
        if (cancelled) return;
        setContent(existing ?? (gap.Kind === "LocalFileSourceData" ? "" : fillHeader(gap, "")));
      } catch (e) {
        if (!cancelled) setError(e instanceof Error ? e.message : String(e));
      } finally {
        if (!cancelled) setLoading(false);
      }
    })();

    return () => {
      cancelled = true;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [workspace.id, gap.GapId]);

  async function handleSave() {
    setSaving(true);
    setError(null);
    try {
      await putFillContent(workspace.id, relPath, content);
      setSaved(true);
      queryClient.invalidateQueries({ queryKey: ["artifacts", workspace.id] });
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setSaving(false);
    }
  }

  async function handleTriggerFollowUp() {
    setTriggering(true);
    try {
      await startRun(workspace.id, followUpStep().step);
      setTriggered(true);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setTriggering(false);
    }
  }

  function insertHeader() {
    setContent((prev) => fillHeader(gap, author) + prev.replace(/^\/\/ ssisx-fill:.*\n/, ""));
  }

  if (!gapHasFillMechanism(gap.Kind)) {
    return (
      <div className="p-4">
        <p className="text-sm text-gray-500">
          This is a tool limitation ({gap.Kind}), not something a fill can close -- {gap.Reason}
        </p>
        <button className={btnSecondary} onClick={onClose}>
          Close
        </button>
      </div>
    );
  }

  return (
    <div className="p-4 pb-6">
      <div className="mb-3 flex items-baseline justify-between">
        <h4 className="m-0 text-base font-semibold">Fill: {gap.GapId}</h4>
        <button className={btnSecondary} onClick={onClose}>
          Close
        </button>
      </div>

      {loading && <LoadingState />}
      {error && <ErrorState error={error} />}

      {!loading && (
        <div>
          <div className="mb-2 flex items-center gap-2">
            <label className="text-xs text-gray-600">
              Path:{" "}
              <input
                className="w-[360px] rounded border border-gray-300 px-2 py-1 font-mono text-xs"
                value={relPath}
                onChange={(e) => setRelPath(e.target.value)}
                readOnly={gap.Kind === "LocalFileSourceData"}
              />
            </label>
            {gap.Kind !== "LocalFileSourceData" && (
              <>
                <input
                  className="w-[140px] rounded border border-gray-300 px-2 py-1 text-sm"
                  placeholder="Author"
                  value={author}
                  onChange={(e) => setAuthor(e.target.value)}
                />
                <button className={btnSecondary} onClick={insertHeader}>
                  Insert fill header
                </button>
              </>
            )}
          </div>
          <div className="overflow-hidden rounded border border-gray-300">
            <Editor
              height="420px"
              language={languageFor(gap.Kind)}
              value={content}
              onChange={(v) => setContent(v ?? "")}
              options={{ minimap: { enabled: false }, fontSize: 13 }}
            />
          </div>
          <div className="mt-2">
            <button className={btnPrimary} onClick={handleSave} disabled={saving || !relPath}>
              <span className="inline-flex items-center gap-1.5"><NavIcon name="save" className="h-3.5 w-3.5" />{saving ? "Saving..." : "Save fill"}</span>
            </button>
          </div>
        </div>
      )}

      {saved && (
        <div className="mt-4 rounded border border-green-200 bg-green-50 p-3">
          <p className="m-0 mb-2 text-sm text-green-800">
            Saved. {followUpStep().label}.
          </p>
          <button className={btnPrimary} onClick={handleTriggerFollowUp} disabled={triggering || triggered}>
            {triggered ? "Started" : triggering ? "Starting..." : `Run ${followUpStep().step}`}
          </button>
        </div>
      )}
    </div>
  );
}

const btnPrimary =
  "rounded bg-blue-600 px-3 py-1.5 text-sm font-medium text-white hover:bg-blue-700 disabled:cursor-not-allowed disabled:opacity-50";
const btnSecondary =
  "rounded border border-gray-300 px-3 py-1.5 text-sm hover:bg-gray-50 disabled:cursor-not-allowed disabled:opacity-50";
