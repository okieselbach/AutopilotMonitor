/** Sessions of a class in which RealmJoin did not start before the line names them: fewer are noise. */
const REALMJOIN_NOT_STARTED_MIN_SESSIONS = 3;

/**
 * The quiet line under one Time attribution class when RealmJoin keeps not starting there, or
 * null. `notStarted` and `sessions` count the class's sessions of the window in which the agent
 * found RealmJoin: those where it never started, and all of them.
 */
export function realmJoinNotStartedText(notStarted: number | undefined, sessions: number | undefined): string | null {
  if (notStarted == null || sessions == null) return null;
  if (notStarted < REALMJOIN_NOT_STARTED_MIN_SESSIONS || sessions < notStarted) return null;
  return `RealmJoin did not start in ${notStarted} of ${sessions} sessions. Each one waited up to 60 minutes.`;
}
