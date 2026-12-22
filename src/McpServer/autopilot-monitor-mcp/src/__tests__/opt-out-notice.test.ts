/**
 * The detection-improvement opt-out, said where it applies: the backend states on a platform-role read how many
 * opted-out tenants it left out, or that the read names an opted-out tenant; the tool call carries that into its
 * result, on every page, once per call, and never into an error. A get_session answer that already carries the
 * support-only notice gets no second one.
 *
 * Samples: the headers as DetectionOptOutService writes them, list pages in the wire shape.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { callTool, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };
const SESSION = '0f0f0f0f-1111-4222-8333-444444444444';
const TENANT = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';

const HIDDEN = 'x-detection-optout-hidden-tenants';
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
const optOutLines = (result: ToolCallResult) => texts(result).filter((t) => t.startsWith('Opt-out:') || t.startsWith('Support only:'));

const SESSIONS_PAGE = { success: true, count: 1, sessions: [{ sessionId: SESSION, tenantId: TENANT }] };

describe('the opt-out notice', () => {
  it('counts the tenants a platform-wide list left out', async () => {
    stubApi([[/\/api\/global\/search\/sessions/, { body: SESSIONS_PAGE, headers: { [HIDDEN]: '2' } }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', { by: 'filters' }));

    expect(result.isError).toBeFalsy();
    expect(JSON.parse(texts(result)[0])).toHaveProperty('sessions');
    expect(optOutLines(result)).toEqual([
      'Opt-out: 2 tenants are left out of this answer; get_tenants(view="list", detectionImprovementOptOut=true) names them. ' +
      'Read one only for its own support case, by naming it.',
    ]);
  });

  it('marks a read that names an opted-out tenant support-only', async () => {
    stubApi([[/\/api\/global\/search\/sessions/, { body: SESSIONS_PAGE, headers: { [SUPPORT_ONLY]: 'true' } }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', { by: 'filters', tenantId: TENANT }));

    const [line] = optOutLines(result);
    expect(line).toMatch(/^Support only: the tenant this read names withdrew the instruction for detection-improvement analysis/);
    expect(line).toContain('never to develop rules, IME log patterns or the decision engine');
  });

  it('says nothing when the backend left nothing out', async () => {
    stubApi([[/\/api\/global\/search\/sessions/, { body: SESSIONS_PAGE }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', { by: 'filters' }));

    expect(optOutLines(result)).toEqual([]);
  });

  it('comes on a follow-up page too, since every page is a read of its own', async () => {
    stubApi([[/\/api\/global\/search\/sessions/, { body: SESSIONS_PAGE, headers: { [HIDDEN]: '1' } }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', {
      by: 'filters', continuation: '/api/global/search/sessions?pageSize=50&continuation=abc',
    }));

    expect(optOutLines(result)).toEqual([
      'Opt-out: 1 tenant is left out of this answer; get_tenants(view="list", detectionImprovementOptOut=true) names it. ' +
      'Read one only for its own support case, by naming it.',
    ]);
    expect(texts(result).some((t) => t.startsWith('Notes:'))).toBe(false);
  });

  it('never rides on an error, also when the read stated it (a page above the response cap)', async () => {
    const wide = { sessionId: SESSION, tenantId: TENANT, deviceName: 'x'.repeat(6_000) };
    const page = { success: true, count: 60, sessions: Array.from({ length: 60 }, () => wide) };
    stubApi([[/\/api\/global\/search\/sessions/, { body: page, headers: { [HIDDEN]: '2' } }]]);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', { by: 'filters' }));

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
