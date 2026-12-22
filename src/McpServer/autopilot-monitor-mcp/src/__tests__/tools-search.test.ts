/**
 * Unit tests for the cross-session paginated fan-out used by query_events(mode="search").
 * These are deterministic and run WITHOUT a backend token: fetchEventsViaIndex
 * takes an injectable page fetcher and clock, so we drive it with canned pages
 * instead of the live API.
 */
import { describe, it, expect } from 'vitest';
import {
  fetchEventsViaIndex,
  normalizeRawEvent,
  scoreEvent,
  queryHasProblemIntent,
  isProblemIntentKeyword,
  extractEventTypeCandidates,
  selectEventTypeCandidates,
  diversifyBySession,
  summarizeMatchedTypes,
  prioritizeFailureTypes,
  extractErrorCodeNeedles,
  computeKeywordSpecificity,
  orderBySelectivity,
  orderByRelevance,
  MAX_EVENT_TYPE_CANDIDATES,
  dedupeSynonymConcepts,
  entityRecallHint,
  ENTITY_CONFIRM_SCORE,
  type EntityEvidence,
  GENERIC_WORD_SHARE,
  genericWordTest,
  resolveQueryKeywords,
} from '../tools/search.js';
import { scanLexical } from '../search-provider.js';
import type { SearchDocument, SearchOptions } from '../search-provider.js';
import { isBenignHealthDetectionReport } from '../tools/shared.js';

describe('isBenignHealthDetectionReport', () => {
  const det = (over: Record<string, unknown> = {}) =>
    ({ scriptType: 'remediation', scriptPart: 'detection', complianceResult: 'True', ...over });

  it('true for a compliant remediation detection stamped script_failed', () => {
    expect(isBenignHealthDetectionReport('script_failed', det())).toBe(true);
  });
  it('true for a non-compliant detection too (verdict, not crash)', () => {
    expect(isBenignHealthDetectionReport('script_failed', det({ complianceResult: 'False', exitCode: '1' }))).toBe(true);
  });
  it('true for post-detection phase', () => {
    expect(isBenignHealthDetectionReport('script_failed', det({ scriptPart: 'post-detection' }))).toBe(true);
  });
  it('false when IME explicitly reported result=Failed (authoritative failure)', () => {
    expect(isBenignHealthDetectionReport('script_failed', det({ result: 'Failed' }))).toBe(false);
  });
  it('false for the remediation phase itself (a real crash there is a failure)', () => {
    expect(isBenignHealthDetectionReport('script_failed', det({ scriptPart: 'remediation' }))).toBe(false);
  });
  it('false for platform scripts', () => {
    expect(isBenignHealthDetectionReport('script_failed', { scriptType: 'platform', exitCode: '1' })).toBe(false);
  });
  it('false for non-failure event types (only guards mis-stamped script_failed rows)', () => {
    expect(isBenignHealthDetectionReport('script_completed', det())).toBe(false);
  });
  it('tolerates snake_case keys and missing data', () => {
    expect(isBenignHealthDetectionReport('script_failed', { script_type: 'remediation', script_part: 'detection' })).toBe(true);
    expect(isBenignHealthDetectionReport('script_failed', undefined)).toBe(false);
  });
});

type Page = { events?: Array<Record<string, unknown>>; nextLink?: string };

/** Build a fake page fetcher from a path -> page map; throws for unknown paths. */
function fakeFetcher(pages: Record<string, Page>): (path: string) => Promise<Page> {
  return async (path: string) => {
    if (!(path in pages)) throw new Error(`unexpected path: ${path}`);
    return pages[path];
  };
}

/** Monotonic fake clock: each call advances by `stepMs`. */
function fakeClock(startMs = 0, stepMs = 0): () => number {
  let t = startMs;
  return () => {
    const now = t;
    t += stepMs;
    return now;
  };
}

const BASE = '/api/raw/events';

// Keep the test's notion of "rare" in sync with the implementation gate (RARE_THRESHOLD = 3).
const RARE_THRESHOLD_FOR_TEST = 3;

