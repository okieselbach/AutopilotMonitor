/**
 * get_session(view="summary"): which key events the 50-event timeline keeps, and what it says about the rest.
 *  - an Info app summary that the next one supersedes, and an app's second "Installing" after its download,
 *    are folded out before the cap (stats.keyEventsFolded counts them);
 *  - when the cap cuts, outcomes (app installed or skipped, script completed, app summary) outrank starts, so
 *    the end of a long session stays visible: ranked equal, the earliest events won and the timeline stopped
 *    long before the session ended;
 *  - stats.keyEventsDropped counts per eventType what the cap left out, with its time span;
 *  - an event without a phase carries no phase key instead of "Unknown".
 *
 * Pure unit tests: fetch is stubbed per URL and the registered tool handler is invoked directly.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { droppedKeyEvents, foldableKeyEvents, INFO_OUTCOME_EVENT_TYPES, KEY_EVENT_TYPES } from '../tools/sessions.js';
import { callTool, resultText, ROLES } from './helpers/catalog-harness.js';

const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';
const GA = { token: 'ga', isGlobalAdmin: true };

interface Ev { eventType: string; severity: string; timestamp: string; message: string; phase?: number }

/** An event `minute` minutes and `second` seconds into the session. */
function ev(minute: number, eventType: string, message: string, severity = 'Info', second = 0, phase?: number): Ev {
  const at = new Date(Date.UTC(2026, 11, 17, 17, 0, 0) + minute * 60_000 + second * 1000).toISOString();
  return { eventType, severity, timestamp: at, message, ...(phase === undefined ? {} : { phase }) };
}

/** One app as the agent reports it: Installing, Downloading (no key event), Installing again, Installed, summary. */
function app(minute: number, name: string, done: number, total: number): Ev[] {
  return [
    ev(minute, 'app_install_started', `${name}: Installing`),
    ev(minute, 'app_download_started', `${name}: Downloading`, 'Info', 1),
    ev(minute, 'app_install_started', `${name}: Installing`, 'Info', 20),
    ev(minute, 'app_install_completed', `${name}: Installed`, 'Info', 40),
    ev(minute, 'app_tracking_summary', `App summary: ${done}/${total} completed, 0 failed.`, 'Info', 40),
  ];
}

function stubBackend(events: Ev[]) {
  const base = {
    success: true,
    session: { sessionId: SESSION, tenantId: 't', status: 'Succeeded', startedAt: '2026-12-17T17:00:00Z', enrollmentType: 'v1' },
    events,
    results: [],
    annotations: [],
    count: events.length,
  };
  vi.stubGlobal('fetch', vi.fn(async () =>
    ({ ok: true, status: 200, headers: new Headers(), json: async () => base, text: async () => JSON.stringify(base) }) as unknown as Response));
}

interface Summary {
  keyEvents: Array<{ eventType: string; message: string; timestamp: string; phase?: string }>;
  stats: { keyEventsTotal: number; keyEventsShown: number; keyEventsTruncated: boolean; keyEventsFolded: number; keyEventsDropped?: { byType: Record<string, number>; from: string; to: string } };
}

async function summary(events: Ev[]): Promise<Summary> {
  stubBackend(events);
  const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'get_session', { view: 'summary', sessionId: SESSION }));
  expect(result.isError).toBeFalsy();
  return JSON.parse(resultText(result)) as Summary;
}

afterEach(() => vi.unstubAllGlobals());

describe('foldableKeyEvents', () => {
  it('folds an app summary the next one supersedes, and the second Installing of the same install', () => {
    const events = [...app(1, 'Company Portal', 1, 2), ...app(2, 'Contoso VPN', 2, 2)];

    const folded = [...foldableKeyEvents(events)].sort((a, b) => a.timestamp.localeCompare(b.timestamp));

    expect(folded.map((e) => `${e.eventType} ${e.message} ${e.timestamp.slice(14, 19)}`)).toEqual([
      'app_install_started Company Portal: Installing 01:20',
      'app_tracking_summary App summary: 1/2 completed, 0 failed. 01:40',
      'app_install_started Contoso VPN: Installing 02:20',
    ]);
  });

  it('keeps the last app summary before each phase boundary', () => {
    const events = [
      ...app(1, 'Company Portal', 1, 1),
      ev(3, 'esp_phase_changed', 'ESP phase: AccountSetup'),
      ...app(4, 'Contoso Notes', 2, 2),
    ];

    const summaries = [...foldableKeyEvents(events)].filter((e) => e.eventType === 'app_tracking_summary');

    expect(summaries).toEqual([]);
  });

  it('keeps a new attempt after an outcome, a repeat of another app and every Warning or Error', () => {
    const events = [
      ev(1, 'app_install_started', 'Contoso VPN: Installing'),
      ev(2, 'app_install_failed', 'Contoso VPN: Error', 'Error'),
      ev(3, 'app_install_started', 'Contoso VPN: Installing'),
      ev(4, 'app_install_started', 'Contoso Notes: Installing'),
      ev(5, 'app_install_started', 'Contoso VPN: Installing'),
      ev(6, 'app_tracking_summary', 'App summary: 0/2 completed, 1 failed.', 'Warning'),
      ev(7, 'app_tracking_summary', 'App summary: 1/2 completed, 1 failed.', 'Warning'),
      ev(8, 'app_install_started', 'Contoso Kiosk: Installing'),
      ev(9, 'app_install_started', 'Contoso Kiosk: Installing', 'Warning'),
    ];

    expect(foldableKeyEvents(events).size).toBe(0);
  });
});

