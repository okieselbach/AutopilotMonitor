/**
 * Arguments a backend answers with an empty or a different result instead of an error. Each of these answers
 * looks valid, so the caller takes "0 found" or another tenant's figures for the truth: a domain or an
 * upper-case id as tenantId, a window whose start lies after its end, a serial number without its tenant,
 * a docs section that does not exist. The checks run over the whole catalog, so a new operation is held to them.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { z } from 'zod';
import { runWithCaller } from '../client.js';
import type { SearchProvider } from '../search-provider.js';
import { catalogSpecs, collectOperations } from '../tools/catalog.js';
import { callTool, resultText, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

afterEach(() => vi.unstubAllGlobals());

const TENANT = 'aaaaaaaa-0000-4000-8000-00000000000a';
const HOME = 'bbbbbbbb-0000-4000-8000-00000000000b';
const GA = { token: 'ga', isGlobalAdmin: true, homeTenantId: HOME };

const corpus: SearchProvider = { name: 'stub', semanticCapable: true, size: 3, index: async () => {}, search: async () => [] };
const FULL = { knowledgeBase: corpus, eventTypeIndex: corpus, docs: { vector: corpus, sections: ['concepts', 'trust'] } };

/** Every operation of a role that takes all of the arguments. */
function operationsWith(role: keyof typeof ROLES, ...args: string[]) {
  const ctx = { ...ROLES[role], ...FULL };
  const reg = collectOperations(ctx);
  return catalogSpecs(ctx).flatMap((spec) => [...reg.operations(spec.name)]
    .filter(([, op]) => args.every((arg) => arg in op.input))
    .map(([key, op]) => ({ tool: spec.name, key, op, discriminator: spec.discriminator?.name })));
}

/** Answers every request with `body` and records the URLs. */
function recordRequests(body: unknown): string[] {
  const urls: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: unknown) => {
    urls.push(String(url));
    return { ok: true, status: 200, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  return urls;
}

const callAsGa = (tool: string, args: Record<string, unknown>): Promise<ToolCallResult> =>
  runWithCaller(GA, () => callTool({ ...ROLES.globalAdmin, ...FULL }, tool, args));

const notesOf = (result: ToolCallResult) => result.content.slice(1).map((block) => block.text).join(' ');

describe('tenantId', () => {
  it.each(Object.keys(ROLES) as Array<keyof typeof ROLES>)('%s: every operation refuses a domain and sends an id in lower case', (role) => {
    const operations = operationsWith(role, 'tenantId');
    expect(operations.length).toBeGreaterThan(5);
    for (const { tool, key, op } of operations) {
      const schema = op.input.tenantId as z.ZodType;
      expect(schema.safeParse('contoso.com').success, `${tool}.${key}`).toBe(false);
      expect(schema.parse(TENANT.toUpperCase()), `${tool}.${key}`).toBe(TENANT);
    }
  });

  it('a domain is refused before any request, and the answer says what is expected', async () => {
    const urls = recordRequests({});
    const result = await callAsGa('get_metrics', { metric: 'vulnerabilities', tenantId: 'contoso.com' });

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain('tenantId must be a GUID');
    expect(resultText(result)).toContain('not a name or a domain');
    expect(urls).toEqual([]);
  });
});

describe('a window whose start lies after its end', () => {
  /** What the operations with a window need besides it. */
  const REQUIRED: Record<string, unknown> = {
    query: 'q', store: 'backend', eventType: 'app_install_failed', cveId: 'CVE-2024-21447', appName: 'App', country: 'DE',
  };

  it('is refused by every operation with a window, before any request', async () => {
    const operations = operationsWith('globalAdmin', 'from', 'to');
    expect(operations.length).toBeGreaterThan(20);
    const urls = recordRequests({ success: true });
    for (const { tool, key, op, discriminator } of operations) {
      const required = Object.fromEntries(Object.entries(REQUIRED).filter(([arg]) => arg in op.input));
      const args = { ...required, ...(discriminator ? { [discriminator]: key } : {}), from: '2026-12-10T00:00:00Z', to: '2026-12-01T00:00:00Z' };
      const result = await callAsGa(tool, args);
      expect(result.isError, `${tool}.${key}`).toBe(true);
      expect(resultText(result), `${tool}.${key}`).toMatch(/from must|counts back from now/);
    }
    expect(urls).toEqual([]);
  });
});

describe('get_metrics for one tenant without a tenantId', () => {
  it('platform scope: a serial number needs its tenant, and the refusal says how to find it', async () => {
    const urls = recordRequests({ success: true });
    const result = await callAsGa('get_metrics', { metric: 'devices', serialNumber: 'SN-0001' });

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain('tenantId is required with serialNumber');
    expect(resultText(result)).toContain('find_sessions(serialNumber=');
    expect(urls).toEqual([]);
  });

  it('a tenant user asks for a serial number without one', async () => {
    const urls = recordRequests({ success: true });
    const result = await runWithCaller({ token: 'member', isGlobalAdmin: false },
      () => callTool(ROLES.tenantUser, 'get_metrics', { metric: 'devices', serialNumber: 'SN-0001' }));

    expect(result.isError).toBeFalsy();
    expect(urls).toHaveLength(1);
  });

  it('platform scope: the peer comparison names the tenant it stands for, only when the call did not', async () => {
    recordRequests({ success: true, groups: [] });

    expect(notesOf(await callAsGa('get_metrics', { metric: 'peers' }))).toContain(`your own tenant (${HOME})`);
    expect(notesOf(await callAsGa('get_metrics', { metric: 'peers', tenantId: TENANT }))).not.toContain('your own tenant');
  });
});

describe('the row order of find_sessions(by="filters")', () => {
  it('is promised only where the rows have one', async () => {
    recordRequests({ success: true, count: 0, sessions: [] });
    const plain = notesOf(await callAsGa('find_sessions', { status: 'Failed' }));
    const byProperty = notesOf(await callAsGa('find_sessions', { deviceProperties: { 'tpm_status.specVersion': '2.0' } }));

    expect(plain).toContain('The newest session comes first, across tenants too.');
    expect(plain).not.toContain('no time order');
    expect(byProperty).toContain('no time order');
    expect(byProperty).not.toContain('newest session comes first');
  });
});

describe('search_knowledge(source="docs") with an unknown section', () => {
  it('is refused with the sections there are', async () => {
    const result = await callAsGa('search_knowledge', { source: 'docs', query: 'roles', section: 'billing' });

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain('"concepts"');
    expect(resultText(result)).toContain('"trust"');
  });
});
