import fs from "node:fs";
import path from "node:path";
import { spawn } from "node:child_process";
import type { Workspace } from "../routes/workspaces.js";

// Database settings for Benchmark runs. The generated exes read their connection
// from appsettings.json plus the TARGETDATABASE__* environment variables, so the
// UI just fills those in for the run. The password lives ONLY in this process's
// memory: never written to disk, the workspace database or a run log, and gone
// when the server restarts.

export type DbConnection = {
  server?: string;
  database?: string;
  user?: string;
  password: string;
};

const store = new Map<string, DbConnection>();

export function setDbConnection(workspaceId: string, c: DbConnection): void {
  store.set(workspaceId, c);
}
export function clearDbConnection(workspaceId: string): void {
  store.delete(workspaceId);
}
export function getDbConnection(workspaceId: string): DbConnection | undefined {
  return store.get(workspaceId);
}

function readJson(file: string): any {
  try {
    return JSON.parse(fs.readFileSync(file, "utf8").replace(/^﻿/, ""));
  } catch {
    return null;
  }
}

function genDir(ws: Pick<Workspace, "outputPath">): string {
  return path.join(ws.outputPath, "gen", "generate");
}

function packageDirs(ws: Pick<Workspace, "outputPath">): string[] {
  const root = genDir(ws);
  try {
    return fs
      .readdirSync(root, { withFileTypes: true })
      .filter((d) => d.isDirectory() && fs.existsSync(path.join(root, d.name, "appsettings.json")))
      .map((d) => path.join(root, d.name));
  } catch {
    return [];
  }
}

/** Values the generated config already carries, used to prefill the form. */
export function readDbDefaults(ws: Pick<Workspace, "outputPath">): {
  server: string;
  database: string;
  user: string;
} {
  const shared = readJson(path.join(genDir(ws), "Shared", "appsettings.Shared.json"));
  let server = shared?.TargetDatabase?.Server ?? "";
  let database = shared?.TargetDatabase?.Database ?? "";
  let user = "";
  for (const dir of packageDirs(ws)) {
    const cfg = readJson(path.join(dir, "appsettings.json"));
    const t = cfg?.TargetDatabase;
    if (!t) continue;
    server ||= t.Server ?? "";
    database ||= t.Database ?? "";
    user ||= t.UserId ?? "";
    if (user) break;
  }
  return { server, database, user };
}

/** Names of every SecondaryConnections:<name> entry across the generated packages. */
export function secondaryConnectionNames(ws: Pick<Workspace, "outputPath">): string[] {
  const names = new Set<string>();
  for (const dir of packageDirs(ws)) {
    const cfg = readJson(path.join(dir, "appsettings.json"));
    for (const k of Object.keys(cfg?.SecondaryConnections ?? {})) names.add(k);
  }
  return [...names];
}

/**
 * Environment overrides for a run, or {} when no connection was entered. The
 * password also goes to every secondary connection (same SQL login assumed);
 * server/database overrides apply to the primary connection only.
 */
export function buildDbEnv(ws: Pick<Workspace, "id" | "outputPath">): Record<string, string> {
  const c = store.get(ws.id);
  if (!c) return {};
  const env: Record<string, string> = { TARGETDATABASE__PASSWORD: c.password };
  if (c.server) env.TARGETDATABASE__SERVER = c.server;
  if (c.database) env.TARGETDATABASE__DATABASE = c.database;
  if (c.user) {
    env.TARGETDATABASE__USERID = c.user;
    env.TARGETDATABASE__AUTHMODE = "SqlServer";
  }
  for (const name of secondaryConnectionNames(ws)) {
    env[`SECONDARYCONNECTIONS__${name}__PASSWORD`] = c.password;
    if (c.user) env[`SECONDARYCONNECTIONS__${name}__USERID`] = c.user;
  }
  return env;
}

const TEST_SCRIPT = `
$cs = "Server=$env:T_SERVER;Database=$env:T_DB;User Id=$env:T_USER;Password=$env:T_PWD;Encrypt=True;TrustServerCertificate=True;Connect Timeout=8"
try {
  Add-Type -AssemblyName System.Data
  $c = New-Object System.Data.SqlClient.SqlConnection $cs
  $c.Open(); $cmd = $c.CreateCommand(); $cmd.CommandText = 'SELECT 1'; [void]$cmd.ExecuteScalar(); $c.Close()
  Write-Output 'OK'
} catch { Write-Output ('FAIL: ' + $_.Exception.InnerException.Message + ' ' + $_.Exception.Message); exit 1 }
`;

/** Opens a connection with the given values; resolves with ok + a short message. */
export function testDbConnection(c: DbConnection): Promise<{ ok: boolean; message: string }> {
  return new Promise((resolve) => {
    const child = spawn(
      "powershell.exe",
      ["-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", TEST_SCRIPT],
      {
        windowsHide: true,
        env: {
          ...process.env,
          T_SERVER: c.server ?? "",
          T_DB: c.database || "master",
          T_USER: c.user ?? "",
          T_PWD: c.password,
        },
      },
    );
    let out = "";
    child.stdout?.on("data", (d) => (out += d.toString()));
    child.stderr?.on("data", (d) => (out += d.toString()));
    const timer = setTimeout(() => {
      child.kill();
      resolve({ ok: false, message: "Timed out connecting (15 s)." });
    }, 15000);
    child.on("close", () => {
      clearTimeout(timer);
      const text = out.trim();
      // Never echo the password back, even inside a driver error message.
      const safe = c.password ? text.split(c.password).join("***") : text;
      resolve(text.startsWith("OK") ? { ok: true, message: "Connected." } : { ok: false, message: safe || "Could not connect." });
    });
  });
}
