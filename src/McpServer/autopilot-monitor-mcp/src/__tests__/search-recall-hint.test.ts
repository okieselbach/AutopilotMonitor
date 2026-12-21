/**
 * What query_events(mode="search") takes from the search's own semantic ranking and the server's corpora, through
 * the registered handler: the recall hint (when the cross-session walk stops at its page budget, it names the event
 * types to scan exhaustively), the order of the walk and the entity boost of the scoring. The handler has to hand
 * all three the same evidence; the unit tests of entityRecallHint, orderByRelevance and scoreEvent cannot see that.
 *
 * Stubs stand in for the backend (every raw-events page links a next one, so every walk stops at its budget), the
 * event-type index (fixed cosine scores; a type given as { best, name } scores by its sentence apart from its name)
 * and the rules corpus (literal scan over a few texts).
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { scanLexical, type SearchProvider, type SearchResult } from '../search-provider.js';
import { captureTools, ROLES, resultText } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };

type TypeScore = number | { best: number; name: number };

function typeIndex(scores: Record<string, TypeScore>): SearchProvider {
  const hits: SearchResult[] = Object.entries(scores)
    .map(([eventType, s]) => ({
      id: eventType, text: eventType, metadata: { eventType },
      ...(typeof s === 'number' ? { score: s } : { score: s.best, primaryScore: s.name }),
    }))
    .sort((a, b) => b.score - a.score);
  return {
    name: 'stub', semanticCapable: true, size: 200, index: async () => {},
    search: async (_query, options = {}) => hits.filter((h) => h.score >= (options.minScore ?? 0)).slice(0, options.topK ?? 5),
  };
}

/** Rules corpus: "device" and "devices" in three of five texts, everyday words; "bitlocker" in none. */
const RULES_CORPUS: SearchProvider = (() => {
  const docs = [
    'Devices that fail the device check', 'The device restarted', 'Two devices share a name', 'TPM not ready', 'App install timeout',
  ].map((text, i) => ({ id: `R${i}`, text, metadata: {} }));
  return {
    name: 'stub', semanticCapable: true, size: docs.length, index: async () => {}, search: async () => [],
    lexicalMatch: (needles: string[]) => scanLexical(docs, needles),
  };
})();

/** Every raw-events page links another; `walked` receives the event type of every page request, in request order. */
function everyPageLinksAnother(walked: string[] = []): void {
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL) => {
    const url = new URL(String(input));
    const eventType = url.searchParams.get('eventType') ?? 'unknown';
    walked.push(eventType);
    const page = Number(url.searchParams.get('continuation') ?? '0');
    const body = {
      events: [{ EventType: eventType, Message: `${eventType} observed`, SessionId: `s-${eventType}-${page}`, Severity: 1 }],
      nextLink: `/api/global/raw/events?eventType=${eventType}&pageSize=200&continuation=${page + 1}`,
    };
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
}

afterEach(() => vi.unstubAllGlobals());

async function search(query: string, scores: Record<string, TypeScore>, walked?: string[]): Promise<{ truncated?: boolean; recallNote?: string }> {
  everyPageLinksAnother(walked);
  const tools = captureTools({ ...ROLES.globalAdmin, knowledgeBase: RULES_CORPUS, eventTypeIndex: typeIndex(scores) });
  const res = await runWithCaller(GA, () => tools.query_events.handler({ mode: 'search', query }));
  return JSON.parse(resultText(res)) as { truncated?: boolean; recallNote?: string };
}

describe('query_events(mode="search") recall hint', () => {
  it('names the entity the question is about, not the types an everyday word selects', async () => {
    const body = await search('which devices have bitlocker problems', { bitlocker_status: 0.64, device_blocked: 0.48, device_location: 0.42 });
    expect(body.truncated).toBe(true);
    expect(body.recallNote).toContain('eventType="bitlocker_status")');
  });

  it('confirms the entity by the score of its name, not of its sentence', async () => {
    const byName = await search('which devices have bitlocker problems', { bitlocker_status: { best: 0.64, name: 0.45 } });
    expect(byName.recallNote).toContain('eventType="bitlocker_status")');
    const bySentence = await search('which devices have bitlocker problems', { bitlocker_status: { best: 0.64, name: 0.39 } });
    expect(bySentence.truncated).toBe(true);
    expect(bySentence.recallNote).not.toContain('bitlocker_status');
  });

  it('names nothing when the ranking ran and confirms none of the types the words select', async () => {
    // "lid" sits inside cert_validation; the question's meaning is nowhere near it.
    const body = await search('lid closed during setup', { session_timeout: 0.25 });
    expect(body.truncated).toBe(true);
    expect(body.recallNote).not.toContain('named entity');
  });
});

describe('query_events(mode="search") walk order', () => {
  it('walks the type the question is about first, not the types an everyday word selects', async () => {
    const walked: string[] = [];
    await search('device restarted unexpectedly', {
      system_reboot_detected: 0.55, previous_crash_detected: 0.54, device_blocked: 0.48, device_location: 0.34,
    }, walked);
    expect(walked[0]).toBe('system_reboot_detected');
  });

  it('walks first the type whose name the ranking confirms, before a type only its sentence fits', async () => {
    // Both words are rare and absent from the corpus (an everyday word confirms nothing either way); confirmed by
    // the best vectors, both types would count as named and the sentence's higher score would walk first.
    const walked: string[] = [];
    await search('bitlocker and secureboot', {
      secureboot_status: { best: 0.8, name: 0.35 }, bitlocker_status: { best: 0.45, name: 0.45 },
    }, walked);
    expect(walked[0]).toBe('bitlocker_status');
  });

  it('takes the types of rare words the ranking does not confirm by relevance', async () => {
    // Both types score below the confirmation; the failure type of the problem query goes first. Were the ranking
    // taken as absent, both would count as confirmed and go by their bare score.
    const walked: string[] = [];
    await search('ntp or appx failed', { ntp_time_check: 0.38, esp_appx_failure_analysis: 0.35 }, walked);
    expect(walked[0]).toBe('esp_appx_failure_analysis');
  });
});

describe('query_events(mode="search") entity boost', () => {
  it('withholds the boost on a problem query from a type that only an everyday word names', async () => {
    const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';
    const events = [{ eventType: 'device_location', severity: 'Info', message: 'Location resolved' }];
    vi.stubGlobal('fetch', vi.fn(async () => {
      const body = { success: true, sessionId: SESSION, count: events.length, events };
      return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
    }));
    const tools = captureTools({ ...ROLES.globalAdmin, knowledgeBase: RULES_CORPUS });
    const res = await runWithCaller(GA, () => tools.query_events.handler({ mode: 'search', query: 'device problems', sessionId: SESSION }));
    const body = JSON.parse(resultText(res)) as { results: Array<{ eventType: string; score: number }> };
    // "device" matches the type name, one of two concepts: (3/6 + 1/2 * 0.2), damped as benign Info (0.6), not boosted (1.6).
    expect(body.results).toEqual([expect.objectContaining({ eventType: 'device_location', score: 0.36 })]);
  });
});
