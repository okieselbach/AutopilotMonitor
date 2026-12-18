/**
 * The assume-breach probe: a caller WITHOUT the GlobalAdmin role naming a GA-only tool, or a
 * GA-only operation of a tool it does see, must (a) leave an unconditional security log line
 * with identity and scope and (b) fire the backend access probe with the attempted
 * `tool` / `tool.operation` — while a Global Admin, a call to a non-GA operation, or a
 * non-tool request must do neither. Pure unit level: the caller context is set via
 * runWithCaller, fetch is stubbed.
 */
import { describe, it, expect, vi, beforeEach, afterEach, type MockInstance } from 'vitest';
import { runWithCaller } from '../client.js';
import { attemptedToolName, isGaToolProbe, observeGaToolProbe, ACCESS_PROBE_PATH } from '../ga-tool-probe.js';

const call = (name: string, args: unknown = {}) => ({ jsonrpc: '2.0', id: 1, method: 'tools/call', params: { name, arguments: args } });

/** The Global-Admin-only surface, written out by hand: whole tools and operations of shared tools. */
const STRICT_CALLS: Array<[name: string, args: Record<string, unknown>, reported: string]> = [
  ['query_table', {}, 'query_table'],
  ['run_maintenance', {}, 'run_maintenance'],
  ['manage_rules', { action: 'review' }, 'manage_rules'],
  ['manage_session', { action: 'copy' }, 'manage_session'],
  ['manage_tenant_config', { action: 'update' }, 'manage_tenant_config'],
  ['query_logs', { source: 'telemetry' }, 'query_logs.telemetry'],
  ['get_tenants', { view: 'config' }, 'get_tenants.config'],
  ['get_tenants', { view: 'config_schema' }, 'get_tenants.config_schema'],
  ['get_tenants', { view: 'config_backups' }, 'get_tenants.config_backups'],
];

let fetchMock: ReturnType<typeof vi.fn>;
let errorSpy: MockInstance<typeof console.error>;

beforeEach(() => {
  fetchMock = vi.fn(async () => new Response('{"error":"Forbidden"}', { status: 403 }));
  vi.stubGlobal('fetch', fetchMock);
  errorSpy = vi.spyOn(console, 'error').mockImplementation(() => {});
});

afterEach(() => {
  vi.unstubAllGlobals();
  errorSpy.mockRestore();
});

async function flush(): Promise<void> {
  await new Promise((r) => setTimeout(r, 0));
}

function securityLine(): string | undefined {
  return errorSpy.mock.calls.map((c) => String(c[0])).find((l) => l.startsWith('[mcp-security] ga-tool-denied'));
}

