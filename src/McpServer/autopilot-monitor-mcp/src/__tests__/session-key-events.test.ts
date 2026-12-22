/**
 * get_session(view="summary"): which key events the 50-event timeline keeps, and what it says about the rest.
 *  - an Info app summary that the next one supersedes, and an app's second "Installing" after its download,
 *    are folded out before the cap (stats.keyEventsFolded counts them);
 *  - a warning, error or script result that says the same as an earlier one joins its row, with a count and the last
 *    time (one session held 27 times the same warning, and IME reports each remediation run twice);
 *  - when the cap cuts, outcomes (app installed or skipped, script completed, app summary) outrank starts, so
 *    the end of a long session stays visible: ranked equal, the earliest events won and the timeline stopped
 *    long before the session ended; the start of an app or script that failed or never ended outranks both, and
 *    remediations with nothing to fix and starts of scripts that ended go first;
 *  - stats.keyEventsDropped counts per eventType what the cap left out, with its time span;
 *  - an event without a phase carries no phase key instead of "Unknown".
 *
 * Pure unit tests: fetch is stubbed per URL and the registered tool handler is invoked directly.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { droppedKeyEvents, foldableKeyEvents, INFO_OUTCOME_EVENT_TYPES, KEY_EVENTS_CAP, KEY_EVENT_TYPES, selectKeyEvents } from '../session-key-events.js';
import { callTool, resultText, ROLES } from './helpers/catalog-harness.js';

const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';
const GA = { token: 'ga', isGlobalAdmin: true };

interface Ev { eventType: string; severity: string; timestamp: string; message: string; phase?: number; data?: Record<string, unknown> }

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
  keyEvents: Array<{ eventType: string; message: string; timestamp: string; phase?: string; scriptPart?: string; repeated?: { count: number; lastAt: string } }>;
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
      { event: ev(9, 'script_started', 'a') }, { event: ev(2, 'app_install_started', 'b') }, { event: ev(5, 'script_started', 'c') },
    ])).toEqual({ byType: { script_started: 2, app_install_started: 1 }, from: '2026-12-17T17:02:00.000Z', to: '2026-12-17T17:09:00.000Z' });
  });

  it('ends the span at the last repeat of a dropped row', () => {
    const repeated = { count: 3, lastAt: ev(20, 'script_completed', 'a').timestamp };
    expect(droppedKeyEvents([{ event: ev(2, 'script_completed', 'a'), repeated }, { event: ev(5, 'script_started', 'b') }]))
      .toEqual({ byType: { script_completed: 1, script_started: 1 }, from: '2026-12-17T17:02:00.000Z', to: '2026-12-17T17:20:00.000Z' });
  });

  it('is absent when nothing was dropped', () => {
    expect(droppedKeyEvents([])).toBeUndefined();
  });
});

describe('selectKeyEvents', () => {
  const none = new Set<string>();
  const rowsOf = (events: Ev[]) => selectKeyEvents(events, none).rows
    .map(({ event, repeated }) => `${event.message}${repeated ? ` x${repeated.count} until ${repeated.lastAt.slice(11, 16)}` : ''}`);
  const script = (minute: number, eventType: string, id: string, message: string, part?: string, compliant?: string): Ev => ({
    ...ev(minute, eventType, message),
    data: { policyId: id, scriptType: part ? 'remediation' : 'platform', ...(part ? { scriptPart: part } : {}), ...(compliant ? { complianceResult: compliant } : {}) },
  });
  /** `n` different errors: they fill the timeline before anything of Info level. */
  const errors = (n: number): Ev[] => Array.from({ length: n }, (_, i) => ev(50, 'gather_failed', `Error ${i} of step`, 'Error', i));

  it('makes one row of a repeated warning or error, a duration in it aside', () => {
    expect(rowsOf([
      ev(1, 'modern_deployment_warning', 'EventID 801: no marker', 'Warning'),
      ev(2, 'stall_probe_result', 'Stall probe 1/5: 1 anomaly after 2,1min idle', 'Warning'),
      ev(3, 'modern_deployment_warning', 'EventID 801: no marker', 'Warning'),
      ev(4, 'stall_probe_result', 'Stall probe 1/5: 1 anomaly after 2min idle', 'Warning'),
      ev(5, 'stall_probe_result', 'Stall probe 2/5: 1 anomaly after 2min idle', 'Warning'),
      ev(6, 'modern_deployment_warning', 'EventID 801: no marker', 'Warning'),
    ])).toEqual([
      'EventID 801: no marker x3 until 17:06',
      'Stall probe 1/5: 1 anomaly after 2,1min idle x2 until 17:04',
      'Stall probe 2/5: 1 anomaly after 2min idle',
    ]);
  });

  it('keeps apart what a row shows differently: another code, severity, script or step', () => {
    const failed = (minute: number, errorCode: string, severity = 'Error'): Ev => ({ ...ev(minute, 'app_install_failed', 'Contoso VPN: Error', severity), data: { errorCode } });
    const { rows, folded } = selectKeyEvents([
      failed(1, '0x87D1041C'), failed(2, '0x80070005'), failed(3, '0x80070005', 'Warning'),
      script(4, 'script_completed', 'a', 'compliance=True', 'detection', 'True'),
      script(5, 'script_completed', 'b', 'compliance=True', 'detection', 'True'),
      script(6, 'script_completed', 'a', 'compliance=True', 'post-detection', 'True'),
    ], none);

    expect(rows).toHaveLength(6);
    expect(folded).toBe(0);
  });

  it('never merges phases or other info events: when they came again is the story', () => {
    const events = [
      ev(1, 'phase_transition', 'Phase: AppsDevice'), ev(2, 'agent_started', 'Agent started'), ev(3, 'enrollment_failed', 'failed', 'Error'),
      ev(4, 'phase_transition', 'Phase: AppsDevice'), ev(5, 'agent_started', 'Agent started'), ev(6, 'enrollment_failed', 'failed', 'Error'),
    ];
    expect(rowsOf(events)).toEqual(events.map((e) => e.message));
  });

  it('counts repeats of a script result, and sets apart a start that never ended', () => {
    expect(rowsOf([
      script(1, 'script_started', 'a', 'a: started'), script(2, 'script_completed', 'a', 'a: Success'),
      script(3, 'script_started', 'a', 'a: started'), script(4, 'script_completed', 'a', 'a: Success'),
      script(5, 'script_started', 'a', 'a: started'),
    ])).toEqual(['a: started x2 until 17:03', 'a: Success x2 until 17:04', 'a: started']);
  });

  it('keeps the start of an app or script that failed or never ended when the cap cuts everything else of Info level', () => {
    const appEvent = (minute: number, eventType: string, id: string, message: string): Ev => ({ ...ev(minute, eventType, message), data: { appId: id } });
    const rows = rowsOf([
      appEvent(1, 'app_install_started', 'done', 'Contoso Notes: Installing'), appEvent(2, 'app_install_completed', 'done', 'Contoso Notes: Installed'),
      appEvent(3, 'app_install_started', 'hung', 'Contoso VPN: Installing'),
      script(4, 'script_started', 'ok', 'ok: started'), script(5, 'script_completed', 'ok', 'ok: Success'),
      script(6, 'script_started', 'stuck', 'stuck: started'),
      appEvent(7, 'app_install_started', 'broken', 'Contoso Kiosk: Installing'),
      ...errors(KEY_EVENTS_CAP - 4),
      { ...appEvent(51, 'app_install_failed', 'broken', 'Contoso Kiosk: Error'), severity: 'Error' },
    ]);

    expect(rows).toHaveLength(KEY_EVENTS_CAP);
    expect(rows.slice(0, 3)).toEqual(['Contoso VPN: Installing', 'stuck: started', 'Contoso Kiosk: Installing']);
  });

  it('reads the app from the message where an old event has no app id', () => {
    const rows = rowsOf([
      ev(1, 'app_install_started', 'Contoso Notes: Installing'), ev(2, 'app_install_completed', 'Contoso Notes: Installed'),
      ev(3, 'app_install_started', 'Contoso VPN: Installing'), ...errors(KEY_EVENTS_CAP - 1),
    ]);
    expect(rows[0]).toBe('Contoso VPN: Installing');
  });

  it('cuts starts of scripts that ended first, then remediations with nothing to fix, before what one fixed', () => {
    const events = [
      script(1, 'script_started', 'a', 'a: started', 'detection'),
      script(2, 'script_completed', 'a', 'a: nothing to fix', 'detection', 'True'),
      script(3, 'script_completed', 'b', 'b: to fix', 'detection', 'False'),
      script(4, 'script_completed', 'b', 'b: fixed', 'post-detection', 'True'),
    ];
    expect(rowsOf([...events, ...errors(KEY_EVENTS_CAP - 3)]).slice(0, 3)).toEqual(['a: nothing to fix', 'b: to fix', 'b: fixed']);
    expect(rowsOf([...events, ...errors(KEY_EVENTS_CAP - 2)]).slice(0, 2)).toEqual(['b: to fix', 'b: fixed']);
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
    // ...and the cap took script starts only (3 phase events, 35 outcomes and 3 app starts leave 9 of 30), counted with their span.
    expect(body.stats.keyEventsTruncated).toBe(true);
    expect(body.stats.keyEventsShown).toBe(50);
    expect(body.stats.keyEventsDropped).toEqual({
      byType: { script_started: 21 },
      from: '2026-12-17T17:00:18.000Z',
      to: '2026-12-17T17:00:58.000Z',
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

  it('shows repeats with their count and last time, and which step of a remediation a row is', async () => {
    const step = (minute: number, part: string): Ev => ({
      ...ev(minute, 'script_completed', 'Remediation script a: (exit: 0)'), data: { policyId: 'a', scriptType: 'remediation', scriptPart: part },
    });
    const body = await summary([step(1, 'detection'), step(2, 'post-detection'), step(5, 'detection')]);

    expect(body.keyEvents.map((e) => [e.scriptPart, e.repeated])).toEqual([
      ['detection', { count: 2, lastAt: '2026-12-17T17:05:00.000Z' }], ['post-detection', undefined],
    ]);
    expect(body.stats).toMatchObject({ keyEventsTotal: 2, keyEventsFolded: 1, keyEventsTruncated: false });
  });

  it('reads from the backend what the timeline decides on', async () => {
    await summary([]);
    const fields = vi.mocked(fetch).mock.calls.map(([url]) => new URL(String(url), 'https://x').searchParams.get('fields')).find(Boolean)!.split(',');
    for (const key of ['policyId', 'scriptType', 'scriptPart', 'complianceResult', 'appId']) expect(fields).toContain(`data.${key}`);
  });
});
