/**
 * What query_events(mode="search") puts first, and what it says about each hit:
 *  - an error code matches as a whole in every spelling events carry, never by its first digits, and leads the list;
 *    a code no scanned event carries is said, instead of hits for the other words passing as the answer;
 *  - the strength of a match decides beyond the visible score of 1, and among equals across sessions the newest leads
 *    (every failure of a type used to tie at 1.0, and the oldest one the scan met came first);
 *  - a hit whose words stand only in its payload quotes the passage, or it reads as unrelated to the question;
 *  - the time of a hit is when the event happened, not when its row was written;
 *  - eventType and days/from/to limit the scan.
 * Pure unit tests: fetch is stubbed, and the registered tool handler is invoked directly.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import {
  compileConcepts, errorCodeHits, errorCodeOf, isProblemIntentKeyword, matchConcepts, matchedDataOf, MAX_EXCERPT_CHARS,
  normalizeRawEvent, orderByRelevance, rankEvents, relatedTypes, resolveQueryKeywords, scoreEvent, selectEventTypeCandidates,
} from '../tools/search.js';
import { callTool, resultText, ROLES } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };
const TENANT = '11111111-1111-4111-8111-111111111111';
const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';

afterEach(() => vi.unstubAllGlobals());

const carries = (keyword: string, message: string): boolean => matchConcepts({ message }, compileConcepts([keyword]))[0] >= 0;

describe('errorCodeOf', () => {
  it('reads one code from each spelling a user or an event writes', () => {
    for (const spelling of ['0x80248007', '80248007', '-2145091577', '2149875719']) {
      expect(errorCodeOf(spelling)?.code, spelling).toBe('0x80248007');
    }
    expect(errorCodeOf('87d1041c')?.code).toBe('0x87d1041c');
    expect(errorCodeOf('0x643')?.code).toBe('0x00000643');
  });

  it('takes no short id, count, build number or word for a code', () => {
    for (const other of ['9c41be07', 'e1234abc', '12345678', '26100', '1603', '2026122210', '-5', 'deadline', '0x', 'install']) {
      expect(errorCodeOf(other), other).toBeUndefined();
    }
  });

  it('counts as a question about a problem', () => {
    expect(isProblemIntentKeyword('0x80248007')).toBe(true);
    expect(isProblemIntentKeyword('9c41be07')).toBe(false);
  });
});

describe('an error code in an event', () => {
  it('is found in every spelling, whichever the query uses', () => {
    const spellings = ['failed with 0x80248007.', 'hr=80248007', '"NewValue":-2145091577,', 'code 2149875719'];
    for (const keyword of ['0x80248007', '-2145091577']) {
      for (const message of spellings) expect(carries(keyword, message), `${keyword} in ${message}`).toBe(true);
    }
  });

  it('is not found in a neighbour of the same family, a longer number or an id that begins alike', () => {
    for (const message of ['failed with 0x80240017', 'value 0x802480071', 'n=12145091577', `policy 80248007-1234-4abc-9def-0123456789ab`]) {
      expect(carries('0x80248007', message), message).toBe(false);
    }
  });

  it('below 0x80000000 is found by its 0x form alone: its decimal is any number', () => {
    expect(carries('0x643', 'exit 0x00000643')).toBe(true);
    expect(carries('0x643', 'took 1603 ms')).toBe(false);
  });
});

describe('the rank of an event', () => {
  const failure = (message: string) => ({ eventType: 'app_install_failed', severity: 'Error', message });
  const rank = (message: string, query: string[]) => scoreEvent(failure(message), query, true, new Map(), new Map())!;

  it('tells apart what the visible score caps at 1', () => {
    const query = ['company', 'portal', 'install', 'failed'];
    const named = rank('Company Portal: Error', query);
    const other = rank('Company Notes: Error', query);

    expect([named.score, other.score]).toEqual([1, 1]);
    expect(named.rank).toBeGreaterThan(other.rank);
  });

  it('puts the event with the code before any event without it', () => {
    const query = ['app', 'install', 'failed', 'company', 'portal', '0x80248007'];
    const withCode = scoreEvent({ eventType: 'log_entry', severity: 'Info', message: 'rc -2145091577' }, query, true, new Map(), new Map())!;
    const without = rank('Company Portal: Error', query);

    expect(withCode.rank).toBeGreaterThan(without.rank);
    // Two of the queried words fewer would not halve it: the missing code does.
    expect(without.score).toBeLessThan(1);
  });

  it('orders by strength, and equals by the newest event only across sessions', () => {
    const at = (rankValue: number, timestamp: string) => ({ rank: rankValue, event: { timestamp } });
    const scan = () => [at(1.2, '2026-09-01T00:00:00Z'), at(1.2, '2026-12-22T00:00:00Z'), at(1.5, '2026-08-01T00:00:00Z'), at(1.2, '')];

    const every = () => true;
    expect(rankEvents(scan(), true, every).map((s) => s.event.timestamp.slice(5, 10))).toEqual(['08-01', '12-22', '09-01', '']);
    expect(rankEvents(scan(), false, every).map((s) => s.event.timestamp.slice(5, 10))).toEqual(['08-01', '09-01', '12-22', '']);
  });

  it('puts the types close to the question first among equals, never before a stronger event', () => {
    // The scores the type index gives "machine restarted unexpectedly".
    const isRelated = relatedTypes(new Map([['system_reboot_detected', 0.585], ['reboot_triggered', 0.488], ['mdm_policy_reboot_required', 0.374]]));
    const at = (eventType: string, day: number, rankValue = 0.4) => ({ rank: rankValue, event: { eventType, timestamp: `2026-12-${day}T00:00:00Z` } });
    const scan = [
      at('mdm_policy_reboot_required', 23), at('system_reboot_detected', 21), at('reboot_triggered', 22), at('no_score', 24),
      at('mdm_policy_reboot_required', 20, 0.6),
    ];

    expect(rankEvents(scan, true, isRelated).map((s) => `${s.event.eventType} ${s.event.timestamp.slice(8, 10)}`)).toEqual([
      'mdm_policy_reboot_required 20', 'reboot_triggered 22', 'system_reboot_detected 21', 'no_score 24', 'mdm_policy_reboot_required 23',
    ]);
  });

  it('takes every type for close where the semantic ranking gave no score', () => {
    expect(relatedTypes(new Map())('app_install_failed')).toBe(true);
  });
});

describe('errorCodeHits', () => {
  it('counts the events per code and says which code none carries', () => {
    const scored = [{ matchedKeywords: ['install', '0x80070005'] }, { matchedKeywords: ['install'] }];

    expect(errorCodeHits(['install', '0x80070005'], scored)).toEqual({ hitsInScan: { '0x80070005': 1 } });
    expect(errorCodeHits(['install', '0x80248007'], scored)).toEqual({
      hitsInScan: { '0x80248007': 0 },
      note: 'No scanned event carries 0x80248007; the results match the other words of the query.',
    });
    expect(errorCodeHits(['install'], scored)).toBeUndefined();
  });
});

/** What PowerShell writes for two failed commands; the message of the event names neither. */
const KEY_BACKUP_STDERR = [
  'Resume-BitLocker : Group Policy settings require that a recovery password be specified before encrypting the drive. (Ex',
  'ception from HRESULT: 0x8031002C)',
  'At C:\\Program Files (x86)\\Microsoft Intune Management Extension\\Policies\\Scripts\\script.ps1:71 char:5',
  '+     ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~',
  '    + FullyQualifiedErrorId : System.Runtime.InteropServices.COMException,Resume-BitLocker',
  ' ',
  "BackupToAAD-BitLockerKeyProtector : Cannot validate argument on parameter 'KeyProtectorId'. The argument is null.",
  'At C:\\Program Files (x86)\\Microsoft Intune Management Extension\\Policies\\Scripts\\script.ps1:74 char:72',
].join('\n');

