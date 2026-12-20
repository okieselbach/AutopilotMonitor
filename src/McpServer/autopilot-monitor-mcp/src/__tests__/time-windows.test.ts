/**
 * Time windows in both forms, geography paging and advice that fits the running operation.
 *
 * Every operation with a window takes days or from/to under one rule: from wins over days, days
 * counts back from to or from now. The backends differ, so each class resolves the window on the
 * MCP side: a start and an end (find_sessions, raw events, audit, ops, annotations), calendar days
 * (rule stats), days back from now only (the trailing metrics, which refuse a past to) and a
 * telemetry timespan. The handler tests run the real registered handler against a stubbed fetch
 * and read what went out on the wire.
 */
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import type { CatalogContext } from '../tools/catalog.js';
import { InvalidArgumentsError, trailingWindow, windowBounds, windowDates, windowDays, windowTimespan } from '../tools/shared.js';
import { captureTools, resultText, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

const NOW = Date.parse('2026-12-19T12:00:00.000Z');
const GA = { token: 'ga', isGlobalAdmin: true };
const MEMBER = { token: 'member', isGlobalAdmin: false };
const TENANT = 'a1b2c3d4-e5f6-4890-abcd-ef1234567890';

describe('windowBounds: a backend that takes a start and an end', () => {
  it('sends nothing when the call names no window', () => {
    expect(windowBounds({}, NOW)).toEqual({ from: undefined, to: undefined });
  });

  it('turns days into a start before now', () => {
    expect(windowBounds({ days: 7 }, NOW)).toEqual({ from: '2026-12-12T12:00:00.000Z', to: undefined });
  });

  it('counts days back from to when to is given', () => {
    expect(windowBounds({ days: 7, to: '2026-12-01T00:00:00Z' }, NOW))
      .toEqual({ from: '2026-11-24T00:00:00.000Z', to: '2026-12-01T00:00:00Z' });
  });

  it('lets from win over days and passes both bounds verbatim', () => {
    expect(windowBounds({ days: 7, from: '2026-12-01', to: '2026-12-05' }, NOW)).toEqual({ from: '2026-12-01', to: '2026-12-05' });
  });
});

describe('windowDates: a backend keyed by UTC day', () => {
  it('sends calendar days only', () => {
    expect(windowDates({ days: 7 }, NOW)).toEqual({ from: '2026-12-12', to: undefined });
    expect(windowDates({ from: '2026-12-01T23:30:00Z', to: '2026-12-10T08:00:00+02:00' }, NOW))
      .toEqual({ from: '2026-12-01', to: '2026-12-10' });
  });
});

describe('windowDays: a backend that counts back from now', () => {
  it('passes days through', () => {
    expect(windowDays({ days: 14 }, 365, NOW)).toBe(14);
  });

  it('turns from into the whole days back to it, rounded up', () => {
    expect(windowDays({ from: '2026-12-09T12:00:00Z' }, 365, NOW)).toBe(10);
    expect(windowDays({ from: '2026-12-09T13:00:00Z' }, 365, NOW)).toBe(10);
    expect(windowDays({ from: '2026-12-19T11:59:00Z' }, 365, NOW)).toBe(1);
  });

  it('lets from win over days', () => {
    expect(windowDays({ days: 3, from: '2026-12-09T12:00:00Z' }, 365, NOW)).toBe(10);
  });

  it('reads a date-time without a zone as UTC', () => {
    expect(windowDays({ from: '2026-12-09T12:00:00' }, 365, NOW)).toBe(10);
  });

  it('accepts a to within the hour before now', () => {
    expect(windowDays({ from: '2026-12-09T12:00:00Z', to: '2026-12-19T11:30:00Z' }, 365, NOW)).toBe(10);
  });

  it('refuses a to in the past', () => {
    expect(() => windowDays({ days: 7, to: '2026-11-30' }, 365, NOW)).toThrow(InvalidArgumentsError);
    expect(() => windowDays({ days: 7, to: '2026-11-30' }, 365, NOW)).toThrow('this operation counts back from now: drop to, or use days.');
  });

  it('refuses a from beyond the maximum and names the maximum', () => {
    expect(() => windowDays({ from: '2026-08-01' }, 90, NOW)).toThrow('from lies 141 days back; this operation covers at most 90.');
  });

  it('refuses a from in the future', () => {
    expect(() => windowDays({ from: '2026-12-20' }, 365, NOW)).toThrow('from lies in the future.');
  });

  it('refuses text that is no date', () => {
    expect(() => windowDays({ from: 'last week' }, 365, NOW)).toThrow(InvalidArgumentsError);
  });
});

describe('windowTimespan: a telemetry query', () => {
  it('keeps the default of one hour', () => {
    expect(windowTimespan({}, NOW)).toBe('PT1H');
  });

  it('keeps a timespan the call names', () => {
    expect(windowTimespan({ timespan: 'PT6H' }, NOW)).toBe('PT6H');
  });

  it('turns days into a duration that wins over timespan', () => {
    expect(windowTimespan({ days: 2, timespan: 'PT6H' }, NOW)).toBe('P2D');
  });

  it('ends a duration at to', () => {
    expect(windowTimespan({ days: 2, to: '2026-12-01' }, NOW)).toBe('P2D/2026-12-01T00:00:00.000Z');
    expect(windowTimespan({ timespan: 'PT6H', to: '2026-12-01' }, NOW)).toBe('PT6H/2026-12-01T00:00:00.000Z');
  });

  it('turns from and to into an interval that wins over days', () => {
    expect(windowTimespan({ from: '2026-12-01T00:00:00Z', to: '2026-12-02T00:00:00Z', days: 9 }, NOW))
      .toBe('2026-12-01T00:00:00.000Z/2026-12-02T00:00:00.000Z');
  });

  it('ends an interval now when the call names no to', () => {
    expect(windowTimespan({ from: '2026-12-19T00:00:00Z' }, NOW)).toBe('2026-12-19T00:00:00.000Z/2026-12-19T12:00:00.000Z');
  });
});

describe('trailingWindow', () => {
  it('resolves to the operation default when the call names no window', () => {
    expect(trailingWindow(365, 30).days({})).toBe(30);
    expect(trailingWindow(365).days({})).toBeUndefined();
  });

  it('bounds days by the operation maximum and fills its default', () => {
    const { input } = trailingWindow(90, 30);
    expect(input.days.parse(undefined)).toBe(30);
    expect(input.days.safeParse(91).success).toBe(false);
  });
});

// ---------------------------------------------------------------------------
// Through the real handlers
// ---------------------------------------------------------------------------

interface Sent { url: URL; init: RequestInit }

/** Stubs fetch with one answer for every request and returns the requests as they went out. */
function stubFetch(body: unknown = { success: true }): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init: RequestInit) => {
    sent.push({ url: new URL(String(url)), init });
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  return sent;
}

