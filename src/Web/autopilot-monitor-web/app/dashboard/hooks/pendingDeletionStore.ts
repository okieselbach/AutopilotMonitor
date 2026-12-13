import { isGuid } from "@/lib/inputValidation";

/**
 * The deletions this tab is waiting for, kept across a reload.
 *
 * The session list cannot say that a row is being deleted: the marker is on the session row
 * itself, which the list does not read. So the tab remembers what it queued. sessionStorage is per
 * tab: a reload and the way back to the dashboard keep the entries, a new tab starts without them.
 * A restored entry is only a claim: useDeleteSession asks the session itself before it keeps a
 * row waiting.
 */
export interface PendingDeletion {
  sessionId: string;
  tenantId: string;
}

const STORAGE_KEY = "am.dashboard.pendingSessionDeletions";

type TabStorage = Pick<Storage, "getItem" | "setItem" | "removeItem">;

function tabStorage(): TabStorage | null {
  try {
    return window.sessionStorage;
  } catch {
    // No window (prerender) or storage blocked by the browser.
    return null;
  }
}

/** The id pairs in a stored value; whatever else it lists is dropped. Throws on a value that is no JSON. */
function parsePendingDeletions(raw: string | null): PendingDeletion[] {
  if (!raw) return [];
  const parsed: unknown = JSON.parse(raw);
  if (!Array.isArray(parsed)) return [];

  const entries = new Map<string, PendingDeletion>();
  for (const item of parsed) {
    const { sessionId, tenantId } = (item ?? {}) as Record<string, unknown>;
    // Both ids go into a request URL once the entry is restored.
    if (typeof sessionId !== "string" || typeof tenantId !== "string" || !isGuid(sessionId) || !isGuid(tenantId)) continue;
    if (!entries.has(sessionId)) entries.set(sessionId, { sessionId, tenantId });
  }
  return Array.from(entries.values());
}

export function readPendingDeletions(storage: TabStorage | null = tabStorage()): PendingDeletion[] {
  if (!storage) return [];
  try {
    return parsePendingDeletions(storage.getItem(STORAGE_KEY));
  } catch {
    // Storage that refuses the read, or a value that is no JSON: nothing stored.
    return [];
  }
}

export function writePendingDeletions(entries: readonly PendingDeletion[], storage: TabStorage | null = tabStorage()): void {
  if (!storage) return;
  try {
    if (entries.length === 0) storage.removeItem(STORAGE_KEY);
    else storage.setItem(STORAGE_KEY, JSON.stringify(entries.map(({ sessionId, tenantId }) => ({ sessionId, tenantId }))));
  } catch {
    // Full or blocked storage: the wait state then ends with the reload, as it did before.
  }
}
