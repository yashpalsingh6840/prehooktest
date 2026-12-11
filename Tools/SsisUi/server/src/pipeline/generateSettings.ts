import { z } from "zod";

// Pure validation and shaping for `ssisx generate --settings`. This file must NOT import the
// database, so the tests can exercise it without opening ssisui.db. The schema mirrors the ssisx
// reader in Tools/SsisExtractor/src/Ssis.Extract.Codegen/GenerateSettings.cs: same sections, same
// enums, same port range, and unknown keys rejected at every level.

export type SettingsIssue = { path: string; message: string };

export type ValidationResult<T> = { ok: true; data: T } | { ok: false; issues: SettingsIssue[] };

export type SettingsRow = { package: string; settings: object };

// Any key that names a password is refused, at any depth, before the rest of the file is read.
// Passwords are supplied at run time via User Secrets or environment variables, never stored here.
const SECRET_KEY = /pass(word)?|pwd/i;
const SECRET_MESSAGE =
  "secrets must never be stored here -- remove this key and supply the value via User Secrets or an environment variable on the generated package";

const text = z.string().trim().min(1, "must not be empty").max(500, "must be at most 500 characters");
const email = z
  .string()
  .trim()
  .min(1, "must not be empty")
  .max(254, "must be at most 254 characters")
  .refine((s) => s.includes("@"), "is not an email address");
const port = z
  .number({ invalid_type_error: "must be a whole number" })
  .int("must be a whole number")
  .min(1, "is out of range (1-65535)")
  .max(65535, "is out of range (1-65535)");
const httpUrl = text.refine((s) => {
  try {
    const u = new URL(s);
    return u.protocol === "http:" || u.protocol === "https:";
  } catch {
    return false;
  }
}, "must be an absolute http or https URL");
const logLevel = z.enum(["Trace", "Debug", "Information", "Warning", "Error", "Critical"]);

const loggingSchema = z
  .object({
    provider: z.enum(["ilogger", "serilog"]),
    sinks: z
      .array(z.enum(["console", "file"]), { invalid_type_error: "must be an array" })
      .min(1, "must not be empty (omit the key to use the default)")
      .refine((a) => new Set(a).size === a.length, "contains a duplicate sink"),
    filePath: text,
    level: logLevel,
    includeScopes: z.boolean(),
  })
  .partial()
  .strict();

const storageSchema = z
  .object({
    mode: z.enum(["local", "s3"]),
    bucket: text,
    region: text,
    prefix: text,
    useS3: z.boolean(),
    serviceUrl: httpUrl,
    forcePathStyle: z.boolean(),
    local: z
      .object({
        inputFolder: text,
        outputFolder: text,
      })
      .partial()
      .strict(),
  })
  .partial()
  .strict();

const sqlSchema = z
  .object({
    server: text,
    database: text,
    authMode: z.enum(["Windows", "SqlServer"]),
    userId: text,
    encrypt: z.boolean(),
    trustServerCertificate: z.boolean(),
  })
  .partial()
  .strict();

const smtpSchema = z
  .object({
    host: text,
    port,
    senderAddress: email,
    useSsl: z.boolean(),
  })
  .partial()
  .strict();

const notificationsSchema = z
  .object({
    sendEmail: z.boolean(),
    onSuccess: z.boolean(),
    onFailure: z.boolean(),
    onSuccessRecipients: z.array(email),
    onFailureRecipients: z.array(email),
    smtp: smtpSchema,
  })
  .partial()
  .strict();

// A zone id the runtime can resolve. Checked here with Intl so a typo is refused at save time, not at run time.
const timeZone = text.refine((s) => {
  try {
    new Intl.DateTimeFormat("en-US", { timeZone: s });
    return true;
  } catch {
    return false;
  }
}, "is not a time zone id (use e.g. America/Toronto or UTC)");

/** One scope: the workspace `defaults` block, or one `packages.<name>` override block. */
export const scopeSchema = z
  .object({
    logging: loggingSchema,
    storage: storageSchema,
    sql: sqlSchema,
    notifications: notificationsSchema,
    timeZone,
  })
  .partial()
  .strict();