describe('fetchEventsViaIndex', () => {
  it('drains a single event type across pages and reports truncated=false', async () => {
    const pages: Record<string, Page> = {
      [`${BASE}?eventType=app_install_failed&pageSize=200`]: {
        events: [{ sessionId: 's1', eventType: 'app_install_failed' }],
        nextLink: `${BASE}?pageSize=200&continuation=tok2&eventType=app_install_failed`,
      },
      [`${BASE}?pageSize=200&continuation=tok2&eventType=app_install_failed`]: {
        events: [{ sessionId: 's2', eventType: 'app_install_failed' }],
        // no nextLink → drained
      },
    };

    const res = await fetchEventsViaIndex(
      ['app_install_failed'], BASE, undefined,
      { pageSize: 200, maxPagesPerType: 10, wallClockMs: 60_000 },
      { fetchPage: fakeFetcher(pages), now: fakeClock() },
    );

    expect(res.events).toHaveLength(2);
    expect(res.anySucceeded).toBe(true);
    expect(res.truncated).toBe(false);
    expect(res.events.map((e) => e._sessionId)).toEqual(['s1', 's2']);
  });

  it('merges multiple event types and never duplicates events across single-type walks', async () => {
    const pages: Record<string, Page> = {
      [`${BASE}?eventType=app_install_failed&pageSize=200`]: {
        events: [{ sessionId: 's1', eventType: 'app_install_failed' }],
      },
      [`${BASE}?eventType=error_detected&pageSize=200`]: {
        // same session, different event type — a distinct event, NOT a dup
        events: [{ sessionId: 's1', eventType: 'error_detected' }],
      },
    };

    const res = await fetchEventsViaIndex(
      ['app_install_failed', 'error_detected'], BASE, undefined,
      { pageSize: 200, maxPagesPerType: 10, wallClockMs: 60_000 },
      { fetchPage: fakeFetcher(pages), now: fakeClock() },
    );

    expect(res.events).toHaveLength(2);
    expect(res.truncated).toBe(false);
    // Both belong to s1; the caller unions sessionIds into a Set downstream.
    expect(new Set(res.events.map((e) => e._sessionId))).toEqual(new Set(['s1']));
  });

  it('stops at maxPagesPerType and flags truncated=true (genuine recall gap)', async () => {
    const pages: Record<string, Page> = {
      [`${BASE}?eventType=log_entry&pageSize=200`]: {
        events: [{ sessionId: 's1', eventType: 'log_entry' }],
        nextLink: `${BASE}?pageSize=200&continuation=more&eventType=log_entry`,
      },
      // The 2nd page exists but the budget (1 page) stops us before fetching it.
      [`${BASE}?pageSize=200&continuation=more&eventType=log_entry`]: {
        events: [{ sessionId: 's2', eventType: 'log_entry' }],
      },
    };

    const res = await fetchEventsViaIndex(
      ['log_entry'], BASE, undefined,
      { pageSize: 200, maxPagesPerType: 1, wallClockMs: 60_000 },
      { fetchPage: fakeFetcher(pages), now: fakeClock() },
    );

    expect(res.events).toHaveLength(1);
    expect(res.truncated).toBe(true);
    expect(res.anySucceeded).toBe(true);
  });

  it('stops at the wall-clock deadline and flags truncated=true', async () => {
    const pages: Record<string, Page> = {
      [`${BASE}?eventType=a&pageSize=200`]: { events: [{ sessionId: 's1' }] },
      [`${BASE}?eventType=b&pageSize=200`]: { events: [{ sessionId: 's2' }] },
    };

    // Clock ticks: #1 deadline-init=0 (deadline=150), #2 type 'a' top=100
    // (<=150, runs), #3 type 'b' top=200 (>150, cut off). Step 100, budget 150.
    const res = await fetchEventsViaIndex(
      ['a', 'b'], BASE, undefined,
      { pageSize: 200, maxPagesPerType: 10, wallClockMs: 150 },
      { fetchPage: fakeFetcher(pages), now: fakeClock(0, 100) },
    );

    expect(res.truncated).toBe(true);
    // First type ran; second was cut off by the deadline before fetching.
    expect(res.events).toHaveLength(1);
    expect(res.events[0]._sessionId).toBe('s1');
  });

  it('preserves accumulated events when a later type errors, sets truncated, keeps anySucceeded', async () => {
    const pages: Record<string, Page> = {
      [`${BASE}?eventType=good&pageSize=200`]: { events: [{ sessionId: 's1', eventType: 'good' }] },
      // 'bad' has no entry → fetcher throws for it.
    };

    const res = await fetchEventsViaIndex(
      ['good', 'bad'], BASE, undefined,
      { pageSize: 200, maxPagesPerType: 10, wallClockMs: 60_000 },
      { fetchPage: fakeFetcher(pages), now: fakeClock() },
    );

    expect(res.events).toHaveLength(1); // 'good' preserved despite 'bad' failing
    expect(res.anySucceeded).toBe(true);
    expect(res.truncated).toBe(true);
  });

  it('reports anySucceeded=false when every type errors on its first page (→ caller falls back to legacy)', async () => {
    const res = await fetchEventsViaIndex(
      ['x', 'y'], BASE, undefined,
      { pageSize: 200, maxPagesPerType: 10, wallClockMs: 60_000 },
      { fetchPage: fakeFetcher({}), now: fakeClock() }, // empty map → every fetch throws
    );

    expect(res.events).toHaveLength(0);
    expect(res.anySucceeded).toBe(false);
    expect(res.truncated).toBe(true);
  });

  it('treats an empty-but-successful page as drained (anySucceeded=true, not truncated)', async () => {
    const pages: Record<string, Page> = {
      [`${BASE}?eventType=none&pageSize=200`]: { events: [] }, // no matches, no nextLink
    };

    const res = await fetchEventsViaIndex(
      ['none'], BASE, undefined,
      { pageSize: 200, maxPagesPerType: 10, wallClockMs: 60_000 },
      { fetchPage: fakeFetcher(pages), now: fakeClock() },
    );

    expect(res.events).toHaveLength(0);
    expect(res.anySucceeded).toBe(true);
    expect(res.truncated).toBe(false);
  });

  // Regression lock for the cross-session "0 matches" bug: /api/raw/events returns rows in
  // VERBATIM PascalCase (EventType/Severity-as-int/DataJson-as-string/PartitionKey), not the
  // enriched camelCase shape. fetchEventsViaIndex must normalize them so _sessionId is extracted
  // (sessionsSearchedCount) and the fields are present for scoreEvent (eventsMatched). The former
  // camelCase-only fixtures masked the defect.
  it('normalizes verbatim PascalCase raw rows so _sessionId and scorable fields survive', async () => {
    const tenant = '11111111-1111-1111-1111-111111111111';
    const sess = '22222222-2222-2222-2222-222222222222';
    const pages: Record<string, Page> = {
      [`${BASE}?eventType=app_install_failed&pageSize=200`]: {
        events: [
          {
            PartitionKey: `${tenant}_${sess}`,
            RowKey: '20260531120000000_0000000042',
            SessionId: sess,
            TenantId: tenant,
            EventType: 'app_install_failed',
            Severity: 3, // int → "Error"
            Source: 'IME',
            Phase: 2,
            Message: 'Installation is timeout',
            DataJson: '{"AppName":"Contoso VPN","ErrorCode":"0x87D13B66"}',
          },
        ],
      },
    };

    const res = await fetchEventsViaIndex(
      ['app_install_failed'], BASE, undefined,
      { pageSize: 200, maxPagesPerType: 10, wallClockMs: 60_000 },
      { fetchPage: fakeFetcher(pages), now: fakeClock() },
    );

    expect(res.events).toHaveLength(1);
    const ev = res.events[0];
    expect(ev._sessionId).toBe(sess); // was undefined pre-fix → sessionsSearchedCount:0
    expect(ev.eventType).toBe('app_install_failed');
    expect(ev.severity).toBe('Error'); // int 3 mapped back to the enum name
    expect(ev.message).toBe('Installation is timeout');
    // The normalized event must actually score (was 0 matches pre-fix).
    const scored = scoreEvent(ev, ['app', 'install', 'timeout'], true);
    expect(scored).not.toBeNull();
    expect(scored!.score).toBeGreaterThan(0);
  });

  it('recovers sessionId from the PartitionKey when the SessionId column is absent', async () => {
    const tenant = '33333333-3333-3333-3333-333333333333';
    const sess = '44444444-4444-4444-4444-444444444444';
    const pages: Record<string, Page> = {
      [`${BASE}?eventType=error_detected&pageSize=200`]: {
        events: [{ PartitionKey: `${tenant}_${sess}`, EventType: 'error_detected', Severity: 3 }],
      },
    };

    const res = await fetchEventsViaIndex(
      ['error_detected'], BASE, undefined,
      { pageSize: 200, maxPagesPerType: 10, wallClockMs: 60_000 },
      { fetchPage: fakeFetcher(pages), now: fakeClock() },
    );

    expect(res.events[0]._sessionId).toBe(sess);
  });
});

describe('normalizeRawEvent (raw PascalCase → enriched camelCase)', () => {
  it('maps every stored column and recovers the session id', () => {
    const ev = normalizeRawEvent({
      PartitionKey: 'tenant_abc_sess',
      SessionId: 'abc-session',
      EventType: 'system_reboot_detected',
      Severity: 1,
      Source: 'Agent',
      Phase: 4,
      Message: 'machine restarted',
      DataJson: '{"Reason":"WindowsUpdate"}',
      Timestamp: '2026-05-31T12:00:00Z',
    });
    expect(ev.eventType).toBe('system_reboot_detected');
    expect(ev.severity).toBe('Info'); // 1 → Info
    expect(ev.source).toBe('Agent');
    expect(ev.phase).toBe(4);
    expect(ev.message).toBe('machine restarted');
    expect(ev.data).toEqual({ Reason: 'WindowsUpdate' });
    expect(ev._sessionId).toBe('abc-session'); // explicit column wins over PartitionKey
    expect(ev.sessionId).toBe('abc-session');
  });

  it('maps the full severity int range to enum names', () => {
    const sev = (n: number) => normalizeRawEvent({ Severity: n }).severity;
    expect(sev(-1)).toBe('Trace');
    expect(sev(0)).toBe('Debug');
    expect(sev(1)).toBe('Info');
    expect(sev(2)).toBe('Warning');
    expect(sev(3)).toBe('Error');
    expect(sev(4)).toBe('Critical');
  });

  it('tolerates malformed DataJson (kept searchable as raw text)', () => {
    expect(normalizeRawEvent({ DataJson: '{not json' }).data).toEqual({ raw: '{not json' });
    expect(normalizeRawEvent({ DataJson: '' }).data).toBeUndefined();
  });

  it('falls back to camelCase keys (already-enriched row passes through unchanged)', () => {
    const ev = normalizeRawEvent({ eventType: 'log_entry', severity: 'Warning', sessionId: 's9', message: 'x' });
    expect(ev.eventType).toBe('log_entry');
    expect(ev.severity).toBe('Warning'); // name preserved as-is
    expect(ev._sessionId).toBe('s9');
  });
});

