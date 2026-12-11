import type { DatabaseSync } from "node:sqlite";
import type { SqlPasswordChange } from "./generateSettings.js";

// SQL statements for generate_settings that take the database handle as an argument. This file does
// NOT import ../db.js, so tests can run it against a temp database. generateSettingsStore.ts supplies
// the real handle.

/** Adds the sql_password column to an existing generate_settings table. Idempotent. */
export function migrateGenerateSettingsSchema(database: DatabaseSync): void {
  const cols = database.prepare("PRAGMA table_info(generate_settings)").all() as { name: string }[];
  if (!cols.some((c) => c.name === "sql_password")) {
    database.exec("ALTER TABLE generate_settings ADD COLUMN sql_password TEXT");
  }
}

export type StoredSettingsRow = { package: string; settings: object; hasSqlPassword: boolean };

/** Every row for a workspace, default ('') first. The password column is never selected, only a flag. */
export function listRowsSql(database: DatabaseSync, workspaceId: string): StoredSettingsRow[] {
  const rows = database
    .prepare(
      `SELECT package, json, (sql_password IS NOT NULL AND sql_password <> '') AS has_pw
         FROM generate_settings WHERE workspace_id = ? ORDER BY package`,
    )
    .all(workspaceId) as { package: string; json: string; has_pw: number }[];
  return rows.map((r) => ({ package: r.package, settings: JSON.parse(r.json) as object, hasSqlPassword: r.has_pw === 1 }));
}

export function readRowSql(database: DatabaseSync, workspaceId: string, pkg: string): StoredSettingsRow | undefined {
  return listRowsSql(database, workspaceId).find((r) => r.package === pkg);
}

/** Inserts or updates one scope. The password column follows the change: keep, clear, or set. */
export function upsertSettingsSql(
  database: DatabaseSync,
  workspaceId: string,
  pkg: string,
  settings: object,
  change: SqlPasswordChange,
  nowIso: string,
): void {
  const keep = change.kind === "keep" ? 1 : 0;
  const value = change.kind === "set" ? change.value : null;
  database
    .prepare(
      `INSERT INTO generate_settings (workspace_id, package, json, updated_at, sql_password) VALUES (?, ?, ?, ?, ?)
       ON CONFLICT(workspace_id, package) DO UPDATE SET
         json = excluded.json,
         updated_at = excluded.updated_at,
         sql_password = CASE WHEN ? = 1 THEN generate_settings.sql_password ELSE excluded.sql_password END`,
    )
    .run(workspaceId, pkg, JSON.stringify(settings), nowIso, value, keep);
}

/** The raw stored password per package row ('' is the workspace default). Used only when applying secrets. */
export function readSqlPasswordsSql(database: DatabaseSync, workspaceId: string): Map<string, string | null> {
  const rows = database
    .prepare("SELECT package, sql_password FROM generate_settings WHERE workspace_id = ?")
    .all(workspaceId) as { package: string; sql_password: string | null }[];
  return new Map(rows.map((r) => [r.package, r.sql_password]));
}