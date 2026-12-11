"use client";

import { useAuth } from "../contexts/AuthContext";
import { useRouter } from "next/navigation";
import { useEffect, useRef, useState } from "react";
import { savePostLoginReturnUrl } from "../lib/postLoginReturn";
import { isOnPublicHost } from "../lib/hostRouting";
import { consumeLoginDeclined, legacyConfigured, switchAuthApp } from "../lib/authApp";
import { consumeLoginFailed, purgeMsalRedirectState } from "../lib/redirectRecovery";
import { pageWhileAccessUnconfirmed, useApiReachability } from "../lib/apiReachability";
import { trackEvent } from "../lib/appInsights";
import { activeAuthApp } from "../lib/msalConfig";
import { DOCS_PATHS } from "../lib/docsPaths";
import { DOCS_URL } from "../lib/config";
import { useAdminMode } from "../hooks/useAdminMode";
import { hasTenantReadScope } from "../lib/tenantScope";
import OffboardingFeedbackForm from "./OffboardingFeedbackForm";
import { DpaAcceptanceDialog } from "./DpaAcceptanceDialog";
import { NoTenantRoleNotice } from "./NoTenantRoleNotice";

interface ProtectedRouteProps {
  children: React.ReactNode;
  requireGlobalAdmin?: boolean;
  /**
   * Require platform scope: Global Admin OR the read-only Global Reader. Use for cross-tenant areas
   * a reader may VIEW (e.g. the /admin data pages). Within such areas, mutating controls + the
   * platform-settings sub-pages stay gated on the real Global-Admin status (nav-hidden for readers,
   * backend-enforced 403/redaction).
   */
  requireGlobalScope?: boolean;
  /**
   * Require FLEET scope: full platform scope (Global Admin / Reader) OR a delegated ("MSP") admin who
   * manages a subset of tenants. Use for the fleet area, which a delegated admin may VIEW bounded to its
   * managed tenants. The backend enforces the per-tenant bound on every request; this only gates the
   * client route so a single-tenant user with no fleet doesn't land on an empty fleet page.
   */
  requireFleetScope?: boolean;
  /**
   * Require tenant read scope (any tenant role, platform scope or delegated scope — the Progress
   * Portal hint's definition). A member without one gets a notice naming whom to ask instead of the
   * page, whose data calls would all answer 403. Opt-in: /progress itself sits in a ProtectedRoute.
   */
  requireTenantReadScope?: boolean;
}

/**
 * The backend's DisabledReason on the offboarding tombstone (TenantOffboardFunction.OffboardingDisabledReason).
 * A suspension carrying exactly this text is a tenant mid-offboarding, not an operator suspension.
 */
const OFFBOARDING_SUSPENSION_MESSAGE = "Offboarding in progress";

/**
 * Protects routes by requiring authentication. Optionally requires Global Admin, platform scope
 * (Global Admin or read-only Global Reader), fleet scope (platform scope OR a delegated MSP admin),
 * or tenant read scope. A suspended tenant (auth/me 403 TenantSuspended) gets the suspended page
 * instead of the children.
 */