describe('classification', () => {
  it('extracts the tool name only from a tools/call body', () => {
    expect(attemptedToolName(call('query_logs'))).toBe('query_logs');
    expect(attemptedToolName({ method: 'tools/list' })).toBeUndefined();
    expect(attemptedToolName({ method: 'tools/call', params: { name: 42 } })).toBeUndefined();
    expect(attemptedToolName(undefined)).toBeUndefined();
  });

  it('flags every strictGa tool and operation for a tenant caller and none for a Global Admin', () => {
    for (const [name, args, reported] of STRICT_CALLS) {
      expect(runWithCaller({ token: 't', isGlobalAdmin: false }, () => isGaToolProbe(call(name, args)))).toBe(reported);
      expect(runWithCaller({ token: 't', isGlobalAdmin: true }, () => isGaToolProbe(call(name, args)))).toBeUndefined();
    }
  });

  it('does not flag the operations of a shared tool that a Global Reader may run', () => {
    const asTenant = (name: string, args: unknown) =>
      runWithCaller({ token: 't', isGlobalAdmin: false }, () => isGaToolProbe(call(name, args)));
    expect(asTenant('query_logs', { source: 'audit' })).toBeUndefined();
    expect(asTenant('query_logs', { source: 'ops' })).toBeUndefined();
    expect(asTenant('get_tenants', {})).toBeUndefined();
    expect(asTenant('get_tenants', { view: 'list' })).toBeUndefined();
    // A malformed arguments value is read as no arguments, never as a match.
    expect(asTenant('query_logs', 'telemetry')).toBeUndefined();
    expect(asTenant('query_logs', { source: ['telemetry'] })).toBeUndefined();
  });

  it('flags a retired name whose replacement is GA-only, reporting the name the caller sent', () => {
    const asTenant = (name: string) => runWithCaller({ token: 't', isGlobalAdmin: false }, () => isGaToolProbe(call(name)));
    expect(asTenant('query_backend_logs')).toBe('query_backend_logs');
    expect(asTenant('list_tables')).toBe('list_tables');
    expect(asTenant('update_tenant_config')).toBe('update_tenant_config');
    expect(asTenant('session_data')).toBe('session_data');
    expect(asTenant('get_ops_events')).toBeUndefined();
    expect(asTenant('get_session_summary')).toBeUndefined();
  });

  it('flags a Global Reader too (ga scope, but not strictGa)', () => {
    expect(runWithCaller({ token: 't', isGlobalAdmin: false, isGlobalReader: true }, () => isGaToolProbe(call('query_table'))))
      .toBe('query_table');
  });

  it('ignores non-GA tools and unknown names', () => {
    expect(runWithCaller({ token: 't', isGlobalAdmin: false }, () => isGaToolProbe(call('get_session', { view: 'summary' })))).toBeUndefined();
    expect(runWithCaller({ token: 't', isGlobalAdmin: false }, () => isGaToolProbe(call('no_such_tool')))).toBeUndefined();
  });
});

describe('observeGaToolProbe', () => {
  it('logs an unconditional security line and fires the access probe with the tool and operation', async () => {
    runWithCaller({ token: 'tok', isGlobalAdmin: false, upn: 'user@contoso.com' }, () =>
      observeGaToolProbe(call('query_logs', { source: 'telemetry', query: 'requests' })));
    await flush();

    expect(securityLine()).toBe('[mcp-security] ga-tool-denied tool=query_logs.telemetry upn=user@contoso.com scope=tenant');

    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url.endsWith(ACCESS_PROBE_PATH)).toBe(true);
    const headers = init.headers as Record<string, string>;
    expect(headers['X-MCP-Tool-Name']).toBe('query_logs.telemetry');
    expect(headers['Authorization']).toBe('Bearer tok');
    expect(headers['X-Client-Source']).toBe('mcp');
  });

  it('reports the Reader scope so the log distinguishes an operator from an outsider', async () => {
    runWithCaller({ token: 'tok', isGlobalAdmin: false, isGlobalReader: true, upn: 'reader@contoso.com' }, () =>
      observeGaToolProbe(call('query_table')));
    await flush();
    expect(securityLine()).toContain('scope=ga');
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it('is silent for a Global Admin and for non-GA tools', async () => {
    runWithCaller({ token: 'tok', isGlobalAdmin: true }, () => observeGaToolProbe(call('query_logs', { source: 'telemetry' })));
    runWithCaller({ token: 'tok', isGlobalAdmin: false }, () => observeGaToolProbe(call('get_session')));
    runWithCaller({ token: 'tok', isGlobalAdmin: false }, () => observeGaToolProbe(call('query_logs', { source: 'audit' })));
    runWithCaller({ token: 'tok', isGlobalAdmin: false }, () => observeGaToolProbe({ method: 'tools/list' }));
    await flush();
    expect(fetchMock).not.toHaveBeenCalled();
    expect(securityLine()).toBeUndefined();
  });

  it('never throws when the probe request fails', async () => {
    fetchMock.mockRejectedValue(new Error('network down'));
    expect(() => runWithCaller({ token: 'tok', isGlobalAdmin: false }, () => observeGaToolProbe(call('list_tables')))).not.toThrow();
    await flush();
  });
});
