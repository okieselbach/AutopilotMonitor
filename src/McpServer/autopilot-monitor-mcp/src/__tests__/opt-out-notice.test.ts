/**
 * The detection-improvement opt-out in the answers. That a platform-wide list leaves opted-out tenants out is said
 * once, in the server instructions; no answer and no Notes text repeats it. A read that names such a tenant is marked
 * support-only, on every page, once per call, and never on an error; a get_session answer that already carries the
 * notice gets no second one.
 *
 * Samples: the header as DetectionOptOutService writes it, list pages in the wire shape.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { catalogSpecs } from '../tools/catalog.js';
import { callTool, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };
const SESSION = '0f0f0f0f-1111-4222-8333-444444444444';
const TENANT = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';

const SUPPORT_ONLY = 'x-detection-optout-support-only';

afterEach(() => vi.unstubAllGlobals());

interface Answer {
  status?: number;
  body: unknown;
  headers?: Record<string, string>;
}

/** Every request answers with the first route its URL matches. */
function stubApi(routes: Array<[RegExp, Answer]>): void {
  vi.stubGlobal('fetch', vi.fn(async (input: unknown) => {
    const url = String(input);
    const answer = routes.find(([pattern]) => pattern.test(url))?.[1] ?? { body: { success: true } };
    const status = answer.status ?? 200;
    const text = JSON.stringify(answer.body);
    return {
      ok: status < 400, status, headers: new Headers(answer.headers ?? {}),
      json: async () => answer.body, text: async () => text,
    } as unknown as Response;
  }));
}

const texts = (result: ToolCallResult) => result.content.map((c) => c.text ?? '');
const optOutLines = (result: ToolCallResult) => texts(result).filter((t) => /opt-?out|support only/i.test(t));

const SESSIONS_PAGE = { success: true, count: 1, sessions: [{ sessionId: SESSION, tenantId: TENANT }] };

describe('the opt-out in the answers', () => {
  it('is absent from a platform-wide list: data and notes, nothing else', async () => {
    stubApi([[/\/api\/global\/search\/sessions/, { body: SESSIONS_PAGE }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', { by: 'filters' }));

    expect(result.isError).toBeFalsy();
    expect(texts(result)).toHaveLength(2);
    expect(texts(result)[1]).toMatch(/^Notes: /);
    expect(optOutLines(result)).toEqual([]);
  });

  it('stands in no Notes text of any operation', () => {
    const notes = catalogSpecs(ROLES.globalAdmin).flatMap((spec) =>
      Object.entries(spec.operations).map(([operation, text]) => ({ operation: `${spec.name}.${operation}`, notes: text.notes ?? '' })));

    expect(notes.filter((n) => n.notes !== '').length).toBeGreaterThan(20);
    expect(notes.filter((n) => /opt-?out/i.test(n.notes)).map((n) => n.operation)).toEqual([]);
  });

  it('marks a read that names an opted-out tenant support-only', async () => {
    stubApi([[/\/api\/global\/search\/sessions/, { body: SESSIONS_PAGE, headers: { [SUPPORT_ONLY]: 'true' } }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', { by: 'filters', tenantId: TENANT }));

    const [line] = optOutLines(result);
    expect(line).toMatch(/^Support only: the tenant this read names withdrew the instruction for detection-improvement analysis/);
    expect(line).toContain('never to develop rules, IME log patterns or the decision engine');
  });

  it('marks a follow-up page too, since every page is a read of its own', async () => {
    stubApi([[/\/api\/global\/search\/sessions/, { body: SESSIONS_PAGE, headers: { [SUPPORT_ONLY]: 'true' } }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', {
      by: 'filters', continuation: `/api/global/search/sessions?tenantId=${TENANT}&pageSize=50&continuation=abc`,
    }));

    expect(optOutLines(result)).toHaveLength(1);
    expect(texts(result).some((t) => t.startsWith('Notes:'))).toBe(false);
  });

  it('never rides on an error, also when the read stated it (a page above the response cap)', async () => {
    const wide = { sessionId: SESSION, tenantId: TENANT, deviceName: 'x'.repeat(6_000) };
    const page = { success: true, count: 60, sessions: Array.from({ length: 60 }, () => wide) };
    stubApi([[/\/api\/global\/search\/sessions/, { body: page, headers: { [SUPPORT_ONLY]: 'true' } }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', { by: 'filters', tenantId: TENANT }));

    expect(result.isError).toBe(true);
    expect(JSON.parse(texts(result)[0])).toHaveProperty('overflow', true);
    expect(optOutLines(result)).toEqual([]);
  });

  it('is not said twice when get_session already carries the support-only notice', async () => {
    stubApi([
      [/\/api\/sessions\/[^/]+\/events/, { body: { success: true, sessionId: SESSION, count: 0, events: [] }, headers: { [SUPPORT_ONLY]: 'true' } }],
      [/\/api\/sessions\/[^/?]+(\?|$)/, {
        body: { success: true, tenantDetectionImprovementOptOut: true, session: { sessionId: SESSION, tenantId: TENANT } },
        headers: { [SUPPORT_ONLY]: 'true' },
      }],
    ]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'get_session', { view: 'summary', sessionId: SESSION }));

    expect(result.isError).toBeFalsy();
    const said = texts(result).join('\n').match(/withdrew the instruction for detection-improvement analysis/g) ?? [];
    expect(said).toHaveLength(1);
  });
});
