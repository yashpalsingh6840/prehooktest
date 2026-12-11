import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { z } from "zod";

// Run log for the AI Advisory popup. Every copied prompt gets a run folder under
// <gen>/advisory/runs/<runId>/: prompt.md (the exact text copied), run.json (the
// metadata), ledger.jsonl (appended by the AI, one line per phase or chunk) and
// usage.json (optional, entered by a human). Figures are labelled "estimated"
// unless a tool reported them.

export type RunPhase = "plan" | "implement";
export type RunAssistant = "claude" | "copilot";

export type RunContextFile = { path: string; chars: number; estTokens: number };

export type RunMeta = {
  runId: string;
  createdAt: string;
  phase: RunPhase;
  assistant: RunAssistant;
  scope: { package: string | null };
  focus: string[];
  promptSha256: string;
  promptChars: number;
  /** chars / 4, rounded up. An estimate, never a measurement. */
  estPromptTokens: number;
  contextFiles: RunContextFile[];
  planInputHash: string | null;
};

export type LedgerEntry = Record<string, unknown>;

export type LedgerSummary = {
  entries: number;
  malformedLines: number;
  filesReadCount: number;
  filesReadChars: number;
  tools: Record<string, number>;
  ok: number;
  failed: number;
  skipped: number;
  /** Sums of tokens reported by the AI; null when no entry reported any. */
  tokens: { input: number; output: number } | null;
};

export type RunUsage = {
  source: string;
  inputTokens?: number | null;
  outputTokens?: number | null;
  cacheReadTokens?: number | null;
  cacheWriteTokens?: number | null;
  premiumRequests?: number | null;
  notes?: string | null;
  recordedAt?: string;
};

export type RunSummary = {
  runId: string;
  createdAt: string;
  phase: RunPhase;
  assistant: RunAssistant;
  scope: { package: string | null };
  focus: string[];
  promptChars: number;
  estPromptTokens: number;
  contextFiles: RunContextFile[];
  ledger: LedgerSummary;
  usage: RunUsage | null;
  /** "measured" when a tool or a human reported tokens, otherwise "estimated". */
  tokenBasis: "measured" | "estimated";
  tokenSource: string;
  measuredInputTokens: number | null;
  measuredOutputTokens: number | null;
};

const RUN_ID_RE = /^[A-Za-z0-9][A-Za-z0-9._-]{0,159}$/;

/** Accepts only plain folder-name ids; rejects anything that could escape the runs folder. */
export function isValidRunId(id: unknown): id is string {
  return typeof id === "string" && RUN_ID_RE.test(id) && !id.includes("..");
}

export function runsDirOf(gen: string): string {
  return path.join(gen, "advisory", "runs");
}

/** Absolute run folder for a validated id, or null when the id is unsafe. */
export function runDirOf(gen: string, runId: string): string | null {
  if (!isValidRunId(runId)) return null;
  const base = path.resolve(runsDirOf(gen));
  const dir = path.resolve(base, runId);
  const rel = path.relative(base, dir);
  if (rel === "" || rel.startsWith("..") || path.isAbsolute(rel)) return null;
  return dir;
}

export function estTokens(chars: number): number {
  return Math.ceil(chars / 4);
}

export function sha256Of(text: string): string {
  return crypto.createHash("sha256").update(Buffer.from(text, "utf8")).digest("hex");
}

function stamp(now: Date): string {
  return now.toISOString().replace(/[-:]/g, "").replace(/\.\d{3}Z$/, "Z");
}

function safePart(name: string | null): string {
  if (!name) return "all";
  return name.replace(/[^A-Za-z0-9_.-]/g, "_").slice(0, 80) || "all";
}

/**
 * Reserves a new run folder and returns its id. The id is timestamp-based so
 * a plain sort is chronological: 20261208T143000Z-plan-all. A same-second
 * collision gets a numeric suffix rather than overwriting an earlier run.
 */
export function allocateRunId(
  gen: string,
  input: { phase: RunPhase; scope: string | null; now?: Date },
): string {
  const base = `${stamp(input.now ?? new Date())}-${input.phase}-${safePart(input.scope)}`;
  const root = runsDirOf(gen);
  fs.mkdirSync(root, { recursive: true });
  let candidate = base;
  let n = 2;
  while (fs.existsSync(path.join(root, candidate))) {
    candidate = `${base}-${n}`;
    n++;
  }
  fs.mkdirSync(path.join(root, candidate));
  return candidate;
}

