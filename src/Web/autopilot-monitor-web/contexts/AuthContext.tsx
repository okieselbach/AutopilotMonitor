"use client";

import React, { createContext, useContext, useEffect, useMemo, useState, useCallback, useRef } from 'react';
import { PublicClientApplication, AccountInfo, InteractionStatus, InteractionRequiredAuthError, BrowserAuthError } from '@azure/msal-browser';
import { MsalProvider, useMsal, useIsAuthenticated } from '@azure/msal-react';
import { msalConfig, loginRequest, buildLoginRequest, apiRequest, activeAuthApp, buildMsalConfig, clientIdForApp } from '@/lib/msalConfig';
import {
  classifyEntraAuthError,
  clearLoginAttemptApp,
  clearLoginFallback,
  getSelectedAuthApp,
  legacyConfigured,
  loginFallbackActive,
  markLoginDeclined,
  otherApp,
  requestRehome,
  setLoginAttemptApp,
  setSelectedAuthApp,
  shouldRehome,
  tryBeginLoginFallback,
} from '@/lib/authApp';
import { api } from '@/lib/api';
import { apiErrorFromResponse } from '@/lib/apiClient';
import { watchApiCall } from '@/lib/apiReachability';
import { fetchAuthMeWithFreshToken } from '@/lib/authMeFreshToken';
import { classifyAuthMeRefusal } from '@/lib/authMeRefusal';
import { clearCachedAuthFetch } from '@/lib/cachedAuthFetch';
import { trackEvent } from '@/lib/appInsights';
import { seedDashboardFirstFetch } from '@/lib/dashboardSeed';
import { captureSignupConsentFromUrl, hasSignupConsent, stripSignupConsentParam } from '@/lib/signupConsent';
import { storedConfigHeaders } from '@/lib/storedConfigHint';
import { abandonViewAs, captureViewAsFromUrl, stripViewAsParams, viewAsHeaders } from '@/lib/viewAs';
import { peekPostLoginReturnUrl } from '@/lib/postLoginReturn';
import { DEFAULT_PORTAL_LANDING } from '@/lib/hostRouting';
import {
  authErrorCode,
  consumeRedirectRecovery,
  decideRedirectOutcome,
  markLoginFailed,
  purgeMsalRedirectState,
  readBootAuthResponse,
  redirectRetried,
  tryBeginRedirectRetry,
} from '@/lib/redirectRecovery';
import type { AuthMeResponse } from '@/types/auth';

// Before the auth/me prefetch below can fire: a get-started sign-in carries its Terms + DPA tick
// into portal as ?signupConsent=1 (lib/signupConsent.ts). The address bar is cleaned on mount.
captureSignupConsentFromUrl();
// Same for a Global Admin's ?viewAs= (lib/viewAs.ts): the first auth/me must already carry it.
captureViewAsFromUrl();

// Before MSAL touches the URL: whether this page load is a sign-in return (lib/redirectRecovery.ts).
const bootAuthResponse = readBootAuthResponse(typeof window !== 'undefined' ? window.location.hash : '');

// Initialize MSAL instance for the ACTIVE app registration (dual app-reg window: the
// selection was decided at module boot in lib/msalConfig.ts; app switches always reload).
const msalInstance = new PublicClientApplication(msalConfig);

// Track MSAL initialization state so components can wait for it.
let msalReady = false;

// A sign-in redirect started below is leaving the page: loading must not end (the landing would
// show for the rest of the navigation). A back-forward-cache restore of that page reloads instead
// of resuming a frozen, never-settling init.
let navigatingAway = false;
if (typeof window !== 'undefined') {
  window.addEventListener('pageshow', (event) => {
    if (event.persisted && navigatingAway) window.location.reload();
  });
}

/**
 * Runs a redirect that leaves the page. With MSAL's default navigation the redirect promise does not
 * settle before the unload, so this only returns when the redirect could not leave the page.
 */
async function leaveWithRedirect(redirect: () => Promise<void>): Promise<void> {
  navigatingAway = true;
  try {
    await redirect();
  } catch (error) {
    console.error('[Auth] Sign-in redirect could not start:', error);
  }
  navigatingAway = false;
}

