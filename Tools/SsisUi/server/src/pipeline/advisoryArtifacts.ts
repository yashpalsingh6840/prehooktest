import fs from "node:fs";
import path from "node:path";

// Everything the AI Advisory flow writes under <outputPath>/gen, described so a
// user can see what each file is for. The purpose table is the single source of
// truth for the Advisory page's file list; keep the sentences plain English.

export type ArtifactWriter =
  | "ssisx advisory-pack"
  | "AI review"
  | "AI implement"
  | "bench step"
  | "advisory copy"
  | "AI run log"
  | "Runs tab";

export type AdvisoryFileEntry = {
  /** Relative to gen\ (forward slashes, as shown in the UI). */
  path: string;
  purpose: string;
  writtenBy: ArtifactWriter;
  exists: boolean;
  sizeBytes: number | null;
  modifiedAt: string | null;
};

type FixedArtifact = { path: string; purpose: string; writtenBy: ArtifactWriter };

/** Fixed artifacts, in the order the advisory flow produces them. */
export const ADVISORY_ARTIFACTS: readonly FixedArtifact[] = [
  {
    path: "advisory/findings.json",
    purpose:
      "Anti-pattern scan hits across every package, plus an inputHash that identifies the exact input the scan saw; the plan is checked against it to detect staleness.",
    writtenBy: "ssisx advisory-pack",
  },
  {
    path: "advisory/context/PORTFOLIO.md",
    purpose: "Portfolio-wide overview the AI reads first, before any single package.",
    writtenBy: "ssisx advisory-pack",
  },
  {
    path: "advisory/advisory-pack.log",
    purpose: "Log of the advisory-pack step: which packages were scanned and what was written.",
    writtenBy: "ssisx advisory-pack",
  },
  {
    path: "advisory/coverage.json",
    purpose:
      "Per-package own generated-code test coverage against the 80% target, with the least-covered methods; the Tests focus and the Coverage section read it.",
    writtenBy: "ssisx advisory-pack",
  },
  {
    path: "advisory/PLAN.md",
    purpose:
      "Human-readable improvement plan, ordered by value and risk, explaining each proposed chunk and why.",
    writtenBy: "AI review",
  },
  {
    path: "advisory/plan.json",
    purpose:
      "Machine plan the UI renders: each chunk with its status (pending, approved, applied, failed, skipped). The AI review writes it; AI implement updates each chunk's status.",
    writtenBy: "AI review",
  },
  {
    path: "advisory/bench/bench-latest.json",
    purpose:
      "Timings, peak memory and rows loaded per step from the most recent benchmark run of each generated package.",
    writtenBy: "bench step",
  },
  {
    path: "advisory/bench/bench-report.md",
    purpose:
      "Readable benchmark table, with deltas and output checks against the baseline when one exists.",
    writtenBy: "bench step",
  },
  {
    path: "advisory/bench/bench-baseline.json",
    purpose:
      "Reference timings and row counts saved with a baseline run; a later run compares against it to prove a change is faster and still produces the same output.",
    writtenBy: "bench step",
  },
  {
    path: "advisory/runs/<runId>/prompt.md",
    purpose:
      "Run log: the exact instruction text copied for one AI Advisory run. Shown for the newest run that has it.",
    writtenBy: "advisory copy",
  },
  {
    path: "advisory/runs/<runId>/run.json",
    purpose:
      "Run log: metadata for one run (phase, assistant, scope, focus, prompt hash and size, estimated tokens, context files sent).",
    writtenBy: "advisory copy",
  },
  {
    path: "advisory/runs/<runId>/ledger.jsonl",
    purpose:
      "Run log: one line per phase or chunk the AI worked on (files read, tools used, tokens if reported, result). The AI appends to it.",
    writtenBy: "AI run log",
  },
  {
    path: "advisory/runs/<runId>/usage.json",
    purpose:
      "Run log: optional usage figures entered by hand on the Runs tab (tokens, premium requests). Marked manual, never estimated.",
    writtenBy: "Runs tab",
  },
];

const RUN_TEMPLATE = "<runId>";

