"use client";

import { Suspense } from "react";
import { useSearchParams } from "next/navigation";
import { useAuth } from "@/contexts/AuthContext";
import { useDeepLink } from "@/hooks/useDeepLink";
import { useContinueSetup } from "@/hooks/useSetupChecklist";
import { parseSetupStep } from "@/lib/setupGuide";
import { useSetupGuideDialog } from "@/lib/setupGuideStore";
import { SetupGuideModal } from "./SetupGuideModal";

/**
 * Mounts the setup guide dialog once, in the root layout; the dashboard card, the sidebar entry,
 * the help menu and the settings tour open it through the module store. Unmounted while closed,
 * so every opening starts at the requested (or first open) step.
 *
 * `?setup-guide=settings|hardware|validation|deploy` opens it at that step, also for a tenant
 * that finished the setup: nothing is reset, the steps show the tenant's real configuration.
 */
export function SetupGuideHost() {
  const { open, step } = useSetupGuideDialog();
  return (
    <>
      {/* useSearchParams() needs a Suspense boundary for the static prerender. */}
      <Suspense fallback={null}>
        <SetupGuideDeepLink />
      </Suspense>
      {open && <SetupGuideModal initialStep={step} />}
    </>
  );
}

/** `?setup-guide=` opens the guide at that step (useDeepLink); admins only, like the help menu entry. */
function SetupGuideDeepLink() {
  const requested = parseSetupStep(useSearchParams()?.get("setup-guide"));
  const { user, isAuthenticated, isLoading } = useAuth();
  const continueSetup = useContinueSetup();
  const allowed = isAuthenticated && !isLoading && !!(user?.isTenantAdmin || user?.isGlobalAdmin);

  useDeepLink(requested, allowed, step => continueSetup(step, "deeplink"));

  return null;
}