// Prefetch: store the in-flight auth/me Promise (not the resolved value) so
// fetchUserInfo can await it instead of racing a duplicate fetch when the
// prefetch hasn't settled yet. Resolves to auth/me's answer to the cached
// token, or null if token acquisition or the request failed.
// Runs as a fire-and-forget side-effect — MUST NOT block msalInitPromise,
// otherwise a cold backend would keep the UI on a white screen.
let prefetchedAuthMePromise: Promise<Response | null> | null = null;

/**
 * auth/me, the same request for the prefetch and fetchUserInfo. The 8-second timeout keeps a cold Azure Function
 * start from blocking the landing page spinner indefinitely (fetchUserInfo then falls back to token claims). It ends
 * when the answer arrives, so the prefetch's body is still readable when fetchUserInfo reads it later.
 * Ending without an answer, the timeout included, starts the check whether the API address is reachable at all
 * (lib/apiReachability.ts).
 */
async function requestAuthMe(accessToken: string): Promise<Response> {
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 8000);
  try {
    return await watchApiCall('auth_me', () => fetch(api.auth.me({ signupConsent: hasSignupConsent() }), {
      headers: {
        'Authorization': `Bearer ${accessToken}`,
        ...viewAsHeaders(),
        // After the terms tick or a settings save, auth/me must not come from an older copy.
        ...storedConfigHeaders(),
      },
      signal: controller.signal,
    }));
  } finally {
    clearTimeout(timeout);
  }
}

// Post-login re-homing inputs (see lib/authApp.ts shouldRehome): set by the redirect handler
// below for the page load that completed a redirect sign-in, consumed by the first auth/me.
let redirectLoginCompleted = false;
let redirectLoginViaFallback = false;

/**
 * Safety net of the dual app-reg model, for the rare browser that lands on an app its tenant
 * never consented to (no stored selection, wrong default): Entra reports "needs admin
 * approval" (AADSTS90094/65001) on the redirect return, and we retry ONCE with the other app
 * — silently, because the user just authenticated so an Entra session exists. An explicit
 * consent DECLINE (AADSTS65004) never falls back: for a brand-new tenant that would
 * mis-consent the legacy app; ProtectedRoute shows the failed screen instead.
 * Never settles while the fallback redirect leaves the page.
 */
async function tryHandleRedirectAuthError(error: unknown): Promise<void> {
  const err = error as { errorMessage?: string; message?: string } | null;
  const classification = classifyEntraAuthError(String(err?.errorMessage ?? err?.message ?? ''));
  clearLoginAttemptApp();
  if (classification === 'declined') {
    // Trace point: the user actively declined consent — for a funneled signup this means the
    // new app was rejected, which support needs to see (events are buffered until AI init).
    trackEvent('auth_app_login_declined', { app: activeAuthApp });
    markLoginDeclined();
    return;
  }
  if (classification !== 'admin-approval-required' || !legacyConfigured() || !tryBeginLoginFallback()) {
    return;
  }
  const target = otherApp(activeAuthApp);
  console.warn(`[Auth] App registration not consented in this tenant — retrying via the ${target} app`);
  // Best-effort (the fallback redirect navigates away): the durable signal is
  // auth_app_fallback_succeeded on the return leg, keyed off the surviving session marker.
  trackEvent('auth_app_fallback_started', { from: activeAuthApp, to: target });
  try {
    setLoginAttemptApp(target);
    const fallbackInstance = new PublicClientApplication(buildMsalConfig(clientIdForApp(target)));
    await fallbackInstance.initialize();
    // No prompt: the user just entered credentials, so the Entra session completes silently.
    // The login scopes follow the app: each registration exposes its own API scope.
    await leaveWithRedirect(() => fallbackInstance.loginRedirect({ ...buildLoginRequest(target), prompt: undefined }));
  } catch (fallbackError) {
    console.error('[Auth] Cross-app fallback login failed:', fallbackError);
  }
  // Still here: the fallback could not leave the page.
  clearLoginAttemptApp();
}

