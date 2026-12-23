/**
 * What an argument's text promises, checked against what the argument does: a value named as an example exists, an
 * argument of one metric says which, days names the metrics that have no window, a bound is a number someone chose,
 * and advice in an answer names only arguments the operation takes. Also the start window of the event and CVE
 * searches, and booleans sent as text by a client that holds the tool list of an earlier build.
 *
 * Example values are looked up in the backend sources that write them, never in the catalog.
 */
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { z } from 'zod';
import { runWithCaller } from '../client.js';
import { catalogSpecs, collectOperations } from '../tools/catalog.js';
import { recallSummary } from '../tools/search.js';
import { callTool, captureTools, resultText, ROLES } from './helpers/catalog-harness.js';

afterEach(() => vi.unstubAllGlobals());

type RoleName = keyof typeof ROLES;
const roleNames = Object.keys(ROLES) as RoleName[];

/** Each argument of a role's catalog as a client reads it, with the operations that take it. */
function argumentsOf(role: RoleName) {
  const tools = captureTools(ROLES[role]);
  const reg = collectOperations(ROLES[role]);
  return catalogSpecs(ROLES[role]).filter((spec) => tools[spec.name]).flatMap((spec) => {
    const wire = z.toJSONSchema(tools[spec.name].inputSchema, { io: 'input', unrepresentable: 'any' });
    const properties = wire.properties as Record<string, { description?: string; type?: string; minimum?: number; maximum?: number }>;
    const operations = [...reg.operations(spec.name)];
    return Object.entries(properties).filter(([arg]) => arg !== spec.discriminator?.name).map(([arg, property]) => ({
      tool: spec.name, arg, ...property, text: property.description ?? '',
      operations: operations.map(([name]) => name),
      takenBy: operations.filter(([, op]) => arg in op.input).map(([name]) => name),
    }));
  });
}

const BACKEND = fileURLToPath(new URL('../../../../Backend/AutopilotMonitor.Functions', import.meta.url));

/** The C# sources of the backend, as one text. */
const backendSources = (): string => readdirSync(BACKEND, { recursive: true, encoding: 'utf8' })
  .filter((file) => file.endsWith('.cs') && !/^(bin|obj)[\\/]/.test(file))
  .map((file) => readFileSync(join(BACKEND, file), 'utf8')).join('\n');

/** The arguments many operations share: their names say nothing about which operation takes them. */
const SHARED_NAMES = ['tenantId', 'days', 'from', 'to', 'pageSize', 'continuation', 'severity', 'source', 'topK', 'minScore', 'includeAnalysis'];

const quoted = (text: string) => [...text.matchAll(/"([^"]+)"/g)].map((match) => match[1]);

describe('argument texts', () => {
  it.each(roleNames)('%s: an argument of one metric names that metric', (role) => {
    const single = argumentsOf(role).filter((a) => a.tool === 'get_metrics' && a.takenBy.length === 1);
    expect(single.length).toBeGreaterThan(5);
    expect(single.filter((a) => !a.text.startsWith(a.takenBy[0])).map((a) => `${a.arg}: ${a.text}`)).toEqual([]);
  });

  it.each(roleNames)('%s: a shared argument that only some operations take names them, or the others', (role) => {
    const partial = argumentsOf(role).filter((a) => SHARED_NAMES.includes(a.arg) && a.takenBy.length < a.operations.length);
    expect(partial.length).toBeGreaterThan(5);
    const names = (a: (typeof partial)[number]) => {
      const text = a.text.replace('ranking', 'tenant_activity'); // the one paged view of that metric
      const all = (ops: string[]) => ops.every((op) => new RegExp(`\\b${op}\\b`).test(text));
      return all(a.takenBy) || all(a.operations.filter((op) => !a.takenBy.includes(op)));
    };
    // from and to stand for days ("instead of days"), so its names count for them.
    const spoken = (a: (typeof partial)[number]) => names(a)
      || (['from', 'to'].includes(a.arg) && partial.some((b) => b.tool === a.tool && b.arg === 'days' && names(b)));
    expect(partial.filter((a) => !spoken(a)).map((a) => `${a.tool}.${a.arg}: ${a.text}`)).toEqual([]);
  });

  it('a scoped argument is one that some operations of the tool do not take', () => {
    const all = argumentsOf('globalAdmin');
    const idle = catalogSpecs(ROLES.globalAdmin).flatMap((spec) => (spec.scopedArgs ?? [])
      .filter((arg) => !all.some((a) => a.tool === spec.name && a.arg === arg && a.takenBy.length < a.operations.length))
      .map((arg) => `${spec.name}.${arg}`));
    expect(idle).toEqual([]);
  });

  it.each(roleNames)('%s: days names exactly the metrics without a window', (role) => {
    const days = argumentsOf(role).find((a) => a.tool === 'get_metrics' && a.arg === 'days')!;
    const without = days.operations.filter((metric) => !days.takenBy.includes(metric));
    const named = days.text.slice(days.text.indexOf('Not for'));
    expect(days.text).toContain('Not for');
    expect(days.operations.filter((metric) => new RegExp(`\\b${metric}\\b`).test(named)).sort()).toEqual([...without].sort());
  });

  it.each(roleNames)('%s: no bound is the largest integer of the language', (role) => {
    const unbounded = argumentsOf(role).filter((a) => Math.abs(a.maximum ?? 0) > 1e9 || Math.abs(a.minimum ?? 0) > 1e9);
    expect(unbounded.map((a) => `${a.tool}.${a.arg}`)).toEqual([]);
  });

  it('audit filters name actions, types and actors that the backend writes', () => {
    const sources = backendSources();
    const text = (arg: string) => argumentsOf('globalAdmin').find((a) => a.tool === 'query_logs' && a.arg === arg)!.text;
    const actions = [...quoted(text('action')), ...text('action').match(/\b[A-Z]{5,}\b/g)!];
    const values = [...actions, ...quoted(text('entityType')), ...quoted(text('performedBy')).filter((v) => !v.includes('@'))];
    expect(actions).toEqual(expect.arrayContaining(['CREATE', 'UPDATE', 'PATCH', 'DELETE', 'deletion_started']));
    expect(values.length).toBeGreaterThan(8);
    expect(values.filter((value) => !sources.includes(`"${value}"`))).toEqual([]);
    // The former examples: no writer has them, so a filter on them reads as "nothing happened".
    for (const invented of ['config_updated', 'Device']) expect(values).not.toContain(invented);
  });

  it('a source is a collector, not an app', () => {
    const source = argumentsOf('globalAdmin').find((a) => a.tool === 'query_events' && a.arg === 'source')!;
    expect(quoted(source.text)).toEqual(['ImeLogTracker', 'DecisionEngine']);
  });

  it('the advice on a truncated search names no argument the search does not take', () => {
    const search = collectOperations(ROLES.globalAdmin).operations('query_events').get('search')!.input;
    const others = argumentsOf('globalAdmin').filter((a) => a.tool === 'query_events' && !(a.arg in search)).map((a) => a.arg);
    expect(others).toContain('severity');
    expect(recallSummary('event-type-index', true).recallNote).toContain('sessionId');
    for (const settled of [false, true]) {
      const { recallNote } = recallSummary('event-type-index', true, undefined, settled);
      // "to" and "from" are also plain words.
      expect(others.filter((arg) => arg.length > 4 && recallNote!.includes(arg))).toEqual([]);
    }
  });
});

