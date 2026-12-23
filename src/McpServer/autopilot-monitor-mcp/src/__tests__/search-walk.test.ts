/**
 * How far query_events(mode="search") reads across sessions: a first page of every candidate event type, then only
 * where a better hit can still be, until the result list cannot change any more.
 *  - rankCeiling is a true limit of scoreEvent: a type it calls hopeless holds no better hit (seeded property test);
 *  - stopping there returns the hits a full read returns (seeded property test against the exhaustive walk);
 *  - the budget depends on the scope: small pages and little time across tenants, large pages where they count
 *    against a tenant's request quota;
 *  - the answer says whether its results are final or cut short.
 * Pure unit tests: the backend is a fake that pages over generated events.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import {
  compileConcepts, computeKeywordSpecificity, diversifyBySession, fetchEventsViaIndex, MAX_EVENT_TYPE_CANDIDATES,
  queryHasProblemIntent, rankCeiling, rankEvents, relatedTypes, scoreEvent, scoreEvents, type WalkRanking,
} from '../tools/search.js';
import { callTool, resultText, ROLES } from './helpers/catalog-harness.js';

const BASE = '/api/raw/events';
const DAY = 86_400_000;
const T0 = Date.UTC(2026, 11, 22);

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

type Row = { SessionId: string; EventType: string; Message: string; Severity: number; OccurredUtc: string; DataJson?: string };
const SEVERITY = { info: 1, warning: 2, error: 3 };
const row = (EventType: string, SessionId: string, at: number, Message: string, Severity = SEVERITY.error): Row =>
  ({ EventType, SessionId, Message, Severity, OccurredUtc: new Date(at).toISOString() });

/** Pages over `rows` as the backend does: the newest sessions first, `pageSize` sessions a page. */
function backend(rows: Row[], reads: string[] = []) {
  return async (path: string) => {
    const query = new URL(`http://x${path}`).searchParams;
    const [type, size, from] = [query.get('eventType')!, Number(query.get('pageSize')), Number(query.get('continuation') ?? 0)];
    reads.push(type);
    const newestFirst = rows.filter((r) => r.EventType === type).sort((a, b) => b.OccurredUtc.localeCompare(a.OccurredUtc));
    const sessions = [...new Set(newestFirst.map((r) => r.SessionId))];
    const page = new Set(sessions.slice(from, from + size));
    return {
      events: newestFirst.filter((r) => page.has(r.SessionId)).reverse(),
      ...(from + size < sessions.length ? { nextLink: `${BASE}?eventType=${type}&pageSize=${size}&continuation=${from + size}` } : {}),
    };
  };
}

function rankingOf(keywords: string[], { topK = 10, minScore = 0.1, semantic = new Map<string, number>() } = {}): WalkRanking {
  const [problem, specificity, matcher] = [queryHasProblemIntent(keywords), computeKeywordSpecificity(keywords), compileConcepts(keywords)];
  return {
    ceiling: (type) => rankCeiling(type, keywords, problem, semantic, specificity, matcher),
    score: (events) => scoreEvents(events, keywords, problem, semantic, specificity, minScore),
    isRelated: relatedTypes(semantic),
    topK,
    minScore,
  };
}

const BUDGET = { pageSize: 10, maxPagesPerType: 1000, wallClockMs: 60_000 };

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

const TYPES = ['app_install_failed', 'app_install_completed', 'bitlocker_status', 'script_failed', 'error_detected', 'log_entry'];
const WORDS = ['app', 'install', 'failed', 'bitlocker', 'portal', 'restarted', 'do', 'ime', '0x80248007', '-2145091577', 'timeout', 'stuck', 'esp'];
const FILLER = ['waiting', 'device', 'policy', 'ok'];