/** An account in the cache once the redirect handling settled (false if MSAL never initialized). */
function hasCachedAccount(): boolean {
  try {
    return msalInstance.getAllAccounts().length > 0;
  } catch {
    return false;
  }
}

/**
 * What the page load does once the redirect handling settled (lib/redirectRecovery.ts): proceed,
 * stay on the landing (an Entra error on the first attempt), retry the sign-in once, or hand over to
 * ProtectedRoute's sign-in card on the deep link. Never settles while the page navigates away, so
 * loading does not end and the landing stays covered. Runs in the module promise, not in an effect:
 * HostRoutingGuard would bounce an anonymous portal root to www as soon as loading ended.
 */
async function settleSignInReturn(redirectError: unknown, failed: boolean): Promise<void> {
  const outcome = decideRedirectOutcome({
    boot: bootAuthResponse,
    hasAccount: hasCachedAccount(),
    retried: redirectRetried(),
  });
  if (outcome === 'proceed') return;
  const reason = (failed ? authErrorCode(redirectError) : null)
    ?? (bootAuthResponse.error ? 'entra_error_response' : 'no_redirect_state');
  if (outcome === 'landing') {
    trackEvent('auth_redirect_failed', { errorCode: reason, kind: failed ? 'error' : 'none' });
    return;
  }
  if (outcome === 'retry' && tryBeginRedirectRetry(reason)) {
    // A redirect state left behind (the other app registration, an interrupted flow) would make
    // this loginRedirect throw interaction_in_progress.
    purgeMsalRedirectState();
    setLoginAttemptApp(activeAuthApp);
    await leaveWithRedirect(() => msalInstance.loginRedirect({ ...loginRequest, prompt: undefined }));
  }
  // Retried before, or the retry could not leave the page: the sign-in card, which waits for a click.
  markLoginFailed(reason);
  navigatingAway = true;
  window.location.replace(peekPostLoginReturnUrl() ?? DEFAULT_PORTAL_LANDING);
  return new Promise<void>(() => {});
}

// Never rejects: a redirect error is handled here (consent decline, cross-app fallback, one retry or
// the sign-in card), and while a redirect leaves the page it never settles at all.
const msalInitPromise = msalInstance
  .initialize()
  .then(() => msalInstance.handleRedirectPromise())
  .then(
    (redirectResult) => ({ redirectResult, failed: false, redirectError: undefined as unknown }),
    (redirectError: unknown) => ({ redirectResult: null, failed: true, redirectError }),
  )
  .then(async ({ redirectResult, failed, redirectError }) => {
    if (failed) {
      console.error('[Auth] MSAL initialization/redirect error:', redirectError);
      await tryHandleRedirectAuthError(redirectError);
    }
    if (redirectResult?.account) {
      // Successful redirect sign-in on the active app: remember it as this browser's app
      // (the "learn" half of the model — future boots go straight to the right one).
      // A still-set fallback marker means THIS login only worked via the one-shot cross-app
      // retry — the strategic signal that one of the two apps is not consented in the tenant.
      redirectLoginCompleted = true;
      redirectLoginViaFallback = loginFallbackActive();
      if (redirectLoginViaFallback) {
        trackEvent('auth_app_fallback_succeeded', { app: activeAuthApp });
      }
      setSelectedAuthApp(activeAuthApp);
      clearLoginFallback();
      // Durable signal of a recovered sign-in return: this page stays, so the event survives.
      const recovery = consumeRedirectRecovery();
      if (recovery) {
        trackEvent('auth_redirect_recovered', recovery);
      }
    }
    // Redirect settled (or none was in flight) — the attempt marker has served its purpose.
    clearLoginAttemptApp();
    await settleSignInReturn(redirectError, failed);
    msalReady = true;

    // Kick off prefetch while React is still mounting. fetchUserInfo will
    // await the same Promise instead of firing its own fetch.
    const accounts = msalInstance.getAllAccounts();
    if (accounts.length > 0) {
      prefetchedAuthMePromise = msalInstance.acquireTokenSilent({
        scopes: apiRequest.scopes,
        account: accounts[0],
      }).then((tokenResponse) => {
        // The dashboard's first list/stats requests run in parallel with auth/me instead of
        // behind it (consumed once by authenticatedFetch, see lib/dashboardSeed.ts).
        seedDashboardFirstFetch(tokenResponse.accessToken, accounts[0].tenantId);
        return requestAuthMe(tokenResponse.accessToken);
      }).catch(() => null);
    }
  })
  .catch((error) => {
    // Safety net for an unexpected throw above: mark as ready so the app doesn't hang forever.
    // Auth operations will fail individually and trigger appropriate recovery.
    console.error('[Auth] MSAL initialization error:', error);
    msalReady = true;
  });

