// Decisions on a package (approving a chunk, accepting a difference, "Plan anyway") are recorded in the audit
// log against a named person. The app has no sign-in, so the person types their name once; it is remembered
// in this browser and sent with each audited request.

const KEY = "ssisui.operatorName";

export function getOperatorName(): string | null {
  try {
    return localStorage.getItem(KEY)?.trim() || null;
  } catch {
    return null;
  }
}

export function setOperatorName(name: string): void {
  try {
    localStorage.setItem(KEY, name.trim());
  } catch {
    // not remembered; asked again next time
  }
}

/** The remembered name, or asks for it. Throws if the person declines, so the action does not go ahead unnamed. */
export function ensureOperatorName(): string {
  const existing = getOperatorName();
  if (existing) return existing;
  const entered = window.prompt("Your name, so this decision is recorded against you:")?.trim();
  if (!entered) throw new Error("Enter your name to continue: decisions are recorded against a named person.");
  setOperatorName(entered);
  return entered;
}

/** Headers for an audited request. The name is URI-encoded so any characters survive the header. */
export function operatorHeaders(): Record<string, string> {
  return { "Content-Type": "application/json", "x-ssisui-user": encodeURIComponent(ensureOperatorName()) };
}
