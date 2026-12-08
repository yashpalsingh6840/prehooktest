import { useEffect, useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import {
  clearDbConnection,
  getDbConnection,
  saveDbConnection,
  testDbConnection,
  type Workspace,
} from "../api/client";

/**
 * Database login for Benchmark runs. Server, database and user prefill from the
 * generated config; the password is held in the server's memory only (never saved
 * to disk or logged) and is cleared when the server restarts.
 */
export default function BenchDbModal({ workspace, onClose }: { workspace: Workspace; onClose: () => void }) {
  const qc = useQueryClient();
  const q = useQuery({ queryKey: ["db-connection", workspace.id], queryFn: () => getDbConnection(workspace.id) });
  const [server, setServer] = useState("");
  const [database, setDatabase] = useState("");
  const [user, setUser] = useState("");
  const [password, setPassword] = useState("");
  const [msg, setMsg] = useState<{ ok: boolean; text: string } | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (!q.data) return;
    setServer(q.data.server ?? q.data.defaults.server);
    setDatabase(q.data.database ?? q.data.defaults.database);
    setUser(q.data.user ?? q.data.defaults.user);
  }, [q.data]);

  const input = () => ({ server, database, user, password });
  const run = async (fn: () => Promise<void>) => {
    setBusy(true);
    setMsg(null);
    try {
      await fn();
    } catch (e) {
      setMsg({ ok: false, text: e instanceof Error ? e.message : String(e) });
    } finally {
      setBusy(false);
    }
  };

  const field = "w-full rounded border border-gray-300 px-2 py-1 text-sm";
  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/30" onClick={onClose}>
      <div className="rounded-lg bg-white p-4 shadow-xl" style={{ width: 340, maxWidth: "92vw" }} onClick={(e) => e.stopPropagation()}>
        <h3 className="mb-1 text-base font-semibold text-gray-800">Benchmark database login</h3>
        <p className="mb-3 text-xs text-gray-500">
          Used when Benchmark runs the generated packages. The password is kept in memory on the server only, never
          saved or logged, and is cleared when the server restarts.
        </p>
        <div className="space-y-2">
          <label className="block text-xs text-gray-600">
            Server
            <input className={field} value={server} onChange={(e) => setServer(e.target.value)} />
          </label>
          <label className="block text-xs text-gray-600">
            Database
            <input className={field} value={database} onChange={(e) => setDatabase(e.target.value)} />
          </label>
          <label className="block text-xs text-gray-600">
            User
            <input className={field} value={user} onChange={(e) => setUser(e.target.value)} />
          </label>
          <label className="block text-xs text-gray-600">
            Password
            <input
              className={field}
              type="password"
              autoComplete="off"
              value={password}
              onChange={(e) => setPassword(e.target.value)}
              placeholder={q.data?.set ? "Held in memory; type to replace" : ""}
            />
          </label>
        </div>
        {msg && <p className={`mt-3 text-xs ${msg.ok ? "text-green-700" : "text-red-700"}`}>{msg.text}</p>}
        {q.data?.set && !msg && <p className="mt-3 text-xs text-green-700">A login is set for this session.</p>}
        <div className="mt-4 flex flex-wrap justify-end gap-2">
          {q.data?.set && (
            <button
              className="mr-auto rounded border border-gray-300 px-3 py-1 text-xs text-gray-600 hover:bg-gray-50"
              disabled={busy}
              onClick={() =>
                run(async () => {
                  await clearDbConnection(workspace.id);
                  await qc.invalidateQueries({ queryKey: ["db-connection", workspace.id] });
                  setMsg({ ok: true, text: "Cleared." });
                })
              }
            >
              Clear
            </button>
          )}
          <button
            className="rounded border border-gray-300 px-3 py-1 text-sm text-gray-700 hover:bg-gray-50 disabled:opacity-50"
            disabled={busy || !password}
            onClick={() =>
              run(async () => {
                const r = await testDbConnection(workspace.id, input());
                setMsg({ ok: r.ok, text: r.message });
              })
            }
          >
            Test connection
          </button>
          <button
            className="rounded border border-blue-500 bg-white px-3 py-1 text-sm font-medium text-blue-700 hover:bg-blue-50 disabled:opacity-50"
            disabled={busy || !password}
            onClick={() =>
              run(async () => {
                await saveDbConnection(workspace.id, input());
                setPassword("");
                await qc.invalidateQueries({ queryKey: ["db-connection", workspace.id] });
                setMsg({ ok: true, text: "Saved for this session." });
              })
            }
          >
            Save
          </button>
          <button className="rounded px-3 py-1 text-sm text-gray-600 hover:bg-gray-100" onClick={onClose}>
            Close
          </button>
        </div>
      </div>
    </div>
  );
}
