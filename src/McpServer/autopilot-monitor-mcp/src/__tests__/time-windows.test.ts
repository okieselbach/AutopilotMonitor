/**
 * Time windows in both forms, geography paging and advice that fits the running operation.
 *
 * Every operation with a window takes days or from/to under one rule: from wins over days, days
 * counts back from to or from now. The backends differ, so each class resolves the window on the
 * MCP side: a start and an end (find_sessions, raw events, audit, ops, annotations), calendar days
 * (rule stats), days back from now only (the trailing metrics, which refuse a past to) and a
 * telemetry timespan. The handler tests run the real registered handler against a stubbed fetch
 * and read what went out on the wire. Every metric with a window states it in its answer: the cases
 * are held against the catalog, so a new one without a stated window fails.
 */
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { collectOperations, type CatalogContext } from '../tools/catalog.js';
import {
  calendarWindow, InvalidArgumentsError, trailingWindow, windowBounds, windowDates, windowDays, windowTimespan,
} from '../tools/shared.js';
import type {
  AgentEfficiencyMetricsResponse, AppMetricsResponse, CveExposureSummary, DeviceJourneyMetricsResponse,
  GeographicMetricsResponse, GetGlobalMcpUsageOverviewResponse, GetTenantActivityResponse, GrowthMetricsResponse,
  MetricsSummaryResponse, PlatformAgentMetricsResponse, PlatformUsageMetrics, RuleStatsResponse, SessionStats,
  VerdictCalibrationResponse,
} from '../generated/wire-types.generated.js';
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

describe('a window that holds no time', () => {
  const reversed = { from: '2026-12-10', to: '2026-12-01' };

  it('is refused by every helper, because its empty answer would read as "nothing happened"', () => {
    for (const resolve of [windowBounds, windowDates, windowTimespan]) {
      expect(() => resolve(reversed, NOW), resolve.name).toThrow(InvalidArgumentsError);
      expect(() => resolve({ from: '2026-12-21' }, NOW), resolve.name).toThrow('from lies in the future.');
    }
  });

  it('one date as both ends is an instant for a backend that takes instants, and says how to ask for the day', () => {
    const oneDay = { from: '2026-12-10', to: '2026-12-10' };
    for (const resolve of [windowBounds, windowTimespan]) {
      expect(() => resolve(oneDay, NOW), resolve.name).toThrow('one whole day ends at the next date');
    }
  });

  it('one date as both ends is that day for a backend keyed by day', () => {
    expect(windowDates({ from: '2026-12-10', to: '2026-12-10' }, NOW)).toEqual({ from: '2026-12-10', to: '2026-12-10' });
  });

  it('compares instants, not text', () => {
    expect(windowBounds({ from: '2026-12-10T23:00:00-05:00', to: '2026-12-11T05:00:00Z' }, NOW).from).toBe('2026-12-10T23:00:00-05:00');
    expect(() => windowBounds({ from: '2026-12-10T23:00:00-05:00', to: '2026-12-11T03:00:00Z' }, NOW)).toThrow(InvalidArgumentsError);
  });
});

