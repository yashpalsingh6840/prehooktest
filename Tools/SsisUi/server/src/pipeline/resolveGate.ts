import type { RefreshState } from "./summaryRefresh.js";
import type { ResolveFinding } from "./resolveContext.js";
import type { ResolvePhase } from "./resolveInstructions.js";

// Planning is only useful once the findings are current and every finding that needs an AI review
// has one. Otherwise the plan is mostly "rerun-review" placeholders and goes stale the moment the
// review lands. This decides whether the Plan prompt may be offered.

export type ResolveBlock = {
  code: "refreshing" | "refresh-failed" | "needs-ai-review" | "stale-plan";
  message: string;
  /** For needs-ai-review: the packages and how many findings lack an AI verdict. */
  packages: { name: string; count: number }[];
};

export function computeResolveBlock(input: {
  phase: ResolvePhase;
  refresh: RefreshState;
  /** Findings in scope. */
  findings: ResolveFinding[];
  /** The person chose to plan before the AI review has run. */
  allowUnreviewed: boolean;
  /** Packages in scope whose plan was made against findings that have since changed. */
  stalePackages?: string[];
}): ResolveBlock | null {
  if (input.phase === "implement") {
    const stale = input.stalePackages ?? [];
    if (stale.length === 0) return null;
    return {
      code: "stale-plan",
      message:
        `The findings changed after the plan was made for: ${stale.join(", ")}. Approvals given against the old evidence were reset to pending. ` +
        "Run the plan phase again for these packages, then approve the new chunks.",
      packages: stale.map((name) => ({ name, count: 0 })),
    };
  }

  if (input.refresh.state === "refreshing" || input.refresh.state === "waiting") {
    return {
      code: "refreshing",
      message: input.refresh.message ?? "Updating findings. Try again in a few seconds.",
      packages: [],
    };
  }
  if (input.refresh.state === "failed") {
    return {
      code: "refresh-failed",
      message: input.refresh.message ?? "Findings could not be refreshed.",
      packages: [],
    };
  }

  const counts = new Map<string, number>();
  for (const f of input.findings) {
    if (f.category === "unreviewed") counts.set(f.package, (counts.get(f.package) ?? 0) + 1);
  }
  if (counts.size === 0 || input.allowUnreviewed) return null;
  const packages = [...counts.entries()]
    .map(([name, count]) => ({ name, count }))
    .sort((a, b) => a.name.localeCompare(b.name));
  const total = packages.reduce((n, p) => n + p.count, 0);
  return {
    code: "needs-ai-review",
    message:
      `${total} finding(s) have no AI review verdict yet (${packages.map((p) => `${p.name}: ${p.count}`).join(", ")}). ` +
      "Run the Validation AI review for these packages first. The findings update by themselves when the review is written, and then the plan can be made.",
    packages,
  };
}

/** The text offered in place of the Plan prompt while it is blocked, so a copy cannot produce a bad plan. */
export function blockedBody(block: ResolveBlock): string {
  if (block.code === "stale-plan") {
    return `# Resolve validation findings: plan is out of date

${block.message}

Do not implement any chunk and do not edit plan.json.
`;
  }
  return `# Resolve validation findings: plan is not ready

${block.message}

Do not write RESOLVE-PLAN.md or plan.json yet.
`;
}

/**
 * Appended to the Plan prompt when the person chose "Plan anyway" (and the choice is recorded) while findings
 * still lack an AI verdict. Without it the prompt's own first rule would stop the assistant for the same
 * reason the app just let it through. The unreviewed findings are left out of the plan rather than given
 * placeholder chunks: they have nothing to plan against until the review covers them.
 */
export function planAnywayNote(findings: ResolveFinding[], grant: { by: string; reason: string }): string | null {
  const n = findings.filter((f) => f.category === "unreviewed").length;
  if (n === 0) return null;
  return (
    `
${grant.by} chose in the app to plan now, before the AI review has covered ${n} finding(s) (the ones listed under "unreviewed" in findings.json), saying: "${grant.reason}". ` +
    `Continue past rule 0's "unreviewed" check for those, but write NO chunk for them (no rerun-review chunk either) and name them in your final report as left out because they are not reviewed yet. ` +
    `The app records the choice in plan.json itself; do not write it. The "summaryStale" check still applies.
`
  );
}

/** Shown at the top of the implement prompt when the plan was made before the AI review covered some findings. */
export function plannedWithUnreviewedNote(p: { keys: string[]; by: string; at: string; reason: string }): string {
  return (
    `
NOTE: this plan was made before the AI review covered ${p.keys.length} finding(s) (${p.keys.join(", ")}). ` +
    `${p.by} chose that on ${p.at}: "${p.reason}". Those findings have no chunk here; do not act on them.
`
  );
}
