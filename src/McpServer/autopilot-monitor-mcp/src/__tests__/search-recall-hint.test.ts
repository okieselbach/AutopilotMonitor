/**
 * The recall hint of query_events(mode="search"), through the registered handler: when the cross-session walk
 * stops at its page budget, the hint names the event types to scan exhaustively. The handler has to hand the hint
 * the search's own semantic ranking and the server's corpora; the unit tests of entityRecallHint cannot see that.
 *
 * Stubs stand in for the backend (every raw-events page links a next one, so every walk stops at its budget), the
 * event-type index (fixed cosine scores) and the rules corpus (literal scan over a few texts).
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { scanLexical, type SearchProvider, type SearchResult } from '../search-provider.js';
import { captureTools, ROLES, resultText } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };

function typeIndex(scores: Record<string, number>): SearchProvider {
  const hits: SearchResult[] = Object.entries(scores)
    .map(([eventType, score]) => ({ id: eventType, text: eventType, metadata: { eventType }, score }))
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

function everyPageLinksAnother(): void {
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL) => {
    const url = new URL(String(input));
    const eventType = url.searchParams.get('eventType') ?? 'unknown';
    const page = Number(url.searchParams.get('continuation') ?? '0');
    const body = {
      events: [{ EventType: eventType, Message: `${eventType} observed`, SessionId: `s-${eventType}-${page}`, Severity: 1 }],
      nextLink: `/api/global/raw/events?eventType=${eventType}&pageSize=200&continuation=${page + 1}`,
    };
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
}

afterEach(() => vi.unstubAllGlobals());

async function search(query: string, scores: Record<string, number>): Promise<{ truncated?: boolean; recallNote?: string }> {
  everyPageLinksAnother();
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

  it('names nothing when the ranking ran and confirms none of the types the words select', async () => {
    // "lid" sits inside cert_validation; the question's meaning is nowhere near it.
    const body = await search('lid closed during setup', { session_timeout: 0.25 });
    expect(body.truncated).toBe(true);
    expect(body.recallNote).not.toContain('named entity');
  });
});
