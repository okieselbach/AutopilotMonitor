/**
 * Follow-up pages: the nextLink alone is enough, and an empty page does not end a list early.
 *
 * Two routes name their subject in the path (the session of a timeline, the table of a raw table
 * query), so a follow-up call that sends only the nextLink needs no repeat of the first page's
 * argument. The lists whose backend removes rows after it cuts the page (tenants that opted out of
 * detection improvement) can answer with an empty page that still has a nextLink; those operations
 * scan on instead of answering "nothing". The handlers run for real against a stubbed fetch.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import type { CatalogContext } from '../tools/catalog.js';
import { buildFleetOverview } from '../tools/admin.js';
import { captureTools, resultText, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };
const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';
const TENANT = 'a1b2c3d4-e5f6-4890-abcd-ef1234567890';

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

/** Runs one tool as a Global Admin would: the wire schema first, then the registered handler. */
async function call(role: Partial<CatalogContext>, tool: string, args: Record<string, unknown>): Promise<ToolCallResult> {
  const { handler, inputSchema } = captureTools(role)[tool];
  return runWithCaller(GA, () => handler(inputSchema.parse(args)));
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

describe('lists that lose rows after the page is cut scan on past an empty page', () => {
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
    expect(body[rows]).toEqual([{ sessionId: SESSION }]);
    expect(body.scannedPages).toBe(2);
  });

  it('get_metrics(metric="fleet") says the scan stopped early instead of showing an empty fleet', async () => {
    stubFetch((url) => url.pathname === '/api/global/sessions'
      ? { success: true, count: 0, sessions: [], nextLink: '/api/global/sessions?days=7&pageSize=200&continuation=c2' }
      : { success: true, stats: {} });

    const result = await call(ROLES.globalAdmin, 'get_metrics', { metric: 'fleet', pageSize: 200 });

    expect(result.isError, resultText(result)).toBeFalsy();
    const body = JSON.parse(resultText(result)) as Record<string, unknown>;
    expect(body.sessions).toEqual([]);
    expect(body.moreToScan).toBe(true);
    expect(body.recallNote).toContain('more rows remain unscanned');
    expect(body.nextLink).toContain('continuation=c2');
    expect(body.scannedPages).toBe(10);
  });

  it('get_metrics(metric="fleet") says why a page is smaller than asked', () => {
    const overview = buildFleetOverview(
      { success: true, count: 0, sessions: [], scannedPages: 1, retriedWithPageSize: 25, retryNote: 'The first attempt timed out.' },
      undefined, 7, undefined);

    expect(overview).toMatchObject({ scannedPages: 1, retriedWithPageSize: 25, retryNote: 'The first attempt timed out.' });
    expect(overview).not.toHaveProperty('moreToScan');
  });
});
