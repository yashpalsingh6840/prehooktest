import { Fragment, useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  getValidationTriage,
  setValidationTriageStatus,
  type TriageStatusValue,
  type TriageCategory,
  type TriageItem,
  type Workspace,
} from "../api/client";
import EmptyState from "./EmptyState";
import LoadingState from "./LoadingState";
import ErrorState from "./ErrorState";
import Select from "./Select";

type Filter = TriageCategory | "all" | "decided";

/** Only a current (not stale) accepted decision takes a finding off the to-do list; "fixed" is a note. */
function isDecided(i: TriageItem): boolean {
  return !!i.status && !i.status.stale && i.status.status === "accepted";
}

const CATEGORIES: { key: TriageCategory; label: string; pill: string; button: string }[] = [
  { key: "new", label: "New", pill: "bg-red-100 text-red-800", button: "bg-red-50 text-red-800" },
  { key: "unreviewed", label: "Unreviewed", pill: "bg-amber-100 text-amber-800", button: "bg-amber-50 text-amber-800" },
  { key: "known", label: "Known", pill: "bg-blue-100 text-blue-800", button: "bg-blue-50 text-blue-800" },
  { key: "byDesign", label: "By design", pill: "bg-gray-200 text-gray-700", button: "bg-gray-100 text-gray-700" },
];

const CATEGORY_BY_KEY = Object.fromEntries(CATEGORIES.map((c) => [c.key, c])) as Record<
  TriageCategory,
  (typeof CATEGORIES)[number]
>;

function shortClassId(id: string | null): string | null {
  return id ? id.replace(/^Microsoft\./, "") : null;
}

export default function ValidationTriageTab({ workspace }: { workspace: Workspace }) {
  const { data, isLoading, error } = useQuery({
    queryKey: ["validation-triage", workspace.id],
    queryFn: () => getValidationTriage(workspace.id),
  });
  // null = not chosen yet; the default is derived from the counts once they load.
  const [chosen, setChosen] = useState<Filter | null>(null);
  const [pkg, setPkg] = useState("");
  const [expanded, setExpanded] = useState<Set<string>>(() => new Set());

  if (isLoading) return <LoadingState label="Loading triage..." />;
  if (error) return <ErrorState error={error} />;
  if (!data || data.items.length === 0) {
    return (
      <div>
        <Intro />
        <EmptyState message="No validation findings to triage." />
        <Footer rulesSource={data?.rulesSource ?? "default"} />
      </div>
    );
  }

  const filter: Filter = chosen ?? (data.counts.new > 0 ? "new" : "all");
  const shown = data.items.filter(
    (i) =>
      (filter === "all" ||
        (filter === "decided" ? isDecided(i) : !isDecided(i) && i.category === filter)) &&
      (pkg === "" || i.package === pkg),
  );

  function toggle(key: string) {
    setExpanded((prev) => {
      const next = new Set(prev);
      if (next.has(key)) next.delete(key);
      else next.add(key);
      return next;
    });
  }

  return (
    <div>
      <Intro />

      <div className="mb-3 flex flex-wrap items-center gap-2 text-sm">
        <FilterButton
          label="All"
          count={data.items.length}
          selected={filter === "all"}
          className="bg-white text-gray-800"
          onClick={() => setChosen("all")}
        />
        {CATEGORIES.map((c) => (
          <FilterButton
            key={c.key}
            label={c.label}
            count={data.counts[c.key]}
            selected={filter === c.key}
            className={c.button}
            onClick={() => setChosen(c.key)}
          />
        ))}
        <FilterButton
          label="Decided"
          count={data.decided}
          selected={filter === "decided"}
          className="bg-green-50 text-green-800"
          onClick={() => setChosen("decided")}
        />
        <Select
          value={pkg}
          onChange={(e) => setPkg(e.target.value)}
          className="ml-auto rounded border border-gray-300 bg-white px-2 py-1 text-sm"
          aria-label="Package"
        >
          <option value="">All packages</option>
          {data.packages.map((p) => (
            <option key={p} value={p}>
              {p}
            </option>
          ))}
        </Select>
      </div>

      {shown.length === 0 ? (
        <EmptyState message="No findings in this category for this package." />
      ) : (
        <div className="overflow-x-auto rounded-lg border border-gray-200 bg-white shadow-sm">
          <table className="min-w-full text-left text-sm">
            <thead className="bg-gray-50 text-xs uppercase tracking-wide text-gray-500">
              <tr>
                <th className="px-3 py-2">Package</th>
                <th className="px-3 py-2">Component</th>
                <th className="px-3 py-2">Category</th>
                <th className="px-3 py-2">Tier 1</th>
                <th className="px-3 py-2">AI verdict</th>
                <th className="px-3 py-2">Why</th>
                <th className="px-3 py-2">Related gaps</th>
                <th className="px-3 py-2">Status</th>
              </tr>
            </thead>
            <tbody>
              {shown.map((item) => (
                <Fragment key={item.key}>
                  <TriageRow item={item} open={expanded.has(item.key)} onToggle={() => toggle(item.key)} />
                  {expanded.has(item.key) && <DetailRow item={item} workspaceId={workspace.id} />}
                </Fragment>
              ))}
            </tbody>
          </table>
        </div>
      )}

      <Footer rulesSource={data.rulesSource} />
    </div>
  );
}

