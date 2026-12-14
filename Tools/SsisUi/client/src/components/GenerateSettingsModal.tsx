import { useEffect, useMemo, useState, type ReactNode } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import {
  deleteGenerateSettings,
  getExtractedPackages,
  getGenerateSettings,
  saveGenerateSettings,
  type GenerateSettingsRow,
  type GenerateSettingsScope,
  type Workspace,
} from "../api/client";
import Select from "./Select";

/**
 * Settings for `ssisx generate`: logging, storage, the SQL connection and email notifications,
 * for the workspace default or for one package. Every field is optional. An empty field means
 * "inherit" (the workspace default, or the ssisx default), so only what is actually set is saved.
 *
 * The SQL password is the only secret kept: it lives in SsisUi's local database and is applied to each
 * generated package's User Secrets after a successful generate. It never reaches a settings or generated file.
 */

const LEVELS = ["Trace", "Debug", "Information", "Warning", "Error", "Critical"] as const;
const SINKS = ["console", "file"] as const;

/** Flat, string-valued form model: an empty string means "not set at this scope". */
type Form = {
  timeZone: string;
  provider: string;
  sinks: string[];
  filePath: string;
  level: string;
  includeScopes: string;
  mode: string;
  bucket: string;
  region: string;
  prefix: string;
  useS3: string;
  serviceUrl: string;
  forcePathStyle: string;
  localInputFolder: string;
  localOutputFolder: string;
  server: string;
  database: string;
  authMode: string;
  userId: string;
  encrypt: string;
  trustServerCertificate: string;
  sendEmail: string;
  onSuccess: string;
  onFailure: string;
  onSuccessRecipients: string;
  onFailureRecipients: string;
  smtpHost: string;
  smtpPort: string;
  smtpSender: string;
  smtpUseSsl: string;
};

const EMPTY_FORM: Form = {
  timeZone: "", provider: "", sinks: [], filePath: "", level: "", includeScopes: "",
  mode: "", bucket: "", region: "", prefix: "",
  useS3: "", serviceUrl: "", forcePathStyle: "", localInputFolder: "", localOutputFolder: "",
  server: "", database: "", authMode: "", userId: "", encrypt: "", trustServerCertificate: "",
  sendEmail: "", onSuccess: "", onFailure: "", onSuccessRecipients: "", onFailureRecipients: "",
  smtpHost: "", smtpPort: "", smtpSender: "", smtpUseSsl: "",
};

const boolToText = (v: boolean | undefined) => (v === undefined ? "" : v ? "true" : "false");
const textToBool = (v: string) => (v === "" ? undefined : v === "true");
const textOrUndef = (v: string) => (v.trim() === "" ? undefined : v.trim());
const listOrUndef = (v: string) => {
  const items = v.split(/[\s,;]+/).map((s) => s.trim()).filter(Boolean);
  return items.length > 0 ? items : undefined;
};
/** A whole number becomes a number; anything else is sent as typed so the server reports it. */
const numOrUndef = (v: string): number | undefined => {
  const t = v.trim();
  if (t === "") return undefined;
  return /^-?\d+$/.test(t) ? Number(t) : (t as unknown as number);
};

function formFrom(s: GenerateSettingsScope | undefined): Form {
  return {
    timeZone: s?.timeZone ?? "",
    provider: s?.logging?.provider ?? "",
    sinks: s?.logging?.sinks ? [...s.logging.sinks] : [],
    filePath: s?.logging?.filePath ?? "",
    level: s?.logging?.level ?? "",
    includeScopes: boolToText(s?.logging?.includeScopes),
    mode: s?.storage?.mode ?? "",
    bucket: s?.storage?.bucket ?? "",
    region: s?.storage?.region ?? "",
    prefix: s?.storage?.prefix ?? "",
    useS3: boolToText(s?.storage?.useS3),
    serviceUrl: s?.storage?.serviceUrl ?? "",
    forcePathStyle: boolToText(s?.storage?.forcePathStyle),
    localInputFolder: s?.storage?.local?.inputFolder ?? "",
    localOutputFolder: s?.storage?.local?.outputFolder ?? "",
    server: s?.sql?.server ?? "",
    database: s?.sql?.database ?? "",
    authMode: s?.sql?.authMode ?? "",
    userId: s?.sql?.userId ?? "",
    encrypt: boolToText(s?.sql?.encrypt),
    trustServerCertificate: boolToText(s?.sql?.trustServerCertificate),
    sendEmail: boolToText(s?.notifications?.sendEmail),
    onSuccess: boolToText(s?.notifications?.onSuccess),
    onFailure: boolToText(s?.notifications?.onFailure),
    onSuccessRecipients: (s?.notifications?.onSuccessRecipients ?? []).join("\n"),
    onFailureRecipients: (s?.notifications?.onFailureRecipients ?? []).join("\n"),
    smtpHost: s?.notifications?.smtp?.host ?? "",
    smtpPort: s?.notifications?.smtp?.port !== undefined ? String(s.notifications.smtp.port) : "",
    smtpSender: s?.notifications?.smtp?.senderAddress ?? "",
    smtpUseSsl: boolToText(s?.notifications?.smtp?.useSsl),
  };
}

