/**
 * find_sessions' fields= projection: the keys come from the backend's projection, unknown keys are
 * refused, the event, CVE and location searches answer lean rows that name what they leave out, a
 * follow-up page keeps (or, when it names its own fields, replaces) the projection its nextLink
 * carries, and fields="all" brings the full rows back.
 *
 * Pure unit tests: fetch is stubbed and records every backend request; the arguments pass the
 * registered wire schema before the registered handler runs, as in a real call.
 */
import { readFileSync } from 'node:fs';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { z } from 'zod';
import { runWithCaller } from '../client.js';
import { ALL_FIELDS, CVE_ROW_KEY, LEAN_LOCATION_ROW_KEYS, SESSION_FIELD_KEYS, parseSessionFields } from '../tools/session-fields.js';
import { captureTools, ROLES } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };
const backendFile = (path: string) => readFileSync(new URL(`../../../../Backend/AutopilotMonitor.Functions/${path}`, import.meta.url), 'utf8');

afterEach(() => vi.unstubAllGlobals());

interface Call {
  requests: URL[];
  isError: boolean;
  text: string;
  body: Record<string, unknown>;
}

/** One find_sessions call as a client makes it, against a backend that answers `reply` for any path. */
async function findSessions(args: Record<string, unknown>, reply: (url: URL) => object = () => ({ success: true, count: 0, sessions: [] })): Promise<Call> {
  const requests: URL[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    const parsed = new URL(String(url));
    requests.push(parsed);
    const body = reply(parsed);
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  const { handler, inputSchema } = captureTools(ROLES.globalAdmin).find_sessions;
  const result = await runWithCaller(GA, () => handler(inputSchema.parse(args)));
  const text = result.content.map((block) => ('text' in block ? block.text : '')).join('\n');
  let body: Record<string, unknown> = {};
  try { body = JSON.parse((result.content[0] as { text: string }).text); } catch { /* an error text */ }
  return { requests, isError: Boolean(result.isError), text, body };
}

const omittedFrom = (shown: readonly string[]) => SESSION_FIELD_KEYS.filter((key) => !shown.includes(key));

describe('parseSessionFields', () => {
  it('returns the known keys once, in canonical spelling and order', () => {
    expect(parseSessionFields(' OSBUILD, deviceName ,deviceName,sessionid')).toEqual(['sessionId', 'deviceName', 'osBuild']);
  });

  it('takes "all" alone, in any case', () => {
    expect(parseSessionFields('All')).toBe(ALL_FIELDS);
    expect(() => parseSessionFields('all,deviceName')).toThrow(/unknown key "all"/);
  });

  it('refuses an unknown key and names it, and refuses an empty list', () => {
    expect(() => parseSessionFields('deviceNmae,status')).toThrow(/unknown key "deviceNmae"/);
    expect(() => parseSessionFields(' , ')).toThrow(/no key given/);
  });

  it('takes a route key only on its route', () => {
    expect(() => parseSessionFields('cve')).toThrow(/unknown key "cve"/);
    expect(parseSessionFields('cve,status', [CVE_ROW_KEY])).toEqual(['status', 'cve']);
  });
});

describe('the keys match their sources', () => {
  it('SESSION_FIELD_KEYS are exactly the keys the backend projects', () => {
    const projected = [...backendFile('Helpers/SessionFieldProjection.cs').matchAll(/fields\.Contains\("([A-Za-z]+)"\)/g)].map((m) => m[1]);
    expect(projected).toContain('sessionId'); // the pattern still finds the projection
    expect([...SESSION_FIELD_KEYS]).toEqual(projected);
  });

  it('the description of fields names every key', () => {
    const description = z.globalRegistry.get(captureTools(ROLES.globalAdmin).find_sessions.inputSchema.shape.fields)?.description ?? '';
    for (const key of [...SESSION_FIELD_KEYS, CVE_ROW_KEY, 'geoCity', 'totalAppCount', 'hasDoTelemetry', 'doPercentPeerCaching']) {
      expect(description).toMatch(new RegExp(`\\b${key}\\b`));
    }
  });

  it('the cve key is the one the backend writes', () => {
    expect(backendFile('Functions/Sessions/SearchSessionsByCveFunction.cs')).toContain(`internal const string CveKey = "${CVE_ROW_KEY}";`);
  });

  it('LEAN_LOCATION_ROW_KEYS are the keys of the lean location row', () => {
    const wire = readFileSync(new URL('../generated/wire-types.generated.ts', import.meta.url), 'utf8');
    const block = /export interface LocationSessionLeanRow \{([\s\S]*?)\n\}/.exec(wire)?.[1] ?? '';
    const keys = [...block.matchAll(/^ {2}(\w+)\??:/gm)].map((m) => m[1]);
    expect(keys).toContain('sessionId');
    expect([...LEAN_LOCATION_ROW_KEYS]).toEqual(keys);
  });
});

const EVENT = { by: 'event', eventType: 'script_failed' };
const CVE = { by: 'cve', cveId: 'CVE-2025-0411' };
// The lean rows chosen on 2026-12-20: who, what, when, why it failed, which agent and where (by="cve" adds the CVE).
const LEAN = [
  'sessionId', 'tenantId', 'status', 'failureReason', 'deviceName', 'serialNumber', 'manufacturer', 'model',
  'startedAt', 'completedAt', 'durationSeconds', 'enrollmentType', 'agentVersion', 'geoCountry',
];
const indexRoutes = [
  ['filters', { by: 'filters', status: 'Failed' }, LEAN, '/api/global/search/sessions'],
  ['event', EVENT, LEAN, '/api/global/search/sessions-by-event'],
  ['cve', CVE, [...LEAN, 'cve'], '/api/global/search/sessions-by-cve'],
] as const;

describe.each(indexRoutes)('find_sessions(by="%s") rows', (by, args, lean, path) => {
  const link = (query: string) => `${path}?pageSize=50&continuation=tok&${query}`;

  it('a first page without fields asks for the lean rows and names every key they leave out', async () => {
    const call = await findSessions({ ...args });

    expect(call.requests).toHaveLength(1);
    expect(call.requests[0].searchParams.get('fields')?.split(',').sort()).toEqual([...lean].sort());
    expect(call.body.omittedFields).toEqual(omittedFrom(LEAN));
    expect(call.body.omittedNote).toMatch(/fields="all"/);
    expect(String(call.body.omittedNote).includes('These rows carry cve')).toBe(by === 'cve');
  });

  it('fields names the keys it keeps', async () => {
    const call = await findSessions({ ...args, fields: by === 'cve' ? 'connectionType,cve,deviceName' : 'osBuild,deviceName' });

    expect(call.requests[0].searchParams.get('fields')).toBe(by === 'cve' ? 'deviceName,connectionType,cve' : 'deviceName,osBuild');
    expect(call.body).not.toHaveProperty('omittedFields');
  });

  it('fields="all" asks for the full rows, also on a follow-up whose nextLink carries a projection', async () => {
    const first = await findSessions({ ...args, fields: 'all' });
    const followUp = await findSessions({ by, continuation: link('fields=sessionId%2CdeviceName'), fields: 'all' });

    for (const call of [first, followUp]) {
      expect(call.requests[0].searchParams.has('fields')).toBe(false);
      expect(call.body).not.toHaveProperty('omittedFields');
    }
  });

  it('a follow-up keeps the projection of its nextLink and repeats no marker', async () => {
    const call = await findSessions({ by, continuation: link('fields=sessionId%2CosBuild') });

    expect(call.requests[0].searchParams.get('fields')).toBe('sessionId,osBuild');
    expect(call.body).not.toHaveProperty('omittedFields');
  });

  it('fields on a follow-up replaces the projection of its nextLink', async () => {
    const call = await findSessions({ by, continuation: link('fields=sessionId'), fields: 'status' });

    expect(call.requests[0].searchParams.get('fields')).toBe('status');
  });

  it('an unknown key is refused before any backend call', async () => {
    const call = await findSessions({ ...args, fields: 'deviceNmae' });

    expect(call.isError).toBe(true);
    expect(call.text).toMatch(/unknown key "deviceNmae"/);
    expect(call.requests).toHaveLength(0);
  });
});

describe('find_sessions(by="filters") fields', () => {
  const link = (query: string) => `/api/global/search/sessions?pageSize=50&continuation=tok&status=Failed&${query}`;

  it('refuses an unknown key and sends none for "all"', async () => {
    expect((await findSessions({ by: 'filters', fields: 'geoCity' })).text).toMatch(/unknown key "geoCity"/);
    expect((await findSessions({ by: 'filters', fields: 'all', continuation: link('fields=sessionId') })).requests[0].searchParams.has('fields')).toBe(false);
  });

  it('fields on a follow-up replaces the projection of its nextLink', async () => {
    const call = await findSessions({ by: 'filters', continuation: link('fields=sessionId'), fields: 'sessionId,osBuild' });

    expect(call.requests[0].searchParams.get('fields')).toBe('sessionId,osBuild');
  });

  it('format="raw" passes its PascalCase columns through', async () => {
    const call = await findSessions({ by: 'filters', format: 'raw', fields: 'SessionId,OsEdition' });

    expect(call.requests[0].pathname).toBe('/api/global/raw/sessions');
    expect(call.requests[0].searchParams.get('fields')).toBe('SessionId,OsEdition');
  });

  it('format="raw" without fields answers every stored column, empty ones included, and no marker', async () => {
    const row = { RowKey: 'r1', SessionId: 's1', FailureReason: '' };
    const call = await findSessions({ by: 'filters', format: 'raw' }, () => ({ success: true, count: 1, sessions: [row] }));

    expect(call.requests[0].searchParams.has('fields')).toBe(false);
    expect(call.body.sessions).toEqual([row]);
    expect(call.body).not.toHaveProperty('omittedFields');
  });

  // An exact filter names its value; a range or a prefix leaves it open, so the row has to say it.
  it.each([
    [{ rebootCountMin: 5 }, ['rebootCount']],
    [{ rebootCountMin: 2, rebootCountMax: 4, osBuild: '26100' }, ['osBuild', 'rebootCount']],
    [{ imeAgentVersionPrefix: '1.109.' }, ['imeAgentVersion']],
    [{ imeAgentVersion: '1.109.102.0', connectionType: 'WiFi' }, []],
  ])('lean rows of %j also carry %j', async (filter, columns) => {
    const call = await findSessions({ by: 'filters', ...filter });

    expect(call.requests[0].searchParams.get('fields')).toBe([...LEAN, ...columns].join(','));
    expect(call.body.omittedFields).toEqual(omittedFrom([...LEAN, ...columns]));
  });
});

describe('full session rows leave out the columns without a value', () => {
  // Cut from a full row as the search routes answer it: most of the text columns of a session that went well are empty.
  const FULL = {
    sessionId: 's1', status: 'Succeeded', failureReason: '', failureSource: '', reconcileReason: '', deletionState: '',
    rebootCount: 0, isCloudPc: false, osBuild: '26200.8524',
  };
  const TRIMMED = { sessionId: 's1', status: 'Succeeded', rebootCount: 0, isCloudPc: false, osBuild: '26200.8524' };
  const reply = () => ({ success: true, count: 1, sessions: [FULL] });

  it.each([{ by: 'filters' }, EVENT, CVE])('fields="all" of %j', async (args) => {
    expect((await findSessions({ ...args, fields: 'all' }, reply)).body.sessions).toEqual([TRIMMED]);
  });

  it('a projected row keeps them: the caller named the column, or the marker did not list it', async () => {
    expect((await findSessions({ by: 'filters' }, reply)).body.sessions).toEqual([FULL]);
    expect((await findSessions({ by: 'filters', fields: 'sessionId,failureReason' }, reply)).body.sessions).toEqual([FULL]);
  });

  it('get_session(view="record"), whose session stands in one envelope', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => {
      const body = { success: true, session: FULL };
      return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
    }));
    const { handler, inputSchema } = captureTools(ROLES.globalAdmin).get_session;
    const result = await runWithCaller(GA, () => handler(inputSchema.parse({ view: 'record', sessionId: '0f0f0f0f-1111-4222-8333-444444444444' })));

    expect(JSON.parse(result.content[0].text)).toEqual({ session: TRIMMED, analysis: null });
  });
});

