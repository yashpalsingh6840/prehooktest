// Headers for requests that change a decision (approve a chunk, accept a difference, "Plan anyway").
// This is a single-user tool: no name is asked for, and the server records the machine's account.

/** Headers for a decision request. */
export function operatorHeaders(): Record<string, string> {
  return { "Content-Type": "application/json" };
}
