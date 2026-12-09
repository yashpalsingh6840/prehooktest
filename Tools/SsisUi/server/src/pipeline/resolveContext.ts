import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { readGaps } from "../parsers/gaps.js";
import {
  buildValidationTriage,
  isDecided,
  type TriageCategory,
  type TriageItem,
} from "../parsers/validationTriage.js";

// What the Resolve step's AI is given: the validation findings that still need a person, with
// pointers to the evidence for each. Rebuilt from the triage on every request, so it is never
// older than what the Validation page shows.

/** Categories the AI is asked to act on. By-design items are explained already; decided ones are done. */
const ACTIONABLE: TriageCategory[] = ["new", "unreviewed", "known"];

export type ResolveFinding = {
  key: string;
  package: string;
  component: string;
  componentClassId: string | null;
  category: TriageCategory;
  categoryReason: string;
  tier1Verdict: string | null;
  tier1Detail: string | null;
  tier2Verdict: string | null;
  tier2Rationale: string | null;
  /** Generator gaps that mention this component, each with the work-packet path when one exists. */
  relatedGaps: { gapId: string; location: string; reason: string; packet: string | null }[];
  paths: {
    /** The validator's evidence packet (read-only for this step). */
    validatorPacket: string;
    /** The generated project for the package (read-only for this step). */
    generated: string;
    /** Where this package's fills live (the only place a fix may be written). */
    fills: string;
  };
};

export type ResolveContext = {
  /** Hash of every package's hash: changes when any package's findings change. */
  inputHash: string;
  /** One hash per package that has open findings; a plan is checked against its own package's entry. */
  packageHashes: Record<string, string>;
  findings: ResolveFinding[];
  byPackage: Map<string, ResolveFinding[]>;
};

export type ResolvePaths = { outputPath: string; genOut: string; fillsPath: string };

function toFinding(it: TriageItem, p: ResolvePaths, packets: Map<string, string | null>): ResolveFinding {
  return {
    key: it.key,
    package: it.package,
    component: it.objectName,
    componentClassId: it.componentClassId,
    category: it.category,
    categoryReason: it.categoryReason,
    tier1Verdict: it.tier1Verdict,
    tier1Detail: it.tier1Detail,
    tier2Verdict: it.tier2Verdict,
    tier2Rationale: it.tier2Rationale,
    relatedGaps: it.relatedGaps.map((g) => {
      const rel = packets.get(g.gapId);
      return {
        ...g,
        packet: rel ? path.join(p.genOut, "gaps", it.package, rel) : null,
      };
    }),
    paths: {
      validatorPacket: path.join(p.outputPath, "gate_reports", it.package, "ai_context", `${it.package}.ai-context.md`),
      generated: path.join(p.genOut, "generate", it.package),
      fills: path.join(p.fillsPath, it.package),
    },
  };
}

function sha16(text: string | Buffer): string {
  return crypto.createHash("sha256").update(text).digest("hex").slice(0, 16);
}

/**
 * Covers everything an approval is given against: the findings with both verdicts, the Tier 1 detail, the
 * AI's reasoning, the related generator gaps, and the bytes of the evidence packet itself. A change to any
 * of them makes this package's plan stale; a change to another package's findings does not.
 */
function hashPackage(list: ResolveFinding[]): string {
  const packetPath = list[0]?.paths.validatorPacket;
  let packet = "";
  if (packetPath) {
    try {
      packet = sha16(fs.readFileSync(packetPath));
    } catch {
      packet = "missing";
    }
  }
  return sha16(
    JSON.stringify([
      list.map((f) => [
        f.key,
        f.category,
        f.tier1Verdict,
        f.tier1Detail,
        f.tier2Verdict,
        f.tier2Rationale,
        f.relatedGaps.map((g) => [g.gapId, g.reason]),
      ]),
      packet,
    ]),
  );
}

