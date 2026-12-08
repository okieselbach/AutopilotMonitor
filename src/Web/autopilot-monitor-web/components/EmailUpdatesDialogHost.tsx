"use client";

import { Suspense } from "react";
import { useSearchParams } from "next/navigation";
import { useAuth } from "@/contexts/AuthContext";
import { useDeepLink } from "@/hooks/useDeepLink";
import { canUseEmailUpdates } from "@/lib/emailUpdates";
import { openEmailUpdatesDialog, useEmailUpdatesDialogState } from "@/lib/emailUpdatesDialogStore";
import { EmailUpdatesDialog } from "./EmailUpdatesDialog";

/**
 * Mounts the "E-mail updates" dialog once, in the root layout; the help menu, the What's new panel and the
 * update mails open it through the module store. Unmounted while closed, so every opening reads the
 * subscription afresh.
 *
 * `?email-updates=1` is the "Manage subscription" link of every update mail (Constants.PortalEmailUpdatesManageUrl):
 * it opens the dialog once the person is signed in with a role that may subscribe.
 */
export function EmailUpdatesDialogHost() {
  const { open } = useEmailUpdatesDialogState();
  return (
    <>
      {/* useSearchParams() needs a Suspense boundary for the static prerender. */}
      <Suspense fallback={null}>
        <EmailUpdatesDeepLink />
      </Suspense>
      {open && <EmailUpdatesDialog />}
    </>
  );
}

function EmailUpdatesDeepLink() {
  const requested = useSearchParams()?.get("email-updates") ?? null;
  const { user, isAuthenticated, isLoading } = useAuth();

  useDeepLink(requested, isAuthenticated && !isLoading && canUseEmailUpdates(user), () => openEmailUpdatesDialog("deeplink"));

  return null;
}