describe('resolveQueryKeywords (caller keywords are additive + lowercased)', () => {
  it('lowercases caller keywords so they can match the lowercased corpus', () => {
    // Regression: `keywords: ["BitLocker"]` used to flow through verbatim and match
    // nothing — silent empty result.
    expect(resolveQueryKeywords('encryption stuck', ['BitLocker'])).toEqual(['bitlocker', 'encryption', 'stuck']);
  });

  it('merges caller keywords with auto-extraction instead of replacing it', () => {
    // Regression: `??` replaced extraction entirely, discarding query-derived recall.
    const out = resolveQueryKeywords('bitlocker encryption failed', ['0x87D1041C']);
    expect(out).toEqual(['0x87d1041c', 'bitlocker', 'encryption', 'failed']);
  });

  it('dedupes a caller keyword already extracted from the query', () => {
    expect(resolveQueryKeywords('bitlocker failed', ['BitLocker'])).toEqual(['bitlocker', 'failed']);
  });

  it('drops empty / whitespace-only caller keywords', () => {
    expect(resolveQueryKeywords('bitlocker failed', ['  ', '', ' TPM '])).toEqual(['tpm', 'bitlocker', 'failed']);
  });

  it('falls back to pure auto-extraction when no keywords are supplied', () => {
    expect(resolveQueryKeywords('bitlocker failed')).toEqual(['bitlocker', 'failed']);
    expect(resolveQueryKeywords('bitlocker failed', [])).toEqual(['bitlocker', 'failed']);
  });
});

describe('queryHasProblemIntent', () => {
  it('detects failure-intent stems (incl. inflections)', () => {
    expect(queryHasProblemIntent(['error'])).toBe(true);
    expect(queryHasProblemIntent(['failed'])).toBe(true);   // "fail" stem
    expect(queryHasProblemIntent(['failure'])).toBe(true);
    expect(queryHasProblemIntent(['stuck'])).toBe(true);
    expect(queryHasProblemIntent(['timeout'])).toBe(true);
    expect(queryHasProblemIntent(['certificate', 'error', 'enrollment'])).toBe(true);
  });

  it('returns false for purely benign queries', () => {
    expect(queryHasProblemIntent(['certificate', 'enrollment'])).toBe(false);
    expect(queryHasProblemIntent(['desktop', 'arrived'])).toBe(false);
    expect(queryHasProblemIntent([])).toBe(false);
  });
});

describe('scoreEvent — severity-intent alignment', () => {
  const keywords = ['certificate', 'error', 'enrollment'];
  // Benign success: matches "enrollment" (eventType) + "certificate" (data).
  const benign = { eventType: 'enrollment_complete', severity: 'Info', data: { note: 'certificate ok' } };
  // Real failure: matches "error" (eventType) + "certificate" (data).
  const failure = { eventType: 'modern_deployment_error', severity: 'Error', data: { detail: 'certificate chain failed' } };

  it('scores benign and failure events equally when intent is absent', () => {
    const a = scoreEvent(benign, keywords, false);
    const b = scoreEvent(failure, keywords, false);
    expect(a?.score).toBeCloseTo(0.522, 2);
    expect(b?.score).toBeCloseTo(0.522, 2);
  });

  it('lifts the failure above the benign success when intent is present', () => {
    const a = scoreEvent(benign, keywords, true);
    const b = scoreEvent(failure, keywords, true);
    expect(a!.score).toBeLessThan(b!.score);
    expect(b?.score).toBeCloseTo(0.783, 2); // 0.522 * 1.5
    expect(a?.score).toBeCloseTo(0.313, 2); // 0.522 * 0.6 (benign Info damped)
  });

  it('clamps a boosted score into [0, 1]', () => {
    const strong = { eventType: 'enrollment_failed', severity: 'Error' }; // "enrollment" + "error"? only "enrollment"
    const s = scoreEvent({ eventType: 'error_enrollment_certificate' }, keywords, true);
    expect(s!.score).toBeLessThanOrEqual(1);
    expect(scoreEvent(strong, keywords, true)!.score).toBeLessThanOrEqual(1);
  });

  it('returns null when no keyword matches', () => {
    expect(scoreEvent({ eventType: 'network_state_change', severity: 'Info' }, keywords, true)).toBeNull();
  });
});

describe('scoreEvent — benign health-detection report is damped, not boosted', () => {
  // A compliant health-script detection mis-stamped script_failed/Error must not ride the
  // failure boost: it should rank like an Info event so it stops polluting problem queries.
  const keywords = ['compliance', 'script', 'failed'];
  const benignDetection = {
    eventType: 'script_failed', severity: 'Error',
    data: { scriptType: 'remediation', scriptPart: 'detection', complianceResult: 'True', exitCode: '0' },
    message: 'Remediation script 55f2e743: compliance=True (exit: 0)',
  };
  const realScriptFailure = {
    eventType: 'script_failed', severity: 'Error',
    data: { scriptType: 'remediation', scriptPart: 'remediation', exitCode: '1' },
    message: 'Remediation script crashed',
  };

  it('ranks the benign compliant detection below a real script failure on a problem query', () => {
    const benign = scoreEvent(benignDetection, keywords, true)!;
    const real = scoreEvent(realScriptFailure, keywords, true)!;
    expect(benign.score).toBeLessThan(real.score);
  });

  it('damps the benign detection by the Info factor (0.6) not the failure factor (1.5)', () => {
    // Single low-weight keyword keeps the unboosted score < 1 so the ×0.6 damp is exact
    // (a multi-keyword match would clamp the unboosted score to 1.0 first).
    const kw = ['compliance'];
    const boosted = scoreEvent(benignDetection, kw, true)!;
    const unboosted = scoreEvent(benignDetection, kw, false)!;
    expect(unboosted.score).toBeLessThan(1);
    expect(boosted.score).toBeCloseTo(unboosted.score * 0.6, 5);
  });
});

describe('extractEventTypeCandidates — ranking + broad-catalog coverage', () => {
  it('ranks the type matching the most keywords first', () => {
    const ranked = extractEventTypeCandidates(['hello', 'provisioning', 'failed']);
    // hello_provisioning_failed matches all three keywords → must rank #1.
    expect(ranked[0]).toBe('hello_provisioning_failed');
  });

  it('returns the full ranked set (not pre-capped) so a broad keyword surfaces many types', () => {
    // "hello" alone matches the whole hello_* family — well beyond the per-walk cap.
    // The caller (fetchSessionEvents) caps to the top-N; this fn must NOT pre-truncate,
    // otherwise the catalog-completion regression (legacy fallback) reappears.
    const ranked = extractEventTypeCandidates(['hello']);
    expect(ranked.length).toBeGreaterThan(10);
    expect(ranked).toContain('hello_provisioning_failed');
    expect(ranked.every((t) => t.includes('hello'))).toBe(true);
  });

  it('returns [] when no keyword maps to any event type (→ caller uses legacy path)', () => {
    expect(extractEventTypeCandidates(['zzzznomatch'])).toEqual([]);
  });
});

