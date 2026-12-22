/**
 * Follow-up pages: the nextLink alone is enough, and an empty page does not end a list early.
 *
 * Every operation that takes a continuation fetches its next page from the nextLink alone, with
 * the first page's filters: the table below holds one first page per operation, and a paginated
 * operation without a row fails the coverage test. Two routes name their subject in the path (the
 * session of a timeline, the table of a raw table query); the lists the backend answers whole are
 * sliced by the tool, whose nextLink is the backend path with the filters plus `offset`. The lists
 * whose backend fills a page within a budget per call answer an empty page with a nextLink when the
 * budget ran out before the first match (`partial`); those operations scan on, at most three backend
 * pages per call, instead of answering "nothing". The handlers run for real against a stubbed fetch.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { collectOperations, type CatalogContext } from '../tools/catalog.js';
import { buildFleetOverview } from '../tools/admin.js';
import { TIMELINE_ORDER_DOCS_URL } from '../config.js';
import { captureTools, resultText, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };
const MEMBER = { token: 'member', isGlobalAdmin: false };
const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';
const TENANT = 'a1b2c3d4-e5f6-4890-abcd-ef1234567890';
const OTHER_TENANT = 'b2c3d4e5-f6a7-4890-abcd-ef1234567890';
const MSP = { token: 'msp', isGlobalAdmin: false, delegatedTenantIds: [TENANT] };

/** Answers every request with `answer(url)` and returns the requests as they went out. */
function stubFetch(answer: (url: URL) => unknown): URL[] {
  const sent: URL[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    const u = new URL(String(url));
    sent.push(u);
    const body = answer(u);
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  return sent;
}

/** Runs one tool as the caller (a Global Admin by default) would: the wire schema first, then the registered handler. */
async function call(
  role: Partial<CatalogContext>,
  tool: string,
  args: Record<string, unknown>,
  caller: Parameters<typeof runWithCaller>[0] = GA,
): Promise<ToolCallResult> {
  const { handler, inputSchema } = captureTools(role)[tool];
  return runWithCaller(caller, () => handler(inputSchema.parse(args)));
}

/** The first text block of a result, parsed. */
function bodyOf(result: ToolCallResult): Record<string, unknown> {
  return JSON.parse(resultText(result)) as Record<string, unknown>;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('query_events(mode="timeline"): the nextLink names the session', () => {
  it('fetches the next page from the nextLink alone', async () => {
    const sent = stubFetch(() => ({ success: true, count: 1, events: [{ eventType: 'app_install_failed' }] }));
    const nextLink = `/api/sessions/${SESSION}/events?pageSize=50&continuation=c1&tenantId=${TENANT}`;

    const result = await call(ROLES.globalAdmin, 'query_events', { mode: 'timeline', continuation: nextLink });

    expect(result.isError, resultText(result)).toBeFalsy();
    expect(sent).toHaveLength(1);
    expect(sent[0].pathname).toBe(`/api/sessions/${SESSION}/events`);
    expect(sent[0].searchParams.get('continuation')).toBe('c1');
    expect(sent[0].searchParams.get('tenantId')).toBe(TENANT);
  });

  it.each([
    ['no continuation', {}],
    ['an opaque token', { continuation: 'c1' }],
    ['the nextLink of another route', { continuation: '/api/global/raw/sessions?pageSize=50&continuation=c1' }],
    ['a path step that is no session id', { continuation: '/api/sessions/not-a-session/events?continuation=c1' }],
    ['a path of more than one step', { continuation: `/api/sessions/${SESSION}/x/events?continuation=c1` }],
  ])('refuses %s without sessionId before any backend call', async (_, args) => {
    const sent = stubFetch(() => ({ success: true }));

    const result = await call(ROLES.globalAdmin, 'query_events', { mode: 'timeline', ...args });

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain('sessionId is required unless continuation is the nextLink of a previous timeline page.');
    expect(sent).toHaveLength(0);
  });

  // The backend pages in device-time order and sorts each page by sequence: across pages, a row
  // read back from a log later can sit far from its neighbours in the portal's recording order.
  it('says on its first page how the pages are ordered and where the docs explain time steps', async () => {
    stubFetch(() => ({ success: true, count: 1, events: [{ sequence: 1 }], nextLink: `/api/sessions/${SESSION}/events?continuation=c2` }));

    const result = await call(ROLES.globalAdmin, 'query_events', { mode: 'timeline', sessionId: SESSION });

    const notes = result.content.map((block) => block.text).find((text) => text.startsWith('Notes: '));
    expect(notes).toContain('Pages follow the device time; each page is sorted by sequence');
    expect(notes).toContain(`${TIMELINE_ORDER_DOCS_URL}.`);
  });
});

describe('query_table: the nextLink names the table', () => {
  it('fetches the next page from the nextLink alone, with the projection it echoes', async () => {
    const sent = stubFetch(() => ({ table: 'SessionsIndex', count: 1, entities: [{ PartitionKey: 'p', RowKey: 'r' }] }));

    const result = await call(ROLES.globalAdmin, 'query_table',
      { continuation: '/api/global/raw/tables/SessionsIndex?pageSize=100&continuation=tok456&fields=Status' });

    expect(result.isError, resultText(result)).toBeFalsy();
    expect(sent).toHaveLength(1);
    expect(sent[0].pathname).toBe('/api/global/raw/tables/SessionsIndex');
    expect(sent[0].searchParams.get('continuation')).toBe('tok456');
    expect(sent[0].searchParams.get('fields')).toBe('Status');
  });

  it('refuses an opaque token without tableName before any backend call', async () => {
    const sent = stubFetch(() => ({ success: true }));

    const result = await call(ROLES.globalAdmin, 'query_table', { continuation: 'tok456' });

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain('continuation need a tableName');
    expect(sent).toHaveLength(0);
  });
});

describe('lists that can answer an empty page with a nextLink scan on past it', () => {
  const cases = [
    { name: 'find_sessions(by="filters", format="raw")', tool: 'find_sessions', args: { by: 'filters', format: 'raw' }, path: '/api/global/raw/sessions', rows: 'sessions' },
    { name: 'find_sessions(by="cve")', tool: 'find_sessions', args: { by: 'cve', cveId: 'CVE-2026-0001' }, path: '/api/global/search/sessions-by-cve', rows: 'sessions' },
    { name: 'get_metrics(metric="fleet")', tool: 'get_metrics', args: { metric: 'fleet' }, path: '/api/global/sessions', rows: 'sessions' },
    { name: 'get_platform(view="annotations")', tool: 'get_platform', args: { view: 'annotations' }, path: '/api/global/session-annotations', rows: 'annotations' },
  ];

  it.each(cases)('$name follows the nextLink of an empty page', async ({ tool, args, path, rows }) => {
    const sent = stubFetch((url) => {
      if (url.pathname !== path) return { success: true, stats: {} };
      return url.searchParams.get('continuation') === 'c2'
        ? { success: true, count: 1, [rows]: [{ sessionId: SESSION }] }
        : { success: true, count: 0, [rows]: [], nextLink: `${path}?pageSize=25&continuation=c2` };
    });

    const result = await call(ROLES.globalAdmin, tool, args);

    expect(result.isError, resultText(result)).toBeFalsy();
    const listPages = sent.filter((url) => url.pathname === path);
    expect(listPages).toHaveLength(2);
    expect(listPages[1].searchParams.get('continuation')).toBe('c2');
    const body = JSON.parse(resultText(result)) as Record<string, unknown>;
    expect(body[rows]).toMatchObject([{ sessionId: SESSION }]);
    expect(body.scannedPages).toBe(2);
  });

  // Three backend pages per tool call whatever the page size: a budget that grew as the page shrank
  // spent up to 40 backend calls of the caller's rate limit on one tool call.
  it.each([10, 50, 200])('get_metrics(metric="fleet") at pageSize %i says the scan stopped early after three backend pages', async (pageSize) => {
    let page = 0;
    const sent = stubFetch((url) => url.pathname === '/api/global/sessions'
      ? { success: true, count: 0, sessions: [], partial: true, nextLink: `/api/global/sessions?days=7&pageSize=${pageSize}&continuation=c${++page + 1}` }
      : { success: true, stats: {} });

    const result = await call(ROLES.globalAdmin, 'get_metrics', { metric: 'fleet', pageSize });

    expect(result.isError, resultText(result)).toBeFalsy();
    expect(sent.filter((url) => url.pathname === '/api/global/sessions')).toHaveLength(3);
    const body = JSON.parse(resultText(result)) as Record<string, unknown>;
    expect(body.sessions).toEqual([]);
    expect(body.moreToScan).toBe(true);
    expect(body.recallNote).toContain('more rows remain unscanned');
    expect(body.nextLink).toContain('continuation=c4');
    expect(body.scannedPages).toBe(3);
  });

  // The backend marks a page that ended on its budget with partial=true; the first page of every
  // operation whose backend fills that way says what the flag, count 0 and moreToScan mean.
  it.each([
    { name: 'find_sessions(by="filters")', tool: 'find_sessions', args: { by: 'filters' } },
    { name: 'find_sessions(by="event")', tool: 'find_sessions', args: { by: 'event', eventType: 'app_install_failed' } },
    { name: 'find_sessions(by="cve")', tool: 'find_sessions', args: { by: 'cve', cveId: 'CVE-2026-0001' } },
    { name: 'query_events(mode="timeline")', tool: 'query_events', args: { mode: 'timeline', sessionId: SESSION, severity: 'Error' } },
    { name: 'get_platform(view="annotations")', tool: 'get_platform', args: { view: 'annotations' } },
  ])('$name explains a partial page in the notes of its first page', async ({ tool, args }) => {
    stubFetch(() => ({ success: true, count: 1, partial: true, sessions: [{ sessionId: SESSION }], events: [{ sequence: 1 }], annotations: [{ sessionId: SESSION }], nextLink: '/x' }));

    const result = await call(ROLES.globalAdmin, tool, args);

    expect(result.isError, resultText(result)).toBeFalsy();
    const notes = result.content.map((block) => block.text).find((text) => text.startsWith('Notes: '));
    expect(notes).toContain('partial=true: nothing is missing up to its nextLink');
    expect(notes).toContain('count 0 without nextLink means no matches');
  });

  it('get_metrics(metric="fleet") says why a page is smaller than asked', () => {
    const overview = buildFleetOverview(
      { success: true, count: 0, sessions: [], scannedPages: 1, retriedWithPageSize: 25, retryNote: 'The first attempt timed out.' },
      undefined, 7, undefined);

    expect(overview).toMatchObject({ scannedPages: 1, retriedWithPageSize: 25, retryNote: 'The first attempt timed out.' });
    expect(overview).not.toHaveProperty('moreToScan');
  });
});

/** Lists the backend answers whole: the tool slices them, so the stub serves every row at once. */
const SLICED_PATHS = new Set(['/api/global/metrics/geographic/sessions', '/api/metrics/geographic/sessions', '/api/vulnerability/software-inventory']);
/** Paging parameters, which differ between the pages of one list by design. */
const PAGING_PARAMS = new Set(['continuation', 'offset', 'pageSize', 'skip', 'take']);

/**
 * A backend for any list. A paged list answers page 1 with a nextLink that echoes the request's
 * filters, as the real backend does, and page 2 (continuation=c2) without one; a list answered
 * whole serves every row; the unmatched-software list pages by skip/take.
 */
function listBackend(url: URL): unknown {
  const rows = [1, 2, 3].map((n) => ({ n, sessionId: SESSION, tenantId: TENANT, status: 'pending' }));
  if (url.pathname === '/api/vulnerability/unmatched-software') {
    const skip = Number(url.searchParams.get('skip'));
    return { success: true, total: rows.length, software: rows.slice(skip, skip + Number(url.searchParams.get('take'))) };
  }
  if (url.pathname === '/api/global/apps/sessions') {
    const offset = Number(url.searchParams.get('offset'));
    return { success: true, total: rows.length, items: rows.slice(offset, offset + Number(url.searchParams.get('limit'))) };
  }
  if (SLICED_PATHS.has(url.pathname)) return { success: true, totalCount: rows.length, total: rows.length, sessions: rows, inventory: rows };
  if (url.pathname === '/api/global/metrics/tenant-activity') {
    return { windowDays: 30, totals: {}, daily: [], tenants: rows.map((r) => ({ ...r, stage: 'active', enrollments: 10 - r.n })) };
  }
  const page = { success: true, count: rows.length, sessions: rows, events: rows, entities: rows, tenants: rows, submissions: rows, annotations: rows, items: rows, stats: {} };
  if (url.searchParams.get('continuation') === 'c2') return page;
  const echo = new URLSearchParams(url.searchParams);
  echo.set('continuation', 'c2');
  return { ...page, nextLink: `${url.pathname}?${echo.toString()}` };
}

/** The filters of a backend request: every parameter but the paging ones. */
function filtersOf(url: URL): Array<[string, string]> {
  return [...url.searchParams].filter(([name]) => !PAGING_PARAMS.has(name));
}

/** One first page per operation that takes a continuation, and the backend list it pages. */
const PAGED_LISTS: Array<{ op: string; tool: string; args: Record<string, unknown>; path: string }> = [
  { op: 'find_sessions.filters', tool: 'find_sessions', args: { by: 'filters', status: 'Failed', geoCountry: 'DE' }, path: '/api/global/search/sessions' },
  { op: 'find_sessions.event', tool: 'find_sessions', args: { by: 'event', eventType: 'app_install_failed', tenantId: TENANT }, path: '/api/global/search/sessions-by-event' },
  { op: 'find_sessions.location', tool: 'find_sessions', args: { by: 'location', country: 'DE', city: 'Falkenstein', days: 7, pageSize: 1 }, path: '/api/global/metrics/geographic/sessions' },
  { op: 'find_sessions.app', tool: 'find_sessions', args: { by: 'app', appName: 'Contoso VPN', status: 'Failed', days: 7, pageSize: 1 }, path: '/api/global/apps/sessions' },
  { op: 'find_sessions.cve', tool: 'find_sessions', args: { by: 'cve', cveId: 'cve-2026-0001', minCvssScore: 7 }, path: '/api/global/search/sessions-by-cve' },
  { op: 'query_events.timeline', tool: 'query_events', args: { mode: 'timeline', sessionId: SESSION, eventType: 'app_install_failed' }, path: `/api/sessions/${SESSION}/events` },
  { op: 'query_events.raw', tool: 'query_events', args: { mode: 'raw', eventType: 'app_install_failed', days: 7 }, path: '/api/global/raw/events' },
  { op: 'get_metrics.geography', tool: 'get_metrics', args: { metric: 'geography', groupBy: 'city', days: 7 }, path: '/api/global/metrics/geographic' },
  { op: 'get_metrics.fleet', tool: 'get_metrics', args: { metric: 'fleet', days: 30 }, path: '/api/global/sessions' },
  { op: 'get_metrics.software', tool: 'get_metrics', args: { metric: 'software', tenantId: TENANT, pageSize: 1 }, path: '/api/vulnerability/software-inventory' },
  { op: 'get_metrics.software', tool: 'get_metrics', args: { metric: 'software', scope: 'unmatched', pageSize: 1 }, path: '/api/vulnerability/unmatched-software' },
  { op: 'get_metrics.tenant_activity', tool: 'get_metrics', args: { metric: 'tenant_activity', view: 'ranking', days: 30, pageSize: 1 }, path: '/api/global/metrics/tenant-activity' },
  { op: 'get_tenants.list', tool: 'get_tenants', args: { view: 'list', fields: 'tenantId,domainName' }, path: '/api/config/all' },
  { op: 'query_logs.audit', tool: 'query_logs', args: { source: 'audit', action: 'config_updated', days: 7 }, path: '/api/global/audit/logs' },
  { op: 'query_logs.ops', tool: 'query_logs', args: { source: 'ops', category: 'Maintenance', days: 7 }, path: '/api/global/ops-events' },
  { op: 'get_platform.session_reports', tool: 'get_platform', args: { view: 'session_reports', tenantId: TENANT }, path: '/api/global/session-reports' },
  { op: 'get_platform.rule_submissions', tool: 'get_platform', args: { view: 'rule_submissions', status: 'pending' }, path: '/api/global/rule-submissions' },
  { op: 'get_platform.annotations', tool: 'get_platform', args: { view: 'annotations', ruleId: 'ANALYZE-ESP-001', days: 7 }, path: '/api/global/session-annotations' },
  { op: 'query_table', tool: 'query_table', args: { tableName: 'Sessions', filter: "Status eq 'Failed'" }, path: '/api/global/raw/tables/Sessions' },
];

/** The argument that picks the operation, per tool (query_table has none). */
const DISCRIMINATORS = new Set(['by', 'mode', 'metric', 'view', 'source']);

describe('every operation that takes a continuation pages with the nextLink alone', () => {
  it('has a first page in the table for every such operation of every role', () => {
    const paginated = new Set<string>();
    for (const role of Object.values(ROLES)) {
      const reg = collectOperations(role);
      for (const tool of reg.toolNames()) {
        for (const [key, op] of reg.operations(tool)) {
          if ('continuation' in op.input) paginated.add(key ? `${tool}.${key}` : tool);
        }
      }
    }
    expect([...new Set(PAGED_LISTS.map((l) => l.op))].sort()).toEqual([...paginated].sort());
  });

  it.each(PAGED_LISTS)('$op ($path)', async ({ tool, args, path }) => {
    const sent = stubFetch(listBackend);
    const first = await call(ROLES.globalAdmin, tool, args);
    expect(first.isError, resultText(first)).toBeFalsy();
    const nextLink = bodyOf(first).nextLink;
    expect(typeof nextLink === 'string' && nextLink.startsWith('/api/'), `nextLink: ${String(nextLink)}`).toBe(true);
    const firstRequest = sent.find((url) => url.pathname === path)!;
    sent.length = 0;

    const discriminator = Object.keys(args).find((name) => DISCRIMINATORS.has(name));
    const second = await call(ROLES.globalAdmin, tool, { ...(discriminator ? { [discriminator]: args[discriminator] } : {}), continuation: nextLink });

    expect(second.isError, resultText(second)).toBeFalsy();
    const followUps = sent.filter((url) => url.pathname === path);
    expect(followUps).toHaveLength(1);
    // The follow-up asks for the same filters, wherever the nextLink carried them...
    expect(filtersOf(followUps[0])).toEqual(filtersOf(firstRequest));
    // ...and moves on: the backend cursor, or the tool's own offset.
    const moved = followUps[0].searchParams.get('continuation') === 'c2' || Number(bodyOf(second).offset) > 0;
    expect(moved).toBe(true);
  });
});

describe('a first page without its subject is refused before any backend call', () => {
  it.each([
    ['find_sessions(by="app")', { by: 'app' }, 'appName is required unless continuation is the nextLink of a previous by="app" page.'],
    ['find_sessions(by="cve")', { by: 'cve' }, 'cveId is required unless continuation is the nextLink of a previous by="cve" page.'],
    ['find_sessions(by="event")', { by: 'event', continuation: 'c2' }, 'eventType is required unless continuation is the nextLink of a previous by="event" page.'],
  ])('%s', async (_, args, message) => {
    const sent = stubFetch(listBackend);

    const result = await call(ROLES.globalAdmin, 'find_sessions', args);

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain(message);
    expect(sent).toHaveLength(0);
  });
});

describe('lists the tool slices', () => {
  it.each([
    ['find_sessions', { by: 'location', country: 'DE', continuation: 'geo-offset:50' }],
    ['get_metrics', { metric: 'software', tenantId: TENANT, continuation: 'inv-offset:100' }],
    ['get_metrics', { metric: 'software', scope: 'unmatched', continuation: 'unmatched-offset:50' }],
  ])('%s refuses a bare position instead of its nextLink before any backend call', async (tool, args) => {
    const sent = stubFetch(listBackend);

    const result = await call(ROLES.globalAdmin, tool, args);

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain('continuation is not the nextLink of a previous page of this list');
    expect(sent).toHaveLength(0);
  });

  it('a tenant user pages a location on the tenant route', async () => {
    const sent = stubFetch(listBackend);

    const first = await call(ROLES.tenantAdmin, 'find_sessions', { by: 'location', country: 'DE', pageSize: 2 }, MEMBER);
    const nextLink = bodyOf(first).nextLink as string;
    const second = await call(ROLES.tenantAdmin, 'find_sessions', { by: 'location', continuation: nextLink }, MEMBER);

    expect(nextLink).toBe('/api/metrics/geographic/sessions?days=30&country=DE&offset=2&pageSize=2');
    expect(second.isError, resultText(second)).toBeFalsy();
    expect(bodyOf(second)).toMatchObject({ offset: 2, count: 1, nextLink: null });
    expect(sent.map((url) => `${url.pathname}${url.search}`)).toEqual([
      '/api/metrics/geographic/sessions?days=30&country=DE',
      '/api/metrics/geographic/sessions?days=30&country=DE',
    ]);
  });

  it('a delegated caller pages with the tenant its nextLink carries, and only a managed one', async () => {
    stubFetch(listBackend);

    const first = await call(ROLES.delegated, 'find_sessions', { by: 'location', country: 'DE', tenantId: TENANT, pageSize: 2 }, MSP);
    const nextLink = bodyOf(first).nextLink as string;
    const second = await call(ROLES.delegated, 'find_sessions', { by: 'location', continuation: nextLink }, MSP);
    const forged = await call(ROLES.delegated, 'find_sessions', { by: 'location', continuation: nextLink.replace(TENANT, OTHER_TENANT) }, MSP);

    expect(nextLink).toContain(`tenantId=${TENANT}`);
    expect(second.isError, resultText(second)).toBeFalsy();
    expect(forged.isError).toBe(true);
    expect(resultText(forged)).toContain('Not authorized');
  });
});

describe('a follow-up page keeps what the tool decided on the first page', () => {
  it('get_platform(view="rule_submissions", status="published") keeps its filter', async () => {
    const sent = stubFetch((url) => ({
      success: true,
      count: 2,
      submissions: [{ submissionId: 'a', status: 'published' }, { submissionId: 'b', status: 'approved' }],
      ...(url.searchParams.get('continuation') === 'c2' ? {} : { nextLink: '/api/global/rule-submissions?pageSize=50&continuation=c2&status=approved' }),
    }));

    const first = await call(ROLES.globalAdmin, 'get_platform', { view: 'rule_submissions', status: 'published' });
    const nextLink = bodyOf(first).nextLink as string;
    const second = await call(ROLES.globalAdmin, 'get_platform', { view: 'rule_submissions', continuation: nextLink });

    expect(nextLink).toBe('/api/global/rule-submissions?pageSize=50&continuation=c2&status=published');
    expect(second.isError, resultText(second)).toBeFalsy();
    // The backend reads the stored status its continuation token is bound to.
    expect(sent.map((url) => url.searchParams.get('status'))).toEqual(['approved', 'approved']);
    expect(bodyOf(second).submissions).toEqual([{ submissionId: 'a', status: 'published' }]);
  });

  it('get_metrics(metric="fleet") reports the window of its nextLink', async () => {
    stubFetch(listBackend);

    const result = await call(ROLES.globalAdmin, 'get_metrics', { metric: 'fleet', continuation: '/api/global/sessions?pageSize=25&continuation=c2&days=30' });

    expect(result.isError, resultText(result)).toBeFalsy();
    expect(bodyOf(result).days).toBe(30);
  });
});
