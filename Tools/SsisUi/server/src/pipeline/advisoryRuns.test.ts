import { test } from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import {
  allocateRunId,
  getRunDetail,
  isValidRunId,
  listRuns,
  runDirOf,
  sha256Of,
  UsageBodySchema,
  withRunLogging,
  writeRunFiles,
  writeUsage,
} from "./advisoryRuns.js";

function tempGen(): string {
  return fs.mkdtempSync(path.join(os.tmpdir(), "advisory-runs-"));
}

function newRun(gen: string, body: string, now = new Date("2026-12-08T14:30:00Z")): string {
  const runId = allocateRunId(gen, { phase: "plan", scope: null, now });
  writeRunFiles(gen, runId, {
    phase: "plan",
    assistant: "claude",
    scope: null,
    focus: ["perf"],
    body,
    contextFiles: [{ path: "advisory/context/PORTFOLIO.md", chars: 10, estTokens: 3 }],
    planInputHash: "h1",
    now,
  });
  return runId;
}

test("run creation writes prompt.md and run.json with the correct hash and estimated tokens", () => {
  const gen = tempGen();
  const body = "Hello ünïcode prompt body";
  const runId = newRun(gen, body);
  assert.equal(runId, "20261208T143000Z-plan-all");

  const dir = runDirOf(gen, runId)!;
  assert.equal(fs.readFileSync(path.join(dir, "prompt.md"), "utf8"), body);
  const meta = JSON.parse(fs.readFileSync(path.join(dir, "run.json"), "utf8"));
  assert.equal(meta.runId, runId);
  assert.equal(meta.promptSha256, sha256Of(body));
  assert.equal(meta.promptChars, body.length);
  assert.equal(meta.estPromptTokens, Math.ceil(body.length / 4));
  assert.deepEqual(meta.scope, { package: null });
  assert.equal(meta.planInputHash, "h1");
});

test("a same-second run gets a suffix instead of overwriting the earlier run", () => {
  const gen = tempGen();
  const now = new Date("2026-12-08T14:30:00Z");
  const first = newRun(gen, "one", now);
  const second = newRun(gen, "two", now);
  assert.notEqual(first, second);
  assert.equal(second, "20261208T143000Z-plan-all-2");
});

