/**
 * The calls of the e-mail updates (plan email-updates-subscription). The portal's three go through the apiClient
 * layer as the signed-in person. The two behind the mail links are anonymous, because the code or the token is the
 * only authority, so they are plain fetches like lib/push/pushApi.ts; their failures are the same ApiError.
 */
import { api } from "@/lib/api";
import { apiErrorFromResponse, fetchJson, jsonBody, parseJsonBody, type GetAccessToken } from "@/lib/apiClient";
import type {
  EmailUpdatesConfirmRequest,
  EmailUpdatesConfirmResponse,
  EmailUpdatesStatusResponse,
  EmailUpdatesSubscribeRequest,
  EmailUpdatesUnsubscribeResponse,
} from "@/lib/generated/wire-types.generated";

export function getEmailUpdates(getAccessToken: GetAccessToken): Promise<EmailUpdatesStatusResponse> {
  return fetchJson<EmailUpdatesStatusResponse>(api.emailUpdates.mine(), getAccessToken);
}

export function putEmailUpdates(request: EmailUpdatesSubscribeRequest, getAccessToken: GetAccessToken): Promise<EmailUpdatesStatusResponse> {
  return fetchJson<EmailUpdatesStatusResponse>(api.emailUpdates.mine(), getAccessToken, {
    method: "PUT",
    body: jsonBody<EmailUpdatesSubscribeRequest>(request),
  });
}

/** Cancel the pending request or unsubscribe; the answer is the status after it (none). */
export function endEmailUpdates(getAccessToken: GetAccessToken): Promise<EmailUpdatesStatusResponse> {
  return fetchJson<EmailUpdatesStatusResponse>(api.emailUpdates.mine(), getAccessToken, { method: "DELETE" });
}

/** The link pages wait this long for an answer, so a phone on a weak network still gets one. */
const LINK_CALL_TIMEOUT_MS = 20_000;

async function postAnonymous<T>(url: string, body?: string): Promise<T> {
  const response = await fetch(url, {
    method: "POST",
    headers: body === undefined ? undefined : { "Content-Type": "application/json" },
    body,
    signal: AbortSignal.timeout(LINK_CALL_TIMEOUT_MS),
  });
  if (!response.ok) throw await apiErrorFromResponse(response);
  return parseJsonBody<T>(response);
}

export function confirmEmailUpdates(code: string): Promise<EmailUpdatesConfirmResponse> {
  return postAnonymous<EmailUpdatesConfirmResponse>(api.emailUpdates.confirm(), jsonBody<EmailUpdatesConfirmRequest>({ code }));
}

/** Without a body: the route reads the token from the query only, like the one-click POST of mail clients. */
export function unsubscribeEmailUpdates(token: string): Promise<EmailUpdatesUnsubscribeResponse> {
  return postAnonymous<EmailUpdatesUnsubscribeResponse>(api.emailUpdates.unsubscribe(token));
}
