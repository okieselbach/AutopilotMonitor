"use client";

import { useCallback, useEffect, useRef, useState } from "react";
import { api } from "@/lib/api";
import { useLatest } from "@/hooks/useLatest";
import { extractContinuation } from "@/lib/paginationLink";
import { asGuidOrUndefined } from "@/lib/inputValidation";
import { boundTenantToDelegatedScope } from "@/lib/delegatedScope";
import { mergeSessionsById } from "@/lib/sessionSearchMerge";
import { isHomeTenantTarget } from "@/lib/homeTenantScope";
import { hasTenantReadScope } from "@/lib/tenantScope";
import { useSignalRResync } from "@/contexts/SignalRContext";
import { useDisconnectedFallbackPoll } from "@/hooks/useDisconnectedFallbackPoll";
import { type NotificationType, notifyApiError } from "@/contexts/NotificationContext";
import type { Session } from "../types";
import type { SignalRMessageName } from "@/lib/signalrMessages";
import type { BlockedDeviceListResponse, SearchSessionsResponse, SessionListResponse } from "@/lib/generated/wire-types.generated";
import { ApiError, fetchJson, nullOnApiError } from "@/lib/apiClient";
import { retryCutOffCall } from "@/lib/retryCutOffCall";
import { getSessionsFetchPageSize } from "./sessionsPageSize";

// Server-side search sweep bounds: per request the backend looks at up to ten index rows per
// requested item (free text) and returns only matches; the client follows nextLink until it has
// a comfortable result set or the cap is reached — instead of the former loadAll() walk
// that downloaded the ENTIRE session history to search it client-side.
const SEARCH_PAGE_SIZE = 100;
const SEARCH_MAX_REQUESTS = 10;
const SEARCH_TARGET_MATCHES = 50;

type AddNotification = (
  type: NotificationType,
  title: string,
  message: string,
  key?: string,
  href?: string,
) => void;

interface User {
  isTenantAdmin?: boolean;
  isGlobalAdmin?: boolean;
  isGlobalReader?: boolean;
  isDelegated?: boolean;
  delegatedTenantIds?: string[];
  role?: string | null;
}

interface SignalRApi {
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  on: (event: SignalRMessageName, handler: (...args: any[]) => void) => void;
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  off: (event: SignalRMessageName, handler: (...args: any[]) => void) => void;
  isConnected: boolean;
  joinGroup: (group: string) => Promise<void>;
  leaveGroup: (group: string) => Promise<void>;
}

interface UseDashboardSessionsParams {
  user: User | null | undefined;
  tenantId: string | null | undefined;
  /**
   * Cross-tenant mode: drives the `/global/sessions` endpoint choice + cross-tenant event acceptance.
   * True for a real GA in GA mode AND for a delegated ("MSP") admin (whose aggregate the backend bounds
   * to the managed subset). Named globalAdminMode for back-compat; see {@link joinGlobalAdmins}.
   */
  globalAdminMode: boolean;
  /**
   * Whether to join the cross-tenant `global-admins` SignalR broadcast group. Real GA only — a delegated
   * caller has no platform scope and would be rejected (403); they rely on the per-tenant gap refetch.
   */
  joinGlobalAdmins: boolean;
  tenantIdFilter: string;
  adminMode: boolean;
  getAccessToken: (forceRefresh?: boolean) => Promise<string | null>;
  addNotification: AddNotification;
  setBlockedDevicesSet: (next: Set<string>) => void;
  signalR: SignalRApi;
}

export interface UseDashboardSessionsReturn {
  sessions: Session[];
  loading: boolean;
  hasMore: boolean;
  loadingMore: boolean;
  loadingAll: boolean;
  refetch: () => void;
  refetchWith: (tenantIdOverride: string) => void;
  loadMore: () => void;
  loadAll: () => void;
  /**
   * Server-side search sweep for the dashboard search box: fetches only sessions matching
   * the query (backend `q=` filter) and merges them into the loaded list, instead of
   * downloading the whole history like loadAll(). Runs at most ONCE per query (the
   * auto-sweep effect refires on every loading-flag toggle; a sweep that adds no new
   * sessions leaves the trigger conditions unchanged — without the guard that loops the
   * same request forever). Pass force for the explicit "Search all sessions" button.
   * Falls back to loadAll() for delegated (MSP) callers in cross-tenant mode — the
   * global search route has no delegated tier.
   */
  searchAll: (query: string, opts?: { force?: boolean }) => void;
  removeSession: (sessionId: string) => void;
}

