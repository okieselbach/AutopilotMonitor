/**
 * Pure response-classification logic extracted from `useDeleteSession` so the dispatch
 * branches (202 cascade enqueued / 409 / 503 / other) can be unit-tested without React
 * rendering.
 *
 * The hook itself runs the side-effects (toast, SignalR group join, row removal); these
 * helpers describe *what* should happen for a given backend response.
 */
import type { ApiErrorCode } from "@/lib/apiErrorCodes";
import { ApiError } from "@/lib/apiClient";

/**
 * Backend body shape for the V2 cascade 202 response.
 * Mirrors `DeleteSessionFunction.BuildV2ResponseBody` in the Backend.
 */
export interface DeleteQueuedBody {
  success?: boolean;
  status?: string;
  manifestId?: string;
  message?: string;
}

/**
 * Backend body shape for 4xx/5xx responses: the error envelope (`SessionDeletionRejectedResponse`
 * — error, code, correlationId + the lock diagnostics). `message`/`hint` are the pre-envelope
 * names, still read during the backend → web deploy window.
 */
export interface DeleteErrorBody {
  error?: string;
  code?: string;
  correlationId?: string;
  deletionState?: string;
  manifestId?: string;
  /** @deprecated pre-envelope name of `error` */
  message?: string;
  /** @deprecated pre-envelope name of `code` */
  hint?: string;
}

/** Envelope codes of the 409 arms (Constants.ApiErrorCodes) plus their pre-envelope `hint` spellings. */
const POISONED_CODES: ReadonlySet<string> = new Set(["CascadePoisonedUseRestore" satisfies ApiErrorCode, "cascade_poisoned_use_restore"]);

export type DeleteResponseAction =
  | { kind: "queued"; sessionId: string; tenantId: string; manifestId: string | null }
  | { kind: "conflict"; sessionId: string; title: string; message: string; code: string | null }
  | { kind: "unavailable"; sessionId: string; message: string }
  | { kind: "notFound"; sessionId: string; message: string }
  | { kind: "error"; sessionId: string; message: string };

/**
 * Classify a `Response` from `DELETE /api/sessions/{id}` into the action the UI should
 * take. Reads the JSON body for non-2xx + 202 to surface the backend's `hint` strings;
 * the body is allowed to be missing/malformed (defensive — the backend always sends one,
 * but the network may corrupt it).
 */
export async function classifyDeleteResponse(
  response: Response | ApiError,
  sessionId: string,
  tenantId: string,
): Promise<DeleteResponseAction> {
  if (!(response instanceof ApiError) && response.status === 202) {
    const body = await safeJson<DeleteQueuedBody>(response);
    return {
      kind: "queued",
      sessionId,
      tenantId,
      manifestId: body?.manifestId ?? null,
    };
  }

  // A refused DELETE arrives as the ApiError fetchOk threw (status + parsed envelope); a raw
  // Response is still accepted for the 202 path and the classifier's own tests.
  const errorBody = response instanceof ApiError ? (response.body as DeleteErrorBody | null) : await safeJson<DeleteErrorBody>(response);
  const message = errorBody?.error ?? errorBody?.message ?? `HTTP ${response.status}`;

  if (response.status === 409) {
    const code = errorBody?.code ?? errorBody?.hint ?? null;
    const title = code !== null && POISONED_CODES.has(code)
      ? "Cascade poisoned"
      : "Cascade already in flight";
    return { kind: "conflict", sessionId, title, message, code };
  }

  if (response.status === 503) {
    return { kind: "unavailable", sessionId, message };
  }

  if (response.status === 404) {
    return { kind: "notFound", sessionId, message };
  }

  return { kind: "error", sessionId, message };
}

/**
 * SignalR dispatch: given a `sessionDeleted` payload and the current pending set,
 * return the sessionId to remove or `null` if the payload should be ignored
 * (no payload, no sessionId, or sessionId not in the pending set).
 */
export function dispatchSessionDeleted(
  payload: unknown,
  pendingIds: ReadonlySet<string>,
): string | null {
  if (typeof payload !== "object" || payload === null) return null;
  const id = (payload as { sessionId?: unknown }).sessionId;
  if (typeof id !== "string" || id.length === 0) return null;
  return pendingIds.has(id) ? id : null;
}

/**
 * Polling fallback dispatch: given the answer of `GET /api/sessions/{id}`, decide what became
 * of the cascade. 404 = row gone → "deleted". 200 with a deletion state that locks nothing = no
 * cascade runs (the lock was released, or the session was restored) → "released": stop waiting
 * and keep the row. Anything else = keep waiting; the next poll tick re-checks. We never clear
 * a pending row on an inconclusive answer (auth/rate-limit/transient errors, or a 200 whose
 * state is not known, should not trigger a false-positive removal).
 */
export type PollingDecision = "deleted" | "released" | "wait";

/** `SessionDeletionState.None`, and the empty value of a row from before that column existed. */
const NO_CASCADE_STATES: ReadonlySet<string> = new Set(["", "None"]);

export function classifyPollingResponse(status: number, deletionState?: string): PollingDecision {
  if (status === 404) return "deleted";
  if (status === 200 && deletionState !== undefined && NO_CASCADE_STATES.has(deletionState)) return "released";
  return "wait";
}

async function safeJson<T>(response: Response): Promise<T | null> {
  try {
    return (await response.json()) as T;
  } catch {
    return null;
  }
}
