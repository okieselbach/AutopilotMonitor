"use client";

import { useAuth } from "../../contexts/AuthContext";
import { useRouter } from "next/navigation";
import { useEffect, useRef, useState, useSyncExternalStore } from "react";
import { api } from "@/lib/api";
import { apiErrorText, fetchOk, jsonBody } from "@/lib/apiClient";
import { landingTarget } from "@/lib/landingTarget";
import { consumePostLoginReturnUrl } from "@/lib/postLoginReturn";
import { DOCS_URL } from "@/lib/config";
import { LONG_WAIT_MS, nextActivationCheckMs } from "./lib/activationPolling";
import { BrandMark } from "../../components/BrandMark";
import type { SaveNotificationEmailRequest } from "@/lib/generated/wire-types.generated";

// The URL query string is fixed for the lifetime of a page load — nothing to subscribe to.
const subscribeNever = () => () => {};

// Which tenant already answered the address question, so a reload does not ask twice.
// Deliberately client-side: the stored address is only readable through a Global-Admin
// endpoint, and this is a UI courtesy — re-asking is harmless (saving is idempotent and
// the backend's sent-marker dedupes the mail either way).
const ADDRESS_DECIDED_KEY = "am.activation.addressDecided";

const readDecidedTenant = () => {
  try {
    return window.sessionStorage.getItem(ADDRESS_DECIDED_KEY) ?? "";
  } catch {
    return "";
  }
};

const rememberDecidedTenant = (tenantId: string) => {
  try {
    window.sessionStorage.setItem(ADDRESS_DECIDED_KEY, tenantId);
  } catch {
    // Private mode or blocked storage — the question may reappear after a reload, nothing worse.
  }
};

