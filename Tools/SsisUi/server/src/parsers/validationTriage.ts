import fs from "node:fs";
import path from "node:path";
import { listValidatedPackages, readPackageValidation, type SummaryItem } from "./gateReports.js";
import { readGaps, type GapSpec } from "./gaps.js";

// Sorts the Validation tool's "human needs review" items so a reviewer sees genuinely new
// misses first. Reads the validator's output and the generator's gaps.json; writes nothing
// back to the validator (its independence rule is about what IT reads, not what reads it).
//
//   known      -- the generator already reported this: either the validator found the component
//                 absent (LeftOnly) and a generator gap names that component, or a rule ties the
//                 finding to a specific generator gap (e.g. GETDATE -> the ".GetDate" advisory).
//   byDesign   -- a construct the generator folds into another one on purpose (a Sort inside the
//                 Merge Join reader, ...). From a reviewed rules list, never inferred.
//   unreviewed -- Tier 1 could not decide and no Tier 2 (AI) verdict exists yet.
//   new        -- everything else. This is what a human should look at first.

export type TriageCategory = "new" | "known" | "byDesign" | "unreviewed";

export type TriageRule = {
  id: string;
  /** SSIS componentClassId, e.g. "Microsoft.Sort". Omit to match any class. */
  componentClassId?: string;
  /** Tier 1 verdicts this rule applies to. Omit for any. */
  tier1Verdicts?: string[];
  /** Tier 2 verdicts this rule applies to; null means "no AI verdict". Omit for any. */
  tier2Verdicts?: (string | null)[];
  /** Case-insensitive text that must appear in the Tier 2 rationale. */
  rationaleContains?: string;
  /** When set, the finding is "known" only if a gaps.json gap for the package has a Location
   * ending with this suffix; that gap is linked. Without it the rule means "byDesign". */
  gapLocationSuffix?: string;
  reason: string;
};

/** Reviewed by-design folds and known-gap links. Override per workspace with
 * `<out>/validation-triage-rules.json` (same shape; replaces this list). */
export const DEFAULT_TRIAGE_RULES: TriageRule[] = [
  {
    id: "sort-folded-into-merge",
    componentClassId: "Microsoft.Sort",
    tier1Verdicts: ["LeftOnly"],
    tier2Verdicts: [null, "AiConfirmedGap"],
    reason: "No separate sort step: the Merge / Merge Join reader that consumes it sorts its inputs in memory.",
  },
  {
    id: "merge-folded",
    componentClassId: "Microsoft.Merge",
    tier1Verdicts: ["LeftOnly"],
    tier2Verdicts: [null, "AiConfirmedGap"],
    reason: "Merge of two sorted branches is generated as both branches writing to the one shared destination.",
  },
  {
    id: "unionall-folded",
    componentClassId: "Microsoft.UnionAll",
    tier1Verdicts: ["LeftOnly"],
    tier2Verdicts: [null, "AiConfirmedGap"],
    reason: "Union All re-merge is generated as each branch writing to the one shared destination.",
  },
  {
    id: "multicast-fanout",
    componentClassId: "Microsoft.Multicast",
    tier1Verdicts: ["Unverifiable", "LeftOnly"],
    tier2Verdicts: [null, "AiConfirmedGap"],
    reason: "Multicast has no per-row logic; each live branch is generated as its own flow.",
  },
  {
    id: "getdate-timezone",
    rationaleContains: "GETDATE",
    gapLocationSuffix: ".GetDate",
    reason: "Generator advisory: GETDATE() becomes the load timestamp; set Package:TimeZoneId to match server-local time.",
  },
];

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
  /** The gate's own explanation of why it could not decide / what differs. */
  tier1Detail: string | null;
  category: TriageCategory;
  categoryReason: string;
  ruleId: string | null;
  relatedGaps: { gapId: string; location: string; reason: string }[];
  /** Null until someone records a decision. */
  status?: TriageStatus | null;
};

export type TriageStatusValue = "open" | "fixed" | "accepted";

/** A reviewer's decision on one finding, kept in `<out>/validation-triage-status.json` so it
 * survives regeneration and re-validation. `signature` records what the finding looked like when
 * the decision was made; if the validator later reports something different the decision is
 * shown as stale (needs a second look) rather than silently carried over. */
export type TriageStatusEntry = {
  status: TriageStatusValue;
  note: string;
  signature: string;
  updatedAt: string;
  /** Who recorded it (the name entered in the app). Absent on entries from before names were recorded. */
  by?: string;
};

export type TriageStatus = TriageStatusEntry & { stale: boolean };

