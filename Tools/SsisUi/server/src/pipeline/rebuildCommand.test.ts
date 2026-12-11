import test from "node:test";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import assert from "node:assert/strict";
import type { Workspace } from "../routes/workspaces.js";
import { buildCommands, STEPS } from "./commands.js";
import { commandStatus, endsChain } from "./exitCodes.js";

const ws = {
  id: "w",
  name: "RBC",
  inputPath: "D:\\in",
  outputPath: "D:\\out",
  fillsPath: "D:\\fills",
  framework: "net10.0",
  createdAt: "",
  updatedAt: "",
} as unknown as Workspace;

test("rebuild is a known step", () => {
  assert.ok((STEPS as readonly string[]).includes("rebuild"));
});

test("rebuild chains apply-fills, apply-tests, build, coverage in order, each halting on failure", () => {
  const cmds = buildCommands(ws, "rebuild", undefined, { allowPublish: false });
  assert.deepEqual(cmds.map((c) => c.step), ["apply-fills", "apply-tests", "build", "coverage"]);
  assert.ok(cmds.every((c) => c.haltOnFail === true));
});

test("build-coverage (the Build card) chains build then coverage; a failed test reads as failed", () => {
  const cmds = buildCommands(ws, "build-coverage", undefined, { allowPublish: false });
  assert.deepEqual(cmds.map((c) => c.step), ["build", "coverage"]);
  assert.ok(cmds.every((c) => c.haltOnFail === true));
  assert.equal(commandStatus(cmds[1], 1), "failed");
});

test("rebuild for one package scopes coverage only", () => {
  const cmds = buildCommands(ws, "rebuild", "P", { allowPublish: false });
  const coverage = cmds.find((c) => c.step === "coverage")!;
  assert.ok(coverage.args.includes("-Package") && coverage.args.includes("P"));
  assert.ok(!cmds.find((c) => c.step === "build")!.args.includes("P"));
});

test("a failed step in the chain ends it; a warning does not", () => {
  assert.equal(endsChain({ haltOnFail: true }, "failed"), true);
  assert.equal(endsChain({ haltOnFail: true }, "warning"), false);
  assert.equal(endsChain({ haltOnFail: true }, "success"), false);
  assert.equal(endsChain({}, "failed"), false);
  assert.equal(endsChain({ bootstrap: true }, "failed"), true);
});

test("a failing generated test ends Apply & Build as failed; no test projects stays a warning", () => {
  const cmds = buildCommands(ws, "rebuild", undefined, { allowPublish: false });
  const coverage = cmds.find((c) => c.step === "coverage")!;
  assert.equal(commandStatus(coverage, 1), "failed");
  assert.equal(endsChain(coverage, commandStatus(coverage, 1)), true);
  assert.equal(commandStatus(coverage, 2), "warning");
  assert.equal(commandStatus(coverage, 0), "success");
  // Outside Apply & Build the same exit code keeps its own meaning.
  assert.equal(commandStatus({ step: "coverage" }, 1), "warning");
  // Fill/test warnings still let the chain reach the build, which is the real gate.
  assert.equal(commandStatus(cmds[0], 3), "warning");
  assert.equal(commandStatus(cmds[0], 1), "warning");
});

test("the validation chain now ends each package with final-summary", () => {
  const input = fs.mkdtempSync(path.join(os.tmpdir(), "chain-"));
  fs.writeFileSync(path.join(input, "P.dtsx"), "<x/>");
  const w = { ...ws, inputPath: input } as Workspace;
  const cmds = buildCommands(w, "validation", "P", { allowPublish: false }).filter((c) => !c.bootstrap);
  assert.deepEqual(cmds.map((c) => c.step), ["validate", "ai-context", "final-summary"]);
});
