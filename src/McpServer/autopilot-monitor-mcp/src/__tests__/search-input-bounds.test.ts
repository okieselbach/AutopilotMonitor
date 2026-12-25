/**
 * Caller-sized input must not decide what one call costs: one MCP process serves every tenant, so a
 * single request may cost no more than a small multiple of its event volume. Pins the compiled concept
 * matcher against the per-keyword rule it implements (seeded differential test), its keyword-count-free
 * per-event cost, the cooperative scoring loop, the keyword and error-code caps, and the schema bounds
 * on query, keywords and continuation, and the docs section is one of the corpus. The bounds of the other arguments are
 * pinned here where they mirror a backend limit or once let a caller stall the process; arg-policy.test.ts checks that
 * every argument has one.
 *
 * Pure unit tests: fetch is stubbed and the registered tool handlers are invoked directly.
 */
import { readFileSync } from 'node:fs';
import { describe, it, expect, vi, afterEach } from 'vitest';
import type { z } from 'zod';
import { buildQuery, runWithCaller } from '../client.js';
import {
  compileConcepts,
  dedupeSynonymConcepts,
  extractErrorCodeNeedles,
  KEYWORD_SYNONYM_GROUPS,
  matchConcepts,
  MAX_ERROR_CODE_NEEDLES,
  MAX_SCORED_KEYWORDS,
  MAX_SEARCH_KEYWORD_CHARS,
  MAX_SEARCH_KEYWORDS,
  MAX_SEARCH_QUERY_CHARS,
  SCORED_FIELDS,
  scoreEvent,
  scoreEvents,
} from '../tools/search.js';
import type { SearchProvider } from '../search-provider.js';
import { captureTools, ROLES, resultText } from './helpers/catalog-harness.js';

// ── Deterministic inputs ────────────────────────────────────────────────