/** Runs one tool as the role would: the wire schema first, then the registered handler. */
async function call(role: Partial<CatalogContext>, caller: typeof GA, tool: string, args: Record<string, unknown>): Promise<ToolCallResult> {
  const { handler, inputSchema } = captureTools(role)[tool];
  return runWithCaller(caller, () => handler(inputSchema.parse(args)));
}

async function sentQuery(role: Partial<CatalogContext>, caller: typeof GA, tool: string, args: Record<string, unknown>, body?: unknown): Promise<URL> {
  const sent = stubFetch(body);
  const result = await call(role, caller, tool, args);
  expect(result.isError, resultText(result)).toBeFalsy();
  expect(sent.length).toBeGreaterThan(0);
  return sent[0].url;
}

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['Date'] });
  vi.setSystemTime(NOW);
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('both window forms through the real handlers', () => {
  it('a trailing metric turns from into days', async () => {
    const url = await sentQuery(ROLES.globalAdmin, GA, 'get_metrics', { metric: 'outcomes', from: '2026-12-09T12:00:00Z' });

    expect(url.pathname).toBe('/api/global/metrics/summary');
    expect(url.searchParams.get('days')).toBe('10');
    expect(url.searchParams.has('from')).toBe(false);
  });

  it('a trailing metric refuses a past to before any backend call', async () => {
    const sent = stubFetch();
    const result = await call(ROLES.globalAdmin, GA, 'get_metrics', { metric: 'outcomes', from: '2026-11-01', to: '2026-11-30' });

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain('get_metrics(metric="outcomes")');
    expect(resultText(result)).toContain('this operation counts back from now: drop to, or use days.');
    expect(sent).toHaveLength(0);
  });

  it('find_sessions(by="filters") turns days into a start bound', async () => {
    const url = await sentQuery(ROLES.globalAdmin, GA, 'find_sessions', { days: 7 }, { success: true, sessions: [], count: 0 });

    expect(url.pathname).toBe('/api/global/search/sessions');
    expect(url.searchParams.get('startedAfter')).toBe('2026-12-12T12:00:00.000Z');
    expect(url.searchParams.has('startedBefore')).toBe(false);
    expect(url.searchParams.has('days')).toBe(false);
  });

  it('find_sessions(by="filters", format="raw") counts days back from to', async () => {
    const url = await sentQuery(ROLES.globalAdmin, GA, 'find_sessions', { format: 'raw', days: 7, to: '2026-12-01T00:00:00Z' },
      { success: true, rows: [], count: 0 });

    expect(url.pathname).toBe('/api/global/raw/sessions');
    expect(url.searchParams.get('startedAfter')).toBe('2026-11-24T00:00:00.000Z');
    expect(url.searchParams.get('startedBefore')).toBe('2026-12-01T00:00:00Z');
    expect(url.searchParams.has('days')).toBe(false);
  });

  it('get_metrics(metric="rules") sends calendar days and takes a past to', async () => {
    const recent = await sentQuery(ROLES.globalAdmin, GA, 'get_metrics', { metric: 'rules', days: 7 }, { success: true, rules: [] });
    expect(recent.pathname).toBe('/api/global/metrics/rule-stats');
    expect(recent.searchParams.get('startDate')).toBe('2026-12-12');
    expect(recent.searchParams.has('endDate')).toBe(false);

    const november = await sentQuery(ROLES.globalAdmin, GA, 'get_metrics',
      { metric: 'rules', from: '2026-11-01T10:00:00Z', to: '2026-11-30T23:00:00Z' }, { success: true, rules: [] });
    expect(november.searchParams.get('startDate')).toBe('2026-11-01');
    expect(november.searchParams.get('endDate')).toBe('2026-11-30');
  });

  it('query_logs(source="telemetry") sends from/to as an interval and days as a duration', async () => {
    const timespanOf = async (args: Record<string, unknown>) => {
      const sent = stubFetch({ success: true, tables: [] });
      const result = await call(ROLES.globalAdmin, GA, 'query_logs', { source: 'telemetry', query: 'traces | take 1', ...args });
      expect(result.isError, resultText(result)).toBeFalsy();
      return (JSON.parse(String(sent[0].init.body)) as { timespan: string }).timespan;
    };

    expect(await timespanOf({ from: '2026-12-18T00:00:00Z', to: '2026-12-18T06:00:00Z' }))
      .toBe('2026-12-18T00:00:00.000Z/2026-12-18T06:00:00.000Z');
    expect(await timespanOf({ days: 1 })).toBe('P1D');
    expect(await timespanOf({})).toBe('PT1H');
  });

  it('query_events(mode="raw") takes days', async () => {
    const url = await sentQuery(ROLES.globalAdmin, GA, 'query_events', { mode: 'raw', eventType: 'app_install_failed', days: 2 },
      { success: true, events: [], count: 0 });

    expect(url.pathname).toBe('/api/global/raw/events');
    expect(url.searchParams.get('startedAfter')).toBe('2026-12-17T12:00:00.000Z');
  });

  it('get_platform(view="annotations") takes days', async () => {
    const url = await sentQuery(ROLES.globalAdmin, GA, 'get_platform', { view: 'annotations', days: 30 }, { success: true, annotations: [] });

    expect(url.pathname).toBe('/api/global/session-annotations');
    expect(url.searchParams.get('dateFrom')).toBe('2026-11-19T12:00:00.000Z');
  });
});

