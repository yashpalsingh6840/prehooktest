import { Router } from "express";
import { z } from "zod";
import { findWorkspace } from "./workspaces.js";
import {
  clearDbConnection,
  getDbConnection,
  readDbDefaults,
  setDbConnection,
  testDbConnection,
} from "../pipeline/dbConnection.js";

// /api/workspaces/:id/db-connection. The password is accepted but NEVER returned:
// GET only says whether one is held in memory for this workspace.
const router = Router({ mergeParams: true });

const bodySchema = z.object({
  server: z.string().trim().max(200).optional(),
  database: z.string().trim().max(200).optional(),
  user: z.string().trim().max(200).optional(),
  password: z.string().min(1).max(500),
});

function ws(req: { params: { id?: string } }) {
  return req.params.id ? findWorkspace(req.params.id) : undefined;
}

router.get("/", (req, res) => {
  const w = ws(req);
  if (!w) return void res.status(404).json({ error: "Workspace not found" });
  const held = getDbConnection(w.id);
  res.json({
    defaults: readDbDefaults(w),
    set: !!held,
    server: held?.server ?? null,
    database: held?.database ?? null,
    user: held?.user ?? null,
  });
});

router.put("/", (req, res) => {
  const w = ws(req);
  if (!w) return void res.status(404).json({ error: "Workspace not found" });
  const parsed = bodySchema.safeParse(req.body);
  if (!parsed.success) return void res.status(400).json({ error: parsed.error.flatten().fieldErrors });
  setDbConnection(w.id, parsed.data);
  res.json({ set: true });
});

router.delete("/", (req, res) => {
  const w = ws(req);
  if (!w) return void res.status(404).json({ error: "Workspace not found" });
  clearDbConnection(w.id);
  res.json({ set: false });
});

router.post("/test", async (req, res) => {
  const w = ws(req);
  if (!w) return void res.status(404).json({ error: "Workspace not found" });
  const parsed = bodySchema.safeParse(req.body);
  if (!parsed.success) return void res.status(400).json({ error: parsed.error.flatten().fieldErrors });
  res.json(await testDbConnection(parsed.data));
});

export default router;