/** mulberry32: seeded, so every run checks the same cases. */
function prng(seed: number): () => number {
  let s = seed;
  return () => {
    s = (s + 0x6d2b79f5) | 0;
    let t = Math.imul(s ^ (s >>> 15), 1 | s);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

type Ev = { eventType?: string; severity?: string; source?: string; message?: string; data?: Record<string, unknown> };

const VOCAB = ['install', 'app', 'download', 'policy', 'device', 'enrollment', 'phase', 'script', 'detection', 'exit',
  'code', 'started', 'completed', 'certificate', 'network', 'agent', 'registry', 'value', 'result', 'status'];

/** Production-sized events: a ~60-character message and ~600 characters of data, every field filled. */
function makeEvents(n: number, seed = 1): Ev[] {
  const rnd = prng(seed);
  const words = (len: number): string => {
    let s = '';
    while (s.length < len) s += (s ? ' ' : '') + VOCAB[Math.floor(rnd() * VOCAB.length)];
    return s;
  };
  return Array.from({ length: n }, (_, i) => ({
    eventType: `${VOCAB[i % VOCAB.length]}_${VOCAB[(i * 7) % VOCAB.length]}`,
    severity: ['Info', 'Warning', 'Error'][i % 3],
    source: 'ImeLogTracker',
    message: words(60),
    data: Object.fromEntries(Array.from({ length: 8 }, (_, k) => [`${VOCAB[k]}Key${k}`, words(60)])),
  }));
}

/** Distinct keywords that occur in no event. */
const absent = (n: number): string[] => Array.from({ length: n }, (_, i) => `zq${i.toString(36).padStart(5, '0')}`);

// ── The per-keyword rule the compiled matcher implements, written out as the oracle ──

const GROUP_OF = new Map(KEYWORD_SYNONYM_GROUPS.flatMap((group) => group.map((term) => [term, group] as const)));
const WEIGHT = { eventType: 3, message: 2, source: 1.5, severity: 1, data: 0.5 } as const;

function oracleWordPrefix(text: string, term: string): boolean {
  if (term.length < 4) return false;
  return text.split(/[\s_\-.:,/]+/).some((word) => {
    if (word.length < 4) return false;
    const p = Math.min(word.length, term.length, 6);
    return word.slice(0, p) === term.slice(0, p);
  });
}

/** A keyword of fewer than four letters and digits: at the start of a word of three, as a whole word below. */
function oracleShortKeyword(text: string, keyword: string): boolean | undefined {
  if (keyword.length >= 4 || !/^[\p{L}\p{N}]+$/u.test(keyword)) return undefined;
  return text.split(/[^\p{L}\p{N}]+/u).some((word) => (keyword.length === 3 ? word.startsWith(keyword) : word === keyword));
}

/** Keyword as substring or word prefix (a short one at word level only); its synonyms at word level only. */
function oracleFieldMatch(text: string, keyword: string): boolean {
  if (oracleShortKeyword(text, keyword) ?? (text.includes(keyword) || oracleWordPrefix(text, keyword))) return true;
  return (GROUP_OF.get(keyword) ?? []).some((term) => term !== keyword && oracleWordPrefix(text, term));
}

/** Per concept: the heaviest field it matches, or null. */
function oracleBestFields(e: Ev, concepts: readonly string[]): Array<string | null> {
  const texts: Array<[keyof typeof WEIGHT, string]> = [
    ['eventType', (e.eventType ?? '').toLowerCase()],
    ['message', (e.message ?? '').toLowerCase()],
    ['source', (e.source ?? '').toLowerCase()],
    ['severity', (e.severity ?? '').toLowerCase()],
    ['data', e.data ? JSON.stringify(e.data).toLowerCase() : ''],
  ];
  return concepts.map((keyword) => {
    let best: keyof typeof WEIGHT | null = null;
    for (const [name, text] of texts) {
      if (text && oracleFieldMatch(text, keyword) && (best === null || WEIGHT[name] > WEIGHT[best])) best = name;
    }
    return best;
  });
}

// Stems with prefix collisions at every length around the 4-6 character comparison window, synonyms
// and the words they hide in ("in[stall]", "c[hang]e"), short keywords below the prefix minimum, and
// letters outside ASCII next to them.
const STEMS = ['abcd', 'abcde', 'abcdef', 'abcdefg', 'abcdx', 'abc', 'ab', 'abce', 'abcdeq', 'xyzw', 'xyz', 'install',
  'installer', 'installation', 'setup', 'setups', 'reboot', 'rebooting', 'restarts', 'reset', 'resetting', 'stuck',
  'stuckness', 'hang', 'hangs', 'change', 'hung', 'timeout', 'timedout', 'stall', 'stalled', 'download', 'downloads',
  'transfer', 'hello', 'hel', 'whfb', 'failed', 'failure', 'error', 'esp', 'msi', 'auth', 'authentication', 'app', 'do', 'id',
  'éabc', 'abcé'];
const ch = String.fromCharCode;
// The old split's delimiters, Unicode whitespace it also splits on, characters it does not split on,
// and nothing at all (two stems glued together).
const SEPARATORS = [' ', '_', '-', '.', ':', ',', '/', ch(9), ch(10), '  ', '__', ' - ', ch(0xa0), ch(0x2028), ch(0x3000),
  ch(0xfeff), '(', ')', '"', '=', ''];

function randomText(rnd: () => number, maxWords: number): string {
  const n = Math.floor(rnd() * maxWords);
  let s = '';
  for (let i = 0; i < n; i++) {
    const stem = STEMS[Math.floor(rnd() * STEMS.length)];
    s += (i ? SEPARATORS[Math.floor(rnd() * SEPARATORS.length)] : '') + (rnd() < 0.2 ? stem.toUpperCase() : stem);
  }
  return s;
}

function randomKeywords(rnd: () => number): string[] {
  const pick = (): string => STEMS[Math.floor(rnd() * STEMS.length)];
  const out = new Set<string>();
  const n = 1 + Math.floor(rnd() * 8);
  for (let i = 0; i < n; i++) {
    const r = rnd();
    const keyword = r < 0.6 ? pick()
      : r < 0.75 ? pick().slice(0, 2 + Math.floor(rnd() * 6))
      : r < 0.9 ? `${pick()} ${pick()}`
      : pick() + ['ing', 's', 'ed', 'x'][Math.floor(rnd() * 4)];
    if (keyword) out.add(keyword);
  }
  return [...out];
}

// ── Registered tools ────────────────────────────────────────────────────

/** Answers every search with nothing: the knowledge base and the docs corpus of the tests below. */
const stubCorpus: SearchProvider = { name: 'stub', semanticCapable: true, size: 1, index: async () => {}, search: async () => [] };

function registeredTools() {
  return captureTools({ ...ROLES.globalAdmin, knowledgeBase: stubCorpus, docs: { vector: stubCorpus, sections: ['trust'] } });
}

const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';
const GA = { token: 'ga', isGlobalAdmin: true };

function stubSessionEvents(events: Ev[]): void {
  vi.stubGlobal('fetch', vi.fn(async () => {
    const body = { success: true, sessionId: SESSION, count: events.length, events };
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
}

afterEach(() => vi.unstubAllGlobals());

// ── Tests ───────────────────────────────────────────────────────────────

describe('compiled concept matcher', () => {
  it('lists the scored fields strongest first, so the first field a concept matches is its strongest', () => {
    expect(SCORED_FIELDS.map((f) => f.name)).toEqual(['eventType', 'message', 'scriptName', 'source', 'severity', 'data']);
    const weights = SCORED_FIELDS.map((f) => f.weight);
    expect(weights).toEqual([...weights].sort((a, b) => b - a));
  });

  it('matches every concept in the same strongest field as the per-keyword rule it replaced', () => {
    const rnd = prng(7);
    const names = SCORED_FIELDS.map((f) => f.name);
    let compared = 0;
    for (let i = 0; i < 10_000; i++) {
      const keywords = randomKeywords(rnd);
      const e: Ev = {
        eventType: randomText(rnd, 4),
        message: randomText(rnd, 12),
        source: randomText(rnd, 3),
        severity: ['Info', 'Error', 'Warning', '', 'Debug'][Math.floor(rnd() * 5)],
        data: rnd() < 0.7 ? { a: randomText(rnd, 10), b: randomText(rnd, 6), n: Math.floor(rnd() * 100) } : undefined,
      };
      const matcher = compileConcepts(keywords);
      expect(matcher.concepts).toEqual(dedupeSynonymConcepts(keywords));
      const got = matchConcepts(e, matcher).map((f) => (f < 0 ? null : names[f]));
      expect(got, JSON.stringify({ keywords, e })).toEqual(oracleBestFields(e, matcher.concepts));
      compared += got.length;
    }
    expect(compared).toBeGreaterThan(20_000);
  });

  it('matches a keyword of three letters only at a word start and one of two only as a whole word', () => {
    const fieldOf = (keyword: string, message: string, data?: Record<string, unknown>): string | undefined =>
      SCORED_FIELDS[matchConcepts({ message, ...(data ? { data } : {}) }, compileConcepts([keyword]))[0]]?.name;
    expect(fieldOf('ime', 'Script timeout after 60 minutes')).toBeUndefined();
    expect(fieldOf('ime', 'IME agent restarted')).toBe('message');
    expect(fieldOf('esp', 'No response from the server')).toBeUndefined();
    expect(fieldOf('app', 'Installing 3 apps')).toBe('message');
    expect(fieldOf('app', 'Application exited')).toBe('message');
    expect(fieldOf('ip', 'Platform script finished')).toBeUndefined();
    expect(fieldOf('ip', 'IP address assigned')).toBe('message');
    expect(fieldOf('do', 'Download from windows update')).toBeUndefined();
    expect(fieldOf('do', 'DO mode 99 in use')).toBe('message');
    // JSON quotes and brackets separate words too; a letter of any script belongs to the word.
    expect(fieldOf('app', 'nothing here', { appName: 'Teams' })).toBe('data');
    expect(fieldOf('app', 'Éapp exited')).toBeUndefined();
    // No word could start with a keyword that has another character in it: it stays a substring.
    expect(fieldOf('x.y', 'ax.yz')).toBe('message');
  });

  it('cuts a field into words for the short keywords at most once', () => {
    const events = makeEvents(200);
    // Three-letter heads of the vocabulary: most fields hold several of them.
    const matcher = compileConcepts(['ins', 'app', 'dow', 'pol', 'dev', 'enr', 'pha', 'scr']);
    const split = vi.spyOn(String.prototype, 'split');
    try {
      for (const e of events) matchConcepts(e, matcher);
      expect(split.mock.calls.length).toBeGreaterThan(0);
      expect(split.mock.calls.length).toBeLessThanOrEqual(events.length * SCORED_FIELDS.length);
    } finally {
      split.mockRestore();
    }
  });

  it('splits each field once per event, however many keywords the query carries', () => {
    const events = makeEvents(200).map((e) => ({ ...e, scriptName: 'Set time zone' }));
    const splitsFor = (keywords: string[]): number => {
      const matcher = compileConcepts(keywords);
      const split = vi.spyOn(String.prototype, 'split');
      try {
        for (const e of events) scoreEvent(e, keywords, false, undefined, undefined, matcher);
        return split.mock.calls.length;
      } finally {
        split.mockRestore();
      }
    };
    const one = splitsFor(absent(1));
    expect(one).toBe(events.length * SCORED_FIELDS.length);
    expect(splitsFor(absent(MAX_SCORED_KEYWORDS))).toBe(one);
  });

  it('scores a maximal request in well under a second', async () => {
    const events = makeEvents(3000);
    const t0 = performance.now();
    await scoreEvents(events, absent(MAX_SCORED_KEYWORDS), false, new Map(), new Map(), 0.05);
    expect(performance.now() - t0).toBeLessThan(1000);
  });
});

describe('scoreEvents', () => {
  it('returns exactly what the per-event scorer returns', async () => {
    const events = makeEvents(700, 3);
    const keywords = ['install', 'certificate', 'stuck', 'agent'];
    const scored = await scoreEvents(events, keywords, true, new Map(), new Map(), 0.05);
    const expected = events.flatMap((e, index) => {
      const r = scoreEvent(e, keywords, true, new Map(), new Map());
      return r && r.score >= 0.05 ? [{ ...r, index }] : [];
    });
    expect(scored.length).toBeGreaterThan(0);
    expect(scored.map(({ index, score, rank, matchedKeywords, bestFields }) => ({ index, score, rank, matchedKeywords, bestFields })))
      .toEqual(expected);
  });

  it('yields to the event loop while it scores, so other requests keep running', async () => {
    let otherRequestRan = false;
    setImmediate(() => { otherRequestRan = true; });
    await scoreEvents(makeEvents(600), absent(1), false, new Map(), new Map(), 0);
    expect(otherRequestRan).toBe(true);
  });

  it('stops once the caller has gone', async () => {
    const gone = new AbortController();
    gone.abort();
    await expect(runWithCaller({ token: 't', isGlobalAdmin: false, signal: gone.signal },
      () => scoreEvents(makeEvents(600), absent(1), false, new Map(), new Map(), 0))).rejects.toThrow();
  });
});

describe('query_events(mode="search") keyword cap', () => {
  const tools = registeredTools();
  const run = async (args: Record<string, unknown>): Promise<Record<string, unknown>> => {
    stubSessionEvents(makeEvents(5));
    const res = await runWithCaller(GA, () => tools.query_events.handler({ mode: 'search', sessionId: SESSION, ...args }));
    return JSON.parse(resultText(res)) as Record<string, unknown>;
  };

  it(`scores the first ${MAX_SCORED_KEYWORDS} keywords, caller keywords first, and reports the rest`, async () => {
    const query = Array.from({ length: 40 }, (_, i) => `queryword${i}`).join(' ');
    const body = await run({ query, keywords: ['callerword'] });
    const used = body.keywordsUsed as string[];
    expect(used).toHaveLength(MAX_SCORED_KEYWORDS);
    expect(used[0]).toBe('callerword');
    expect(body.keywordsDropped).toBe(41 - MAX_SCORED_KEYWORDS);
    expect(body.keywordNote).toContain(String(MAX_SCORED_KEYWORDS));
  });

  it('reports nothing dropped for an ordinary query', async () => {
    const body = await run({ query: 'app install failed with certificate error' });
    expect(body.keywordsDropped).toBeUndefined();
    expect(body.keywordNote).toBeUndefined();
  });
});

describe('error-code needles', () => {
  it(`takes at most ${MAX_ERROR_CODE_NEEDLES} codes, 0x-prefixed ones first`, () => {
    const bare = Array.from({ length: 12 }, (_, i) => `abcd${(i + 16).toString(16)}`).join(' ');
    const needles = extractErrorCodeNeedles(`${bare} 0x80070002 0x87D1041C`);
    expect(needles).toHaveLength(MAX_ERROR_CODE_NEEDLES);
    expect(needles.slice(0, 2)).toEqual(['80070002', '87d1041c']);
  });
});

describe('schema bounds', () => {
  const tools = registeredTools();
  /** The wire schema, which the SDK parses before the handler runs. */
  const accepts = (tool: string, args: Record<string, unknown>): boolean => tools[tool].inputSchema.safeParse(args).success;
  /** The operation's own validation inside the handler: true unless it refuses the arguments. */
  const opAccepts = async (tool: string, args: Record<string, unknown>): Promise<boolean> => {
    stubSessionEvents(makeEvents(1));
    const res = await runWithCaller(GA, () => tools[tool].handler(args));
    return !resultText(res).includes('Input validation error');
  };
  const SEARCHES: Array<[string, Record<string, unknown>]> = [
    ['query_events', { mode: 'search', sessionId: SESSION }],
    ['search_knowledge', { source: 'rules' }],
    ['search_knowledge', { source: 'docs' }],
  ];

  it('bounds the query of every search operation, at the wire and in the operation', async () => {
    for (const [tool, op] of SEARCHES) {
      const label = `${tool} ${JSON.stringify(op)}`;
      expect(accepts(tool, { ...op, query: 'x'.repeat(MAX_SEARCH_QUERY_CHARS) }), label).toBe(true);
      expect(accepts(tool, { ...op, query: 'x'.repeat(MAX_SEARCH_QUERY_CHARS + 1) }), label).toBe(false);
      expect(await opAccepts(tool, { ...op, query: 'x'.repeat(MAX_SEARCH_QUERY_CHARS) }), label).toBe(true);
      expect(await opAccepts(tool, { ...op, query: 'x'.repeat(MAX_SEARCH_QUERY_CHARS + 1) }), label).toBe(false);
    }
  });

  it('narrows the query of an error-code lookup to 80 characters', async () => {
    // The wire shares the search bound; the operation narrows it.
    expect(accepts('search_knowledge', { source: 'error_code', query: 'x'.repeat(81) })).toBe(true);
    expect(await opAccepts('search_knowledge', { source: 'error_code', query: 'x'.repeat(80) })).toBe(true);
    const refused = await tools.search_knowledge.handler({ source: 'error_code', query: 'x'.repeat(81) });
    expect(refused.isError).toBe(true);
    expect(resultText(refused)).toContain('Invalid arguments for tool search_knowledge(source="error_code"): query:');
  });

  it('bounds the caller keywords of query_events(mode="search") in number and length', () => {
    const atLimit = Array.from({ length: MAX_SEARCH_KEYWORDS }, () => 'k'.repeat(MAX_SEARCH_KEYWORD_CHARS));
    expect(accepts('query_events', { mode: 'search', query: 'q', keywords: atLimit })).toBe(true);
    expect(accepts('query_events', { mode: 'search', query: 'q', keywords: [...atLimit, 'k'] })).toBe(false);
    expect(accepts('query_events', { mode: 'search', query: 'q', keywords: ['k'.repeat(MAX_SEARCH_KEYWORD_CHARS + 1)] })).toBe(false);
  });

  it('takes only a section the docs corpus has', () => {
    expect(accepts('search_knowledge', { source: 'docs', query: 'q', section: 'trust' })).toBe(true);
    expect(accepts('search_knowledge', { source: 'docs', query: 'q', section: 'billing' })).toBe(false);
  });

  it('accepts a real nextLink on every paginated tool and refuses a forged one', () => {
    const nextLink = `/api/search/sessions?pageSize=50&tenantId=11111111-1111-4111-8111-111111111111&continuation=${'A'.repeat(800)}`;
    const forged = `/api/search/sessions?${'fields=&'.repeat(36_000)}`;
    const paginated = Object.entries(tools).filter(([, tool]) => 'continuation' in tool.inputSchema.shape);
    expect(paginated.map(([name]) => name)).toEqual(expect.arrayContaining(['find_sessions', 'query_events', 'query_logs']));
    for (const [name, tool] of paginated) {
      const continuation = tool.inputSchema.shape.continuation as z.ZodType;
      expect(continuation.safeParse(nextLink).success, name).toBe(true);
      expect(continuation.safeParse(forged).success, name).toBe(false);
    }
  });
});

describe('oversized arguments', () => {
  const tools = registeredTools();
  const RUN = 'a'.repeat(250_000);
  /** What a call answers, and whether it got as far as the backend. */
  const call = async (tool: string, args: Record<string, unknown>): Promise<{ text: string; reachedBackend: boolean }> => {
    const fetchMock = vi.fn(async () => ({ ok: true, status: 200, json: async () => ({}), text: async () => '{}' }) as unknown as Response);
    vi.stubGlobal('fetch', fetchMock);
    const res = await runWithCaller(GA, () => tools[tool].handler(args));
    return { text: resultText(res), reachedBackend: fetchMock.mock.calls.length > 0 };
  };
  const refused = async (tool: string, args: Record<string, unknown>): Promise<string> => {
    const { text, reachedBackend } = await call(tool, args);
    expect(text).toMatch(/^MCP error -32602: Input validation error: /);
    expect(reachedBackend).toBe(false);
    // Neither toolError's summary of the arguments nor the value itself.
    expect(text).not.toContain('Parameters used');
    expect(text.length).toBeLessThan(500);
    return text;
  };
  /** An object of exactly `chars` characters as JSON. */
  const jsonOf = (chars: number): Record<string, string> => ({ x: 'a'.repeat(chars - '{"x":""}'.length) });
  const backendLimit = (file: string, name: string): number => {
    const source = readFileSync(new URL(`../../../../Backend/AutopilotMonitor.Functions/${file}`, import.meta.url), 'utf8');
    return Number(new RegExp(`const int ${name} = ([\\d_]+);`).exec(source)![1].replaceAll('_', ''));
  };

  it('refuses a deviceProperties filter with a long key, a long value or too many entries', async () => {
    for (const deviceProperties of [
      { [RUN]: 'x' },
      { [`tpm_status.${RUN}`]: 'x' },
      { 'tpm_status.specVersion': RUN },
      Object.fromEntries(Array.from({ length: 21 }, (_, i) => [`tpm_status.k${i}`, 'x'])),
    ]) {
      expect(await refused('find_sessions', { by: 'filters', deviceProperties })).toContain('deviceProperties: Must have at most 20 entries');
    }
    const ordinary = await call('find_sessions', { by: 'filters', deviceProperties: { 'tpm_status.specVersion': '2.0' } });
    expect(ordinary.reachedBackend).toBe(true);
  });

  it('refuses a window bound that hides a text of any size in a date comment', async () => {
    const { text } = await call('find_sessions', { by: 'filters', from: '2024-01-15T00:00:00.0000000+00:00' });
    expect(text).not.toContain('Input validation error');
    expect(await refused('find_sessions', { by: 'filters', from: `2024-01-15 (${RUN})` })).toContain('from: ');
  });

  it('takes a rule of the size the backend takes, and no larger or endlessly nested one', async () => {
    const limit = backendLimit('Services/RuleSubmissionService.cs', 'MaxRuleJsonLength');
    expect((await call('test_rule', { mode: 'validate', rule: jsonOf(limit) })).text).toContain('"valid"');
    let nested: unknown = {};
    for (let i = 0; i < 50_000; i++) nested = [nested];
    for (const mode of ['validate', 'session']) {
      const session = mode === 'session' ? { sessionId: SESSION } : {};
      expect(await refused('test_rule', { mode, ...session, rule: jsonOf(limit + 1) })).toContain(`rule: Must be at most ${limit} characters as JSON`);
      expect(await refused('test_rule', { mode, ...session, rule: { nested } })).toContain('nesting');
    }
  });

  it('takes a configuration patch and a session copy up to the limits of the backend', async () => {
    const TENANT = '11111111-1111-4111-8111-111111111111';
    const patch = { action: 'update', tenantId: TENANT, reason: 'r' };
    const patchLimit = backendLimit('Functions/Config/PatchTenantConfigurationFieldsFunction.cs', 'MaxBodyBytes');
    expect((await call('manage_tenant_config', { ...patch, fields: jsonOf(patchLimit) })).reachedBackend).toBe(true);
    await refused('manage_tenant_config', { ...patch, fields: jsonOf(patchLimit + 1) });

    const copy = { action: 'copy', sessionId: SESSION, targetTenantId: TENANT };
    const COPY_SERVICE = 'Services/SessionCopy/SessionCopyService.cs';
    const entries = backendLimit(COPY_SERVICE, 'MaxReplacements');
    const chars = backendLimit(COPY_SERVICE, 'MaxReplacementChars');
    const replacements = (n: number, length: number) => Array.from({ length: n }, () => ({ from: 'a'.repeat(length), to: 'b' }));
    const names = (n: number) => Array.from({ length: n }, () => 'first.last');
    expect(backendLimit(COPY_SERVICE, 'MaxNamePool')).toBe(entries);
    expect((await call('manage_session', { ...copy, replacements: replacements(entries, chars), namePool: names(entries) })).reachedBackend).toBe(true);
    await refused('manage_session', { ...copy, replacements: replacements(entries + 1, 3) });
    await refused('manage_session', { ...copy, replacements: replacements(1, chars + 1) });
    await refused('manage_session', { ...copy, namePool: names(entries + 1) });
  });
});

describe('buildQuery', () => {
  it('builds the same query string as before, skipping empty values', () => {
    expect(buildQuery({ a: '1', b: 'x y', c: undefined, d: '', e: 0, f: null })).toBe('?a=1&b=x+y&e=0');
    expect(buildQuery({})).toBe('');
  });

  it('stays linear for a caller-sized key set', () => {
    // Far more keys than a request body carries, so the complexity class is unmistakable:
    // measured ~0.1 s linear against ~9 s for a per-key search of the whole list.
    const many = Object.fromEntries(Array.from({ length: 64_000 }, (_, i) => [`prop.os_info.k${i}`, 'v']));
    const t0 = performance.now();
    const q = buildQuery(many);
    expect(performance.now() - t0).toBeLessThan(2000);
    expect(q.split('&')).toHaveLength(64_000);
  });
});
