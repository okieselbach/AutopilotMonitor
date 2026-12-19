/**
 * End-to-end protocol tests for the dual-era HTTP entry (mcp-http.ts) with the
 * REAL production server factory (mcp-server-factory.ts), driven by the
 * official 2026-07-28 client over loopback HTTP.
 *
 * Two clients, one server:
 *   - modern  — the client's default negotiation (server/discover, per-request
 *     envelope, no session) — what 2026-spec hosts send;
 *   - legacy  — forced 2025 `initialize` handshake — what Claude Code / Claude.ai /
 *     VS Code send today.
 *
 * Both must see the same role-tailored catalog and instructions, because the
 * factory is shared; the modern leg additionally carries the 2026 cache fields
 * and must NOT advertise listChanged (a stateless server can never send it).
 *
 * No backend token needed: test_rule(mode="validate") is MCP-local, and catalogs
 * are built without search providers.
 */
import { describe, it, expect, beforeAll, afterAll, vi } from 'vitest';
import express from 'express';
import type { Server } from 'node:http';
import { Client } from '@modelcontextprotocol/client';
import { StreamableHTTPClientTransport } from '@modelcontextprotocol/client';
import { createMcpRequestHandler } from '../mcp-http.js';
import { createServerForCaller, type ServerDeps } from '../mcp-server-factory.js';
import { runWithCaller } from '../client.js';
import { RETIRED_TOOL_NAMES } from '../tools/retired-tools.js';

const DEPS: ServerDeps = { serverVersion: '0.0.0-test', knowledgeBase: undefined, eventTypeIndex: undefined, docs: undefined };

/** Flipped per test: what accessGuard would have resolved for the caller. */
let callerIsGlobalAdmin = true;
/** Read-only Global Reader: platform scope without the strictGa surface. */
let callerIsGlobalReader = false;

let httpServer: Server;
let url: URL;
const errors: string[] = [];
/** Set by the rejection-telemetry test: index.ts attaches the sniffer to every tools/call response. */
let sniffToolCall: ((toolName: string, res: express.Response) => void) | undefined;

beforeAll(async () => {
  const app = express();
  app.use('/mcp', express.json({ limit: '256kb' }));
  const handler = createMcpRequestHandler(() => createServerForCaller(DEPS), {
    onerror: (e) => errors.push(e.message),
  });
  // Mirrors index.ts: the guard scopes the caller via AsyncLocalStorage around
  // the dispatch; the factory must observe it through the SDK entry.
  app.post('/mcp', (req, res) => {
    if (sniffToolCall && req.body?.method === 'tools/call') sniffToolCall(String(req.body.params?.name), res);
    return runWithCaller({ token: 'test-token', isGlobalAdmin: callerIsGlobalAdmin, isGlobalReader: callerIsGlobalReader, upn: 'caller@contoso.com' }, () => handler(req, res));
  });
  await new Promise<void>((resolve) => {
    httpServer = app.listen(0, '127.0.0.1', () => resolve());
  });
  const addr = httpServer.address();
  if (typeof addr !== 'object' || addr === null) throw new Error('no address');
  url = new URL(`http://127.0.0.1:${addr.port}/mcp`);
});

afterAll(async () => {
  await new Promise<void>((resolve) => httpServer.close(() => resolve()));
});

async function connect(mode: 'auto' | 'legacy'): Promise<{ client: Client; transport: StreamableHTTPClientTransport }> {
  const client = new Client({ name: 'test-client', version: '1.0.0' }, { versionNegotiation: { mode } });
  const transport = new StreamableHTTPClientTransport(url);
  await client.connect(transport);
  return { client, transport };
}

