/**
 * get_metrics(metric="time") and get_metrics(metric="ime_patterns") narrowed to what the call asks
 * for. Across all tenants both answered above the response cap and had no argument that shrinks
 * the answer. Their size drivers (the daily rows, the matrix of IME version × pattern) now come
 * across all tenants only on request, and one class, version or pattern narrows them. One tenant's
 * time metrics keep their daily rows by default. The time rows come in table form (segments as
 * segmentKey -> values, blocking apps as rows with the column names once): the round trip below
 * rebuilds the wire rows from it, so the form leaves nothing out. An IME filter keeps of its own
 * axis the entry it names and says how many it left out.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import type { CatalogContext } from '../tools/catalog.js';
import { shapeTimeAttribution, TIME_APP_COLUMNS, TIME_SEGMENT_COLUMNS } from '../tools/admin.js';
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

/** A row in the table form of the answer, for a wire row without segments or apps. */
function tabled(row: TimeAttributionDailyAggregate): Record<string, unknown> {
  const { segmentStats: _segments, topBlockingApps: _apps, totalStats: _total, ...rest } = row;
  return { ...rest, segments: {}, topBlockingApps: [] };
}

const COLUMNS = { segmentColumns: TIME_SEGMENT_COLUMNS, appColumns: TIME_APP_COLUMNS };

type AppRow = [string, number, number, number, number, number];

/** The wire rows again, from the table form: what a reader of the answer can know about each row. */
function untabled(shaped: Record<string, unknown>, list: 'classes' | 'daily'): TimeAttributionDailyAggregate[] {
  const appIds = shaped.appIds as Record<string, string>;
  return (shaped[list] as Array<Record<string, unknown>>).map(({ segments, topBlockingApps, total, ...rest }) => ({
    ...(rest as Omit<TimeAttributionDailyAggregate, 'segmentStats' | 'topBlockingApps' | 'totalStats'>),
    ...(total ? { totalStats: { medianSeconds: (total as number[])[0], p75Seconds: (total as number[])[1], p90Seconds: (total as number[])[2] } } : {}),
    segmentStats: Object.entries(segments as Record<string, number[]>).map(([segmentKey, [medianSeconds, p75Seconds, p90Seconds]]) =>
      ({ segmentKey, medianSeconds, p75Seconds, p90Seconds })),
    topBlockingApps: (topBlockingApps as AppRow[]).map(([label, sessionCount, medianSeconds, p75Seconds, medianSavingSeconds, p75SavingSeconds]) => ({
      appId: appIds[label],
      // The label is the name, plus the id when two ids share the name.
      appName: label.endsWith(` [${appIds[label]}]`) ? label.slice(0, -(appIds[label].length + 3)) : label,
      sessionCount, medianSeconds, p75Seconds, medianSavingSeconds, p75SavingSeconds,
    })),
  }));
}

const TIME: TimeAttributionMetricsResponse = {
  success: true,
  windowDays: 30,
  classes: [aggregate('user_driven'), aggregate('whiteglove')],
  daily: [aggregate('user_driven', '2026-12-01'), aggregate('user_driven', '2026-12-02'), aggregate('whiteglove', '2026-12-01')],
};

function cell(version: string, patternId: string, sessions: number, sessionsWithHit: number): ImePatternHealthCell {
  return { version, patternId, sessions, sessionsWithHit, hits: 2 * sessionsWithHit, rate: sessionsWithHit / sessions };
}

