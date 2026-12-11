import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { test } from "node:test";
import assert from "node:assert/strict";
import type { Workspace } from "../routes/workspaces.js";
import { buildCommands } from "./commands.js";
import {
  mergeRowsToFile,
  packageNameConflict,
  settingsArgs,
  validateFile,
  validateScope,
} from "./generateSettings.js";

// Pure module only: this file must never pull in the database, so no db import here.

const validScope = {
  logging: { provider: "serilog", sinks: ["console", "file"], filePath: "logs/x.log", level: "Debug", includeScopes: true },
  storage: {
    mode: "s3",
    bucket: "b",
    region: "us-east-1",
    prefix: "ssis/",
    useS3: true,
    serviceUrl: "http://minio.internal:9000",
    forcePathStyle: true,
    local: { inputFolder: "D:/in", outputFolder: "D:/out" },
  },
  sql: { server: "SQLSERVER01,1433", database: "EtlTarget", authMode: "SqlServer", userId: "ssis_loader", encrypt: true, trustServerCertificate: false },
  notifications: {
    sendEmail: true,
    onSuccess: true,
    onFailure: false,
    onSuccessRecipients: ["a@example.com"],
    onFailureRecipients: [],
    smtp: { host: "smtp.example.com", port: 587, senderAddress: "x@example.com", useSsl: true },
  },
};

function issuePaths(result: ReturnType<typeof validateScope>): string[] {
  return result.ok ? [] : result.issues.map((i) => i.path);
}

test("a complete valid scope is accepted unchanged", () => {
  const r = validateScope(validScope);
  assert.equal(r.ok, true);
});

test("a time zone id is accepted, and an unknown one is refused", () => {
  assert.equal(validateScope({ timeZone: "America/Toronto" }).ok, true);
  assert.equal(validateScope({ timeZone: "UTC" }).ok, true);
  assert.equal(validateScope({ timeZone: "Mars/Olympus" }).ok, false);
});

test("an empty scope and partial sections are accepted (every leaf is optional, as in ssisx)", () => {
  assert.equal(validateScope({}).ok, true);
  assert.equal(validateScope({ sql: { server: "S" } }).ok, true);
  assert.equal(validateScope({ notifications: { smtp: { port: 25 } } }).ok, true);
});

test("a password key is rejected at the top level, inside a section, and inside an array of objects", () => {
  assert.deepEqual(issuePaths(validateScope({ password: "x" })), ["password"]);
  assert.deepEqual(issuePaths(validateScope({ sql: { server: "S", Password: "x" } })), ["sql.Password"]);
  assert.deepEqual(issuePaths(validateScope({ sql: { pwd: "x" } })), ["sql.pwd"]);
  assert.deepEqual(issuePaths(validateScope({ notifications: { smtp: { userPassword: "x" } } })), [
    "notifications.smtp.userPassword",
  ]);
});

test("an unknown key is rejected at every level (strict, as in ssisx)", () => {
  assert.ok(issuePaths(validateScope({ sql: { server: "S", colour: "red" } })).length > 0);
  assert.ok(issuePaths(validateScope({ nonsense: {} })).length > 0);
});

test("a bad enum value is rejected", () => {
  assert.ok(issuePaths(validateScope({ logging: { level: "Loud" } })).includes("logging.level"));
  assert.ok(issuePaths(validateScope({ logging: { provider: "log4net" } })).includes("logging.provider"));
  assert.ok(issuePaths(validateScope({ storage: { mode: "azure" } })).includes("storage.mode"));
  assert.ok(issuePaths(validateScope({ sql: { authMode: "Kerberos" } })).includes("sql.authMode"));
});

test("port must be a whole number in 1-65535", () => {
  assert.ok(issuePaths(validateScope({ notifications: { smtp: { port: 0 } } })).includes("notifications.smtp.port"));
  assert.ok(issuePaths(validateScope({ notifications: { smtp: { port: 70000 } } })).includes("notifications.smtp.port"));
  assert.ok(issuePaths(validateScope({ notifications: { smtp: { port: 587.5 } } })).includes("notifications.smtp.port"));
  assert.equal(validateScope({ notifications: { smtp: { port: 65535 } } }).ok, true);
});

