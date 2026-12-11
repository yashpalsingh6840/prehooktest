import { Router, type Request, type Response } from "express";
import { findWorkspace } from "./workspaces.js";
import {
  deleteGenerateSettings,
  listGenerateSettings,
  putGenerateSettings,
} from "../pipeline/generateSettingsStore.js";
import {
  packageNameConflict,
  packageNameProblem,
  splitSaveBody,
  sqlPasswordChange,
  toResponseRow,
  validateScope,
  validateSqlPassword,
  type SettingsIssue,
} from "../pipeline/generateSettings.js";

// /api/workspaces/:id/generate-settings. One row per package, plus the workspace default
// ('' package). The default is addressed with no package segment, or with '_default'.
// The SQL password (optional `sqlPassword` next to `settings`) is kept in SsisUi
const router = Router({ mergeParams: true });

const DEFAULT_SEGMENT = "_default";

/** Route params: the workspace id from the mount point, and the optional package segment. */
type Params = { id?: string; package?: string };

function ws(id: string | undefined) {
  return id ? findWorkspace(id) : undefined;
}

function sendIssues(res: Response, issues: SettingsIssue[]) {
  // Same shape as the other routes' fieldErrors (keyed by the top-level key), plus the full
  // dotted path for each problem so the UI can point at the exact field.
  const fieldErrors: Record<string, string[]> = {};
  for (const issue of issues) {
    const key = issue.path.split(/[.[]/)[0] || "_root";
    (fieldErrors[key] ??= []).push(issue.path ? `${issue.path}: ${issue.message}` : issue.message);
  }
  res.status(400).json({ error: fieldErrors, issues });
}

/** Maps the URL segment to the stored package name ('' = workspace default), or a problem. */
function resolvePackage(raw: string | undefined): { pkg: string } | { problem: string } {
  if (raw === undefined || raw === DEFAULT_SEGMENT) return { pkg: "" };
  const problem = packageNameProblem(raw);
  if (problem) return { problem };
  return { pkg: raw.trim() };
}

router.get("/", (req: Request<Params>, res: Response) => {
  const w = ws(req.params.id);
  if (!w) return void res.status(404).json({ error: "Workspace not found" });
  res.json(listGenerateSettings(w.id).map(toResponseRow));
});

router.put("/:package?", (req: Request<Params>, res: Response) => {
  const w = ws(req.params.id);
  if (!w) return void res.status(404).json({ error: "Workspace not found" });

  const target = resolvePackage(req.params.package);
  if ("problem" in target) return void sendIssues(res, [{ path: "package", message: target.problem }]);

  if (target.pkg !== "") {
    const existing = listGenerateSettings(w.id).map((r) => r.package);
    const clash = packageNameConflict(existing, target.pkg);
    if (clash) {
      return void sendIssues(res, [
        { path: "package", message: `'${target.pkg}' clashes with the existing package '${clash}' (names are matched case-insensitively by ssisx)` },
      ]);
    }
  }

  const { settings, sqlPassword } = splitSaveBody(req.body);
  const parsed = validateScope(settings);
  const pw = validateSqlPassword(sqlPassword);
  const issues: SettingsIssue[] = [];
  if (!parsed.ok) issues.push(...parsed.issues);
  if (!pw.ok) issues.push({ path: "sqlPassword", message: pw.message });
  if (!parsed.ok || !pw.ok) return void sendIssues(res, issues);

  const saved = putGenerateSettings(w.id, target.pkg, parsed.data, sqlPasswordChange(pw.ok ? pw.value : undefined));
  res.json(toResponseRow(saved));
});

router.delete("/:package?", (req: Request<Params>, res: Response) => {
  const w = ws(req.params.id);
  if (!w) return void res.status(404).json({ error: "Workspace not found" });

  const target = resolvePackage(req.params.package);
  if ("problem" in target) return void sendIssues(res, [{ path: "package", message: target.problem }]);

  res.json({ removed: deleteGenerateSettings(w.id, target.pkg) });
});

export default router;