export function ProtectedRoute({ children, requireGlobalAdmin = false, requireGlobalScope = false, requireFleetScope = false, requireTenantReadScope = false }: ProtectedRouteProps) {
  const { isAuthenticated, user, hasGlobalScope, hasFleetScope, isLoading, login, logout, getAccessToken, isTenantSuspended, suspensionMessage } = useAuth();
  const router = useRouter();

  // Once authenticated, remember it so transient auth-state flips (e.g. MSAL
  // handleRedirectPromise re-settling) don't unmount/flash the children. State
  // adjusted during render (guarded, converges after one extra render) — a ref
  // written during render would tear under concurrent rendering.
  const [wasAuthenticated, setWasAuthenticated] = useState(false);
  if (isAuthenticated && !wasAuthenticated) {
    setWasAuthenticated(true);
  }

  // Prevent infinite redirect loops: only attempt re-login once per mount.
  const reloginAttempted = useRef(false);
  // Start in the failed state when the user actively DECLINED a consent prompt on the last
  // redirect (dual app-reg safety net, AADSTS65004): re-firing the auto login would bounce
  // them straight back to the same consent screen — show the manual retry UI (with the
  // previous-app link) instead. The same holds when a sign-in return failed although this tab
  // already retried it once (lib/redirectRecovery.ts). One-shot markers, consumed here; a later
  // manual retry runs the normal flow again. Lazy initializers: consumed once per mount, never
  // during SSR (both consumers are try/catch-guarded against a missing window).
  const [recoveryFailedReason] = useState(() => consumeLoginFailed());
  const [loginFailed, setLoginFailed] = useState(() => consumeLoginDeclined() || recoveryFailedReason !== null);
  useEffect(() => {
    // Durable here: unlike the "/" that handed over, this page stays.
    if (recoveryFailedReason !== null) trackEvent("auth_redirect_recovery_exhausted", { reason: recoveryFailedReason });
  }, [recoveryFailedReason]);

  useEffect(() => {
    if (!isLoading && !isAuthenticated) {
      // On the PUBLIC host this page is about to be moved to portal by
      // HostRoutingGuard — starting an MSAL interaction here would sign the
      // user in on the WRONG origin (www) and force a second sign-in after
      // the handover. Stand down and let the guard navigate.
      if (isOnPublicHost()) {
        return;
      }
      // Failed state (consent declined / earlier login error): stand down so the manual
      // retry UI stays in control instead of auto-firing another redirect.
      if (loginFailed) {
        reloginAttempted.current = true;
        return;
      }
      if (!reloginAttempted.current) {
        // Trigger MSAL login redirect once. On portal this is also the
        // entry-point flow for users who arrived via a www → portal
        // cross-origin sign-in nav with no portal-side session yet. `auto`
        // drops the account picker so an existing Entra session completes
        // silently (no visible second sign-in).
        reloginAttempted.current = true;
        // Stash the deep link so AuthGate can restore it after re-auth. MSAL has
        // navigateToLoginRequestUrl=false, so without this the user lands on the
        // role-default route (e.g. /dashboard) instead of the page they opened.
        savePostLoginReturnUrl(window.location.pathname + window.location.search);
        login({ auto: true }).catch((err) => {
          // Do NOT navigate to a public path here: auth state is per-origin, so
          // "/" bounces (HostRoutingGuard) back to www, whose AuthGate pushes an
          // authenticated user straight back here — a hard redirect loop
          // (production incident 2026-07-29). Fail in place with a retry UI.
          console.warn('[ProtectedRoute] Login redirect failed:', err);
          setLoginFailed(true);
        });
      }
    }
  }, [isAuthenticated, isLoading, router, login, loginFailed]);

  // Demo ("presentation") mode: a platform route reached by a typed URL or a stale bookmark while
  // presenting live. Bounce silently to the tenant dashboard instead of rendering the Access Denied
  // card below — its text ("You need Global Admin permissions") would itself reveal that a platform
  // area exists. Presentation only: the route opens again the moment demo mode is cleared, and the
  // backend gates it either way. See lib/demoMode.ts.
  const { demoMode } = useAdminMode();
  const demoBlockedPlatformRoute = demoMode && (requireGlobalAdmin || requireGlobalScope);

  // auth/me failed and the user below is the token-claims fallback, without roles. While the API
  // address is unreachable that says nothing about the user's access (lib/apiReachability.ts).
  const { status: apiStatus } = useApiReachability();
  const unconfirmedView = pageWhileAccessUnconfirmed(user?.accessUnconfirmed === true, apiStatus);
  useEffect(() => {
    if (demoBlockedPlatformRoute && isAuthenticated) {
      router.replace("/dashboard");
    }
  }, [demoBlockedPlatformRoute, isAuthenticated, router]);

  // Sign-in failed (e.g. an interrupted earlier redirect left MSAL in
  // interaction_in_progress) — stay on this origin and offer a manual retry.
  if (!isAuthenticated && !isLoading && loginFailed) {
    return (
      <div className="min-h-screen bg-[var(--lp-bg)] flex items-center justify-center p-4">
        <div className="bg-white rounded-lg shadow-xl p-8 max-w-md w-full text-center">
          <h2 className="text-xl font-semibold text-gray-900 mb-2">Sign-in required</h2>
          <p className="text-gray-600 mb-6">We couldn&apos;t sign you in automatically.</p>
          <button
            onClick={() => {
              // A redirect state left behind would make this login throw interaction_in_progress,
              // which login() swallows — the click would do nothing.
              purgeMsalRedirectState();
              setLoginFailed(false);
              login().catch(() => setLoginFailed(true));
            }}
            className="px-4 py-2 bg-green-600 text-white rounded-lg hover:bg-green-700 transition-colors"
          >
            Sign in
          </button>
          {legacyConfigured() && activeAuthApp !== "legacy" && (
            <p className="mt-4 text-sm text-gray-500">
              Existing customer?{" "}
              <button
                onClick={() => switchAuthApp("legacy")}
                className="text-green-700 underline hover:text-green-800"
              >
                Sign in with the previous Autopilot Monitor app
              </button>
            </p>
          )}
          {legacyConfigured() && (
            <p className="mt-2 text-xs text-gray-400">
              <a
                href={`${DOCS_URL}${DOCS_PATHS.appRegistrationMigration}`}
                target="_blank"
                rel="noopener noreferrer"
                className="underline hover:text-gray-600"
              >
                Why are there two Autopilot Monitor apps?
              </a>
            </p>
          )}
        </div>
      </div>
    );
  }

  // Show loading spinner while MSAL settles, while re-login redirect is pending, or while the
  // check of the API address runs for a user whose access could not be read.
  if (isLoading || (!isAuthenticated && wasAuthenticated) || (isAuthenticated && unconfirmedView === "wait")) {
    return (
      <div className="min-h-screen bg-[var(--lp-bg)] flex items-center justify-center">
        <div className="text-center">
          <div className="animate-spin rounded-full h-12 w-12 border-b-2 border-green-600 mx-auto"></div>
          <p className="mt-4 text-gray-600">Loading...</p>
        </div>
      </div>
    );
  }

  // Show nothing if never authenticated (will redirect)
  if (!isAuthenticated && !wasAuthenticated) {
    return null;
  }

  // Render nothing while the demo-mode bounce above navigates away.
  if (demoBlockedPlatformRoute) {
    return null;
  }

  // The API address is unreachable: the notice above the page says so (ApiUnreachableNoticeHost). No
  // "no access" page for roles that could not be read, and no page whose every call would fail.
  if (unconfirmedView === "nothing") {
    return null;
  }

  // Suspended tenant (auth/me 403 TenantSuspended): the portal is closed for this user, so none
  // of the page's own API calls may start. An offboarding tombstone gets the farewell page with
  // the feedback form — the offboard endpoint tombstones the tenant before it even answers, so
  // a reload during the ~6-minute preparation window lands here instead of on the banner.
  if (isTenantSuspended && user) {
    const offboarding = suspensionMessage === OFFBOARDING_SUSPENSION_MESSAGE;
    return (
      <div className="min-h-screen bg-[var(--lp-bg)] flex items-center justify-center p-4">
        <div className="bg-white rounded-lg shadow-xl p-8 max-w-md w-full text-center space-y-4">
          <svg className="h-12 w-12 text-amber-500 mx-auto" fill="none" viewBox="0 0 24 24" stroke="currentColor">
            <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 9v2m0 4h.01m-6.938 4h13.856c1.54 0 2.502-1.667 1.732-3L13.732 4c-.77-1.333-2.694-1.333-3.464 0L3.34 16c-.77 1.333.192 3 1.732 3z" />
          </svg>
          {offboarding ? (
            <>
              <h2 className="text-xl font-semibold text-gray-900">Your organization is being offboarded</h2>
              <p className="text-gray-600">
                All Autopilot Monitor data for your tenant is being permanently deleted, including this
                account&apos;s access. Nothing else is needed from you.
              </p>
              {user.tenantId && (
                <OffboardingFeedbackForm
                  tenantId={user.tenantId}
                  offboardingKey={user.tenantId}
                  getAccessToken={getAccessToken}
                />
              )}
            </>
          ) : (
            <>
              <h2 className="text-xl font-semibold text-gray-900">Access suspended</h2>
              <p className="text-gray-600">{suspensionMessage || "Your tenant has been suspended."}</p>
              <p className="text-sm text-gray-500">
                If you believe this is a mistake, contact me on{" "}
                <a href="https://www.linkedin.com/in/oliver-kieselbach/" target="_blank" rel="noopener noreferrer" className="text-green-700 underline hover:text-green-800">LinkedIn</a>
                {" "}or open a{" "}
                <a href="https://github.com/okieselbach/AutopilotMonitor/issues" target="_blank" rel="noopener noreferrer" className="text-green-700 underline hover:text-green-800">GitHub issue</a>.
              </p>
            </>
          )}
          <p className="text-xs text-gray-400">Signed in as {user.upn}</p>
          <button
            onClick={() => { logout().catch(() => { /* MSAL already logged the error */ }); }}
            className="px-4 py-2 bg-green-600 text-white rounded-lg hover:bg-green-700 transition-colors"
          >
            Sign out
          </button>
        </div>
      </div>
    );
  }

  // A tenant whose first sign-in skipped the get-started Terms + DPA tick confirms them here once,
  // before any page renders (and starts its API calls).
  if (user?.dpaAcceptancePending) {
    return <DpaAcceptanceDialog />;
  }

  if (requireTenantReadScope && user && !hasTenantReadScope(user)) {
    return <NoTenantRoleNotice upn={user.upn} />;
  }

  // Show nothing if the route's platform requirement isn't met.
  // requireGlobalAdmin → real Global Admin only; requireGlobalScope → Global Admin OR Global Reader.
  const platformDenied =
    (requireGlobalAdmin && user && !user.isGlobalAdmin) ||
    (requireGlobalScope && user && !hasGlobalScope) ||
    (requireFleetScope && user && !hasFleetScope);
  if (platformDenied) {
    return (
      <div className="min-h-screen bg-[var(--lp-bg)] flex items-center justify-center p-4">
        <div className="bg-white rounded-lg shadow-xl p-8 max-w-md w-full text-center">
          <svg className="h-12 w-12 text-red-500 mx-auto mb-4" fill="none" viewBox="0 0 24 24" stroke="currentColor">
            <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 9v2m0 4h.01m-6.938 4h13.856c1.54 0 2.502-1.667 1.732-3L13.732 4c-.77-1.333-2.694-1.333-3.464 0L3.34 16c-.77 1.333.192 3 1.732 3z" />
          </svg>
          <h2 className="text-xl font-semibold text-gray-900 mb-2">Access Denied</h2>
          <p className="text-gray-600 mb-6">You need Global Admin permissions to access this page.</p>
          <button
            onClick={() => router.push("/dashboard")}
            className="px-4 py-2 bg-green-600 text-white rounded-lg hover:bg-green-700 transition-colors"
          >
            Back to Home
          </button>
        </div>
      </div>
    );
  }

  // Render children if authenticated (and global admin if required)
  return <>{children}</>;
}