describe('2026-07-28 (modern) client', () => {
  it('negotiates the 2026-07-28 revision without a session', async () => {
    const { client, transport } = await connect('auto');
    try {
      expect(transport.protocolVersion).toBe('2026-07-28');
      expect(transport.sessionId).toBeUndefined();
    } finally {
      await client.close();
    }
  });

  it('delivers role-aware instructions and serverInfo via server/discover', async () => {
    callerIsGlobalAdmin = true;
    const { client } = await connect('auto');
    try {
      expect(client.getInstructions()).toContain('Every tool reads except manage_* and run_maintenance (Global Admin)');
      expect(client.getInstructions()).toContain('omit tenantId for cross-tenant queries');
      // Detection-improvement opt-out: the model learns once that platform scope omits flagged tenants.
      expect(client.getInstructions()).toContain('detectionImprovementOptOut');
      // Hosts (VS Code) render description/websiteUrl in their server list —
      // without them the server shows up as "No description provided".
      expect(client.getServerVersion()).toEqual({
        name: 'Autopilot-Monitor',
        version: '0.0.0-test',
        description: expect.stringContaining('troubleshooting for Windows Autopilot enrollments'),
        websiteUrl: 'https://www.autopilotmonitor.com',
      });
    } finally {
      await client.close();
    }
  });

  it('does NOT advertise listChanged — a stateless server can never send it', async () => {
    const { client } = await connect('auto');
    try {
      const caps = client.getServerCapabilities();
      expect(caps?.tools).toBeDefined();
      expect(caps?.tools?.listChanged).toBe(false);
      expect(caps?.resources?.listChanged).toBe(false);
      expect(caps?.resources?.subscribe).toBeFalsy();
      expect(caps?.prompts?.listChanged).toBe(false);
      expect(caps?.logging).toBeUndefined();
    } finally {
      await client.close();
    }
  });

  it('stamps private cache hints on every list result (catalog is role-dependent)', async () => {
    const { client } = await connect('auto');
    try {
      for (const result of [await client.listTools(), await client.listPrompts(), await client.listResources()]) {
        expect(result.cacheScope).toBe('private');
        expect(result.ttlMs).toBe(5 * 60 * 1000);
      }
      const read = await client.readResource({ uri: 'autopilot://event-types' });
      expect(read.cacheScope).toBe('private');
      expect(read.ttlMs).toBe(60 * 60 * 1000);
    } finally {
      await client.close();
    }
  });

  it('executes a tool through the modern path (Mcp-Method / Mcp-Name routed)', async () => {
    const { client } = await connect('auto');
    try {
      const result = await client.callTool({ name: 'test_rule', arguments: { mode: 'validate', rule: { id: 'x' } } });
      expect(result.isError).toBeFalsy();
      const text = (result.content as Array<{ type: string; text?: string }>)[0]?.text ?? '';
      expect(JSON.parse(text)).toMatchObject({ valid: false });
      expect(result._meta).toMatchObject({ 'anthropic/maxResultSizeChars': 50_000 });
    } finally {
      await client.close();
    }
  });
});

describe('2025-era (legacy initialize) client', () => {
  it('still negotiates via initialize and receives the same instructions', async () => {
    callerIsGlobalAdmin = true;
    const { client, transport } = await connect('legacy');
    try {
      expect(transport.protocolVersion).not.toBe('2026-07-28');
      expect(transport.sessionId).toBeUndefined();
      expect(client.getInstructions()).toContain('Every tool reads except manage_* and run_maintenance (Global Admin)');
      const tools = await client.listTools();
      expect(tools.tools.map((t) => t.name)).toContain('get_session');
    } finally {
      await client.close();
    }
  });

  it('answers with a single buffered application/json body (gzip-able), not SSE', async () => {
    const res = await fetch(url, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Accept: 'application/json, text/event-stream' },
      body: JSON.stringify({
        jsonrpc: '2.0',
        id: 1,
        method: 'initialize',
        params: { protocolVersion: '2025-11-25', capabilities: {}, clientInfo: { name: 'raw', version: '0' } },
      }),
    });
    expect(res.status).toBe(200);
    expect(res.headers.get('content-type')).toMatch(/^application\/json/);
    expect(res.headers.get('mcp-session-id')).toBeNull();
    const body = (await res.json()) as { result?: { protocolVersion?: string; instructions?: string } };
    expect(body.result?.protocolVersion).toBe('2025-11-25');
    expect(body.result?.instructions).toContain('Autopilot-Monitor');
  });
});

