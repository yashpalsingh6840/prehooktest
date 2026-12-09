import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";

// Read-only views over what SSIS_RewriteValidationTool writes into
// <workspace outputPath>/gate_reports/<Package>/{gates,ai_context,final_review}.
// Every reader returns null/empty for a missing file -- a package that has not
// been validated yet is a normal state, never an error.

export function gateReportsRoot(outputPath: string): string {
  return path.join(outputPath, "gate_reports");
}

export type GateNumber = 1 | 2 | 3;

export type GateFinding = {
  objectName?: string;
  scope?: string;
  verdict?: string;
  detail?: string;
  [key: string]: unknown;
};

export type GateReport = {
  package: string;
  gate: GateNumber;
  counts: Record<string, number>;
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
  /** The gate's own explanation, when the item came from a gate report. */
  detail?: string;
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
  stages: { validated: boolean; packet: boolean; review: boolean; finalSummary: boolean };
};

export type ValidationOverview = {
  package: string;
  bucketCounts: {
    toolVerified: number;
    exception: number;
    aiVerified: number;
    humanNeedsReview: number;
  };
  gateCounts: Record<"1" | "2" | "3", Record<string, number> | null>;
  stages: PackageValidation["stages"];
};

// Package names become path segments, so only accept a conservative shape.
export function isValidPackageName(name: string): boolean {
  return /^[A-Za-z0-9_.-]+$/.test(name) && !name.includes("..");
}

function readJson<T>(file: string): T | null {
  try {
    return JSON.parse(fs.readFileSync(file, "utf8")) as T;
  } catch {
    return null;
  }
}

function readText(file: string): string | null {
  try {
    return fs.readFileSync(file, "utf8");
  } catch {
    return null;
  }
}

/** Packages that have at least one gate report on disk, sorted by name. */
export function listValidatedPackages(outputPath: string): string[] {
  const root = gateReportsRoot(outputPath);
  try {
    return fs
      .readdirSync(root, { withFileTypes: true })
      .filter((e) => e.isDirectory() && fs.existsSync(path.join(root, e.name, "gates")))
      .map((e) => e.name)
      .sort();
  } catch {
    return [];
  }
}

export function packageFiles(outputPath: string, pkg: string) {
  const dir = path.join(gateReportsRoot(outputPath), pkg);
  return {
    gate: (g: GateNumber) => path.join(dir, "gates", `${pkg}.gate${g}.json`),
    finalSummary: path.join(dir, "final_review", `${pkg}.final-summary.json`),
    aiReview: path.join(dir, "ai_context", `${pkg}.ai-review.json`),
    packet: path.join(dir, "ai_context", `${pkg}.ai-context.md`),
  };
}

export function readPackageValidation(outputPath: string, pkg: string): PackageValidation {
  const files = packageFiles(outputPath, pkg);
  const gates = {
    "1": readJson<GateReport>(files.gate(1)),
    "2": readJson<GateReport>(files.gate(2)),
    "3": readJson<GateReport>(files.gate(3)),
  };
  const finalSummary = readJson<FinalSummary>(files.finalSummary);
  const aiReview = readJson<unknown>(files.aiReview);
  const packetMarkdown = readText(files.packet);
  return {
    package: pkg,
    gates,
    finalSummary,
    aiReview,
    packetMarkdown,
    stages: {
      validated: Object.values(gates).some((g) => g !== null),
      packet: packetMarkdown !== null,
      review: aiReview !== null,
      finalSummary: finalSummary !== null,
    },
  };
}

export function summarizeValidation(outputPath: string): ValidationOverview[] {
  return listValidatedPackages(outputPath).map((pkg) => {
    const v = readPackageValidation(outputPath, pkg);
    const fs_ = v.finalSummary;
    const gateCounts = {
      "1": v.gates["1"]?.counts ?? null,
      "2": v.gates["2"]?.counts ?? null,
      "3": v.gates["3"]?.counts ?? null,
    };
    return {
      package: pkg,
      bucketCounts: {
        toolVerified: fs_?.toolVerified.length ?? 0,
        exception: fs_?.exception.length ?? 0,
        aiVerified: fs_?.aiVerified.length ?? 0,
        humanNeedsReview: fs_?.humanNeedsReview.length ?? 0,
      },
      gateCounts,
      stages: v.stages,
    };
  });
}

