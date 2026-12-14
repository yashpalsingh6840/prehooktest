import { useEffect, useState } from "react";
import { useMutation, useQuery } from "@tanstack/react-query";
import { getGeneratedFileContent, openFileInVsCode } from "../api/client";
import { languageFor } from "./FileBrowserPane";
import CodeBlock from "./CodeBlock";
import MarkdownView from "./MarkdownView";
import LoadingState from "./LoadingState";
import ErrorState from "./ErrorState";
import EmptyState from "./EmptyState";
import Select from "./Select";

export type GeneratedFilesTab = "files" | "tests";

const TAB_LABEL: Record<GeneratedFilesTab, string> = {
  files: "Files Written",
  tests: "Starter Tests",
};

/**
 * Full-screen viewer for one package's generated files. A toggle switches between the production files
 * and the starter tests, a dropdown picks the file, and the content fills the rest of the screen with its
 * own scroll, so a long file never pushes the controls out of view.
 */
export default function GeneratedFilesModal({
  workspaceId,
  packageName,
  productionFiles,
  testFiles,
  initialTab,
  onClose,
}: {
  workspaceId: string;
  packageName: string;
  productionFiles: string[];
  testFiles: string[];
  initialTab: GeneratedFilesTab;
  onClose: () => void;
}) {
  const [tab, setTab] = useState<GeneratedFilesTab>(initialTab);
  // Each tab remembers its own file, so flipping back and forth does not lose your place.
  const [picked, setPicked] = useState<Record<GeneratedFilesTab, string | null>>({ files: null, tests: null });

  const lists: Record<GeneratedFilesTab, string[]> = { files: productionFiles, tests: testFiles };
  const files = lists[tab];
  const active = picked[tab] && files.includes(picked[tab]!) ? picked[tab]! : files[0] ?? null;
  const index = active ? files.indexOf(active) : -1;

  function select(file: string) {
    setPicked((p) => ({ ...p, [tab]: file }));
  }

  useEffect(() => {
    function onKey(e: KeyboardEvent) {
      if (e.key === "Escape") onClose();
    }
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  const vscode = useMutation({ mutationFn: (relPath: string) => openFileInVsCode(workspaceId, relPath) });

  const content = useQuery({
    queryKey: ["artifacts", workspaceId, "generate-file", active],
    queryFn: () => getGeneratedFileContent(workspaceId, active!),
    enabled: !!active,
  });

  const stepBtn =
    "flex h-8 w-8 items-center justify-center rounded border border-gray-300 bg-white text-gray-700 hover:bg-gray-50 disabled:cursor-not-allowed disabled:opacity-40";

  return (
    <div
      className="fixed inset-0 z-50 bg-gray-900/40 p-3"
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) onClose();
      }}
    >
      <div
        role="dialog"
        aria-modal="true"
        aria-label={`Generated files for ${packageName}`}
        className="flex h-full w-full flex-col overflow-hidden rounded-lg bg-white shadow-xl"
      >
        <div className="flex shrink-0 items-center justify-between border-b border-gray-200 px-4 py-2.5">
          <h2 className="text-sm font-semibold text-gray-800">
            Generated files <span className="font-normal text-gray-500">- {packageName}</span>
          </h2>
          <button
            type="button"
            onClick={onClose}
            aria-label="Close"
            title="Close (Esc)"
            className="flex h-7 w-7 items-center justify-center rounded text-lg leading-none text-gray-500 hover:bg-gray-100 hover:text-gray-800"
          >
            ×
          </button>
        </div>

        <div className="flex shrink-0 flex-wrap items-center gap-3 border-b border-gray-200 bg-gray-50 px-4 py-2">
          <div role="tablist" className="inline-flex overflow-hidden rounded border border-gray-300 bg-white text-sm">
            {(["files", "tests"] as GeneratedFilesTab[]).map((t) => (
              <button
                key={t}
                role="tab"
                aria-selected={tab === t}
                onClick={() => setTab(t)}
                className={`px-3 py-1.5 ${
                  tab === t ? "bg-blue-600 font-medium text-white" : "text-gray-700 hover:bg-gray-50"
                }`}
              >
                {TAB_LABEL[t]} ({lists[t].length})
              </button>
            ))}
          </div>

          <button
            type="button"
            className={stepBtn}
            disabled={index <= 0}
            onClick={() => select(files[index - 1])}
            aria-label="Previous file"
            title="Previous file"
          >
            ‹
          </button>
          <Select
            value={active ?? ""}
            onChange={(e) => select(e.target.value)}
            disabled={files.length === 0}
            aria-label="File"
            className="min-w-0 flex-1 rounded border border-gray-300 bg-white px-2 py-1.5 font-mono text-xs"
          >
            {files.length === 0 && <option value="">(no files)</option>}
            {files.map((f) => (
              <option key={f} value={f}>
                {f}
              </option>
            ))}
          </Select>
          <button
            type="button"
            className={stepBtn}
            disabled={index < 0 || index >= files.length - 1}
            onClick={() => select(files[index + 1])}
            aria-label="Next file"
            title="Next file"
          >
            ›
          </button>
          {files.length > 0 && (
            <span className="text-xs text-gray-500">
              {index + 1} of {files.length}
            </span>
          )}

          <div className="ml-auto flex items-center gap-2">
            {vscode.isError && (
              <span className="text-xs text-red-700">
                {vscode.error instanceof Error ? vscode.error.message : String(vscode.error)}
              </span>
            )}
            {vscode.isSuccess && <span className="text-xs text-green-700">Opened in VS Code</span>}
            <button
              type="button"
              disabled={!active || vscode.isPending}
              onClick={() => active && vscode.mutate(active)}
              className="rounded border border-gray-300 bg-white px-3 py-1.5 text-sm text-gray-700 hover:bg-gray-50 disabled:cursor-not-allowed disabled:opacity-50"
            >
              Open in VS Code
            </button>
          </div>
        </div>

        {/* The one scroll area: the file content, both directions, while the header stays put. */}
        <div className="min-h-0 flex-1 overflow-auto p-4">
          {!active ? (
            <EmptyState
              message={
                tab === "tests"
                  ? "No starter tests were generated for this package (e.g. --skip-tests, or nothing wired)."
                  : "No files were written for this package."
              }
            />
          ) : content.isLoading ? (
            <LoadingState label="Loading file..." />
          ) : content.error ? (
            <ErrorState error={content.error} />
          ) : !content.data ? (
            <EmptyState message="Couldn't load this file." />
          ) : active.toLowerCase().endsWith(".md") ? (
            <MarkdownView markdown={content.data.content} />
          ) : (
            <CodeBlock className="" language={languageFor(active)}>
              {content.data.content}
            </CodeBlock>
          )}
        </div>
      </div>
    </div>
  );
}
