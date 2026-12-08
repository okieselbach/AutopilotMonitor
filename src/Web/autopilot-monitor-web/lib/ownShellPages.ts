import { isPushAppPath } from "@/lib/push/pushAppPath";

/** The pages behind the links in the e-mail updates mails (plan email-updates-subscription). */
const EMAIL_UPDATES_PAGES_PREFIX = "/updates";

/**
 * Pages on the portal host that bring their own shell and work without a sign-in: the push receiver (K24) and the
 * pages behind the e-mail updates links. The portal chrome (navbar, sidebar, feedback bubble) stands down there,
 * also for a visitor who is signed in.
 */
export function hasOwnShell(pathname: string | null): boolean {
  if (!pathname) return false;
  return (
    isPushAppPath(pathname) ||
    pathname === EMAIL_UPDATES_PAGES_PREFIX ||
    pathname.startsWith(`${EMAIL_UPDATES_PAGES_PREFIX}/`)
  );
}