export function buildResolveContext(p: ResolvePaths): ResolveContext {
  const triage = buildValidationTriage(p.outputPath, p.genOut);
  const packets = new Map<string, string | null>(
    readGaps(p.genOut).gaps.map((g) => [g.GapId, g.PacketPath] as [string, string | null]),
  );
  const findings = triage.items
    .filter((i) => ACTIONABLE.includes(i.category) && !isDecided(i))
    .map((i) => toFinding(i, p, packets));
  const byPackage = new Map<string, ResolveFinding[]>();
  for (const f of findings) {
    const list = byPackage.get(f.package) ?? [];
    list.push(f);
    byPackage.set(f.package, list);
  }
  const packageHashes: Record<string, string> = {};
  for (const [pkg, list] of byPackage) packageHashes[pkg] = hashPackage(list);
  const inputHash = sha16(JSON.stringify(Object.entries(packageHashes).sort(([a], [b]) => a.localeCompare(b))));
  return { inputHash, packageHashes, findings, byPackage };
}

function oneLine(s: string | null | undefined, max = 400): string {
  const v = (s ?? "").replace(/\s+/g, " ").trim();
  return v.length > max ? `${v.slice(0, max)}...` : v;
}

export function renderPackageContext(pkg: string, findings: ResolveFinding[]): string {
  const lines: string[] = [`# Resolve context: ${pkg}`, ""];
  lines.push(`${findings.length} finding(s) still needing a person. Evidence paths are listed per finding.`, "");
  for (const f of findings) {
    lines.push(`## ${f.component}  [${f.category}]`);
    lines.push(`- Key: \`${f.key}\``);
    if (f.componentClassId) lines.push(`- SSIS component: ${f.componentClassId}`);
    lines.push(`- Why it is in this list: ${f.categoryReason}`);
    lines.push(`- Tier 1 (deterministic): ${f.tier1Verdict ?? "n/a"}${f.tier1Detail ? ` -- ${oneLine(f.tier1Detail, 300)}` : ""}`);
    lines.push(`- Tier 2 (AI review): ${f.tier2Verdict ?? "none yet"}`);
    if (f.tier2Rationale) lines.push(`  - ${oneLine(f.tier2Rationale)}`);
    for (const g of f.relatedGaps) {
      lines.push(`- Generator gap \`${g.location}\`: ${oneLine(g.reason, 250)}${g.packet ? ` (work packet: ${g.packet})` : ""}`);
    }
    lines.push(`- Validator evidence packet: ${f.paths.validatorPacket}`);
    lines.push(`- Generated code (read-only): ${f.paths.generated}`);
    lines.push(`- Fills folder (the only place to fix a fill): ${f.paths.fills}`);
    lines.push("");
  }
  return lines.join("\n");
}

/**
 * Writes `<gen>/resolve/context/<Package>.md` and `<gen>/resolve/findings.json`; returns the context.
 * `summaryStale` names packages whose final summary is older than their latest AI review; `unreviewed`
 * lists findings with no AI verdict. An assistant run straight from a slash command (not through the
 * UI) reads both and must not plan while either is non-empty.
 */
export function writeResolveContext(p: ResolvePaths, extra: { summaryStale?: string[] } = {}): ResolveContext {
  const ctx = buildResolveContext(p);
  const dir = path.join(p.genOut, "resolve");
  const ctxDir = path.join(dir, "context");
  fs.mkdirSync(ctxDir, { recursive: true });
  // A package whose findings are all resolved must not keep a stale context file.
  for (const f of fs.readdirSync(ctxDir)) {
    if (f.endsWith(".md") && !ctx.byPackage.has(f.slice(0, -3))) fs.rmSync(path.join(ctxDir, f));
  }
  for (const [pkg, list] of ctx.byPackage) {
    fs.writeFileSync(path.join(ctxDir, `${pkg}.md`), renderPackageContext(pkg, list), "utf8");
  }
  fs.writeFileSync(
    path.join(dir, "findings.json"),
    JSON.stringify(
      {
        inputHash: ctx.inputHash,
        packageHashes: ctx.packageHashes,
        summaryStale: extra.summaryStale ?? [],
        unreviewed: ctx.findings.filter((f) => f.category === "unreviewed").map((f) => f.key),
        findings: ctx.findings,
      },
      null,
      2,
    ),
    "utf8",
  );
  return ctx;
}