export type GenerateSettingsScope = z.infer<typeof scopeSchema>;

const fileSchema = z
  .object({
    defaults: scopeSchema,
    packages: z.record(scopeSchema),
  })
  .partial()
  .strict();

export type GenerateSettingsFile = z.infer<typeof fileSchema>;

function findSecretKeys(value: unknown, at: string, out: SettingsIssue[]): void {
  if (Array.isArray(value)) {
    value.forEach((item, i) => findSecretKeys(item, `${at}[${i}]`, out));
    return;
  }
  if (value !== null && typeof value === "object") {
    for (const [key, child] of Object.entries(value)) {
      const childAt = at ? `${at}.${key}` : key;
      if (SECRET_KEY.test(key)) out.push({ path: childAt, message: SECRET_MESSAGE });
      findSecretKeys(child, childAt, out);
    }
  }
}

const RENAMED_ENABLED_MESSAGE =
  'renamed to "sendEmail" -- "enabled" is no longer accepted (it defaulted to true; sendEmail defaults to false, so a silent rename would change behaviour)';

// `notifications.enabled` was renamed to `sendEmail`. Refused by name, not as a generic unknown key, so the fix is obvious.
function findRenamedEnabled(value: unknown, at: string, out: SettingsIssue[]): void {
  if (Array.isArray(value)) {
    value.forEach((item, i) => findRenamedEnabled(item, `${at}[${i}]`, out));
    return;
  }
  if (value !== null && typeof value === "object") {
    for (const [key, child] of Object.entries(value)) {
      const childAt = at ? `${at}.${key}` : key;
      if (key === "notifications" && child !== null && typeof child === "object" && !Array.isArray(child) && "enabled" in child) {
        out.push({ path: `${childAt}.enabled`, message: RENAMED_ENABLED_MESSAGE });
      }
      findRenamedEnabled(child, childAt, out);
    }
  }
}

function joinPath(base: string, segments: (string | number)[]): string {
  return segments.reduce<string>((acc, seg) => {
    if (typeof seg === "number") return `${acc}[${seg}]`;
    return acc ? `${acc}.${seg}` : seg;
  }, base);
}

function toIssues(error: z.ZodError, base: string): SettingsIssue[] {
  return error.issues.map((issue) => ({
    path: joinPath(base, issue.path),
    message: issue.message,
  }));
}

function validateWith<S extends z.ZodTypeAny>(
  schema: S,
  input: unknown,
): ValidationResult<z.infer<S>> {
  const secrets: SettingsIssue[] = [];
  findSecretKeys(input, "", secrets);
  if (secrets.length > 0) return { ok: false, issues: secrets };
  const renamed: SettingsIssue[] = [];
  findRenamedEnabled(input, "", renamed);
  if (renamed.length > 0) return { ok: false, issues: renamed };
  const parsed = schema.safeParse(input);
  if (!parsed.success) return { ok: false, issues: toIssues(parsed.error, "") };
  return { ok: true, data: parsed.data };
}

/** Validates one scope (a workspace default or one package override) as sent by the UI. */
export function validateScope(input: unknown): ValidationResult<GenerateSettingsScope> {
  return validateWith(scopeSchema, input);
}

/** Validates a whole generate-settings file. Used for the shape check; the route only saves scopes. */
export function validateFile(input: unknown): ValidationResult<GenerateSettingsFile> {
  const result = validateWith(fileSchema, input);
  if (!result.ok) return result;
  const names = Object.keys(result.data.packages ?? {});
  const issues: SettingsIssue[] = [];
  names.forEach((name, i) => {
    if (!name.trim()) issues.push({ path: `packages[${i}]`, message: "a package name must not be empty" });
    const clash = names.find((other) => other !== name && other.toLowerCase() === name.toLowerCase());
    if (clash) issues.push({ path: `packages.${name}`, message: "duplicate package name (names are matched case-insensitively)" });
  });
  return issues.length > 0 ? { ok: false, issues } : result;
}