test("the Run logging section names the runId and the ledger path", () => {
  const gen = tempGen();
  const runId = allocateRunId(gen, { phase: "implement", scope: "Pkg A" });
  const dir = runDirOf(gen, runId)!;
  const text = withRunLogging("body", runId, dir);
  assert.match(text, /## Run logging/);
  assert.ok(text.includes(runId));
  assert.ok(text.includes(path.join(dir, "ledger.jsonl")));
});

test("listing summarises a ledger and counts a malformed line instead of failing", () => {
  const gen = tempGen();
  const runId = newRun(gen, "body");
  const dir = runDirOf(gen, runId)!;
  const ledger = [
    JSON.stringify({
      ts: "2026-12-08T14:40:00Z",
      phase: "plan",
      chunkId: null,
      filesRead: [{ path: "a.md", chars: 100 }, { path: "b.md", chars: 50 }],
      toolsUsed: { Read: 2, Grep: 1 },
      tokens: null,
      result: "ok",
    }),
    "{ this is not json",
    "",
    JSON.stringify({
      chunkId: "C1",
      filesRead: [{ path: "a.md", chars: 100 }],
      toolsUsed: { Read: 1 },
      tokens: { input: 10, output: 4 },
      result: "failed",
    }),
  ].join("\n");
  // BOM-tolerant: a UTF-8 BOM at the start of the file must not break the first line.
  fs.writeFileSync(path.join(dir, "ledger.jsonl"), "﻿" + ledger, "utf8");

  const listing = listRuns(gen);
  assert.equal(listing.runs.length, 1);
  assert.equal(listing.skippedRuns, 0);
  const s = listing.runs[0];
  assert.equal(s.ledger.entries, 2);
  assert.equal(s.ledger.malformedLines, 1);
  assert.equal(s.ledger.filesReadCount, 3);
  assert.equal(s.ledger.filesReadChars, 250);
  assert.deepEqual(s.ledger.tools, { Read: 3, Grep: 1 });
  assert.equal(s.ledger.ok, 1);
  assert.equal(s.ledger.failed, 1);
  assert.deepEqual(s.ledger.tokens, { input: 10, output: 4 });
  assert.equal(s.tokenBasis, "measured");
  assert.equal(s.tokenSource, "ledger");
});

test("a run with no tokens anywhere is marked estimated", () => {
  const gen = tempGen();
  newRun(gen, "body");
  const s = listRuns(gen).runs[0];
  assert.equal(s.tokenBasis, "estimated");
  assert.equal(s.ledger.tokens, null);
});

test("listing is newest first and skips a folder whose run.json is unreadable", () => {
  const gen = tempGen();
  newRun(gen, "old", new Date("2026-12-01T10:00:00Z"));
  const newer = newRun(gen, "new", new Date("2026-12-08T10:00:00Z"));
  fs.mkdirSync(path.join(gen, "advisory", "runs", "broken"));
  fs.writeFileSync(path.join(gen, "advisory", "runs", "broken", "run.json"), "{not json", "utf8");

  const listing = listRuns(gen);
  assert.equal(listing.runs[0].runId, newer);
  assert.equal(listing.runs.length, 2);
  assert.equal(listing.skippedRuns, 1);
});

test("getRunDetail returns the prompt, ledger entries and usage", () => {
  const gen = tempGen();
  const runId = newRun(gen, "the prompt");
  const detail = getRunDetail(gen, runId)!;
  assert.equal(detail.prompt, "the prompt");
  assert.deepEqual(detail.ledger.entries, []);
  assert.equal(detail.usage, null);
});

test("usage validation accepts non-negative numbers and rejects negatives, text and unknown keys", () => {
  assert.equal(UsageBodySchema.safeParse({ inputTokens: 100, premiumRequests: 0, notes: "x" }).success, true);
  assert.equal(UsageBodySchema.safeParse({ inputTokens: null }).success, true);
  assert.equal(UsageBodySchema.safeParse({ inputTokens: -1 }).success, false);
  assert.equal(UsageBodySchema.safeParse({ outputTokens: "12" }).success, false);
  assert.equal(UsageBodySchema.safeParse({ outputTokens: Number.NaN }).success, false);
  assert.equal(UsageBodySchema.safeParse({ source: "claude-transcript" }).success, false);
});

test("writeUsage stores the figures with source manual, and the run then reads as measured", () => {
  const gen = tempGen();
  const runId = newRun(gen, "body");
  const dir = runDirOf(gen, runId)!;
  const parsed = UsageBodySchema.parse({ inputTokens: 1000, outputTokens: 200, premiumRequests: 2 });
  const usage = writeUsage(dir, parsed);
  assert.equal(usage.source, "manual");
  const onDisk = JSON.parse(fs.readFileSync(path.join(dir, "usage.json"), "utf8"));
  assert.equal(onDisk.source, "manual");
  assert.equal(onDisk.inputTokens, 1000);

  const s = listRuns(gen).runs[0];
  assert.equal(s.tokenBasis, "measured");
  assert.equal(s.tokenSource, "manual");
  assert.equal(s.measuredInputTokens, 1000);
});

test("run ids that could escape the runs folder are rejected", () => {
  const gen = tempGen();
  newRun(gen, "body");
  for (const bad of ["../x", "..", "a/b", "a\\b", "", ".hidden/../../x", "a..b"]) {
    assert.equal(isValidRunId(bad), false, `expected ${JSON.stringify(bad)} to be rejected`);
    assert.equal(runDirOf(gen, bad), null);
    assert.equal(getRunDetail(gen, bad), null);
  }
  assert.equal(isValidRunId("20261208T143000Z-plan-all"), true);
});