describe('the payload text behind a hit', () => {
  const quote = (query: string, data: Record<string, unknown>, message = 'Platform script p1: Failed (exit: 0)') =>
    matchedDataOf({ eventType: 'script_failed', severity: 'Error', source: 'ImeLogTracker', message, data }, compileConcepts(resolveQueryKeywords(query)));

  it('is the passage that holds most of the words, on one line', () => {
    const quoted = quote('BitLocker recovery key backup failed', { policyId: 'p1', exitCode: '0', stderr: KEY_BACKUP_STDERR });

    expect(Object.keys(quoted!)).toEqual(['stderr']);
    expect(quoted!.stderr).toContain("BackupToAAD-BitLockerKeyProtector : Cannot validate argument on parameter 'KeyProtectorId'");
    expect(quoted!.stderr).toMatch(/^….*…$/);
    expect(quoted!.stderr.length).toBeLessThanOrEqual(MAX_EXCERPT_CHARS + 2);
  });

  it('shows what stands before and after the words', () => {
    const around = (words: string) => quote(words, { stderr: `${'before '.repeat(50)}${words}${' after'.repeat(50)}` })!.stderr;
    for (const words of ['bitlocker', '0x8031002c']) {
      const [before, after] = around(words).split(words);
      expect([before.length, after.length].every((n) => n >= 50), around(words)).toBe(true);
    }
    // At either end of the value there is only one side to show.
    expect(quote('bitlocker', { log: `bitlocker ${'after '.repeat(80)}` })!.log).toMatch(/^bitlocker after.*…$/);
    expect(quote('bitlocker', { log: `${'before '.repeat(80)}bitlocker` })!.log).toMatch(/^….*before bitlocker$/);
  });

  it('is left out when the other fields already show every word', () => {
    expect(quote('platform script failed', { result: 'Failed', scriptType: 'platform' })).toBeUndefined();
    expect(quote('hello pin', { result: 'Failed' })).toBeUndefined();
    expect(matchedDataOf({ message: 'no payload' }, compileConcepts(['payload', 'missing']))).toBeUndefined();
  });

  it('is the whole value when that is short, whatever its type, and names a word that stands in the key', () => {
    expect(quote('wifi signal', { wifiSignal: 42 })).toEqual({ wifiSignal: '42' });
    expect(quote('contoso vpn', { app: { name: 'Contoso VPN', size: 3 } })).toEqual({ app: '{"name":"Contoso VPN","size":3}' });
  });

  it('finds an error code in the spelling the event has', () => {
    expect(quote('0x80248007', { attempt: 1, NewValue: -2145091577 })).toEqual({ NewValue: '-2145091577' });
  });

  it('takes the key with the most words first, a second one only for what is still missing, never a third', () => {
    const data = { a: 'proxy', b: 'proxy certificate', c: 'certificate', d: 'tunnel', e: 'gateway' };
    expect(quote('proxy certificate', data)).toEqual({ b: 'proxy certificate' });
    expect(quote('proxy certificate tunnel gateway', data)).toEqual({ b: 'proxy certificate', d: 'tunnel' });
  });

  it('never loses the words between two excerpts and never cuts a word', () => {
    const words = new Set(['filler', 'bitlocker', 'recovery', ...Array.from({ length: 10 }, (_, i) => 'x'.repeat(i + 1))]);
    for (let shift = 0; shift < 10; shift++) {
      for (let before = 0; before < 40; before++) {
        const text = `${'x'.repeat(shift + 1)} ${'filler '.repeat(before)}bitlocker recovery ${'filler '.repeat(60)}`;
        const { log } = quote('bitlocker recovery', { log: text })!;
        expect(log).toContain('bitlocker recovery');
        expect(log.replace(/^…|…$/g, '').split(' ').filter((w) => !words.has(w)), log).toEqual([]);
      }
    }
  });

  it('is found in a value without a single break', () => {
    expect(quote('bitlocker', { blob: `${'A'.repeat(5000)}bitlocker${'A'.repeat(5000)}` })!.blob).toContain('bitlocker');
  });
});