/** The newest run folder (by sortable id) that holds the given file, relative to gen. */
function newestRunFile(gen: string, template: string): { rel: string; st: fs.Stats } | null {
  const runsRoot = path.join(gen, "advisory", "runs");
  let names: string[];
  try {
    names = fs.readdirSync(runsRoot, { withFileTypes: true }).filter((d) => d.isDirectory()).map((d) => d.name);
  } catch {
    return null;
  }
  const tail = template.slice(template.indexOf(RUN_TEMPLATE) + RUN_TEMPLATE.length);
  for (const name of names.sort().reverse()) {
    if (name.includes("..")) continue;
    const rel = template.replace(RUN_TEMPLATE, name);
    const st = statOrNull(path.join(gen, rel));
    if (st) return { rel: path.join("advisory", "runs", name, tail.replace(/^\//, "")), st };
  }
  return null;
}

/** Per-package context file, one per package the pack scanned. */
export const PACKAGE_CONTEXT_PURPOSE =
  "SSIS walkthrough, file index, gaps and scan hits for one package; the only file the AI reads first for that package.";

const CONTEXT_DIR = path.join("advisory", "context");
const PORTFOLIO_FILE = "PORTFOLIO.md";

function statOrNull(file: string): fs.Stats | null {
  try {
    const st = fs.statSync(file);
    return st.isFile() ? st : null;
  } catch {
    return null;
  }
}

function entryFor(gen: string, rel: string, purpose: string, writtenBy: ArtifactWriter): AdvisoryFileEntry {
  const st = statOrNull(path.join(gen, rel));
  return {
    path: rel.split(path.sep).join("/"),
    purpose,
    writtenBy,
    exists: st !== null,
    sizeBytes: st ? st.size : null,
    modifiedAt: st ? st.mtime.toISOString() : null,
  };
}

/**
 * Every advisory artifact the purpose table knows about, plus one entry per
 * advisory/context/<Package>.md found on disk. Missing files are listed with
 * exists=false so the UI can show what is still to come.
 */
export function listAdvisoryFiles(gen: string): AdvisoryFileEntry[] {
  const out: AdvisoryFileEntry[] = ADVISORY_ARTIFACTS.map((a) => {
    if (!a.path.includes(RUN_TEMPLATE)) return entryFor(gen, a.path, a.purpose, a.writtenBy);
    // Run-log templates: show the newest run that has the file; path stays the template.
    const found = newestRunFile(gen, a.path);
    return {
      path: a.path,
      purpose: a.purpose,
      writtenBy: a.writtenBy,
      exists: found !== null,
      sizeBytes: found ? found.st.size : null,
      modifiedAt: found ? found.st.mtime.toISOString() : null,
    };
  });

  let contextNames: string[] = [];
  try {
    contextNames = fs
      .readdirSync(path.join(gen, CONTEXT_DIR))
      .filter((n) => n.toLowerCase().endsWith(".md") && n !== PORTFOLIO_FILE)
      .sort();
  } catch {
    contextNames = [];
  }
  for (const name of contextNames) {
    out.push(
      entryFor(gen, path.join(CONTEXT_DIR, name), PACKAGE_CONTEXT_PURPOSE, "ssisx advisory-pack"),
    );
  }
  return out;
}

function readJsonOrUndefined(file: string): unknown {
  try {
    return JSON.parse(fs.readFileSync(file, "utf8").replace(/^﻿/, ""));
  } catch {
    return undefined;
  }
}

export type StaleResult = { stale: boolean; staleReason: string | null };

/**
 * A plan is stale when plan.json's inputHash differs from findings.json's.
 * When either file or either hash is missing the state cannot be verified, so
 * it is reported as not stale (no reason) rather than guessed at.
 */
export function detectStale(gen: string): StaleResult {
  const notStale: StaleResult = { stale: false, staleReason: null };
  const plan = readJsonOrUndefined(path.join(gen, "advisory", "plan.json")) as
    | { inputHash?: unknown }
    | undefined;
  if (!plan || typeof plan !== "object") return notStale;
  const findings = readJsonOrUndefined(path.join(gen, "advisory", "findings.json")) as
    | { inputHash?: unknown }
    | undefined;
  if (!findings || typeof findings !== "object") return notStale;
  if (typeof plan.inputHash !== "string" || typeof findings.inputHash !== "string") return notStale;
  if (plan.inputHash === findings.inputHash) return notStale;
  return {
    stale: true,
    staleReason:
      "plan.json was built from an earlier scan: findings.json has changed since the plan was written. Re-run the AI review before approving any chunk.",
  };
}

export type BenchPackageSummary = {
  name: string;
  status: string | null;
  medianMs: number | null;
  peakMemMb: number | null;
  /** Percent change of medianMs against the baseline, or null when there is no baseline. */
  deltaPct: number | null;
  /** True when rows-per-step differ from the baseline. False when there is no baseline. */
  outputDiff: boolean;
};

export type BenchSummary = {
  latestAt: string | null;
  baselineAt: string | null;
  packages: BenchPackageSummary[];
};

function isObject(v: unknown): v is Record<string, unknown> {
  return typeof v === "object" && v !== null && !Array.isArray(v);
}

function finiteOrNull(v: unknown): number | null {
  return typeof v === "number" && Number.isFinite(v) ? v : null;
}

function rowsOf(v: unknown): Record<string, number> {
  if (!isObject(v)) return {};
  const out: Record<string, number> = {};
  for (const [k, n] of Object.entries(v)) {
    if (typeof n === "number" && Number.isFinite(n)) out[k] = n;
  }
  return out;
}

function sameRows(a: Record<string, number>, b: Record<string, number>): boolean {
  const ka = Object.keys(a).sort();
  const kb = Object.keys(b).sort();
  if (ka.length !== kb.length) return false;
  return ka.every((k, i) => k === kb[i] && a[k] === b[k]);
}

function packagesOf(doc: Record<string, unknown>): Record<string, unknown>[] {
  return Array.isArray(doc.packages) ? doc.packages.filter(isObject) : [];
}

/**
 * Pure parser: builds the bench summary from already-read JSON text. Returns null
 * when the latest file is not a JSON object. Everything else is tolerated: a
 * missing or non-array `packages` gives an empty list, entries without a usable
 * name are skipped, and a malformed baseline is treated as no baseline.
 */
export function parseBenchSummary(
  latestText: string,
  baselineText: string | null,
  times: { latestAt: string | null; baselineAt: string | null },
): BenchSummary | null {
  let latest: unknown;
  try {
    latest = JSON.parse(latestText.replace(/^﻿/, ""));
  } catch {
    return null;
  }
  if (!isObject(latest)) return null;

  let baseline: Record<string, unknown> | null = null;
  if (baselineText !== null) {
    try {
      const b = JSON.parse(baselineText.replace(/^﻿/, ""));
      if (isObject(b)) baseline = b;
    } catch {
      baseline = null;
    }
  }
  const baseByName = new Map<string, Record<string, unknown>>();
  if (baseline) {
    for (const p of packagesOf(baseline)) {
      if (typeof p.package === "string") baseByName.set(p.package, p);
    }
  }

  const packages: BenchPackageSummary[] = [];
  for (const p of packagesOf(latest)) {
    if (typeof p.package !== "string" || p.package.length === 0) continue;
    const base = baseByName.get(p.package);
    const medianMs = finiteOrNull(p.medianMs);

    let deltaPct: number | null = finiteOrNull(p.deltaPct);
    if (deltaPct === null && base) {
      const baseMedian = finiteOrNull(base.medianMs);
      if (medianMs !== null && baseMedian !== null && baseMedian > 0) {
        deltaPct = Math.round(((medianMs - baseMedian) / baseMedian) * 1000) / 10;
      }
    }

    let outputDiff = typeof p.outputDiff === "boolean" ? p.outputDiff : false;
    if (typeof p.outputDiff !== "boolean" && base) {
      outputDiff = !sameRows(rowsOf(p.stepRows), rowsOf(base.stepRows));
    }

    packages.push({
      name: p.package,
      status: typeof p.status === "string" ? p.status : null,
      medianMs,
      peakMemMb: finiteOrNull(p.peakMemMb),
      deltaPct,
      outputDiff,
    });
  }

  return {
    latestAt: times.latestAt,
    baselineAt: baseline ? times.baselineAt : null,
    packages,
  };
}

/** Reads bench-latest.json (and bench-baseline.json if present). Null when no latest file exists. */
export function readBenchSummary(gen: string): BenchSummary | null {
  const dir = path.join(gen, "advisory", "bench");
  const latestFile = path.join(dir, "bench-latest.json");
  const baselineFile = path.join(dir, "bench-baseline.json");

  let latestText: string;
  try {
    latestText = fs.readFileSync(latestFile, "utf8");
  } catch {
    return null;
  }
  let baselineText: string | null = null;
  try {
    baselineText = fs.readFileSync(baselineFile, "utf8");
  } catch {
    baselineText = null;
  }

  const mtime = (f: string): string | null => {
    try {
      return fs.statSync(f).mtime.toISOString();
    } catch {
      return null;
    }
  };
  // Prefer the script's own `generated` stamp; fall back to the file's mtime.
  const stamp = (text: string | null, file: string): string | null => {
    if (text !== null) {
      try {
        const doc = JSON.parse(text.replace(/^﻿/, ""));
        if (isObject(doc) && typeof doc.generated === "string") return doc.generated;
      } catch {
        // fall through to mtime
      }
    }
    return mtime(file);
  };

  return parseBenchSummary(latestText, baselineText, {
    latestAt: stamp(latestText, latestFile),
    baselineAt: baselineText === null ? null : stamp(baselineText, baselineFile),
  });
}