function Intro() {
  return (
    <p className="mb-3 text-sm text-gray-500">
      Findings that need a person, sorted: New first (not explained by the generator or a by-design rule), then
      Unreviewed (no AI verdict yet), Known (the generator already reported it) and By design (folded into another
      construct on purpose).
    </p>
  );
}

function Footer({ rulesSource }: { rulesSource: "default" | "workspace" }) {
  return (
    <p className="mt-3 text-xs text-gray-500">
      {rulesSource === "workspace"
        ? "By-design rules: from validation-triage-rules.json in the output folder."
        : "By-design rules: built-in defaults (override with validation-triage-rules.json in the output folder)."}
    </p>
  );
}

function FilterButton({
  label,
  count,
  selected,
  className,
  onClick,
}: {
  label: string;
  count: number;
  selected: boolean;
  className: string;
  onClick: () => void;
}) {
  return (
    <button
      type="button"
      onClick={onClick}
      aria-pressed={selected}
      className={`cursor-pointer rounded px-2.5 py-1 font-medium ${className} ${
        selected ? "ring-2 ring-blue-500 ring-offset-1" : "border border-transparent hover:border-gray-300"
      }`}
    >
      {label} <span className="font-normal opacity-75">({count})</span>
    </button>
  );
}

function TriageRow({ item, open, onToggle }: { item: TriageItem; open: boolean; onToggle: () => void }) {
  const cat = CATEGORY_BY_KEY[item.category];
  const classId = shortClassId(item.componentClassId);
  return (
    <tr
      onClick={onToggle}
      className={`cursor-pointer border-t border-gray-100 align-top hover:bg-gray-50 ${open ? "bg-gray-50" : ""}`}
    >
      <td className="px-3 py-2 text-xs text-gray-700">{item.package}</td>
      <td className="px-3 py-2">
        <div className="font-medium">{item.objectName}</div>
        {classId && <div className="text-[11px] text-gray-400">{classId}</div>}
      </td>
      <td className="px-3 py-2">
        <span className={`inline-block rounded px-1.5 py-0.5 text-[11px] font-medium ${cat.pill}`}>{cat.label}</span>
      </td>
      <td className="px-3 py-2 text-xs text-gray-700">{item.tier1Verdict ?? "—"}</td>
      <td className="px-3 py-2 text-xs text-gray-700">{item.tier2Verdict ?? "—"}</td>
      <td className="px-3 py-2 text-xs text-gray-600">{item.categoryReason}</td>
      <td className="px-3 py-2 text-xs text-gray-600">
        {item.relatedGaps.map((g) => (
          <div key={g.gapId} title={g.reason}>
            {g.location}
          </div>
        ))}
      </td>
      <td className="px-3 py-2">
        <StatusPill item={item} />
      </td>
    </tr>
  );
}

