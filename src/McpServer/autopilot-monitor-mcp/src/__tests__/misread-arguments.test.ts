/**
 * Arguments a backend answers with an empty or a different result instead of an error. Each of these answers
 * looks valid, so the caller takes "0 found" or another tenant's figures for the truth: a domain or an
 * upper-case id as tenantId, a window whose start lies after its end, a serial number without its tenant,
 * a docs section that does not exist, a misspelled column, field or property name. The checks on tenantId and on the
 * window run over the whole catalog, so a new operation is held to them.
 */
import { readFileSync } from 'node:fs';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { z } from 'zod';
import { runWithCaller } from '../client.js';
import type { SearchProvider } from '../search-provider.js';
import { DEVICE_PROPERTY_EVENT_TYPES } from '../resource-catalog.js';
import { filterColumns } from '../tools/admin.js';
import { catalogSpecs, collectOperations } from '../tools/catalog.js';
import { cutAtMinScore } from '../tools/search.js';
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

/** Answers every request with `reply` (a function is asked per URL) and records the URLs. */
function recordRequests(reply: unknown): string[] {
  const urls: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: unknown) => {
    urls.push(String(url));
    const body: unknown = typeof reply === 'function' ? reply(String(url)) : reply;
    return { ok: true, status: 200, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  return urls;
}

const callAsGa = (tool: string, args: Record<string, unknown>): Promise<ToolCallResult> =>
  runWithCaller(GA, () => callTool({ ...ROLES.globalAdmin, ...FULL }, tool, args));

const bodyOf = (result: ToolCallResult) => JSON.parse(result.content[0].text) as Record<string, unknown>;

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

describe('find_sessions with a reboot range no session can meet', () => {
  it('is refused before any request; an equal pair is a range', async () => {
    const urls = recordRequests({ success: true, count: 0, sessions: [] });
    const result = await callAsGa('find_sessions', { rebootCountMin: 5, rebootCountMax: 2 });

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain('rebootCountMin (5) must not be above rebootCountMax (2)');
    expect(urls).toEqual([]);
    expect((await callAsGa('find_sessions', { rebootCountMin: 2, rebootCountMax: 2 })).isError).toBeFalsy();
  });
});

describe('deviceProperties', () => {
  const search = (key: string) => callAsGa('find_sessions', { deviceProperties: { [key]: 'x' } });

  it('takes exactly the event types the backend keeps in its device snapshot', () => {
    const source = readFileSync(
      new URL('../../../../Backend/AutopilotMonitor.Functions/Services/TableStorageService.AgentApi.cs', import.meta.url), 'utf8');
    const kept = /_deviceSnapshotEventTypes = [^{]*\{([^}]*)\}/.exec(source)?.[1].match(/"([^"]+)"/g)?.map((s) => s.slice(1, -1));
    expect([...DEVICE_PROPERTY_EVENT_TYPES].sort()).toEqual([...(kept ?? [])].sort());
  });

  it('refuses a key of an event type the snapshot does not keep, and names the way to such sessions', async () => {
    const urls = recordRequests({ success: true, count: 0, sessions: [] });
    for (const key of ['tmp_status.specVersion', 'wifi_signal_info.wifiSsid']) {
      const result = await search(key);
      expect(result.isError, key).toBe(true);
      expect(resultText(result), key).toContain('tpm_status');
      expect(resultText(result), key).toContain('find_sessions(by="event")');
    }
    expect(urls).toEqual([]);
  });

  it('an empty answer names a property the catalog does not list, and the ones it does', async () => {
    recordRequests({ success: true, count: 0, sessions: [] });
    const note = String(bodyOf(await search('tpm_status.specVersio')).devicePropertiesNote);

    expect(note).toContain('tpm_status.specVersio.');
    expect(note).toContain('tpm_status.specVersion,');
    expect(note).not.toContain('hardware_spec.');
    // The backend compares names without case, so a catalogued key in another case is no typo.
    expect(bodyOf(await search('TPM_Status.SpecVersion'))).not.toHaveProperty('devicePropertiesNote');
  });

  it('an answer with rows carries no note', async () => {
    recordRequests({ success: true, count: 1, sessions: [{ sessionId: TENANT }] });
    expect(bodyOf(await search('tpm_status.someNewProperty'))).not.toHaveProperty('devicePropertiesNote');
  });
});

