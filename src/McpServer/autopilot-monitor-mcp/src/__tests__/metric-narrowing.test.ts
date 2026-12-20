/**
 * get_metrics(metric="time") and get_metrics(metric="ime_patterns") narrowed to what the call asks
 * for. Across all tenants both answered above the response cap and had no argument that shrinks
 * the answer. Their size drivers (the daily rows, the matrix of IME version × pattern) now come
 * across all tenants only on request, and one class, version or pattern narrows them. One tenant's
 * time metrics keep their daily rows by default.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import type { CatalogContext } from '../tools/catalog.js';
import { shapeTimeAttribution } from '../tools/admin.js';
import { shapeImePatternHealth } from '../tools/sessions.js';
import type { ImePatternHealthCell, ImePatternHealthResponse, TimeAttributionDailyAggregate, TimeAttributionMetricsResponse } from '../generated/wire-types.generated.js';
import { captureTools, resultText, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };
const MEMBER = { token: 'member', isGlobalAdmin: false };
const TENANT = 'a1b2c3d4-e5f6-4890-abcd-ef1234567890';

function aggregate(enrollmentClass: string, date = '2026-12-01'): TimeAttributionDailyAggregate {
  return {
    date, tenantId: 'global', enrollmentClass, attributionVersion: 1, cleanSessionCount: 3, flaggedExcludedCount: 0,
    missingBreakdownCount: 0, realmJoinSessionCount: 0, realmJoinNotStartedCount: 0, segmentStats: [], topBlockingApps: [],
    computedAt: '2026-12-02T00:00:00Z',
  };
}

const TIME: TimeAttributionMetricsResponse = {
  success: true,
  windowDays: 30,
  classes: [aggregate('user_driven'), aggregate('whiteglove')],
  daily: [aggregate('user_driven', '2026-12-01'), aggregate('user_driven', '2026-12-02'), aggregate('whiteglove', '2026-12-01')],
};

function cell(version: string, patternId: string): ImePatternHealthCell {
  return { version, patternId, sessions: 10, sessionsWithHit: 9, hits: 12, rate: 0.9 };
}

const IME: ImePatternHealthResponse = {
  baselineVersion: '1.90.0.1',
  minBaselineSessions: 20,
  expectedHitRate: 0.5,
  minCandidateSessions: 10,
  catalog: { source: 'github', patternCount: 2 },
  versions: [{ version: '1.90.0.1', sessions: 30 }, { version: '1.91.0.1', sessions: 12 }],
  patterns: [{ patternId: 'IME-A', enabled: true, baselineRate: 0.9, expected: true }, { patternId: 'IME-B', enabled: true, baselineRate: 0.9, expected: true }],
  cells: [cell('1.90.0.1', 'IME-A'), cell('1.90.0.1', 'IME-B'), cell('1.91.0.1', 'IME-A'), cell('1.91.0.1', 'IME-B')],
  alerts: [],
  generatedAt: '2026-12-19T00:00:00Z',
};

interface Sent { url: URL }

function stubFetch(body: unknown): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    sent.push({ url: new URL(String(url)) });
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  return sent;
}

async function call(role: Partial<CatalogContext>, caller: typeof GA, args: Record<string, unknown>): Promise<Record<string, unknown>> {
  const { handler, inputSchema } = captureTools(role).get_metrics;
  const result: ToolCallResult = await runWithCaller(caller, () => handler(inputSchema.parse(args)));
  expect(result.isError, resultText(result)).toBeFalsy();
  return JSON.parse(resultText(result)) as Record<string, unknown>;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('shapeTimeAttribution', () => {
  it('keeps every row when the call asks for the daily rows of all classes', () => {
    const shaped = shapeTimeAttribution(TIME, { includeDaily: true, platformWide: false });

    expect(shaped).toEqual({ success: true, windowDays: 30, classes: TIME.classes, daily: TIME.daily });
  });

  it('omits the daily rows with a note that counts them', () => {
    const shaped = shapeTimeAttribution(TIME, { includeDaily: false, platformWide: false });

    expect(shaped.classes).toEqual(TIME.classes);
    expect(shaped).not.toHaveProperty('daily');
    expect(shaped.dailyNote).toBe('3 daily rows omitted: includeDaily=true returns them.');
  });

  it('names enrollmentClass in the note across all tenants', () => {
    const shaped = shapeTimeAttribution(TIME, { includeDaily: false, platformWide: true });

    expect(shaped.dailyNote).toBe('3 daily rows omitted: includeDaily=true returns them, with one enrollmentClass to stay under the response cap.');
  });

  it('keeps the rows of one class', () => {
    const shaped = shapeTimeAttribution(TIME, { enrollmentClass: 'user_driven', includeDaily: true, platformWide: true });

    expect(shaped.classes).toEqual([aggregate('user_driven')]);
    expect(shaped.daily).toEqual([aggregate('user_driven', '2026-12-01'), aggregate('user_driven', '2026-12-02')]);
    expect(shaped).not.toHaveProperty('enrollmentClassNote');
  });

  it('names the classes with data when the class has no rows', () => {
    const shaped = shapeTimeAttribution(TIME, { enrollmentClass: 'self_deploying', includeDaily: true, platformWide: true });

    expect(shaped.classes).toEqual([]);
    expect(shaped.daily).toEqual([]);
    expect(shaped.enrollmentClassNote).toBe('No rows of enrollmentClass "self_deploying"; classes with data: user_driven, whiteglove.');
  });

  it('reads an answer without rows', () => {
    const shaped = shapeTimeAttribution({ success: true, windowDays: 30 } as TimeAttributionMetricsResponse, { enrollmentClass: 'whiteglove', includeDaily: true, platformWide: false });

    expect(shaped.enrollmentClassNote).toBe('No rows of enrollmentClass "whiteglove"; classes with data: none.');
  });
});

describe('get_metrics(metric="time"): daily rows by scope', () => {
  it('omits them across all tenants unless the call asks for them', async () => {
    const sent = stubFetch(TIME);
    const body = await call(ROLES.globalAdmin, GA, { metric: 'time' });

    expect(sent[0].url.pathname).toBe('/api/global/metrics/time-attribution');
    expect(body).not.toHaveProperty('daily');
    expect(body.dailyNote).toContain('with one enrollmentClass');

    stubFetch(TIME);
    expect((await call(ROLES.globalAdmin, GA, { metric: 'time', includeDaily: true, enrollmentClass: 'whiteglove' })).daily)
      .toEqual([aggregate('whiteglove', '2026-12-01')]);
  });

  it('keeps them for one tenant', async () => {
    const sent = stubFetch(TIME);
    const body = await call(ROLES.globalAdmin, GA, { metric: 'time', tenantId: TENANT });

    expect(sent[0].url.searchParams.get('tenantId')).toBe(TENANT);
    expect(body.daily).toEqual(TIME.daily);
  });

  it('keeps them for a tenant member, who sees one tenant only', async () => {
    const sent = stubFetch(TIME);
    const body = await call(ROLES.tenantAdmin, MEMBER, { metric: 'time' });

    expect(sent[0].url.pathname).toBe('/api/metrics/time-attribution');
    expect(body.daily).toEqual(TIME.daily);
  });

  it('omits them for one tenant on request', async () => {
    stubFetch(TIME);
    const body = await call(ROLES.tenantAdmin, MEMBER, { metric: 'time', includeDaily: false });

    expect(body).not.toHaveProperty('daily');
    expect(body.dailyNote).toBe('3 daily rows omitted: includeDaily=true returns them.');
  });
});

describe('shapeImePatternHealth', () => {
  const { cells: _cells, ...summary } = IME;

  it('omits the matrix without a filter and keeps versions, patterns and alerts', () => {
    expect(shapeImePatternHealth(IME, {})).toEqual({
      ...summary,
      cellsNote: '4 cells (hit rate per IME version and pattern) omitted: pass imeAgentVersion or patternId.',
    });
  });

  it('keeps the cells of one version, one pattern or both', () => {
    expect(shapeImePatternHealth(IME, { imeAgentVersion: '1.91.0.1' }).cells).toEqual([cell('1.91.0.1', 'IME-A'), cell('1.91.0.1', 'IME-B')]);
    expect(shapeImePatternHealth(IME, { patternId: 'IME-B' }).cells).toEqual([cell('1.90.0.1', 'IME-B'), cell('1.91.0.1', 'IME-B')]);
    expect(shapeImePatternHealth(IME, { imeAgentVersion: '1.90.0.1', patternId: 'IME-A' }).cells).toEqual([cell('1.90.0.1', 'IME-A')]);
  });

  it('says where the valid values are when nothing matches', () => {
    const shaped = shapeImePatternHealth(IME, { imeAgentVersion: '9.9.9.9' });

    expect(shaped.cells).toEqual([]);
    expect(shaped.cellsNote).toBe('No cell matches: take the version from versions[] and the patternId from patterns[].');
  });
});

describe('get_metrics(metric="ime_patterns")', () => {
  it('sends no filter to the backend and narrows the answer', async () => {
    const sent = stubFetch(IME);
    const body = await call(ROLES.globalAdmin, GA, { metric: 'ime_patterns', patternId: 'IME-A' });

    expect(sent[0].url.pathname).toBe('/api/metrics/ime-pattern-health');
    expect(sent[0].url.search).toBe('');
    expect(body.cells).toEqual([cell('1.90.0.1', 'IME-A'), cell('1.91.0.1', 'IME-A')]);
  });
});
