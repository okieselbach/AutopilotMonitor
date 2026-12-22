/**
 * Script names: a session's script events name a policy id, the backend knows the display name. The name joins the
 * row where it is known; a lookup that fails, or a tenant without the permission, leaves the read as it was.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { callTool, resultText, ROLES } from './helpers/catalog-harness.js';
import { scriptNamesOf, scriptRefOf } from '../script-names.js';

const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';
const TENANT = 'a1b2c3d4-e5f6-4890-abcd-ef1234567890';
// A Global Admin has an own tenant too, which a platform read must never stand in for.
const GA = { token: 'ga', isGlobalAdmin: true, homeTenantId: '99999999-0000-4000-8000-000000000009' };
const MEMBER = { token: 'member', isGlobalAdmin: false, homeTenantId: TENANT };
const NAMES = `/api/tenants/${TENANT}/scripts/display-names`;

interface Sent { method: string; path: string; body?: unknown }

/** Answers by path; an undefined answer is a 500. Records what was sent. */
function stubBackend(answer: (url: URL) => unknown): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL, init?: RequestInit) => {
    const url = new URL(String(input), 'http://backend');
    sent.push({ method: init?.method ?? 'GET', path: `${url.pathname}${url.search}`, ...(init?.body ? { body: JSON.parse(String(init.body)) as unknown } : {}) });
    const body = answer(url);
    const status = body === undefined ? 500 : 200;
    return { ok: status < 400, status, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body ?? {}) } as unknown as Response;
  }));
  return sent;
}

afterEach(() => vi.unstubAllGlobals());

const script = (policyId: string, scriptType: string, eventType = 'script_completed') =>
  ({ eventType, severity: 'Info', timestamp: '2026-12-20T10:00:00Z', message: `script ${policyId}`, data: { policyId, scriptType } });
const EVENTS = [script('p1', 'platform'), script('r1', 'remediation', 'script_failed'), script('p1', 'platform', 'script_started'), script('p2', 'platform'),
  { eventType: 'app_install_failed', severity: 'Error', timestamp: '2026-12-20T10:01:00Z', message: 'app', data: { policyId: 'p1' } }];

function backend(names: unknown, events: unknown[] = EVENTS) {
  return stubBackend((url) => url.pathname === NAMES ? names : {
    success: true, session: { sessionId: SESSION, tenantId: TENANT, status: 'Failed', startedAt: '2026-12-20T09:00:00Z' },
    events, results: [], annotations: [], count: events.length, headline: null,
  });
}
const lookups = (sent: Sent[]) => sent.filter((s) => s.path.endsWith('/scripts/display-names'));

async function read(tool: string, args: Record<string, unknown>, role: (typeof ROLES)[keyof typeof ROLES] = ROLES.globalAdmin, caller: typeof GA | typeof MEMBER = GA) {
  const result = await runWithCaller(caller, () => callTool(role, tool, { sessionId: SESSION, ...args }));
  expect(result.isError, resultText(result)).toBeFalsy();
  return JSON.parse(resultText(result)) as Record<string, Array<Record<string, unknown>>>;
}
const named = (rows: Array<Record<string, unknown>>) => rows.map((r) => [r.message, r.scriptName]);

const KNOWN = { refs: { 'Platform:p1': 'Install agent', 'Remediation:r1': 'Fix time zone', 'Platform:p2': null } };
const WITH_NAMES = [['script p1', 'Install agent'], ['script r1', 'Fix time zone'], ['script p1', 'Install agent'], ['script p2', undefined], ['app', undefined]];

