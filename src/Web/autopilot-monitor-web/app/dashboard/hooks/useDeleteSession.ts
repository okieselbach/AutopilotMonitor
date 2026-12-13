"use client";
import { useCallback, useEffect, useRef, useState } from "react";
import { api } from "@/lib/api";
import { TokenExpiredError } from "@/lib/authenticatedFetch";
import { ApiError, apiErrorText, fetchJson, fetchOk } from "@/lib/apiClient";
import type { GetSessionResponse } from "@/lib/generated/wire-types.generated";
import { trackEvent } from "@/lib/appInsights";
import { NotificationType } from "@/contexts/NotificationContext";
import { useSignalR } from "@/contexts/SignalRContext";
import {
  classifyDeleteResponse,
  classifyPollingResponse,
  dispatchSessionDeleted,
  type DeleteResponseAction,
} from "./deleteSessionResponse";
import { BULK_CONCURRENCY, runWithConcurrency, summarizeDeleteActions } from "./bulkActions";
import { readPendingDeletions, writePendingDeletions } from "./pendingDeletionStore";

export interface DeleteTarget {
  sessionId: string;
  tenantId: string;
  deviceName?: string;
}

export function useDeleteSession(
  getAccessToken: (forceRefresh?: boolean) => Promise<string | null>,
  addNotification: (type: NotificationType, title: string, message: string, key?: string, href?: string) => void,
  adminMode: boolean,
  onSessionDeleted: (sessionId: string) => void
) {
  // Sessions awaiting the user's confirmation. One entry for the row trash icon, many for the
  // table's Select mode — both go through the same confirm → DELETE → classify path.
  const [deleteTargets, setDeleteTargets] = useState<DeleteTarget[]>([]);
  const showDeleteConfirm = deleteTargets.length > 0;

  // V2 cascade path: sessions awaiting the worker's `sessionDeleted` SignalR push. Surfaced
  // to consumers so the dashboard table can render a per-row spinner (plan §5 PR5: "show
  // 'deletion queued' toast + spinner on the session row until SignalR notification arrives").
  const [pendingDeletions, setPendingDeletions] = useState<Set<string>>(new Set());
  // The tenant of every pending session: the per-session group and the poll need it. Changed
  // only together with pendingDeletions, and mirrored into the tab's storage (storePending).
  const pendingTenantsRef = useRef<Map<string, string>>(new Map());

  const { on, off, isConnected, joinGroup, leaveGroup } = useSignalR();

  const storePending = useCallback(() => {
    writePendingDeletions(Array.from(pendingTenantsRef.current, ([sessionId, tenantId]) => ({ sessionId, tenantId })));
  }, []);

  const removePending = useCallback((sessionId: string) => {
    setPendingDeletions((prev) => {
      if (!prev.has(sessionId)) return prev;
      const next = new Set(prev);
      next.delete(sessionId);
      return next;
    });
    if (pendingTenantsRef.current.delete(sessionId)) storePending();
  }, [storePending]);

  // One hub group per pending deletion, held while connected. An effect, so that a deletion
  // restored after a reload or queued while disconnected joins once the hub is up, and so that
  // every reference taken here is given back when the entry goes, the connection drops or the
  // dashboard unmounts. pendingDeletions is the trigger; the ref carries the tenants.
  useEffect(() => {
    if (!isConnected) return;
    const groups = Array.from(pendingTenantsRef.current, ([sessionId, tenantId]) => `session-${tenantId}-${sessionId}`);
    for (const group of groups) joinGroup(group).catch(() => { /* best-effort: the poll covers a missed push */ });
    return () => {
      for (const group of groups) leaveGroup(group).catch(() => { /* best-effort */ });
    };
  }, [isConnected, pendingDeletions, joinGroup, leaveGroup]);

  // Single SignalR subscription that dispatches by sessionId — one listener handles N
  // concurrent pending deletions without registering / unregistering per-session handlers.
  useEffect(() => {
    const handleSessionDeleted = (payload: unknown) => {
      const pendingIds = new Set(pendingTenantsRef.current.keys());
      const id = dispatchSessionDeleted(payload, pendingIds);
      if (!id) return;
      onSessionDeleted(id);
      removePending(id);
    };
    on("sessionDeleted", handleSessionDeleted);
    return () => off("sessionDeleted", handleSessionDeleted);
  }, [on, off, onSessionDeleted, removePending]);

  /** The DELETE's outcome for the classifier: the 202 Response, or the ApiError of a refusal (409/503/404). */
  const deleteOutcome = useCallback(
    (sessionId: string, tenantId: string): Promise<Response | ApiError> =>
      fetchOk(api.sessions.delete(sessionId, tenantId), getAccessToken, { method: 'DELETE' }).catch((err: unknown) => {
        if (err instanceof ApiError) return err;
        throw err;
      }),
    [getAccessToken],
  );

  /** Asks every pending session itself what became of its deletion. */
  const checkPending = useCallback(async () => {
    for (const [sessionId, tenantId] of Array.from(pendingTenantsRef.current)) {
      try {
        const decision = await fetchJson<GetSessionResponse>(api.sessions.get(sessionId, tenantId), getAccessToken).then(
          (body) => classifyPollingResponse(200, body.session?.deletionState),
          (err: unknown) => {
            if (err instanceof ApiError) return classifyPollingResponse(err.status);
            throw err;
          },
        );
        if (decision === 'deleted') {
          onSessionDeleted(sessionId);
          removePending(sessionId);
        } else if (decision === 'released') {
          // No cascade runs for this session (any more): the row stays and can be deleted again.
          removePending(sessionId);
        }
        // 'wait' = row still there (cascade in progress or poisoned) — keep waiting.
        // Auth/rate-limit/5xx are also 'wait'; the next check retries.
      } catch {
        // Network / auth blip — ignore, the next check retries. We never want to clear a
        // pending row on an inconclusive poll because the cascade may still be running.
      }
    }
  }, [getAccessToken, onSessionDeleted, removePending]);

  // After a reload, or on the way back to the dashboard: pick up what this tab was waiting for.
  // A stored entry is only a claim (the cascade may have finished or been released meanwhile),
  // so every one is checked right away instead of at the first poll tick.
  const restoredRef = useRef(false);
  useEffect(() => {
    if (restoredRef.current) return;
    restoredRef.current = true;
    const stored = readPendingDeletions();
    if (stored.length === 0) return;
    for (const { sessionId, tenantId } of stored) pendingTenantsRef.current.set(sessionId, tenantId);
    setPendingDeletions(new Set(pendingTenantsRef.current.keys()));
    void checkPending();
  }, [checkPending]);

  // Polling fallback for missed `sessionDeleted` events (plan §5 PR5 finding 3). SignalR
  // doesn't replay messages that fire while we're disconnected; the auto-reconnect rejoins
  // groups but does not back-fill events. Every 60s we ask each pending session what became of
  // its deletion (checkPending). The interval is conservative (≤ 5 reqs/min/user with a busy
  // admin), well under the rate limit.
  useEffect(() => {
    if (pendingDeletions.size === 0) return;
    const intervalId = setInterval(() => { void checkPending(); }, 60_000);
    return () => clearInterval(intervalId);
  }, [pendingDeletions, checkPending]);

  /** Open the confirm dialog for one or more sessions. Empty input is a no-op. */
  const deleteSessions = (targets: DeleteTarget[]) => {
    if (targets.length === 0) return;
    setDeleteTargets(targets);
  };

  /**
   * Apply the state side-effects of one classified DELETE response. `notify` is off for
   * bulk runs, which emit a single summary toast instead of one per session.
   */
  const applyDeleteAction = (action: DeleteResponseAction, notify: boolean) => {
    switch (action.kind) {
      case 'queued':
        setPendingDeletions((prev) => {
          const next = new Set(prev);
          next.add(action.sessionId);
          return next;
        });
        pendingTenantsRef.current.set(action.sessionId, action.tenantId);
        storePending();
        trackEvent("session_deletion_queued", { inAdminMode: adminMode, manifestId: action.manifestId ?? "" });
        if (notify) {
          addNotification(
            'info',
            'Deletion queued',
            'The cascade worker is draining this session. The row will disappear when it completes.',
            `session-delete-queued-${action.sessionId}`,
          );
        }
        return;

      case 'conflict':
        if (notify) addNotification('warning', action.title, action.message, `session-delete-conflict-${action.sessionId}`);
        return;

      case 'unavailable':
        if (notify) {
          addNotification(
            'warning',
            'Deletion temporarily unavailable',
            action.message,
            `session-delete-unavailable-${action.sessionId}`,
          );
        }
        return;

      case 'notFound':
        // Already gone server-side — remove from the table to match reality.
        onSessionDeleted(action.sessionId);
        return;

      case 'error':
        if (notify) addNotification('error', 'Delete failed', action.message, `session-delete-error-${action.sessionId}`);
        return;
    }
  };

  const confirmDelete = async () => {
    if (deleteTargets.length === 0) return;
    const targets = deleteTargets;

    // Always close the confirm dialog before any async work — the user already committed.
    setDeleteTargets([]);

    if (targets.length === 1) {
      const { sessionId, tenantId } = targets[0];
      try {
        const outcome = await deleteOutcome(sessionId, tenantId);
        applyDeleteAction(await classifyDeleteResponse(outcome, sessionId, tenantId), true);
      } catch (error) {
        // Errors in the catch are network / auth failures, not HTTP-status branches.
        console.error('Failed to delete session:', error);
        addNotification('error', 'Delete failed', 'Unable to reach the backend.', 'session-delete-network-error');
      }
      return;
    }

    trackEvent("session_bulk_delete_confirmed", { inAdminMode: adminMode, count: targets.length });

    // Bulk: per-session network failures become 'error' actions so the run continues and the
    // summary reports them. An expired token aborts the remaining requests — retrying each
    // one would only produce the same failure N times.
    const abort: { tokenExpired: TokenExpiredError | null } = { tokenExpired: null };
    const actions = await runWithConcurrency(targets, BULK_CONCURRENCY, async ({ sessionId, tenantId }): Promise<DeleteResponseAction> => {
      if (abort.tokenExpired) return { kind: 'error', sessionId, message: abort.tokenExpired.message };
      try {
        const outcome = await deleteOutcome(sessionId, tenantId);
        return await classifyDeleteResponse(outcome, sessionId, tenantId);
      } catch (error) {
        if (error instanceof TokenExpiredError) abort.tokenExpired = error;
        else console.error('Failed to delete session:', error);
        return { kind: 'error', sessionId, message: apiErrorText(error, 'Unable to reach the backend.') };
      }
    });

    for (const action of actions) applyDeleteAction(action, false);

    if (abort.tokenExpired) {
      addNotification('error', 'Session Expired', abort.tokenExpired.message, 'session-expired-error');
    }
    const summary = summarizeDeleteActions(actions);
    addNotification(summary.type, summary.title, summary.message, 'session-bulk-delete-summary');
  };

  const cancelDelete = () => {
    setDeleteTargets([]);
  };

  return {
    showDeleteConfirm,
    deleteTargets,
    pendingDeletions,
    deleteSessions,
    confirmDelete,
    cancelDelete,
  };
}
