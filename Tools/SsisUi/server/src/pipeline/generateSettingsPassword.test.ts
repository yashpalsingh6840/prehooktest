import { test } from "node:test";
import assert from "node:assert/strict";
import {
  resolveSqlPassword,
  splitSaveBody,
  sqlPasswordChange,
  toResponseRow,
  validateScope,
  validateSqlPassword,
  SQL_PASSWORD_MAX,
} from "./generateSettings.js";
import { buildUserSecretsSetCommand, hasUserSecretsId, SQL_PASSWORD_SECRET_KEY } from "./userSecrets.js";

// Pure module only: no database import here.

const SECRET = "S3cret-Pass-word!";

test("the response mapper never includes the stored password", () => {
  // Even if a careless caller hands over a row that still carries the value, only named fields survive.
  const leaky = { package: "LoadEmployees", settings: { sql: { server: "srv" } }, hasSqlPassword: true, sqlPassword: SECRET };
  const out = toResponseRow(leaky as unknown as Parameters<typeof toResponseRow>[0]);
  assert.equal(JSON.stringify(out).includes(SECRET), false);
  assert.deepEqual(Object.keys(out).sort(), ["hasSqlPassword", "package", "settings"]);
  assert.equal(out.hasSqlPassword, true);
});

test("the response mapper reports false for a row with no password", () => {
  assert.equal(toResponseRow({ package: "", settings: {}, hasSqlPassword: false }).hasSqlPassword, false);
});

test("PUT semantics: absent keeps, empty clears, a value sets", () => {
  assert.deepEqual(sqlPasswordChange(undefined), { kind: "keep" });
  assert.deepEqual(sqlPasswordChange(""), { kind: "clear" });
  assert.deepEqual(sqlPasswordChange(SECRET), { kind: "set", value: SECRET });
});

test("the sqlPassword field is optional, a string, and at most 256 characters", () => {
  assert.deepEqual(validateSqlPassword(undefined), { ok: true, value: undefined });
  assert.deepEqual(validateSqlPassword(SECRET), { ok: true, value: SECRET });
  assert.equal(validateSqlPassword("x".repeat(SQL_PASSWORD_MAX)).ok, true);
  const tooLong = validateSqlPassword("x".repeat(SQL_PASSWORD_MAX + 1));
  assert.equal(tooLong.ok, false);
  assert.equal(validateSqlPassword(42).ok, false);
  assert.equal(validateSqlPassword(null).ok, false);
});

test("a rejected password message never echoes the value", () => {
  const bad = validateSqlPassword(SECRET + "x".repeat(SQL_PASSWORD_MAX));
  assert.equal(bad.ok, false);
  if (!bad.ok) assert.equal(bad.message.includes(SECRET), false);
});

test("the wrapper body splits into settings and sqlPassword; a bare scope still works", () => {
  const wrapped = splitSaveBody({ settings: { sql: { server: "s" } }, sqlPassword: SECRET });
  assert.deepEqual(wrapped.settings, { sql: { server: "s" } });
  assert.equal(wrapped.sqlPassword, SECRET);
  const bare = splitSaveBody({ sql: { server: "s" } });
  assert.deepEqual(bare.settings, { sql: { server: "s" } });
  assert.equal(bare.sqlPassword, undefined);
});

test("the zod schema still rejects a password key inside settings, at any depth", () => {
  const nested = validateScope({ sql: { server: "s", password: SECRET } });
  assert.equal(nested.ok, false);
  const top = validateScope({ password: SECRET });
  assert.equal(top.ok, false);
  if (!nested.ok) assert.equal(JSON.stringify(nested.issues).includes(SECRET), false);
});

test("the package password falls back to the workspace default", () => {
  assert.equal(resolveSqlPassword("pkg", "default"), "pkg");
  assert.equal(resolveSqlPassword(null, "default"), "default");
  assert.equal(resolveSqlPassword("", "default"), "default");
  assert.equal(resolveSqlPassword(null, null), null);
});

test("the user-secrets command passes the value as one discrete argument", () => {
  const cmd = buildUserSecretsSetCommand("C:\\gen\\Pkg\\Pkg.csproj", SECRET);
  assert.equal(cmd.command, "dotnet");
  assert.equal(cmd.args.filter((a) => a === SECRET).length, 1);
  assert.equal(cmd.args.some((a) => a.includes(SECRET) && a !== SECRET), false);
  assert.deepEqual(cmd.args.slice(0, 3), ["user-secrets", "set", SQL_PASSWORD_SECRET_KEY]);
  assert.equal(cmd.args.includes("--project"), true);
});

test("the redacted description never contains the value", () => {
  const cmd = buildUserSecretsSetCommand("C:\\gen\\Pkg\\Pkg.csproj", SECRET);
  assert.equal(cmd.redacted.includes(SECRET), false);
  assert.match(cmd.redacted, /<redacted>/);
  assert.match(cmd.redacted, /TargetDatabase:Password/);
});

test("hasUserSecretsId requires a non-empty element", () => {
  assert.equal(hasUserSecretsId("<Project><PropertyGroup><UserSecretsId>abc-123</UserSecretsId></PropertyGroup></Project>"), true);
  assert.equal(hasUserSecretsId("<Project><PropertyGroup></PropertyGroup></Project>"), false);
  assert.equal(hasUserSecretsId("<UserSecretsId></UserSecretsId>"), false);
});