/**
 * stats.appInstalls of get_session(view="summary") (session-app-installs.ts):
 *  - the agent's last app_tracking_summary by sequence is the count, each app once, with the apps the IME knew of but
 *    never started apart from the ones still downloading or installing;
 *  - likelyStuck only when the ESP timeout turned an app into a failure;
 *  - without a summary that carries the state counters, the app events are counted and labelled as events.
 *
 * Samples: the last two summaries of a user-driven session as query_events(mode="timeline") returns them (ids left
 * out), the agent's own summary builder test for likelyStuck, and the summary shape before the state counters (it
 * listed its apps instead).
 */
import { describe, it, expect } from 'vitest';
import { buildAppInstalls, lastAppTrackingSummary } from '../session-app-installs.js';

type Data = Record<string, unknown>;

const summary = (sequence: number, timestamp: string, source: string, data: Data) =>
  ({ eventType: 'app_tracking_summary', sequence, timestamp, source, data });

const appEvent = (eventType: string, sequence: number, state?: string) =>
  ({ eventType, sequence, timestamp: '2026-12-21T14:05:00.000Z', source: 'ImeLogTracker', data: state ? { state } : {} });

// The tracker's last summary and the termination handler's, which found one app installing and 29 never started.
const TRACKER: Data = {
  totalApps: 199, ignoredCount: 22, downloading: 0, installing: 0, installed: 9, skipped: 160, failed: 0, postponed: 0,
  pending: 30, likelyStuck: 0,
};
const TERMINATION: Data = {
  totalApps: 199, ignoredCount: 22, downloading: 0, installing: 1, installed: 9, skipped: 160, failed: 0, postponed: 0,
  pending: 29, likelyStuck: 0,
};

describe('buildAppInstalls', () => {
  it('takes the last summary: each app once, the never-started apart from the still running', () => {
    const events = [
      summary(1442, '2026-12-21T14:11:24.6069363Z', 'ImeLogTracker', TRACKER),
      appEvent('app_install_started', 1450),
      appEvent('app_install_started', 1452),
      appEvent('app_install_completed', 1460, 'Skipped'),
      summary(1503, '2026-12-21T14:13:34.4690958Z', 'EnrollmentTerminationHandler', TERMINATION),
    ];

    expect(buildAppInstalls(events)).toEqual({
      source: 'app_tracking_summary',
      reportedAt: '2026-12-21T14:13:34.4690958Z',
      apps: 199,
      installed: 9,
      failed: 0,
      skipped: 160,
      postponed: 0,
      notStarted: 29,
      inProgress: 1,
    });
  });

  it('orders the summaries by sequence: a device clock step can give an earlier one the later time', () => {
    const events = [
      summary(1503, '2026-12-21T14:13:34.4690958Z', 'EnrollmentTerminationHandler', TERMINATION),
      summary(1442, '2026-12-21T21:11:24.6069363Z', 'ImeLogTracker', TRACKER),
    ];

    expect(lastAppTrackingSummary(events)?.sequence).toBe(1503);
    expect(buildAppInstalls(events)).toMatchObject({ notStarted: 29, inProgress: 1 });
  });

  it('names likelyStuck only when the ESP app timeout turned an app into a failure', () => {
    // The agent's builder test: one app failed on its own, one counted as failed when the ESP app phase timed out.
    const stuck: Data = {
      totalApps: 2, downloading: 0, installing: 0, installed: 0, skipped: 0, failed: 2, postponed: 0, pending: 0,
      likelyStuck: 1,
    };

    expect(buildAppInstalls([summary(10, '2026-05-12T10:00:00.000Z', 'EnrollmentTerminationHandler', stuck)]))
      .toMatchObject({ failed: 2, likelyStuck: 1 });
    expect(buildAppInstalls([summary(1503, '2026-12-21T14:13:34.4690958Z', 'EnrollmentTerminationHandler', TERMINATION)]))
      .not.toHaveProperty('likelyStuck');
  });

  it('counts app events, labelled as events, when no summary carries the state counters', () => {
    // Before the state counters a summary listed its apps: no figure in it says which of them finished how.
    const listed: Data = {
      totalApps: 3, completedApps: 2, errorCount: 1, hasErrors: true, isAllCompleted: false, ignoredCount: 0, apps: [],
    };
    const appEvents = [
      appEvent('app_install_started', 1),
      appEvent('app_install_started', 2),
      appEvent('app_install_started', 3),
      appEvent('app_install_completed', 4, 'Installed'),
      appEvent('app_install_failed', 5),
    ];
    const counted = { source: 'events', startEvents: 3, completedEvents: 1, failedEvents: 1, skippedEvents: 0 };

    expect(buildAppInstalls([...appEvents, summary(6, '2026-02-20T10:00:00.000Z', 'ImeLogTracker', listed)])).toEqual(counted);
    expect(buildAppInstalls(appEvents)).toEqual(counted);
  });
});
