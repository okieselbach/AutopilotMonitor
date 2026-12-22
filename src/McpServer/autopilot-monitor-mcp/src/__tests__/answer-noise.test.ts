/**
 * What an answer leaves out because it says nothing, and what it must not lose with it:
 *  - the audit log without the sessions the retention deleted on its own, unless the read asks for them or names an
 *    action, an actor or an entity; the page says so;
 *  - audit and ops details as the object they hold instead of JSON text with escaped quotes;
 *  - `success: true` on a read, never on a write and never a false one;
 *  - the word about a cut telemetry result only on a cut result;
 *  - a guide before the changelog where both name the same error code.
 *
 * Samples: audit details as the session deletion writes them, an ops row as the maintenance run writes it, both with
 * placeholder ids.
 */
import { readFileSync } from 'node:fs';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { createToolCallContext, runWithCaller, runWithToolCallContext } from '../client.js';
import { parsedJsonText } from '../json-text.js';
import { MAX_RESULT_SIZE_CHARS, toolResultText } from '../tools/shared.js';
import type { CatalogContext } from '../tools/catalog.js';
import { foldErrorCodeHits } from '../tools/search.js';
import type { SearchResult } from '../search-provider.js';
import { callTool, resultText, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };
const MEMBER = { token: 'member', isGlobalAdmin: false };
const TENANT = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';
const SESSION = '0f0f0f0f-1111-4222-8333-444444444444';

afterEach(() => vi.unstubAllGlobals());

/** Every request answers with `body`; the requests are kept. */
function stubApi(body: unknown): URL[] {
  const sent: URL[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: unknown) => {
    sent.push(new URL(String(url)));
    return { ok: true, status: 200, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  return sent;
}

const bodyOf = (result: ToolCallResult) => {
  expect(result.isError, resultText(result)).toBeFalsy();
  return JSON.parse(resultText(result)) as Record<string, unknown>;
};
const notesOf = (result: ToolCallResult) => result.content.map((c) => c.text).filter((text) => text.startsWith('Notes: '));

// The writer serializes a string dictionary whose totals are JSON text of their own (SessionDeletionHandler).
const DELETION_DETAILS = JSON.stringify({
  manifestId: '08DF000000000000_0000000000000000',
  durationMs: '3725',
  totalsByTable: JSON.stringify({ events: 841, ruleResults: 6, sessionAnnotations: 0 }),
  stepsCount: '18',
});
const AUDIT_ROW = {
  id: '!2516044026357468888_0', tenantId: TENANT, action: 'deletion_completed', entityType: 'Session', entityId: SESSION,
  performedBy: 'system (admin: admin@contoso.example)', timestamp: '2026-12-22T00:09:24.2531111Z', details: DELETION_DETAILS,
};
const AUDIT_PAGE = { success: true, count: 1, logs: [AUDIT_ROW], nextLink: '/api/global/audit/logs?pageSize=50&continuation=c2&excludeRetentionDeletions=true' };

const EXCLUDE = 'excludeRetentionDeletions';

describe('query_logs(source="audit") — the retention\'s own deletions', () => {
  const audit = (args: Record<string, unknown> = {}, role: Partial<CatalogContext> = ROLES.globalAdmin, caller = GA) =>
    runWithCaller(caller, () => callTool(role, 'query_logs', { source: 'audit', ...args }));

  it('are left out by default, and the first page says so and how to get them', async () => {
    const sent = stubApi(AUDIT_PAGE);
    const body = bodyOf(await audit());

    expect(sent[0].searchParams.get(EXCLUDE)).toBe('true');
    expect(body.omittedNote).toContain('includeDeletions=true');
    expect(body.omittedNote).toContain('Deletions an admin started are in the list');
  });

  it('are left out for a tenant member too, on the tenant route', async () => {
    const sent = stubApi(AUDIT_PAGE);
    bodyOf(await audit({ entityType: 'Session' }, ROLES.tenantAdmin, MEMBER));

    expect(sent[0].pathname).toBe('/api/audit/logs');
    expect(sent[0].searchParams.get(EXCLUDE)).toBe('true');
  });

  // Whoever names the deletion, its performer or one session asks for exactly those rows.
  it.each([
    { includeDeletions: true }, { action: 'deletion_completed' }, { performedBy: 'system (maintenance)' }, { entityId: SESSION },
  ])('come with %j, without a marker', async (args) => {
    const sent = stubApi(AUDIT_PAGE);
    const body = bodyOf(await audit(args));

    expect(sent[0].searchParams.has(EXCLUDE)).toBe(false);
    expect(body).not.toHaveProperty('omittedNote');
  });

  it('stay out on a follow-up page, whose nextLink carries the choice, without repeating the marker', async () => {
    const sent = stubApi({ ...AUDIT_PAGE, nextLink: undefined });
    const body = bodyOf(await audit({ continuation: AUDIT_PAGE.nextLink }));

    expect(sent[0].searchParams.get(EXCLUDE)).toBe('true');
    expect(body).not.toHaveProperty('omittedNote');
  });

  it('the backend reads the parameter under this name', () => {
    const source = readFileSync(new URL('../../../../Backend/AutopilotMonitor.Functions/Functions/Admin/AuditLogFilterRequest.cs', import.meta.url), 'utf8');
    expect(source).toContain(`query["${EXCLUDE}"]`);
    expect(source).toContain(`Add(extras, "${EXCLUDE}",`);
  });
});

describe('details as the object they hold', () => {
  it('an audit row, its totals included; every other column stays as stored', async () => {
    stubApi(AUDIT_PAGE);
    const body = bodyOf(await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'query_logs', { source: 'audit' })));

    expect(body.logs).toEqual([{
      ...AUDIT_ROW,
      details: {
        manifestId: '08DF000000000000_0000000000000000', durationMs: '3725', stepsCount: '18',
        totalsByTable: { events: 841, ruleResults: 6, sessionAnnotations: 0 },
      },
    }]);
  });

  it('an ops row; one without details stays without', async () => {
    const row = { id: 'Maintenance_1', category: 'Maintenance', eventType: 'MaintenanceCompleted', severity: 'Info', message: 'm', timestamp: '2026-12-22T04:00:41Z' };
    stubApi({ success: true, count: 2, events: [{ ...row, details: '{"durationMs":41001,"stepsMs":{"usageData":3352},"failed":{},"notDue":["ensureTables"]}' }, row] });
    const body = bodyOf(await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'query_logs', { source: 'ops' })));

    expect(body.events).toEqual([{ ...row, details: { durationMs: 41001, stepsMs: { usageData: 3352 }, failed: {}, notDue: ['ensureTables'] } }, row]);
  });

  it('leaves text alone that only looks like JSON, and values that are no text', () => {
    for (const value of ['', 'plain text', '[info] agent started', '{not json}', '42', '"quoted"', 7, null, undefined, true]) {
      expect(parsedJsonText(value)).toBe(value);
    }
    expect(parsedJsonText('[{"a":"{\\"b\\":[1]}"}]')).toEqual([{ a: { b: [1] } }]);
  });
});