/**
 * Owns the dashboard's session list lifecycle:
 *  - initial fetch (gated on user role + tenantId/globalAdminMode readiness)
 *  - SignalR group joining (tenant + global-admins) and live update handlers
 *  - refetch after every connection gap
 *  - paginated load-more via cursor
 *  - blocked-devices sync after each fresh fetch
 *  - reset-on-globalAdminMode-toggle
 */
export function useDashboardSessions({
  user,
  tenantId,
  globalAdminMode,
  joinGlobalAdmins,
  tenantIdFilter,
  adminMode,
  getAccessToken,
  addNotification,
  setBlockedDevicesSet,
  signalR,
}: UseDashboardSessionsParams): UseDashboardSessionsReturn {
  const { on, off, isConnected, joinGroup, leaveGroup } = signalR;

  const [sessions, setSessions] = useState<Session[]>([]);
  const [loading, setLoading] = useState(true);
  const [hasMore, setHasMore] = useState(false);
  const [loadingMore, setLoadingMore] = useState(false);
  // True only while the progressive loadAll() sweep runs — loadMore() sets just
  // loadingMore. Lets the UI label a full sweep differently from a single batch.
  const [loadingAll, setLoadingAll] = useState(false);
  const [continuation, setContinuation] = useState<string | null>(null);

  // Refs for SignalR handlers to access current filter state without restarting subscriptions
  const tenantIdFilterRef = useLatest(tenantIdFilter);
  const globalAdminModeRef = useLatest(globalAdminMode);
  const tenantIdRef = useLatest(tenantId);
  // Delegated ("MSP") bound for the cross-tenant filter: a delegated reader (no platform scope) may only
  // drill a managed tenant. Refs so the fetch closure reads live values without re-creating it (matches the
  // other scope refs). isDelegatedScope excludes a delegated user who is ALSO GA/Reader (those are unbounded).
  const isDelegatedScopeRef = useLatest(!!user?.isDelegated && !user?.isGlobalAdmin && !user?.isGlobalReader);
  const delegatedTenantIdsRef = useLatest(user?.delegatedTenantIds);

  // Refs for fetch closures (refetch is called from various effects/handlers and should
  // always see current filter values without forcing dependency-driven recreation)
  const adminModeRef = useLatest(adminMode);
  const joinGlobalAdminsRef = useLatest(joinGlobalAdmins);
  const continuationRef = useLatest(continuation);

  // Synchronous lock: set true BEFORE the first await so two triggers in the same
  // render cycle (pagination effect + debounced search effect in page.tsx) cannot
  // both pass the guard. The state-mirrored `loadingMore` flag lags by one tick
  // and is insufficient for that race.
  const fetchLockRef = useRef(false);
  // Cancellation token for the progressive loadAll() loop. Bumped whenever the
  // session list is being reset (refetch/refetchWith/unmount) so an in-flight
  // loop stops appending to a now-stale list.
  const loadAllTokenRef = useRef(0);
  // Generation counter for the session-fetch lifecycle. Bumped on every
  // refetch/refetchWith/global-mode-toggle so an in-flight loadMore that started
  // under the previous filter scope cannot land its result (or its now-stale
  // continuation token) into the new scope. Without this guard, a no-filter
  // loadMore that resolves AFTER a with-filter refetch would clobber the
  // freshly-set continuation with a token whose fingerprint binds to a different
  // (filterTenantId, days) tuple → next loadMore round-trips it back to the
  // backend → 400 filter_mismatch → auto-load-more retries forever → buttons flicker.
  const fetchGenRef = useRef(0);
  // Counts the answered first pages: a background re-read that fails after a later one loaded the
  // list has nothing left to retry or to report.
  const firstPageAnswersRef = useRef(0);
  // Tenant filter as captured at the time of the last refetch/refetchWith. Continuation
  // tokens bind to (filterTenantId, days) at the issuing call — pagination is only valid
  // while that scope is unchanged. Using the live `tenantIdFilterRef` for fetches would
  // mismatch the continuation fingerprint whenever the user types between Submit clicks
  // (the live ref updates per-keystroke; the filter input drives client-side display via
  // effectiveSessions but is NOT applied to the backend until Submit / refetch).
  const submittedTenantIdFilterRef = useRef<string>("");
  // Last query a server sweep was started for. The auto-sweep effect in page.tsx refires
  // whenever loadingMore toggles; a sweep whose matches are all already loaded changes
  // nothing the effect watches, so without this once-per-query latch the same request
  // would loop indefinitely (observed live post-deploy: ~6 req/s). Cleared on
  // refetch/refetchWith/mode-toggle so a new backend scope may search again.
  // (Declared with the other refs, BEFORE the callbacks that mutate it — the React
  // compiler only recognizes ref mutations as legal when the useRef declaration
  // precedes the closure.)
  const lastServerSearchRef = useRef<string | null>(null);

  const hasInitialFetch = useRef(false);
  const prevGlobalAdminModeRef = useRef(globalAdminMode);
  const hasJoinedGroup = useRef(false);

  const fetchBlockedDevices = useCallback(async (currentSessions: Session[]) => {
    // The block list is a platform read (GlobalReadOrAdmin): a delegated admin's cross-tenant view
    // would only collect 403s.
    if (!adminModeRef.current || !joinGlobalAdminsRef.current) {
      setBlockedDevicesSet(new Set());
      return;
    }

    try {
      const tenantIds = [...new Set(currentSessions.map((s) => s.tenantId))];

      if (tenantIds.length === 0) {
        setBlockedDevicesSet(new Set());
        return;
      }

      const results = await Promise.allSettled(
        tenantIds.map((tid) =>
          fetchJson<BlockedDeviceListResponse>(api.devices.blocked(tid), getAccessToken).catch(nullOnApiError),
        ),
      );

      const newSet = new Set<string>();
      results.forEach((result) => {
        if (result.status === "fulfilled" && result.value?.blocked) {
          for (const device of result.value.blocked) {
            newSet.add(`${device.tenantId}:${device.serialNumber}`);
          }
        }
      });

      setBlockedDevicesSet(newSet);
    } catch (error) {
      console.error("Failed to fetch blocked devices:", error);
    }
  }, [getAccessToken, setBlockedDevicesSet, adminModeRef, joinGlobalAdminsRef]);

  // Internal batch fetcher — returns data without touching state so callers can
  // decide how to apply it (single append vs. progressive loop). First-page calls use
  // getInitialSessionsPageSize() (Pattern B2: typically 10; the auth bootstrap seeds the
  // same URL, see lib/dashboardSeed.ts). Own-tenant load-more keeps that size so the
  // user-visible cadence is uniform; cross-tenant follow-up pages batch larger, because
  // every such page costs one backend query per enrolled tenant (see sessionsPageSize.ts).
  // `background` marks a re-read nobody asked for: it gets a second try before a failure is reported.
  const fetchSessionsBatch = useCallback(async (
    loadMoreContinuation?: string,
    globalTenantIdOverride?: string,
    background = false,
  ): Promise<{ sessions: Session[]; hasMore: boolean; nextContinuation: string | null } | null> => {
    const gen = fetchGenRef.current;
    const answersBefore = firstPageAnswersRef.current;
    const isObsolete = () => gen !== fetchGenRef.current || answersBefore !== firstPageAnswersRef.current;
    try {
      // Use the SUBMITTED filter (last refetch's value) instead of the live ref so
      // a loadMore-with-continuation always queries with the same filter scope the
      // continuation was issued for. globalTenantIdOverride wins (refetchWith path).
      const rawFilter = globalTenantIdOverride !== undefined ? globalTenantIdOverride : submittedTenantIdFilterRef.current.trim();
      // Defense-in-depth: a delegated caller must never request a tenant outside its managed set, even via a
      // hand-crafted ?tenant= deep link or a free-typed GUID — drop it to the bounded aggregate. The backend
      // bounds this too; this just keeps the client from ever asking for an unmanaged tenant.
      const effectiveTenantFilter = boundTenantToDelegatedScope(
        asGuidOrUndefined(rawFilter), isDelegatedScopeRef.current, delegatedTenantIdsRef.current);
      // A delegated ("MSP") caller filtering on their OWN home tenant routes to the JWT-bound member
      // list — their access there is member-based, and the /global/ path is bounded to the managed
      // set (would return empty). Mirrors the scope hooks' routeGlobal carve-out.
      const homeSelected = isDelegatedScopeRef.current &&
        isHomeTenantTarget(asGuidOrUndefined(rawFilter), tenantIdRef.current ?? undefined);
      const crossTenant = globalAdminModeRef.current && !homeSelected;
      const pageSize = getSessionsFetchPageSize({ continuation: !!loadMoreContinuation, crossTenant });
      const opts = loadMoreContinuation
        ? { pageSize, continuation: loadMoreContinuation }
        : { pageSize };
      const endpoint = crossTenant
        ? api.globalSessions.list(effectiveTenantFilter, undefined, opts)
        // Own-tenant list: the backend takes the tenant from the JWT and ignores a tenantId query
        // (GetSessionsFunction, ParseQuery acceptFilterTenantId:false), so none is sent — and the
        // URL is the one the auth bootstrap seeds (lib/dashboardSeed.ts), whether or not the tenant
        // id is known yet.
        : api.sessions.list(undefined, undefined, opts);

      let data: SessionListResponse;
      try {
        const load = () => fetchJson<SessionListResponse>(endpoint, getAccessToken);
        data = await (background ? retryCutOffCall(load, isObsolete) : load());
      } catch (err) {
        if (!(err instanceof ApiError)) throw err;
        // Surface the backend's error reason (e.g. "Invalid continuation token (filter_mismatch).")
        // so a stale-token race is diagnosable from the UI.
        console.error(`Failed to fetch sessions (${err.status}): ${err.message}`);
        notifyApiError(addNotification, "Backend Error", err, "backend-error", "Failed to fetch sessions.");
        return null;
      }
      if (!loadMoreContinuation) firstPageAnswersRef.current++;
      const nextContinuation = extractContinuation(data.nextLink);
      return {
        sessions: data.sessions || [],
        hasMore: !!nextContinuation,
        nextContinuation,
      };
    } catch (error) {
      console.error("Failed to fetch sessions:", error);
      if (background && isObsolete()) return null;
      addNotification(
        "error",
        "Backend Not Reachable",
        "The portal can't reach the Autopilot Monitor API.",
        "backend-unreachable",
      );
      return null;
    }
  }, [getAccessToken, addNotification, globalAdminModeRef, tenantIdRef, isDelegatedScopeRef, delegatedTenantIdsRef]);

  // High-level fetch that applies result to state (initial load + single load-more).
  const fetchSessions = useCallback(async (
    loadMoreContinuation?: string,
    globalTenantIdOverride?: string,
    background = false,
  ) => {
    // Capture generation BEFORE the await — if a refetch/global-mode-toggle bumps it
    // while we're in flight, our result is stale and must not land in state.
    const myGen = fetchGenRef.current;
    const result = await fetchSessionsBatch(loadMoreContinuation, globalTenantIdOverride, background);

    // Stale fetch — a newer refetch has taken over. Drop the result silently.
    // Don't even toggle loading flags: the active refetch owns those.
    if (myGen !== fetchGenRef.current) return;

    if (result) {
      if (loadMoreContinuation) {
        setSessions((prev) => [...prev, ...result.sessions]);
      } else {
        setSessions(result.sessions);
        fetchBlockedDevices(result.sessions);
      }
      setHasMore(result.hasMore);
      setContinuation(result.nextContinuation);
    } else if (loadMoreContinuation) {
      // Auto-load-more failure (e.g. 400 from a stale continuation token).
      // Stop the retry loop so the page.tsx auto-load-more effect doesn't hammer
      // the backend with the same broken request. User can refresh to recover.
      setHasMore(false);
      setContinuation(null);
    }

    setLoading(false);
    setLoadingMore(false);
  }, [fetchSessionsBatch, fetchBlockedDevices]);

  /** Page 1 again without the user asking for it. */
  const refreshInBackground = useCallback(() => fetchSessions(undefined, undefined, true), [fetchSessions]);

  const refetch = useCallback(() => {
    loadAllTokenRef.current++; // cancel any in-flight progressive loader
    fetchGenRef.current++; // invalidate any in-flight loadMore result
    lastServerSearchRef.current = null; // new backend scope → server search may run again
    // Capture the live filter as the new submitted scope — subsequent loadMore
    // calls will query under this filter regardless of further keystrokes.
    submittedTenantIdFilterRef.current = tenantIdFilterRef.current;
    // Reset continuation/hasMore synchronously so a stale loadMore that fired
    // before us cannot leave its no-filter token in state if it resolves first.
    setContinuation(null);
    setHasMore(false);
    setLoading(true);
    fetchSessions();
  }, [fetchSessions, tenantIdFilterRef]);

  const refetchWith = useCallback((tenantIdOverride: string) => {
    loadAllTokenRef.current++; // cancel any in-flight progressive loader
    fetchGenRef.current++; // invalidate any in-flight loadMore result
    lastServerSearchRef.current = null; // new backend scope → server search may run again
    submittedTenantIdFilterRef.current = tenantIdOverride;
    setContinuation(null);
    setHasMore(false);
    setLoading(true);
    fetchSessions(undefined, tenantIdOverride);
  }, [fetchSessions]);

  const loadMore = useCallback(() => {
    if (!continuationRef.current || fetchLockRef.current) return;
    fetchLockRef.current = true;
    setLoadingMore(true);
    fetchSessions(continuationRef.current).finally(() => {
      fetchLockRef.current = false;
    });
  }, [fetchSessions, continuationRef]);

  // Progressive loader — fetches ALL remaining sessions batch by batch.
  // Used when search is active and local results are insufficient.
  const loadAll = useCallback(async () => {
    if (!continuationRef.current || fetchLockRef.current) return;
    fetchLockRef.current = true;
    const myToken = ++loadAllTokenRef.current;
    setLoadingMore(true);
    setLoadingAll(true);
    try {
      let currentContinuation: string | null = continuationRef.current;
      while (currentContinuation && loadAllTokenRef.current === myToken) {
        const result = await fetchSessionsBatch(currentContinuation);
        if (!result || loadAllTokenRef.current !== myToken) break;

        setSessions((prev) => [...prev, ...result.sessions]);
        setContinuation(result.nextContinuation);
        setHasMore(result.hasMore);
        currentContinuation = result.hasMore ? result.nextContinuation : null;
      }
    } finally {
      fetchLockRef.current = false;
      setLoadingMore(false);
      setLoadingAll(false);
    }
  }, [fetchSessionsBatch, continuationRef]);

  // Server-side search sweep — see UseDashboardSessionsReturn.searchAll. Shares the
  // fetchLock/loadAllToken discipline with loadAll() so refetch/unmount cancels it and
  // the two sweeps can never interleave.
  const searchAll = useCallback(async (query: string, opts?: { force?: boolean }) => {
    const q = query.trim();
    if (q.length < 2 || fetchLockRef.current) return;
    if (!opts?.force && lastServerSearchRef.current === q) return;
    // Latch BEFORE the first await — also on failure: retrying a failing query in a
    // tight loop is exactly the storm this guard exists to prevent. The explicit
    // "Search all sessions" button bypasses via force.
    lastServerSearchRef.current = q;

    const rawFilter = submittedTenantIdFilterRef.current.trim();
    const homeSelected = isDelegatedScopeRef.current &&
      isHomeTenantTarget(asGuidOrUndefined(rawFilter), tenantIdRef.current ?? undefined);
    const useGlobal = globalAdminModeRef.current && !homeSelected;

    // Delegated (MSP) callers in cross-tenant mode have no access to the global search
    // route (GlobalReadOrAdmin) — keep their previous full-sweep behavior.
    if (useGlobal && isDelegatedScopeRef.current) {
      await loadAll();
      return;
    }

    fetchLockRef.current = true;
    const myToken = ++loadAllTokenRef.current;
    setLoadingMore(true);
    setLoadingAll(true);
    try {
      const effectiveTenantFilter = boundTenantToDelegatedScope(
        asGuidOrUndefined(rawFilter), isDelegatedScopeRef.current, delegatedTenantIdsRef.current);

      let continuation: string | undefined;
      let matches = 0;
      for (let round = 0; round < SEARCH_MAX_REQUESTS && loadAllTokenRef.current === myToken; round++) {
        const endpoint = useGlobal
          ? api.globalSessions.search(q, effectiveTenantFilter, { pageSize: SEARCH_PAGE_SIZE, continuation })
          : api.sessions.search(q, { pageSize: SEARCH_PAGE_SIZE, continuation });
        let data: SearchSessionsResponse;
        try {
          data = await fetchJson<SearchSessionsResponse>(endpoint, getAccessToken);
        } catch (err) {
          if (!(err instanceof ApiError)) throw err;
          console.error(`Server-side session search failed (${err.status})`);
          break;
        }
        if (loadAllTokenRef.current !== myToken) break;

        // No `fields` projection on the search, so every hit is a complete session.
        const found = (data.sessions || []) as Session[];
        if (found.length > 0) {
          matches += found.length;
          setSessions((prev) => mergeSessionsById(prev, found));
        }

        const next = extractContinuation(data.nextLink);
        if (!next || matches >= SEARCH_TARGET_MATCHES) break;
        continuation = next;
      }
    } catch (error) {
      console.error("Server-side session search failed:", error);
    } finally {
      fetchLockRef.current = false;
      setLoadingMore(false);
      setLoadingAll(false);
    }
  }, [getAccessToken, loadAll, globalAdminModeRef, tenantIdRef, isDelegatedScopeRef, delegatedTenantIdsRef]);

  const removeSession = useCallback((sessionId: string) => {
    setSessions((prev) => prev.filter((s) => s.sessionId !== sessionId));
  }, []);

  // Cancel any in-flight progressive loadAll() loop on unmount so it
  // doesn't call setSessions against a torn-down component.
  useEffect(() => {
    return () => {
      // Intentionally the LIVE ref at unmount time — bumping the counter is the
      // cancellation signal; a snapshot taken at mount would cancel nothing.
      // eslint-disable-next-line react-hooks/exhaustive-deps
      loadAllTokenRef.current++;
    };
  }, []);

  // Initial fetch — gated on user role + tenant readiness
  useEffect(() => {
    if (user && !hasTenantReadScope(user)) {
      return; // regular users are redirected elsewhere; don't fetch
    }
    if (!globalAdminMode && !tenantId) return; // wait for real tenant ID
    if (hasInitialFetch.current) return;
    hasInitialFetch.current = true;

    // Anchor the submitted filter to whatever the input started with (typically "")
    // so the first paginated loadMore queries under the same scope as the initial fetch.
    submittedTenantIdFilterRef.current = tenantIdFilterRef.current;
    fetchSessions();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [user, tenantId, globalAdminMode]);

  // Join tenant SignalR group
  useEffect(() => {
    if (isConnected && !hasJoinedGroup.current) {
      const groupName = `tenant-${tenantId}`;
      hasJoinedGroup.current = true;
      joinGroup(groupName);
    }

    return () => {
      if (hasJoinedGroup.current) {
        const groupName = `tenant-${tenantId}`;
        leaveGroup(groupName);
        hasJoinedGroup.current = false;
      }
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isConnected, tenantId]);

  // Refetch after every connection gap: sessions pushed meanwhile were missed.
  useSignalRResync(() => {
    if (hasInitialFetch.current) refreshInBackground();
  });

  // Without a live connection the list re-reads every 30 s instead (page 1, like the resync).
  useDisconnectedFallbackPoll(isConnected, true, () => {
    if (hasInitialFetch.current) refreshInBackground();
  });

  // Join the cross-tenant global-admins broadcast group while in GA mode. Real GA only (joinGlobalAdmins) — a
  // delegated ("MSP") caller has no platform scope and would be rejected (403); the dashboard still reads
  // the bounded aggregate and recovers live state via the gap refetch above. The global notification
  // bell holds the same group for the whole session: group membership is reference-counted per name in the
  // SignalR layer, so the cleanup's leave drops only the dashboard's own reference (an unconditional leave
  // whenever GA mode was off used to drop the bell's membership as well).
  useEffect(() => {
    if (!isConnected || !joinGlobalAdmins) return;

    console.log("[Dashboard] joining global-admins group");
    joinGroup("global-admins");

    return () => {
      console.log("[Dashboard] leaving global-admins group");
      leaveGroup("global-admins");
    };
  }, [isConnected, joinGlobalAdmins, joinGroup, leaveGroup]);

  // SignalR listeners — re-register when connection cycles
  useEffect(() => {
    const handleNewSession = (...args: unknown[]) => {
      const data = args[0] as { sessionId: string; tenantId: string; session: Session } | undefined;
      if (!data) return;
      console.log("New session registered", data);

      if (!globalAdminModeRef.current && tenantIdRef.current && data.tenantId !== tenantIdRef.current) {
        console.log(`Ignoring newSession from tenant ${data.tenantId} (not in global mode, own tenant: ${tenantIdRef.current})`);
        return;
      }

      const activeFilter = tenantIdFilterRef.current.trim();
      if (globalAdminModeRef.current && activeFilter && data.tenantId !== activeFilter) {
        console.log(`Ignoring newSession from tenant ${data.tenantId} (filtered to ${activeFilter})`);
        return;
      }

      if (data.session) {
        setSessions((prevSessions) => {
          const sessionIndex = prevSessions.findIndex((s) => s.sessionId === data.session.sessionId);
          if (sessionIndex >= 0) {
            const updated = [...prevSessions];
            updated[sessionIndex] = data.session;
            return updated;
          }
          return [data.session, ...prevSessions];
        });
      } else {
        console.warn("newSession event received without session data, falling back to fetch");
        refreshInBackground();
      }
    };

    const handleNewEvents = (...args: unknown[]) => {
      const data = args[0] as { sessionId: string; tenantId: string; eventCount: number; sessionUpdate?: Partial<Session>; session?: Session } | undefined;
      if (!data) return;
      console.log("New events notification received on dashboard", data);

      const update = data.sessionUpdate || data.session;
      if (update) {
        setSessions((prevSessions) => {
          const sessionIndex = prevSessions.findIndex((s) => s.sessionId === data.sessionId);
          if (sessionIndex >= 0) {
            const updated = [...prevSessions];
            updated[sessionIndex] = { ...prevSessions[sessionIndex], ...update };
            return updated;
          }
          return prevSessions;
        });
      }
    };

    on("newSession", handleNewSession);
    on("newevents", handleNewEvents);

    return () => {
      off("newSession", handleNewSession);
      off("newevents", handleNewEvents);
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isConnected]);

  // Refetch + reset visible state when Global Admin mode changes. Compares against the previous
  // value instead of skipping the first run: StrictMode runs every effect twice on mount in
  // development, and a skipped-first-run latch read the second run as a toggle and fetched
  // before sign-in was ready.
  useEffect(() => {
    if (prevGlobalAdminModeRef.current === globalAdminMode) return;
    prevGlobalAdminModeRef.current = globalAdminMode;

    fetchGenRef.current++; // invalidate any in-flight loadMore from the previous mode
    lastServerSearchRef.current = null; // new backend scope → server search may run again
    submittedTenantIdFilterRef.current = tenantIdFilterRef.current;
    setSessions([]);
    setContinuation(null);
    setHasMore(false);
    setLoading(true);
    fetchSessions();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [globalAdminMode]);

  return {
    sessions,
    loading,
    hasMore,
    loadingMore,
    loadingAll,
    refetch,
    refetchWith,
    loadMore,
    loadAll,
    searchAll,
    removeSession,
  };
}