function StatusPill({ item }: { item: TriageItem }) {
  const s = item.status;
  if (!s || s.status === "open") return <span className="text-xs text-gray-400">Open</span>;
  if (s.stale)
    return (
      <span
        className="inline-block rounded bg-orange-100 px-1.5 py-0.5 text-[11px] font-medium text-orange-800"
        title="The finding changed since this decision was made -- look again."
      >
        {s.status === "fixed" ? "Fixed" : "Accepted"} (stale)
      </span>
    );
  if (s.status === "fixed")
    return (
      <span
        className="inline-block rounded bg-amber-100 px-1.5 py-0.5 text-[11px] font-medium text-amber-800"
        title={(s.note ? `${s.note}

` : "") + "Marked fixed, but the finding stays open until a re-validation stops reporting it."}
      >
        Marked fixed - re-validate
      </span>
    );
  return (
    <span
      className="inline-block rounded bg-green-100 px-1.5 py-0.5 text-[11px] font-medium text-green-800"
      title={s.note || undefined}
    >
      Accepted
    </span>
  );
}

/** Record a decision. "Fixed" = a note that the emitter or fill was corrected; the finding stays open until
 * Validation stops reporting it. "Accepted" = a real, intended difference, which needs a written reason. */
function StatusEditor({ item, workspaceId }: { item: TriageItem; workspaceId: string }) {
  const queryClient = useQueryClient();
  const [note, setNote] = useState(item.status?.note ?? "");
  const mutation = useMutation({
    mutationFn: (status: TriageStatusValue) => setValidationTriageStatus(workspaceId, { key: item.key, status, note }),
    onSuccess: (data) => queryClient.setQueryData(["validation-triage", workspaceId], data),
  });
  const s = item.status;
  return (
    <div className="mt-2 border-t border-gray-200 pt-2" onClick={(e) => e.stopPropagation()}>
      {s && s.status !== "open" && (
        <p className="mb-1 text-gray-500">
          Marked {s.status} on {new Date(s.updatedAt).toLocaleString()}
          {s.stale ? " -- the finding has changed since then." : "."}
        </p>
      )}
      <textarea
        value={note}
        onChange={(e) => setNote(e.target.value)}
        rows={2}
        placeholder="Note: what was fixed (emitter / fill / decision), or why the difference is accepted"
        className="mb-2 w-full max-w-2xl rounded border border-gray-300 px-2 py-1 text-xs"
      />
      <div className="flex flex-wrap items-center gap-2">
        <button
          type="button"
          disabled={mutation.isPending}
          onClick={() => mutation.mutate("fixed")}
          className="cursor-pointer rounded border border-gray-300 bg-white px-2 py-1 font-medium hover:bg-gray-50 disabled:opacity-50"
          title="Leave a note that the generator or fill was corrected. The finding stays open until Validation no longer reports it."
        >
          Note as fixed
        </button>
        <button
          type="button"
          disabled={mutation.isPending || note.trim() === ""}
          onClick={() => mutation.mutate("accepted")}
          className="cursor-pointer rounded border border-gray-300 bg-white px-2 py-1 font-medium hover:bg-gray-50 disabled:opacity-50"
          title={note.trim() === "" ? "Write why the difference is acceptable first" : "Accept this as an intended difference"}
        >
          Accept difference
        </button>
        {s && s.status !== "open" && (
          <button
            type="button"
            disabled={mutation.isPending}
            onClick={() => mutation.mutate("open")}
            className="cursor-pointer rounded border border-gray-300 bg-white px-2 py-1 font-medium hover:bg-gray-50 disabled:opacity-50"
          >
            Reopen
          </button>
        )}
        {mutation.error && <span className="text-red-700">{(mutation.error as Error).message}</span>}
      </div>
    </div>
  );
}

function DetailRow({ item, workspaceId }: { item: TriageItem; workspaceId: string }) {
  return (
    <tr className="bg-gray-50">
      <td colSpan={8} className="px-3 pb-3 pt-1 text-xs text-gray-700">
        {item.tier2Rationale && (
          <p className="mb-2 whitespace-pre-wrap text-teal-800">AI: {item.tier2Rationale}</p>
        )}
        {item.relatedGaps.map((g) => (
          <p key={g.gapId} className="mb-1 whitespace-pre-wrap">
            <span className="font-mono text-gray-500">{g.location}</span> -- {g.reason}
          </p>
        ))}
        {!item.tier2Rationale && item.relatedGaps.length === 0 && (
          <p className="text-gray-400">No further detail.</p>
        )}
        <StatusEditor item={item} workspaceId={workspaceId} />
      </td>
    </tr>
  );
}