/** Drops unset keys; a section with nothing set is left out entirely. */
function compact<T extends object>(o: T): T | undefined {
  const entries = Object.entries(o).filter(([, v]) => v !== undefined);
  return entries.length > 0 ? (Object.fromEntries(entries) as T) : undefined;
}

function scopeFrom(f: Form): GenerateSettingsScope {
  const smtp = compact({
    host: textOrUndef(f.smtpHost),
    port: numOrUndef(f.smtpPort),
    senderAddress: textOrUndef(f.smtpSender),
    useSsl: textToBool(f.smtpUseSsl),
  });
  const scope = {
    timeZone: textOrUndef(f.timeZone),
    logging: compact({
      provider: textOrUndef(f.provider),
      sinks: f.sinks.length > 0 ? f.sinks : undefined,
      filePath: textOrUndef(f.filePath),
      level: textOrUndef(f.level),
      includeScopes: textToBool(f.includeScopes),
    }),
    storage: compact({
      mode: textOrUndef(f.mode),
      bucket: textOrUndef(f.bucket),
      region: textOrUndef(f.region),
      prefix: textOrUndef(f.prefix),
      useS3: textToBool(f.useS3),
      serviceUrl: textOrUndef(f.serviceUrl),
      forcePathStyle: textToBool(f.forcePathStyle),
      local: compact({
        inputFolder: textOrUndef(f.localInputFolder),
        outputFolder: textOrUndef(f.localOutputFolder),
      }),
    }),
    sql: compact({
      server: textOrUndef(f.server),
      database: textOrUndef(f.database),
      authMode: textOrUndef(f.authMode),
      userId: textOrUndef(f.userId),
      encrypt: textToBool(f.encrypt),
      trustServerCertificate: textToBool(f.trustServerCertificate),
    }),
    notifications: compact({
      sendEmail: textToBool(f.sendEmail),
      onSuccess: textToBool(f.onSuccess),
      onFailure: textToBool(f.onFailure),
      onSuccessRecipients: listOrUndef(f.onSuccessRecipients),
      onFailureRecipients: listOrUndef(f.onFailureRecipients),
      smtp,
    }),
  };
  // The select inputs only offer valid enum values, and the server re-validates every save, so the cast is safe.
  return (compact(scope) ?? {}) as GenerateSettingsScope;
}

const field = "w-full rounded border border-gray-300 px-2 py-1 text-sm";

/** The browser's own zone list (IANA ids), plus UTC. Falls back to a short list on an old browser. */
const TIME_ZONES: string[] = (() => {
  try {
    const all = (Intl as unknown as { supportedValuesOf?: (k: string) => string[] }).supportedValuesOf?.("timeZone");
    if (all && all.length > 0) return ["UTC", ...all.filter((z) => z !== "UTC")];
  } catch {
    // fall through
  }
  return ["UTC", "America/Toronto", "America/New_York", "America/Chicago", "America/Los_Angeles", "Europe/London", "Europe/Berlin", "Asia/Kolkata", "Asia/Tokyo", "Australia/Sydney"];
})();

function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <details className="rounded border border-gray-200 px-3 py-2" open={title === "Logging"}>
      <summary className="cursor-pointer select-none text-sm font-medium text-gray-700">{title}</summary>
      <div className="mt-2 space-y-2">{children}</div>
    </details>
  );
}

