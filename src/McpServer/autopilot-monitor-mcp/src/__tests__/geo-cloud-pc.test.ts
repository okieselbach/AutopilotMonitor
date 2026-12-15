/**
 * Windows 365 Cloud PCs on the geographic tools: get_geographic_metrics lists them in a list of their
 * own (cloudPcLocations), so the drilldown has to say which side of a location it wants — the
 * location key alone is the same for a city's physical devices and its Cloud PCs.
 *
 * Pure unit tests: fetch is stubbed. The arguments pass the registered input schema before the
 * registered handler runs, as in a real call.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { McpServer } from '@modelcontextprotocol/server';
import { registerTools } from '../tools.js';
import { runWithCaller } from '../client.js';

type ToolResult = { content?: Array<{ text?: string }>; isError?: boolean };
type RegisteredTool = {
  handler: (args: Record<string, unknown>, extra: unknown) => Promise<ToolResult>;
  inputSchema: { parse(value: unknown): Record<string, unknown> };
};

const GA = { token: 'ga', isGlobalAdmin: true };
const extra = { signal: new AbortController().signal };

async function drilldownQuery(args: Record<string, unknown>): Promise<URLSearchParams> {
  const urls: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    urls.push(String(url));
    const body = { success: true, sessions: [], totalCount: 0 };
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  const server = new McpServer({ name: 'test', version: '0.0.0' });
  registerTools(server, undefined, undefined, undefined, true, true, false);
  const tool = (server as unknown as { _registeredTools: Record<string, RegisteredTool> })._registeredTools.get_geographic_sessions;

  const result = await runWithCaller(GA, () => tool.handler(tool.inputSchema.parse(args), extra));

  expect(result.isError).toBeFalsy();
  expect(urls).toHaveLength(1);
  const url = new URL(urls[0]);
  expect(url.pathname).toBe('/api/global/metrics/geographic/sessions');
  return url.searchParams;
}

afterEach(() => vi.unstubAllGlobals());

describe('get_geographic_sessions cloudPc', () => {
  it.each([
    [true, '1'],
    [false, '0'],
  ])('cloudPc=%s asks the backend for one side only (%s)', async (cloudPc, sent) => {
    const query = await drilldownQuery({ locationKey: 'Frankfurt am Main, Hesse, DE', cloudPc });

    expect(query.get('cloudPc')).toBe(sent);
    expect(query.get('locationKey')).toBe('Frankfurt am Main, Hesse, DE');
  });

  it('sends no side when the call names none, so both come back', async () => {
    const query = await drilldownQuery({ country: 'DE' });

    expect(query.get('country')).toBe('DE'); // the captured query is the real one
    expect(query.has('cloudPc')).toBe(false);
  });
});