/** The Run logging section appended to a copied prompt, telling the AI where to write. */
export function runLoggingSection(runId: string, runDirAbs: string): string {
  const ledger = path.join(runDirAbs, "ledger.jsonl");
  return [
    "## Run logging",
    "",
    `This run has id \`${runId}\`. Record every phase and every chunk you work on in this file:`,
    `\`${ledger}\``,
    "",
    "Append ONE JSON object per line. Never rewrite or delete earlier lines. Fields:",
    "- ts: ISO time of the entry.",
    '- phase: "plan" or "implement".',
    "- chunkId: the chunk id, or null for the plan phase.",
    "- model: the model you ran on, or null if you do not know it.",
    "- filesRead: every file you opened, as [{path, chars}].",
    "- toolsUsed: how many times you used each tool, as {<tool name>: count}.",
    "- tokens: {input, output} ONLY if the tool reports them; otherwise null. Never estimate.",
    '- result: "ok", "failed" or "skipped".',
    "- buildOk, testsOk: true, false or null.",
    "- coverageBefore, coverageAfter: own-code coverage percent, or null.",
    "- notes: one short line.",
    "",
    "If a value is not directly available to you (session id, model, token counts), write null. Never infer it from a file path or guess it.",
  ].join("\n");
}

/** Appends the run logging section to a copied prompt body. */
export function withRunLogging(body: string, runId: string, runDirAbs: string): string {
  return `${body.replace(/\s+$/, "")}\n\n${runLoggingSection(runId, runDirAbs)}\n`;
}

export function writeRunFiles(
  gen: string,
  runId: string,
  input: {
    phase: RunPhase;
    assistant: RunAssistant;
    scope: string | null;
    focus: string[];
    body: string;
    contextFiles: RunContextFile[];
    planInputHash: string | null;
    now?: Date;
  },
): RunMeta {
  const dir = runDirOf(gen, runId);
  if (!dir) throw new Error(`Unsafe run id: ${runId}`);
  fs.mkdirSync(dir, { recursive: true });
  const meta: RunMeta = {
    runId,
    createdAt: (input.now ?? new Date()).toISOString(),
    phase: input.phase,
    assistant: input.assistant,
    scope: { package: input.scope },
    focus: input.focus,
    promptSha256: sha256Of(input.body),
    promptChars: input.body.length,
    estPromptTokens: estTokens(input.body.length),
    contextFiles: input.contextFiles,
    planInputHash: input.planInputHash,
  };
  fs.writeFileSync(path.join(dir, "prompt.md"), input.body, "utf8");
  fs.writeFileSync(path.join(dir, "run.json"), JSON.stringify(meta, null, 2) + "\n", "utf8");
  return meta;
}

function isObject(v: unknown): v is Record<string, unknown> {
  return typeof v === "object" && v !== null && !Array.isArray(v);
}

function finiteNonNeg(v: unknown): v is number {
  return typeof v === "number" && Number.isFinite(v) && v >= 0;
}

function readText(file: string): string | null {
  try {
    return fs.readFileSync(file, "utf8").replace(/^﻿/, "");
  } catch {
    return null;
  }
}

/** Parses ledger.jsonl text. Blank lines are ignored; anything that is not a JSON object is counted as malformed. */
export function parseLedger(text: string): { entries: LedgerEntry[]; malformed: number } {
  const entries: LedgerEntry[] = [];
  let malformed = 0;
  for (const raw of text.replace(/^﻿/, "").split(/\r?\n/)) {
    const line = raw.trim();
    if (line.length === 0) continue;
    try {
      const v = JSON.parse(line);
      if (isObject(v)) entries.push(v);
      else malformed++;
    } catch {
      malformed++;
    }
  }
  return { entries, malformed };
}

export function summarizeLedger(entries: LedgerEntry[], malformed: number): LedgerSummary {
  const out: LedgerSummary = {
    entries: entries.length,
    malformedLines: malformed,
    filesReadCount: 0,
    filesReadChars: 0,
    tools: {},
    ok: 0,
    failed: 0,
    skipped: 0,
    tokens: null,
  };
  let input = 0;
  let output = 0;
  let sawTokens = false;
  for (const e of entries) {
    if (Array.isArray(e.filesRead)) {
      for (const f of e.filesRead) {
        if (!isObject(f)) continue;
        out.filesReadCount++;
        if (finiteNonNeg(f.chars)) out.filesReadChars += f.chars;
      }
    }
    if (isObject(e.toolsUsed)) {
      for (const [tool, count] of Object.entries(e.toolsUsed)) {
        if (finiteNonNeg(count)) out.tools[tool] = (out.tools[tool] ?? 0) + count;
      }
    }
    if (e.result === "ok") out.ok++;
    else if (e.result === "failed") out.failed++;
    else if (e.result === "skipped") out.skipped++;
    if (isObject(e.tokens) && finiteNonNeg(e.tokens.input) && finiteNonNeg(e.tokens.output)) {
      sawTokens = true;
      input += e.tokens.input;
      output += e.tokens.output;
    }
  }
  if (sawTokens) out.tokens = { input, output };
  return out;
}

const NonNeg = z.number().finite().nonnegative();

/** Body of PUT .../usage. Unknown keys are refused so a typo cannot be silently dropped. */
export const UsageBodySchema = z
  .object({
    inputTokens: NonNeg.nullable().optional(),
    outputTokens: NonNeg.nullable().optional(),
    cacheReadTokens: NonNeg.nullable().optional(),
    cacheWriteTokens: NonNeg.nullable().optional(),
    premiumRequests: NonNeg.nullable().optional(),
    notes: z.string().max(2000).nullable().optional(),
  })
  .strict();

