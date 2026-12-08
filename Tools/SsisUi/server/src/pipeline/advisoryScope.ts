import fs from "node:fs";
import path from "node:path";
import type { AdvisoryChunk } from "../parsers/advisoryPlan.js";
import type { AdvisoryFileEntry } from "./advisoryArtifacts.js";

// Package scoping for the AI Advisory popup. A scope is either every package
// (no `package` query) or one named package. Pure helpers, so the route stays
// thin and the rules are testable without Express.

export type AdvisoryPackageRow = {
  name: string;
  /** True when advisory/context/<name>.md exists. */
  hasContext: boolean;
  findings: number;
  /** Plan chunks whose package is this one. */
  chunks: number;
  /** Of those, the ones the AI has marked applied. */
  applied: number;
};

export type ScopeResolution =
  | { ok: true; scope: string | null }
  | { ok: false; message: string };

/**
 * Validates the `?package=` query value against the known package names. An
 * absent or empty value means every package (scope null). An unknown name is an
 * error, so a typo never silently widens the scope to the whole workspace.
 */
export function resolveScope(requested: unknown, knownNames: string[]): ScopeResolution {
  if (typeof requested !== "string" || requested.length === 0) return { ok: true, scope: null };
  if (!knownNames.includes(requested)) {
    return { ok: false, message: `Unknown package '${requested}' for this workspace.` };
  }
  return { ok: true, scope: requested };
}

/** Every package the selector can offer: extracted packages plus any named by findings or chunks. */
export function knownPackageNames(
  extracted: string[],
  findingsByPackage: Map<string, number>,
  chunks: AdvisoryChunk[],
): string[] {
  const names = new Set<string>(extracted);
  for (const name of findingsByPackage.keys()) names.add(name);
  for (const c of chunks) names.add(c.package);
  return [...names].sort((a, b) => a.localeCompare(b));
}

/** Chunks for one package, or every chunk when there is no scope. */
export function scopeChunks<C extends { package: string }>(chunks: C[], scope: string | null): C[] {
  return scope === null ? chunks : chunks.filter((c) => c.package === scope);
}

/** Finding count for the scope: the per-package count, or the total when unscoped. */
export function scopeFindingsCount(
  total: number,
  findingsByPackage: Map<string, number>,
  scope: string | null,
): number {
  return scope === null ? total : (findingsByPackage.get(scope) ?? 0);
}

/**
 * Context files for the scope. Unscoped, the list is unchanged. Scoped, only the
 * named package's own context file is kept, and the portfolio-wide overview is
 * dropped because a scoped review must not read it.
 */
export function scopeFiles(files: AdvisoryFileEntry[], scope: string | null): AdvisoryFileEntry[] {
  if (scope === null) return files;
  const own = `advisory/context/${scope}.md`;
  return files.filter((f) => !f.path.startsWith("advisory/context/") || f.path === own);
}

export function packageRows(
  names: string[],
  gen: string,
  findingsByPackage: Map<string, number>,
  chunks: AdvisoryChunk[],
): AdvisoryPackageRow[] {
  return names.map((name) => {
    const own = chunks.filter((c) => c.package === name);
    return {
      name,
      hasContext: fs.existsSync(path.join(gen, "advisory", "context", `${name}.md`)),
      findings: findingsByPackage.get(name) ?? 0,
      chunks: own.length,
      applied: own.filter((c) => c.status === "applied").length,
    };
  });
}