export type ValidationTriage = {
  packages: string[];
  counts: Record<TriageCategory, number>;
  countsByPackage: Record<string, Record<TriageCategory, number>>;
  /** Findings with a current accepted decision (not included in `counts`). A "fixed" mark does not count. */
  decided: number;
  items: TriageItem[];
  rulesSource: "default" | "workspace";
};

const CATEGORY_ORDER: TriageCategory[] = ["new", "unreviewed", "known", "byDesign"];

function zero(): Record<TriageCategory, number> {
  return { new: 0, known: 0, byDesign: 0, unreviewed: 0 };
}

export function loadTriageRules(outputPath: string): { rules: TriageRule[]; source: "default" | "workspace" } {
  const file = path.join(outputPath, "validation-triage-rules.json");
  try {
    const parsed = JSON.parse(fs.readFileSync(file, "utf8"));
    if (Array.isArray(parsed)) return { rules: parsed as TriageRule[], source: "workspace" };
  } catch {
    // absent or unreadable -> defaults
  }
  return { rules: DEFAULT_TRIAGE_RULES, source: "default" };
}

/** Component name -> componentClassId, walked generically out of an extract spec.json. */
export function componentClassIds(spec: unknown): Map<string, string> {
  const map = new Map<string, string>();
  const walk = (node: unknown) => {
    if (Array.isArray(node)) {
      node.forEach(walk);
      return;
    }
    if (node && typeof node === "object") {
      const o = node as Record<string, unknown>;
      const cls = o.ComponentClassId;
      const name = o.Name ?? o.ObjectName;
      if (typeof cls === "string" && typeof name === "string" && !map.has(name)) map.set(name, cls);
      Object.values(o).forEach(walk);
    }
  };
  walk(spec);
  return map;
}

function readSpecClassIds(outputPath: string, pkg: string): Map<string, string> {
  try {
    return componentClassIds(
      JSON.parse(fs.readFileSync(path.join(outputPath, "extract", "packages", `${pkg}.spec.json`), "utf8")),
    );
  } catch {
    return new Map();
  }
}

function mentions(text: string | null | undefined, name: string): boolean {
  if (!text) return false;
  const esc = name.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
  return new RegExp(`(^|[^A-Za-z0-9_])${esc}([^A-Za-z0-9_]|$)`).test(text);
}

// A gap only counts as "the generator reported this omission" when its text says so.
const OMISSION_WORDING = /not (be )?(reproduced|generated|supported|translated|wired)|discard|\bskip(s|ped)?\b|omitted/i;

/** True when the gap reports THIS component as not reproduced: it is named by the gap's
 * Location/EvidenceRefId, or it is the last quoted name before the omission wording (a gap
 * reason often names several components, e.g. "Lookup 'L' output ... via RowCount 'R' ... not
 * reproduced" is about R, not L). */
export function isOmissionSubject(g: GapSpec, name: string): boolean {
  const m = OMISSION_WORDING.exec(g.Reason);
  if (!m) return false;
  if (mentions(g.Location, name) || mentions(g.EvidenceRefId, name)) return true;
  const quoted = [...g.Reason.slice(0, m.index).matchAll(/'([^']+)'/g)].map((q) => q[1]);
  return quoted.length > 0 && quoted[quoted.length - 1] === name;
}

// Gap kinds that are about missing tests/data, not about missing behaviour -- never "known" evidence.
const NON_BEHAVIOUR_KINDS = new Set(["TestOracle", "LocalFileSourceData"]);

type Merged = Omit<TriageItem, "category" | "categoryReason" | "ruleId" | "relatedGaps">;

/** One entry per package+component: the validator repeats a component under Gate 2 and Gate 3. */
export function mergeItems(pkg: string, items: SummaryItem[], classIds: Map<string, string>): Merged[] {
  const byName = new Map<string, Merged>();
  for (const it of items) {
    const name = it.objectName ?? "(unnamed)";
    let m = byName.get(name);
    if (!m) {
      m = {
        key: `${pkg}|${name}`,
        package: pkg,
        objectName: name,
        componentClassId: classIds.get(name) ?? null,
        gates: [],
        scopes: [],
        tier1Verdict: it.tier1Verdict ?? null,
        tier2Verdict: it.tier2Verdict ?? null,
        tier2Rationale: it.tier2Rationale ?? null,
        tier1Detail: it.detail ?? it.reason ?? null,
      };
      byName.set(name, m);
    }
    const gate = String(it.gate);
    if (!m.gates.includes(gate)) m.gates.push(gate);
    if (it.scope && !m.scopes.includes(it.scope)) m.scopes.push(it.scope);
    if (!m.tier2Verdict && it.tier2Verdict) {
      m.tier2Verdict = it.tier2Verdict;
      m.tier2Rationale = it.tier2Rationale ?? null;
    }
    if (!m.tier1Verdict && it.tier1Verdict) m.tier1Verdict = it.tier1Verdict;
  }
  return [...byName.values()];
}