// Two versions as the route answers them: IME-A drops on the newer one, IME-B rises, IME-LATE shipped after the
// first sessions of a version were counted, IME-OLD is retired and only the statistics still know it.
const IME: ImePatternHealthResponse = {
  baselineVersion: '1.90.0.1',
  minBaselineSessions: 20,
  expectedHitRate: 0.5,
  minCandidateSessions: 10,
  catalog: { source: 'github', patternCount: 3 },
  versions: [{ version: '1.90.0.1', sessions: 30 }, { version: '1.91.0.1', sessions: 12 }],
  patterns: [
    { patternId: 'IME-A', category: 'always', enabled: true, baselineRate: 29 / 30, expected: true },
    { patternId: 'IME-B', category: 'always', enabled: true, baselineRate: 11 / 30, expected: false },
    { patternId: 'IME-LATE', category: 'currentPhase', enabled: true, baselineRate: 20 / 29, expected: true },
    { patternId: 'IME-OLD', enabled: false, expected: false },
  ],
  cells: [
    cell('1.90.0.1', 'IME-A', 30, 29), cell('1.90.0.1', 'IME-B', 30, 11), cell('1.90.0.1', 'IME-LATE', 29, 20),
    cell('1.91.0.1', 'IME-A', 12, 7), cell('1.91.0.1', 'IME-B', 12, 8), cell('1.91.0.1', 'IME-LATE', 11, 7),
  ],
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

    expect(shaped).toEqual({
      success: true, windowDays: 30, ...COLUMNS, classes: TIME.classes!.map(tabled), daily: TIME.daily!.map(tabled), appIds: {},
    });
  });

  it('omits the daily rows with a note that counts them', () => {
    const shaped = shapeTimeAttribution(TIME, { includeDaily: false, platformWide: false });

    expect(shaped.classes).toEqual(TIME.classes!.map(tabled));
    expect(shaped).not.toHaveProperty('daily');
    expect(shaped.dailyNote).toBe('3 daily rows omitted: includeDaily=true returns them.');
  });

  it('leaves nothing out: the wire rows come back from the table form, apps that share a name included', () => {
    const app = (appId: string, appName: string, sessionCount: number) =>
      ({ appId, appName, sessionCount, medianSeconds: 600 + sessionCount, p75Seconds: 900, medianSavingSeconds: sessionCount, p75SavingSeconds: 0 });
    const withData = (row: TimeAttributionDailyAggregate, apps: TimeAttributionDailyAggregate['topBlockingApps']): TimeAttributionDailyAggregate => ({
      ...row,
      totalStats: { medianSeconds: 4800, p75Seconds: 6000, p90Seconds: 11000 },
      segmentStats: [
        { segmentKey: 'device_prep', medianSeconds: 180, p75Seconds: 380, p90Seconds: 880 },
        { segmentKey: 'esp_apps', medianSeconds: 1770, p75Seconds: 3950, p90Seconds: 8290 },
      ],
      topBlockingApps: apps,
    });
    const office = '11111111-1111-4111-8111-111111111111';
    const officeOther = '22222222-2222-4222-8222-222222222222';
    const portal = '33333333-3333-4333-8333-333333333333';
    const data: TimeAttributionMetricsResponse = {
      success: true,
      windowDays: 30,
      classes: [withData(aggregate('whiteglove', 'rolling30'), [app(office, 'Microsoft Office', 9), app(portal, 'Company Portal', 7)])],
      daily: [
        withData(aggregate('whiteglove', '2026-12-01'), [app(office, 'Microsoft Office', 5)]),
        withData(aggregate('whiteglove', '2026-12-02'), [app(officeOther, 'Microsoft Office', 6), app(portal, 'Company Portal', 5)]),
      ],
    };

    const shaped = shapeTimeAttribution(data, { includeDaily: true, platformWide: true });

    expect(untabled(shaped, 'classes')).toEqual(data.classes);
    expect(untabled(shaped, 'daily')).toEqual(data.daily);
    expect(shaped.appIds).toEqual({
      [`Microsoft Office [${office}]`]: office,
      [`Microsoft Office [${officeOther}]`]: officeOther,
      'Company Portal': portal,
    });
    expect((shaped.daily as Array<{ topBlockingApps: AppRow[] }>)[1].topBlockingApps[1]).toEqual(['Company Portal', 5, 605, 900, 5, 0]);
    expect((shaped.classes as Array<{ segments: unknown }>)[0].segments).toEqual({ device_prep: [180, 380, 880], esp_apps: [1770, 3950, 8290] });
    // The duration is its own figure, never the segments' sum (1,950).
    expect((shaped.classes as Array<{ total: unknown }>)[0].total).toEqual([4800, 6000, 11000]);
    // A row stored before the figure existed names none.
    expect(shapeTimeAttribution(TIME, { includeDaily: false, platformWide: false }).classes).not.toHaveProperty('0.total');
  });

  it('names an app by its name alone when no other id shares it in the answer', () => {
    const only: TimeAttributionMetricsResponse = {
      success: true,
      windowDays: 30,
      classes: [{ ...aggregate('user_driven'), topBlockingApps: [{ appId: 'id-a', appName: 'Teams', sessionCount: 5, medianSeconds: 1, p75Seconds: 2, medianSavingSeconds: 0, p75SavingSeconds: 0 }] }],
      // A daily row the call does not ask for: its apps neither name nor rename anything in the answer.
      daily: [{ ...aggregate('user_driven'), topBlockingApps: [{ appId: 'id-b', appName: 'Teams', sessionCount: 5, medianSeconds: 1, p75Seconds: 2, medianSavingSeconds: 0, p75SavingSeconds: 0 }] }],
    };

    const shaped = shapeTimeAttribution(only, { includeDaily: false, platformWide: false });

    expect(shaped.appIds).toEqual({ Teams: 'id-a' });
    expect((shaped.classes as Array<{ topBlockingApps: AppRow[] }>)[0].topBlockingApps[0][0]).toBe('Teams');
  });

  it('names enrollmentClass in the note across all tenants', () => {
    const shaped = shapeTimeAttribution(TIME, { includeDaily: false, platformWide: true });

    expect(shaped.dailyNote).toBe('3 daily rows omitted: includeDaily=true returns them, with one enrollmentClass to stay under the response cap.');
  });

  it('keeps the rows of one class', () => {
    const shaped = shapeTimeAttribution(TIME, { enrollmentClass: 'user_driven', includeDaily: true, platformWide: true });

    expect(shaped.classes).toEqual([tabled(aggregate('user_driven'))]);
    expect(shaped.daily).toEqual([tabled(aggregate('user_driven', '2026-12-01')), tabled(aggregate('user_driven', '2026-12-02'))]);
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
      .toEqual([tabled(aggregate('whiteglove', '2026-12-01'))]);
  });

  it('keeps them for one tenant', async () => {
    const sent = stubFetch(TIME);
    const body = await call(ROLES.globalAdmin, GA, { metric: 'time', tenantId: TENANT });

    expect(sent[0].url.searchParams.get('tenantId')).toBe(TENANT);
    expect(body.daily).toEqual(TIME.daily!.map(tabled));
  });

  it('keeps them for a tenant member, who sees one tenant only', async () => {
    const sent = stubFetch(TIME);
    const body = await call(ROLES.tenantAdmin, MEMBER, { metric: 'time' });

    expect(sent[0].url.pathname).toBe('/api/metrics/time-attribution');
    expect(body.daily).toEqual(TIME.daily!.map(tabled));
  });

  it('omits them for one tenant on request', async () => {
    stubFetch(TIME);
    const body = await call(ROLES.tenantAdmin, MEMBER, { metric: 'time', includeDaily: false });

    expect(body).not.toHaveProperty('daily');
    expect(body.dailyNote).toBe('3 daily rows omitted: includeDaily=true returns them.');
  });
});

