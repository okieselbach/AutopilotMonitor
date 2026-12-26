/**
 * A second try for a re-read nobody asked for (after a connection gap, the 30 s poll).
 *
 * A computer that wakes up resumes its tabs before its network is back: the re-read is cut off within a
 * second although the API answers. Reporting that first failure raises a false alarm, and dropping it
 * leaves the view stale until the next gap. So the call runs again after a short pause, and only a second
 * failure reaches the caller.
 */

/** The pause before the next try. */
export const RETRY_PAUSE_MS = 3_000;

/**
 * A pause that took longer than this was interrupted: the computer went back to sleep in it (it often
 * wakes for a few seconds only), so the next try meets a waking network again and proves as little as the
 * first one. Above the one second a hidden tab's timers may be late.
 */
const PAUSE_INTERRUPTED_MS = 10_000;

/** Ends the tries of a computer that keeps going back to sleep, or of a tab whose timers run once a minute. */
export const MAX_TRIES = 5;

/**
 * @param call the API call; it runs again only when the network cut it off (fetch rejects with a TypeError).
 *   An HTTP error, an expired sign-in and the 30 s timeout are answers of their own and pass through.
 * @param isObsolete asked after the pause: true when nobody needs the result any more. The call then does
 *   not run again and the first failure is thrown.
 */
export async function retryCutOffCall<T>(call: () => Promise<T>, isObsolete: () => boolean): Promise<T> {
  let networkMayBeWaking = true;
  for (let tries = 1; ; tries++) {
    try {
      return await call();
    } catch (error) {
      if (!(error instanceof TypeError) || !networkMayBeWaking || tries === MAX_TRIES) throw error;
      const pausedAt = Date.now();
      await new Promise((resolve) => setTimeout(resolve, RETRY_PAUSE_MS));
      if (isObsolete()) throw error;
      networkMayBeWaking = Date.now() - pausedAt > PAUSE_INTERRUPTED_MS;
    }
  }
}