describe('query_table with a filter on a column the table does not have', () => {
  const ROWS = [{ PartitionKey: 'p', RowKey: '1', Status: 'Failed' }, { PartitionKey: 'p', RowKey: '2', FailureReason: 'x' }];
  /** A backend that finds nothing with a filter and answers `sample` without one. */
  const backend = (sample: object[], nextLink?: string) => (url: string) =>
    (url.includes('filter=') ? { table: 'Sessions', count: 0, entities: [], nextLink } : { table: 'Sessions', count: sample.length, entities: sample });
  const query = (filter: string, more: object = {}) => callAsGa('query_table', { tableName: 'Sessions', filter, ...more });

  it('names the column and the ones there are, read from the same partition', async () => {
    const urls = recordRequests(backend(ROWS));
    const note = String(bodyOf(await query("Statuss eq 'Failed' and FailureReason ne ''", { partitionKey: 'p' })).filterNote);

    expect(note).toContain('has the column Statuss.');
    expect(note).toContain('Columns seen: FailureReason, PartitionKey, RowKey, Status.');
    expect(urls).toHaveLength(2);
    expect(urls[1]).toContain('partitionKey=p');
  });

  it('also on an empty page the storage wants continued', async () => {
    recordRequests(backend(ROWS, '/api/global/raw/tables/Sessions?continuation=x'));
    expect(bodyOf(await query("status eq 'Failed'")).filterNote).toContain('has the column status.');
  });

  it('stays silent where the filter is not the cause or the sample cannot tell', async () => {
    recordRequests(backend(ROWS));
    expect(bodyOf(await query("Status eq 'Statuss'"))).not.toHaveProperty('filterNote');
    recordRequests(backend([]));
    expect(bodyOf(await query("Statuss eq 'Failed'"))).not.toHaveProperty('filterNote');
  });

  it('a page with rows costs no second request', async () => {
    const urls = recordRequests({ table: 'Sessions', count: 2, entities: ROWS });
    expect(bodyOf(await query("Status eq 'Failed'"))).not.toHaveProperty('filterNote');
    expect(urls).toHaveLength(1);
  });

  it('a sample that fails leaves the answer as it was', async () => {
    vi.stubGlobal('fetch', vi.fn(async (url: unknown) => {
      const found = String(url).includes('filter=');
      const body = found ? { table: 'Sessions', count: 0, entities: [] } : { error: 'nope' };
      return { ok: found, status: found ? 200 : 400, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
    }));
    const result = await query("Statuss eq 'Failed'");
    expect(result.isError).toBeFalsy();
    expect(bodyOf(result)).toEqual({ table: 'Sessions', count: 0, entities: [] });
  });

  it('filterColumns reads the names, not the values, operators or type prefixes', () => {
    expect(filterColumns("(Status eq 'it''s Gone' or not IsX eq true) and StartedAt ge datetime'2026-12-01T00:00:00Z' and N gt 12L and N lt 1.5E3"))
      .toEqual(['Status', 'IsX', 'StartedAt', 'N']);
  });
});

describe('get_session with the tenantId of another tenant', () => {
  const OWNER = 'cccccccc-0000-4000-8000-00000000000c';
  const SESSION = 'dddddddd-0000-4000-8000-00000000000d';
  const reply = (url: string) => {
    if (url.includes('/time-attribution')) return { success: true, breakdown: { tenantId: OWNER, segments: [] } };
    // The stored report names no tenant (VulnerabilityCorrelationService writes these keys).
    if (url.includes('/vulnerability-report')) return { success: true, sessionId: SESSION, report: { scan_summary: {}, findings: [], not_evaluated: [], unmatched_software: [], matched_clean_software: [], data_freshness: {} } };
    if (url.includes('/events')) return { success: true, count: 0, events: [] };
    if (url.includes('/download-ticket')) return { url: '/x', blobName: 'b.zip' };
    return { success: true, session: { sessionId: SESSION, tenantId: OWNER, status: 'Failed', diagnosticsBlobName: 'b.zip' }, results: [], annotations: [] };
  };

  it.each(['record', 'diagnostics', 'timing', 'vulnerabilities', 'summary'])('view=%s names the session\'s own tenant', async (view) => {
    const urls = recordRequests(reply);
    const wrong = await callAsGa('get_session', { view, sessionId: SESSION, tenantId: TENANT });
    expect(wrong.isError, resultText(wrong)).toBeFalsy();
    expect(bodyOf(wrong).tenantNote).toBe(`This session belongs to tenant ${OWNER}, not to the tenantId of this call (${TENANT}).`);
    // The download ticket is made out to the tenant that holds the package.
    for (const url of urls.filter((u) => u.includes('/download-ticket'))) expect(url).toContain(OWNER);

    for (const tenantId of [OWNER, undefined]) {
      expect(bodyOf(await callAsGa('get_session', { view, sessionId: SESSION, tenantId }))).not.toHaveProperty('tenantNote');
    }
  });

  it('view=vulnerabilities reads the owner only where the answer can come from another tenant', async () => {
    const urls = recordRequests(reply);
    await callAsGa('get_session', { view: 'vulnerabilities', sessionId: SESSION });
    await runWithCaller({ token: 'member', isGlobalAdmin: false }, () =>
      callTool(ROLES.tenantUser, 'get_session', { view: 'vulnerabilities', sessionId: SESSION, tenantId: TENANT }));
    expect(urls).toHaveLength(2);
    for (const url of urls) expect(url).toContain('/vulnerability-report');
  });

  it('view=vulnerabilities still answers when the owner cannot be read', async () => {
    recordRequests((url: string) => {
      if (url.includes('/vulnerability-report')) return reply(url);
      throw new Error('owner lookup failed');
    });
    const result = await callAsGa('get_session', { view: 'vulnerabilities', sessionId: SESSION, tenantId: TENANT });
    expect(result.isError, resultText(result)).toBeFalsy();
    expect(bodyOf(result)).not.toHaveProperty('tenantNote');
  });
});

describe('get_tenants(view="list") with an unknown field', () => {
  it('is refused with the fields there are, a stored secret included', async () => {
    const urls = recordRequests({ tenants: [] });
    for (const fields of ['tenantId,region', 'teamsWebhookUrl']) {
      const result = await callAsGa('get_tenants', { view: 'list', fields });
      expect(result.isError, fields).toBe(true);
      expect(resultText(result), fields).toContain(`unknown key "${fields.split(',').at(-1)}"`);
      expect(resultText(result), fields).toContain('tenantRegionScope');
    }
    expect(urls).toEqual([]);
  });

  it('a known one goes out in its canonical spelling', async () => {
    const urls = recordRequests({ tenants: [] });
    expect((await callAsGa('get_tenants', { view: 'list', fields: 'TENANTID, domainname' })).isError).toBeFalsy();
    expect(new URL(urls[0]).searchParams.get('fields')).toBe('tenantId,domainName');
  });

  it('isHome is a field of the delegated list only', async () => {
    recordRequests({ tenants: [] });
    const asDelegated = await runWithCaller({ token: 'msp', isGlobalAdmin: false, delegatedTenantIds: [TENANT], homeTenantId: HOME },
      () => callTool(ROLES.delegated, 'get_tenants', { view: 'list', fields: 'tenantId,isHome' }));
    expect(asDelegated.isError, resultText(asDelegated)).toBeFalsy();
    expect((await callAsGa('get_tenants', { view: 'list', fields: 'tenantId,isHome' })).isError).toBe(true);
  });
});

describe('a minScore above every match', () => {
  const hits = [{ score: 0.42 }, { score: 0.8996 }];

  it('is named as the cause with the best score there was, rounded down', () => {
    const { kept, note } = cutAtMinScore(hits, 0.9, 0.1);
    expect(kept).toEqual([]);
    expect(note.minScoreNote).toContain('minScore=0.9 left out every match; the best one scores 0.899.');
    expect(note.minScoreNote).toContain('default 0.1');
  });

  it('is not named when something is left or nothing matched at all', () => {
    expect(cutAtMinScore(hits, 0.5, 0.1)).toEqual({ kept: [{ score: 0.8996 }], note: {} });
    expect(cutAtMinScore([], 0.9, 0.1)).toEqual({ kept: [], note: {} });
  });

  it.each([['query_events', { mode: 'search', sessionId: TENANT }], ['search_knowledge', { source: 'rules' }], ['search_knowledge', { source: 'docs' }]])(
    '%s %o says so in its answer', async (tool, args) => {
      recordRequests({ success: true, count: 1, events: [{ eventId: 'e1', sessionId: TENANT, tenantId: TENANT, eventType: 'app_install_failed', severity: 'Error', message: 'download stuck', timestamp: '2026-12-01T00:00:00Z' }] });
      // Honours minScore like the real providers, so asking it with the caller's value would lose the hit.
      const provider: SearchProvider = {
        ...corpus, search: async (_query, options) => [{ id: 'd', text: 'download', score: 0.3, metadata: { type: 'analyze-rule', section: 'trust' } }]
          .filter((hit) => hit.score >= (options?.minScore ?? 0)),
      };
      const ask = (more: object) => runWithCaller(GA, () => callTool(
        { ...ROLES.globalAdmin, ...FULL, knowledgeBase: provider, docs: { vector: provider, sections: ['trust'] } }, tool, { ...args, query: 'download warranty', ...more }));

      const strict = bodyOf(await ask({ minScore: 1 }));
      expect(strict.resultCount).toBe(0);
      expect(strict.minScoreNote).toContain('minScore=1 left out every match');
      const usual = bodyOf(await ask({}));
      expect(usual.resultCount).toBe(1);
      expect(usual).not.toHaveProperty('minScoreNote');
    });
});