describe('selectEventTypeCandidates (lexical + semantic blend)', () => {
  // Minimal fake vector provider returning canned semantic hits.
  const provider = (eventTypes: string[], opts: { throws?: boolean; size?: number; semanticCapable?: boolean } = {}) => ({
    name: 'fake',
    semanticCapable: opts.semanticCapable ?? true,
    size: opts.size ?? eventTypes.length,
    index: async () => {},
    search: async () => {
      if (opts.throws) throw new Error('embed failed');
      return eventTypes.map((et, i) => ({ id: et, text: et, metadata: { eventType: et }, score: 1 - i * 0.01 }));
    },
  });

  it('keeps lexical matches first, then appends semantic-only additions', async () => {
    const { candidates, semanticRan } = await selectEventTypeCandidates('bitlocker', ['bitlocker'], provider(['tpm_status', 'secureboot_status']));
    expect(candidates[0]).toBe('bitlocker_status'); // lexical, precise → first
    expect(candidates).toContain('tpm_status');
    expect(candidates).toContain('secureboot_status');
    expect(semanticRan).toBe(true);
  });

  it('reports a ranking that ran without a type above the floor apart from one that never ran', async () => {
    const ranNothing = await selectEventTypeCandidates('lid closed', ['lid', 'closed'], provider([], { size: 3 }));
    expect(ranNothing.semanticTypeScores.size).toBe(0);
    expect(ranNothing.semanticRan).toBe(true);
  });

  it('returns the cosine score for each semantically-selected type', async () => {
    const { semanticTypeScores, nameTypeScores } = await selectEventTypeCandidates('bitlocker', ['bitlocker'], provider(['tpm_status', 'secureboot_status']));
    // provider scores are 1 - i*0.01 → tpm_status=1.0, secureboot_status=0.99.
    expect(semanticTypeScores.get('tpm_status')).toBeCloseTo(1.0, 5);
    expect(semanticTypeScores.get('secureboot_status')).toBeCloseTo(0.99, 5);
    // An index without alternates has one vector per type: its names rank the same.
    expect(nameTypeScores).toEqual(semanticTypeScores);
  });

  it('ranks the names apart from the best vectors, over every type above the threshold', async () => {
    // Sixteen types whose sentence fits the question (best vector 0.9, name 0.2) and one whose name fits.
    const hits = [
      ...Array.from({ length: MAX_EVENT_TYPE_CANDIDATES }, (_, i) => ({ et: `sentence_fits_${i}`, score: 0.9, primaryScore: 0.2 })),
      { et: 'name_fits', score: 0.5, primaryScore: 0.5 },
    ];
    let asked: SearchOptions | undefined;
    const index = {
      name: 'fake', semanticCapable: true, size: 300, index: async () => {},
      search: async (_query: string, options?: SearchOptions) => {
        asked = options;
        return hits.map((h) => ({ id: h.et, text: h.et, metadata: { eventType: h.et }, score: h.score, primaryScore: h.primaryScore }));
      },
    };
    const out = await selectEventTypeCandidates('question', [], index);
    expect(asked?.topK).toBe(300);
    expect([...out.semanticTypeScores.keys()]).toEqual(hits.slice(0, MAX_EVENT_TYPE_CANDIDATES).map((h) => h.et));
    expect([...out.nameTypeScores]).toEqual([['name_fits', 0.5]]);
    // The walk takes the best vectors; the name ranking only confirms.
    expect(out.candidates).not.toContain('name_fits');
  });

  it('surfaces semantically-related types even when NO keyword matches lexically', async () => {
    // "encryption" matches no event-type name lexically; semantic maps it to bitlocker_status.
    expect(extractEventTypeCandidates(['encryption'])).toEqual([]);
    const { candidates, semanticTypeScores } = await selectEventTypeCandidates('disk encryption', ['encryption'], provider(['bitlocker_status']));
    expect(candidates).toEqual(['bitlocker_status']);
    expect(semanticTypeScores.get('bitlocker_status')).toBeCloseTo(1.0, 5);
  });

  it('degrades to keyword-only (empty semantic scores) when no vector index is available', async () => {
    const noIndex = await selectEventTypeCandidates('bitlocker', ['bitlocker'], undefined);
    expect(noIndex.candidates).toEqual(['bitlocker_status']);
    expect(noIndex.semanticTypeScores.size).toBe(0);
    expect(noIndex.semanticRan).toBe(false);
    const emptyIndex = await selectEventTypeCandidates('bitlocker', ['bitlocker'], provider([], { size: 0 }));
    expect(emptyIndex.candidates).toEqual(['bitlocker_status']);
    expect(emptyIndex.semanticTypeScores.size).toBe(0);
    expect(emptyIndex.semanticRan).toBe(false);
  });

  it('falls back to keyword-only if the embedder throws', async () => {
    const out = await selectEventTypeCandidates('bitlocker', ['bitlocker'], provider(['tpm_status'], { throws: true }));
    expect(out.candidates).toEqual(['bitlocker_status']);
    expect(out.semanticTypeScores.size).toBe(0);
    expect(out.semanticRan).toBe(false);
  });

  it('skips semantic selection for a non-semantic (fuse) backend — its scores are not cosines', async () => {
    // Regression: gating on index PRESENCE alone let SEARCH_BACKEND=fuse feed inverted
    // fuzzy-match scores through cosine-calibrated thresholds as fake cosines.
    const out = await selectEventTypeCandidates('bitlocker', ['bitlocker'], provider(['tpm_status'], { semanticCapable: false }));
    expect(out.candidates).toEqual(['bitlocker_status']);
    expect(out.semanticTypeScores.size).toBe(0);
    expect(out.semanticRan).toBe(false);
  });
});

describe('scoreEvent — semantic floor (the core recall fix)', () => {
  it('surfaces a semantically-selected event with ZERO keyword overlap instead of dropping it', () => {
    // The regression: query maps to system_reboot_detected via the vector index, but no
    // query word matches the event lexically. Pre-fix this returned null → 0 results.
    const semanticTypeScores = new Map([['system_reboot_detected', 0.45]]);
    const ev = { eventType: 'system_reboot_detected', severity: 'Info' };
    const s = scoreEvent(ev, ['machine', 'unexpectedly'], false, semanticTypeScores);
    expect(s).not.toBeNull();
    expect(s!.matchedKeywords).toEqual([]);
    expect(s!.bestFields).toEqual(['eventType(semantic)']);
    expect(s!.score).toBeGreaterThanOrEqual(0.15); // always clears the fast-tier minScore (0.1)
  });

  it('still returns null with no keyword match AND no semantic score (single-session / legacy)', () => {
    expect(scoreEvent({ eventType: 'system_reboot_detected' }, ['machine'], false)).toBeNull();
    expect(scoreEvent({ eventType: 'system_reboot_detected' }, ['machine'], false, new Map())).toBeNull();
  });

  it('ranks a strong lexical match above a semantic-only one', () => {
    const semanticTypeScores = new Map([['network_state_change', 0.4]]);
    const lexical = scoreEvent({ eventType: 'certificate_error', severity: 'Error' }, ['certificate', 'error'], false, semanticTypeScores);
    const semanticOnly = scoreEvent({ eventType: 'network_state_change', severity: 'Info' }, ['certificate', 'error'], false, semanticTypeScores);
    expect(lexical!.score).toBeGreaterThan(semanticOnly!.score);
  });

  it('scales the floor with cosine — a closer type outranks a looser one', () => {
    const close = scoreEvent({ eventType: 'a' }, ['x'], false, new Map([['a', 0.9]]));
    const loose = scoreEvent({ eventType: 'b' }, ['x'], false, new Map([['b', 0.31]]));
    expect(close!.score).toBeGreaterThan(loose!.score);
  });
});

describe('scoreEvent — synonym-aware matching', () => {
  it('matches a query word to its synonym in the event type (restarted → reboot)', () => {
    // "restarted" is not a literal substring of system_reboot_detected, but "reboot" (its
    // synonym) is — so the event matches lexically, no semantic floor needed.
    const s = scoreEvent({ eventType: 'system_reboot_detected', severity: 'Info' }, ['restarted'], false);
    expect(s).not.toBeNull();
    expect(s!.matchedKeywords).toEqual(['restarted']);
    expect(s!.bestFields).toContain('eventType');
  });

  it('matches "stuck" to a timeout/stall event', () => {
    const s = scoreEvent({ eventType: 'app_install_timeout' }, ['stuck'], false);
    expect(s).not.toBeNull();
    expect(s!.matchedKeywords).toEqual(['stuck']);
  });

  it('does NOT let a short synonym match mid-word ("stall"⊂"install", "hang"⊂"change")', () => {
    // Regression: "timeout"→synonym "stall" must not match app_install_started via the "stall"
    // inside "install"; likewise "hang" must not match network_state_change via "change".
    expect(scoreEvent({ eventType: 'app_install_started', severity: 'Info' }, ['timeout'], false)).toBeNull();
    expect(scoreEvent({ eventType: 'network_state_change', severity: 'Info' }, ['timeout'], false)).toBeNull();
  });
});