describe('INFO_OUTCOME_EVENT_TYPES', () => {
  it('names key events only: an outcome outside the key events never reaches the timeline to outrank anything', () => {
    expect([...INFO_OUTCOME_EVENT_TYPES].filter((t) => !KEY_EVENT_TYPES.has(t))).toEqual([]);
  });
});

describe('droppedKeyEvents', () => {
  it('counts per event type, most first, with the time span', () => {
    expect(droppedKeyEvents([
      ev(9, 'script_started', 'a'), ev(2, 'app_install_started', 'b'), ev(5, 'script_started', 'c'),
    ])).toEqual({ byType: { script_started: 2, app_install_started: 1 }, from: '2026-12-17T17:02:00.000Z', to: '2026-12-17T17:09:00.000Z' });
  });

  it('is absent when nothing was dropped', () => {
    expect(droppedKeyEvents([])).toBeUndefined();
  });
});

describe('get_session(view="summary") key-event timeline', () => {
  /** 30 early scripts (started + completed) crowd the cap; the user-phase apps come half an hour later. */
  function longSession(): Ev[] {
    const scripts = Array.from({ length: 30 }, (_, i) => [
      ev(0, 'script_started', `Script ${i}: started`, 'Info', i * 2),
      ev(0, 'script_completed', `Script ${i}: completed`, 'Info', i * 2 + 1),
    ]).flat();
    return [
      ev(0, 'esp_phase_changed', 'ESP phase: DeviceSetup', 'Info', 0, 2),
      ...scripts,
      ...app(2, 'Company Portal', 1, 3),
      ev(10, 'esp_phase_changed', 'ESP phase: AccountSetup', 'Info', 0, 4),
      ...app(30, 'Contoso Notes', 2, 3),
      ...app(31, 'Contoso VPN', 3, 3),
      ev(32, 'enrollment_complete', 'enrollment_complete', 'Info', 0, 7),
    ];
  }

  it('keeps the outcomes at the end of a long session and counts the dropped starts', async () => {
    const body = await summary(longSession());
    const shown = body.keyEvents.map((e) => e.message);

    // The user-phase apps half an hour in stay visible...
    expect(shown).toEqual(expect.arrayContaining(['Contoso Notes: Installed', 'Contoso VPN: Installed', 'App summary: 3/3 completed, 0 failed.']));
    // ...and the cap took starts only (3 phase events and 35 outcomes leave 12 of 33 starts), counted per type with their span.
    expect(body.stats.keyEventsTruncated).toBe(true);
    expect(body.stats.keyEventsShown).toBe(50);
    expect(body.stats.keyEventsDropped).toEqual({
      byType: { script_started: 18, app_install_started: 3 },
      from: '2026-12-17T17:00:24.000Z',
      to: '2026-12-17T17:31:00.000Z',
    });
    // 75 key events, 4 of them folded.
    expect(body.stats.keyEventsTotal).toBe(71);
  });

  it('folds superseded app summaries and the second Installing, and counts them', async () => {
    const body = await summary(longSession());

    // Per app one Installing after the download (3) and the 1/3 summary superseded by 2/3 in the same phase.
    expect(body.stats.keyEventsFolded).toBe(4);
    expect(body.keyEvents.filter((e) => e.message === 'App summary: 2/3 completed, 0 failed.')).toEqual([]);
  });

  it('leaves phase out where the event has none and names it where it has one', async () => {
    const body = await summary([ev(0, 'esp_phase_changed', 'ESP phase: DeviceSetup', 'Info', 0, 2), ...app(1, 'Company Portal', 1, 1)]);

    expect(body.keyEvents.find((e) => e.eventType === 'esp_phase_changed')?.phase).toBe('Device Setup');
    expect(body.keyEvents.find((e) => e.eventType === 'app_install_completed')).not.toHaveProperty('phase');
    expect(body.stats).not.toHaveProperty('keyEventsDropped');
  });
});