export default function GenerateSettingsModal({ workspace, onClose }: { workspace: Workspace; onClose: () => void }) {
  const qc = useQueryClient();
  const rowsQ = useQuery({
    queryKey: ["generate-settings", workspace.id],
    queryFn: () => getGenerateSettings(workspace.id),
  });
  const pkgsQ = useQuery({
    queryKey: ["extracted-packages", workspace.id],
    queryFn: () => getExtractedPackages(workspace.id),
  });

  const rows: GenerateSettingsRow[] = rowsQ.data ?? [];
  const rowFor = (pkg: string) => rows.find((r) => r.package === pkg);

  // '' is the workspace default. Packages come from Extract's output, plus any already saved.
  const packageNames = useMemo(() => {
    const names = new Set<string>([...(pkgsQ.data?.packages ?? []), ...rows.map((r) => r.package).filter(Boolean)]);
    return [...names].sort((a, b) => a.localeCompare(b));
  }, [pkgsQ.data, rowsQ.data]); // eslint-disable-line react-hooks/exhaustive-deps

  const [selected, setSelected] = useState("");
  const [form, setForm] = useState<Form>(EMPTY_FORM);
  const [msg, setMsg] = useState<{ ok: boolean; text: string } | null>(null);
  const [busy, setBusy] = useState(false);
  // The SQL password is typed here, never kept in the form. Blank means keep the stored value on save.
  const [pw, setPw] = useState("");
  const [clearPw, setClearPw] = useState(false);
  useEffect(() => {
    setPw("");
    setClearPw(false);
  }, [selected]);

  // Load the chosen scope's saved values whenever the selection or the saved rows change.
  useEffect(() => {
    setForm(formFrom(rowFor(selected)?.settings));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [selected, rowsQ.data]);

  // What an empty field inherits: the workspace default's value when editing a package.
  const inherited = useMemo(() => formFrom(rows.find((r) => r.package === "")?.settings), [rowsQ.data]); // eslint-disable-line react-hooks/exhaustive-deps

  const hint = (key: keyof Form): string => {
    const value = inherited[key];
    const shown = Array.isArray(value) ? value.join(", ") : value;
    if (selected === "") return "ssisx default";
    return shown ? `inherits ${shown}` : "inherits ssisx default";
  };

  // The mode that applies: this scope's own choice, else (when editing a package) the workspace default's.
  const effectiveMode = form.mode || (selected === "" ? "" : inherited.mode);
  // Folder fields: a blank default means "from the SSIS package", which is clearer than "ssisx default".
  const folderHint = (key: keyof Form): string => (selected === "" ? "from the SSIS package" : hint(key));
  // Environment switches: "inherit" is the ssisx default (off) on the default scope, else the workspace default's value.
  const inheritSwitch = (key: keyof Form): string => {
    if (selected === "") return "Inherit (default off)";
    return `Inherit (${inherited[key] === "true" ? "on" : "off"} from workspace default)`;
  };

  const set = <K extends keyof Form>(key: K, value: Form[K]) => setForm((f) => ({ ...f, [key]: value }));
  const toggleSink = (sink: string) =>
    setForm((f) => ({
      ...f,
      sinks: f.sinks.includes(sink) ? f.sinks.filter((s) => s !== sink) : [...f.sinks, sink],
    }));

  const run = async (fn: () => Promise<void>) => {
    setBusy(true);
    setMsg(null);
    try {
      await fn();
    } catch (e) {
      setMsg({ ok: false, text: e instanceof Error ? e.message : String(e) });
    } finally {
      setBusy(false);
    }
  };

  const scopeName = selected === "" ? "Workspace default" : selected;

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/30" onClick={onClose}>
      <div
        className="flex max-h-[90vh] flex-col rounded-lg bg-white p-4 shadow-xl"
        style={{ width: 560, maxWidth: "94vw" }}
        onClick={(e) => e.stopPropagation()}
      >
        <h3 className="mb-1 text-base font-semibold text-gray-800">Generate settings</h3>
        <p className="mb-3 text-xs text-gray-500">
          Settings files and generated files never contain a password. The only secret kept is the SQL password under
          SQL connection, in SsisUi's local database.
          An empty field inherits its value (the workspace default, or the ssisx default).
        </p>

        <label className="mb-3 block text-xs text-gray-600">
          Editing
          <Select className={field} value={selected} onChange={(e) => setSelected(e.target.value)}>
            <option value="">Workspace default</option>
            {packageNames.map((p) => (
              <option key={p} value={p}>
                {p}
                {rowFor(p) ? " (has settings)" : ""}
              </option>
            ))}
          </Select>
        </label>

        <div className="min-h-0 flex-1 space-y-2 overflow-y-auto pr-1">
          <Section title="Logging">
            <label className="block text-xs text-gray-600">
              Provider
              <Select className={field} value={form.provider} onChange={(e) => set("provider", e.target.value)}>
                <option value="">{hint("provider")}</option>
                <option value="ilogger">ilogger</option>
                <option value="serilog">serilog</option>
              </Select>
            </label>
            <div className="text-xs text-gray-600">
              Sinks <span className="text-gray-400">({hint("sinks")})</span>
              <div className="mt-1 flex gap-4">
                {SINKS.map((s) => (
                  <label key={s} className="flex items-center gap-1">
                    <input type="checkbox" checked={form.sinks.includes(s)} onChange={() => toggleSink(s)} />
                    {s}
                  </label>
                ))}
              </div>
            </div>
            <label className="block text-xs text-gray-600">
              File path
              <input className={field} value={form.filePath} placeholder={hint("filePath")} onChange={(e) => set("filePath", e.target.value)} />
            </label>
            <label className="block text-xs text-gray-600">
              Level
              <Select className={field} value={form.level} onChange={(e) => set("level", e.target.value)}>
                <option value="">{hint("level")}</option>
                {LEVELS.map((l) => (
                  <option key={l} value={l}>
                    {l}
                  </option>
                ))}
              </Select>
            </label>
            <label className="block text-xs text-gray-600">
              Include scopes
              <Select className={field} value={form.includeScopes} onChange={(e) => set("includeScopes", e.target.value)}>
                <option value="">{hint("includeScopes")}</option>
                <option value="true">Yes</option>
                <option value="false">No</option>
              </Select>
            </label>
          </Section>

          <Section title="Storage">
            <label className="block text-xs text-gray-600">
              Mode
              <Select className={field} value={form.mode} onChange={(e) => set("mode", e.target.value)}>
                <option value="">{hint("mode")}</option>
                <option value="local">local</option>
                <option value="s3">s3</option>
              </Select>
            </label>

            {effectiveMode === "local" && (
              <>
                <label className="block text-xs text-gray-600">
                  Input folder
                  <input className={field} value={form.localInputFolder} placeholder={folderHint("localInputFolder")} onChange={(e) => set("localInputFolder", e.target.value)} />
                </label>
                <label className="block text-xs text-gray-600">
                  Output folder
                  <input className={field} value={form.localOutputFolder} placeholder={folderHint("localOutputFolder")} onChange={(e) => set("localOutputFolder", e.target.value)} />
                </label>
                <p className="text-xs text-gray-400">Blank = folders from the SSIS package</p>
              </>
            )}

            {effectiveMode === "s3" && (
              <>
                <label className="block text-xs text-gray-600">
                  Bucket
                  <input className={field} value={form.bucket} placeholder={hint("bucket")} onChange={(e) => set("bucket", e.target.value)} />
                </label>
                <label className="block text-xs text-gray-600">
                  Region
                  <input className={field} value={form.region} placeholder={hint("region")} onChange={(e) => set("region", e.target.value)} />
                </label>
                <label className="block text-xs text-gray-600">
                  Service URL
                  <input className={field} value={form.serviceUrl} placeholder={hint("serviceUrl")} onChange={(e) => set("serviceUrl", e.target.value)} />
                </label>
                <p className="text-xs text-gray-400">Leave blank for AWS. Set for S3-compatible storage such as MinIO</p>
                <label className="block text-xs text-gray-600">
                  Path-style addressing
                  <Select className={field} value={form.forcePathStyle} onChange={(e) => set("forcePathStyle", e.target.value)}>
                    <option value="">{hint("forcePathStyle")}</option>
                    <option value="true">Yes</option>
                    <option value="false">No</option>
                  </Select>
                </label>
                <label className="block text-xs text-gray-600">
                  Prefix
                  <input className={field} value={form.prefix} placeholder={hint("prefix")} onChange={(e) => set("prefix", e.target.value)} />
                </label>
                <p className="text-xs text-gray-400">Credentials come from environment variables / the AWS credential chain, never stored here</p>
              </>
            )}

            {effectiveMode !== "local" && effectiveMode !== "s3" && (
              <p className="text-xs text-gray-500">Choose local or s3 above to show that mode's fields. Blank inherits the ssisx default.</p>
            )}

            <div className="space-y-1 rounded bg-gray-50 p-2">
              <div className="text-xs font-medium text-gray-700">Environment switches</div>
              <label className="block text-xs text-gray-600">
                Use S3 at runtime
                <Select className={field} value={form.useS3} onChange={(e) => set("useS3", e.target.value)}>
                  <option value="">{inheritSwitch("useS3")}</option>
                  <option value="false">Off</option>
                  <option value="true">On</option>
                </Select>
              </label>
              <p className="text-xs text-gray-400">Default off. Turn on in upper environments - also settable via Storage__UseS3=true</p>
            </div>
          </Section>

          <Section title="Time zone">
            <label className="block text-xs text-gray-600">
              Time zone for GETDATE()
              <input
                className={field}
                list="generate-time-zones"
                value={form.timeZone}
                placeholder="machine zone (leave blank to keep it)"
                onChange={(e) => set("timeZone", e.target.value)}
              />
              <datalist id="generate-time-zones">
                {TIME_ZONES.map((z) => (
                  <option key={z} value={z} />
                ))}
              </datalist>
            </label>
            <p className="text-xs text-gray-400">
              Packages that call GETDATE() get this zone (written as Package:TimeZoneId; editable later in appsettings.json).
              GETUTCDATE() and the audit stamps stay UTC, as in SSIS.
            </p>
          </Section>

          <Section title="SQL connection">
            <label className="block text-xs text-gray-600">
              Server
              <input className={field} value={form.server} placeholder={hint("server")} onChange={(e) => set("server", e.target.value)} />
            </label>
            <label className="block text-xs text-gray-600">
              Database
              <input className={field} value={form.database} placeholder={hint("database")} onChange={(e) => set("database", e.target.value)} />
            </label>
            <label className="block text-xs text-gray-600">
              Authentication
              <Select className={field} value={form.authMode} onChange={(e) => set("authMode", e.target.value)}>
                <option value="">{hint("authMode")}</option>
                <option value="Windows">Windows</option>
                <option value="SqlServer">SQL Server login</option>
              </Select>
            </label>
            <label className="block text-xs text-gray-600">
              User
              <input className={field} value={form.userId} placeholder={hint("userId")} onChange={(e) => set("userId", e.target.value)} />
            </label>
            {/* Hidden only for an explicit Windows login; "ssisx default" may well be SQL login, so keep it visible. */}
            {(form.authMode || inherited.authMode) !== "Windows" && (
              <div className="space-y-1">
                <label className="block text-xs text-gray-600">
                  Password
                  <input
                    type="password"
                    autoComplete="new-password"
                    className={field}
                    value={pw}
                    placeholder={rowFor(selected)?.hasSqlPassword ? "unchanged" : ""}
                    onChange={(e) => {
                      setPw(e.target.value);
                      setClearPw(false);
                    }}
                  />
                </label>
                <div className="flex items-center gap-2">
                  <button
                    type="button"
                    className="rounded border border-gray-300 px-2 py-0.5 text-xs text-gray-600 hover:bg-gray-50 disabled:opacity-50"
                    disabled={busy || (!rowFor(selected)?.hasSqlPassword && pw === "")}
                    onClick={() => {
                      setPw("");
                      setClearPw(true);
                    }}
                  >
                    Clear password
                  </button>
                  {clearPw && <span className="text-xs text-amber-700">Will be cleared on save.</span>}
                </div>
                <p className="text-xs text-gray-400">Stored in SsisUi's local database. Never written to generated files or settings.</p>
              </div>
            )}
            <label className="block text-xs text-gray-600">
              Encrypt
              <Select className={field} value={form.encrypt} onChange={(e) => set("encrypt", e.target.value)}>
                <option value="">{hint("encrypt")}</option>
                <option value="true">Yes</option>
                <option value="false">No</option>
              </Select>
            </label>
            <label className="block text-xs text-gray-600">
              Trust server certificate
              <Select
                className={field}
                value={form.trustServerCertificate}
                onChange={(e) => set("trustServerCertificate", e.target.value)}
              >
                <option value="">{hint("trustServerCertificate")}</option>
                <option value="true">Yes</option>
                <option value="false">No</option>
              </Select>
            </label>
          </Section>

          <Section title="Email notifications">
            <div className="space-y-1 rounded bg-gray-50 p-2">
              <div className="text-xs font-medium text-gray-700">Environment switches</div>
              <label className="block text-xs text-gray-600">
                Send email
                <Select className={field} value={form.sendEmail} onChange={(e) => set("sendEmail", e.target.value)}>
                  <option value="">{inheritSwitch("sendEmail")}</option>
                  <option value="false">Off</option>
                  <option value="true">On</option>
                </Select>
              </label>
              <p className="text-xs text-gray-400">Default off so lower environments never send mail. Also settable via Notification__SendEmail=true</p>
            </div>
            <label className="block text-xs text-gray-600">
              Notify on success
              <Select className={field} value={form.onSuccess} onChange={(e) => set("onSuccess", e.target.value)}>
                <option value="">{hint("onSuccess")}</option>
                <option value="true">Yes</option>
                <option value="false">No</option>
              </Select>
            </label>
            <label className="block text-xs text-gray-600">
              Success recipients (one per line or comma-separated)
              <textarea
                className={field}
                rows={2}
                value={form.onSuccessRecipients}
                placeholder={hint("onSuccessRecipients")}
                onChange={(e) => set("onSuccessRecipients", e.target.value)}
              />
            </label>
            <label className="block text-xs text-gray-600">
              Notify on failure
              <Select className={field} value={form.onFailure} onChange={(e) => set("onFailure", e.target.value)}>
                <option value="">{hint("onFailure")}</option>
                <option value="true">Yes</option>
                <option value="false">No</option>
              </Select>
            </label>
            <label className="block text-xs text-gray-600">
              Failure recipients (one per line or comma-separated)
              <textarea
                className={field}
                rows={2}
                value={form.onFailureRecipients}
                placeholder={hint("onFailureRecipients")}
                onChange={(e) => set("onFailureRecipients", e.target.value)}
              />
            </label>
            <label className="block text-xs text-gray-600">
              SMTP host
              <input className={field} value={form.smtpHost} placeholder={hint("smtpHost")} onChange={(e) => set("smtpHost", e.target.value)} />
            </label>
            <label className="block text-xs text-gray-600">
              SMTP port (1-65535)
              <input className={field} value={form.smtpPort} placeholder={hint("smtpPort")} onChange={(e) => set("smtpPort", e.target.value)} />
            </label>
            <label className="block text-xs text-gray-600">
              Sender address
              <input className={field} value={form.smtpSender} placeholder={hint("smtpSender")} onChange={(e) => set("smtpSender", e.target.value)} />
            </label>
            <label className="block text-xs text-gray-600">
              Use SSL
              <Select className={field} value={form.smtpUseSsl} onChange={(e) => set("smtpUseSsl", e.target.value)}>
                <option value="">{hint("smtpUseSsl")}</option>
                <option value="true">Yes</option>
                <option value="false">No</option>
              </Select>
            </label>
          </Section>
        </div>

        {msg && <p className={`mt-3 whitespace-pre-wrap text-xs ${msg.ok ? "text-green-700" : "text-red-700"}`}>{msg.text}</p>}
        {!msg && rowFor(selected) && (
          <p className="mt-3 text-xs text-green-700">
            {scopeName} has saved settings{rowFor(selected)?.hasSqlPassword ? " and a SQL password" : ""}.
          </p>
        )}

        <div className="mt-4 flex flex-wrap justify-end gap-2">
          <button
            className="mr-auto rounded border border-gray-300 px-3 py-1 text-xs text-gray-600 hover:bg-gray-50 disabled:opacity-50"
            disabled={busy}
            onClick={() =>
              run(async () => {
                await deleteGenerateSettings(workspace.id, selected);
                await qc.invalidateQueries({ queryKey: ["generate-settings", workspace.id] });
                setForm(EMPTY_FORM);
                setMsg({ ok: true, text: selected === "" ? "Workspace default cleared." : `${selected} now inherits the default.` });
              })
            }
          >
            {selected === "" ? "Reset to default" : "Remove override"}
          </button>
          <button
            className="rounded border border-blue-500 bg-white px-3 py-1 text-sm font-medium text-blue-700 hover:bg-blue-50 disabled:opacity-50"
            disabled={busy}
            onClick={() =>
              run(async () => {
                // undefined keeps the stored password, "" clears it, anything typed replaces it.
                const sqlPassword = clearPw ? "" : pw !== "" ? pw : undefined;
                await saveGenerateSettings(workspace.id, selected, scopeFrom(form), sqlPassword);
                setPw("");
                setClearPw(false);
                await qc.invalidateQueries({ queryKey: ["generate-settings", workspace.id] });
                setMsg({ ok: true, text: `Saved ${scopeName}.` });
              })
            }
          >
            Save
          </button>
          <button className="rounded px-3 py-1 text-sm text-gray-600 hover:bg-gray-100" onClick={onClose}>
            Close
          </button>
        </div>
      </div>
    </div>
  );
}