describe('the types a search walks for an error code', () => {
  it('are the ones that carry codes, before the rest', async () => {
    const { candidates } = await selectEventTypeCandidates('0x80248007', ['0x80248007']);
    expect(candidates).toEqual(expect.arrayContaining(['app_install_failed', 'windows_update_failed', 'enrollment_failed']));

    const evidence = { semanticTypeScores: new Map([['desktop_arrived', 0.9]]), semanticRan: true, isGeneric: () => false };
    expect(orderByRelevance(['desktop_arrived', 'app_install_failed'], ['0x80248007'], new Map(), evidence)[0]).toBe('app_install_failed');
    expect(orderByRelevance(['desktop_arrived', 'app_install_failed'], ['arrived'], new Map(), evidence)[0]).toBe('desktop_arrived');
  });
});

describe('the time and tenant of a raw row', () => {
  const written = '2026-12-22T00:50:28Z';

  it('is when the event happened, not when the row was written', () => {
    expect(normalizeRawEvent({ OccurredUtc: '2026-12-22T00:38:13Z', Timestamp: written }).timestamp).toBe('2026-12-22T00:38:13Z');
    expect(normalizeRawEvent({ RowKey: '20261222003813123_0000000042', Timestamp: written }).timestamp).toBe('2026-12-22T00:38:13.123Z');
    expect(normalizeRawEvent({ Timestamp: written }).timestamp).toBe(written);
  });

  it('names the tenant from the column or the key', () => {
    expect(normalizeRawEvent({ TenantId: 'a', PartitionKey: `${TENANT}_${SESSION}` }).tenantId).toBe('a');
    expect(normalizeRawEvent({ PartitionKey: `${TENANT}_${SESSION}` })).toMatchObject({ tenantId: TENANT, sessionId: SESSION });
  });
});

