/**
 * When the activation page asks auth/me again. The auto-approve worker activates a new tenant about
 * 70 seconds after its first sign-in, so the page asks often only around that time; before it an
 * answer is unlikely, and long after it the tenant is waiting for a manual approval.
 */
const RELAXED_MS = 30_000;
const CLOSE_MS = 5_000;
const CLOSE_FROM_MS = 55_000;

/** From here on the wait is unusual: the page stops promising "about a minute" and asks less often again. */
export const LONG_WAIT_MS = 180_000;

/** Delay until the next check, from how long this visit has been waiting. */
export function nextActivationCheckMs(waitedMs: number): number {
  if (waitedMs >= LONG_WAIT_MS) return RELAXED_MS;
  if (waitedMs >= CLOSE_FROM_MS) return CLOSE_MS;
  return Math.min(RELAXED_MS, CLOSE_FROM_MS - waitedMs);
}