function ruleMatches(rule: TriageRule, m: Merged): boolean {
  if (rule.componentClassId && rule.componentClassId !== m.componentClassId) return false;
  if (rule.tier1Verdicts && !rule.tier1Verdicts.includes(m.tier1Verdict ?? "")) return false;
  if (rule.tier2Verdicts && !rule.tier2Verdicts.includes(m.tier2Verdict ?? null)) return false;
  if (rule.rationaleContains && !(m.tier2Rationale ?? "").toUpperCase().includes(rule.rationaleContains.toUpperCase()))
    return false;
  return true;
}

export function classify(m: Merged, gaps: GapSpec[], rules: TriageRule[], aiReviewRan = false): TriageItem {
  const pkgGaps = gaps.filter((g) => g.Package === m.package && !NON_BEHAVIOUR_KINDS.has(g.Kind));
  const related = pkgGaps.filter(
    (g) => mentions(g.Location, m.objectName) || mentions(g.EvidenceRefId, m.objectName) || mentions(g.Reason, m.objectName),
  );
  const toRef = (g: GapSpec) => ({ gapId: g.GapId, location: g.Location, reason: g.Reason });
  const done = (category: TriageCategory, categoryReason: string, ruleId: string | null, linked: GapSpec[]): TriageItem => ({
    ...m,
    category,
    categoryReason,
    ruleId,
    relatedGaps: linked.map(toRef),
  });

  // Rules that tie a finding to a specific generator gap.
  for (const rule of rules.filter((r) => r.gapLocationSuffix)) {
    if (!ruleMatches(rule, m)) continue;
    const linked = pkgGaps.filter((g) => g.Location.endsWith(rule.gapLocationSuffix!));
    if (linked.length > 0) return done("known", rule.reason, rule.id, [...linked, ...related.filter((g) => !linked.includes(g))]);
  }
  // The validator found it absent and a generator gap names it AND says it is not reproduced.
  const omissions = related.filter((g) => isOmissionSubject(g, m.objectName));
  if (m.tier1Verdict === "LeftOnly" && omissions.length > 0)
    return done("known", "The generator reported this component as not reproduced (see linked gap).", null, [
      ...omissions,
      ...related.filter((g) => !omissions.includes(g)),
    ]);

  for (const rule of rules.filter((r) => !r.gapLocationSuffix)) {
    if (ruleMatches(rule, m)) return done("byDesign", rule.reason, rule.id, related);
  }
  // "Unreviewed" means the AI review has not run for this package yet. Once it has, a component it wrote
  // no verdict for (it only examines logic: scripts, SQL tasks, data flows; never plain sources,
  // destinations or converters) will never get one, so waiting for a review would block forever.
  if (!m.tier2Verdict && (m.tier1Verdict === "Unverifiable" || !m.tier1Verdict) && !aiReviewRan)
    return done("unreviewed", "Tier 1 could not decide and there is no AI (Tier 2) verdict yet.", null, related);
  return done(
    "new",
    `Not explained by a generator gap or a by-design rule (${m.tier2Verdict ?? `Tier 1 ${m.tier1Verdict}`}).`,
    null,
    related,
  );
}

const SETTLED = new Set(["Match", "NormalizedMatch"]);

/** The items a human must look at for one package: final-summary's humanNeedsReview when the
 * final summary has been produced; otherwise every gate finding that is not a match, with any
 * ai-review.json verdict attached -- so triage works before the AI review / final summary ran. */
export function needsReviewItems(outputPath: string, pkg: string): SummaryItem[] {
  const v = readPackageValidation(outputPath, pkg);
  if (v.finalSummary) return v.finalSummary.humanNeedsReview ?? [];
  const reviews = Array.isArray(v.aiReview) ? (v.aiReview as Record<string, unknown>[]) : [];
  const review = (name: string) => reviews.find((r) => r.component === name);
  const out: SummaryItem[] = [];
  for (const g of ["1", "2", "3"] as const) {
    for (const f of v.gates[g]?.findings ?? []) {
      if (!f.verdict || SETTLED.has(f.verdict)) continue;
      const r = f.objectName ? review(f.objectName) : undefined;
      const t2 = typeof r?.verdict === "string" ? r.verdict : null;
      if (t2 === "AiConfirmedMatch") continue; // AI-verified, not for human review
      out.push({
        gate: `Gate${g}`,
        scope: f.scope,
        objectName: f.objectName,
        tier1Verdict: f.verdict,
        tier2Verdict: t2,
        tier2Rationale: typeof r?.rationale === "string" ? r.rationale : null,
        detail: typeof f.detail === "string" ? f.detail : undefined,
      });
    }
  }
  return out;
}