describe('prioritizeFailureTypes', () => {
  it('moves failure-signal types ahead of benign ones, preserving relative order', () => {
    // The "app install timeout" trap: app_install_started (benign, high-volume) is walked
    // first and starves app_install_failed of the budget. Reorder → failure first.
    const out = prioritizeFailureTypes([
      'app_install_started', 'app_install_failed', 'app_install_completed', 'modern_deployment_error',
    ]);
    expect(out).toEqual([
      'app_install_failed', 'modern_deployment_error', 'app_install_started', 'app_install_completed',
    ]);
  });

  it('is a no-op when no type is a failure signal', () => {
    const input = ['tpm_status', 'download_progress', 'desktop_arrived'];
    expect(prioritizeFailureTypes(input)).toEqual(input);
  });
});

describe('isProblemIntentKeyword', () => {
  it('flags failure-intent stems, not entity words', () => {
    expect(isProblemIntentKeyword('failed')).toBe(true);
    expect(isProblemIntentKeyword('timeout')).toBe(true);
    expect(isProblemIntentKeyword('stuck')).toBe(true);
    expect(isProblemIntentKeyword('bitlocker')).toBe(false);
    expect(isProblemIntentKeyword('download')).toBe(false);
  });
});

describe('computeKeywordSpecificity', () => {
  it('rates a named entity as far rarer than a generic failure word', () => {
    const spec = computeKeywordSpecificity(['bitlocker', 'failed', 'download']);
    // "bitlocker" → only bitlocker_status; "failed" → the whole *_failed family.
    expect(spec.get('bitlocker')).toBe(1);
    expect(spec.get('download')!).toBeLessThanOrEqual(RARE_THRESHOLD_FOR_TEST);
    expect(spec.get('failed')!).toBeGreaterThan(spec.get('bitlocker')!);
    expect(spec.get('failed')!).toBeGreaterThan(RARE_THRESHOLD_FOR_TEST);
  });

  it('keeps a notice type searchable without diluting its entity keyword', () => {
    // download_progress_throttled only qualifies download_progress: a "download" query still finds
    // it, and "download" stays a rare named entity.
    expect(extractEventTypeCandidates(['download'])).toContain('download_progress_throttled');
    expect(computeKeywordSpecificity(['download']).get('download')!).toBeLessThanOrEqual(RARE_THRESHOLD_FOR_TEST);
  });
});

describe('dedupeSynonymConcepts', () => {
  it('collapses two query words from the SAME synonym group to one concept', () => {
    // "stuck" and "timeout" are one concept — must not double-count coverage.
    expect(dedupeSynonymConcepts(['app', 'download', 'stuck', 'timeout'])).toEqual(['app', 'download', 'stuck']);
  });
  it('is a no-op when there are no intra-group duplicates', () => {
    expect(dedupeSynonymConcepts(['bitlocker', 'encryption', 'failed'])).toEqual(['bitlocker', 'encryption', 'failed']);
  });
});

describe('orderBySelectivity (fetch-fairness - rare named entity walked first)', () => {
  it('puts the type selected by the RAREST keyword first, so it is not starved', () => {
    const kws = ['bitlocker', 'encryption', 'failed'];
    const spec = computeKeywordSpecificity(kws);
    // enrollment_failed (generic "failed") must NOT precede bitlocker_status (rare "bitlocker").
    const ordered = orderBySelectivity(['enrollment_failed', 'bitlocker_status'], kws, spec);
    expect(ordered[0]).toBe('bitlocker_status');
  });

  it('preserves failure-priority as the within-selectivity tie-break', () => {
    const kws = ['app', 'install'];
    const spec = computeKeywordSpecificity(kws);
    // app_install_failed / _started have the same selectivity → failure first (old behavior).
    const ordered = orderBySelectivity(['app_install_started', 'app_install_failed'], kws, spec);
    expect(ordered).toEqual(['app_install_failed', 'app_install_started']);
  });
});

describe('orderByRelevance (cross-session walk order)', () => {
  const order = (types: string[], kws: string[], evidence: Partial<EntityEvidence>) =>
    orderByRelevance(types, kws, computeKeywordSpecificity(kws), {
      semanticTypeScores: new Map<string, number>(), semanticRan: true, isGeneric: () => false, ...evidence,
    });

  it('puts a type first as named only by the score of its name; its sentence only orders it', () => {
    // Both words are rare; tpm_status fits the question by its sentence, bitlocker_status by its name.
    const kws = ['bitlocker', 'tpm'];
    const semanticTypeScores = new Map([['bitlocker_status', 0.45], ['tpm_status', 0.8]]);
    const nameTypeScores = new Map([['bitlocker_status', 0.45], ['tpm_status', 0.35]]);
    expect(order(['tpm_status', 'bitlocker_status'], kws, { semanticTypeScores, nameTypeScores })).toEqual(['bitlocker_status', 'tpm_status']);
    // Confirmed by the best vectors, both would count as named and the sentence would win.
    expect(order(['tpm_status', 'bitlocker_status'], kws, { semanticTypeScores })).toEqual(['tpm_status', 'bitlocker_status']);
  });

  it('does not walk the types of an everyday word first', () => {
    // "device" is in three type names and in a fifth of the product's texts; the question is about a restart.
    const kws = ['device', 'restarted', 'unexpectedly'];
    const types = ['device_location', 'device_registration_event', 'device_blocked', 'previous_crash_detected', 'system_reboot_detected'];
    const semanticTypeScores = new Map([
      ['system_reboot_detected', 0.55], ['previous_crash_detected', 0.54], ['device_blocked', 0.48], ['device_location', 0.34],
    ]);
    expect(orderBySelectivity(types, kws, computeKeywordSpecificity(kws))[0]).toBe('device_blocked');
    expect(order(types, kws, { semanticTypeScores, isGeneric: (kw) => kw === 'device' })).toEqual([
      'system_reboot_detected', 'previous_crash_detected', 'device_blocked', 'device_location', 'device_registration_event',
    ]);
  });

  it('keeps the type a rare word names ahead of many semantically closer types', () => {
    // The type index scores agent_shutdown low for "shutdown during esp"; on score alone it would fall behind the cap.
    const kws = ['shutdown', 'esp'];
    const esp = extractEventTypeCandidates(['esp']);
    expect(esp.length).toBeGreaterThanOrEqual(MAX_EVENT_TYPE_CANDIDATES);
    const semanticTypeScores = new Map(esp.map((type, i) => [type, 0.66 - i * 0.01] as const));
    const ordered = order(['agent_shutdown', ...esp], kws, { semanticTypeScores, isGeneric: (kw) => kw === 'esp' });
    expect(ordered[0]).toBe('agent_shutdown');
    expect(ordered.slice(1, 4)).toEqual(esp.slice(0, 3));
  });

  it('walks a confirmed type before the other types of rare words, whatever their relevance', () => {
    // esp_appx_failure_analysis has the higher relevance (a failure type on a problem query) but is not confirmed.
    const kws = ['bitlocker', 'appx', 'failed'];
    const semanticTypeScores = new Map([
      ['bitlocker_status', ENTITY_CONFIRM_SCORE], ['esp_appx_failure_analysis', ENTITY_CONFIRM_SCORE - 0.01],
    ]);
    expect(order(['enrollment_failed', 'esp_appx_failure_analysis', 'bitlocker_status'], kws, { semanticTypeScores }))
      .toEqual(['bitlocker_status', 'esp_appx_failure_analysis', 'enrollment_failed']);
  });

  it('pulls forward only the types of a rare word that names no problem', () => {
    // "blocked" selects three types, but it names a problem, not an entity.
    const blocked = new Map([['endpoint_fallback', 0.6], ['device_blocked', 0.2]]);
    expect(order(['device_blocked', 'endpoint_fallback'], ['blocked'], { semanticTypeScores: blocked }))
      .toEqual(['endpoint_fallback', 'device_blocked']);
    // "office" selects five types: not rare.
    const office = new Map([['app_install_started', 0.7], ['office_install_started', 0.3]]);
    expect(order(['office_install_started', 'app_install_started'], ['office'], { semanticTypeScores: office }))
      .toEqual(['app_install_started', 'office_install_started']);
  });

  it('ranks the rest by semantic score plus the bump of the best word that selects the type', () => {
    // "office" selects five types: specific. "install" selects eleven: the smaller bump.
    const kws = ['office', 'install'];
    const semanticTypeScores = new Map([['app_install_started', 0.52], ['office_install_started', 0.5]]);
    expect(order(['app_install_started', 'office_install_started'], kws, { semanticTypeScores }))
      .toEqual(['office_install_started', 'app_install_started']);
    // An everyday word gives only the smaller bump, however few types it selects.
    expect(order(['app_install_started', 'office_install_started'], kws, { semanticTypeScores, isGeneric: (kw) => kw === 'office' }))
      .toEqual(['app_install_started', 'office_install_started']);
  });

  it('lifts a failure type on a problem query only', () => {
    const semanticTypeScores = new Map([['script_completed', 0.53], ['script_failed', 0.5]]);
    expect(order(['script_completed', 'script_failed'], ['script', 'stuck'], { semanticTypeScores }))
      .toEqual(['script_failed', 'script_completed']);
    expect(order(['script_failed', 'script_completed'], ['script', 'output'], { semanticTypeScores }))
      .toEqual(['script_completed', 'script_failed']);
  });

  it('keeps the selectivity order on a tie', () => {
    expect(order(['app_install_started', 'app_install_failed'], ['app', 'install'], {}))
      .toEqual(['app_install_failed', 'app_install_started']);
  });

  it('returns the given types only', () => {
    // bitlocker_status is confirmed by the words, but the caller did not offer it.
    expect(order(['enrollment_failed'], ['bitlocker', 'failed'], { semanticRan: false })).toEqual(['enrollment_failed']);
  });
});