// ── Through the registered handler ──────────────────────────────────────

type RawRow = Record<string, unknown>;
interface Hit { eventType: string; sessionId: string; timestamp: string; tenantId?: string; scriptName?: string; matchedData?: Record<string, string>; errorCode?: string; errorText?: string; matchedKeywords: string[]; bestFields: string[] }
interface Body {
  results: Hit[]; window?: { from?: string; to?: string }; eventTypeNote?: string;
  errorCodes?: { hitsInScan: Record<string, number>; note?: string };
}

/** Tenants whose script names were looked up since the last stubRawEvents. */
let nameLookups: string[] = [];

/** Raw rows per event type; script names answer with "Backup key". Returns the raw-event requests. */
function stubRawEvents(byType: Record<string, RawRow[]>): URL[] {
  const urls: URL[] = [];
  nameLookups = [];
  vi.stubGlobal('fetch', vi.fn(async (input: unknown) => {
    const url = new URL(String(input), 'https://api.example.net');
    if (url.pathname.endsWith('/display-names')) nameLookups.push(url.pathname.split('/')[3]);
    else urls.push(url);
    const type = url.searchParams.get('eventType') ?? '';
    const body = url.pathname.endsWith('/display-names')
      ? { success: true, refs: { 'Remediation:p1': 'Backup key' } }
      : { events: (byType[type] ?? []).map((row) => ({ EventType: type, Severity: 3, ...row })), nextLink: null };
    return { ok: true, status: 200, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  return urls;
}

async function search(args: Record<string, unknown>): Promise<Body> {
  const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'query_events', { mode: 'search', ...args }));
  expect(result.isError, resultText(result)).toBeFalsy();
  return JSON.parse(resultText(result)) as Body;
}

const failedApp = (session: string, occurred: string, data: RawRow = {}): RawRow => ({
  PartitionKey: `${TENANT}_${session}`, OccurredUtc: occurred, Timestamp: '2026-12-23T00:00:00Z',
  Message: 'Company Portal: Error', DataJson: JSON.stringify(data),
});

describe('query_events(mode="search")', () => {
  it('leads with the newest of equal failures and explains the code it carries', async () => {
    stubRawEvents({ app_install_failed: [
      failedApp('s-september', '2026-09-03T08:00:00Z'),
      failedApp('s-today', '2026-12-22T10:46:00Z', { errorCode: '0x87D1041C' }),
      failedApp('s-october', '2026-10-03T08:00:00Z'),
    ] });

    const { results } = await search({ query: 'Company Portal install failed' });

    expect(results.map((r) => r.sessionId)).toEqual(['s-today', 's-october', 's-september']);
    expect(results[0]).toMatchObject({ timestamp: '2026-12-22T10:46:00Z', tenantId: TENANT, errorCode: '0x87D1041C' });
    expect(results[0].errorText).toBeTruthy();
  });

  it('leads with the event that carries the queried code in another spelling, however old', async () => {
    stubRawEvents({ app_install_failed: [
      failedApp('s-other', '2026-12-22T10:46:00Z', { hresult: '0x80240017' }),
      failedApp('s-code', '2026-09-03T08:00:00Z', { NewValue: -2145091577 }),
    ] });

    const { results, errorCodes } = await search({ query: 'app install failed 0x80248007' });

    expect(results[0].sessionId).toBe('s-code');
    expect(errorCodes).toEqual({ hitsInScan: { '0x80248007': 1 } });
  });

  it('says that no scanned event carries the queried code', async () => {
    stubRawEvents({ app_install_failed: [failedApp('s-other', '2026-12-22T10:46:00Z', { hresult: '0x80240017' })] });

    const { results, errorCodes } = await search({ query: 'app install failed 0x80248007' });

    expect(results).toHaveLength(1);
    expect(errorCodes?.note).toMatch(/^No scanned event carries 0x80248007/);
  });

  it('names the script of a hit, looked up in its own tenant', async () => {
    stubRawEvents({ script_failed: [{
      PartitionKey: `${TENANT}_s1`, OccurredUtc: '2026-12-22T10:46:00Z', Message: 'Remediation script p1: (exit: 1)',
      DataJson: JSON.stringify({ policyId: 'p1', scriptType: 'remediation', scriptPart: 'remediation' }),
    }] });

    const { results } = await search({ query: 'script failed' });

    expect(results[0].scriptName).toBe('Backup key');
  });

  it('quotes the payload that makes an event a hit, and only then', async () => {
    const script = (session: string, stderr: string): RawRow => ({
      PartitionKey: `${TENANT}_${session}`, OccurredUtc: '2026-12-22T10:46:00Z', Message: 'Platform script p1: Failed (exit: 0)',
      DataJson: JSON.stringify({ policyId: 'p1', scriptType: 'platform', result: 'Failed', stderr }),
    });
    stubRawEvents({ script_failed: [script('s-other', 'Access denied'), script('s-key', KEY_BACKUP_STDERR)] });

    const { results } = await search({ query: 'BitLocker recovery key backup failed' });

    expect(results[0].sessionId).toBe('s-key');
    expect(results[0].bestFields).toContain('data');
    expect(results[0].matchedData!.stderr).toContain('BackupToAAD-BitLockerKeyProtector');
    expect(results.find((r) => r.sessionId === 's-other')).not.toHaveProperty('matchedData');
  });

  it('finds a script by the words of its name when one tenant is behind the search', async () => {
    const row = (session: string, policyId: string, tenant = TENANT): RawRow => ({
      PartitionKey: `${tenant}_${session}`, OccurredUtc: '2026-12-20T10:00:00Z', Message: `Remediation script ${policyId}: (exit: 1)`,
      DataJson: JSON.stringify({ policyId, scriptType: 'remediation', scriptPart: 'remediation' }),
    });
    const newer = { ...row('s-other', 'p2'), OccurredUtc: '2026-12-22T10:00:00Z' };

    stubRawEvents({ script_failed: [newer, row('s-key', 'p1')] });
    const one = await search({ query: 'backup key failed' });
    expect(one.results[0]).toMatchObject({ sessionId: 's-key', scriptName: 'Backup key', matchedKeywords: ['backup', 'key', 'failed'] });
    expect(one.results[0].bestFields).toContain('scriptName');
    expect(one.results[1].scriptName).toBeUndefined();
    expect(nameLookups).toEqual([TENANT]);

    stubRawEvents({ script_failed: [newer] });
    await search({ query: 'backup key failed' });
    expect(nameLookups, 'a tenant that names none is not asked again').toEqual([TENANT]);

    // Many tenants would take a lookup each: there the names go on the hits returned, not into the score.
    stubRawEvents({ script_failed: [newer, row('s-key', 'p1', '22222222-2222-4222-8222-222222222222')] });
    const many = await search({ query: 'backup key failed' });
    expect(many.results.map((r) => [r.sessionId, r.scriptName])).toEqual([['s-other', undefined], ['s-key', 'Backup key']]);
  });

  it('walks only the event type and window it is given, and lists its events without a word in common', async () => {
    const urls = stubRawEvents({ bitlocker_status: [{ PartitionKey: `${TENANT}_s1`, OccurredUtc: '2026-12-20T10:00:00Z', Message: 'Volume C' }] });

    const body = await search({ query: 'recovery key', eventType: 'bitlocker_status', from: '2026-12-20T00:00:00Z', to: '2026-12-21T00:00:00Z' });

    expect(urls.map((u) => u.searchParams.get('eventType'))).toEqual(['bitlocker_status']);
    expect(urls[0].searchParams.get('startedAfter')).toMatch(/^2026-12-20T00:00:00/);
    expect(urls[0].searchParams.get('startedBefore')).toMatch(/^2026-12-21T00:00:00/);
    expect(body.results).toHaveLength(1);
    expect(body.window?.from).toMatch(/^2026-12-20/);
  });

  it('answers a misspelled event type with the closest built-in ones', async () => {
    stubRawEvents({});
    const body = await search({ query: 'failed', eventType: 'app_instal_failed' });

    expect(body.results).toEqual([]);
    expect(body.eventTypeNote).toContain('app_install_failed');
  });

  it('applies the event type and window to one session too, in the order of its events', async () => {
    const events = [
      { eventType: 'app_install_failed', severity: 'Error', message: 'Contoso VPN: Error', timestamp: '2026-12-22T10:00:00Z' },
      { eventType: 'app_install_failed', severity: 'Error', message: 'Contoso VPN: Error', timestamp: '2026-12-22T11:00:00Z' },
      { eventType: 'app_install_failed', severity: 'Error', message: 'Contoso VPN: Error', timestamp: '2026-12-22T13:00:00Z' },
      { eventType: 'script_failed', severity: 'Error', message: 'Contoso VPN: Error', timestamp: '2026-12-22T11:00:00Z' },
    ];
    vi.stubGlobal('fetch', vi.fn(async () => {
      const body = { success: true, sessionId: SESSION, count: events.length, events };
      return { ok: true, status: 200, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
    }));

    const { results } = await search({
      query: 'Contoso VPN failed', sessionId: SESSION, eventType: 'app_install_failed', from: '2026-12-22T09:00:00Z', to: '2026-12-22T12:00:00Z',
    });

    expect(results.map((r) => `${r.eventType} ${r.timestamp.slice(11, 13)}`)).toEqual(['app_install_failed 10', 'app_install_failed 11']);
  });
});
