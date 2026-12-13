/**
 * The address a device reported to is read through MCP only, so the two session tools carry it
 * end to end: `search_sessions` and `query_raw_sessions` send the `deviceEndpoint` filter to the
 * backend, and the `fields` description of `search_sessions` names every key the backend can
 * project (an AI client asks only for a key it is told about).
 *
 * Pure unit tests: fetch is stubbed. The arguments pass the registered input schema before the
 * registered handler runs, as in a real call: an argument the schema does not name is dropped
 * there and never reaches the handler.
 */
import { readFileSync } from 'node:fs';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { McpServer } from '@modelcontextprotocol/server';
import { registerTools } from '../tools.js';
import { runWithCaller } from '../client.js';

type ToolResult = { content?: Array<{ text?: string }>; isError?: boolean };
type RegisteredTool = {
  handler: (args: Record<string, unknown>, extra: unknown) => Promise<ToolResult>;
  inputSchema: {
    parse(value: unknown): Record<string, unknown>;
    shape: Record<string, { description?: string }>;
  };
};

const HOST = 'devices.example.net';
const GA = { token: 'ga', isGlobalAdmin: true };
const extra = { signal: new AbortController().signal };

function registeredTool(name: string): RegisteredTool {
  const server = new McpServer({ name: 'test', version: '0.0.0' });
  registerTools(server, undefined, undefined, undefined, true, true, false);
  const tool = (server as unknown as { _registeredTools: Record<string, RegisteredTool> })._registeredTools[name];
  if (!tool) throw new Error(`tool ${name} not registered`);
  return tool;
}

/** One call as a client makes it; returns path and query of the single backend request. */
async function backendRequest(name: string, args: Record<string, unknown>): Promise<{ path: string; query: URLSearchParams }> {
  const urls: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    urls.push(String(url));
    const body = { success: true, sessions: [], count: 0 };
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  const { handler, inputSchema } = registeredTool(name);

  const result = await runWithCaller(GA, () => handler(inputSchema.parse(args), extra));

  expect(result.isError).toBeFalsy();
  expect(urls).toHaveLength(1);
  const url = new URL(urls[0]);
  return { path: url.pathname, query: url.searchParams };
}

afterEach(() => vi.unstubAllGlobals());

describe.each([
  { tool: 'search_sessions', path: '/api/global/search/sessions' },
  { tool: 'query_raw_sessions', path: '/api/global/raw/sessions' },
])('$tool narrows by the host a device reported to', ({ tool, path }) => {
  it('sends the host to the backend', async () => {
    const request = await backendRequest(tool, { deviceEndpoint: HOST });

    expect(request.path).toBe(path);
    expect(request.query.get('deviceEndpoint')).toBe(HOST);
  });

  it('sends no host when the call names none', async () => {
    const request = await backendRequest(tool, { status: 'Failed' });

    expect(request.query.get('status')).toBe('Failed'); // the captured query is the real one
    expect(request.query.has('deviceEndpoint')).toBe(false);
  });
});

describe('search_sessions fields', () => {
  it('names exactly the keys the backend can project', () => {
    const backend = readFileSync(
      new URL('../../../../Backend/AutopilotMonitor.Functions/Functions/Sessions/SearchSessionsFunction.cs', import.meta.url),
      'utf8',
    );
    const projected = [...backend.matchAll(/fields\.Contains\("([A-Za-z]+)"\)/g)].map((match) => match[1]);
    expect(projected).toContain('sessionId'); // the pattern still finds the projection

    const description = registeredTool('search_sessions').inputSchema.shape.fields.description ?? '';
    const list = /projection keys: (.+?)\. /s.exec(description)?.[1] ?? '';
    const named = list.split(',').map((item) => item.trim().split(/[\s(]/)[0]);

    expect([...named].sort()).toEqual([...projected].sort());
  });
});