export default function ActivationPage() {
  const { isAuthenticated, isLoading, user, isActivationPending, logout, getAccessToken, refreshUserInfo } = useAuth();
  const router = useRouter();

  const [notificationEmail, setNotificationEmail] = useState("");
  const [emailStatus, setEmailStatus] = useState<"idle" | "saving" | "saved" | "error">("idle");
  const [emailError, setEmailError] = useState("");
  const [decidedHere, setDecidedHere] = useState(false);

  // ?preview=1 renders the page without auth/redirects (placeholder data) so
  // the design can be reviewed locally and on SWA preview environments. Not
  // ?demo: that one arms the portal's demo mode and strips itself from the URL.
  // The prerendered HTML uses the server snapshot (false); the client re-renders
  // with the real query flag — no hydration mismatch, no effect-phase setState.
  const preview = useSyncExternalStore(
    subscribeNever,
    () => new URLSearchParams(window.location.search).has("preview"),
    () => false,
  );

  // Session-scoped answer from an earlier visit (see ADDRESS_DECIDED_KEY). Read through the
  // same client-only store pattern as `preview` so the prerender stays stable.
  const decidedTenant = useSyncExternalStore(subscribeNever, readDecidedTenant, () => "");
  const addressDecided = decidedHere || (!!user?.tenantId && decidedTenant === user.tenantId);

  // Whether this visit began while the tenant was still being activated. Only those visitors
  // are asked for an address; an already-activated tenant opening /activation later is passed
  // straight through, exactly as before.
  const arrivedPendingRef = useRef<boolean | null>(null);
  const leftRef = useRef(false);

  // Redirect out of the activation page — but not while the address question is still open.
  useEffect(() => {
    if (preview) return;

    if (!isLoading && !isAuthenticated) {
      router.push("/");
      return;
    }
    if (isLoading || !isAuthenticated || !user) return;

    // First definite auth answer decides whether this is an onboarding visit.
    if (arrivedPendingRef.current === null) {
      arrivedPendingRef.current = isActivationPending;
    }

    if (isActivationPending) return;

    // Activation just completed. This is where the redirect used to fire unconditionally and
    // take the only address field in the product with it, roughly 60 seconds after signup —
    // which is why almost no tenant ever got a welcome mail. Hold until the user has answered.
    if (arrivedPendingRef.current && !addressDecided) return;

    // Leave once: the deep link is consumed here, so a re-run before unmount must not route again
    // without it. The landing gate kept it during activation for exactly this hand-off.
    if (leftRef.current) return;
    leftRef.current = true;
    router.push(landingTarget(user, consumePostLoginReturnUrl()));
  }, [preview, isAuthenticated, isLoading, user, isActivationPending, addressDecided, router]);

  // Poll while activation is pending. refreshUserInfo clears isActivationPending on a successful
  // auth/me, which triggers the redirect effect above — no manual reload needed. The start of the
  // wait lives in a ref: a token refresh re-runs this effect and must not restart the pace.
  const waitingSinceRef = useRef<number | null>(null);
  const [longWait, setLongWait] = useState(false);
  useEffect(() => {
    if (preview) return;
    if (isLoading || !isAuthenticated || !isActivationPending) return;
    const since = (waitingSinceRef.current ??= Date.now());
    let stopped = false;
    let timer: ReturnType<typeof setTimeout>;
    const scheduleCheck = () => {
      timer = setTimeout(async () => {
        await refreshUserInfo().catch(() => { /* transient — the next check retries */ });
        if (stopped) return;
        if (Date.now() - since >= LONG_WAIT_MS) setLongWait(true);
        scheduleCheck();
      }, nextActivationCheckMs(Date.now() - since));
    };
    scheduleCheck();
    return () => {
      stopped = true;
      clearTimeout(timer);
    };
  }, [preview, isLoading, isAuthenticated, isActivationPending, refreshUserInfo]);

  // Both answers release the redirect. Skipping writes nothing: the backend then falls back to
  // the tenant contact address, or records a WelcomeEmailSkipped ops event if there is none.
  const markAddressDecided = () => {
    if (user?.tenantId) rememberDecidedTenant(user.tenantId);
    setDecidedHere(true);
  };

  const handleSaveEmail = async () => {
    const email = notificationEmail.trim();
    if (!email || !email.includes("@")) {
      setEmailError("Please enter a valid email address.");
      setEmailStatus("error");
      return;
    }

    try {
      setEmailStatus("saving");
      setEmailError("");

      await fetchOk(api.preview.notificationEmail(), getAccessToken, {
        method: "PUT",
        body: jsonBody<SaveNotificationEmailRequest>({ email }),
      });

      setEmailStatus("saved");
      markAddressDecided();
    } catch (err) {
      setEmailError(apiErrorText(err, "Failed to save email"));
      setEmailStatus("error");
    }
  };

  if (!preview && isLoading) {
    return (
      <div className="landing-v2 min-h-screen bg-[var(--lp-bg)] flex items-center justify-center">
        <div className="text-center">
          <div className="animate-spin rounded-full h-12 w-12 border-b-2 border-[var(--lp-accent)] mx-auto"></div>
          <p className="mt-4 text-[var(--lp-ink-soft)]">Loading...</p>
        </div>
      </div>
    );
  }

  const upn = user?.upn ?? "you@contoso.com";
  const tenantId = user?.tenantId ?? "00000000-0000-0000-0000-000000000000";
  // The preview keeps the pending look so the design can be reviewed in its busiest state.
  const activated = !preview && isAuthenticated && !isActivationPending;

  return (
    <div className="landing-v2 min-h-screen bg-[var(--lp-bg)] flex items-center justify-center px-6 py-12">
      <div className="max-w-lg w-full text-center">
        {/* Brand */}
        <div className="flex items-center justify-center gap-2.5 mb-8">
          <BrandMark className="w-7 h-7" />
          <span className="text-xl font-bold tracking-tight text-[var(--lp-ink)]">Autopilot Monitor</span>
        </div>

        {/* Card */}
        <div className="bg-[var(--lp-surface)] border border-[var(--lp-line)] rounded-2xl shadow-xl shadow-black/[0.06] p-8 sm:p-10">
          <div className={`w-14 h-14 rounded-full flex items-center justify-center mx-auto mb-5 ${activated ? "bg-[var(--lp-accent-soft)]" : "bg-[var(--lp-warn-soft)]"}`}>
            <svg className={`w-7 h-7 ${activated ? "text-[var(--lp-accent-ink)]" : "text-[var(--lp-warn)]"}`} fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
              {activated ? (
                <path strokeLinecap="round" strokeLinejoin="round" d="M9 12l2 2 4-4m6 2a9 9 0 11-18 0 9 9 0 0118 0z" />
              ) : (
                <path strokeLinecap="round" strokeLinejoin="round" d="M12 8v4l3 3m6-3a9 9 0 11-18 0 9 9 0 0118 0z" />
              )}
            </svg>
          </div>

          <div className="mb-3">
            <span className={`inline-flex items-center gap-1.5 px-3 py-1 rounded-full text-xs font-bold uppercase tracking-wide ${activated ? "bg-[var(--lp-accent-soft)] text-[var(--lp-accent-ink)]" : "bg-[var(--lp-warn-soft)] text-[var(--lp-warn)]"}`}>
              <span className={`w-1.5 h-1.5 rounded-full ${activated ? "bg-[var(--lp-accent-ink)]" : "bg-[var(--lp-warn)]"}`} />
              {activated ? "Activated" : "Activation in progress"}
            </span>
          </div>

          <h1 className="text-2xl font-bold tracking-tight text-[var(--lp-ink)] mb-2">
            {activated ? "Your organization is ready" : "Activating your organization"}
          </h1>

          {activated ? (
            <p className="text-[15px] text-[var(--lp-ink-soft)] mb-6 leading-relaxed">
              Activation is complete. One last thing before you go in.
            </p>
          ) : longWait ? (
            <p className="text-[15px] text-[var(--lp-ink-soft)] mb-6 leading-relaxed">
              This is taking longer than usual. You can stay on this page or sign in again later.
            </p>
          ) : (
            <>
              <p className="text-[15px] text-[var(--lp-ink-soft)] mb-4 leading-relaxed">
                This usually takes about a minute.{" "}
                <strong className="font-semibold text-[var(--lp-ink)]">Stay on this page</strong>{" "}
                and it takes you straight into the portal.
              </p>
              {/* No value: the bar is an estimate, the page only learns "done" from auth/me. */}
              <div
                role="progressbar"
                aria-label="Activation in progress"
                className="h-1.5 rounded-full bg-[var(--lp-accent-soft)] overflow-hidden mb-6"
              >
                <div className="lp-activation-bar h-full rounded-full bg-[var(--lp-accent-ink)]" />
              </div>
            </>
          )}

          <div className="bg-[var(--lp-surface-2)] border border-[var(--lp-line-soft)] rounded-xl p-3.5 mb-5">
            <p className="text-sm text-[var(--lp-ink-soft)]">
              Signed in as <span className="font-semibold text-[var(--lp-ink)]">{upn}</span>
            </p>
            <p className="text-xs text-[var(--lp-ink-faint)] mt-0.5 font-mono">Tenant: {tenantId}</p>
          </div>

          {/* Welcome-mail address. Asked here because this is the only moment the product has
              the person's attention before the portal takes over — and answered here, because
              the redirect no longer overtakes them. */}
          {addressDecided ? (
            <div className="text-left bg-[var(--lp-accent-soft)] border border-[var(--lp-accent-line)] rounded-xl p-4 mb-5">
              <p className="text-sm font-semibold text-[var(--lp-ink)] mb-1">
                {emailStatus === "saved" ? "Address saved" : "No problem"}
              </p>
              <p className="text-sm text-[var(--lp-ink-soft)]">
                {activated
                  ? "Taking you into the portal now."
                  : longWait
                    ? "Waiting for activation to finish — this page takes you straight in when it does."
                    : "Almost there. Stay on this page, the portal opens by itself in a moment."}
              </p>
            </div>
          ) : (
            <div className="text-left bg-[var(--lp-accent-soft)] border border-[var(--lp-accent-line)] rounded-xl p-4 mb-5">
              <p className="text-sm font-semibold text-[var(--lp-ink)] mb-1">
                {activated ? "Where should we send your welcome email?" : "While you wait: where should we send your welcome email?"}
              </p>
              <p className="text-sm text-[var(--lp-ink-soft)] mb-3">
                Setup instructions go to this address. It also becomes your contact address for
                service notices — you can change it later in Settings.
              </p>
              <div className="flex flex-col sm:flex-row gap-2">
                <input
                  type="email"
                  value={notificationEmail}
                  onChange={(e) => { setNotificationEmail(e.target.value); setEmailStatus("idle"); setEmailError(""); }}
                  placeholder="your@email.com"
                  className="flex-1 px-3 py-2 border border-[var(--lp-line)] bg-[var(--lp-surface)] rounded-lg text-sm text-[var(--lp-ink)] placeholder-[var(--lp-ink-faint)] focus:outline-none focus:ring-2 focus:ring-[var(--lp-accent)] focus:border-[var(--lp-accent)] transition-colors"
                  onKeyDown={(e) => { if (e.key === "Enter") handleSaveEmail(); }}
                />
                <button
                  onClick={handleSaveEmail}
                  disabled={emailStatus === "saving" || !notificationEmail.trim()}
                  className="px-4 py-2 text-sm font-semibold text-white bg-[var(--lp-accent-ink)] rounded-lg hover:brightness-110 disabled:opacity-50 disabled:cursor-not-allowed transition-all whitespace-nowrap"
                >
                  {emailStatus === "saving" ? "Saving..." : "Save address"}
                </button>
              </div>
              {emailStatus === "error" && emailError && (
                <p className="text-xs text-[var(--lp-danger)] mt-2 font-medium">{emailError}</p>
              )}
              <button
                onClick={markAddressDecided}
                disabled={emailStatus === "saving"}
                className="mt-3 text-xs font-medium text-[var(--lp-ink-faint)] hover:text-[var(--lp-ink-soft)] underline disabled:opacity-50 transition-colors"
              >
                {activated ? "Continue without email" : "Skip this"}
              </button>
            </div>
          )}

          <div className="text-left bg-[var(--lp-surface-2)] border border-[var(--lp-line-soft)] rounded-xl p-4 mb-6">
            <p className="text-sm font-semibold text-[var(--lp-ink)] mb-1">{activated ? "What happens next" : "Need to leave?"}</p>
            <p className="text-sm text-[var(--lp-ink-soft)]">
              {activated
                ? "Your organization is active — answer the question above and this page takes you into the portal. You can also come back and sign in again at any time."
                : "Activation continues without you, just sign in again later."}
            </p>
            <p className="text-sm text-[var(--lp-ink-soft)] mt-2">
              In the meantime, you can already review the setup and configuration in the{" "}
              <a href={DOCS_URL} target="_blank" rel="noopener noreferrer" className="text-[var(--lp-accent-ink)] hover:opacity-80 underline">documentation</a>.
            </p>
            <p className="text-sm text-[var(--lp-ink-soft)] mt-2">
              Taking longer than expected? Contact me on LinkedIn or open a GitHub issue and
              I&apos;ll take care of it.
            </p>
            <div className="flex flex-wrap gap-2 mt-3">
              {[
                { label: "LinkedIn", href: "https://www.linkedin.com/in/oliver-kieselbach/" },
                { label: "GitHub Issues", href: "https://github.com/okieselbach/AutopilotMonitor/issues" },
              ].map(link => (
                <a
                  key={link.label}
                  href={link.href}
                  target="_blank"
                  rel="noopener noreferrer"
                  className="inline-flex items-center gap-1.5 px-3 py-1.5 text-sm font-medium text-[var(--lp-ink)] border border-[var(--lp-line)] bg-[var(--lp-surface)] rounded-lg hover:border-[var(--lp-ink-faint)] transition-colors"
                >
                  {link.label}
                  <svg className="w-3.5 h-3.5 text-[var(--lp-ink-faint)]" fill="none" viewBox="0 0 24 24" strokeWidth={2} stroke="currentColor">
                    <path strokeLinecap="round" strokeLinejoin="round" d="M13.5 6H5.25A2.25 2.25 0 003 8.25v10.5A2.25 2.25 0 005.25 21h10.5A2.25 2.25 0 0018 18.75V10.5m-10.5 6L21 3m0 0h-5.25M21 3v5.25" />
                  </svg>
                </a>
              ))}
            </div>
          </div>

          <button
            onClick={logout}
            className="px-6 py-2.5 border border-[var(--lp-line)] bg-[var(--lp-surface)] text-[var(--lp-ink)] rounded-lg font-semibold hover:border-[var(--lp-ink-faint)] transition-colors"
          >
            Sign Out
          </button>
        </div>

        <p className="mt-6 text-sm text-[var(--lp-ink-faint)]">
          &copy; 2026 Autopilot Monitor. Powered by Azure and Microsoft Identity.
        </p>
      </div>
    </div>
  );
}
