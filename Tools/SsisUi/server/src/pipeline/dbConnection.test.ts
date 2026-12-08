import test from "node:test";
import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import {
  buildDbEnv,
  clearDbConnection,
  readDbDefaults,
  secondaryConnectionNames,
  setDbConnection,
} from "./dbConnection.js";

function makeWs() {
  const out = fs.mkdtempSync(path.join(os.tmpdir(), "dbconn-"));
  const gen = path.join(out, "gen", "generate");
  fs.mkdirSync(path.join(gen, "Shared"), { recursive: true });
  fs.writeFileSync(
    path.join(gen, "Shared", "appsettings.Shared.json"),
    "﻿" + JSON.stringify({ TargetDatabase: { Server: "localhost,1433", Database: "SSISDemo" } }),
  );
  fs.mkdirSync(path.join(gen, "PkgA"));
  fs.writeFileSync(
    path.join(gen, "PkgA", "appsettings.json"),
    JSON.stringify({
      TargetDatabase: { UserId: "sa" },
      SecondaryConnections: { CM_Cache: { Server: "x" } },
    }),
  );
  return { id: "ws-" + path.basename(out), outputPath: out };
}

test("readDbDefaults prefills from shared and package config (BOM tolerant)", () => {
  const ws = makeWs();
  assert.deepEqual(readDbDefaults(ws), { server: "localhost,1433", database: "SSISDemo", user: "sa" });
});

test("secondaryConnectionNames lists the SecondaryConnections keys", () => {
  assert.deepEqual(secondaryConnectionNames(makeWs()), ["CM_Cache"]);
});

test("buildDbEnv is empty until set, then carries password to primary and secondary", () => {
  const ws = makeWs();
  assert.deepEqual(buildDbEnv(ws), {});
  setDbConnection(ws.id, { server: "h,1", database: "D", user: "u", password: "p w!" });
  const env = buildDbEnv(ws);
  assert.equal(env.TARGETDATABASE__PASSWORD, "p w!");
  assert.equal(env.TARGETDATABASE__SERVER, "h,1");
  assert.equal(env.TARGETDATABASE__DATABASE, "D");
  assert.equal(env.TARGETDATABASE__USERID, "u");
  assert.equal(env.SECONDARYCONNECTIONS__CM_Cache__PASSWORD, "p w!");
  clearDbConnection(ws.id);
  assert.deepEqual(buildDbEnv(ws), {});
});

test("buildDbEnv with only a password sets only password overrides", () => {
  const ws = makeWs();
  setDbConnection(ws.id, { password: "pw" });
  const env = buildDbEnv(ws);
  assert.equal(env.TARGETDATABASE__SERVER, undefined);
  assert.equal(env.TARGETDATABASE__USERID, undefined);
  assert.equal(env.TARGETDATABASE__PASSWORD, "pw");
});