describe('shapeImePatternHealth', () => {
  const { cells: _cells, patterns: _patterns, ...summary } = IME;
  // Rates to four decimals; enabled only where it is false.
  const A = { patternId: 'IME-A', category: 'always', expected: true, baselineRate: 0.9667 };
  const B = { patternId: 'IME-B', category: 'always', expected: false, baselineRate: 0.3667 };
  const LATE = { patternId: 'IME-LATE', category: 'currentPhase', expected: true, baselineRate: 0.6897 };
  const OLD = { patternId: 'IME-OLD', expected: false, enabled: false };

  it('omits the matrix without a filter and keeps versions, patterns and alerts', () => {
    expect(shapeImePatternHealth(IME, {})).toEqual({
      ...summary,
      patterns: [A, B, LATE, OLD],
      cellsNote: '6 cells (hit rate per IME version and pattern) omitted: pass imeAgentVersion or patternId.',
    });
  });

  it('one version: each pattern once, its rate there beside the baseline, the largest drop first', () => {
    const shaped = shapeImePatternHealth(IME, { imeAgentVersion: '1.91.0.1' });

    expect(shaped).not.toHaveProperty('cells');
    expect(shaped.versions).toEqual([IME.versions[1]]);
    expect(shaped.patterns).toEqual([
      { ...A, rate: 0.5833, sessionsWithHit: 7, hits: 14 },
      // Counted in 11 of the version's 12 sessions: only then the row names its own number.
      { ...LATE, rate: 0.6364, sessionsWithHit: 7, hits: 14, sessions: 11 },
      { ...B, rate: 0.6667, sessionsWithHit: 8, hits: 16 },
      OLD, // no count on this version, so nothing to compare
    ]);
    expect(shaped.axesNote).toBe('1 other versions omitted: the call without the filter lists them all.');
  });

  it('one pattern: one cell per version, without the id every cell would repeat', () => {
    const shaped = shapeImePatternHealth(IME, { patternId: 'IME-B' });

    expect(shaped.patterns).toEqual([B]);
    expect(shaped.versions).toEqual(IME.versions);
    expect(shaped.cells).toEqual([
      { version: '1.90.0.1', sessions: 30, sessionsWithHit: 11, hits: 22, rate: 0.3667 },
      { version: '1.91.0.1', sessions: 12, sessionsWithHit: 8, hits: 16, rate: 0.6667 },
    ]);
    expect(shaped.axesNote).toBe('3 other patterns (1 retired) omitted: the call without the filter lists them all.');
  });

  it('both filters: the one pattern of the one version, and what each axis left out', () => {
    const shaped = shapeImePatternHealth(IME, { imeAgentVersion: '1.90.0.1', patternId: 'IME-A' });

    expect(shaped.patterns).toEqual([{ ...A, rate: 0.9667, sessionsWithHit: 29, hits: 58 }]);
    expect(shaped.axesNote).toBe('1 other versions and 3 other patterns (1 retired) omitted: the call without the filter lists them all.');
  });

  it('rounds the baseline rate of an alert like every other rate', () => {
    const alert = { version: '1.91.0.1', patternId: 'IME-A', baselineVersion: '1.90.0.1', baselineRate: 29 / 30, sessions: 12, flaggedAt: '2026-12-19T00:00:00Z' };
    expect(shapeImePatternHealth({ ...IME, alerts: [alert] }, {}).alerts).toEqual([{ ...alert, baselineRate: 0.9667 }]);
  });

  it('says where the valid values are when nothing matches, and keeps both axes whole', () => {
    const shaped = shapeImePatternHealth(IME, { imeAgentVersion: '9.9.9.9' });

    expect(shaped.cells).toEqual([]);
    expect(shaped.cellsNote).toBe('No cell matches: take the version from versions[] and the patternId from patterns[].');
    expect(shaped.versions).toEqual(IME.versions);
    expect(shaped.patterns).toEqual([A, B, LATE, OLD]);
    expect(shaped).not.toHaveProperty('axesNote');
  });
});

describe('get_metrics(metric="ime_patterns")', () => {
  it('sends no filter to the backend and narrows the answer', async () => {
    const sent = stubFetch(IME);
    const body = await call(ROLES.globalAdmin, GA, { metric: 'ime_patterns', patternId: 'IME-A' });

    expect(sent[0].url.pathname).toBe('/api/metrics/ime-pattern-health');
    expect(sent[0].url.search).toBe('');
    expect((body.cells as Array<{ version: string }>).map((c) => c.version)).toEqual(['1.90.0.1', '1.91.0.1']);
  });
});