export function readRunMeta(dir: string): RunMeta | null {
  const text = readText(path.join(dir, "run.json"));
  if (text === null) return null;
  try {
    const v = JSON.parse(text);
    if (!isObject(v) || typeof v.runId !== "string" || typeof v.createdAt !== "string") return null;
    return v as unknown as RunMeta;
  } catch {
    return null;
  }
}

export function readUsage(dir: string): RunUsage | null {
  const text = readText(path.join(dir, "usage.json"));
  if (text === null) return null;
  try {
    const v = JSON.parse(text);
    return isObject(v) && typeof v.source === "string" ? (v as RunUsage) : null;
  } catch {
    return null;
  }
}

export function writeUsage(dir: string, body: z.infer<typeof UsageBodySchema>, now: Date = new Date()): RunUsage {
  const usage: RunUsage = {
    source: "manual",
    inputTokens: body.inputTokens ?? null,
    outputTokens: body.outputTokens ?? null,
    cacheReadTokens: body.cacheReadTokens ?? null,
    cacheWriteTokens: body.cacheWriteTokens ?? null,
    premiumRequests: body.premiumRequests ?? null,
    notes: body.notes ?? null,
    recordedAt: now.toISOString(),
  };
  fs.writeFileSync(path.join(dir, "usage.json"), JSON.stringify(usage, null, 2) + "\n", "utf8");
  return usage;
}

function tokenFigures(usage: RunUsage | null, ledger: LedgerSummary): Pick<RunSummary, "tokenBasis" | "tokenSource" | "measuredInputTokens" | "measuredOutputTokens"> {
  if (usage && usage.source !== "estimated" && (finiteNonNeg(usage.inputTokens) || finiteNonNeg(usage.outputTokens))) {
    return {
      tokenBasis: "measured",
      tokenSource: usage.source,
      measuredInputTokens: finiteNonNeg(usage.inputTokens) ? usage.inputTokens : null,
      measuredOutputTokens: finiteNonNeg(usage.outputTokens) ? usage.outputTokens : null,
    };
  }
  if (ledger.tokens) {
    return { tokenBasis: "measured", tokenSource: "ledger", measuredInputTokens: ledger.tokens.input, measuredOutputTokens: ledger.tokens.output };
  }
  return { tokenBasis: "estimated", tokenSource: "estimated", measuredInputTokens: null, measuredOutputTokens: null };
}

export type RunListing = { runs: RunSummary[]; skippedRuns: number };

/** Every run under <gen>/advisory/runs, newest first. Folders without a readable run.json are counted, not shown. */
export function listRuns(gen: string): RunListing {
  const root = runsDirOf(gen);
  let names: string[];
  try {
    names = fs.readdirSync(root, { withFileTypes: true }).filter((d) => d.isDirectory()).map((d) => d.name);
  } catch {
    return { runs: [], skippedRuns: 0 };
  }
  const runs: RunSummary[] = [];
  let skippedRuns = 0;
  for (const name of names.sort().reverse()) {
    const dir = runDirOf(gen, name);
    const meta = dir ? readRunMeta(dir) : null;
    if (!dir || !meta) {
      skippedRuns++;
      continue;
    }
    const ledgerText = readText(path.join(dir, "ledger.jsonl")) ?? "";
    const parsed = parseLedger(ledgerText);
    const ledger = summarizeLedger(parsed.entries, parsed.malformed);
    const usage = readUsage(dir);
    runs.push({
      runId: meta.runId,
      createdAt: meta.createdAt,
      phase: meta.phase,
      assistant: meta.assistant,
      scope: meta.scope ?? { package: null },
      focus: meta.focus ?? [],
      promptChars: meta.promptChars,
      estPromptTokens: meta.estPromptTokens,
      contextFiles: meta.contextFiles ?? [],
      ledger,
      usage,
      ...tokenFigures(usage, ledger),
    });
  }
  return { runs, skippedRuns };
}

export type RunDetail = {
  runId: string;
  run: RunMeta;
  prompt: string;
  ledger: { entries: LedgerEntry[]; malformedLines: number };
  usage: RunUsage | null;
};

/** One run in full, or null when the id is unsafe or the run does not exist. */
export function getRunDetail(gen: string, runId: string): RunDetail | null {
  const dir = runDirOf(gen, runId);
  if (!dir) return null;
  const meta = readRunMeta(dir);
  if (!meta) return null;
  const prompt = readText(path.join(dir, "prompt.md")) ?? "";
  const parsed = parseLedger(readText(path.join(dir, "ledger.jsonl")) ?? "");
  return {
    runId,
    run: meta,
    prompt,
    ledger: { entries: parsed.entries, malformedLines: parsed.malformed },
    usage: readUsage(dir),
  };
}