describe('get_metrics(metric="geography"): default by scope, pages and the wait', () => {
  const geo = (args: Record<string, unknown>, role: Partial<CatalogContext> = ROLES.globalAdmin, caller = GA) =>
    sentQuery(role, caller, 'get_metrics', { metric: 'geography', ...args }, { success: true, locations: [] });

  it('groups by country across all tenants, 120 rows on the first page', async () => {
    const url = await geo({});

    expect(url.pathname).toBe('/api/global/metrics/geographic');
    expect(url.searchParams.get('groupBy')).toBe('country');
    expect(url.searchParams.get('pageSize')).toBe('120');
    expect(url.searchParams.get('days')).toBe('30');
  });

  it('groups by city for one tenant', async () => {
    const url = await geo({ tenantId: TENANT });

    expect(url.searchParams.get('groupBy')).toBe('city');
    expect(url.searchParams.get('tenantId')).toBe(TENANT);
  });

  it('groups by city for a tenant member, on the tenant route', async () => {
    const url = await geo({}, ROLES.tenantUser, MEMBER);

    expect(url.pathname).toBe('/api/metrics/geographic');
    expect(url.searchParams.get('groupBy')).toBe('city');
  });

  it('keeps a groupBy the call names', async () => {
    expect((await geo({ groupBy: 'region' })).searchParams.get('groupBy')).toBe('region');
  });

  it('refuses a pageSize above 150 without a backend call', async () => {
    const sent = stubFetch();
    const result = await call(ROLES.globalAdmin, GA, 'get_metrics', { metric: 'geography', groupBy: 'city', pageSize: 151 });

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain('pageSize');
    expect(sent).toHaveLength(0);
  });

  it('follows a nextLink verbatim and refuses one of another route', async () => {
    const next = '/api/global/metrics/geographic?pageSize=120&continuation=abc&days=30&groupBy=city';
    const url = await geo({ continuation: next });
    expect(`${url.pathname}${url.search}`).toBe(next);

    const sent = stubFetch();
    const result = await call(ROLES.globalAdmin, GA, 'get_metrics', { metric: 'geography', continuation: '/api/global/metrics/app?days=30' });
    expect(result.isError).toBe(true);
    expect(sent).toHaveLength(0);
  });

  it('waits 60 s for geography and its drilldown, where other calls wait 30 s', async () => {
    const timeout = vi.spyOn(AbortSignal, 'timeout');

    await geo({});
    await sentQuery(ROLES.globalAdmin, GA, 'find_sessions', { by: 'location', country: 'DE' }, { success: true, sessions: [], totalCount: 0 });
    expect(timeout.mock.calls.map(([ms]) => ms)).toEqual([60_000, 60_000]);

    timeout.mockClear();
    await sentQuery(ROLES.globalAdmin, GA, 'get_metrics', { metric: 'outcomes' });
    expect(timeout.mock.calls.map(([ms]) => ms)).toEqual([30_000]);
  });
});