describe('windowDates: a backend keyed by UTC day', () => {
  it('sends calendar days only', () => {
    expect(windowDates({ days: 7 }, NOW)).toEqual({ from: '2026-12-12', to: undefined });
    expect(windowDates({ from: '2026-12-01T23:30:00Z', to: '2026-12-10T08:00:00+02:00' }, NOW))
      .toEqual({ from: '2026-12-01', to: '2026-12-10' });
  });

  it('ends at the instant a date-time names, and with the whole day a date names', () => {
    // The backend counts the last day in full: midnight must not add the day it begins.
    expect(windowDates({ from: '2026-12-13', to: '2026-12-20T00:00:00Z' }, NOW)).toEqual({ from: '2026-12-13', to: '2026-12-19' });
    expect(windowDates({ to: '2026-12-20T02:00:00+02:00' }, NOW).to).toBe('2026-12-19');
    expect(windowDates({ to: '2026-12-20T00:00:01Z' }, NOW).to).toBe('2026-12-20');
    expect(windowDates({ to: '2026-12-20' }, NOW).to).toBe('2026-12-20');
    // Seven days up to midnight are seven calendar days.
    expect(windowDates({ days: 7, to: '2026-12-20T00:00:00Z' }, NOW)).toEqual({ from: '2026-12-13', to: '2026-12-19' });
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

describe('calendarWindow: whole UTC days, first and last included', () => {
  it('ends today and starts days - 1 days before', () => {
    expect(calendarWindow(7, NOW)).toEqual({ window: { start: '2026-12-13', through: '2026-12-19' } });
    expect(calendarWindow(1, NOW)).toEqual({ window: { start: '2026-12-19', through: '2026-12-19' } });
  });

  it('says nothing without days', () => {
    expect(calendarWindow(undefined, NOW)).toEqual({});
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

describe('every metric with a window states it', () => {
  // The answer was computed two minutes before the call (a cached one); the request itself runs at NOW.
  const COMPUTED_AT = '2026-12-19T11:58:00.000Z';
  const COMPUTED_START = '2026-12-12T11:58:00.000Z';
  const REQUEST_START = '2026-12-12T12:00:00.000Z';

  // One case per metric that takes days: the answer, cut to what the window is read from, and the start it
  // states for days=7. A backend that names its own window answers with a day of its own.
  const CASES: Record<string, { body: unknown; start: string }> = {
    outcomes: { body: { success: true, windowDays: 7, summary: [] } satisfies MetricsSummaryResponse, start: REQUEST_START },
    apps: { body: { success: true, totalApps: 0 } satisfies Partial<AppMetricsResponse>, start: REQUEST_START },
    vulnerabilities: { body: { windowDays: 7, topCves: [] } satisfies Partial<CveExposureSummary>, start: REQUEST_START },
    enrollments: { body: { windowDays: 7, computedAt: COMPUTED_AT } satisfies Partial<PlatformUsageMetrics>, start: COMPUTED_START },
    geography: { body: { success: true, locations: [], computedAt: COMPUTED_AT } satisfies Partial<GeographicMetricsResponse>, start: COMPUTED_START },
    fleet: { body: { success: true, count: 0, sessions: [], stats: { computedAt: COMPUTED_AT } satisfies Partial<SessionStats> }, start: COMPUTED_START },
    agent_performance: { body: { sessions: [], windowDays: 7, computedAt: COMPUTED_AT } satisfies Partial<PlatformAgentMetricsResponse>, start: COMPUTED_START },
    agent_efficiency: { body: { byVersion: [], windowDays: 7, computedAt: COMPUTED_AT } satisfies Partial<AgentEfficiencyMetricsResponse>, start: COMPUTED_START },
    devices: { body: { success: true, windowDays: 7, daily: [] } satisfies Partial<DeviceJourneyMetricsResponse>, start: '2026-12-13' },
    verdicts: { body: { windowDays: 7, windowStart: '2026-12-13', windowEnd: '2026-12-19', paths: [] } satisfies Partial<VerdictCalibrationResponse>, start: '2026-12-13' },
    growth: { body: { windowDays: 7, windowStart: '2026-12-13', windowEnd: '2026-12-19' } satisfies Partial<GrowthMetricsResponse>, start: '2026-12-13' },
    tenant_activity: {
      body: {
        windowDays: 7, windowStart: '2026-12-12', usageDaysThrough: '2026-12-18', tenants: [], daily: [],
        totals: { activeTenants: 0 } as GetTenantActivityResponse['totals'],
      } satisfies Partial<GetTenantActivityResponse>,
      start: '2026-12-12',
    },
    rules: { body: { rules: [], regressions: [], summary: { period: { start: '2026-12-12', end: '2026-12-19' } } as RuleStatsResponse['summary'] } satisfies RuleStatsResponse, start: '2026-12-12' },
    mcp_usage: {
      body: {
        dateFrom: '20261213', dateTo: '20261219', telemetry: { requestsAvailable: true, mcpLogAvailable: true },
        totals: { requests: 0 } as GetGlobalMcpUsageOverviewResponse['totals'],
        tools: [], tenants: [], quotaHits: [], minuteLimits: { accounts: [] },
      } satisfies Partial<GetGlobalMcpUsageOverviewResponse>,
      start: '2026-12-13',
    },
  };

  interface Stated { window?: { start?: string; from?: string }; windowStart?: string; summary?: { period?: { start?: string } } }
  const startOf = (answer: Stated) =>
    answer.window?.start ?? answer.window?.from ?? answer.windowStart ?? answer.summary?.period?.start;

  it('has a case for each metric of the catalog that takes days', () => {
    const windowed = [...collectOperations(ROLES.globalAdmin).operations('get_metrics')]
      .filter(([, op]) => 'days' in op.input).map(([metric]) => metric);

    expect(Object.keys(CASES).sort()).toEqual(windowed.sort());
  });

  it.each(Object.entries(CASES))('get_metrics(metric="%s")', async (metric, { body, start }) => {
    stubFetch(body);
    const result = await call(ROLES.globalAdmin, GA, 'get_metrics', { metric, days: 7 });

    expect(result.isError, resultText(result)).toBeFalsy();
    expect(startOf(JSON.parse(resultText(result)) as Stated)).toBe(start);
  });

  it('puts the window before the rows, where a cut-off preview still shows it', async () => {
    for (const metric of ['geography', 'apps', 'vulnerabilities', 'devices', 'agent_efficiency']) {
      stubFetch(CASES[metric].body);
      const result = await call(ROLES.globalAdmin, GA, 'get_metrics', { metric, days: 7 });
      expect(Object.keys(JSON.parse(resultText(result)) as object)[0], metric).toBe('window');
    }
  });

  it('find_sessions(by="location") too, on its first page', async () => {
    stubFetch({ success: true, sessions: [], totalCount: 0 });
    const result = await call(ROLES.globalAdmin, GA, 'find_sessions', { by: 'location', country: 'DE', days: 7 });

    expect(startOf(JSON.parse(resultText(result)) as Stated)).toBe(REQUEST_START);
  });

  it('leaves it out of a follow-up page, whose days come from the nextLink', async () => {
    const pages: Array<[string, Record<string, unknown>, unknown]> = [
      ['get_metrics', { metric: 'geography', continuation: '/api/global/metrics/geographic?pageSize=120&continuation=abc&days=7&groupBy=city' }, CASES.geography.body],
      ['find_sessions', { by: 'location', continuation: '/api/global/metrics/geographic/sessions?days=7&country=DE&groupBy=country&offset=50&pageSize=50' },
        { success: true, sessions: [], totalCount: 0 }],
    ];
    for (const [tool, args, body] of pages) {
      stubFetch(body);
      const result = await call(ROLES.globalAdmin, GA, tool, args);
      expect(result.isError, resultText(result)).toBeFalsy();
      expect(JSON.parse(resultText(result)), tool).not.toHaveProperty('window');
    }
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
