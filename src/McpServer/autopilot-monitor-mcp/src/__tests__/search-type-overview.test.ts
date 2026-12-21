/**
 * query_events(mode="search") across sessions names every event type it scored (`matchedTypes`): the events of one
 * type score alike, so the strongest type can fill every result slot while a weaker but right type stays out of
 * view. Through the registered handler, with the backend's raw-events pages and the event-type index stubbed: the
 * overview carries the type the result list hides, its counts and the Notes sentence, and a single-session scan
 * leaves it out.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import type { SearchProvider, SearchResult } from '../search-provider.js';
import { captureTools, ROLES, resultText, type ToolCallResult } from './helpers/catalog-harness.js';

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

type RawRow = { Message: string; SessionId: string };

/** One raw-events page per type, without a nextLink: the walk drains every candidate type. */
function rawEventsByType(byType: Record<string, RawRow[]>): void {
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL) => {
    const eventType = new URL(String(input)).searchParams.get('eventType') ?? 'unknown';
    const body = { events: (byType[eventType] ?? []).map((row) => ({ EventType: eventType, Severity: 1, ...row })), nextLink: null };
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
}

afterEach(() => vi.unstubAllGlobals());

type Body = {
  results: Array<{ eventType: string }>;
  matchedTypes?: Array<{ eventType: string; bestScore: number; hitsInScan: number; sessionsInScan: number }>;
  matchedTypesOmitted?: number;
};

const notesOf = (res: ToolCallResult): string => res.content.find((c) => c.text.startsWith('Notes: '))?.text ?? '';

describe('query_events(mode="search") type overview', () => {
  it('names the weaker type that the strongest type keeps out of the results', async () => {
    // Twelve sign-in rows name both words of the question; the reboot rows name one. The list shows ten sign-in rows.
    rawEventsByType({
      hybrid_login_pending: Array.from({ length: 12 }, (_, i) => ({ Message: 'laptop restarted, sign-in pending', SessionId: `h${i}` })),
      system_reboot_detected: [
        { Message: 'prior process ended by a restart', SessionId: 'r1' },
        { Message: 'prior process ended by a restart', SessionId: 'r1' },
        { Message: 'prior process ended by a restart', SessionId: 'r2' },
      ],
    });
    const tools = captureTools({ ...ROLES.globalAdmin, eventTypeIndex: typeIndex({ hybrid_login_pending: 0.5, system_reboot_detected: 0.5 }) });
    const res = await runWithCaller(GA, () => tools.query_events.handler({ mode: 'search', query: 'laptop restarted' }));
    const body = JSON.parse(resultText(res)) as Body;

    expect(body.results).toHaveLength(10);
    expect(body.results.every((r) => r.eventType === 'hybrid_login_pending')).toBe(true);
    expect(body.matchedTypes?.map((t) => t.eventType)).toEqual(['hybrid_login_pending', 'system_reboot_detected']);
    expect(body.matchedTypes?.[0]).toMatchObject({ hitsInScan: 12, sessionsInScan: 12 });
    expect(body.matchedTypes?.[1]).toMatchObject({ hitsInScan: 3, sessionsInScan: 2 });
    expect(body.matchedTypes![0].bestScore).toBeGreaterThan(body.matchedTypes![1].bestScore);
    expect(body.matchedTypesOmitted).toBeUndefined();
    expect(notesOf(res)).toContain('matchedTypes lists each type with a hit');
  });

  it('leaves the overview out of a single-session scan', async () => {
    const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';
    const events = [
      { eventType: 'system_reboot_detected', severity: 'Info', message: 'laptop restarted' },
      { eventType: 'hybrid_login_pending', severity: 'Info', message: 'laptop restarted, sign-in pending' },
    ];
    vi.stubGlobal('fetch', vi.fn(async () => {
      const body = { success: true, sessionId: SESSION, count: events.length, events };
      return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
    }));
    const tools = captureTools({ ...ROLES.globalAdmin });
    const res = await runWithCaller(GA, () => tools.query_events.handler({ mode: 'search', query: 'laptop restarted', sessionId: SESSION }));
    const body = JSON.parse(resultText(res)) as Body;

    expect(body.results.length).toBeGreaterThan(0);
    expect(body).not.toHaveProperty('matchedTypes');
    expect(body).not.toHaveProperty('matchedTypesOmitted');
  });
});