describe('rankCeiling', () => {
  it('is reached by no event of the type, whatever it carries', () => {
    const rnd = prng(7);
    const pick = <T>(from: T[]): T => from[Math.floor(rnd() * from.length)];
    const some = (from: string[], n: number) => Array.from({ length: Math.floor(rnd() * (n + 1)) }, () => pick(from));
    let reached = 0;
    for (let i = 0; i < 20_000; i++) {
      const keywords = [...new Set([pick(WORDS), ...some(WORDS, 4)])];
      const eventType = pick(TYPES);
      const problem = rnd() < 0.8;
      const semantic = new Map(rnd() < 0.5 ? [[eventType, rnd()]] : []);
      const specificity = computeKeywordSpecificity(keywords);
      const event = {
        eventType,
        severity: pick(['Info', 'Warning', 'Error', 'Critical']),
        source: some(WORDS, 1).join(' '),
        message: some([...keywords, ...WORDS, ...FILLER], 8).join(' '),
        scriptName: some(WORDS, 3).join(' '),
        data: { note: some(WORDS, 4).join(' ') },
      };
      const rank = scoreEvent(event, keywords, problem, semantic, specificity)?.rank ?? 0;
      const ceiling = rankCeiling(eventType, keywords, problem, semantic, specificity);
      expect(rank, JSON.stringify({ keywords, event })).toBeLessThanOrEqual(ceiling);
      if (rank === ceiling) reached++;
    }
    // Reached often enough to be the limit, not merely a large number.
    expect(reached).toBeGreaterThan(500);
  });
});

