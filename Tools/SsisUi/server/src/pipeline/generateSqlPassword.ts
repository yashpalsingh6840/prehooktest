import path from "node:path";
import type { Workspace } from "../routes/workspaces.js";
import { listPackages, outputFolderForStep } from "./commands.js";
import { sqlPasswordFor } from "./generateSettingsStore.js";
import { applySqlPasswordToUserSecrets } from "./userSecrets.js";

/**
 * After a successful generate: pushes each package's stored SQL password into that package's generated
 * project as User Secrets. Packages are the ones in scope for this run (or every extracted package when
 * the run has no package filter). Never throws, so it can never fail the run.
 */
export async function applySqlPasswordsAfterGenerate(
  ws: Workspace,
  onlyPackage: string | undefined,
  log: (line: string) => void,
): Promise<void> {
  try {
    const genDir = outputFolderForStep(ws, "generate");
    const packages = onlyPackage ? [onlyPackage] : listPackages(ws);
    for (const pkg of packages) {
      const value = sqlPasswordFor(ws.id, pkg);
      if (!value) continue;
      const csproj = path.join(genDir, pkg, `${pkg}.csproj`);
      await applySqlPasswordToUserSecrets({ packageName: pkg, csprojPath: csproj, value, log });
    }
  } catch {
    log(`\n[ssisui] SQL password step skipped: unexpected error\n`);
  }
}