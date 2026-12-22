/**
 * Fields a reader would otherwise misread, said where they are read:
 *  - event-log entries carry the device's local time: a page that holds one says so, also when a projection names
 *    single entries, parsed or in the raw DataJson;
 *  - a figure the API leaves out where it has none is stated as null where the notes explain the null (a session's
 *    time breakdown, a device's history, an on-request maintenance task's period);
 *  - a metric leaves out the figures it has no data for or that would only repeat another (the usage spans past the
 *    window, one version's overall, a location's rates without terminal sessions) and tolerates a section the API
 *    left out;
 *  - ranks are shared on a tie (1, 2, 2, 4);
 *  - get_tenants(view="list") filters by detectionImprovementOptOut for the platform roles only.
 *
 * Samples: an event-log read and app summaries as query_events returns them (ids left out), the wire types' own
 * absent fields, and location rows with the backend's stand-in 0 where it measured nothing.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { filterTenantList } from '../tools/admin.js';
import { sharedRanks, withEventLogTimeNote } from '../tools/shared.js';
import { shapeOutcomes } from '../tools/sessions.js';
import { shapeAgentEfficiency, shapeGeography, shapeUsageMetrics } from '../metrics-shape.js';
import type {
  AgentEfficiencyMetricsResponse, GeographicMetricsResponse, LocationMetrics, MetricsSummaryResponse, PlatformUsageMetrics,
} from '../generated/wire-types.generated.js';
import { callTool, captureTools, resultText, ROLES } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };
const SESSION = '0f0f0f0f-1111-4222-8333-444444444444';

afterEach(() => vi.unstubAllGlobals());

/** Every request answers with the body of the first pattern its URL matches; the URLs are kept. */
function stubApi(routes: Array<[RegExp, unknown]>): string[] {
  const urls: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (input: unknown) => {
    const url = String(input);
    urls.push(url);
    const body = routes.find(([pattern]) => pattern.test(url))?.[1] ?? { success: true };
    return { ok: true, status: 200, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  return urls;
}

// ── Event-log entries ─────────────────────────────────────────────────────────

// A gather rule's event-log read: the entries carry the device's local time (here UTC+1), the event time is UTC.
const EVENT_LOG_DATA = {
  log_name: 'Microsoft-Windows-DeviceManagement-Enterprise-Diagnostics-Provider/Admin',
  entry_1: '[2026-12-21 15:12:43] [Error] [ID:454] MDM ConfigurationManager: Command failure status.',
  entries_returned: 1,
};
const EVENT_LOG_READ = {
  eventType: 'gather_mdm_enrollment_events', source: 'GatherRuleExecutor', timestamp: '2026-12-21T14:13:28.4278918Z',
  sequence: 1491, data: EVENT_LOG_DATA,
};
const APP_SUMMARY = {
  eventType: 'app_tracking_summary', source: 'ImeLogTracker', timestamp: '2026-12-21T14:11:24.6069363Z', sequence: 1442,
  data: { totalApps: 199, installed: 9, pending: 30 },
};

describe('the event-log time note', () => {
  it('comes with a page that holds event-log entries, and only then', () => {
    expect(withEventLogTimeNote({ count: 1, events: [EVENT_LOG_READ] }).eventLogTimeNote).toContain('local time');
    const plain = { count: 1, events: [APP_SUMMARY] };
    expect(withEventLogTimeNote(plain)).toBe(plain);
  });

  it('also when a projection names single entries without log_name', () => {
    const projected = { ...EVENT_LOG_READ, data: { entry_1: EVENT_LOG_DATA.entry_1 } };
    expect(withEventLogTimeNote({ count: 1, events: [projected] })).toHaveProperty('eventLogTimeNote');
  });

  it('also in a raw row, whose payload is the DataJson string', () => {
    const raw = { PartitionKey: 'p', RowKey: 'r', EventType: 'gather_mdm_enrollment_events', DataJson: JSON.stringify(EVENT_LOG_DATA) };
    expect(withEventLogTimeNote({ count: 1, events: [raw] })).toHaveProperty('eventLogTimeNote');
    const other = { PartitionKey: 'p', RowKey: 'r', EventType: 'app_tracking_summary', DataJson: JSON.stringify(APP_SUMMARY.data) };
    expect(withEventLogTimeNote({ count: 1, events: [other] })).not.toHaveProperty('eventLogTimeNote');
  });

  it('reaches the caller of query_events(mode="timeline")', async () => {
    stubApi([[/\/events/, { success: true, sessionId: SESSION, count: 2, events: [APP_SUMMARY, EVENT_LOG_READ] }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'query_events',
      { mode: 'timeline', sessionId: SESSION, fields: 'eventType,timestamp,data.entry_1' }));

    expect(result.isError).toBeFalsy();
    expect(JSON.parse(resultText(result))).toHaveProperty('eventLogTimeNote');
  });
});

// ── Absent figures stated as null ─────────────────────────────────────────────

describe('a figure the API leaves out is said as null where the notes explain it', () => {
  it('get_session(view="timing") without a breakdown row', async () => {
    stubApi([[/time-attribution/, { success: true }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'get_session', { view: 'timing', sessionId: SESSION }));

    expect(JSON.parse(resultText(result))).toEqual({ breakdown: null });
  });

  it('get_metrics(metric="devices") for a serial number without history', async () => {
    stubApi([[/device-history/, { success: true }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'get_metrics', { metric: 'devices', serialNumber: 'SN-0001', tenantId: 'aaaaaaaa-0000-4000-8000-00000000000a' }));

    expect(JSON.parse(resultText(result))).toEqual({ history: null });
  });

  it('get_platform(view="maintenance") for a task that runs only on request', async () => {
    const task = { group: 'cleanup', description: 'd', anchorHourUtc: 0, acceptsDate: false, consecutiveFailures: 0 };
    stubApi([[/maintenance\/tasks/, {
      runActive: false,
      tasks: [{ ...task, name: 'timer-task', periodHours: 2, nextDueAt: '2026-12-21T18:00:00Z' }, { ...task, name: 'on-request-task' }],
    }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'get_platform', { view: 'maintenance' }));
    const body = JSON.parse(resultText(result)) as { tasks: Array<{ name: string; periodHours: number | null }> };

    expect(body.tasks.map((t) => [t.name, t.periodHours])).toEqual([['timer-task', 2], ['on-request-task', null]]);
  });
});

// ── Metrics without the figures they have no data for ─────────────────────────

const USAGE = {
  sessions: { total: 283, today: 12, last7Days: 283, last30Days: 1204, succeeded: 210, failed: 41, inProgress: 20, incomplete: 12, successRate: 83.7 },
  tenants: { total: 40, active7Days: 40, active30Days: 61 },
  computedAt: '2026-12-21T17:00:00.000Z',
  computeDurationMs: 820,
  fromCache: false,
  windowDays: 7,
} as unknown as PlatformUsageMetrics;

describe('get_metrics(metric="enrollments")', () => {
  it('leaves out the spans past the window and states the window from computedAt', () => {
    const out = shapeUsageMetrics(USAGE) as { sessions: Record<string, number>; tenants: Record<string, number>; window: unknown; omitted: string };

    expect(out.sessions).not.toHaveProperty('last30Days');
    expect(out.tenants).not.toHaveProperty('active30Days');
    expect(out.sessions.last7Days).toBe(283);
    expect(out.window).toEqual({ start: '2026-12-14T17:00:00.000Z', end: '2026-12-21T17:00:00.000Z' });
    expect(out.omitted).toContain('sessions.last30Days, tenants.active30Days');
  });

  it('keeps every span of a 30-day window and has no window without computedAt', () => {
    const out = shapeUsageMetrics({ ...USAGE, windowDays: 30, computedAt: undefined } as unknown as PlatformUsageMetrics);

    expect(out).not.toHaveProperty('omitted');
    expect(out).not.toHaveProperty('window');
    expect((out.sessions as Record<string, number>).last30Days).toBe(1204);
  });
});

describe('get_metrics(metric="agent_efficiency")', () => {
  const version = (agentVersion: string) => ({ agentVersion, sessions: 10 });
  const response = (byVersion: unknown[]) => ({
    windowDays: 7, sessionLimit: 500, sessionsScanned: 20, sessionsWithSnapshots: 20, byVersion,
    overall: { agentVersion: 'all', sessions: 20 }, computedAt: '2026-12-21T17:00:00.000Z', computeDurationMs: 10, fromCache: false,
  }) as unknown as AgentEfficiencyMetricsResponse;

  it('leaves out overall when one version would only repeat it, and keeps it for two', () => {
    expect(shapeAgentEfficiency(response([version('2.0.1520')]))).not.toHaveProperty('overall');
    expect(shapeAgentEfficiency(response([version('2.0.1520'), version('2.0.1500')]))).toHaveProperty('overall');
  });

  it('states its window for one version as for two', () => {
    const window = { start: '2026-12-14T17:00:00.000Z', end: '2026-12-21T17:00:00.000Z' };
    expect(shapeAgentEfficiency(response([version('2.0.1520')]))).toMatchObject({ window });
    expect(shapeAgentEfficiency(response([version('2.0.1520'), version('2.0.1500')]))).toMatchObject({ window });
  });
});

describe('get_metrics(metric="geography")', () => {
  const location = (country: string, over: Partial<LocationMetrics>) => ({
    locationKey: country, country, region: '', city: '', loc: '', sessionCount: 4, succeeded: 3, failed: 1, successRate: 75,
    avgDurationMinutes: 50, medianDurationMinutes: 48, p95DurationMinutes: 70, avgAppCount: 10, minutesPerApp: 5, appLoadScore: 1,
    avgThroughputBytesPerSec: 1000, totalDownloadBytes: 4000, durationVsGlobalPct: 10, throughputVsGlobalPct: -5,
    avgApiLatencyMs: 120, medianApiLatencyMs: 110, apiLatencySessionCount: 4, apiLatencyVsGlobalPct: 3, isOutlier: false,
    doSessionCount: 2, avgDoPercentPeerCaching: 30, totalDoBytesFromPeers: 1200, totalDoBytesFromHttp: 2800,
    totalDoBytesFromLanPeers: 1200, totalDoBytesFromGroupPeers: 0, totalDoBytesFromInternetPeers: 0,
    totalDoBytesFromLinkLocalPeers: 0, ...over,
  }) as LocationMetrics;
  const GLOBAL = { avgDurationMinutes: 45, medianDurationMinutes: 44, avgMinutesPerApp: 4, avgThroughputBytesPerSec: 1100,
    stdDevDurationMinutes: 9, avgApiLatencyMs: 115, medianApiLatencyMs: 105, avgDoPercentPeerCaching: 25, totalDoBytesFromPeers: 1,
    totalDoBytesFromHttp: 1 };

  it('leaves out the success rate and durations of a location whose sessions are still running', () => {
    // The backend's stand-ins: 0 % success and 0 minutes where no session finished.
    const running = location('KE', { sessionCount: 2, succeeded: 0, failed: 0, successRate: 0, avgDurationMinutes: 0,
      medianDurationMinutes: 0, p95DurationMinutes: 0, durationVsGlobalPct: -100 });
    const out = shapeGeography({ locations: [running, location('DE', {})], cloudPcLocations: [], globalAverages: GLOBAL } as unknown as GeographicMetricsResponse);
    const [ke, de] = out.locations as Array<Record<string, unknown>>;

    for (const key of ['successRate', 'avgDurationMinutes', 'medianDurationMinutes', 'p95DurationMinutes', 'durationVsGlobalPct']) {
      expect(ke).not.toHaveProperty(key);
    }
    expect(de).toMatchObject({ successRate: 75, avgDurationMinutes: 50, durationVsGlobalPct: 10 });
  });

  it('keeps a section the API left out absent instead of failing', () => {
    expect(shapeGeography({ success: true, locations: [] } as unknown as GeographicMetricsResponse))
      .toEqual({ success: true, locations: [] });
  });
});

describe('get_metrics(metric="outcomes") without windowDays', () => {
  it('answers without a window instead of failing', () => {
    const out = shapeOutcomes({ success: true, summary: [] } as unknown as MetricsSummaryResponse, Date.parse('2026-12-21T17:00:00Z'));
    expect(out).not.toHaveProperty('window');
    expect(out.tenants).toBe(0);
  });
});

// ── Shared ranks ──────────────────────────────────────────────────────────────

describe('sharedRanks', () => {
  it('gives equal values the rank of the first of them', () => {
    expect(sharedRanks([9, 5, 5, 2], (v) => v)).toEqual([1, 2, 2, 4]);
    expect(sharedRanks([3, 3, 3], (v) => v)).toEqual([1, 1, 1]);
    expect(sharedRanks([], (v: number) => v)).toEqual([]);
  });
});

// ── The opt-out filter of the tenant list ─────────────────────────────────────

describe('get_tenants(view="list") — detectionImprovementOptOut', () => {
  const tenants = [
    { tenantId: '11111111-1111-4111-8111-111111111111', domainName: 'fabrikam.example', detectionImprovementOptOut: true },
    { tenantId: '22222222-2222-4222-8222-222222222222', domainName: 'northwind.example', detectionImprovementOptOut: false },
    // A tenant row without the flag has not opted out.
    { tenantId: '33333333-3333-4333-8333-333333333333', domainName: 'fabrikam-labs.example' },
  ];

  it('keeps only the flagged tenants, or only the others, and combines with query', () => {
    expect(filterTenantList(tenants, { detectionImprovementOptOut: true }).map((t) => t.domainName)).toEqual(['fabrikam.example']);
    expect(filterTenantList(tenants, { detectionImprovementOptOut: false }).map((t) => t.domainName))
      .toEqual(['northwind.example', 'fabrikam-labs.example']);
    expect(filterTenantList(tenants, { detectionImprovementOptOut: false, query: 'fabrikam' }).map((t) => t.domainName))
      .toEqual(['fabrikam-labs.example']);
  });

  it('is declared for the platform roles only: in delegated scope the flag changes no list', () => {
    const declares = (role: (typeof ROLES)[keyof typeof ROLES]) =>
      'detectionImprovementOptOut' in captureTools(role).get_tenants.inputSchema.shape;
    expect(declares(ROLES.globalAdmin)).toBe(true);
    expect(declares(ROLES.globalReader)).toBe(true);
    expect(declares(ROLES.delegated)).toBe(false);
  });

  it('keeps the flag in a narrow projection so the filter can read it', async () => {
    const urls = stubApi([[/\/api\/config\/all/, { tenants }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'get_tenants',
      { view: 'list', detectionImprovementOptOut: true, fields: 'tenantId,domainName' }));

    expect((JSON.parse(resultText(result)) as { tenants: Array<{ tenantId: string }> }).tenants.map((t) => t.tenantId))
      .toEqual([tenants[0].tenantId]);
    expect(decodeURIComponent(urls[0])).toContain('fields=tenantId,domainName,detectionImprovementOptOut');
  });
});