describe('role tailoring is identical across eras (privilege-leak guard)', () => {
  async function toolNames(mode: 'auto' | 'legacy'): Promise<string[]> {
    const { client } = await connect(mode);
    try {
      return (await client.listTools()).tools.map((t) => t.name).sort();
    } finally {
      await client.close();
    }
  }

  /** The values of one tool's discriminator enum, as the client receives it. */
  async function operationEnum(tool: string, discriminator: string): Promise<unknown> {
    const { client } = await connect('auto');
    try {
      const t = (await client.listTools()).tools.find((x) => x.name === tool);
      const props = t?.inputSchema.properties as Record<string, { enum?: unknown }> | undefined;
      return props?.[discriminator]?.enum;
    } finally {
      await client.close();
    }
  }

  it('a plain tenant user sees no platform tool and no cross-tenant wording on either path', async () => {
    callerIsGlobalAdmin = false;
    try {
      const modern = await toolNames('auto');
      const legacy = await toolNames('legacy');
      expect(modern).toEqual(legacy);
      expect(modern).not.toContain('get_tenants');
      expect(modern).not.toContain('get_platform');
      expect(modern).not.toContain('query_table');
      expect(modern).not.toContain('manage_tenant_config');
      // query_logs is listed for the audit log, without a single platform source in its enum.
      expect(await operationEnum('query_logs', 'source')).toEqual(['audit']);
      const { client } = await connect('auto');
      try {
        expect(client.getInstructions()).toContain('READ-ONLY');
        expect(client.getInstructions()).not.toContain('cross-tenant');
        expect(client.getInstructions()).not.toContain('detectionImprovementOptOut');
      } finally {
        await client.close();
      }
    } finally {
      callerIsGlobalAdmin = true;
    }
  });

  it('a Global Admin sees the platform + write tools on both paths', async () => {
    callerIsGlobalAdmin = true;
    const modern = await toolNames('auto');
    const legacy = await toolNames('legacy');
    expect(modern).toEqual(legacy);
    expect(modern).toContain('get_tenants');
    expect(modern).toContain('manage_tenant_config');
    expect(await operationEnum('query_logs', 'source')).toEqual(['audit', 'ops', 'telemetry']);
  });

  it('lists no retired tool name to any role, on either path', async () => {
    for (const [admin, reader] of [[true, false], [false, true], [false, false]]) {
      callerIsGlobalAdmin = admin;
      callerIsGlobalReader = reader;
      try {
        for (const mode of ['auto', 'legacy'] as const) {
          const listed = (await toolNames(mode)).filter((n) => RETIRED_TOOL_NAMES.has(n));
          expect(listed, `retired names listed (admin=${admin}, reader=${reader}, ${mode})`).toEqual([]);
        }
      } finally {
        callerIsGlobalAdmin = true;
        callerIsGlobalReader = false;
      }
    }
  });

  it('answers a retired name with its replacement call instead of "not found"', async () => {
    callerIsGlobalAdmin = true;
    const { client } = await connect('auto');
    try {
      const result = await client.callTool({ name: 'get_session_summary', arguments: { sessionId: 'e259c121-1234-4abc-9def-0123456789ab' } });
      expect(result.isError).toBe(true);
      const text = (result.content as Array<{ text?: string }>)[0]?.text ?? '';
      expect(text).toBe('MCP error -32602: Tool get_session_summary was replaced: call get_session(view="summary"); the other arguments stay the same.');
    } finally {
      await client.close();
    }
  });

  it('a Global Reader sees the platform reads but none of the strictGa tools on either path', async () => {
    callerIsGlobalAdmin = false;
    callerIsGlobalReader = true;
    try {
      const modern = await toolNames('auto');
      const legacy = await toolNames('legacy');
      expect(modern).toEqual(legacy);
      expect(modern).toContain('get_tenants');
      expect(modern).toContain('get_platform');
      for (const name of ['query_table', 'manage_tenant_config', 'manage_session', 'manage_rules', 'run_maintenance']) {
        expect(modern, `${name} leaked to a Global Reader`).not.toContain(name);
      }
      // The shared tools list only the Reader's operations: no telemetry source, no config views.
      expect(await operationEnum('query_logs', 'source')).toEqual(['audit', 'ops']);
      expect(await operationEnum('get_tenants', 'view')).toEqual(['list']);
      const { client } = await connect('auto');
      try {
        // The debug prompt must not point a Reader at operations it cannot run.
        const prompt = await client.getPrompt({ name: 'debug-session', arguments: { sessionId: 'e259c121-1234-4abc-9def-0123456789ab' } });
        const text = prompt.messages.map((m) => (m.content as { text?: string }).text ?? '').join(' ');
        expect(text).not.toContain('source="telemetry"');
        expect(text).not.toContain('query_table');
      } finally {
        await client.close();
      }
    } finally {
      callerIsGlobalAdmin = true;
      callerIsGlobalReader = false;
    }
  });

  it('a Global Admin is pointed at the raw telemetry by the debug prompt', async () => {
    callerIsGlobalAdmin = true;
    const { client } = await connect('auto');
    try {
      const prompt = await client.getPrompt({ name: 'debug-session', arguments: { sessionId: 'e259c121-1234-4abc-9def-0123456789ab' } });
      const text = prompt.messages.map((m) => (m.content as { text?: string }).text ?? '').join(' ');
      expect(text).toContain('query_logs(source="telemetry")');
    } finally {
      await client.close();
    }
  });
});