describe('the walk', () => {
  it('returns the hits a full read returns', async () => {
    const rnd = prng(11);
    const pick = <T>(from: T[]): T => from[Math.floor(rnd() * from.length)];
    let [read, all, stoppedEarly] = [0, 0, 0];
    for (let round = 0; round < 300; round++) {
      const keywords = [...new Set([pick(WORDS), pick(WORDS), pick(WORDS)])];
      const rows: Row[] = [];
      for (let s = 0, sessions = 20 + Math.floor(rnd() * 200); s < sessions; s++) {
        // Distinct times, so that one order is right.
        const start = T0 - Math.floor(rnd() * 30) * DAY - s * 1000;
        for (const type of TYPES.filter(() => rnd() < 0.5)) {
          for (let n = 0, count = 1 + Math.floor(rnd() * 3); n < count; n++) {
            const message = Array.from({ length: 4 }, () => pick(rnd() < 0.3 ? keywords : FILLER)).join(' ');
            rows.push(row(type, `s${s}`, start + n, message, pick(Object.values(SEVERITY))));
          }
        }
      }
      const topK = pick([1, 5, 10, 20]);
      const guaranteedTop = pick([0, 3, topK]);
      const ranking = rankingOf(keywords, { topK, semantic: new Map(TYPES.map((t) => [t, rnd()])) });
      const list = async (exhaustive: boolean) => {
        const { events, settled } = await fetchEventsViaIndex(TYPES, BASE, undefined, { ...BUDGET, exhaustive }, { fetchPage: backend(rows), ranking });
        const hits = diversifyBySession(rankEvents(await ranking.score(events), true, ranking.isRelated), topK, undefined, guaranteedTop);
        return { read: events.length, settled, hits: hits.map(({ event, rank }) => `${rank} ${event._sessionId} ${event.eventType} ${event.timestamp}`) };
      };
      const [early, full] = [await list(false), await list(true)];
      expect(early.hits, `round ${round}: ${keywords.join(' ')}`).toEqual(full.hits);
      read += early.read;
      all += full.read;
      if (early.settled) stoppedEarly++;
    }
    expect(stoppedEarly).toBeGreaterThan(150);
    expect(read).toBeLessThan(all * 0.7);
  });

  it('reads a first page of every type, then only the type that can still hold a better hit', async () => {
    const reads: string[] = [];
    const sessions = Array.from({ length: 60 }, (_, i) => i);
    const rows = [
      // Every word but "portal" is in the type name; one hit in ten names it.
      ...sessions.map((i) => row('app_install_failed', `a${i}`, T0 - i * DAY, i % 10 === 0 ? 'Company Portal' : 'Notes')),
      ...sessions.map((i) => row('log_entry', `l${i}`, T0 - i * DAY, 'nothing')),
    ];
    const res = await fetchEventsViaIndex(['log_entry', 'app_install_failed'], BASE, undefined, BUDGET, {
      fetchPage: backend(rows, reads), ranking: rankingOf(['app', 'install', 'failed', 'portal'], { topK: 3 }),
    });

    expect(reads).toEqual(['app_install_failed', 'log_entry', 'app_install_failed', 'app_install_failed']);
    expect(res).toMatchObject({ truncated: true, settled: true, anySucceeded: true });
    // Events stay in candidate order, whichever type was read further.
    expect(res.events.map((e) => e.eventType)).toEqual([...Array(10).fill('log_entry'), ...Array(30).fill('app_install_failed')]);
  });

  it('goes on with the type that can hold the strongest hit, the least-read one among equals', async () => {
    const types = ['log_entry', 'disk_space', 'portal_opened'];
    const rows = types.flatMap((type) => Array.from({ length: 30 }, (_, i) => row(type, `${type}${i}`, T0 - i, 'x')));
    const reads: string[] = [];
    await fetchEventsViaIndex(types, BASE, undefined, BUDGET, {
      fetchPage: backend(rows, reads), concurrency: 1, ranking: rankingOf(['portal'], { topK: 50 }),
    });
    expect(reads).toEqual(['portal_opened', 'portal_opened', 'portal_opened', 'log_entry', 'disk_space', 'log_entry', 'disk_space', 'log_entry', 'disk_space']);
  });

  it('reads on in one of the strongest types beside the first pages of the others', async () => {
    const weaker = Array.from({ length: 8 }, (_, i) => `type_${i}`);
    const strongest = ['portal_opened', 'portal_closed'];
    const rows = [...strongest, ...weaker].flatMap((type) => Array.from({ length: 60 }, (_, i) => row(type, `${type}${i}`, T0 - i, 'x')));
    const requests: { type: string; onward: boolean; onwardNow: number }[] = [];
    let onwardNow = 0;
    const fetchPage = async (path: string) => {
      const onward = path.includes('continuation');
      if (onward) onwardNow++;
      requests.push({ type: /eventType=(\w+)/.exec(path)![1], onward, onwardNow });
      const page = await backend(rows)(path);
      await new Promise((resolve) => setTimeout(resolve, 5));
      if (onward) onwardNow--;
      return page;
    };
    await fetchEventsViaIndex([...weaker, ...strongest], BASE, undefined, BUDGET, { fetchPage, ranking: rankingOf(['portal'], { topK: 50 }) });

    expect(strongest).toContain(requests[0].type);
    const lastFirstPage = requests.map((r) => r.onward).lastIndexOf(false);
    const beside = requests.slice(0, lastFirstPage).filter((r) => r.onward);
    expect(beside.length).toBeGreaterThan(2);
    for (const { type, onwardNow: atOnce } of beside) {
      expect(strongest).toContain(type);
      expect(atOnce).toBe(1);
    }
  });

  it('puts only the strongest type first; the other first pages keep the candidate order', async () => {
    const candidates = ['log_entry', 'door_opened', 'portal_opened', 'disk_space'];
    const reads: string[] = [];
    await fetchEventsViaIndex(candidates, BASE, undefined, BUDGET, {
      fetchPage: backend(candidates.map((type) => row(type, type, T0, 'x')), reads), ranking: rankingOf(['portal', 'opened']),
    });
    expect(reads).toEqual(['portal_opened', 'log_entry', 'door_opened', 'disk_space']);
  });

  it('still reads the first pages when the time for reading on is over', async () => {
    const rows = [...Array.from({ length: 30 }, (_, i) => row('portal_opened', `p${i}`, T0 - i, 'x')),
      ...['a', 'b', 'c', 'd'].map((type) => row(type, type, T0, 'x'))];
    const reads: string[] = [];
    let t = 0;
    await fetchEventsViaIndex(['portal_opened', 'a', 'b', 'c', 'd'], BASE, undefined, { ...BUDGET, wallClockMs: 35, firstPagesMs: 1_000 }, {
      fetchPage: backend(rows, reads), concurrency: 3, now: () => (t += 10), ranking: rankingOf(['portal'], { topK: 50 }),
    });
    expect([...new Set(reads)]).toEqual(['portal_opened', 'a', 'b', 'c', 'd']);
    expect(reads.filter((type) => type === 'portal_opened').length).toBeLessThan(3);
  });

  it('gives the strongest types the time the budget has for them, the others no more than theirs', async () => {
    const types = ['log_entry', 'portal_opened', 'disk_space', 'portal_closed'];
    const rows = types.flatMap((type) => Array.from({ length: 200 }, (_, i) => row(type, `${type}${i}`, T0 - i, 'x')));
    const readsWithin = async (strongestMs?: number) => {
      const reads: string[] = [];
      let t = 0;
      const fetchPage = async (path: string) => {
        t += 10;
        return backend(rows, reads)(path);
      };
      const budget = { pageSize: 10, maxPagesPerType: 5, wallClockMs: 60, firstPagesMs: 1_000, strongestMs };
      await fetchEventsViaIndex(types, BASE, undefined, budget, {
        fetchPage, concurrency: 1, now: () => t, ranking: rankingOf(['portal'], { topK: 500 }),
      });
      return types.map((type) => reads.filter((r) => r === type).length);
    };
    expect(await readsWithin()).toEqual([1, 4, 1, 3]);
    expect(await readsWithin(200)).toEqual([1, 5, 1, 5]);
  });

  it('takes the strongest type among those it reads, not among those beyond the cap', async () => {
    const read = Array.from({ length: MAX_EVENT_TYPE_CANDIDATES }, (_, i) => (i === 3 ? 'portal_opened' : `type_${i}`));
    const rows = read.flatMap((type) => Array.from({ length: 30 }, (_, i) => row(type, `${type}${i}`, T0 - i, 'x')));
    const reads: string[] = [];
    await fetchEventsViaIndex([...read, 'portal_closed_early'], BASE, undefined, BUDGET, {
      fetchPage: backend(rows, reads), ranking: rankingOf(['portal', 'closed', 'early'], { topK: 50 }),
    });
    expect(reads[0]).toBe('portal_opened');
  });

  it('reads no further in a type whose best event would be below minScore', async () => {
    const rows = Array.from({ length: 30 }, (_, i) => row('log_entry', `s${i}`, T0 - i, 'x'));
    const reads: string[] = [];
    const ranking = rankingOf(['portal', 'opened'], { minScore: 1 });
    const walk = (minScore: number) =>
      fetchEventsViaIndex(['log_entry'], BASE, undefined, BUDGET, { fetchPage: backend(rows, reads), ranking: { ...ranking, minScore } });
    expect(ranking.ceiling('log_entry')).toBeLessThan(1);
    expect(await walk(1)).toMatchObject({ truncated: true, settled: true });
    expect(reads).toHaveLength(1);
    expect(await walk(0.1)).toMatchObject({ truncated: false });
    expect(reads).toHaveLength(1 + 3);
  });

  it('is not settled when time ran out before every type had its first page', async () => {
    const rows = [row('portal_opened', 's1', T0, ''), row('log_entry', 's2', T0, '')];
    let t = 0;
    const res = await fetchEventsViaIndex(['portal_opened', 'log_entry'], BASE, undefined, { ...BUDGET, wallClockMs: 15 }, {
      fetchPage: backend(rows), concurrency: 1, now: () => (t += 10), ranking: rankingOf(['portal'], { topK: 1 }),
    });
    expect(res.events.map((e) => e.eventType)).toEqual(['portal_opened']);
    expect(res).toMatchObject({ truncated: true, settled: false });
  });

  it('gives the first pages more time than reading on, where the budget says so', async () => {
    const rows = ['log_entry', 'disk_space'].flatMap((type) => Array.from({ length: 30 }, (_, i) => row(type, `${type}${i}`, T0 - i, 'x')));
    const walk = async (budget: object) => {
      const reads: string[] = [];
      let t = 0;
      await fetchEventsViaIndex(['log_entry', 'disk_space'], BASE, undefined, { ...BUDGET, wallClockMs: 15, ...budget }, {
        fetchPage: backend(rows, reads), concurrency: 1, now: () => (t += 10), ranking: rankingOf(['portal'], { topK: 50 }),
      });
      return reads;
    };
    expect(await walk({})).toEqual(['log_entry']);
    expect(await walk({ firstPagesMs: 1_000 })).toEqual(['log_entry', 'disk_space']);
  });

  it('reads on for a newer hit of equal rank instead of leaving an old one in the list', async () => {
    // The rare type drains with hits of September; the frequent one has its equal hits on the second page.
    const september = Date.UTC(2026, 8, 10);
    const rows = [
      ...[0, 1, 2].map((i) => row('esp_failure', `old${i}`, september - i * DAY, 'portal')),
      ...Array.from({ length: 30 }, (_, i) => row('script_failed', `new${i}`, T0 - i * 1000, i >= 10 && i < 13 ? 'portal' : 'other')),
    ];
    const ranking = rankingOf(['portal'], { topK: 3 });
    const { events, settled } = await fetchEventsViaIndex(['esp_failure', 'script_failed'], BASE, undefined, BUDGET, { fetchPage: backend(rows), ranking });

    expect(rankEvents(await ranking.score(events), true, ranking.isRelated).slice(0, 3).map((h) => h.event._sessionId)).toEqual(['new10', 'new11', 'new12']);
    expect(settled).toBe(true);
    expect(events).toHaveLength(3 + 20);
  });

  it('does not take an event without a time for the end of the type', async () => {
    const rows = [
      row('esp_failure', 'old', T0 - 90 * DAY, 'portal'),
      ...Array.from({ length: 20 }, (_, i) => row('script_failed', `new${i}`, T0 - i * 1000, i === 15 ? 'portal' : 'other')),
    ];
    const timeless = async (path: string) => {
      const page = await backend(rows)(path);
      return { ...page, events: page.events.map((e) => (e.SessionId === 'new5' ? { ...e, OccurredUtc: undefined } : e)) };
    };
    const ranking = rankingOf(['portal'], { topK: 1 });
    const { events } = await fetchEventsViaIndex(['esp_failure', 'script_failed'], BASE, undefined, BUDGET, { fetchPage: timeless, ranking });
    expect(rankEvents(await ranking.score(events), true, ranking.isRelated)[0].event._sessionId).toBe('new15');
  });

  it('fills the list from more than one session before it stops', async () => {
    const rows = [
      ...Array.from({ length: 9 }, (_, i) => row('script_failed', 'loud', T0 - i, 'portal')),
      ...Array.from({ length: 40 }, (_, i) => row('script_failed', `s${i}`, T0 - (i + 1) * DAY, i > 25 ? 'portal' : 'other')),
    ];
    const ranking = rankingOf(['portal'], { topK: 5 });
    const { events } = await fetchEventsViaIndex(['script_failed'], BASE, undefined, BUDGET, { fetchPage: backend(rows), ranking });
    const hits = diversifyBySession(rankEvents(await ranking.score(events), true, ranking.isRelated), 5, undefined, 0);
    expect(hits.map((h) => h.event._sessionId)).toEqual(['loud', 'loud', 's26', 's27', 's28']);
  });

  it('is not settled while a type it never read, or could not read, may hold a better hit', async () => {
    const many = Array.from({ length: MAX_EVENT_TYPE_CANDIDATES }, (_, i) => `type_${i}`);
    const rows = many.map((type, i) => row(type, `s${i}`, T0 - i, 'portal'));
    const walk = (candidates: string[], fetchPage = backend(rows)) =>
      fetchEventsViaIndex(candidates, BASE, undefined, BUDGET, { fetchPage, ranking: rankingOf(['portal'], { topK: 3 }) });

    expect(await walk(many)).toMatchObject({ truncated: false, settled: false });
    expect(await walk([...many, 'portal_opened'])).toMatchObject({ truncated: true, settled: false });
    const failing = async (path: string) => {
      if (path.includes('eventType=type_1&')) throw new Error('503');
      return backend(rows)(path);
    };
    expect(await walk(many, failing)).toMatchObject({ truncated: true, settled: false });
  });

  it('is settled when the types beyond the cap can hold no better hit', async () => {
    const many = Array.from({ length: MAX_EVENT_TYPE_CANDIDATES }, (_, i) => `portal_${i}`);
    const rows = many.map((type, i) => row(type, `s${i}`, T0 - i, ''));
    const reads: string[] = [];
    const res = await fetchEventsViaIndex([...many, 'other_type'], BASE, undefined, BUDGET, {
      fetchPage: backend(rows, reads), ranking: rankingOf(['portal'], { topK: 3 }),
    });
    expect(res).toMatchObject({ truncated: true, settled: true });
    expect(reads).not.toContain('other_type');
  });

  it('reads everything on an exhaustive budget, and is never settled', async () => {
    const rows = Array.from({ length: 50 }, (_, i) => row('app_install_failed', `a${i}`, T0 - i, 'x'));
    const ranking = rankingOf(['app', 'install', 'failed'], { topK: 3 });
    const walk = (budget: object) =>
      fetchEventsViaIndex(['app_install_failed'], BASE, undefined, { ...BUDGET, ...budget }, { fetchPage: backend(rows), ranking });

    expect((await walk({})).events).toHaveLength(10);
    const full = await walk({ exhaustive: true });
    expect(full).toMatchObject({ truncated: false, settled: false });
    expect(full.events).toHaveLength(50);
    expect(await walk({ exhaustive: true, maxPagesPerType: 2 })).toMatchObject({ truncated: true, settled: false });
  });
});

