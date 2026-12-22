/**
 * The session lists lower a pageSize that their rows cannot fit under the response cap before the
 * call, instead of fetching the page and refusing it: a request without fields= (or with the lean
 * default its nextLink carries) has a size estimate per row, and a page that continues says what it
 * was lowered to. A projection the caller names keeps its pageSize; the overflow refusal stays its
 * guard.
 *
 * The handlers run for real against a stubbed fetch; the assertions read the request that went out.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { capPageSize } from '../tools/shared.js';
import { LEAN_CVE_FIELDS, LEAN_SESSION_FIELDS, rowCharsOf } from '../tools/session-fields.js';
import { captureTools, resultText, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };

/** Answers every request with `answer(url, n)` (n counts from 1) and returns the requests as they went out. */
function stubFetch(answer: (url: URL, n: number) => unknown): URL[] {
  const sent: URL[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    const u = new URL(String(url));
    sent.push(u);
    const body = answer(u, sent.length);
    if (body instanceof Error) throw body;
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  return sent;
}

const ONE_ROW = { success: true, count: 1, sessions: [{ sessionId: 's1' }] };

/** ONE_ROW on a page that continues: its nextLink echoes the pageSize that went out. */
function withNext(url: URL): Record<string, unknown> {
  return { ...ONE_ROW, nextLink: `${url.pathname}?pageSize=${url.searchParams.get('pageSize')}&continuation=c2` };
}

async function call(tool: string, args: Record<string, unknown>): Promise<ToolCallResult> {
  const { handler, inputSchema } = captureTools(ROLES.globalAdmin)[tool];
  return runWithCaller(GA, () => handler(inputSchema.parse(args)));
}

function bodyOf(result: ToolCallResult): Record<string, unknown> {
  expect(result.isError, resultText(result)).toBeFalsy();
  return JSON.parse(resultText(result)) as Record<string, unknown>;
}

/** The pageSize of the one list request that went out to `path`. */
function sentPageSize(sent: URL[], path: string): string | null {
  const list = sent.filter((url) => url.pathname === path);
  expect(list).toHaveLength(1);
  return list[0].searchParams.get('pageSize');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('capPageSize', () => {
  it('lowers a pageSize above what fits, with the headroom of the overflow advice', () => {
    // 300,000 × 0.9 / 1,900 = 142.1 → 142 rows.
    const out = capPageSize('/api/x?pageSize=1000&continuation=c', 1_900, 300_000);
    expect(out.path).toBe('/api/x?pageSize=142&continuation=c');
    expect(out.pageSize).toBe(142);
    expect(out.mark).toEqual({ cappedPageSize: 142, capNote: expect.stringContaining('pageSize 1000 was lowered to 142') });
    expect(out.mark?.capNote).toContain('nextLink continues at 142');
  });

  it('keeps a pageSize that fits, up to the last row that does', () => {
    expect(capPageSize('/api/x?pageSize=142', 1_900, 300_000)).toEqual({ path: '/api/x?pageSize=142' });
    expect(capPageSize('/api/x?pageSize=143', 1_900, 300_000).pageSize).toBe(142);
  });

  it('keeps the path without an estimate or without a pageSize', () => {
    expect(capPageSize('/api/x?pageSize=1000', undefined, 300_000)).toEqual({ path: '/api/x?pageSize=1000' });
    expect(capPageSize('/api/x?continuation=c', 1_900, 300_000)).toEqual({ path: '/api/x?continuation=c' });
  });
});

describe('rowCharsOf', () => {
  const lean = { keys: LEAN_SESSION_FIELDS, chars: 600 };
  it('estimates the full rows without fields=, the lean default by its list, nothing for a chosen projection', () => {
    expect(rowCharsOf('/api/x?pageSize=10', 1_900, lean)).toBe(1_900);
    expect(rowCharsOf(`/api/x?fields=${encodeURIComponent(LEAN_SESSION_FIELDS.join(','))}`, 1_900, lean)).toBe(600);
    expect(rowCharsOf('/api/x?fields=sessionId%2Cstatus', 1_900, lean)).toBeUndefined();
    expect(rowCharsOf(`/api/x?fields=${encodeURIComponent(LEAN_SESSION_FIELDS.join(','))}`, 1_900)).toBeUndefined();
  });

  it('counts the lean rows with a bounded column as lean, but no other key beside them', () => {
    const path = (...keys: string[]) => `/api/x?fields=${encodeURIComponent([...LEAN_SESSION_FIELDS, ...keys].join(','))}`;
    expect(rowCharsOf(path('rebootCount', 'osBuild'), 1_900, lean)).toBe(600);
    expect(rowCharsOf(path('connectionType'), 1_900, lean)).toBeUndefined();
    expect(rowCharsOf('/api/x?fields=rebootCount', 1_900, lean)).toBeUndefined();
  });
});

describe('a session list without fields= takes the pageSize that fits', () => {
  it.each([
    { name: 'find_sessions(by="filters"), lean rows', tool: 'find_sessions', args: { by: 'filters' }, path: '/api/global/search/sessions', fits: 450 },
    { name: 'find_sessions(by="filters"), lean rows plus a bounded column', tool: 'find_sessions', args: { by: 'filters', rebootCountMin: 5 }, path: '/api/global/search/sessions', fits: 450 },
    { name: 'find_sessions(by="filters"), fields="all"', tool: 'find_sessions', args: { by: 'filters', fields: 'all' }, path: '/api/global/search/sessions', fits: 142 },
    { name: 'find_sessions(by="filters", format="raw")', tool: 'find_sessions', args: { by: 'filters', format: 'raw' }, path: '/api/global/raw/sessions', fits: 142 },
    { name: 'find_sessions(by="event"), lean rows', tool: 'find_sessions', args: { by: 'event', eventType: 'app_install_failed' }, path: '/api/global/search/sessions-by-event', fits: 300 },
    { name: 'find_sessions(by="event"), fields="all"', tool: 'find_sessions', args: { by: 'event', eventType: 'app_install_failed', fields: 'all' }, path: '/api/global/search/sessions-by-event', fits: 94 },
    { name: 'find_sessions(by="cve"), lean rows', tool: 'find_sessions', args: { by: 'cve', cveId: 'CVE-2025-0411' }, path: '/api/global/search/sessions-by-cve', fits: 225 },
    { name: 'find_sessions(by="cve"), fields="all"', tool: 'find_sessions', args: { by: 'cve', cveId: 'CVE-2025-0411', fields: 'all' }, path: '/api/global/search/sessions-by-cve', fits: 85 },
  ])('$name at pageSize 1000 asks for $fits rows and says so', async ({ tool, args, path, fits }) => {
    const sent = stubFetch(withNext);

    const body = bodyOf(await call(tool, { ...args, pageSize: 1000 }));

    expect(sentPageSize(sent, path)).toBe(String(fits));
    expect(body.cappedPageSize).toBe(fits);
    expect(body.capNote).toContain(`pageSize 1000 was lowered to ${fits}`);
    expect(body.capNote).toContain('a fields= projection with fewer keys takes larger pages');
  });

  it('get_metrics(metric="fleet") takes its largest page of 200 as asked: its rows are lean', async () => {
    const sent = stubFetch((url) => (url.pathname === '/api/global/sessions' ? withNext(url) : { success: true, stats: {} }));

    const body = bodyOf(await call('get_metrics', { metric: 'fleet', pageSize: 200 }));

    expect(sentPageSize(sent, '/api/global/sessions')).toBe('200');
    expect(body).not.toHaveProperty('cappedPageSize');
  });

  it('a list without a fields= argument is not told to use one', () => {
    const { mark } = capPageSize('/api/x?pageSize=1000', 1_900, 300_000, false);
    expect(mark?.capNote).toMatch(/nextLink continues at 142\.$/);
    expect(mark?.capNote).not.toContain('fields=');
  });

  it.each([
    { name: 'find_sessions(by="filters") with fields=', args: { by: 'filters', fields: 'sessionId,status' }, path: '/api/global/search/sessions' },
    { name: 'find_sessions(by="filters", format="raw") with fields=', args: { by: 'filters', format: 'raw', fields: 'SessionId,Status' }, path: '/api/global/raw/sessions' },
    { name: 'find_sessions(by="event") with fields=', args: { by: 'event', eventType: 'app_install_failed', fields: 'sessionId' }, path: '/api/global/search/sessions-by-event' },
    { name: 'find_sessions(by="cve") with fields=', args: { by: 'cve', cveId: 'CVE-2025-0411', fields: 'sessionId,cve' }, path: '/api/global/search/sessions-by-cve' },
  ])('$name keeps pageSize 1000', async ({ args, path }) => {
    const sent = stubFetch(() => ONE_ROW);

    const body = bodyOf(await call('find_sessions', { ...args, pageSize: 1000 }));

    expect(sentPageSize(sent, path)).toBe('1000');
    expect(body).not.toHaveProperty('cappedPageSize');
  });

  it('a follow-up page with the lean projection its nextLink carries is lowered too', async () => {
    const sent = stubFetch(withNext);
    const fields = encodeURIComponent(LEAN_CVE_FIELDS.join(','));
    const nextLink = `/api/global/search/sessions-by-cve?cveId=CVE-2025-0411&pageSize=50&continuation=c2&fields=${fields}`;

    const body = bodyOf(await call('find_sessions', { by: 'cve', continuation: nextLink, pageSize: 1000 }));

    const [request] = sent;
    expect(request.searchParams.get('pageSize')).toBe('225');
    expect(request.searchParams.get('continuation')).toBe('c2');
    expect(request.searchParams.get('fields')).toBe(LEAN_CVE_FIELDS.join(','));
    expect(body.cappedPageSize).toBe(225);
  });

  it('a timeout is retried at half the lowered size, not at half the asked one', async () => {
    const timeout = new DOMException('The operation was aborted due to timeout', 'TimeoutError');
    const sent = stubFetch((url, n) => (n === 1 ? timeout : withNext(url)));

    const body = bodyOf(await call('find_sessions', { by: 'filters', pageSize: 1000 }));

    expect(sent.map((url) => url.searchParams.get('pageSize'))).toEqual(['450', '225']);
    expect(body).toMatchObject({ cappedPageSize: 450, retriedWithPageSize: 225 });
  });

  it.each([
    { name: 'find_sessions(by="cve")', tool: 'find_sessions', args: { by: 'cve', cveId: 'CVE-2025-0411', pageSize: 1000 }, path: '/api/global/search/sessions-by-cve', fits: '225' },
    { name: 'find_sessions(by="filters")', tool: 'find_sessions', args: { by: 'filters', pageSize: 1000 }, path: '/api/global/search/sessions', fits: '450' },
  ])('$name on a page that ends the list asks for the lowered size but carries no marker', async ({ tool, args, path, fits }) => {
    const sent = stubFetch((url) => (url.pathname === path ? ONE_ROW : { success: true, stats: {} }));

    const body = bodyOf(await call(tool, args));

    expect(sentPageSize(sent, path)).toBe(fits);
    expect(body).not.toHaveProperty('cappedPageSize');
    expect(body).not.toHaveProperty('capNote');
  });
});
