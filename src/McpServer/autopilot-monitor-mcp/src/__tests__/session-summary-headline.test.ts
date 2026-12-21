/**
 * get_session(view="summary") carries the backend verdict (GET sessions/{id}/diagnosis) as
 * `headline`, right after coverage; a failed or missing diagnosis call leaves `headline: null` and
 * the rest intact. Its overview names the address the device reported to (`deviceEndpoint`) and,
 * where that was the device's fallback address, the agent's reason (`endpointFallbackReason`); each
 * is null when the session has none. A device clock step of 5 minutes or more reaches
 * `coverage.clockSteps` through the projected events call.
 *
 * Pure unit tests: fetch is stubbed per URL and the registered tool handler is invoked directly.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { callTool, resultText, ROLES } from './helpers/catalog-harness.js';

const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';
const GA = { token: 'ga', isGlobalAdmin: true };

const headline = {
  outcome: 'failed',
  cause: 'esp_app_failure',
  verdictPath: 'agent:failed',
  failedStep: { category: 'AccountSetup', subcategory: 'Apps', errorCode: '0x80d03805', at: '2026-10-13T14:44:24Z' },
  culprits: [{ kind: 'app', evidence: 'install_failed', key: '00000000-0000-4000-8000-0000000000a1', name: 'Contoso Notes', installStarts: 4 }],
};

function stubBackend(diagnosis: { status: number; body?: unknown }, sessionFields: Record<string, unknown> = {}, events: unknown[] = []) {
  const base = {
    success: true,
    session: { sessionId: SESSION, tenantId: 't', status: 'Failed', startedAt: '2026-10-13T13:55:00Z', ...sessionFields },
    events,
    results: [],
    annotations: [],
    count: events.length,
  };
  const fetchMock = vi.fn(async (url: string) => {
    const isDiagnosis = String(url).includes('/diagnosis');
    const status = isDiagnosis ? diagnosis.status : 200;
    const body = isDiagnosis ? diagnosis.body ?? { error: 'boom' } : base;
    return { ok: status < 400, status, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  });
  vi.stubGlobal('fetch', fetchMock);
  return fetchMock;
}

async function summary() {
  const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'get_session', { view: 'summary', sessionId: SESSION }));
  expect(result.isError).toBeFalsy();
  // The first content block is the summary; the operation notes follow as a second block.
  return JSON.parse(resultText(result)) as Record<string, unknown>;
}

afterEach(() => vi.unstubAllGlobals());

describe('get_session(view="summary") headline', () => {
  it('passes the backend verdict through right after coverage', async () => {
    stubBackend({ status: 200, body: { success: true, sessionId: SESSION, headline } });

    const body = await summary();

    expect(Object.keys(body).slice(0, 4)).toEqual(['overview', 'coverage', 'headline', 'keyEvents']);
    expect(body.headline).toEqual(headline);
  });

  it('is null when the diagnosis call fails, and the summary stays whole', async () => {
    stubBackend({ status: 404 });

    const body = await summary();

    expect(body.headline).toBeNull();
    expect((body.overview as { status: string }).status).toBe('Failed');
  });
});

describe('get_session(view="summary") overview', () => {
  const deviceEndpoint = async (sessionFields: Record<string, unknown>) => {
    stubBackend({ status: 404 }, sessionFields);
    return (await summary()).overview as { deviceEndpoint?: unknown };
  };

  it('names the address the device reported to', async () => {
    expect((await deviceEndpoint({ deviceEndpoint: 'devices.example.net' })).deviceEndpoint).toBe('devices.example.net');
  });

  // The API omits the field on a session that registered before the backend recorded the address.
  it('says null when the session carries no address', async () => {
    const overview = await deviceEndpoint({});
    expect(overview).toHaveProperty('deviceEndpoint', null);
  });

  it('names why the device reported to its fallback address, beside the address', async () => {
    stubBackend({ status: 404 }, { deviceEndpoint: 'fallback.example.net', endpointFallbackReason: 'timeout' });

    const overview = (await summary()).overview as Record<string, unknown>;

    expect(overview.endpointFallbackReason).toBe('timeout');
    const keys = Object.keys(overview);
    expect(keys[keys.indexOf('deviceEndpoint') + 1]).toBe('endpointFallbackReason');
  });

  // The API omits the field for a session whose device used its preferred address.
  it('says null when the device named no reason', async () => {
    stubBackend({ status: 404 }, { deviceEndpoint: 'devices.example.net' });

    expect((await summary()).overview).toHaveProperty('endpointFallbackReason', null);
  });
});

describe('get_session(view="summary") clock steps', () => {
  // As the agent writes it: the record's time (the moment after the step) is the event time.
  const clockStep = (timeDeltaMs: number) => ({
    eventType: 'system_clock_changed',
    timestamp: '2026-10-13T14:32:00.0004848Z',
    severity: 'Warning',
    sequence: 38,
    message: 'System clock stepped backward 9h 00m (reason: application_set, process: svchost.exe)',
    data: { timeDeltaMs, reasonText: 'application_set', processName: '\\Device\\HarddiskVolume3\\Windows\\System32\\svchost.exe' },
  });

  it('asks the events endpoint for the step payload and reads a correction into coverage.clockSteps', async () => {
    const fetchMock = stubBackend({ status: 404 }, {}, [clockStep(-32_404_677)]);

    const body = await summary();

    const eventsUrl = fetchMock.mock.calls.map(([url]) => String(url)).find((url) => url.includes(`/sessions/${SESSION}/events`));
    const fields = (new URL(eventsUrl ?? 'https://unset.invalid').searchParams.get('fields') ?? '').split(',');
    expect(fields).toEqual(expect.arrayContaining(['data.timeDeltaMs', 'data.reasonText', 'data.processName', 'data.reason']));
    const coverage = body.coverage as { clockSteps?: string[]; gaps: string[] };
    expect(coverage.clockSteps).toEqual([
      expect.stringMatching(/^System clock set back 9h 00m at 2026-10-13T14:32:00Z \(application_set by svchost\.exe\): rows the device stamped before this step/),
    ]);
    expect(coverage.gaps.some((g) => g.includes('clock'))).toBe(false);
  });

  it('leaves clockSteps out when the clock never stepped 5 minutes or more', async () => {
    stubBackend({ status: 404 }, {}, [clockStep(-4_000)]);

    expect((await summary()).coverage).not.toHaveProperty('clockSteps');
  });
});
