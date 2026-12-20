/**
 * The address a device reported to is read through MCP only, so find_sessions(by="filters") carries
 * it end to end in both formats: summary and raw send the `deviceEndpoint` filter to the backend
 * (the `fields` keys are pinned to the backend in session-fields.test.ts).
 *
 * Pure unit tests: fetch is stubbed. The arguments pass the registered wire schema before the
 * registered handler runs, as in a real call: an argument the schema does not name is dropped
 * there and never reaches the handler.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { captureTools, ROLES } from './helpers/catalog-harness.js';

const HOST = 'devices.example.net';
const GA = { token: 'ga', isGlobalAdmin: true };

/** One find_sessions(by="filters") call as a client makes it; returns path and query of the single backend request. */
async function backendRequest(args: Record<string, unknown>): Promise<{ path: string; query: URLSearchParams }> {
  const urls: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    urls.push(String(url));
    const body = { success: true, sessions: [], count: 0 };
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  const { handler, inputSchema } = captureTools(ROLES.globalAdmin).find_sessions;

  const result = await runWithCaller(GA, () => handler(inputSchema.parse({ by: 'filters', ...args })));

  expect(result.isError).toBeFalsy();
  expect(urls).toHaveLength(1);
  const url = new URL(urls[0]);
  return { path: url.pathname, query: url.searchParams };
}

afterEach(() => vi.unstubAllGlobals());

describe.each([
  ['summary', '/api/global/search/sessions'],
  ['raw', '/api/global/raw/sessions'],
])('find_sessions(by="filters", format="%s") narrows by the host a device reported to', (format, path) => {
  it('sends the host to the backend', async () => {
    const request = await backendRequest({ format, deviceEndpoint: HOST });

    expect(request.path).toBe(path);
    expect(request.query.get('deviceEndpoint')).toBe(HOST);
  });

  it('sends no host when the call names none', async () => {
    const request = await backendRequest({ format, status: 'Failed' });

    expect(request.query.get('status')).toBe('Failed'); // the captured query is the real one
    expect(request.query.has('deviceEndpoint')).toBe(false);
  });
});
