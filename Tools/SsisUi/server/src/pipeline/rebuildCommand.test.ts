import test from "node:test";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import assert from "node:assert/strict";
import type { Workspace } from "../routes/workspaces.js";
import { buildCommands, STEPS } from "./commands.js";
import { endsChain } from "./exitCodes.js";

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

test("the validation chain now ends each package with final-summary", () => {
  const input = fs.mkdtempSync(path.join(os.tmpdir(), "chain-"));
  fs.writeFileSync(path.join(input, "P.dtsx"), "<x/>");
  const w = { ...ws, inputPath: input } as Workspace;
  const cmds = buildCommands(w, "validation", "P", { allowPublish: false }).filter((c) => !c.bootstrap);
  assert.deepEqual(cmds.map((c) => c.step), ["validate", "ai-context", "final-summary"]);
});