describe('scoreEvent — intra-query synonym de-dup', () => {
  it('does not let a doubled timeout concept inflate an off-topic type above the named entity', () => {
    const kws = ['app', 'download', 'stuck', 'timeout'];
    const spec = computeKeywordSpecificity(kws);
    // hello_wait_timeout matches only the timeout concept (stuck≡timeout → counted once);
    // app_download_started matches the named entity "download" (+"app").
    const hello = scoreEvent({ eventType: 'hello_wait_timeout', severity: 'Info' }, kws, true, undefined, spec)!;
    const dl = scoreEvent({ eventType: 'app_download_started', severity: 'Info' }, kws, true, undefined, spec)!;
    expect(dl.score).toBeGreaterThan(hello.score);
  });
});

describe('scoreEvent — specificity-gated named-entity boost', () => {
  it('lifts a rare Info entity (bitlocker_status) ABOVE a generic-failure Error on a problem query', () => {
    const kws = ['bitlocker', 'encryption', 'failed'];
    const spec = computeKeywordSpecificity(kws);
    const entity = scoreEvent({ eventType: 'bitlocker_status', severity: 'Info' }, kws, true, undefined, spec)!;
    const generic = scoreEvent({ eventType: 'enrollment_failed', severity: 'Error' }, kws, true, undefined, spec)!;
    expect(entity.score).toBeGreaterThan(generic.score);
  });

  it('does NOT boost a high-volume benign type matched only by GENERIC words (no flood)', () => {
    const kws = ['app', 'install', 'error'];
    const spec = computeKeywordSpecificity(kws);
    // "app"/"install" are not rare (>3 types) → app_install_started stays Info-damped, so a real
    // failure still outranks it on a problem query.
    const benign = scoreEvent({ eventType: 'app_install_started', severity: 'Info' }, kws, true, undefined, spec)!;
    const failure = scoreEvent({ eventType: 'app_install_failed', severity: 'Error' }, kws, true, undefined, spec)!;
    expect(failure.score).toBeGreaterThan(benign.score);
  });

  it('withholds the boost from a type that only an everyday word names', () => {
    // "device" selects three types, so it counts as rare, but it is everyday product language.
    const kws = ['device', 'restarted', 'failed'];
    const spec = computeKeywordSpecificity(kws);
    const isGeneric = (kw: string) => kw === 'device';
    const location = { eventType: 'device_location', severity: 'Info' };
    const boosted = scoreEvent(location, kws, true, undefined, spec)!;
    const damped = scoreEvent(location, kws, true, undefined, spec, undefined, isGeneric)!;
    expect(damped.score).toBeCloseTo(boosted.score * (0.6 / 1.6), 10);
    // A rare word that is not everyday language keeps it.
    const bitlocker = { eventType: 'bitlocker_status', severity: 'Info' };
    const entityKws = ['bitlocker', 'device', 'failed'];
    const entitySpec = computeKeywordSpecificity(entityKws);
    expect(scoreEvent(bitlocker, entityKws, true, undefined, entitySpec, undefined, isGeneric)!.score)
      .toBe(scoreEvent(bitlocker, entityKws, true, undefined, entitySpec)!.score);
  });

  it('is inert without the specificity map (existing callers unaffected)', () => {
    const kws = ['bitlocker', 'failed'];
    const withMap = scoreEvent({ eventType: 'bitlocker_status', severity: 'Info' }, kws, true, undefined, computeKeywordSpecificity(kws))!;
    const without = scoreEvent({ eventType: 'bitlocker_status', severity: 'Info' }, kws, true)!;
    expect(withMap.score).toBeGreaterThan(without.score); // boost only applies when the map is present
  });
});

describe('starvation repro — rare entity is captured within a tight budget once ordered first', () => {
  it('orderByRelevance + a 1-type budget fetches bitlocker_status, not the generic flood', async () => {
    const kws = ['bitlocker', 'failed'];
    const spec = computeKeywordSpecificity(kws);
    const ordered = orderByRelevance(['enrollment_failed', 'bitlocker_status'], kws, spec,
      { semanticTypeScores: new Map(), semanticRan: false, isGeneric: () => false });

    const pages: Record<string, Page> = {
      [`${BASE}?eventType=bitlocker_status&pageSize=200`]: {
        events: [{ sessionId: 'b1', eventType: 'bitlocker_status' }],
        // drains in one page
      },
      [`${BASE}?eventType=enrollment_failed&pageSize=200`]: {
        events: [{ sessionId: 'e1', eventType: 'enrollment_failed' }],
      },
    };

    // Wall-clock expires after the FIRST type's page (deadline=10: pre-loop now()=0 sets it,
    // the bitlocker_status check at now()=8 passes, the enrollment_failed check at now()=16 trips).
    const res = await fetchEventsViaIndex(
      ordered, BASE, undefined,
      { pageSize: 200, maxPagesPerType: 5, wallClockMs: 10 },
      { fetchPage: fakeFetcher(pages), now: fakeClock(0, 8) },
    );

    // Pre-fix (failure-first order) this would fetch enrollment_failed and starve bitlocker_status.
    expect(res.events.map((e) => e.eventType)).toContain('bitlocker_status');
    expect(res.truncated).toBe(true); // budget genuinely cut the walk short
  });
});

