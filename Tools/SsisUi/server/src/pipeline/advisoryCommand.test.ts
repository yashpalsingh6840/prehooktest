import { test } from "node:test";
import assert from "node:assert/strict";
import path from "node:path";
import type { Workspace } from "../routes/workspaces.js";
import { buildCommands, outputFolderForStep, STEPS } from "./commands.js";
import { interpretExitCode, describeStatus } from "./exitCodes.js";

const ws = {
  id: "ws1",
  name: "RBC",
  inputPath: "D:\in",
  outputPath: "D:\out",
  fillsPath: "D:\fills",
  framework: "net10.0",
  createdAt: "",
  updatedAt: "",
} as unknown as Workspace;

test("advisory is a step id, after coverage", () => {
  const i = STEPS.indexOf("advisory");
  assert.ok(i > -1, "advisory missing from STEPS");
  assert.equal(STEPS[i - 1], "coverage");
});

test("advisory builds one advisory-pack command rooted at the gen folder", () => {
  // allowPublish:false skips the ssisx publish bootstrap, which depends on this machine's exe.
  const cmds = buildCommands(ws, "advisory", undefined, { allowPublish: false });
  assert.equal(cmds.length, 1);
  const args = cmds[0].args;
  const i = args.indexOf("advisory-pack");
  assert.ok(i > -1, "advisory-pack subcommand missing");
  assert.equal(args[i + 1], "--out");
  assert.equal(args[i + 2], path.join("D:\out", "gen"));
  assert.equal(args.includes("--package"), false);
});

test("advisory passes --package through when one is given", () => {
  const [cmd] = buildCommands(ws, "advisory", "Package_A", { allowPublish: false });
  const i = cmd.args.indexOf("--package");
  assert.equal(cmd.args[i + 1], "Package_A");
});

test("advisory output folder is gen/advisory", () => {
  assert.equal(outputFolderForStep(ws, "advisory"), path.join("D:\out", "gen", "advisory"));
});

test("advisory exit codes: 0 succeeds, 2 fails with a usage explanation", () => {
  assert.equal(interpretExitCode("advisory", 0), "success");
  assert.equal(interpretExitCode("advisory", 2), "failed");
  assert.match(describeStatus("advisory", "failed", 2) ?? "", /Generate first/);
});
