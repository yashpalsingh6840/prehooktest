import { execFile } from "node:child_process";
import fs from "node:fs/promises";

// Applies the SQL password to a generated package's .NET User Secrets, so the generated app reads it
// as TargetDatabase:Password. This file never imports the database. The value only ever travels as a
// discrete argv element; no shell is involved, and no log line includes the value or the command line.

export const SQL_PASSWORD_SECRET_KEY = "TargetDatabase:Password";

/** True when a generated .csproj declares a non-empty UserSecretsId (EtlHost needs it for AddUserSecrets). */
export function hasUserSecretsId(csprojText: string): boolean {
  return /<UserSecretsId>\s*[^<\s][^<]*<\/UserSecretsId>/.test(csprojText);
}

export type UserSecretsSetCommand = {
  command: string;
  args: string[];
  /** For display only. The value is replaced, so the redacted string is safe to log. */
  redacted: string;
};

/** The `dotnet user-secrets set` invocation. The value is one argv element and nothing else. */
export function buildUserSecretsSetCommand(csprojPath: string, value: string): UserSecretsSetCommand {
  return {
    command: "dotnet",
    args: ["user-secrets", "set", SQL_PASSWORD_SECRET_KEY, value, "--project", csprojPath],
    redacted: `dotnet user-secrets set ${SQL_PASSWORD_SECRET_KEY} <redacted> --project ${csprojPath}`,
  };
}

/**
 * Applies the password to one generated package. Never throws, and never reports a failure as a
 * thrown error, so a bad secret cannot fail the generate run. Every message is written through `log`.
 */
export async function applySqlPasswordToUserSecrets(opts: {
  packageName: string;
  csprojPath: string;
  value: string;
  log: (line: string) => void;
}): Promise<void> {
  const { packageName, csprojPath, value, log } = opts;
  let csprojText: string;
  try {
    csprojText = await fs.readFile(csprojPath, "utf8");
  } catch {
    log(`\n[ssisui] No generated project for ${packageName} - password not applied\n`);
    return;
  }
  if (!hasUserSecretsId(csprojText)) {
    log(`\n[ssisui] No UserSecretsId in ${packageName} csproj - password not applied\n`);
    return;
  }

  const cmd = buildUserSecretsSetCommand(csprojPath, value);
  await new Promise<void>((resolve) => {
    execFile(cmd.command, cmd.args, { windowsHide: true, timeout: 120_000 }, (err) => {
      if (!err) {
        log(`\n[ssisui] Applied SQL password to user-secrets for ${packageName}\n`);
      } else {
        // Only the exit code is reported. err.message would contain the command line, value included.
        const code = (err as { code?: unknown }).code;
        log(`\n[ssisui] Could not apply SQL password to user-secrets for ${packageName} (${typeof code === "number" ? `dotnet exit ${code}` : "dotnet did not run"})\n`);
      }
      resolve();
    });
  });
}