describe('entityRecallHint', () => {
  // No semantic ranking and no generic words: the hint goes by the words alone.
  const WORDS_ONLY: EntityEvidence = { semanticTypeScores: new Map<string, number>(), semanticRan: false, isGeneric: () => false };
  const hint = (kws: string[], evidence: Partial<EntityEvidence> = {}) =>
    entityRecallHint(kws, computeKeywordSpecificity(kws), { ...WORDS_ONLY, ...evidence });
  const named = (text: string | undefined): string[] => [...(text?.split('eventType=')[1] ?? '').matchAll(/"([a-z0-9_]+)"/g)].map((m) => m[1]);

  it('names the entity event type for exhaustive recall', () => {
    const text = hint(['bitlocker', 'failed']);
    expect(text).toContain('bitlocker_status');
    expect(text).toContain('find_sessions(by="event"');
  });

  it('returns undefined when no rare named entity is present', () => {
    expect(hint(['enrollment', 'failed'])).toBeUndefined();
  });

  it('leaves out a type that only everyday product words select', () => {
    // "devices" is in three type names and in a fifth of the product's texts: not the entity of the question.
    expect(named(hint(['devices', 'bitlocker', 'problems'], { isGeneric: (kw) => kw === 'devices' }))).toEqual(['bitlocker_status']);
    expect(hint(['device', 'restarted', 'unexpectedly'], { isGeneric: (kw) => kw === 'device' })).toBeUndefined();
  });

  it('keeps a type that a further, non-generic word of the query also selects', () => {
    const isGeneric = (kw: string) => kw === 'rules';
    expect(named(hint(['rules', 'collection'], { isGeneric }))).toEqual(['gather_rules_collection_started', 'gather_rules_collection_completed']);
    expect(hint(['rules'], { isGeneric })).toBeUndefined();
  });

  it('needs the semantic ranking to confirm a type when the ranking ran', () => {
    // "lid" sits inside cert_validation; the question is not about certificates.
    expect(hint(['lid', 'closed', 'setup'], { semanticRan: true })).toBeUndefined();
    // Without a ranking there is nothing to confirm with, and the words decide.
    expect(named(hint(['lid', 'closed', 'setup']))).toEqual(['cert_validation']);
    const at = new Map([['cert_validation', ENTITY_CONFIRM_SCORE]]);
    expect(named(hint(['certificate', 'error'], { semanticRan: true, semanticTypeScores: at }))).toEqual(['cert_validation']);
    const below = new Map([['cert_validation', ENTITY_CONFIRM_SCORE - 0.01]]);
    expect(hint(['certificate', 'error'], { semanticRan: true, semanticTypeScores: below })).toBeUndefined();
  });

  it('confirms a type by the score of its name, not of its sentence, when the ranking has both', () => {
    const sentenceFits = new Map([['cert_validation', 0.8]]);
    const nameBelow = new Map([['cert_validation', ENTITY_CONFIRM_SCORE - 0.01]]);
    expect(hint(['certificate', 'error'], { semanticRan: true, semanticTypeScores: sentenceFits, nameTypeScores: nameBelow })).toBeUndefined();
    const nameAt = new Map([['cert_validation', ENTITY_CONFIRM_SCORE]]);
    expect(named(hint(['certificate', 'error'], { semanticRan: true, semanticTypeScores: new Map(), nameTypeScores: nameAt })))
      .toEqual(['cert_validation']);
    // The names also set the order: the sentences would put download_progress first.
    const best = new Map([['download_progress', 0.9], ['app_download_started', 0.5], ['download_progress_throttled', 0.5]]);
    const names = new Map([['download_progress', 0.45], ['app_download_started', 0.69], ['download_progress_throttled', 0.62]]);
    expect(named(hint(['app', 'stuck', 'downloading'], { semanticRan: true, semanticTypeScores: best, nameTypeScores: names })))
      .toEqual(['app_download_started', 'download_progress_throttled', 'download_progress']);
  });

  it('names a type the query spells out without semantic confirmation', () => {
    // The domain synonym turns "delivery optimization" into the keyword do_telemetry, the type's own name.
    expect(named(hint(['do_telemetry', 'delivery', 'optimization'], { semanticRan: true }))).toEqual(['do_telemetry']);
  });

  it('orders by semantic score, then by the rarest selecting word, and names at most three', () => {
    const scores = new Map([['download_progress', 0.59], ['app_download_started', 0.69], ['download_progress_throttled', 0.62]]);
    expect(named(hint(['app', 'stuck', 'downloading'], { semanticRan: true, semanticTypeScores: scores })))
      .toEqual(['app_download_started', 'download_progress_throttled', 'download_progress']);
    // Without scores the rarest word goes first: bitlocker (one type) before devices (three), cut at three.
    expect(named(hint(['devices', 'bitlocker']))).toEqual(['bitlocker_status', 'device_location', 'device_registration_event']);
  });
});

describe('genericWordTest', () => {
  // Five texts each: a word in one of them sits exactly at GENERIC_WORD_SHARE.
  const corpus = (texts: string[], scan = true) => ({
    name: 'stub', semanticCapable: false, size: texts.length, index: async () => {}, search: async () => [],
    ...(scan ? { lexicalMatch: (needles: string[]) => scanLexical(texts.map((text, i) => ({ id: `T${i}`, text, metadata: {} })), needles) } : {}),
  });
  const rules = corpus(['Device check', 'device name', 'App timeout', 'TPM state', 'Proxy']);
  const docs = corpus(['Setup', 'Roles', 'Settings', 'Proxy and network', 'Security']);

  it('counts a word in at least the share of one corpus as generic', () => {
    expect(GENERIC_WORD_SHARE).toBe(0.2);
    const isGeneric = genericWordTest([rules, docs]);
    expect(isGeneric('device')).toBe(true); // 2 of 5 rule texts
    expect(isGeneric('tpm')).toBe(true); // 1 of 5: exactly the share
    expect(isGeneric('bitlocker')).toBe(false);
  });

  it('lets any one corpus decide', () => {
    expect(genericWordTest([corpus(['a', 'b', 'c', 'd', 'e', 'f']), docs])('proxy')).toBe(true); // docs only
  });

  it('gives no say to a corpus that is absent, empty or cannot scan', () => {
    expect(genericWordTest([undefined, corpus([]), corpus(['device'], false)])('device')).toBe(false);
  });
});

describe('diversifyBySession', () => {
  const ev = (sid: string, score: number) => ({ event: { _sessionId: sid }, score });

  it('surfaces a second session instead of a third event from the same one', () => {
    // Score order: A, A, A, B, C. guaranteedTop=2 → lock A,A then per-session cap surfaces B.
    const scored = [ev('A', 9), ev('A', 8), ev('A', 7), ev('B', 6), ev('C', 5)];
    const out = diversifyBySession(scored, 3, 2, 2);
    expect(out.map((s) => s.event._sessionId)).toEqual(['A', 'A', 'B']);
  });

  it('backfills (never drops) when distinct sessions run out', () => {
    const scored = [ev('A', 9), ev('A', 8), ev('A', 7)];
    const out = diversifyBySession(scored, 3);
    expect(out).toHaveLength(3); // single session → same as a plain top-K slice
    expect(out.map((s) => s.event._sessionId)).toEqual(['A', 'A', 'A']);
  });

  it('respects topK and preserves score order within the picked set', () => {
    const scored = [ev('A', 9), ev('B', 8), ev('A', 7), ev('C', 6)];
    const out = diversifyBySession(scored, 2);
    expect(out.map((s) => s.event._sessionId)).toEqual(['A', 'B']);
  });

  it('guaranteedTop locks the strongest hits to the head, exempt from the per-session cap', () => {
    // Same-session A holds the 3 best scores; guaranteedTop=3 keeps all three on top.
    const scored = [ev('A', 9), ev('A', 8), ev('A', 7), ev('B', 6), ev('C', 5)];
    const out = diversifyBySession(scored, 4, 2, 3);
    expect(out.map((s) => s.event._sessionId)).toEqual(['A', 'A', 'A', 'B']);
  });

  it('guaranteedTop >= topK disables diversification (pure score order)', () => {
    const scored = [ev('A', 9), ev('A', 8), ev('A', 7), ev('A', 6), ev('B', 5)];
    const out = diversifyBySession(scored, 4, 2, 4);
    expect(out.map((s) => s.event._sessionId)).toEqual(['A', 'A', 'A', 'A']);
  });

  it('guaranteedTop=0 leans fully on per-session diversity', () => {
    const scored = [ev('A', 9), ev('A', 8), ev('A', 7), ev('B', 6), ev('C', 5)];
    const out = diversifyBySession(scored, 3, 2, 0);
    // No locked head; per-session cap (2) still surfaces B at rank 3.
    expect(out.map((s) => s.event._sessionId)).toEqual(['A', 'A', 'B']);
  });
});