describe('find_sessions(by="location") fields', () => {
  // The route's two shapes as the backend writes them: the lean row, and the full row with every column.
  const lean = (n: number) => ({
    sessionId: `s${n}`, tenantId: 't', serialNumber: `SN${n}`, deviceName: `DEV-${n}`, manufacturer: 'Lenovo', model: 'T14',
    startedAt: '2026-12-14T14:14:00Z', status: 'Succeeded', failureReason: '', enrollmentType: 'v1', geoCountry: 'DE',
    geoCity: 'Falkenstein', isCloudPc: false, totalAppCount: 9, hasDoTelemetry: false, doPercentPeerCaching: 0,
  });
  const full = (n: number) => ({ ...lean(n), osBuild: '26100.3476', connectionType: n === 1 ? 'WiFi' : 'Ethernet', doBytesFromPeers: 0 });
  const reply = (url: URL) => {
    const rows = url.searchParams.get('full') === '1' ? [full(1), full(2)] : [lean(1), lean(2)];
    return { success: true, sessions: rows, totalCount: rows.length };
  };
  const LOCATION = { by: 'location', country: 'DE', pageSize: 1 };

  it('without fields answers the lean rows and names every key they leave out', async () => {
    const call = await findSessions(LOCATION, reply);

    expect(call.requests[0].searchParams.has('full')).toBe(false);
    expect(call.body.sessions).toEqual([lean(1)]);
    expect(call.body.omittedFields).toEqual(omittedFrom(LEAN_LOCATION_ROW_KEYS));
  });

  it('keys of the lean row are projected from the lean rows', async () => {
    const call = await findSessions({ ...LOCATION, fields: 'geoCity,deviceName' }, reply);

    expect(call.requests[0].searchParams.has('full')).toBe(false);
    expect(call.body.sessions).toEqual([{ deviceName: 'DEV-1', geoCity: 'Falkenstein' }]);
    expect(call.body).not.toHaveProperty('omittedFields');
  });

  it('a key beyond the lean row asks for the full rows; a key a row lacks is null', async () => {
    const call = await findSessions({ ...LOCATION, fields: 'connectionType,autopilotGroupTag' }, reply);

    expect(call.requests[0].searchParams.get('full')).toBe('1');
    expect(call.body.sessions).toEqual([{ connectionType: 'WiFi', autopilotGroupTag: null }]);
  });

  it('"all" answers the full rows without their empty columns', async () => {
    const call = await findSessions({ ...LOCATION, fields: 'all' }, reply);

    expect(call.requests[0].searchParams.get('full')).toBe('1');
    const { failureReason: _empty, ...row } = full(1);
    expect(call.body.sessions).toEqual([row]);
  });

  it('the nextLink keeps the projection, and a follow-up with its own fields replaces it', async () => {
    const first = await findSessions({ ...LOCATION, fields: 'connectionType' }, reply);
    const nextLink = String(first.body.nextLink);

    const kept = await findSessions({ by: 'location', continuation: nextLink }, reply);
    expect(kept.requests[0].searchParams.get('full')).toBe('1');
    expect(kept.body.sessions).toEqual([{ connectionType: 'Ethernet' }]);
    expect(kept.body).not.toHaveProperty('omittedFields');

    const replaced = await findSessions({ by: 'location', continuation: nextLink, fields: 'deviceName' }, reply);
    expect(replaced.requests[0].searchParams.has('full')).toBe(false);
    expect(replaced.body.sessions).toEqual([{ deviceName: 'DEV-2' }]);
  });
});