describe('assume-breach: a non-GA call to a GA-only tool or operation', () => {
  /**
   * Run `act` as a tenant user with the backend probe captured. The MCP client transport and the
   * server-side probe share globalThis.fetch: the client's own POSTs to the loopback server pass
   * through untouched and only the backend probe is answered (403, like the real backend).
   */
  async function asTenantWithProbe(act: (client: Client) => Promise<void>): Promise<{ toolHeader?: string; authorization?: string; securityLine?: string }> {
    callerIsGlobalAdmin = false;
    const realFetch = globalThis.fetch;
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input).endsWith('/api/global/raw/access-probe')) {
        return new Response('{"error":"Forbidden"}', { status: 403 });
      }
      return realFetch(input, init);
    });
    const errorSpy = vi.spyOn(console, 'error').mockImplementation(() => {});
    try {
      const { client } = await connect('auto');
      globalThis.fetch = fetchMock as unknown as typeof fetch;
      try {
        await act(client);
      } finally {
        globalThis.fetch = realFetch;
        await client.close();
      }
      await new Promise((r) => setTimeout(r, 20));
      const probe = fetchMock.mock.calls.find(([u]) => String(u).endsWith('/api/global/raw/access-probe'));
      const headers = (probe?.[1] as RequestInit | undefined)?.headers as Record<string, string> | undefined;
      return {
        toolHeader: headers?.['X-MCP-Tool-Name'],
        authorization: headers?.['Authorization'],
        securityLine: errorSpy.mock.calls.map((c) => String(c[0])).find((l) => l.startsWith('[mcp-security] ga-tool-denied')),
      };
    } finally {
      errorSpy.mockRestore();
      callerIsGlobalAdmin = true;
    }
  }

  it('a GA-only tool is refused as not-found AND fires the backend access probe with the tool name', async () => {
    const seen = await asTenantWithProbe(async (client) => {
      // The SDK refuses before any handler: the 2026 client surfaces that as a thrown protocol error.
      await expect(client.callTool({ name: 'query_table', arguments: { tableName: 'Sessions' } }))
        .rejects.toThrow(/query_table not found/);
    });
    expect(seen.toolHeader).toBe('query_table');
    expect(seen.authorization).toBe('Bearer test-token');
    expect(seen.securityLine).toContain('tool=query_table');
    expect(seen.securityLine).toContain('upn=caller@contoso.com');
  });

  it('a GA-only operation of a listed tool is refused by its enum AND fires the probe with tool.operation', async () => {
    const seen = await asTenantWithProbe(async (client) => {
      const result = await client.callTool({ name: 'query_logs', arguments: { source: 'telemetry', query: 'traces | take 1' } });
      expect(result.isError).toBe(true);
      expect((result.content as Array<{ text?: string }>)[0]?.text).toMatch(/Input validation error/);
    });
    expect(seen.toolHeader).toBe('query_logs.telemetry');
    expect(seen.securityLine).toContain('tool=query_logs.telemetry');
  });

  it('a retired name whose replacement is GA-only is not found AND fires the probe', async () => {
    const seen = await asTenantWithProbe(async (client) => {
      await expect(client.callTool({ name: 'query_backend_logs', arguments: { query: 'traces | take 1' } }))
        .rejects.toThrow(/query_backend_logs not found/);
    });
    expect(seen.toolHeader).toBe('query_backend_logs');
  });
});

describe('rejection telemetry reads what the SDK really answers', () => {
  /**
   * One tools/call with the sniffer of a logging telemetry module attached, as index.ts does.
   * The response bytes come from the SDK itself, so a changed refusal shape fails here rather
   * than going silent in the MCP log.
   */
  async function rejectedLines(mode: 'auto' | 'legacy', name: string, args: Record<string, unknown>): Promise<Array<Record<string, unknown>>> {
    vi.resetModules();
    vi.stubEnv('MCP_TOOL_LOGGING', 'true');
    const { attachToolCallRejectionSniffer } = await import('../telemetry.js');
    const errorSpy = vi.spyOn(console, 'error').mockImplementation(() => {});
    sniffToolCall = (toolName, res) => attachToolCallRejectionSniffer(toolName, res);
    try {
      const { client } = await connect(mode);
      try {
        const result = await client.callTool({ name, arguments: args });
        expect(result.isError).toBe(true);
      } finally {
        await client.close();
      }
      return errorSpy.mock.calls
        .map((c) => String(c[0]))
        .filter((line) => line.startsWith('{"type":"tool_call_rejected"'))
        .map((line) => JSON.parse(line) as Record<string, unknown>);
    } finally {
      sniffToolCall = undefined;
      errorSpy.mockRestore();
      vi.unstubAllEnvs();
    }
  }

  for (const mode of ['auto', 'legacy'] as const) {
    it(`${mode}: an operation name the wire schema refuses is logged as tool_call_rejected`, async () => {
      const lines = await rejectedLines(mode, 'get_metrics', { metric: 'usage' });
      expect(lines).toHaveLength(1);
      expect(lines[0]).toMatchObject({ tool: 'get_metrics', errorCode: -32602 });
      expect(String(lines[0].message)).toMatch(/^Input validation error: Invalid arguments for tool get_metrics: /);
    });
  }
});

describe('transport hygiene', () => {
  it('reports no transport errors across the suite', () => {
    expect(errors).toEqual([]);
  });
});
