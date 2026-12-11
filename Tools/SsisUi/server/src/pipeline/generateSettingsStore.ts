import fs from "node:fs";
import path from "node:path";
import { db } from "../db.js";
import type { Workspace } from "../routes/workspaces.js";
import { mergeRowsToFile, resolveSqlPassword, type SqlPasswordChange } from "./generateSettings.js";
import {
  listRowsSql,
  readRowSql,
  readSqlPasswordsSql,
  upsertSettingsSql,
  type StoredSettingsRow,
} from "./generateSettingsSql.js";

// Database side of the Generate settings. The pure shaping lives in generateSettings.ts and the SQL
// in generateSettingsSql.ts; this file is the only one that binds them to the real database.

export const SETTINGS_FILE_NAME = "generate-settings.json";

/** Every saved row for a workspace, the default ('' package) first. Carries a flag, never the password. */
export function listGenerateSettings(workspaceId: string): StoredSettingsRow[] {
  return listRowsSql(db, workspaceId);
}

/** Saves (inserts or replaces) one scope and applies the password change. The caller has validated both. */
export function putGenerateSettings(
  workspaceId: string,
  pkg: string,
  settings: object,
  change: SqlPasswordChange,
): StoredSettingsRow {
  upsertSettingsSql(db, workspaceId, pkg, settings, change, new Date().toISOString());
  return readRowSql(db, workspaceId, pkg)!;
}

/** The SQL password to apply to one package: its own row, else the workspace default. Null when none. */
export function sqlPasswordFor(workspaceId: string, pkg: string): string | null {
  const stored = readSqlPasswordsSql(db, workspaceId);
  return resolveSqlPassword(stored.get(pkg) ?? null, stored.get("") ?? null);
}

/** Removes one saved scope. True when a row was actually removed. */
export function deleteGenerateSettings(workspaceId: string, pkg: string): boolean {
  const result = db
    .prepare("DELETE FROM generate_settings WHERE workspace_id = ? AND package = ?")
    .run(workspaceId, pkg);
  return Number(result.changes) > 0;
}

/**
 * Writes `<outputPath>/generate-settings.json` from the saved rows, ready for `ssisx generate
 * --settings`, and returns its path. Returns null when no rows exist, so the run gets no --settings
 * flag and generates exactly as it did before settings existed.
 *
 * When no rows exist but a file is already there from an earlier save, that file is rewritten as an
 * empty `{}` rather than deleted. Nothing is removed, and a stale copy of old values can no longer
 * be read by anyone. The one thing this overwrites is a hand-edited file at that exact path, which
 * the UI owns by design. The file never contains a password: only the settings columns are read.
 */
export function writeSettingsFileFor(ws: Pick<Workspace, "id" | "outputPath">): string | null {
  const file = path.join(ws.outputPath, SETTINGS_FILE_NAME);
  const merged = mergeRowsToFile(listGenerateSettings(ws.id));
  if (!merged) {
    // No rows: do not touch the file (it may be hand-edited). No --settings flag is passed, so it is ignored.
    return null;
  }
  fs.mkdirSync(ws.outputPath, { recursive: true });
  fs.writeFileSync(file, JSON.stringify(merged, null, 2) + "\n");
  return file;
}