describe('advice that fits the running operation', () => {
  const huge = (field: string) => ({ success: true, [field]: Array.from({ length: 2_000 }, (_, i) => ({ key: `row-${i}`, pad: 'x'.repeat(100) })) });
  const adviceOf = (result: ToolCallResult) => (JSON.parse(resultText(result)) as { advice: string; rowsThatFit?: number });

  it('an overflow without pageSize names the arguments that narrow the operation', async () => {
    stubFetch({ success: true, windowDays: 30, classes: [], daily: huge('daily').daily });
    const result = await call(ROLES.globalAdmin, GA, 'get_metrics', { metric: 'time', includeDaily: true });

    expect(result.isError).toBe(true);
    const body = adviceOf(result);
    expect(body.advice).toContain('this operation has no pageSize: narrow it with tenantId (one tenant), one enrollmentClass, no includeDaily.');
    expect(body.advice).not.toContain('pageSize=');
    expect(body.rowsThatFit).toBeUndefined();
  });

  it('an overflow with pageSize names the pageSize that fits', async () => {
    stubFetch(huge('locations'));
    const result = await call(ROLES.globalAdmin, GA, 'get_metrics', { metric: 'geography', groupBy: 'city' });

    expect(result.isError).toBe(true);
    const body = adviceOf(result);
    expect(body.rowsThatFit).toBeGreaterThan(0);
    expect(body.advice).toContain(`pageSize=${body.rowsThatFit}`);
  });

  const timeoutText = async (args: Record<string, unknown>) => {
    vi.stubGlobal('fetch', vi.fn(async () => {
      throw new DOMException('The operation was aborted due to timeout', 'TimeoutError');
    }));
    const result = await call(ROLES.globalAdmin, GA, 'get_metrics', args);
    expect(result.isError).toBe(true);
    return resultText(result);
  };

  it('a timeout without pageSize names the arguments that narrow the operation', async () => {
    const text = await timeoutText({ metric: 'apps' });

    expect(text).toContain('Narrow the query: tenantId (one tenant), a shorter window (days or from).');
    expect(text).not.toContain('pageSize');
  });

  it('a timeout with pageSize keeps the pageSize advice', async () => {
    const text = await timeoutText({ metric: 'geography', tenantId: TENANT });

    expect(text).toContain('Narrow the query (a coarser groupBy, a shorter window (days or from)) or retry with a smaller pageSize.');
  });
});