describe('success: true', () => {
  const answer = async (data: unknown, readOnly: boolean) => {
    const context = createToolCallContext('demo', 'cid', undefined, { declared: new Set(), args: {}, readOnly });
    const result = await runWithToolCallContext(context, () => toolResultText(data, MAX_RESULT_SIZE_CHARS.small));
    return JSON.parse(result.content[0].text) as unknown;
  };

  it('is left out of a read and kept on a write', async () => {
    expect(await answer({ success: true, count: 0 }, true)).toEqual({ count: 0 });
    expect(await answer({ success: true, message: 'saved' }, false)).toEqual({ success: true, message: 'saved' });
  });

  it('a false one stays, and so does one inside the answer', async () => {
    expect(await answer({ success: false, reason: 'r' }, true)).toEqual({ success: false, reason: 'r' });
    expect(await answer({ steps: [{ success: true }] }, true)).toEqual({ steps: [{ success: true }] });
    expect(await answer([{ success: true }], true)).toEqual([{ success: true }]);
  });

  it('the catalog tells reads from writes', async () => {
    stubApi({ success: true, count: 0, sessions: [] });
    expect(bodyOf(await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', {})))).not.toHaveProperty('success');
    stubApi({ success: true, sessionId: SESSION, lane: 'globaladmin', annotations: [] });
    const write = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'manage_session',
      { action: 'annotate', sessionId: SESSION, note: 'checked' }));
    expect(bodyOf(write)).toHaveProperty('success', true);
  });
});

describe('query_logs(source="telemetry") — a cut result', () => {
  const telemetry = async (body: object) => {
    stubApi({ success: true, source: 'backend', timespan: 'PT1H', budgetSeconds: 30, elapsedMs: 12, tables: [], ...body });
    return runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'query_logs', { source: 'telemetry', query: 'traces | take 1' }));
  };

  it('says what to do; a complete one says nothing about it', async () => {
    const cut = await telemetry({ partial: true, partialReason: 'result size' });
    expect(bodyOf(cut)).toMatchObject({ partial: true, partialReason: 'result size', partialNote: expect.stringContaining('narrow the window') });

    const whole = await telemetry({});
    expect(bodyOf(whole)).not.toHaveProperty('partialNote');
    expect([...notesOf(cut), ...notesOf(whole)]).toEqual([]);
  });
});

describe('foldErrorCodeHits: sections that name the same error code', () => {
  const hit = (id: string, section: string, score = 1): SearchResult => ({ id, text: id, score, metadata: { section } });

  it('puts the guides before the changelog, each group in the order it came', () => {
    const hits = [hit('changelog/agent', 'changelog'), hit('portal-guide/x', 'portal-guide'), hit('changelog/platform', 'changelog'), hit('troubleshooting/y', 'troubleshooting')];
    expect(foldErrorCodeHits([], hits).map((r) => r.id)).toEqual(['portal-guide/x', 'troubleshooting/y', 'changelog/agent', 'changelog/platform']);
  });

  it('decides only a tie: a changelog section with the better score stays ahead', () => {
    const results = [hit('changelog/agent', 'changelog', 0.8), hit('portal-guide/x', 'portal-guide', 0.4)];
    expect(foldErrorCodeHits(results, []).map((r) => r.id)).toEqual(['changelog/agent', 'portal-guide/x']);
    // The literal hit replaces the weaker semantic score of the same section.
    expect(foldErrorCodeHits(results, [hit('portal-guide/x', 'portal-guide')]).map((r) => [r.id, r.score]))
      .toEqual([['portal-guide/x', 1], ['changelog/agent', 0.8]]);
  });
});