/** Answers every request with `body` and records the URLs. */
function recordRequests(body: unknown): URL[] {
  const urls: URL[] = [];
  vi.stubGlobal('fetch', vi.fn(async (input: unknown) => {
    urls.push(new URL(String(input), 'https://api.example.net'));
    return {
      ok: true, status: 200, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body),
    } as unknown as Response;
  }));
  return urls;
}

const GA = { token: 'ga', isGlobalAdmin: true };
const EMPTY_PAGE = { success: true, count: 0, sessions: [] };

describe('the start window of the event and CVE searches', () => {
  const searches = [
    { by: 'event', eventType: 'app_install_failed', path: '/api/global/search/sessions-by-event' },
    { by: 'cve', cveId: 'CVE-2024-21447', path: '/api/global/search/sessions-by-cve' },
  ];

  it.each(searches)('by=$by sends from and to, and turns days into a start', async ({ path, ...args }) => {
    const urls = recordRequests(EMPTY_PAGE);
    await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', { ...args, from: '2026-12-20T00:00:00Z', to: '2026-12-22T00:00:00Z' }));
    await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', { ...args, days: 2, to: '2026-12-22T00:00:00Z' }));
    await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', args));

    expect(urls.map((u) => u.pathname)).toEqual([path, path, path]);
    const instant = (u: URL, name: string) => (u.searchParams.has(name) ? new Date(u.searchParams.get(name)!).toISOString() : null);
    expect(urls.map((u) => [instant(u, 'startedAfter'), instant(u, 'startedBefore')])).toEqual([
      ['2026-12-20T00:00:00.000Z', '2026-12-22T00:00:00.000Z'],
      ['2026-12-20T00:00:00.000Z', '2026-12-22T00:00:00.000Z'],
      [null, null],
    ]);
  });

  it.each(searches)('by=$by continues in the window its nextLink carries', async ({ path, ...args }) => {
    const urls = recordRequests(EMPTY_PAGE);
    const link = `${path}?pageSize=50&continuation=abc&startedAfter=2026-12-20T00%3A00%3A00Z`;
    await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'find_sessions', { by: args.by, continuation: link }));
    expect(urls[0].searchParams.get('startedAfter')).toBe('2026-12-20T00:00:00Z');
  });
});

describe('booleans as text', () => {
  const flags = argumentsOf('globalAdmin').filter((a) => a.type === 'boolean');

  it('every boolean argument reads as a boolean and takes its text form', () => {
    expect(flags.length).toBeGreaterThanOrEqual(18);
    const tools = captureTools(ROLES.globalAdmin);
    for (const { tool, arg } of flags) {
      const wire = tools[tool].inputSchema.shape[arg];
      expect([wire.safeParse('true').data, wire.safeParse('false').data, wire.safeParse(true).data], `${tool}.${arg}`).toEqual([true, false, true]);
      for (const other of ['yes', 'TRUE', '1', 1, '']) expect(wire.safeParse(other).success, `${tool}.${arg} ${String(other)}`).toBe(false);
    }
  });

  it('a call with the text form does what the boolean does', async () => {
    const audit = (includeDeletions: unknown) => runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'query_logs', { source: 'audit', includeDeletions }));
    const urls = recordRequests({ success: true, count: 0, logs: [] });
    const results = [await audit('true'), await audit(true), await audit('false')];
    expect(results.map((r) => r.isError ?? false)).toEqual([false, false, false]);
    expect(urls.map((u) => u.searchParams.get('excludeRetentionDeletions'))).toEqual([null, null, 'true']);
    expect(JSON.parse(resultText(results[2]))).toHaveProperty('omittedNote');
  });
});
