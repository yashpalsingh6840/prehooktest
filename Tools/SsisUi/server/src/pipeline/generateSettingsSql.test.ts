import { test } from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import {
  listRowsSql,
  migrateGenerateSettingsSchema,
  readSqlPasswordsSql,
  upsertSettingsSql,
} from "./generateSettingsSql.js";
import { sqlPasswordChange } from "./generateSettings.js";

// Runs against a temp SQLite file only. Never imports ../db.js, so the real ssisui.db is never opened.

const SECRET = "Db-Secret-Value-42";
const LEGACY_TABLE = `
  CREATE TABLE generate_settings (
    workspace_id TEXT NOT NULL,
    package TEXT NOT NULL DEFAULT '',
    json TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    PRIMARY KEY (workspace_id, package)
  );`;

function tempDb(): { db: DatabaseSync; dir: string } {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "ssisui-gs-"));
  return { db: new DatabaseSync(path.join(dir, "t.db")), dir };
}

test("migration adds sql_password to a legacy table, keeps rows, and is idempotent", () => {
  const { db, dir } = tempDb();
  try {
    db.exec(LEGACY_TABLE);
    db.prepare("INSERT INTO generate_settings VALUES ('ws1', '', '{\"sql\":{}}', 'now')").run();
    migrateGenerateSettingsSchema(db);
    migrateGenerateSettingsSchema(db); // second run must not throw
    const cols = (db.prepare("PRAGMA table_info(generate_settings)").all() as { name: string }[]).map((c) => c.name);
    assert.equal(cols.includes("sql_password"), true);
    assert.equal(listRowsSql(db, "ws1").length, 1);
  } finally {
    db.close();
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test("PUT semantics at the store level: absent keeps, empty clears, a value sets", () => {
  const { db, dir } = tempDb();
  try {
    db.exec(LEGACY_TABLE);
    migrateGenerateSettingsSchema(db);
    const now = "2026-12-09T00:00:00.000Z";

    upsertSettingsSql(db, "ws", "", {}, sqlPasswordChange(SECRET), now);
    assert.equal(listRowsSql(db, "ws")[0].hasSqlPassword, true);
    assert.equal(readSqlPasswordsSql(db, "ws").get(""), SECRET);

    upsertSettingsSql(db, "ws", "", { sql: { server: "new" } }, sqlPasswordChange(undefined), now);
    assert.equal(listRowsSql(db, "ws")[0].hasSqlPassword, true, "absent must keep the stored password");
    assert.equal(readSqlPasswordsSql(db, "ws").get(""), SECRET);
    assert.deepEqual(listRowsSql(db, "ws")[0].settings, { sql: { server: "new" } }, "settings still saved");

    upsertSettingsSql(db, "ws", "", {}, sqlPasswordChange(""), now);
    assert.equal(listRowsSql(db, "ws")[0].hasSqlPassword, false, "empty must clear");
    assert.equal(readSqlPasswordsSql(db, "ws").get(""), null);

    upsertSettingsSql(db, "ws", "Pkg", {}, sqlPasswordChange("other"), now);
    assert.equal(listRowsSql(db, "ws").find((r) => r.package === "Pkg")?.hasSqlPassword, true);
  } finally {
    db.close();
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

test("listing returns only a flag: the password value is never selected", () => {
  const { db, dir } = tempDb();
  try {
    db.exec(LEGACY_TABLE);
    migrateGenerateSettingsSchema(db);
    upsertSettingsSql(db, "ws", "", {}, sqlPasswordChange(SECRET), "now");
    assert.equal(JSON.stringify(listRowsSql(db, "ws")).includes(SECRET), false);
  } finally {
    db.close();
    fs.rmSync(dir, { recursive: true, force: true });
  }
});