describe('script names', () => {
  it('are asked in parts of 200, the most the backend takes per request', async () => {
    const ids = Array.from({ length: 201 }, (_, i) => `p${i}`);
    const sent = stubBackend(() => ({ refs: { 'Platform:p0': 'First', 'Platform:p200': 'Last' } }));
    const names = await runWithCaller(GA, () => scriptNamesOf(ids.map((id) => script(id, 'platform')), TENANT));
    expect(lookups(sent).map((s) => (s.body as { refs: string[] }).refs.length)).toEqual([200, 1]);
    expect(names.get('Platform:p200')).toBe('Last');
  });

  it('join the key events of the summary, each script asked once', async () => {
    const sent = backend(KNOWN);

    const summary = await read('get_session', { view: 'summary' });

    expect(named(summary.keyEvents)).toEqual(expect.arrayContaining(WITH_NAMES));
    expect(lookups(sent)).toHaveLength(1);
    expect(lookups(sent)[0].method).toBe('POST');
    expect((lookups(sent)[0].body as { refs: string[] }).refs.sort()).toEqual(['Platform:p1', 'Platform:p2', 'Remediation:r1']);
    // The projection has to carry the id, or no real event would ever match.
    expect(decodeURIComponent(sent.find((s) => s.path.includes('/events'))!.path)).toContain('data.policyId');
  });

  it('join the timeline of a tenant user, whose own tenant the scripts belong to', async () => {
    const sent = backend(KNOWN);

    const timeline = await read('query_events', { mode: 'timeline', eventType: 'script_completed', fields: 'timestamp,message,data' }, ROLES.tenantUser, MEMBER);

    expect(named(timeline.events)).toEqual(WITH_NAMES);
    expect(lookups(sent)).toHaveLength(1);
  });

  it('join rows that leave out the type the read filters by, and say what else a projection must carry', async () => {
    const lean = (keys: string[]) => EVENTS.slice(0, 2).map((e) => ({
      message: e.message, ...(keys.length > 0 ? { data: Object.fromEntries(keys.map((k) => [k, (e.data as Record<string, unknown>)[k]])) } : {}),
    }));
    const args = { mode: 'timeline', eventType: 'script_completed', tenantId: TENANT };

    let sent = backend(KNOWN, lean(['policyId', 'scriptType']));
    const full = await read('query_events', { ...args, fields: 'message,data.policyId,data.scriptType' });
    expect(named(full.events)).toEqual(WITH_NAMES.slice(0, 2));
    expect(full.events[0]).not.toHaveProperty('eventType');
    expect(full).not.toHaveProperty('scriptNameNote');

    sent = backend(KNOWN, lean([]));
    expect((await read('query_events', { ...args, fields: 'message' })).scriptNameNote).toBe('scriptName needs data.policyId and data.scriptType in fields.');
    expect(lookups(sent)).toHaveLength(0);

    backend(KNOWN, lean(['policyId']));
    expect((await read('query_events', { ...args, tenantId: undefined, fields: 'message,data.policyId' })).scriptNameNote)
      .toBe('scriptName needs data.policyId and data.scriptType in fields and tenantId.');

    // Another type, or full rows that simply name no script, need no hint.
    backend(KNOWN, [{ message: 'app' }]);
    expect(await read('query_events', { ...args, eventType: 'app_install_failed', fields: 'message' })).not.toHaveProperty('scriptNameNote');
    backend(KNOWN, [{ eventType: 'script_completed', message: 'old agent', data: {} }]);
    expect(await read('query_events', args)).not.toHaveProperty('scriptNameNote');
  });

  it('take the tenant of a platform read from the next page link when the rows leave it out', async () => {
    const sent = stubBackend((url) => url.pathname === NAMES ? KNOWN : {
      success: true, sessionId: SESSION, count: 1, events: EVENTS.slice(0, 1), nextLink: `/api/sessions/${SESSION}/events?pageSize=1&continuation=x&tenantId=${TENANT}&eventType=script_completed`,
    });

    const first = await read('query_events', { mode: 'timeline', eventType: 'script_completed', pageSize: 1 });
    expect(named(first.events)).toEqual(WITH_NAMES.slice(0, 1));

    // The last page has no link of its own; the one it was reached by names the tenant and the type.
    const last = stubBackend((url) => url.pathname === NAMES ? KNOWN : { success: true, sessionId: SESSION, count: 1, events: [{ message: 'script r1', data: EVENTS[1].data }] });
    const second = await read('query_events', { mode: 'timeline', sessionId: undefined, continuation: first.nextLink });
    expect(named(second.events)).toEqual([['script r1', 'Fix time zone']]);
    expect([lookups(sent).length, lookups(last).length]).toEqual([1, 1]);
  });

  it('take the tenant of a platform read from its rows or its argument, and ask nothing without one', async () => {
    const args = { mode: 'timeline', eventType: 'script_completed' };
    let sent = backend(KNOWN, EVENTS.map((e) => ({ ...e, tenantId: TENANT })));
    expect(named((await read('query_events', args)).events)).toEqual(WITH_NAMES);
    expect(lookups(sent)).toHaveLength(1);

    sent = backend(KNOWN);
    await read('query_events', { ...args, tenantId: TENANT });
    expect(lookups(sent)).toHaveLength(1);

    sent = backend(KNOWN);
    expect((await read('query_events', args)).events[0]).not.toHaveProperty('scriptName');
    expect(lookups(sent)).toHaveLength(0);
  });

  it.each([['a failed lookup', undefined], ['no permission', { refs: { 'Platform:p1': null, 'Remediation:r1': null, 'Platform:p2': null } }]])(
    '%s leaves the summary as it was', async (_, names) => {
      backend(names);
      const { keyEvents } = await read('get_session', { view: 'summary' });
      expect(keyEvents).toHaveLength(EVENTS.length);
      expect(keyEvents.some((e) => 'scriptName' in e)).toBe(false);
    });

  it('ask nothing for a session without scripts', async () => {
    const sent = backend(KNOWN, [EVENTS[4]]);
    await read('get_session', { view: 'summary' });
    expect(lookups(sent)).toHaveLength(0);
  });

  it('read the older payload spelling, and platform where the type is missing', () => {
    expect(scriptRefOf({ eventType: 'script_failed', data: { policy_id: 'x', script_type: 'Remediation' } })).toBe('Remediation:x');
    expect(scriptRefOf({ eventType: 'script_failed', data: { policyId: 'x' } })).toBe('Platform:x');
    expect(scriptRefOf({ eventType: 'script_failed' })).toBeUndefined();
  });
});
