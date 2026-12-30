"use client";

import { useSyncExternalStore } from "react";
import { API_BASE_URL, LEGACY_DEVICE_HOST_URL_PROD, PORTAL_API_URL_PROD } from "@/lib/config";

/**
 * Whether this browser reaches the API address at all.
 *
 * A network that blocks the address leaves every API call without an HTTP answer, and the portal
 * then looks like one without access or without data. One such call proves little, so it only starts
 * a check against the anonymous health route: the route's own answer means the address is reachable
 * (that one call was slow), no answer or a foreign one means it is not. The notice above every page
 * (ApiUnreachableNoticeHost), ProtectedRoute and the redirects decided from the user's roles read the
 * result.
 *
 * Any API call that gets an HTTP answer puts the state back, and an unreachable address is asked
 * again on its own, so the notice leaves without a reload once the network lets the address through.
 */

export type ApiReachabilityStatus = "reachable" | "checking" | "unreachable";

/** The call that ended without an HTTP answer and started the check. */
export type NoAnswerSource = "auth_me" | "api_call";

export interface ApiReachability {
  status: ApiReachabilityStatus;
  /** While unreachable: the call that started the check. */
  source: NoAnswerSource | null;
  /**
   * While unreachable: whether the device API host answered the same question, so the block is on
   * exactly the API address. Null when this build has no second host to compare with.
   */
  deviceHostAnswered: boolean | null;
}

/** How long a check waits for the health route. */
const CHECK_TIMEOUT_MS = 8_000;

/** Failing calls start no further check sooner than this, and an unreachable address is asked again after it. */
export const RECHECK_AFTER_MS = 30_000;

const REACHABLE: ApiReachability = { status: "reachable", source: null, deviceHostAnswered: null };
const CHECKING: ApiReachability = { status: "checking", source: null, deviceHostAnswered: null };

/** The browser reports no network at all: that is not this address, and the browser says so itself. */
function browserOffline(): boolean {
  return typeof navigator !== "undefined" && navigator.onLine === false;
}

/**
 * Whether the health route at this origin answers as the API. A page the script can read but that
 * is not the route's answer (a proxy's block page) proves nothing. 429 does: the route limits how
 * often one address may ask, and the browsers of a whole office can share one address.
 */
async function answersAsApi(origin: string): Promise<boolean> {
  try {
    const response = await fetch(`${origin}/api/health`, {
      cache: "no-store",
      signal: AbortSignal.timeout(CHECK_TIMEOUT_MS),
    });
    if (response.status === 429) return true;
    if (!response.ok) return false;
    const body: unknown = await response.json();
    return typeof body === "object" && body !== null && typeof (body as { status?: unknown }).status === "string";
  } catch {
    return false;
  }
}

interface ApiReachabilityStore {
  getSnapshot: () => ApiReachability;
  subscribe: (onStoreChange: () => void) => () => void;
  /** An API call got an HTTP answer, whatever its status. */
  noteAnswer: () => void;
  /** An API call ended without an HTTP answer and its caller did not end it. */
  noteNoAnswer: (source: NoAnswerSource) => void;
  /** Asks the address now. Resolves true when it answered; false also when the browser is offline. */
  checkNow: () => Promise<boolean>;
}

/**
 * @param apiOrigin the API origin this build calls
 * @param deviceApiOrigin a second origin of the same backend to compare with, for the report only
 */
