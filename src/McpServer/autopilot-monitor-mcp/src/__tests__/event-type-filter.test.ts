/**
 * eventType filters accept a gather rule's own output type. Regression anchor: the session timeline
 * rejected "HPiA-UpdateStatus" — a tenant rule's outputEventType — because it is neither catalogued
 * nor gather_-prefixed, so the rule's events could not be filtered at all. An empty result for an
 * uncatalogued type is marked instead of rejected up front.
 *
 * Pure unit tests: fetch is stubbed and the registered tool handlers are invoked directly.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { callTool, resultText, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';
const GA = { token: 'ga', isGlobalAdmin: true };

function call(tool: string, args: Record<string, unknown>): Promise<ToolCallResult> {
  return runWithCaller(GA, () => callTool(ROLES.globalAdmin, tool, args));
}

function stubFetch(body: Record<string, unknown>): { urls: string[] } {
  const urls: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    urls.push(decodeURIComponent(String(url)));
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  return { urls };
}

/** The page itself: the first content block (a first page carries the operation notes as a second block). */
function resultJson(r: ToolCallResult): Record<string, unknown> {
  return JSON.parse(resultText(r)) as Record<string, unknown>;
}

afterEach(() => vi.unstubAllGlobals());

describe('eventType filter with a gather rule\'s own output type', () => {
  it('query_events(mode="timeline") filters by the custom type and returns its events unmarked', async () => {
    const { urls } = stubFetch({ success: true, count: 1, events: [{ eventType: 'HPiA-UpdateStatus', sequence: 69 }] });

    const result = await call('query_events', { mode: 'timeline', sessionId: SESSION, eventType: 'HPiA-UpdateStatus' });

    expect(result.isError).toBeFalsy();
    expect(urls[0]).toContain('eventType=HPiA-UpdateStatus');
    const body = resultJson(result);
    expect(body.count).toBe(1);
    expect(body).not.toHaveProperty('eventTypeNote');
  });

  it('an empty result for an uncatalogued type carries the note instead of passing as "nothing happened"', async () => {
    stubFetch({ success: true, count: 0, events: [] });

    const result = await call('query_events', { mode: 'timeline', sessionId: SESSION, eventType: 'app_install_fialed' });

    expect(result.isError).toBeFalsy();
    expect(String(resultJson(result).eventTypeNote)).toMatch(/"app_install_fialed" is not a built-in event type.*Closest built-in types/);
  });

  it('no note when severity, not the type, may have emptied the result, or on a continued sweep', async () => {
    stubFetch({ success: true, count: 0, events: [] });

    const filtered = await call('query_events', { mode: 'timeline', sessionId: SESSION, eventType: 'HPiA-UpdateStatus', severity: 'Error' });
    expect(resultJson(filtered)).not.toHaveProperty('eventTypeNote');

    const continued = await call('find_sessions', {
      by: 'event',
      eventType: 'HPiA-UpdateStatus',
      continuation: '/api/global/search/sessions-by-event?eventType=HPiA-UpdateStatus&continuation=tok',
    });
    expect(resultJson(continued)).not.toHaveProperty('eventTypeNote');
  });

  it('a built-in type keeps a plain empty result', async () => {
    stubFetch({ success: true, count: 0, events: [] });

    const result = await call('query_events', { mode: 'timeline', sessionId: SESSION, eventType: 'app_install_failed' });

    expect(resultJson(result)).not.toHaveProperty('eventTypeNote');
  });

  it('find_sessions(by="event") and query_events(mode="raw") accept the custom type too', async () => {
    stubFetch({ success: true, count: 0, sessions: [] });
    const bySession = await call('find_sessions', { by: 'event', eventType: 'CustomNetworkStatus' });
    expect(bySession.isError).toBeFalsy();
    expect(String(resultJson(bySession).eventTypeNote)).toMatch(/not a built-in event type/);

    const { urls } = stubFetch({ success: true, count: 1, events: [{ EventType: 'CustomNetworkStatus' }] });
    const raw = await call('query_events', { mode: 'raw', eventType: 'CustomNetworkStatus' });
    expect(raw.isError).toBeFalsy();
    expect(urls[0]).toContain('eventType=CustomNetworkStatus');
    expect(resultJson(raw)).not.toHaveProperty('eventTypeNote');
  });
});