/**
 * Module-level guard: only one acquireTokenRedirect may be in-flight at a time.
 * Multiple call-sites (ProtectedRoute, getAccessToken, fetchUserInfo) can all
 * independently decide that a redirect is needed.  Without this gate the second
 * call throws BrowserAuthError: interaction_in_progress which is unrecoverable
 * and causes the "Application error" crash on mobile.
 */
let redirectInFlight = false;

async function safeAcquireTokenRedirect(
  instance: PublicClientApplication,
  account: AccountInfo | undefined,
): Promise<void> {
  if (redirectInFlight) {
    console.log('[Auth] Redirect already in-flight, skipping duplicate');
    return;
  }
  redirectInFlight = true;
  try {
    // Pin the redirect return to the app that starts it (see lib/authApp.ts).
    setLoginAttemptApp(activeAuthApp);
    await instance.acquireTokenRedirect({
      scopes: apiRequest.scopes,
      account,
    });
  } catch (err) {
    // interaction_in_progress means another redirect beat us — not an error.
    if (err instanceof BrowserAuthError && err.errorCode === 'interaction_in_progress') {
      console.log('[Auth] Redirect already in progress (BrowserAuthError), ignoring');
    } else {
      console.error('[Auth] acquireTokenRedirect failed:', err);
    }
  } finally {
    redirectInFlight = false;
  }
}

/**
 * Client-side auth state, derived from the generated auth/me wire type — a backend key
 * rename goes tsc-red here instead of silently degrading to fallbacks.
 * Deviations from the wire: `role` is an explicit null (the wire omits the key for a
 * roleless caller), `homedApp` is not carried (it is learned into localStorage via
 * {@link learnHomedAppFromAuthMe}, never React state), and `accessUnconfirmed` is the
 * client's own mark.
 *
 * Semantics reminders:
 * - isGlobalReader: read-only platform tier — cross-tenant VISIBILITY like a Global Admin
 *   but no platform mutations. ADDITIVE (a GlobalReader can also be their own tenant's
 *   Admin). Use {@link AuthContextType.hasGlobalScope} for visibility gating and
 *   isGlobalAdmin for platform-mutation gating.
 * - isDelegated / delegatedTenantIds: delegated ("MSP") admin managing a SUBSET of other
 *   tenants — use {@link AuthContextType.hasFleetScope} for fleet/switcher gating.
 */
interface UserInfo extends Omit<AuthMeResponse, 'role' | 'homedApp'> {
  role: 'Admin' | 'Operator' | 'Viewer' | null;
  /**
   * auth/me failed, so this is the token-claims fallback: the user may well hold roles that could
   * not be read. While the API address is unreachable nothing is decided from the missing roles:
   * no "no access" page and no redirect (lib/apiReachability.ts). Absent on a confirmed answer, a
   * suspension included.
   */
  accessUnconfirmed?: boolean;
}