test("sinks must be non-empty and free of duplicates; recipients must look like emails", () => {
  assert.ok(issuePaths(validateScope({ logging: { sinks: [] } })).includes("logging.sinks"));
  assert.ok(issuePaths(validateScope({ logging: { sinks: ["console", "console"] } })).includes("logging.sinks"));
  assert.ok(
    issuePaths(validateScope({ notifications: { onSuccessRecipients: ["not-an-address"] } })).some((p) =>
      p.startsWith("notifications.onSuccessRecipients"),
    ),
  );
});

test("validateFile accepts defaults plus packages, and rejects a duplicate package name ignoring case", () => {
  assert.equal(validateFile({ defaults: validScope, packages: { LoadEmployees: { logging: { level: "Debug" } } } }).ok, true);
  const dup = validateFile({ packages: { LoadA: {}, loada: {} } });
  assert.equal(dup.ok, false);
});

test("mergeRowsToFile: null with no rows, defaults plus package overrides in ssisx's exact shape", () => {
  assert.equal(mergeRowsToFile([]), null);
  const merged = mergeRowsToFile([
    { package: "LoadReferenceData", settings: { storage: { mode: "s3" } } },
    { package: "", settings: { logging: { level: "Information" } } },
    { package: "LoadEmployees", settings: { sql: { authMode: "SqlServer", userId: "ssis_loader" } } },
  ]);
  assert.deepEqual(merged, {
    defaults: { logging: { level: "Information" } },
    packages: {
      LoadEmployees: { sql: { authMode: "SqlServer", userId: "ssis_loader" } },
      LoadReferenceData: { storage: { mode: "s3" } },
    },
  });
});

test("mergeRowsToFile omits the defaults key when only overrides exist, and the packages key when only the default exists", () => {
  assert.deepEqual(mergeRowsToFile([{ package: "P", settings: {} }]), { packages: { P: {} } });
  assert.deepEqual(mergeRowsToFile([{ package: "", settings: { logging: {} } }]), { defaults: { logging: {} } });
});

test("the merged file passes the same validator ssisx's shape is mirrored from", () => {
  const merged = mergeRowsToFile([
    { package: "", settings: validScope },
    { package: "LoadEmployees", settings: { logging: { level: "Debug" } } },
  ]);
  assert.equal(validateFile(merged).ok, true);
});

test("settingsArgs: --settings <path> only when a path is given", () => {
  assert.deepEqual(settingsArgs("D:\\out\\generate-settings.json"), ["--settings", "D:\\out\\generate-settings.json"]);
  assert.deepEqual(settingsArgs(null), []);
});

test("packageNameConflict finds a case-only clash and ignores an exact match (an update)", () => {
  assert.equal(packageNameConflict(["LoadEmployees"], "loadEmployees"), "LoadEmployees");
  assert.equal(packageNameConflict(["LoadEmployees"], "LoadEmployees"), null);
  assert.equal(packageNameConflict(["LoadEmployees"], "LoadReferenceData"), null);
});

const ws = {
  id: "ws1",
  name: "T",
  inputPath: "D:\\in",
  outputPath: "D:\\out",
  fillsPath: "D:\\fills",
  framework: "net10.0",
  createdAt: "",
  updatedAt: "",
} as unknown as Workspace;

test("buildCommands generate carries --settings <path> only when a settings path is passed", () => {
  const without = buildCommands(ws, "generate").find((c) => c.step === "generate")!;
  assert.equal(without.args.includes("--settings"), false);

  const withPath = buildCommands(ws, "generate", undefined, { settingsPath: "D:\\out\\generate-settings.json" })[0];
  const i = withPath.args.indexOf("--settings");
  assert.ok(i > 0);
  assert.equal(withPath.args[i + 1], "D:\\out\\generate-settings.json");
});

