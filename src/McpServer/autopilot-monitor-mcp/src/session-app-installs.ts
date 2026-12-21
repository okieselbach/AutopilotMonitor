/**
 * App counts of one session for get_session(view="summary").
 *
 * The agent's `app_tracking_summary` holds the IME's own state of every app it tracked, each app once across the
 * ESP phases, including apps it knew of but never started. Counting `app_install_*` events instead counts
 * transitions: an app reports Installing again after its download and on every retry, and a skip or postponement
 * arrives as `app_install_completed`. The last summary is therefore the count; event counts are the fallback for
 * a session without one, labelled as such.
 */
import type { EnrollmentEvent } from './generated/wire-types.generated.js';

type Ev = Partial<EnrollmentEvent>;

/** `data.<key>` slices the app count needs, appended to SUMMARY_EVENT_FIELDS. */
export const APP_SUMMARY_EVENT_FIELDS =
  'data.totalApps,data.installed,data.failed,data.skipped,data.postponed,data.pending,data.downloading,' +
  'data.installing,data.likelyStuck';

function count(v: unknown): number {
  const n = typeof v === 'number' ? v : Number(v);
  return Number.isFinite(n) && n > 0 ? n : 0;
}

/**
 * The agent's last `app_tracking_summary` in the order it recorded its events (sequence): a device clock step can
 * put an earlier snapshot at a later time.
 */
export function lastAppTrackingSummary(events: readonly Ev[]): Ev | undefined {
  let last: Ev | undefined;
  for (const e of events) {
    if (e.eventType !== 'app_tracking_summary') continue;
    if (!last || (e.sequence ?? 0) >= (last.sequence ?? 0)) last = e;
  }
  return last;
}

export type AppInstalls =
  | {
      source: 'app_tracking_summary';
      reportedAt: string | null;
      apps: number;
      installed: number;
      failed: number;
      skipped: number;
      postponed: number;
      notStarted: number;
      inProgress: number;
      likelyStuck?: number;
    }
  | {
      source: 'events';
      startEvents: number;
      completedEvents: number;
      failedEvents: number;
      skippedEvents: number;
    };

export function buildAppInstalls(events: readonly Ev[]): AppInstalls {
  const summary = lastAppTrackingSummary(events);
  const d = summary?.data;
  // The state counters came together (pending among them); a summary without them listed its apps instead.
  if (summary && d && d.totalApps !== undefined && d.pending !== undefined) {
    const likelyStuck = count(d.likelyStuck);
    return {
      source: 'app_tracking_summary',
      reportedAt: summary.timestamp ?? null,
      apps: count(d.totalApps),
      installed: count(d.installed),
      failed: count(d.failed),
      skipped: count(d.skipped),
      postponed: count(d.postponed),
      notStarted: count(d.pending),
      inProgress: count(d.downloading) + count(d.installing),
      ...(likelyStuck > 0 ? { likelyStuck } : {}),
    };
  }
  const tally = { startEvents: 0, completedEvents: 0, failedEvents: 0, skippedEvents: 0 };
  for (const e of events) {
    if (e.eventType === 'app_install_started') tally.startEvents++;
    else if (e.eventType === 'app_install_completed') tally.completedEvents++;
    else if (e.eventType === 'app_install_failed') tally.failedEvents++;
    else if (e.eventType === 'app_install_skipped') tally.skippedEvents++;
  }
  return { source: 'events', ...tally };
}