describe('summarizeMatchedTypes', () => {
  const ev = (type: string | undefined, score: number, sid?: string, viaSessionId = false) => ({
    score,
    rank: score,
    event: { eventType: type, ...(sid ? (viaSessionId ? { sessionId: sid } : { _sessionId: sid }) : {}) },
  });

  it('names a weaker type that the strongest one keeps out of the result list', () => {
    // Twelve alike-scored hits of one type fill any topK <= 12; the reboot type is only in the overview.
    const scored = [
      ...Array.from({ length: 12 }, (_, i) => ev('hybrid_login_pending', 0.352, `s${i}`)),
      ev('system_reboot_detected', 0.276, 'r1'), ev('system_reboot_detected', 0.276, 'r2'),
    ];
    expect(diversifyBySession(scored, 10).every((s) => s.event.eventType === 'hybrid_login_pending')).toBe(true);
    expect(summarizeMatchedTypes(scored).matchedTypes).toEqual([
      { eventType: 'hybrid_login_pending', bestScore: 0.352, hitsInScan: 12, sessionsInScan: 12 },
      { eventType: 'system_reboot_detected', bestScore: 0.276, hitsInScan: 2, sessionsInScan: 2 },
    ]);
  });

  it('ranks by best score even when the input is not sorted, and keeps the input order on ties', () => {
    const scored = [ev('b', 0.2, 'x'), ev('a', 0.5, 'x'), ev('c', 0.5, 'y'), ev('b', 0.9, 'z')];
    expect(summarizeMatchedTypes(scored).matchedTypes.map((t) => [t.eventType, t.bestScore])).toEqual([
      ['b', 0.9], ['a', 0.5], ['c', 0.5],
    ]);
  });

  it('counts hits per type and distinct sessions, from _sessionId or sessionId, and skips a missing session', () => {
    const scored = [ev('a', 0.4, 's1'), ev('a', 0.3, 's1'), ev('a', 0.3, 's2', true), ev('a', 0.2)];
    expect(summarizeMatchedTypes(scored).matchedTypes).toEqual([
      { eventType: 'a', bestScore: 0.4, hitsInScan: 4, sessionsInScan: 2 },
    ]);
  });

  it('files an event without a type under "unknown" and rounds the score to three decimals', () => {
    expect(summarizeMatchedTypes([ev(undefined, 0.12345, 's')]).matchedTypes)
      .toEqual([{ eventType: 'unknown', bestScore: 0.123, hitsInScan: 1, sessionsInScan: 1 }]);
  });

  it('keeps the strongest types up to the limit and counts the rest', () => {
    const scored = Array.from({ length: MAX_EVENT_TYPE_CANDIDATES + 3 }, (_, i) => ev(`t${i}`, 1 - i / 100, `s${i}`));
    const { matchedTypes, omitted } = summarizeMatchedTypes(scored);
    expect(matchedTypes).toHaveLength(MAX_EVENT_TYPE_CANDIDATES);
    expect(matchedTypes[0].eventType).toBe('t0');
    expect(matchedTypes.at(-1)?.eventType).toBe(`t${MAX_EVENT_TYPE_CANDIDATES - 1}`);
    expect(omitted).toBe(3);
    expect(summarizeMatchedTypes(scored.slice(0, MAX_EVENT_TYPE_CANDIDATES)).omitted).toBe(0);
  });

  it('returns nothing for no hits', () => {
    expect(summarizeMatchedTypes([])).toEqual({ matchedTypes: [], omitted: 0 });
  });
});

describe('extractErrorCodeNeedles', () => {
  it('extracts a 0x-prefixed HRESULT and strips the prefix, lowercased', () => {
    expect(extractErrorCodeNeedles('why did 0x87D1041C fail?')).toEqual(['87d1041c']);
  });

  it('extracts a bare HRESULT-shaped hex token (has an a-f letter)', () => {
    expect(extractErrorCodeNeedles('error 87D1041C during ESP')).toEqual(['87d1041c']);
  });

  it('does not double-count the same code written with the 0x prefix', () => {
    expect(extractErrorCodeNeedles('0x80070002')).toEqual(['80070002']);
  });

  it('ignores pure-decimal numbers (dates, counts, build numbers)', () => {
    expect(extractErrorCodeNeedles('20260531 sessions on build 12345678')).toEqual([]);
  });

  it('returns nothing for a plain natural-language query', () => {
    expect(extractErrorCodeNeedles('TPM not ready / BitLocker issues')).toEqual([]);
  });

  it('extracts multiple distinct codes, deduplicated', () => {
    expect(extractErrorCodeNeedles('0x87D1041C and 0x80070002 and 0x87d1041c').sort())
      .toEqual(['80070002', '87d1041c']);
  });
});

describe('scanLexical (error-code fallback scan)', () => {
  const docs: SearchDocument[] = [
    { id: 'ANALYZE-ENRL-001', text: 'Enrollment Failed. When paired with HRESULT 0x87D1041C the detection rule did not match.', metadata: { type: 'analyze-rule' } },
    { id: 'ANALYZE-DEV-001', text: 'TPM not ready. BitLocker cannot proceed until the TPM is provisioned.', metadata: { type: 'analyze-rule' } },
  ];

  it('finds the doc that names the code verbatim, scored 1.0, case-insensitively', () => {
    const hits = scanLexical(docs, ['87d1041c']);
    expect(hits.map((h) => h.id)).toEqual(['ANALYZE-ENRL-001']);
    expect(hits[0].score).toBe(1);
  });

  it('returns nothing when no needle is present', () => {
    expect(scanLexical(docs, ['deadbeef'])).toEqual([]);
  });

  it('returns nothing for an empty needle list', () => {
    expect(scanLexical(docs, [])).toEqual([]);
  });
});

describe('fetchEventsViaIndex concurrency', () => {
  it('walks up to 3 candidate types at once and still returns events in candidate order', async () => {
    let inFlight = 0;
    let peak = 0;
    // The first candidate is the slowest so a completion-order merge would misorder the result.
    const delays: Record<string, number> = { a: 30, b: 10, c: 5, d: 1 };
    const fetcher = async (path: string): Promise<Page> => {
      const type = new URL(`http://x${path}`).searchParams.get('eventType') ?? '';
      inFlight++;
      peak = Math.max(peak, inFlight);
      await new Promise((resolve) => setTimeout(resolve, delays[type] ?? 1));
      inFlight--;
      return { events: [{ sessionId: `s-${type}`, eventType: type }] };
    };

    const res = await fetchEventsViaIndex(['a', 'b', 'c', 'd'], BASE, undefined, { pageSize: 200, maxPagesPerType: 10, wallClockMs: 60_000 }, { fetchPage: fetcher });

    expect(peak).toBeGreaterThanOrEqual(2);
    expect(peak).toBeLessThanOrEqual(3);
    expect(res.truncated).toBe(false);
    expect(res.events.map((e) => e._sessionId)).toEqual(['s-a', 's-b', 's-c', 's-d']);
  });

  it('a single type walk is unaffected by the fan-out (concurrency capped at the candidate count)', async () => {
    let calls = 0;
    const fetcher = async (): Promise<Page> => { calls++; return { events: [{ sessionId: 's1' }] }; };
    const res = await fetchEventsViaIndex(['only'], BASE, undefined, { pageSize: 200, maxPagesPerType: 10, wallClockMs: 60_000 }, { fetchPage: fetcher, concurrency: 3 });
    expect(calls).toBe(1);
    expect(res.events).toHaveLength(1);
  });
});