export function buildValidationTriage(outputPath: string, genOutPath: string): ValidationTriage {
  const { rules, source } = loadTriageRules(outputPath);
  const { gaps } = readGaps(genOutPath);
  const packages = listValidatedPackages(outputPath);
  const items: TriageItem[] = [];
  for (const pkg of packages) {
    const merged = mergeItems(pkg, needsReviewItems(outputPath, pkg), readSpecClassIds(outputPath, pkg));
    const rv = readPackageValidation(outputPath, pkg).aiReview;
    const aiReviewRan = Array.isArray(rv) && rv.length > 0;
    items.push(...merged.map((m) => classify(m, gaps, rules, aiReviewRan)));
  }
  const statuses = readTriageStatuses(outputPath);
  for (const it of items) {
    const s = statuses[it.key];
    it.status = s ? { ...s, stale: s.signature !== triageSignature(it) } : null;
  }
  items.sort(
    (a, b) =>
      CATEGORY_ORDER.indexOf(a.category) - CATEGORY_ORDER.indexOf(b.category) ||
      a.package.localeCompare(b.package) ||
      a.objectName.localeCompare(b.objectName),
  );
  // Counts are what is still outstanding: a current (not stale) accepted decision is
  // counted under `decided` instead of its category.
  const counts = zero();
  const countsByPackage: Record<string, Record<TriageCategory, number>> = {};
  let decided = 0;
  for (const it of items) {
    if (isDecided(it)) {
      decided++;
      continue;
    }
    counts[it.category]++;
    (countsByPackage[it.package] ??= zero())[it.category]++;
  }
  return { packages, counts, countsByPackage, decided, items, rulesSource: source };
}

/**
 * Writes `<gen>/validation-triage.json`: the still-outstanding triage items (not by-design, not
 * decided), so `ssisx advisory-pack` can put them in each package's AI Advisory context. Best
 * effort: a workspace with no validation yet writes an empty list.
 */
export function writeValidationTriageSnapshot(outputPath: string, genOutPath: string): void {
  try {
    if (!fs.existsSync(genOutPath)) return; // nothing generated yet: no advisory context to feed
    const t = buildValidationTriage(outputPath, genOutPath);
    const items = t.items
      .filter((i) => i.category !== "byDesign" && !isDecided(i))
      .map((i) => ({
        package: i.package,
        component: i.objectName,
        category: i.category,
        reason: i.categoryReason,
        tier1Verdict: i.tier1Verdict,
        tier2Verdict: i.tier2Verdict,
      }));
    fs.writeFileSync(path.join(genOutPath, "validation-triage.json"), JSON.stringify({ items }, null, 2), "utf8");
  } catch {
    /* advisory context just omits the section */
  }
}

/**
 * Only a current "accepted" decision (which carries a written reason) takes a finding off the to-do
 * list. "Fixed" is a note that someone believes the cause was corrected; the finding stays counted until
 * a re-validation stops reporting it. Otherwise a fix that did nothing would hide a real difference.
 */
export function isDecided(it: TriageItem): boolean {
  return !!it.status && !it.status.stale && it.status.status === "accepted";
}

const STATUS_FILE = "validation-triage-status.json";

/** What a decision was made against. A change in any of these means the finding moved. */
export function triageSignature(it: Pick<TriageItem, "tier1Verdict" | "tier2Verdict" | "category">): string {
  return `${it.tier1Verdict ?? ""}|${it.tier2Verdict ?? ""}|${it.category}`;
}

export function readTriageStatuses(outputPath: string): Record<string, TriageStatusEntry> {
  try {
    const parsed = JSON.parse(fs.readFileSync(path.join(outputPath, STATUS_FILE), "utf8"));
    return parsed && typeof parsed === "object" && !Array.isArray(parsed) ? parsed : {};
  } catch {
    return {};
  }
}

/** Records a decision for one finding (by its `key`), stamped with the finding's current
 * signature. Returns false when no current finding has that key. */
export function setTriageStatus(
  outputPath: string,
  genOutPath: string,
  key: string,
  status: TriageStatusValue,
  note: string,
  by?: string,
): boolean {
  const item = buildValidationTriage(outputPath, genOutPath).items.find((i) => i.key === key);
  if (!item) return false;
  const all = readTriageStatuses(outputPath);
  all[key] = { status, note, signature: triageSignature(item), updatedAt: new Date().toISOString(), ...(by ? { by } : {}) };
  fs.writeFileSync(path.join(outputPath, STATUS_FILE), JSON.stringify(all, null, 2));
  return true;
}
