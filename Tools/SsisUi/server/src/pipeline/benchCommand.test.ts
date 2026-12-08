import { test } from "node:test";
import assert from "node:assert/strict";
import path from "node:path";
import type { Workspace } from "../routes/workspaces.js";
import { buildCommands, outputFolderForStep, STEPS } from "./commands.js";
import { interpretExitCode, describeStatus } from "./exitCodes.js";

const ws = {
  id: "ws1",
  name: "RBC",
  inputPath: "D:\\in",
  outputPath: "D:\\out",
  fillsPath: "D:\\fills",
  framework: "net10.0",
  createdAt: "",
  updatedAt: "",
} as unknown as Workspace;

test("bench and bench-baseline are step ids, directly after advisory", () => {
  const i = STEPS.indexOf("advisory");
  assert.equal(STEPS[i + 1], "bench");
  assert.equal(STEPS[i + 2], "bench-baseline");
});

test("bench runs Run-Bench.ps1 with -Strict and no -SaveBaseline", () => {
  const [cmd] = buildCommands(ws, "bench", undefined);
  assert.equal(cmd.command, "powershell.exe");
  const script = cmd.args[cmd.args.indexOf("-File") + 1];
  assert.equal(path.basename(script), "Run-Bench.ps1");
  assert.equal(cmd.args[cmd.args.indexOf("-OutputPath") + 1], "D:\\out");
  assert.equal(cmd.args[cmd.args.indexOf("-Framework") + 1], "net10.0");
  assert.ok(cmd.args.includes("-Strict"));
  assert.equal(cmd.args.includes("-SaveBaseline"), false);
  assert.equal(cmd.args.includes("-Package"), false);
});

test("bench-baseline adds -SaveBaseline and passes -Package through", () => {
  const [cmd] = buildCommands(ws, "bench-baseline", "Package_A");
  assert.ok(cmd.args.includes("-SaveBaseline"));
  assert.equal(cmd.args[cmd.args.indexOf("-Package") + 1], "Package_A");
});

test("bench output folder is gen/advisory/bench for both steps", () => {
  const expected = path.join("D:\\out", "gen", "advisory", "bench");
  assert.equal(outputFolderForStep(ws, "bench"), expected);
  assert.equal(outputFolderForStep(ws, "bench-baseline"), expected);
});

test("bench exit codes: 0 succeeds, 1 is a warning, anything else fails", () => {
  assert.equal(interpretExitCode("bench", 0), "success");
  assert.equal(interpretExitCode("bench", 1), "warning");
  assert.equal(interpretExitCode("bench-baseline", 1), "warning");
  assert.equal(interpretExitCode("bench", 2), "failed");
  assert.match(describeStatus("bench", "warning", 1) ?? "", /failed to run/);
});
