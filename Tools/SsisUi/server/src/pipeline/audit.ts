import crypto from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { packageFiles } from "../parsers/gateReports.js";

// An append-only record of the decisions people make in the app, kept in <outputPath>/audit.jsonl: one JSON
// line per event, with who did it and hashes of the evidence it was made against. Nothing here rewrites or
// removes a line. It exists so a decision on a business-critical package can be traced to a named person and
// to the exact evidence they saw.

export type Actor = {
  /** The name the person entered in the app. */
  name: string;
  /** The operating-system account the server saw, so a typed name can be cross-checked. */
  osUser: string;
  host: string;
};

export type EvidenceHashes = {
  /** The package's findings hash (see resolveContext.ts), or null when it has no open findings. */
  findings: string | null;
  /** The validator's evidence packet, the AI review, and the final summary: SHA-256 of the file, null if absent. */
  packet: string | null;
  review: string | null;
  finalSummary: string | null;
  /** The generated tree and the fills folder for the package: one hash over every file's path and bytes. */
  generated: string | null;
  fills: string | null;
};

export type AuditEntry = {
  ts: string;
  /** The person's name, or "(edited outside the app)" for a change the app only detected. */
  who: string;
  osUser: string | null;
  host: string | null;
  action: string;
  package?: string | null;
  /** The chunk id, finding key, or file the action was about. */
  target?: string | null;
  result: string;
  note?: string;
  hashes?: Partial<EvidenceHashes>;
  details?: Record<string, unknown>;
};

export function auditPath(outputPath: string): string {
  return path.join(outputPath, "audit.jsonl");
}

export function appendAudit(outputPath: string, entry: Omit<AuditEntry, "ts"> & { ts?: string }): void {
  fs.mkdirSync(outputPath, { recursive: true });
  const line: AuditEntry = { ts: new Date().toISOString(), ...entry };
  fs.appendFileSync(auditPath(outputPath), JSON.stringify(line) + "\n", "utf8");
}

export function readAudit(outputPath: string, limit = 200): AuditEntry[] {
  let text: string;
  try {
    text = fs.readFileSync(auditPath(outputPath), "utf8");
  } catch {
    return [];
  }
  const out: AuditEntry[] = [];
  for (const line of text.split("\n")) {
    if (!line.trim()) continue;
    try {
      out.push(JSON.parse(line) as AuditEntry);
    } catch {
      // a damaged line is skipped, never repaired in place
    }
  }
  return out.slice(-limit);
}

export function sha256File(file: string): string | null {
  try {
    return crypto.createHash("sha256").update(fs.readFileSync(file)).digest("hex");
  } catch {
    return null;
  }
}

/** One hash over every file under a folder (relative path and bytes, in sorted order); null if the folder is absent. */
export function treeHash(dir: string): string | null {
  if (!fs.existsSync(dir)) return null;
  const files: string[] = [];
  const walk = (d: string) => {
    for (const e of fs.readdirSync(d, { withFileTypes: true })) {
      const full = path.join(d, e.name);
      if (e.isDirectory()) {
        if (e.name === "bin" || e.name === "obj" || e.name === "TestResults") continue;
        walk(full);
      } else files.push(full);
    }
  };
  walk(dir);
  files.sort();
  const h = crypto.createHash("sha256");
  for (const f of files) {
    h.update(path.relative(dir, f).replace(/\\/g, "/"));
    h.update("\0");
    h.update(fs.readFileSync(f));
    h.update("\0");
  }
  return h.digest("hex");
}

export function evidenceHashes(
  ws: { outputPath: string; fillsPath: string },
  pkg: string,
  findingsHash: string | null,
): EvidenceHashes {
  const files = packageFiles(ws.outputPath, pkg);
  return {
    findings: findingsHash,
    packet: sha256File(files.packet),
    review: sha256File(files.aiReview),
    finalSummary: sha256File(files.finalSummary),
    generated: treeHash(path.join(ws.outputPath, "gen", "generate", pkg)),
    fills: treeHash(path.join(ws.fillsPath, pkg)),
  };
}

/**
 * The person acting, from the name the app sent in `x-ssisui-user`. Null when no name was sent: an audited
 * action needs a named person, not just the machine's account.
 */
export function actorFrom(req: { header(name: string): string | string[] | undefined }): Actor | null {
  const raw = req.header("x-ssisui-user");
  const name = typeof raw === "string" ? decodeURIComponent(raw).replace(/\s+/g, " ").trim().slice(0, 80) : "";
  if (!name) return null;
  let osUser = "unknown";
  try {
    osUser = os.userInfo().username;
  } catch {
    // keep "unknown"
  }
  return { name, osUser, host: os.hostname() };
}

export const NAME_REQUIRED = "Enter your name first: decisions on a package are recorded against a named person.";

const RULES_FILE = "validation-triage-rules.json";

/**
 * The by-design rules file is edited by hand outside the app, so the app cannot log who changed it. What it
 * can do is notice: when the file's content differs from what was last seen, keep a copy of that version
 * under <out>/audit/rules/<hash>.json and add a line saying it changed. Safe to call on every request.
 */
export function recordRulesVersion(outputPath: string): void {
  try {
    const current = sha256File(path.join(outputPath, RULES_FILE)) ?? "default";
    const stateFile = path.join(outputPath, "audit", "rules-state.json");
    let previous: string | null = null;
    try {
      previous = (JSON.parse(fs.readFileSync(stateFile, "utf8")) as { hash?: string }).hash ?? null;
    } catch {
      previous = null;
    }
    if (previous === current) return;
    if (current !== "default") {
      const dir = path.join(outputPath, "audit", "rules");
      fs.mkdirSync(dir, { recursive: true });
      fs.copyFileSync(path.join(outputPath, RULES_FILE), path.join(dir, `${current.slice(0, 16)}.json`));
    }
    fs.mkdirSync(path.dirname(stateFile), { recursive: true });
    fs.writeFileSync(stateFile, JSON.stringify({ hash: current }), "utf8");
    appendAudit(outputPath, {
      who: previous === null ? "(first seen by the app)" : "(edited outside the app)",
      osUser: null,
      host: null,
      action: previous === null ? "rules-observed" : "rules-changed",
      target: RULES_FILE,
      result: "recorded",
      details: { previous, current },
    });
  } catch {
    // auditing the rules file must never break a page load
  }
}