interface AuthContextType {
  isAuthenticated: boolean;
  user: UserInfo | null;
  /** Platform-wide read scope: Global Admin OR read-only Global Reader. Use for cross-tenant VISIBILITY. */
  hasGlobalScope: boolean;
  /**
   * Fleet scope: the caller can see MORE than one tenant — full platform scope (GA/Reader) OR a delegated
   * ("MSP") subset. Use to gate fleet/switcher UI. Does NOT itself authorize a specific tenant (the backend
   * gates that); a delegated user is bounded to {@link UserInfo.delegatedTenantIds}.
   */
  hasFleetScope: boolean;
  isLoading: boolean;
  isActivationPending: boolean;
  activationMessage: string;
  /**
   * auth/me answered 403 TenantSuspended: the caller's tenant is suspended by an operator or is
   * the offboarding tombstone (mid-wipe). The user stays signed in so ProtectedRoute can show the
   * suspended page (and, for an offboarding, the farewell feedback form) instead of the portal.
   */
  isTenantSuspended: boolean;
  /** The backend's DisabledReason text (e.g. "Offboarding in progress"); empty when not suspended. */
  suspensionMessage: string;
  login: (options?: { auto?: boolean }) => Promise<void>;
  logout: () => Promise<void>;
  getAccessToken: (forceRefresh?: boolean) => Promise<string | null>;
  refreshUserInfo: () => Promise<void>;
}

/**
 * Background learning of the dual app-reg model: auth/me returns which app registration the
 * tenant is homed on; storing it makes the NEXT login on this browser use that app directly.
 * No reload here — the current session keeps its valid token (both audiences are accepted).
 * This is also how an operator flip propagates: flip → next login of every user runs via the
 * new app, at which point the tenant's admin consent already exists.
 *
 * Exception: the page load that just completed a redirect sign-in on the OTHER app (fresh
 * browser, wrong default). That browser is re-homed immediately — AuthGate, the post-login
 * hop, switches it to the homed app and the sign-in completes silently — so the first session
 * never runs on an app the tenant did not set up (Entra app roles, Conditional Access scope).
 */
function learnHomedAppFromAuthMe(data: AuthMeResponse): void {
  const homedApp = data.homedApp;
  if (homedApp === 'legacy' || homedApp === 'primary') {
    // Change-only trace: this browser just learned its tenant was flipped — the propagation
    // half of the homing migration ("next login uses the new app") made observable per user.
    if (legacyConfigured() && getSelectedAuthApp() !== homedApp) {
      trackEvent('auth_app_homing_learned', { homedApp });
    }
    setSelectedAuthApp(homedApp);
    if (shouldRehome({
      homedApp,
      activeApp: activeAuthApp,
      redirectLoginCompleted,
      viaFallback: redirectLoginViaFallback,
    })) {
      requestRehome(homedApp);
    }
    // The redirect-login page load is spent either way: a later refreshUserInfo must not
    // re-request a re-home.
    redirectLoginCompleted = false;
  }
}

/**
 * Maps a successful auth/me body onto client auth state. Token-claim fallbacks cover the
 * cold-start edge where a field arrives empty; the shape itself is compiler-checked
 * against the generated wire type.
 */
function toUserInfo(data: AuthMeResponse, account: AccountInfo): UserInfo {
  return {
    displayName: data.displayName || account.name || '',
    upn: data.upn || account.username || '',
    tenantId: data.tenantId || account.tenantId || '',
    objectId: data.objectId || account.homeAccountId || '',
    isGlobalAdmin: data.isGlobalAdmin || false,
    isGlobalReader: data.isGlobalReader || false,
    isTenantAdmin: data.isTenantAdmin || false,
    isDelegated: data.isDelegated || false,
    delegatedTenantIds: data.delegatedTenantIds || [],
    role: data.role ?? null,
    canManageBootstrapTokens: data.canManageBootstrapTokens || false,
    hasMcpAccess: data.hasMcpAccess || false,
    bootstrapTokenEnabled: data.bootstrapTokenEnabled || false,
    unrestrictedModeEnabled: data.unrestrictedModeEnabled || false,
    mcpClientRegistrationEnabled: data.mcpClientRegistrationEnabled || false,
    // What's new seen marks: absent key = never viewed (first-visit window applies).
    whatsNewSeenPlatformUtc: data.whatsNewSeenPlatformUtc,
    whatsNewSeenAgentUtc: data.whatsNewSeenAgentUtc,
    dpaAcceptancePending: data.dpaAcceptancePending || false,
    // A Global Admin viewing this tenant as its member (lib/viewAs.ts); absent on an ordinary sign-in.
    viewAs: data.viewAs,
    // The tenant's company name, for callers with a tenant role; shown in the navbar on wide screens.
    companyName: data.companyName,
    // The caller's member entry belongs to a previous account with this name (re-created account).
    memberEntryBoundToOtherAccount: data.memberEntryBoundToOtherAccount || false,
  };
}