describe('query_events(mode="search") across sessions', () => {
  const TENANT = '11111111-1111-4111-8111-111111111111';

  /** One search against a backend whose every page holds equal failures and links another; returns the requested pages. */
  async function search(args: Record<string, unknown>, global = true, onPage = (): unknown => undefined) {
    const pages: URLSearchParams[] = [];
    vi.stubGlobal('fetch', vi.fn(async (input: string | URL) => {
      const url = new URL(String(input));
      const query = url.searchParams;
      pages.push(query);
      onPage();
      const [type, at] = [query.get('eventType')!, Number(query.get('continuation') ?? 0)];
      const events = Array.from({ length: 12 }, (_, i) => row(type, `s-${type}-${at + i}`, T0 - at - i, 'installation'));
      const body = { events, nextLink: `${url.pathname}?eventType=${type}&pageSize=${query.get('pageSize')}&continuation=${at + 12}` };
      return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
    }));
    const caller = { token: 't', isGlobalAdmin: global };
    const res = await runWithCaller(caller, () => callTool(global ? ROLES.globalAdmin : ROLES.tenantUser, 'query_events', { mode: 'search', ...args }));
    return { pages, body: JSON.parse(resultText(res)) as { truncated: boolean; recallNote?: string; resultCount: number } };
  }

  it('reads small pages across tenants and large ones inside a tenant', async () => {
    const sizes = async (args: Record<string, unknown>, global = true) =>
      [...new Set((await search({ query: 'app install failed', ...args }, global)).pages.map((p) => p.get('pageSize')))];
    expect(await sizes({})).toEqual(['100']);
    expect(await sizes({ tenantId: TENANT })).toEqual(['200']);
    expect(await sizes({}, false)).toEqual(['200']);
  });

  it('stops after the first pages when they settle the list, and says that the results are final', async () => {
    const { pages, body } = await search({ query: 'app install failed' });
    expect(pages.length).toBeLessThanOrEqual(MAX_EVENT_TYPE_CANDIDATES);
    expect(new Set(pages.map((p) => p.get('eventType'))).size).toBe(pages.length);
    expect(body).toMatchObject({ resultCount: 10, truncated: true });
    expect(body.recallNote).toContain('The results are final');
  });

  it('reads on to its page limit for a word no event has, and says that the scan was cut', async () => {
    const { pages, body } = await search({ query: 'zebra', eventType: 'app_install_failed' });
    expect(pages).toHaveLength(10);
    expect(body.recallNote).toContain('stopped at its page/time budget');
    expect((await search({ query: 'zebra', eventType: 'app_install_failed', tenantId: TENANT })).pages).toHaveLength(5);
  });

  it('gives the strongest type of a search across tenants the time to read its 1,000 sessions', async () => {
    let t = T0;
    vi.spyOn(Date, 'now').mockImplementation(() => t);
    const { pages } = await search({ query: 'zebra', eventType: 'app_install_failed' }, true, () => (t += 1_200));
    expect(pages.map((p) => p.get('pageSize'))).toEqual(Array.from({ length: 10 }, () => '100'));
  });

  it('reads on at depth="deep" although the list is settled', async () => {
    const { pages, body } = await search({ query: 'app install failed', eventType: 'app_install_failed', depth: 'deep' });
    expect(pages).toHaveLength(30);
    expect(body.recallNote).toContain('stopped at its page/time budget');
  });
});