export function createApiReachability(apiOrigin: string, deviceApiOrigin: string | null): ApiReachabilityStore {
  const listeners = new Set<() => void>();
  let snapshot = REACHABLE;
  /** The check in flight: never two at a time. */
  let running: Promise<boolean> | null = null;
  let lastCheckEndedAt = Number.NEGATIVE_INFINITY;
  let recheckTimer: ReturnType<typeof setTimeout> | null = null;
  /** Counts API answers: a check that started before one must not overrule it. */
  let answers = 0;

  const set = (next: ApiReachability): void => {
    snapshot = next;
    for (const listener of [...listeners]) listener();
  };

  const cancelRecheck = (): void => {
    if (recheckTimer !== null) clearTimeout(recheckTimer);
    recheckTimer = null;
  };

  const check = (source: NoAnswerSource): Promise<boolean> => {
    running ??= ask(source).finally(() => {
      running = null;
    });
    return running;
  };

  const recheckLater = (source: NoAnswerSource): void => {
    cancelRecheck();
    recheckTimer = setTimeout(() => void check(source), RECHECK_AFTER_MS);
  };

  const ask = async (source: NoAnswerSource): Promise<boolean> => {
    cancelRecheck();
    // Nothing to learn while offline: the state stays, and an unreachable address is asked again later.
    if (browserOffline()) {
      if (snapshot.status === "unreachable") recheckLater(source);
      return false;
    }
    const answersBefore = answers;
    // A repeated check of an unreachable address keeps the notice, and what it reported, as they are.
    const first = snapshot.status !== "unreachable";
    if (first) set(CHECKING);
    // Asked at the same time as the API address, so its answer is there when the verdict is.
    const deviceHost = first && deviceApiOrigin ? answersAsApi(deviceApiOrigin) : null;
    const reachable = await answersAsApi(apiOrigin);
    const deviceHostAnswered = reachable || !deviceHost ? null : await deviceHost;
    lastCheckEndedAt = Date.now();
    // An API call got its answer while the check ran: the address answers, whatever the check saw.
    if (answers !== answersBefore) return true;
    if (reachable) {
      set(REACHABLE);
      return true;
    }
    if (first) set({ status: "unreachable", source, deviceHostAnswered });
    recheckLater(source);
    return false;
  };

  return {
    getSnapshot: () => snapshot,
    subscribe: (onStoreChange) => {
      listeners.add(onStoreChange);
      return () => listeners.delete(onStoreChange);
    },
    noteAnswer: () => {
      // The usual case, on every API call of a working portal.
      if (snapshot === REACHABLE) return;
      answers++;
      cancelRecheck();
      set(REACHABLE);
    },
    noteNoAnswer: (source) => {
      if (Date.now() - lastCheckEndedAt < RECHECK_AFTER_MS) return;
      void check(source);
    },
    checkNow: () => check(snapshot.source ?? "api_call"),
  };
}

// Only the build that calls the portal API has a second host to compare with: a local build calls its
// own origin, and a build put back onto the legacy device host would compare the host with itself.
const store = createApiReachability(API_BASE_URL, API_BASE_URL === PORTAL_API_URL_PROD ? LEGACY_DEVICE_HOST_URL_PROD : null);

// Statically prerendered markup assumes a reachable API, like a browser that has not called it yet.
const getServerSnapshot = (): ApiReachability => REACHABLE;

/** The API address as this tab last found it. A hook: call it from a component. */
export function useApiReachability(): ApiReachability {
  return useSyncExternalStore(store.subscribe, store.getSnapshot, getServerSnapshot);
}

/** For "Try again": asks the address now and resolves true when it answered. */
export function recheckApiNow(): Promise<boolean> {
  return store.checkNow();
}

/**
 * Runs one API call and reports whether the address answered: an HTTP answer of any status counts
 * as one, a call that ends without one starts the check. A call its caller ended itself (a page
 * change) says nothing about the address.
 */
export async function watchApiCall(
  source: NoAnswerSource,
  call: () => Promise<Response>,
  endedByCaller: () => boolean = () => false,
): Promise<Response> {
  let response: Response;
  try {
    response = await call();
  } catch (error) {
    if (!endedByCaller()) store.noteNoAnswer(source);
    throw error;
  }
  store.noteAnswer();
  return response;
}

/**
 * What a protected page shows while the sign-in call could not confirm the caller's access
 * (AuthContext's fallback to the token claims). Unreachable: nothing, because the notice above says
 * why and every call of the page would fail; a role-less "no access" page would be wrong. Still
 * being checked: a wait, so that page does not flash. With confirmed access the page always shows.
 */
export function pageWhileAccessUnconfirmed(
  accessUnconfirmed: boolean,
  status: ApiReachabilityStatus,
): "page" | "wait" | "nothing" {
  if (!accessUnconfirmed || status === "reachable") return "page";
  return status === "checking" ? "wait" : "nothing";
}

/** The part of the signed-in user this module reads (AuthContext's UserInfo). */
type AccessUser = { accessUnconfirmed?: boolean } | null;

function accessSettled(user: AccessUser, status: ApiReachabilityStatus): boolean {
  return pageWhileAccessUnconfirmed(user?.accessUnconfirmed === true, status) === "page";
}

/**
 * False while the sign-in call left the user's roles unread and the API address is unreachable or
 * still being checked. Missing roles decide nothing then: a redirect taken for "a user without
 * roles" would leave an admin on the wrong page once the address answers. A hook: call it from a
 * component.
 */
export function useAccessSettled(user: AccessUser): boolean {
  return accessSettled(user, useApiReachability().status);
}

/** {@link useAccessSettled} at this moment, for an effect that routes once instead of rendering the answer. */
export function isAccessSettledNow(user: AccessUser): boolean {
  return accessSettled(user, store.getSnapshot().status);
}