/**
 * Auth state from the token claims alone, with every entitlement off. Used when auth/me could not
 * confirm anything: the tenant is pending activation or suspended (the user stays signed in and
 * sees the matching page), or the call failed for a non-auth reason.
 */
function claimsOnlyUserInfo(account: AccountInfo): UserInfo {
  return {
    displayName: account.name || '',
    upn: account.username || '',
    tenantId: account.tenantId || '',
    objectId: account.homeAccountId || '',
    isGlobalAdmin: false,
    isGlobalReader: false,
    isTenantAdmin: false,
    isDelegated: false,
    delegatedTenantIds: [],
    role: null,
    canManageBootstrapTokens: false,
    hasMcpAccess: false,
    bootstrapTokenEnabled: false,
    unrestrictedModeEnabled: false,
    mcpClientRegistrationEnabled: false,
    dpaAcceptancePending: false,
    memberEntryBoundToOtherAccount: false,
  };
}

const AuthContext = createContext<AuthContextType | undefined>(undefined);

/**
 * Internal Auth Provider that uses MSAL hooks
 * This component must be inside MsalProvider
 */
function AuthProviderInternal({ children }: { children: React.ReactNode }) {
  const { instance, accounts, inProgress } = useMsal();
  const isAuthenticated = useIsAuthenticated();
  const [user, setUser] = useState<UserInfo | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const isLoadingRef = useRef(true);
  const [isActivationPending, setActivationPending] = useState(false);
  const [activationMessage, setActivationMessage] = useState('');
  const [isTenantSuspended, setTenantSuspended] = useState(false);
  const [suspensionMessage, setSuspensionMessage] = useState('');

  /**
   * Fetches user info from backend API
   */
  const fetchUserInfo = useCallback(async (account: AccountInfo): Promise<UserInfo | null> => {
    try {
      // Await the prefetch Promise if one is in flight (or already resolved).
      // Consume exactly once so subsequent fetchUserInfo calls go through the
      // normal path.
      const pending = prefetchedAuthMePromise;
      prefetchedAuthMePromise = null;
      const prefetched = pending ? await pending : null;

      // A role granted or rebound after the cached token was issued needs a newer token: asked for once,
      // silently, also when the prefetch was the refused request. When Entra wants an interactive sign-in
      // for it, the catch below redirects, as for the cached token.
      const response = await fetchAuthMeWithFreshToken(requestAuthMe, async (forceRefresh) =>
        (await instance.acquireTokenSilent({ scopes: apiRequest.scopes, account, forceRefresh })).accessToken, prefetched);

      if (!response.ok) {
        // Both refusal body shapes (policy-middleware envelope, AuthFunction's own gates) are
        // read by classifyAuthMeRefusal.
        const refusal = classifyAuthMeRefusal(await apiErrorFromResponse(response));
        // The backend refused the view-as itself (not a Global Admin, no such tenant, malformed): the tab
        // reloads as an ordinary one instead of falling back to claim-only info for the wrong tenant.
        if (refusal?.kind === 'viewAsRefused') {
          navigatingAway = true;
          abandonViewAs(refusal.message ?? 'This tenant cannot be viewed.');
          return new Promise<UserInfo | null>(() => {});
        }
        if (response.status === 403) {
          // Suspended (operator kill-switch or the offboarding tombstone): keep the user signed
          // in with claim-only info so ProtectedRoute renders the suspended page — an admin who
          // just offboarded their tenant reloads into the farewell feedback form, not into a
          // browser alert and a forced logout.
          if (refusal?.kind === 'suspended') {
            console.warn('[Auth] Tenant suspended:', refusal.message);
            setTenantSuspended(true);
            setSuspensionMessage(refusal.message || 'Your tenant has been suspended.');
            return claimsOnlyUserInfo(account);
          }
          if (refusal?.kind === 'activationPending') {
            console.log('[Auth] Tenant not yet activated');
            setActivationPending(true);
            setActivationMessage(refusal.message || 'Your organization is being activated.');
            // Return basic user info so the user stays logged in but sees the activation page
            return claimsOnlyUserInfo(account);
          }
        }
        throw new Error(`Failed to fetch user info: ${response.statusText}`);
      }

      const data = (await response.json()) as AuthMeResponse;

      // A successful auth/me means the tenant is (now) activated and not suspended — clear any
      // pending state so the activation page's poll can redirect into the portal.
      setActivationPending(false);
      setActivationMessage('');
      setTenantSuspended(false);
      setSuspensionMessage('');

      learnHomedAppFromAuthMe(data);

      return toUserInfo(data, account);
    } catch (error) {
      // If the refresh token is expired or consent is required, redirect to
      // interactive login immediately instead of falling back to stale claims.
      if (error instanceof InteractionRequiredAuthError) {
        console.warn('[Auth] Interactive login required — redirecting:', error.errorCode);
        await safeAcquireTokenRedirect(instance as PublicClientApplication, account);
        return null;
      }

      // interaction_in_progress — another redirect is already handling this.
      if (error instanceof BrowserAuthError && error.errorCode === 'interaction_in_progress') {
        console.log('[Auth] Interaction already in progress during fetchUserInfo, waiting');
        return null;
      }

      console.error('[Auth] Failed to fetch user info:', error);

      // Fallback to token claims only for non-auth errors (network issues,
      // backend cold starts, etc.) so the user can still see the app.
      return { ...claimsOnlyUserInfo(account), accessUnconfirmed: true };
    }
  }, [instance]);

  /**
   * Refreshes user information from backend
   */
  const refreshUserInfo = useCallback(async () => {
    if (accounts.length > 0) {
      const userInfo = await fetchUserInfo(accounts[0]);
      setUser(userInfo);
    }
  }, [accounts, fetchUserInfo]);

  // Clean the signup marker and the view-as selection out of the address bar (both captured at module
  // load) before ProtectedRoute can stash the URL as the post-login deep link — a bookmark must never
  // carry them.
  useEffect(() => {
    let current = window.location.pathname + window.location.search + window.location.hash;
    const withoutConsent = stripSignupConsentParam(current);
    if (withoutConsent !== null) current = withoutConsent;
    const withoutViewAs = stripViewAsParams(current);
    if (withoutViewAs !== null) current = withoutViewAs;
    if (withoutConsent !== null || withoutViewAs !== null) window.history.replaceState(null, '', current);
  }, []);

  /**
   * Load user info when authentication state changes.
   * Waits for MSAL to be fully initialized before proceeding.
   */
  useEffect(() => {
    const loadUserInfo = async () => {
      // Wait for MSAL initialization to complete before evaluating auth state.
      // This prevents the 3-second timeout from firing prematurely while MSAL
      // is still processing the redirect promise.
      if (!msalReady) {
        await msalInitPromise;
      }

      if (inProgress === InteractionStatus.None) {
        if (accounts.length > 0) {
          const userInfo = await fetchUserInfo(accounts[0]);
          setUser(userInfo);
        } else {
          setUser(null);
        }
        isLoadingRef.current = false;
        setIsLoading(false);
      }
    };

    loadUserInfo();

    // Fallback: if MSAL doesn't settle within 5 seconds, set loading to false
    // anyway so the user isn't stuck on a spinner forever — unless a sign-in redirect
    // is leaving the page (ending loading would show the landing until it unloads).
    const timeout = setTimeout(() => {
      if (isLoadingRef.current && !navigatingAway) {
        console.warn('[Auth] MSAL initialization timeout - setting isLoading to false');
        isLoadingRef.current = false;
        setIsLoading(false);
      }
    }, 5000);

    return () => clearTimeout(timeout);
  }, [accounts, inProgress, fetchUserInfo]);

  /**
   * Initiates login flow.
   *
   * `auto: true` marks a login the APP triggered (ProtectedRoute re-auth,
   * cross-origin www → portal handover) rather than a user click: the
   * `prompt: "select_account"` picker is dropped so Entra completes silently
   * via its session cookie when one exists — otherwise the www → portal
   * handover shows a second interactive sign-in for an already signed-in user.
   */
  const login = useCallback(async (options?: { auto?: boolean }) => {
    // Check if an interaction is already in progress
    if (inProgress !== InteractionStatus.None) {
      console.log('[Auth] Interaction already in progress, skipping login');
      return;
    }

    try {
      const request = options?.auto
        ? { ...loginRequest, prompt: undefined }
        : loginRequest;
      // Pin the redirect return to the app that starts it (see lib/authApp.ts).
      setLoginAttemptApp(activeAuthApp);
      await instance.loginRedirect(request);
    } catch (error: unknown) {
      // Ignore interaction_in_progress errors - this can happen if user clicks button multiple times
      // or if another part of the app already triggered a redirect.
      if (error instanceof Error && 'errorCode' in error && error.errorCode === 'interaction_in_progress') {
        console.log('[Auth] Interaction already in progress, ignoring duplicate login attempt');
        return;
      }
      console.error('[Auth] Login error:', error);
      throw error;
    }
  }, [instance, inProgress]);

  /**
   * Initiates logout flow
   */
  const logout = useCallback(async () => {
    // The per-tab lookup cache (feature flags, tenant list) must not outlive the account.
    clearCachedAuthFetch();
    try {
      await instance.logoutRedirect({
        account: accounts[0],
      });
    } catch (error) {
      console.error('[Auth] Logout error:', error);
      throw error;
    }
  }, [instance, accounts]);

  /**
   * Gets access token for API calls
   * Automatically handles token refresh
   */
  const getAccessToken = useCallback(async (forceRefresh?: boolean): Promise<string | null> => {
    if (accounts.length === 0) {
      return null;
    }

    try {
      const response = await instance.acquireTokenSilent({
        scopes: apiRequest.scopes,
        account: accounts[0],
        forceRefresh: forceRefresh ?? false,
      });

      return response.accessToken;
    } catch (error) {
      // interaction_in_progress — another redirect is already in flight.
      // Return null and let the redirect complete; the page will reload.
      if (error instanceof BrowserAuthError && error.errorCode === 'interaction_in_progress') {
        console.log('[Auth] Interaction already in progress during getAccessToken, returning null');
        return null;
      }

      console.error('[Auth] Token acquisition error:', error);

      // If silent token acquisition fails, trigger interactive redirect
      // via the guarded helper to avoid duplicate redirects.
      await safeAcquireTokenRedirect(instance as PublicClientApplication, accounts[0]);
      // Browser will redirect; this line is only reached if the redirect was skipped.
      return null;
    }
  }, [instance, accounts]);

  // Memoized (P6.3): AuthProvider sits above every page — an unmemoized value object
  // re-rendered every context consumer on each provider render (MSAL account refreshes
  // included), which cascaded into the settings/dashboard trees.
  const value: AuthContextType = useMemo(() => ({
    isAuthenticated,
    user,
    hasGlobalScope: (user?.isGlobalAdmin || user?.isGlobalReader) ?? false,
    hasFleetScope: (user?.isGlobalAdmin || user?.isGlobalReader || user?.isDelegated) ?? false,
    isLoading,
    isActivationPending,
    activationMessage,
    isTenantSuspended,
    suspensionMessage,
    login,
    logout,
    getAccessToken,
    refreshUserInfo,
  }), [isAuthenticated, user, isLoading, isActivationPending, activationMessage, isTenantSuspended, suspensionMessage, login, logout, getAccessToken, refreshUserInfo]);

  return (
    <AuthContext.Provider value={value}>
      {children}
    </AuthContext.Provider>
  );
}

/**
 * Main Auth Provider that wraps MsalProvider
 */
export function AuthProvider({ children }: { children: React.ReactNode }) {
  return (
    <MsalProvider instance={msalInstance}>
      <AuthProviderInternal>
        {children}
      </AuthProviderInternal>
    </MsalProvider>
  );
}

/**
 * Hook to use auth context
 */
export function useAuth() {
  const context = useContext(AuthContext);
  if (context === undefined) {
    throw new Error('useAuth must be used within an AuthProvider');
  }
  return context;
}