test("buildCommands generate without a settings path is identical to passing null", () => {
  const a = buildCommands(ws, "generate")[0].args;
  const b = buildCommands(ws, "generate", undefined, { settingsPath: null })[0].args;
  assert.deepEqual(a, b);
});

// ---- storage and notification switches added with the ssisx schema change ----

test("storage: useS3, serviceUrl, forcePathStyle and local folders are accepted", () => {
  assert.equal(validateScope({ storage: { useS3: false } }).ok, true);
  assert.equal(validateScope({ storage: { forcePathStyle: true } }).ok, true);
  assert.equal(validateScope({ storage: { serviceUrl: "https://s3.example.internal" } }).ok, true);
  assert.equal(validateScope({ storage: { local: { inputFolder: "D:/in" } } }).ok, true);
  assert.equal(validateScope({ storage: { local: { outputFolder: "D:/out" } } }).ok, true);
});

test("storage: useS3 and forcePathStyle must be booleans", () => {
  assert.ok(issuePaths(validateScope({ storage: { useS3: "true" } })).includes("storage.useS3"));
  assert.ok(issuePaths(validateScope({ storage: { forcePathStyle: 1 } })).includes("storage.forcePathStyle"));
});

test("storage: serviceUrl must be an absolute http or https URL", () => {
  assert.ok(issuePaths(validateScope({ storage: { serviceUrl: "ftp://x.example" } })).includes("storage.serviceUrl"));
  assert.ok(issuePaths(validateScope({ storage: { serviceUrl: "s3.example.internal" } })).includes("storage.serviceUrl"));
  assert.ok(issuePaths(validateScope({ storage: { serviceUrl: "not a url" } })).includes("storage.serviceUrl"));
});

test("storage: local accepts only inputFolder and outputFolder, strictly", () => {
  assert.ok(issuePaths(validateScope({ storage: { local: { inputFolder: "D:/in", extra: "x" } } })).length > 0);
  assert.ok(issuePaths(validateScope({ storage: { local: { inputFolder: "" } } })).includes("storage.local.inputFolder"));
});

test("notifications: sendEmail is accepted and must be a boolean", () => {
  assert.equal(validateScope({ notifications: { sendEmail: false } }).ok, true);
  assert.ok(issuePaths(validateScope({ notifications: { sendEmail: "yes" } })).includes("notifications.sendEmail"));
});

test("notifications: the old 'enabled' key is rejected by name, with a message pointing at sendEmail", () => {
  const r = validateScope({ notifications: { enabled: true } });
  assert.equal(r.ok, false);
  if (r.ok) return;
  assert.deepEqual(r.issues.map((i) => i.path), ["notifications.enabled"]);
  assert.match(r.issues[0].message, /renamed to "sendEmail"/);
});

test("notifications: 'enabled' is also rejected inside a whole file, in defaults and in a package override", () => {
  const inDefaults = validateFile({ defaults: { notifications: { enabled: false } } });
  assert.equal(inDefaults.ok, false);
  if (!inDefaults.ok) assert.deepEqual(inDefaults.issues.map((i) => i.path), ["defaults.notifications.enabled"]);
  const inPackage = validateFile({ packages: { LoadA: { notifications: { enabled: true } } } });
  assert.equal(inPackage.ok, false);
  if (!inPackage.ok) assert.deepEqual(inPackage.issues.map((i) => i.path), ["packages.LoadA.notifications.enabled"]);
});

test("the shipped example settings file (ssisx's own documented schema) is accepted by the server validator", () => {
  const path = fileURLToPath(new URL("../../../../SsisExtractor/docs/generate-settings.example.json", import.meta.url));
  const example: unknown = JSON.parse(readFileSync(path, "utf8"));
  const r = validateFile(example);
  assert.deepEqual(r.ok ? [] : r.issues, []);
  assert.equal(r.ok, true);
});