/** Empty string when valid, otherwise the reason. Names are trimmed before storage. */
export function packageNameProblem(name: string): string | null {
  const trimmed = name.trim();
  if (!trimmed) return "a package name must not be empty";
  if (trimmed.length > 200) return "a package name must be at most 200 characters";
  return null;
}

/**
 * The existing package name that differs from `name` only by case, if any. ssisx matches package
 * names case-insensitively and rejects the whole file when two collide, so such a save is refused.
 */
export function packageNameConflict(existing: string[], name: string): string | null {
  return existing.find((other) => other !== name && other.toLowerCase() === name.toLowerCase()) ?? null;
}

/**
 * Builds the file ssisx reads: `defaults` from the row with package '' and `packages` from the rest,
 * keyed by name in sorted order so the output is stable. Null when there are no rows at all.
 */
export function mergeRowsToFile(rows: SettingsRow[]): Record<string, unknown> | null {
  if (rows.length === 0) return null;
  const file: Record<string, unknown> = {};
  const defaults = rows.find((r) => r.package === "");
  if (defaults) file.defaults = defaults.settings;
  const overrides = rows
    .filter((r) => r.package !== "")
    .sort((a, b) => (a.package < b.package ? -1 : a.package > b.package ? 1 : 0));
  if (overrides.length > 0) {
    file.packages = Object.fromEntries(overrides.map((r) => [r.package, r.settings]));
  }
  return file;
}

/** The command-line arguments that hand a settings file to `ssisx generate`, or nothing. */
export function settingsArgs(filePath: string | null): string[] {
  return filePath ? ["--settings", filePath] : [];
}

// ---- SQL password (stored in SsisUi's local database only; see generateSettingsSql.ts) ----

export const SQL_PASSWORD_MAX = 256;

/**
 * Splits a PUT body into the settings scope and the optional password. The wrapper form is
 * `{ settings, sqlPassword? }`. A body with neither key is the older bare-scope shape, which still works.
 */
export function splitSaveBody(body: unknown): { settings: unknown; sqlPassword: unknown } {
  if (body !== null && typeof body === "object" && !Array.isArray(body) && ("settings" in body || "sqlPassword" in body)) {
    const b = body as Record<string, unknown>;
    return { settings: b.settings, sqlPassword: b.sqlPassword };
  }
  return { settings: body, sqlPassword: undefined };
}

/** Checks the optional password field. The message never includes the value. */
export function validateSqlPassword(input: unknown): { ok: true; value: string | undefined } | { ok: false; message: string } {
  if (input === undefined) return { ok: true, value: undefined };
  if (typeof input !== "string") return { ok: false, message: "must be a string" };
  if (input.length > SQL_PASSWORD_MAX) return { ok: false, message: `must be at most ${SQL_PASSWORD_MAX} characters` };
  return { ok: true, value: input };
}

export type SqlPasswordChange = { kind: "keep" } | { kind: "clear" } | { kind: "set"; value: string };

/** undefined keeps the stored value, '' clears it, anything else replaces it. */
export function sqlPasswordChange(input: string | undefined): SqlPasswordChange {
  if (input === undefined) return { kind: "keep" };
  if (input === "") return { kind: "clear" };
  return { kind: "set", value: input };
}

/** The shape the API returns for one row. The password itself is never part of it. */
export type ResponseRow = { package: string; settings: object; hasSqlPassword: boolean };

/** Builds the GET/PUT response from a stored row by naming each field, so no extra field can leak through. */
export function toResponseRow(row: { package: string; settings: object; hasSqlPassword: boolean }): ResponseRow {
  return { package: row.package, settings: row.settings, hasSqlPassword: row.hasSqlPassword === true };
}

/** The password for one package: its own row first, else the workspace default. Empty counts as unset. */
export function resolveSqlPassword(packagePassword: string | null, defaultPassword: string | null): string | null {
  if (packagePassword) return packagePassword;
  if (defaultPassword) return defaultPassword;
  return null;
}