/** Per-stage "has any output" and "last written" across every package, for step-status. */
export function validationStatus(outputPath: string): {
  validate: { done: boolean; completedAt: string | null };
  aiContext: { done: boolean; completedAt: string | null };
  aiReview: { done: boolean; completedAt: string | null };
  finalSummary: { done: boolean; completedAt: string | null };
} {
  const pkgs = listValidatedPackages(outputPath);
  const gateFiles = pkgs.flatMap((p) => [1, 2, 3].map((g) => packageFiles(outputPath, p).gate(g as GateNumber)));
  const packetFiles = pkgs.map((p) => packageFiles(outputPath, p).packet);
  const reviewFiles = pkgs.map((p) => packageFiles(outputPath, p).aiReview);
  const summaryFiles = pkgs.map((p) => packageFiles(outputPath, p).finalSummary);

  const at = (files: string[]) => {
    const existing = files.filter((f) => fs.existsSync(f));
    let latest: number | null = null;
    for (const f of existing) {
      const t = fs.statSync(f).mtimeMs;
      if (latest === null || t > latest) latest = t;
    }
    return {
      done: existing.length > 0,
      completedAt: latest === null ? null : new Date(latest).toISOString(),
    };
  };
  return {
    validate: at(gateFiles),
    aiContext: at(packetFiles),
    aiReview: at(reviewFiles),
    finalSummary: at(summaryFiles),
  };
}

export type SummaryFreshness = {
  package: string;
  /** "missing": gates exist but no final summary yet. "older": an input the summary read has changed since
   * (by content hash, or by file time for a summary written before hashes were recorded). "incomplete": the
   * AI review or a gate report is not complete JSON yet, so merging now would only fail or use partial data. */
  reason: "missing" | "older" | "incomplete";
  /** Newest input file time (ms since epoch). */
  inputsAt: number;
  /** Identifies this exact staleness (input hashes) for retry bookkeeping. */
  signature: string;
  /** For "incomplete": which input file. */
  detail?: string;
};

function mtimeMs(file: string): number | null {
  try {
    return fs.statSync(file).mtimeMs;
  } catch {
    return null;
  }
}

type InputKey = "gate1" | "gate2" | "gate3" | "aiReview" | "packet";

/** The inputs a final summary is built from, hashed the same way the validator hashes them (SHA-256 of the bytes). */
function currentInputs(files: ReturnType<typeof packageFiles>): { hashes: Record<InputKey, string | null>; incomplete: string | null } {
  const sources: Record<InputKey, string> = {
    gate1: files.gate(1),
    gate2: files.gate(2),
    gate3: files.gate(3),
    aiReview: files.aiReview,
    packet: files.packet,
  };
  const hashes = {} as Record<InputKey, string | null>;
  let incomplete: string | null = null;
  for (const [k, file] of Object.entries(sources) as [InputKey, string][]) {
    let data: Buffer;
    try {
      data = fs.readFileSync(file);
    } catch {
      hashes[k] = null;
      continue;
    }
    hashes[k] = crypto.createHash("sha256").update(data).digest("hex");
    if (k !== "packet" && incomplete === null) {
      try {
        JSON.parse(data.toString("utf8").replace(/^﻿/, ""));
      } catch {
        incomplete = file;
      }
    }
  }
  return { hashes, incomplete };
}

/**
 * Packages whose final summary does not reflect their latest gate reports, evidence packet or AI review.
 * The Resolve findings are read from the final summary, so a summary older than the AI review makes the
 * findings claim "no AI verdict yet" even though one exists. Packages with no gates are never stale.
 *
 * Staleness is a content comparison: the summary records the SHA-256 of each input it read, and it is stale
 * when an input on disk now hashes differently. File times cannot see a review rewritten while a merge was
 * running (the summary would look newer than a review it never saw). A summary written before hashes were
 * recorded falls back to file times.
 */
export function staleSummaries(outputPath: string): SummaryFreshness[] {
  const out: SummaryFreshness[] = [];
  for (const pkg of listValidatedPackages(outputPath)) {
    const files = packageFiles(outputPath, pkg);
    const times = [files.gate(1), files.gate(2), files.gate(3), files.packet, files.aiReview]
      .map(mtimeMs)
      .filter((t): t is number => t !== null);
    if (times.length === 0) continue;
    const inputsAt = Math.max(...times);
    const { hashes, incomplete } = currentInputs(files);
    const signature = Object.values(hashes).map((h) => h ?? "-").join(":");
    if (incomplete) {
      out.push({ package: pkg, reason: "incomplete", inputsAt, signature, detail: incomplete });
      continue;
    }
    const summaryAt = mtimeMs(files.finalSummary);
    if (summaryAt === null) {
      out.push({ package: pkg, reason: "missing", inputsAt, signature });
      continue;
    }
    const recorded = readRecordedInputs(files.finalSummary);
    const changed = recorded
      ? (Object.keys(hashes) as InputKey[]).some((k) => (recorded[k] ?? null) !== hashes[k])
      : summaryAt < inputsAt;
    if (changed) out.push({ package: pkg, reason: "older", inputsAt, signature });
  }
  return out;
}

function readRecordedInputs(summaryFile: string): Partial<Record<InputKey, string | null>> | null {
  try {
    const v = JSON.parse(fs.readFileSync(summaryFile, "utf8").replace(/^﻿/, "")) as { inputs?: unknown };
    return v.inputs && typeof v.inputs === "object" && !Array.isArray(v.inputs) ? (v.inputs as Partial<Record<InputKey, string | null>>) : null;
  } catch {
    return null;
  }
}
