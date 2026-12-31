import { z } from 'zod';
import { apiFetch, buildQuery, enforceDelegatedTenant, followNextLink, getCallerSignal, pickGlobalOrTenantPath } from '../client.js';
import { logSearchZeroHit } from '../telemetry.js';
import { defineOp, type OperationRegistry } from './operation-tool.js';
import type { CatalogContext } from './catalog.js';
import type { SearchProvider, SearchResult } from '../search-provider.js';
import { READ_ONLY, MAX_RESULT_SIZE_CHARS, toolResultText, SessionIdSchema, TenantGuidSchema, boundedText, isBenignHealthDetectionReport, tenantIdDescription, boundedWindowInput, windowBounds } from './shared.js';
import { keyEventErrorCode } from '../session-key-events.js';
import { scriptNameField, scriptNamesOf, scriptRefOf } from '../script-names.js';
import type {
  EnrollmentEvent,
  GetSessionEventsResponse,
  QueryRawEventsResponse,
  SearchSessionsResponse,
} from '../generated/wire-types.generated.js';
import { ALL_EVENT_TYPES, withEventTypeNote } from '../resource-catalog.js';
import { EVENT_TYPE_DESCRIPTIONS } from '../event-type-descriptions.js';
import { scanLexical } from '../search-provider.js';
import { errorCodeSearchDocuments, lookupErrorCode } from '../error-code-catalog.js';

// ── Helpers ─────────────────────────────────────────────────────────────

type EventEntry = {
  eventType?: string; severity?: string; source?: string;
  message?: string; timestamp?: string; phase?: string | number;
  data?: Record<string, unknown>; _sessionId?: string;
  sessionId?: string; tenantId?: string;
  /** Display name of the script a script event is about; the stored event carries only its id. */
  scriptName?: string;
};

/**
 * All known event-type strings — used for index-based pre-filtering. Derived from
 * the single-source catalog (resource-catalog.ts), which is drift-tested against the
 * canonical C# `Constants.EventTypes`. Includes internal/TEMP types for full recall.
 */
const KNOWN_EVENT_TYPES = ALL_EVENT_TYPES;

/**
 * Rank known event types by how many query keywords they match (prefix-aware),
 * most-relevant first. With the full ~130-type catalog a broad keyword (e.g. "hello"
 * or "failed") matches many types; the caller caps to the top-N, so completing the
 * catalog never starves the index walk into the weak legacy fallback.
 */
export function extractEventTypeCandidates(keywords: string[]): string[] {
  return KNOWN_EVENT_TYPES_SPLIT
    .map(({ et, words }) => ({ et, hits: keywords.reduce((n, kw) => n + (prefixAwareMatchPreSplit(et, words, kw) ? 1 : 0), 0) }))
    .filter((c) => c.hits > 0)
    .sort((a, b) => b.hits - a.hits)
    .map((c) => c.et);
}

/**
 * Event types whose NAME signals a failure/anomaly. Used to reorder the candidate walk when
 * the query has problem intent: the per-type fan-out is sequential and budget-bounded, so a
 * high-volume benign type (e.g. app_install_started — every app logs "Installing") walked
 * first can consume the wall-clock budget before a rarer failure type (app_install_failed)
 * is ever fetched. Walking failures first guarantees they are scanned within budget — the
 * key signal often lives in a failure event's message, not its type name (e.g. "install
 * timeout" is an app_install_failed event whose message reads "Installation is timeout").
 */
// NB: only tokens that appear in real failure TYPE NAMES, and none that are a substring of a
// benign type name — e.g. "stall"/"stuck" are excluded because "stall" sits inside "in[stall]"
// (those are message-level concepts, not type names).
const FAILURE_TYPE_PATTERN = /fail|error|timeout|denied|crash|fault|abort|block|reject|unsupported/;

/**
 * Stable-partition candidate event types so failure-signal types come first, preserving the
 * relative order within each group. Applied before the per-type cap when the query signals a
 * problem, so failure types both survive the cap and are walked before benign high-volume types.
 */
export function prioritizeFailureTypes(types: string[]): string[] {
  const failures: string[] = [];
  const rest: string[] = [];
  for (const t of types) (FAILURE_TYPE_PATTERN.test(t) ? failures : rest).push(t);
  return [...failures, ...rest];
}

// ── Cross-session paginated fan-out ───────────────────────────────────────
//
// The cross-session search reads the paginated /api/raw/events endpoint, one
// nextLink chain per candidate event type, and merges client-side: the first page
// of every type, then on where a better hit can still be (fetchEventsViaIndex).
// Because each chain filters by a single event type and Azure-Tables
// continuation pages never overlap, the same event can never appear in two
// chains — only sessions recur across types, which we union into a Set.
// `truncated` is true whenever a page was left unread, never when every type drained.

/**
 * Page shape returned by /api/raw/events (cross-session, single event type). The rows are the
 * stored Azure-Table columns *verbatim* (RawEntityProjection): PascalCase keys, `Severity`/`Phase`
 * as ints, `DataJson` as a JSON string, `PartitionKey` = `{tenantId}_{sessionId}`. They are NOT the
 * enriched camelCase `EventEntry` shape — normalizeRawEvent() bridges that gap before scoring.
 */
type RawEventRow = Record<string, unknown>;
// Wire-bound page shape (Partial: test fakes pass minimal pages; the wire always sends events).
type RawEventsPage = Partial<Pick<QueryRawEventsResponse, 'events' | 'nextLink'>>;

/** Bounds the page walk so a single tool call can't run unbounded. */
interface FetchBudget {
  /** EventTypeIndex rows (≈ candidate sessions) scanned per /api/raw/events call. */
  pageSize: number;
  maxPagesPerType: number;
  wallClockMs: number;
  /** The time for the first page of every type, where it may take longer than reading on. */
  firstPagesMs?: number;
  /** The time for reading on in the types that can hold the strongest hit, where they may take longer than the others. */
  strongestMs?: number;
  /** Read on after the result list is settled: the caller wants the counts too. */
  exhaustive?: boolean;
}

/** Upper bound on distinct event types to fan out over (keeps the request count sane). */
export const MAX_EVENT_TYPE_CANDIDATES = 16;

/** Cosine threshold for accepting a semantically-matched event type as a walk candidate. */
const SEMANTIC_TYPE_MIN_SCORE = 0.3;

/**
 * Per-event score floor for an event whose TYPE was selected semantically. This is the fix
 * for the core defect: without it, the lexical per-event scorer returns null for any event
 * with zero literal keyword overlap, silently discarding the very events the semantic
 * type-selection just fetched (e.g. a `system_reboot_detected` event for the query "machine
 * restarted unexpectedly"). The floor lets such an event survive and rank, scaled by cosine
 * so a closer type ranks higher. `SEMANTIC_FLOOR_MIN` is deliberately above the Tier-1
 * default minScore (0.1) so a semantic-only hit is never dropped; a strong lexical match
 * (which can reach 1.0) still outranks it.
 */
const SEMANTIC_FLOOR_MIN = 0.15;
const SEMANTIC_FLOOR_SPAN = 0.35; // floor at cosine=1.0 ≈ MIN + SPAN; at cosine=0.3 == MIN.

/** Clamp a number into [0, 1]. */
function clamp01(x: number): number {
  return x < 0 ? 0 : x > 1 ? 1 : x;
}

/**
 * Hard cap on sessions scanned by the legacy fallback. The backend /search/sessions
 * endpoint bounds results via `pageSize` (the old `limit` param was removed in the
 * pagination rollout — passing it was a silent no-op that returned the full ~50-row
 * default page). We send pageSize AND slice client-side as defense, so the N+1
 * event-fetch fallback stays bounded and the recallNote ("5 most recent failed
 * sessions") stays honest.
 */
const LEGACY_FALLBACK_SESSION_CAP = 5;

/** "fast" depth inside one tenant. Every page counts against the caller's request quota, so pages are large. */
const FAST_TENANT_BUDGET: FetchBudget = { pageSize: 200, maxPagesPerType: 5, wallClockMs: 20_000 };

/**
 * "fast" depth across all tenants: the same 1,000 sessions per type at most, in smaller pages. The backend reads a
 * fixed number of sessions per second however many requests ask at once, so the only faster search is one that reads
 * less: a first page of every type costs half, and the rest of the time goes to the types that can still improve the list.
 * A busy backend takes seconds for a page; a type not looked at once is a worse answer than a late one. The pages of
 * one type come one after the other, about a second each: the strongest type needs more than the 8 s of the others to
 * reach its 1,000 sessions, and a rare hit (an error code, an app few devices have) can lie at the end of them.
 */
const FAST_PLATFORM_BUDGET: FetchBudget = {
  pageSize: 100, maxPagesPerType: 10, wallClockMs: 8_000, firstPagesMs: 20_000, strongestMs: 15_000,
};

/**
 * "deep" depth: wide multi-page recall, bounded by a generous wall-clock. Prefer waiting a
 * little longer for complete results over an early truncation — kept under the MCP client's
 * typical 60s tool-call timeout with headroom.
 */
const DEEP_BUDGET: FetchBudget = { pageSize: 200, maxPagesPerType: 30, wallClockMs: 50_000, exhaustive: true };

/**
 * `depth` presets for the unified query_events(mode="search") tool. "fast" stops once the result list is
 * settled; "deep" reads on (broad multi-page scan + a lower threshold so weakly-matching events still
 * surface). Each sets the budgets plus the default topK/minScore the caller falls back to when it doesn't
 * pass them explicitly.
 */
const DEPTH_PRESETS = {
  fast: { tenantBudget: FAST_TENANT_BUDGET, platformBudget: FAST_PLATFORM_BUDGET, defaultTopK: 10, defaultMinScore: 0.1 },
  deep: { tenantBudget: DEEP_BUDGET, platformBudget: DEEP_BUDGET, defaultTopK: 20, defaultMinScore: 0.05 },
} as const;

// ── Input bounds ────────────────────────────────────────────────────────
//
// One process serves every tenant, and every fetched event is scored against every query keyword,
// so the keyword count multiplies the work of a call. These bounds keep one request's cost a small
// multiple of its event volume; real queries stay far below them.

/** Longest `query` the three search tools accept. */
export const MAX_SEARCH_QUERY_CHARS = 1000;
/** Most caller-supplied `keywords` per query_events(mode="search") call. */
export const MAX_SEARCH_KEYWORDS = 20;
/** Longest caller-supplied keyword. */
export const MAX_SEARCH_KEYWORD_CHARS = 100;
/** Distinct keywords one search scores (caller keywords first, then the query's words); the rest is reported as dropped. */
export const MAX_SCORED_KEYWORDS = 32;
const KEYWORDS_DROPPED_NOTE =
  `Only the first ${MAX_SCORED_KEYWORDS} distinct keywords were scored (your keywords first, then words from the ` +
  'query); shorten the query to choose which ones count.';

/**
 * EventSeverity enum (C# `EnrollmentEvent.EventSeverity`) → name. The raw endpoint stores
 * Severity as the underlying Int32; the enriched endpoints emit the name string. We map back
 * to the name so scoreEvent's severity-intent logic (`sev === 'error'`/'warning'/'info'…) and
 * the displayed `severity` field behave identically on both paths.
 */
const EVENT_SEVERITY_NAMES: Record<number, string> = {
  [-1]: 'Trace', 0: 'Debug', 1: 'Info', 2: 'Warning', 3: 'Error', 4: 'Critical',
};

/** Normalize a raw Severity value (int, numeric string, or already a name) to its enum name. */
function rawSeverityToName(v: unknown): string | undefined {
  if (v == null) return undefined;
  if (typeof v === 'number') return EVENT_SEVERITY_NAMES[v] ?? String(v);
  if (typeof v === 'string') {
    if (v.trim() === '') return undefined;
    const n = Number(v);
    if (Number.isInteger(n) && String(n) === v.trim()) return EVENT_SEVERITY_NAMES[n] ?? v;
    return v; // already a name (e.g. "Error")
  }
  return undefined;
}

/** Parse a raw DataJson string into an object for keyword scoring; tolerate an already-parsed object. */
function parseRawData(v: unknown): Record<string, unknown> | undefined {
  if (v == null) return undefined;
  if (typeof v === 'object') return v as Record<string, unknown>;
  if (typeof v === 'string') {
    if (v === '') return undefined;
    try {
      const parsed = JSON.parse(v) as unknown;
      return parsed !== null && typeof parsed === 'object'
        ? (parsed as Record<string, unknown>)
        : { value: parsed };
    } catch {
      return { raw: v }; // malformed JSON still searchable as text
    }
  }
  return undefined;
}

/** Recover the sessionId from a `{tenantId}_{sessionId}` PartitionKey (GUIDs never contain `_`). */
function sessionIdFromPartitionKey(pk: unknown): string | undefined {
  if (typeof pk !== 'string') return undefined;
  const i = pk.indexOf('_');
  return i >= 0 ? pk.slice(i + 1) : undefined;
}

/** The tenant of the same key. */
function tenantIdFromPartitionKey(pk: unknown): string | undefined {
  return typeof pk === 'string' && pk.includes('_') ? pk.slice(0, pk.indexOf('_')) : undefined;
}

/** The event time a raw row's key begins with (yyyyMMddHHmmssfff_…, UTC) as an ISO instant. */
function timeFromRowKey(rowKey: unknown): string | undefined {
  const m = typeof rowKey === 'string' ? /^(\d{4})(\d\d)(\d\d)(\d\d)(\d\d)(\d\d)(\d{3})_/.exec(rowKey) : null;
  return m ? `${m[1]}-${m[2]}-${m[3]}T${m[4]}:${m[5]}:${m[6]}.${m[7]}Z` : undefined;
}

/**
 * Map a verbatim raw /api/raw/events row into the camelCase `EventEntry` the scorer and result
 * projection expect. THIS is the cross-session-regression fix: the walk was switched to the raw
 * endpoint (PascalCase, int Severity/Phase, string DataJson), but scoreEvent/_sessionId extraction
 * still read camelCase — so every fetched event scored 0 and yielded no session. Defensive: reads
 * PascalCase first, falls back to the camelCase key, so it is correct whichever shape a page carries
 * (the enriched single-session/legacy paths never flow through here, but the fallback keeps tests
 * and any future endpoint change honest).
 */
export function normalizeRawEvent(raw: RawEventRow): EventEntry {
  const sessionId =
    (raw.SessionId as string | undefined) ??
    (raw.sessionId as string | undefined) ??
    (raw._sessionId as string | undefined) ??
    sessionIdFromPartitionKey(raw.PartitionKey);
  return {
    eventType: (raw.EventType ?? raw.eventType) as string | undefined,
    message: (raw.Message ?? raw.message) as string | undefined,
    source: (raw.Source ?? raw.source) as string | undefined,
    severity: rawSeverityToName(raw.Severity ?? raw.severity),
    phase: (raw.Phase ?? raw.phase) as string | number | undefined,
    // When the event happened. The row's own Timestamp is the storage write time, minutes to hours later for a
    // device that was offline; it only stands in for a row that carries neither the column nor a dated key.
    timestamp: (raw.OccurredUtc ?? raw.timestamp ?? timeFromRowKey(raw.RowKey) ?? raw.Timestamp) as string | undefined,
    data: parseRawData(raw.DataJson ?? raw.data),
    sessionId,
    _sessionId: sessionId,
    tenantId: (raw.TenantId as string | undefined) ?? tenantIdFromPartitionKey(raw.PartitionKey),
  };
}

/** Injectable page fetcher — production hits the backend; tests pass a fake. */
type PageFetcher = (path: string) => Promise<RawEventsPage>;

const defaultPageFetcher: PageFetcher = (path) => apiFetch<RawEventsPage>(path);

/**
 * Pages read at the same time, each of another event type: one type's pages are a sequential nextLink chain, but the
 * types are independent index scans on the backend. More at once does not read faster (see FAST_PLATFORM_BUDGET).
 */
export const TYPE_WALK_CONCURRENCY = 3;

type RankedEvent = { rank: number; event: EventEntry };

/** Whether events of a type are close enough to the question to go before equally strong ones of another type. */
type IsRelatedType = (eventType: string | undefined) => boolean;

/**
 * Share of the best type score of the query from which a type counts as close to it. "machine restarted
 * unexpectedly" names a restart: system_reboot_detected (0.59) and mdm_policy_reboot_required (0.37) both match the
 * word in their type name and tie, but only the first records one. Measured over the labelled questions of
 * scripts/eval-event-search-hint.ts, chosen on the first two sets: at 0.75 the right types hold 42 % of the tied
 * places instead of 33 %, and the other three sets lose none; from 0.8 on they do.
 */
const RELATED_TYPE_SHARE = 0.75;

/** The types close to the question by their semantic score; every type where nothing was scored. */
export function relatedTypes(semanticTypeScores: ReadonlyMap<string, number>): IsRelatedType {
  const atLeast = Math.max(0, ...semanticTypeScores.values()) * RELATED_TYPE_SHARE;
  return (eventType) => (semanticTypeScores.get(eventType ?? '') ?? 0) >= atLeast;
}

/** How the search ranks events, which tells the walk where a better hit can still be. */
export interface WalkRanking {
  /** The highest rank an event of this type can reach (rankCeiling). */
  ceiling: (eventType: string) => number;
  /** Ranks a page's events, without those below minScore. */
  score: (events: EventEntry[]) => Promise<RankedEvent[]>;
  /** Which types go first among equal ranks (relatedTypes). */
  isRelated: IsRelatedType;
  minScore: number;
  topK: number;
}

const eventTime = (e: EventEntry): number => Date.parse(e.timestamp ?? '') || 0;

/**
 * The topK best hits read so far, at most RESULTS_PER_SESSION of a session. diversifyBySession locks the strongest
 * hits in whatever their session, so its list is full no later than this one: what cannot enter here cannot enter there.
 */
class BestHits {
  private best: RankedEvent[] = [];

  constructor(private readonly topK: number, private readonly minScore: number, private readonly isRelated: IsRelatedType) {}

  add(hits: RankedEvent[]): void {
    const perSession = new Map<string, number>();
    this.best = rankEvents([...this.best, ...hits], true, this.isRelated).filter(({ event }) => {
      const taken = perSession.get(sessionKey(event)) ?? 0;
      perSession.set(sessionKey(event), taken + 1);
      return taken < RESULTS_PER_SESSION;
    }).slice(0, this.topK);
  }

  /** Whether an event of this type, rank and time would still enter the list, in the order of rankEvents. */
  admits(eventType: string, rank: number, time: number): boolean {
    if (rank < this.minScore) return false;
    if (this.best.length < this.topK) return true;
    const last = this.best[this.best.length - 1];
    if (rank !== last.rank) return rank > last.rank;
    const related = this.isRelated(eventType);
    return related === this.isRelated(last.event.eventType) ? time > eventTime(last.event) : related;
  }
}

/** One event type's nextLink chain. */
interface TypeWalk {
  eventType: string;
  ceiling: number;
  events: EventEntry[];
  pages: number;
  /** The next page to read; undefined once the type is drained or a page failed. */
  next: string | undefined;
  reading: boolean;
  /**
   * About the newest time an unread event of the type can have: the oldest event of the last page, because the pages
   * run from the newest session back.
   */
  newestUnread: number;
}

/**
 * Reads /api/raw/events for the candidate event types: the first page of each, in candidate order, and page by page
 * the type that can still hold the strongest hit, the least-read one among equals; one such type begins at once, the
 * others after the first pages. It stops when no unread event can
 * enter the result list any more (`settled`; an exhaustive budget reads on), or at the budget, which may give the
 * strongest types more time than the others. Candidates beyond MAX_EVENT_TYPE_CANDIDATES are never read, only
 * considered for `settled`.
 *
 * Returns the events (each tagged with `_sessionId`) in candidate order whatever finished first, whether a page was
 * left unread (`truncated`), and whether at least one page was fetched (`anySucceeded` — drives the legacy-fallback
 * decision). A page error keeps everything read so far and ends that type only — it must NOT collapse the whole
 * search back to the narrow legacy path once real pages have been returned.
 */
export async function fetchEventsViaIndex(
  candidates: string[],
  basePath: string,
  tenantId: string | undefined,
  budget: FetchBudget,
  { fetchPage = defaultPageFetcher, now = Date.now, concurrency = TYPE_WALK_CONCURRENCY, window = {}, ranking }: {
    fetchPage?: PageFetcher;
    now?: () => number;
    concurrency?: number;
    window?: { from?: string; to?: string };
    ranking?: WalkRanking;
  } = {},
): Promise<{ events: EventEntry[]; truncated: boolean; settled: boolean; anySucceeded: boolean }> {
  const start = now();
  const best = ranking && !budget.exhaustive ? new BestHits(ranking.topK, ranking.minScore, ranking.isRelated) : undefined;
  const walks = candidates.map((eventType, at): TypeWalk => ({
    eventType,
    ceiling: ranking?.ceiling(eventType) ?? 0,
    events: [],
    pages: 0,
    // First page from params; subsequent pages follow the backend's nextLink
    // verbatim (followNextLink enforces path-equality against basePath).
    next: at >= MAX_EVENT_TYPE_CANDIDATES ? undefined : followNextLink(
      basePath,
      { eventType, tenantId, startedAfter: window.from, startedBefore: window.to, pageSize: budget.pageSize },
      undefined),
    reading: false,
    newestUnread: Infinity,
  }));
  const dropped = walks.slice(MAX_EVENT_TYPE_CANDIDATES);
  let failed = false;

  const canImprove = (walk: TypeWalk): boolean => !best || best.admits(walk.eventType, walk.ceiling, walk.newestUnread);
  const highest = Math.max(...walks.slice(0, MAX_EVENT_TYPE_CANDIDATES).map((walk) => walk.ceiling));
  const timeToReadOn = (walk: TypeWalk): number =>
    (walk.ceiling === highest ? budget.strongestMs : undefined) ?? budget.wallClockMs;
  const pickNext = (): TypeWalk | undefined => {
    const elapsed = now() - start;
    const idle = walks.filter((walk) => walk.next !== undefined && !walk.reading);
    const first = elapsed <= (budget.firstPagesMs ?? budget.wallClockMs) ? idle.find((walk) => walk.pages === 0) : undefined;
    const onward = idle
      .filter((walk) => elapsed <= timeToReadOn(walk) && walk.pages < budget.maxPagesPerType && canImprove(walk))
      .sort((a, b) => b.ceiling - a.ceiling || a.pages - b.pages)[0];
    if (!first || !onward) return first ?? onward;
    // The strongest type goes first and reads on beside the first pages of the others: its pages come one after the
    // other, so begun only after them it would not get far enough back for a rare hit, such as an error code.
    const besideFirstPages = walks.every((walk) => !walk.reading || walk.pages === 0);
    return besideFirstPages && onward.ceiling === highest ? onward : first;
  };

  const readPage = async (walk: TypeWalk, path: string): Promise<void> => {
    let page: RawEventsPage;
    try {
      page = await fetchPage(path);
    } catch {
      failed = true;
      walk.next = undefined;
      return;
    }
    // Bridge the raw PascalCase rows → enriched camelCase EventEntry the scorer expects.
    const events = (page.events ?? []).map(normalizeRawEvent);
    for (const event of events) {
      walk.events.push(event);
      walk.newestUnread = Math.min(walk.newestUnread, eventTime(event) || Infinity);
    }
    walk.pages++;
    walk.next = page.nextLink ? followNextLink(basePath, {}, page.nextLink) : undefined;
    if (ranking && best) best.add(await ranking.score(events));
  };

  const running = new Set<Promise<void>>();
  for (;;) {
    while (running.size < concurrency) {
      const walk = pickNext();
      if (walk?.next === undefined) break;
      walk.reading = true;
      const reading = readPage(walk, walk.next).finally(() => {
        walk.reading = false;
        running.delete(reading);
      });
      running.add(reading);
    }
    // Nothing worth reading may still become so with a page under way: its type goes on from there.
    if (running.size === 0) break;
    await Promise.race(running);
  }

  const unread = walks.filter((walk) => walk.next !== undefined);
  const truncated = failed || unread.length > 0 || dropped.length > 0;
  return {
    events: walks.flatMap((walk) => walk.events),
    truncated,
    settled: truncated && !failed && !unread.some((walk) => walk.pages === 0 || canImprove(walk)) && !dropped.some(canImprove),
    anySucceeded: walks.some((walk) => walk.pages > 0),
  };
}

/**
 * Honest recall annotation for the response envelope. `truncated` + a plain
 * `recallNote` let the model react (narrow the query) instead of trusting a
 * silently-capped result.
 */
export function recallSummary(
  searchMethod: string, truncated: boolean, entityRecallHint?: string, settled = false,
): { truncated: boolean; recallNote?: string } {
  if (searchMethod === 'legacy-failed-sessions') {
    return {
      truncated: true,
      recallNote:
        'No query keyword mapped to a known event type, so the search fell back to scanning only the ' +
        '5 most recent failed sessions. Recall is NOT complete — pass a sessionId, or use keywords that ' +
        'map to an event type (see the event_types catalog), for broader coverage.',
    };
  }
  if (settled) {
    return {
      truncated: true,
      recallNote:
        'The results are final: no unread event can rank above them, so reading stopped there. eventsMatched and ' +
        'matchedTypes count only what was read; to count or list every match use depth="deep" or find_sessions(by="event").',
    };
  }
  if (truncated) {
    return {
      truncated: true,
      recallNote:
        'The scan stopped at its page/time budget before draining every matching session, so results are ' +
        'incomplete. Narrow it (sessionId, eventType, a shorter window or tighter keywords), or use ' +
        'find_sessions(by="event") / query_events(mode="timeline") for exhaustive per-type recall.' +
        (entityRecallHint ? ` ${entityRecallHint}` : ''),
    };
  }
  return { truncated: false };
}

/**
 * What the recall hint weighs besides the query's words. `semanticTypeScores`, `nameTypeScores` and `semanticRan`
 * come from selectEventTypeCandidates; `isGeneric` is genericWordTest over the server's own corpora.
 */
export interface EntityEvidence {
  semanticTypeScores: Map<string, number>;
  /** The query against each type's name alone; without it, semanticTypeScores confirm a named type. */
  nameTypeScores?: Map<string, number>;
  semanticRan: boolean;
  isGeneric: (keyword: string) => boolean;
}

/**
 * Least semantic score (the query against the type, from the search's own type index) for the recall hint to name
 * a type a rare query word selected. Chosen by measurement (scripts/eval-event-search-hint.ts): the rarity of a word
 * among the type NAMES alone also selects coincidences ("lid" inside cert_validation, "model" sharing the prefix of
 * agent_unrestricted_mode_changed); this score sends them away and keeps the types the question is about.
 */
export const ENTITY_CONFIRM_SCORE = 0.4;

/**
 * A word in at least this share of the rule texts or of the documentation chunks is everyday product language, not
 * a named entity: "device" is in about half of both and in exactly three type names, so on rarity alone every
 * question with "device" was pointed at device_location, device_registration_event and device_blocked. Chosen by
 * measurement (scripts/eval-event-search-hint.ts).
 */
export const GENERIC_WORD_SHARE = 0.2;

/**
 * True for a keyword in at least GENERIC_WORD_SHARE of the documents of any of the corpora, which are the server's
 * own texts (the rules knowledge base, the documentation). A corpus without a literal scan or without documents has
 * no say. Answers are kept per returned function: build one per search.
 */
export function genericWordTest(corpora: Array<SearchProvider | undefined>): (keyword: string) => boolean {
  const usable = corpora.filter((c): c is SearchProvider & Required<Pick<SearchProvider, 'lexicalMatch'>> =>
    c !== undefined && c.size > 0 && typeof c.lexicalMatch === 'function');
  const known = new Map<string, boolean>();
  return (keyword) => {
    let generic = known.get(keyword);
    if (generic === undefined) {
      generic = usable.some((c) => c.lexicalMatch([keyword]).length / c.size >= GENERIC_WORD_SHARE);
      known.set(keyword, generic);
    }
    return generic;
  };
}

/** Per query keyword, the event types it selects (extractEventTypeCandidates). */
function typesByKeyword(keywords: string[]): Map<string, Set<string>> {
  return new Map(keywords.map((kw) => [kw, new Set(extractEventTypeCandidates([kw]))] as const));
}

/**
 * The event types the query names. A type a rare, non-problem keyword selects counts only when (1) not every query
 * word that selects it is everyday product language (evidence.isGeneric), and (2) the semantic ranking ran and
 * scored the type's name at least ENTITY_CONFIRM_SCORE, unless a query word is the type's own name. Without a
 * semantic ranking (keyword-only backend, embedding failure) (2) has nothing to go on and is skipped. Best name
 * score first, then the rarest selecting word. The name alone confirms: a type's sentence matches far more
 * questions than its name, and confirming by it named wrong types in the hint.
 */
function confirmedEntityTypes(
  keywords: string[],
  specificity: Map<string, number>,
  evidence: EntityEvidence,
  typesOf: Map<string, Set<string>> = typesByKeyword(keywords),
): string[] {
  const rarest = new Map<string, number>();
  for (const kw of keywords) {
    const s = specificity.get(kw) ?? Infinity;
    if (isProblemIntentKeyword(kw) || s > RARE_THRESHOLD) continue;
    for (const type of typesOf.get(kw) ?? []) rarest.set(type, Math.min(rarest.get(type) ?? Infinity, s));
  }
  const scores = evidence.nameTypeScores ?? evidence.semanticTypeScores;
  const score = (type: string): number => scores.get(type) ?? 0;
  return [...rarest.keys()]
    .filter((type) => {
      const selecting = keywords.filter((kw) => typesOf.get(kw)?.has(type));
      if (selecting.every(evidence.isGeneric)) return false;
      if (selecting.includes(type) || !evidence.semanticRan) return true;
      return score(type) >= ENTITY_CONFIRM_SCORE;
    })
    .sort((a, b) => score(b) - score(a) || (rarest.get(a) ?? Infinity) - (rarest.get(b) ?? Infinity));
}

/**
 * Build a recallNote suffix that names the SPECIFIC event type(s) behind a rare named-entity keyword, so a truncated
 * entity query (e.g. "BitLocker…") points straight at find_sessions(by="event", eventType="bitlocker_status") for
 * exhaustive recall.
 *
 * Names the first three confirmedEntityTypes: a word that selects three types can no longer fill every slot ahead of
 * the type the question names.
 *
 * Silence is the cheaper mistake: the walk visits the types a rare word that is not everyday product language
 * selects first anyway (orderByRelevance), while a wrong type sends the caller on an exhaustive scan of a type that
 * cannot hold the answer.
 */
export function entityRecallHint(keywords: string[], specificity: Map<string, number>, evidence: EntityEvidence): string | undefined {
  const types = confirmedEntityTypes(keywords, specificity, evidence).slice(0, 3);
  if (types.length === 0) return undefined;
  return `For the named entity, scan its exact type(s) exhaustively: ` +
    `find_sessions(by="event", eventType="${types.join('" / "')}").`;
}

/** A query word that selects at most this many event types counts as specific in the walk order (orderByRelevance). */
const SPECIFIC_WORD_MAX_TYPES = 9;
/** Walk-order bump over the semantic score for a type a specific word selects that is not everyday product language. */
const SPECIFIC_WORD_BUMP = 0.1;
/** Walk-order bump for a type that only other query words select. */
const OTHER_WORD_BUMP = 0.05;
/** Additional walk-order bump for a failure type (FAILURE_TYPE_PATTERN) on a problem query. */
const FAILURE_TYPE_BUMP = 0.05;

/**
 * Order the candidate types of the cross-session walk, which stops at its page and time budget, so that the types the
 * question is about are fetched first:
 *   1. the confirmed entity types (confirmedEntityTypes);
 *   2. the other types a rare (RARE_THRESHOLD), non-problem word selects that is not everyday product language;
 *   3. for a query that names an error code, the types that carry one (ERROR_CODE_EVENT_TYPES);
 *   4. every other type by relevance: its semantic score, plus the bump of the best query word that selects it
 *      (SPECIFIC_WORD_BUMP or OTHER_WORD_BUMP), plus FAILURE_TYPE_BUMP for a failure type on a problem query.
 * Ties keep the orderBySelectivity order. Ranking by the rarity of a word among the type names alone walked the
 * types of an everyday word first ("device restarted unexpectedly" walked device_blocked, device_location and
 * device_registration_event before system_reboot_detected); ranking by the semantic score alone would walk a
 * question about agent_shutdown, which the type index scores low, behind sixteen ESP types (the second group keeps
 * it first).
 * Chosen by measurement over labelled questions (scripts/eval-event-search-hint.ts); returns the given types, reordered.
 */
export function orderByRelevance(types: string[], keywords: string[], specificity: Map<string, number>, evidence: EntityEvidence): string[] {
  const typesOf = typesByKeyword(keywords);
  const problem = queryHasProblemIntent(keywords);
  const relevance = (type: string): number => {
    let bump = 0;
    for (const kw of keywords) {
      if (!typesOf.get(kw)?.has(type)) continue;
      const specific = !evidence.isGeneric(kw) && (specificity.get(kw) ?? Infinity) <= SPECIFIC_WORD_MAX_TYPES;
      bump = Math.max(bump, specific ? SPECIFIC_WORD_BUMP : OTHER_WORD_BUMP);
    }
    if (problem && FAILURE_TYPE_PATTERN.test(type)) bump += FAILURE_TYPE_BUMP;
    return (evidence.semanticTypeScores.get(type) ?? 0) + bump;
  };
  const byRelevance = orderBySelectivity(types, keywords, specificity)
    .map((type, at) => ({ type, at, relevance: relevance(type) }))
    .sort((a, b) => b.relevance - a.relevance || a.at - b.at)
    .map(({ type }) => type);
  const rareWordTypes = new Set(keywords
    .filter((kw) => (specificity.get(kw) ?? Infinity) <= RARE_THRESHOLD && (typesOf.get(kw)?.size ?? 0) > 0
      && !isProblemIntentKeyword(kw) && !evidence.isGeneric(kw))
    .flatMap((kw) => [...(typesOf.get(kw) ?? [])]));
  const given = new Set(types);
  const namesCode = keywords.some((kw) => errorCodeOf(kw) !== undefined);
  return [...new Set([
    ...confirmedEntityTypes(keywords, specificity, evidence, typesOf).filter((type) => given.has(type)),
    ...byRelevance.filter((type) => rareWordTypes.has(type)),
    ...(namesCode ? byRelevance.filter((type) => ERROR_CODE_EVENT_TYPES.has(type)) : []),
    ...byRelevance,
  ])];
}

/**
 * Result of event-type candidate selection: the ordered candidate list for the index walk,
 * plus the per-type semantic cosine scores (eventType → score) so the per-event scorer can
 * apply a semantic floor. `semanticTypeScores` is empty when no vector index is available,
 * and also when the ranking ran but no type reached SEMANTIC_TYPE_MIN_SCORE: `semanticRan`
 * tells the two apart. `nameTypeScores` is the same ranking over each type's name alone
 * (its primary text), which confirms a type the question names (confirmedEntityTypes).
 */
export type EventTypeCandidates = {
  candidates: string[];
  semanticTypeScores: Map<string, number>;
  nameTypeScores: Map<string, number>;
  semanticRan: boolean;
};

/** The best SEMANTIC_TYPE_MIN_SCORE-passing types by one score of the hits, at most MAX_EVENT_TYPE_CANDIDATES. */
function topTypes(hits: SearchResult[], scoreOf: (hit: SearchResult) => number): Map<string, number> {
  const top = new Map<string, number>();
  const ranked = hits.map((h) => ({ et: (h.metadata as { eventType?: string }).eventType, score: scoreOf(h) }))
    .filter((h) => h.score >= SEMANTIC_TYPE_MIN_SCORE)
    .sort((a, b) => b.score - a.score)
    .slice(0, MAX_EVENT_TYPE_CANDIDATES);
  for (const { et, score } of ranked) {
    // Keep the best cosine if a type were ever returned twice.
    if (typeof et === 'string' && score > (top.get(et) ?? 0)) top.set(et, score);
  }
  return top;
}

/**
 * Pick event-type candidates for the cross-session index walk by BLENDING lexical and
 * semantic signals: keyword/prefix matches first (high precision), then the semantically
 * closest types from the vector-indexed catalog (recall for queries whose words don't
 * appear in any type name, e.g. "app stuck downloading" → download_progress). Degrades to
 * keyword-only when no semantic index is available (fuse backend / not yet indexed / error).
 *
 * The semantic path is gated on `semanticCapable`, not mere index presence: the
 * SEMANTIC_TYPE_MIN_SCORE threshold and the downstream per-event floor are calibrated
 * for embedding cosines — a fuse index would feed inverted fuzzy-match scores through
 * them as fake cosines, selecting arbitrary candidates.
 *
 * The returned `semanticTypeScores` map carries each semantically-selected type's cosine
 * score downstream so scoreEvent() can floor (not discard) those events — without it the
 * semantic selection would be silently neutralized by the lexical per-event gate.
 */
export async function selectEventTypeCandidates(
  query: string,
  keywords: string[],
  eventTypeIndex?: SearchProvider,
): Promise<EventTypeCandidates> {
  const keywordCandidates = [...new Set([
    ...extractEventTypeCandidates(keywords),
    ...(keywords.some((kw) => errorCodeOf(kw) !== undefined) ? ERROR_CODE_EVENT_TYPES : []),
  ])];
  const none = { candidates: keywordCandidates, semanticTypeScores: new Map<string, number>(), nameTypeScores: new Map<string, number>(), semanticRan: false };
  if (!eventTypeIndex || !eventTypeIndex.semanticCapable || eventTypeIndex.size === 0) return none;

  let hits: SearchResult[];
  try {
    // Every passing type, not the top N: the name ranking can hold a type the ranking by best vector pushed out.
    // A score is never below its primaryScore, so the threshold on it keeps every type either ranking needs.
    hits = await eventTypeIndex.search(query, { topK: eventTypeIndex.size, minScore: SEMANTIC_TYPE_MIN_SCORE });
  } catch {
    return none; // embedding failure must never break search
  }
  const semanticTypeScores = topTypes(hits, (h) => h.score);
  const nameTypeScores = topTypes(hits, (h) => h.primaryScore ?? h.score);
  // Keyword (precise) first, then semantic-only additions (recall). Caller caps to top-N.
  return { candidates: [...new Set([...keywordCandidates, ...semanticTypeScores.keys()])], semanticTypeScores, nameTypeScores, semanticRan: true };
}

/** What a search is limited to besides its words: one event type, and a window on the event time. */
interface EventScope { eventType?: string; from?: string; to?: string }

/** The scope as a test, for the reads the backend does not filter (one session's events). */
function inScope({ eventType, from, to }: EventScope): (e: { eventType?: string; timestamp?: string }) => boolean {
  const [start, end] = [from === undefined ? -Infinity : Date.parse(from), to === undefined ? Infinity : Date.parse(to)];
  const windowed = from !== undefined || to !== undefined;
  return (e) => {
    if (eventType !== undefined && e.eventType !== eventType) return false;
    const at = windowed ? Date.parse(e.timestamp ?? '') : 0;
    return !windowed || (at >= start && at <= end);
  };
}

const GLOBAL_RAW_EVENTS_PATH = '/api/global/raw/events';

/** Fetch events for a single session, or across sessions via the paginated index walk. */
async function fetchSessionEvents(
  sessionId: string | undefined,
  tenantId: string | undefined,
  queryKeywords: string[] | undefined,
  { preset, topK, minScore }: { preset: (typeof DEPTH_PRESETS)[keyof typeof DEPTH_PRESETS]; topK: number; minScore: number },
  query = '',
  eventTypeIndex?: SearchProvider,
  keywordSpecificity: Map<string, number> = new Map(),
  isGeneric: (keyword: string) => boolean = () => false,
  only: EventScope = {},
): Promise<{
  events: EventEntry[]; sessionIds: string[]; searchMethod: string; truncated: boolean; settled?: boolean;
  semanticTypeScores: Map<string, number>; nameTypeScores: Map<string, number>; semanticRan: boolean;
}> {
  const noSemanticScores = new Map<string, number>();

  // Single-session: direct fetch. The backend returns the full (unpaginated)
  // event list for one session, so this path is complete — never truncated.
  // No event-type pre-selection runs here, so ranking stays pure-keyword.
  if (sessionId) {
    const q = buildQuery({ tenantId } as Record<string, string | undefined>);
    const data = await apiFetch<GetSessionEventsResponse>(`/api/sessions/${sessionId}/events${q}`);
    return { events: (data?.events ?? []).filter(inScope(only)), sessionIds: [sessionId], searchMethod: 'direct-session', truncated: false, semanticTypeScores: noSemanticScores, nameTypeScores: noSemanticScores, semanticRan: false };
  }

  // Multi-session: paginated index walk per candidate event type.
  if (queryKeywords && queryKeywords.length > 0) {
    const { candidates: ranked, semanticTypeScores, nameTypeScores, semanticRan } = only.eventType === undefined
      ? await selectEventTypeCandidates(query, queryKeywords, eventTypeIndex)
      // The caller named the type: nothing to choose, and each of its events belongs to the answer (the full
      // semantic score keeps one without a query word, ranked behind those with one).
      : { candidates: [only.eventType], semanticTypeScores: new Map([[only.eventType, 1]]), nameTypeScores: noSemanticScores, semanticRan: false };
    if (ranked.length > 0) {
      // Walk the types the question names first, so the specific type the user named (bitlocker_status,
      // agent_shutdown) is fetched before a high-volume generic type (enrollment_failed) drains the budget.
      const ordered = orderByRelevance(ranked, queryKeywords, keywordSpecificity, { semanticTypeScores, nameTypeScores, semanticRan, isGeneric });
      const basePath = pickGlobalOrTenantPath(GLOBAL_RAW_EVENTS_PATH, '/api/raw/events', tenantId);
      const budget = basePath === GLOBAL_RAW_EVENTS_PATH && !tenantId ? preset.platformBudget : preset.tenantBudget;
      const boostFailures = queryHasProblemIntent(queryKeywords);
      const matcher = compileConcepts(queryKeywords);
      // (Legacy is reserved for the genuine "no keyword maps to any event type" case below.)
      const { events, truncated, settled, anySucceeded } = await fetchEventsViaIndex(ordered, basePath, tenantId, budget, {
        window: only,
        ranking: {
          ceiling: (type) => rankCeiling(type, queryKeywords, boostFailures, semanticTypeScores, keywordSpecificity, matcher, isGeneric),
          score: (page) => scoreEvents(page, queryKeywords, boostFailures, semanticTypeScores, keywordSpecificity, minScore, isGeneric),
          isRelated: relatedTypes(semanticTypeScores),
          minScore,
          topK,
        },
      });
      if (anySucceeded) {
        // No event appears in more than one single-type walk, so the only
        // overlap across walks is sessions — union them.
        const sessionIds = [...new Set(events.map((e) => e._sessionId).filter(Boolean) as string[])];
        return { events, sessionIds, searchMethod: 'index-paginated', truncated, settled, semanticTypeScores, nameTypeScores, semanticRan };
      }
      // Every type errored before returning a page → fall through to legacy.
    }
  }

  // Fallback: scan the most recent failed sessions (legacy N+1 path). Only reached
  // when no event-type candidates exist or the index path produced nothing —
  // recallSummary() flags this as incomplete.
  const searchParams: Record<string, string | number | undefined> = { status: 'Failed', pageSize: LEGACY_FALLBACK_SESSION_CAP };
  if (tenantId) searchParams.tenantId = tenantId;
  const searchQ = buildQuery(searchParams);
  const searchBase = pickGlobalOrTenantPath('/api/global/search/sessions', '/api/search/sessions', tenantId);
  const sessions = await apiFetch<SearchSessionsResponse>(`${searchBase}${searchQ}`);
  // The backend ignores `limit`, so cap client-side to keep the N+1 fan-out bounded
  // and the recallNote honest.
  const ids = (sessions?.sessions ?? [])
    .map((s) => s.sessionId)
    .filter(Boolean)
    .slice(0, LEGACY_FALLBACK_SESSION_CAP) as string[];
  const q = buildQuery({ tenantId } as Record<string, string | undefined>);
  const allEvents = await Promise.all(
    ids.map(async (sid) => {
      try {
        const d = await apiFetch<GetSessionEventsResponse>(`/api/sessions/${sid}/events${q}`);
        return (d?.events ?? []).filter(inScope(only)).map((e) => ({ ...e, _sessionId: sid }));
      } catch { return [] as EventEntry[]; }
    }),
  );
  return { events: allEvents.flat(), sessionIds: ids, searchMethod: 'legacy-failed-sessions', truncated: true, semanticTypeScores: noSemanticScores, nameTypeScores: noSemanticScores, semanticRan: false };
}

const KEYWORD_STOP_WORDS = new Set([
  'the', 'a', 'an', 'is', 'are', 'was', 'were', 'be', 'been', 'being',
  'have', 'has', 'had', 'do', 'does', 'did', 'will', 'would', 'could',
  'should', 'may', 'might', 'can', 'shall', 'to', 'of', 'in', 'for',
  'on', 'with', 'at', 'by', 'from', 'as', 'into', 'through', 'during',
  'before', 'after', 'above', 'below', 'between', 'out', 'off', 'over',
  'under', 'again', 'further', 'then', 'once', 'and', 'but', 'or', 'nor',
  'not', 'so', 'yet', 'both', 'either', 'neither', 'each', 'every', 'all',
  'any', 'few', 'more', 'most', 'other', 'some', 'such', 'no', 'only',
  'own', 'same', 'than', 'too', 'very', 'just', 'about', 'also', 'it',
  'its', 'this', 'that', 'these', 'those', 'what', 'which', 'who', 'whom',
  'how', 'when', 'where', 'why', 'find', 'search', 'show', 'get', 'events',
  'event', 'check', 'look', 'see',
]);

/** Short domain-specific terms that bypass the length filter. */
const DOMAIN_SHORT_KEYWORDS = new Set(['do', 'os', 'ad', 'ip', 'id']);

/** Multi-word domain phrases mapped to their technical search terms. */
const DOMAIN_SYNONYMS: [RegExp, string][] = [
  [/\bdelivery\s+optimization\b/gi, 'do_telemetry'],
  [/\bactive\s+directory\b/gi, 'aad'],
  [/\benrollment\s+status\s+page\b/gi, 'esp'],
  [/\bwindows\s+installer\b/gi, 'msi'],
  [/\bintune\s+management\s+extension\b/gi, 'ime'],
];

/** Expand domain synonyms in the query before keyword extraction. */
function expandSynonyms(query: string): string {
  let expanded = query;
  for (const [pattern, replacement] of DOMAIN_SYNONYMS) {
    expanded = expanded.replace(pattern, `${replacement} $&`);
  }
  return expanded;
}

/** Extract meaningful keywords from a natural language query. */
function extractKeywords(query: string): string[] {
  return expandSynonyms(query)
    .toLowerCase()
    .replace(/[^\w\s-]/g, ' ')
    .split(/\s+/)
    .filter((w) => (w.length > 2 || DOMAIN_SHORT_KEYWORDS.has(w)) && (DOMAIN_SHORT_KEYWORDS.has(w) || !KEYWORD_STOP_WORDS.has(w)));
}

/**
 * Resolve the final keyword set: caller-supplied `keywords` are ADDITIVE to
 * auto-extraction, never a replacement — the schema promises "additional", and
 * replacing silently discarded all query-derived recall. Caller keywords are
 * also lowercased because every downstream matcher (candidate selection,
 * scoreEvent, specificity) compares against lowercased text — an uppercase
 * keyword like "BitLocker" matched nothing and produced a silent empty result.
 */
export function resolveQueryKeywords(query: string, callerKeywords?: string[]): string[] {
  const supplied = (callerKeywords ?? [])
    .map((k) => k.trim().toLowerCase())
    .filter((k) => k.length > 0);
  return [...new Set([...supplied, ...extractKeywords(query)])];
}

// ── Error-code fallback ─────────────────────────────────────────────────

/** Error codes one query contributes to the literal fallback. */
export const MAX_ERROR_CODE_NEEDLES = 10;

/**
 * Pull opaque error-code tokens (HRESULT / Win32 / NTSTATUS hex) out of a query. These embed
 * poorly — to a sentence-transformer "0x87D1041C" is near-random noise — so a semantic search can
 * rank a rule that names the code verbatim below the default minScore (0.3) and drop it (observed:
 * the TPM rule scored 0.259 for an error-code query). The returned needles are the lowercased hex
 * cores with any `0x` prefix stripped, so a single case-insensitive substring scan matches whether
 * the query or the indexed doc wrote the prefix (query "87D1041C" still finds doc "0x87D1041C").
 *
 * Bare (un-prefixed) hex must contain at least one a-f letter and be 6-8 chars, so plain decimal
 * numbers — dates, counts, build numbers — never trigger the fallback. `0x`-prefixed tokens are
 * always codes, so those accept 4-8 digits (covers short Win32 HRESULTs like 0x801c03ed).
 *
 * At most MAX_ERROR_CODE_NEEDLES distinct codes, `0x`-prefixed ones first: every needle is scanned
 * against every document of the corpus.
 */
export function extractErrorCodeNeedles(query: string): string[] {
  const needles = new Set<string>();
  // 0x-prefixed hex (0x80070002, 0x87D1041C). The `x` is not in [0-9a-f], so the bare-hex pass
  // below can never re-match the same digits — no double counting.
  for (const m of query.matchAll(/\b0x([0-9a-f]{4,8})\b/gi)) {
    if (needles.size >= MAX_ERROR_CODE_NEEDLES) return [...needles];
    needles.add(m[1].toLowerCase());
  }
  // Bare HRESULT-shaped hex: 6-8 chars with at least one a-f letter (87D1041C) — the letter
  // requirement excludes pure decimals that aren't error codes.
  for (const m of query.matchAll(/\b([0-9a-f]{6,8})\b/gi)) {
    if (needles.size >= MAX_ERROR_CODE_NEEDLES) break;
    if (/[a-f]/i.test(m[1])) needles.add(m[1].toLowerCase());
  }
  return [...needles];
}

/**
 * The event types whose payload or message carries an error code, as the agent writes them. A code selects no type by
 * its letters and embeds as noise, so a search that names one walks these.
 */
const ERROR_CODE_EVENT_TYPES: ReadonlySet<string> = new Set([
  'app_install_failed', 'script_failed', 'enrollment_failed', 'esp_failure', 'esp_provisioning_status',
  'esp_appx_failure_analysis', 'windows_update_failed', 'office_install_failed', 'hello_provisioning_failed',
  'ime_token_failure', 'modern_deployment_error',
]);

export interface ErrorCodeTerm {
  /** 0x and eight digits. */
  code: string;
  /** Finds the code in a lowercased event text, in every spelling events carry. */
  pattern: RegExp;
}

/**
 * The error code a search keyword is, or undefined: hex with 0x, eight hex digits that begin as failure codes do (the
 * short ids of sessions, scripts and apps are eight hex digits too), or an HRESULT as its signed or unsigned decimal. Events write the same code in any of these ("0x80248007" is -2145091577 in an IME
 * report), and codes of one family share their first digits, so a code matches as a whole in each spelling and never
 * by the word-prefix rule.
 */
export function errorCodeOf(keyword: string): ErrorCodeTerm | undefined {
  const m = /^(?:0x([0-9a-f]{3,8})|(?=80|81|87d|c00|caa)([0-9a-f]{8})|(-\d{8,10}|\d{10}))$/.exec(keyword);
  if (!m) return undefined;
  const value = m[3] === undefined ? parseInt(m[1] ?? m[2], 16) : Number(m[3]);
  if (value < -0x8000_0000 || value > 0xffff_ffff || (m[3] !== undefined && value > 0 && value < 0x8000_0000)) return undefined;
  const unsigned = value >>> 0;
  const digits = unsigned.toString(16);
  // Below 0x80000000 a code's decimal is a plain number (an exit code, a duration), so only its 0x form is certain.
  const spellings = unsigned < 0x8000_0000
    ? [`(?<![0-9a-z])0x0*${digits}(?![0-9a-z])`]
    : [
        `(?<![0-9a-z-])(?:0x)?${digits}(?![0-9a-z]|-[0-9a-f]{4}-)`,
        `(?<!\\d)${unsigned | 0}(?!\\d)`,
        `(?<![\\d-])${unsigned}(?!\\d)`,
      ];
  return { code: `0x${digits.padStart(8, '0')}`, pattern: new RegExp(spellings.join('|')) };
}

/** Rules and IME patterns an unknown code's answer names. */
const MAX_NAMED_RULES = 5;

/**
 * What else names a code the catalog lacks: the event types whose description carries it, and the rules and IME
 * patterns whose text does (they also write an HRESULT as its signed decimal). Empty when nothing does.
 */
export function codeNamedElsewhere(hex: string | undefined, knowledgeBase?: SearchProvider): Record<string, unknown> {
  if (!hex) return {};
  const digits = hex.slice(2);
  const signed = parseInt(digits, 16) | 0;
  const eventTypes = Object.entries(EVENT_TYPE_DESCRIPTIONS)
    .filter(([, description]) => description.toLowerCase().includes(digits))
    .map(([eventType, description]) => ({ eventType, description }));
  const rules = (knowledgeBase?.lexicalMatch?.(signed < 0 ? [digits, String(signed)] : [digits]) ?? [])
    .slice(0, MAX_NAMED_RULES)
    .map(({ id, metadata }) => ({ id, title: metadata.title ?? metadata.description }));
  if (eventTypes.length === 0 && rules.length === 0) return {};
  return {
    note: 'Not in the catalog, but named here:',
    ...(eventTypes.length > 0 ? { eventTypes } : {}),
    ...(rules.length > 0 ? { rules } : {}),
  };
}

/** Rule and pattern ids one query contributes to the exact-id match. */
export const MAX_RULE_ID_NEEDLES = 10;

/**
 * Longest query, in words, whose ids are looked up exactly. A question about one rule is short (the measured ones
 * had up to 11 words); a longer query describes something, and an id it mentions in passing would push the
 * described document down: with the rule descriptions as queries (24 words and up), the ids they mention came
 * first in 64 of 604 calls. The semantic ranking already serves those.
 */
export const RULE_ID_LOOKUP_MAX_WORDS = 16;

/**
 * Tokens of a short query that can be a rule or pattern id ("ANALYZE-DEV-007", "ime-detection-result"): a letter,
 * then letters and digits, in two or more hyphen-joined parts. Uppercased, the way the corpus writes ids; whether
 * one is an id is decided by an exact match against the documents' ids, so "Wi-Fi" costs a scan and matches
 * nothing. An id means nothing to the embedding model: asked for its own id, 83 of 151 documents did not come
 * first and 25 fell below the default minScore.
 */
export function extractRuleIdNeedles(query: string): string[] {
  if (query.trim().split(/\s+/).length > RULE_ID_LOOKUP_MAX_WORDS) return [];
  const ids = new Set<string>();
  for (const m of query.matchAll(/\b[a-z][a-z0-9]*(?:-[a-z0-9]+)+\b/gi)) {
    if (ids.size >= MAX_RULE_ID_NEEDLES) break;
    ids.add(m[0].toUpperCase());
  }
  return [...ids];
}

// ── Weighted keyword scoring ────────────────────────────────────────────

/**
 * Query stems that signal the caller is hunting a failure/anomaly rather than
 * a benign state. When any appears in the query, scoring aligns event severity
 * with that intent: failures rank up, benign Info/Trace events that only match
 * incidentally rank down. Matched prefix-aware so "fail" covers
 * "failed"/"failure"/"failing".
 */
const PROBLEM_INTENT_STEMS = [
  'error', 'fail', 'stuck', 'hang', 'hung', 'timeout', 'timedout', 'crash',
  'block', 'denied', 'deny', 'refuse', 'reject', 'unable', 'cannot', 'broken',
  'corrupt', 'invalid', 'unsupported', 'abort', 'exception', 'fault',
  'problem', 'issue', 'stall', 'retry', 'retries', 'missing',
];

/** True when a single keyword carries failure/anomaly intent (prefix-aware, both directions) or is an error code. */
export function isProblemIntentKeyword(kw: string): boolean {
  return errorCodeOf(kw) !== undefined || PROBLEM_INTENT_STEMS.some((stem) => kw.startsWith(stem) || (kw.length >= 4 && stem.startsWith(kw)));
}

/** True when the query keywords imply the caller is looking for a problem. */
export function queryHasProblemIntent(keywords: string[]): boolean {
  return keywords.some(isProblemIntentKeyword);
}

const MIN_PREFIX_LEN = 4;
/** A prefix comparison looks at no more than this many leading characters. */
const MAX_PREFIX_LEN = MIN_PREFIX_LEN + 2;

/** Split text into word tokens for prefix matching (same delimiters everywhere). */
function splitWords(text: string): string[] {
  return text.split(/[\s_\-.:,/]+/);
}

/** True when any word shares a >= MIN_PREFIX_LEN prefix with the keyword. */
function sharesWordPrefix(words: string[], keyword: string): boolean {
  if (keyword.length < MIN_PREFIX_LEN) return false;
  for (const word of words) {
    if (word.length < MIN_PREFIX_LEN) continue;
    const prefixLen = Math.min(word.length, keyword.length, MAX_PREFIX_LEN);
    if (word.slice(0, prefixLen) === keyword.slice(0, prefixLen)) return true;
  }
  return false;
}

/** Check if keyword matches text via substring or shared word-prefix (min 4 chars). */
function prefixAwareMatch(text: string, keyword: string): boolean {
  if (text.includes(keyword)) return true;
  return sharesWordPrefix(splitWords(text), keyword);
}

/**
 * prefixAwareMatch over a corpus whose word splits are precomputed — used for the
 * fixed ~130-type catalog, which is scanned in full twice per query (candidate
 * selection + specificity). Reusing the precomputed words avoids re-splitting
 * every type string on every keyword on every request.
 */
function prefixAwareMatchPreSplit(text: string, words: string[], keyword: string): boolean {
  if (text.includes(keyword)) return true;
  return sharesWordPrefix(words, keyword);
}

/** The known event-type catalog with each type's word split precomputed once at module load. */
const KNOWN_EVENT_TYPES_SPLIT: ReadonlyArray<{ et: string; words: string[] }> =
  KNOWN_EVENT_TYPES.map((et) => ({ et, words: splitWords(et) }));

/**
 * A keyword that selects FEW event types is far more discriminating than one that selects many:
 * "bitlocker" maps to a single type (bitlocker_status), "failed" to ~7. We use this specificity to
 * (a) walk the rare-keyword type FIRST so it isn't starved out of the budget by a high-volume
 * generic-failure type (orderByRelevance), and (b) protect a rare named-entity type-match from
 * the problem-intent Info damp (scoreEvent's entity boost). The count is over the full known-type
 * catalog via the same prefix-aware match the candidate selection uses, so it is consistent with
 * which types a keyword would actually fetch.
 */
export function computeKeywordSpecificity(keywords: string[]): Map<string, number> {
  const m = new Map<string, number>();
  for (const kw of keywords) {
    if (m.has(kw)) continue;
    m.set(kw, KNOWN_EVENT_TYPES_SPLIT.reduce(
      (n, { et, words }) => n + (!SPECIFICITY_EXCLUDED_TYPES.has(et) && prefixAwareMatchPreSplit(et, words, kw) ? 1 : 0),
      0,
    ));
  }
  return m;
}

/**
 * Notice types that only qualify another type of the same family. They stay search candidates
 * (extractEventTypeCandidates) but do not count toward a keyword's specificity: "download" names one
 * entity family whether or not the agent also sent its throttle notice.
 */
const SPECIFICITY_EXCLUDED_TYPES: ReadonlySet<string> = new Set(['download_progress_throttled']);

/** Keyword type-match count at/below this is treated as a discriminating named entity (e.g. "bitlocker"=1, "download"=2). */
const RARE_THRESHOLD = 3;

/**
 * Severity-intent multiplier for an event whose TYPE was matched by a rare, non-problem entity
 * keyword on a problem query. Above the 1.5 failure boost so the specifically-named entity
 * (bitlocker_status, Info) deterministically clears the generic-failure flood (enrollment_failed,
 * Error ×1.5) instead of being damped ×0.6 as a benign Info event.
 */
const ENTITY_BOOST = 1.6;

/**
 * Selectivity of an event type = the rarest specificity among the query keywords that lexically
 * match it (lower = more discriminating). A type matched by no keyword (semantic-only recall extra)
 * gets +Infinity so it sorts last. Used as the primary candidate-walk order key.
 */
function typeSelectivity(eventType: string, keywords: string[], specificity: Map<string, number>): number {
  let best = Infinity;
  for (const kw of keywords) {
    if (prefixAwareMatch(eventType, kw)) {
      const s = specificity.get(kw) ?? Infinity;
      if (s < best) best = s;
    }
  }
  return best;
}

/**
 * Order candidate event types so the type selected by the RAREST query keyword comes first. This is
 * the tie-break order of orderByRelevance, which orders the cross-session walk; as the walk order it
 * fixed candidate-walk starvation: a depth-first walk that led with a high-volume generic-failure type
 * (enrollment_failed, hello_wait_timeout) drained the page/wall-clock budget before the specific type
 * the user actually named (bitlocker_status, app_download_started) was ever fetched. Ordering
 * rarest-keyword-first lets the cheap specific type drain in one page and be captured before the
 * budget is spent.
 *
 * Ties (same selectivity) preserve the old behavior: prioritizeFailureTypes runs WITHIN each
 * selectivity bucket, so among equally-specific types a failure type (app_install_failed) still
 * walks before a benign high-volume one (app_install_started). The sort is stable, so the incoming
 * relevance order (keyword-hit count, then semantic) is otherwise preserved.
 */
export function orderBySelectivity(types: string[], keywords: string[], specificity: Map<string, number>): string[] {
  const buckets = new Map<number, string[]>();
  for (const t of types) {
    const sel = typeSelectivity(t, keywords, specificity);
    const bucket = buckets.get(sel) ?? [];
    bucket.push(t);
    buckets.set(sel, bucket);
  }
  return [...buckets.keys()]
    .sort((a, b) => a - b)
    .flatMap((sel) => prioritizeFailureTypes(buckets.get(sel)!));
}

/**
 * Concept synonym groups for per-event matching. A query keyword matches a field if the
 * keyword OR any term in its group matches — counted as a SINGLE matched keyword, so
 * synonyms never dilute coverage/normalization. Kept small and high-precision: each group
 * is a true paraphrase of an enrollment concept the agent commonly asks about with
 * non-canonical words (e.g. "restarted" for system_reboot_detected, "stuck" for a timeout).
 * Groups are symmetric — every term maps to the whole group.
 */
export const KEYWORD_SYNONYM_GROUPS: readonly string[][] = [
  ['reboot', 'rebooted', 'restart', 'restarted', 'reset'],
  ['timeout', 'timedout', 'stall', 'stalled', 'stuck', 'hang', 'hung'],
  ['hello', 'whfb', 'passwordless'],
  ['download', 'downloading', 'transfer', 'transferred', 'transferring'],
  ['install', 'installation', 'installing', 'setup'],
];

/** Term → its full synonym group (incl. itself), built once. */
const SYNONYM_LOOKUP: ReadonlyMap<string, readonly string[]> = (() => {
  const m = new Map<string, readonly string[]>();
  for (const group of KEYWORD_SYNONYM_GROUPS) {
    for (const term of group) m.set(term, group);
  }
  return m;
})();

/**
 * Collapse query keywords that fall in the SAME synonym group down to one representative concept
 * (first occurrence kept), preserving order and keeping non-synonym keywords as-is. Because
 * compileConcepts already expands a single keyword to its whole group, one representative per
 * group is sufficient — and it stops a query that spells the same concept two ways (e.g. "stuck"
 * AND "timeout") from counting as two matched keywords, which inflated coverage for off-topic types.
 * A no-op for queries with no intra-group duplicates.
 */
export function dedupeSynonymConcepts(keywords: string[]): string[] {
  const seenGroups = new Set<readonly string[]>();
  const out: string[] = [];
  for (const kw of keywords) {
    const group = SYNONYM_LOOKUP.get(kw);
    if (group) {
      if (seenGroups.has(group)) continue;
      seenGroups.add(group);
    }
    out.push(kw);
  }
  return out;
}

/** Field weights for scoring — eventType is the most discriminating field. */
const FIELD_WEIGHTS = {
  eventType: 3.0,
  message: 2.0,
  scriptName: 2.0,
  source: 1.5,
  severity: 1.0,
  data: 0.5,
} as const;

/**
 * The scored fields in DESCENDING weight order: a concept counts once, at the first field it matches,
 * which is only its strongest field while this order holds.
 */
export const SCORED_FIELDS: ReadonlyArray<{ name: string; weight: number; text: (e: EventEntry) => string }> = [
  { name: 'eventType', weight: FIELD_WEIGHTS.eventType, text: (e) => (e.eventType ?? '').toLowerCase() },
  { name: 'message', weight: FIELD_WEIGHTS.message, text: (e) => (e.message ?? '').toLowerCase() },
  { name: 'scriptName', weight: FIELD_WEIGHTS.scriptName, text: (e) => (e.scriptName ?? '').toLowerCase() },
  { name: 'source', weight: FIELD_WEIGHTS.source, text: (e) => (e.source ?? '').toLowerCase() },
  { name: 'severity', weight: FIELD_WEIGHTS.severity, text: (e) => (e.severity ?? '').toLowerCase() },
  { name: 'data', weight: FIELD_WEIGHTS.data, text: (e) => (e.data ? JSON.stringify(e.data).toLowerCase() : '') },
];

/** One word-prefix term of a concept (the keyword or one of its synonyms), cut to MAX_PREFIX_LEN. */
type PrefixTerm = { concept: number; head: string };

/**
 * A query's concepts, compiled once per search so that scoring an event splits each field into words
 * once — the per-event cost does not grow with the number of keywords.
 *
 * A concept matches a field when its keyword is a substring of the field, or when a field word shares a
 * prefix with one of the concept's terms: the shorter of the two MAX_PREFIX_LEN-character heads is a
 * prefix of the longer, both at least MIN_PREFIX_LEN long (the sharesWordPrefix rule). The terms are
 * the keyword and, for a synonym, its whole group. Synonyms match at word granularity only, never as a
 * mid-word substring: they are short (stall/hang/reset/…), "stall" sits inside "in[stall]" and "hang"
 * inside "c[hang]e", so a substring check would make a "timeout" query match every app_install_* event.
 *
 * The same holds for a keyword shorter than MIN_PREFIX_LEN made of letters and digits only (conceptRule): as
 * a substring "ime" matched "t[ime]out", "ip" matched "scr[ip]t" and "do" matched "win[do]ws" and "[do]wnload".
 */
export type ConceptMatcher = {
  readonly concepts: readonly string[];
  /** Terms by the headKey of their first three characters. */
  readonly termsByKey: ReadonlyMap<number, readonly PrefixTerm[]>;
  /** Per concept, how its keyword itself matches a field (conceptRule). */
  readonly rules: readonly ConceptRule[];
};

/** How a concept's keyword matches a field: anywhere, at the start of a field word, as a whole field word, or an error code in any of its spellings. */
type ConceptRule = 'substring' | 'wordStart' | 'wholeWord' | ErrorCodeTerm;

/** Field words for the short-keyword rules: runs of letters and digits, so JSON quotes and brackets separate too. */
const LETTER_DIGIT_RUNS_SPLIT = /[^\p{L}\p{N}]+/u;

/**
 * A keyword of three letters or digits matches at the start of a field word ("app" keeps matching "apps" and
 * "application"), one of one or two only as a whole word ("do" matches "DO mode", not "download"). Any other keyword
 * matches as a substring; so does a short one with another character, which no field word could start with. An error
 * code matches by its spellings (errorCodeOf).
 */
function conceptRule(keyword: string): ConceptRule {
  const code = errorCodeOf(keyword);
  if (code) return code;
  if (keyword.length >= MIN_PREFIX_LEN || !/^[\p{L}\p{N}]+$/u.test(keyword)) return 'substring';
  return keyword.length === MIN_PREFIX_LEN - 1 ? 'wordStart' : 'wholeWord';
}

/** Map key of a string's first three UTF-16 code units, so a field word is looked up without cutting a substring. */
function headKey(s: string): number {
  return s.charCodeAt(0) * 0x1_0000_0000 + s.charCodeAt(1) * 0x1_0000 + s.charCodeAt(2);
}

export function compileConcepts(queryKeywords: string[]): ConceptMatcher {
  const concepts = dedupeSynonymConcepts(queryKeywords);
  const rules = concepts.map(conceptRule);
  const termsByKey = new Map<number, PrefixTerm[]>();
  concepts.forEach((keyword, concept) => {
    if (typeof rules[concept] === 'object') return;
    for (const term of SYNONYM_LOOKUP.get(keyword) ?? [keyword]) {
      if (term.length < MIN_PREFIX_LEN) continue;
      const head = term.slice(0, MAX_PREFIX_LEN);
      const key = headKey(head);
      const terms = termsByKey.get(key);
      if (!terms) termsByKey.set(key, [{ concept, head }]);
      else if (!terms.some((t) => t.concept === concept && t.head === head)) terms.push({ concept, head });
    }
  });
  return { concepts, termsByKey, rules };
}

/**
 * For each concept, the index into SCORED_FIELDS of the strongest field it matches, or -1. A concept is
 * tested only until it matched, so `data` is serialized only while a concept is still open. A field is cut
 * into letter-and-digit runs only when a short concept occurs in it, at most once.
 */
export function matchConcepts(e: EventEntry, { concepts, termsByKey, rules }: ConceptMatcher): number[] {
  const fieldOf: number[] = new Array(concepts.length).fill(-1);
  let open = concepts.length;
  for (let f = 0; f < SCORED_FIELDS.length && open > 0; f++) {
    const text = SCORED_FIELDS[f].text(e);
    if (!text) continue;
    let runs: string[] | undefined;
    for (let c = 0; c < concepts.length; c++) {
      if (fieldOf[c] >= 0) continue;
      const rule = rules[c];
      if (typeof rule === 'object') {
        if (!rule.pattern.test(text)) continue;
      } else if (!text.includes(concepts[c])) {
        continue;
      } else if (rule !== 'substring') {
        runs ??= text.split(LETTER_DIGIT_RUNS_SPLIT);
        const keyword = concepts[c];
        if (!runs.some(rule === 'wordStart' ? (w) => w.startsWith(keyword) : (w) => w === keyword)) continue;
      }
      fieldOf[c] = f;
      open--;
    }
    if (open === 0 || termsByKey.size === 0) continue;
    for (const word of splitWords(text)) {
      if (word.length < MIN_PREFIX_LEN) continue;
      const terms = termsByKey.get(headKey(word));
      if (!terms) continue;
      for (const { concept, head } of terms) {
        if (fieldOf[concept] < 0 && (word.length >= head.length ? word.startsWith(head) : head.startsWith(word))) {
          fieldOf[concept] = f;
          open--;
        }
      }
      if (open === 0) break;
    }
  }
  return fieldOf;
}

const DATA_FIELD = SCORED_FIELDS.findIndex((f) => f.name === 'data');
/** Payload keys quoted per hit; the words of a query rarely spread over more. */
const MAX_QUOTED_KEYS = 2;
/** Longest excerpt of one payload value. */
export const MAX_EXCERPT_CHARS = 240;
/** A third of an excerpt, ended before a word where one ends in reach, so that no word is cut into another one's prefix. */
const EXCERPT_THIRD = new RegExp(`[^]{1,${MAX_EXCERPT_CHARS / 3}}(?![\\p{L}\\p{N}])|[^]{1,${MAX_EXCERPT_CHARS / 3}}`, 'gu');

/** The part of `text` that `countIn` finds the most in, the first of equals; the whole text where it is short enough. */
function excerptOf(text: string, countIn: (part: string) => number): string {
  if (text.length <= MAX_EXCERPT_CHARS) return text;
  const thirds = text.match(EXCERPT_THIRD) ?? [];
  // Excerpts overlap by two thirds: words that stand close together are never split between two.
  const parts = thirds.slice(0, Math.max(1, thirds.length - 2)).map((_, i) => thirds.slice(i, i + 3).join(''));
  const counts = parts.map(countIn);
  const most = counts.reduce((max, count) => Math.max(max, count), 0);
  const first = counts.indexOf(most);
  // Words in one third are found by three excerpts in a row. The middle one shows text on both sides of them: an
  // error text gives its reason after the name of a command, but before a code.
  const at = counts[first + 1] === most && counts[first + 2] === most ? first + 1 : first;
  return `${at > 0 ? '…' : ''}${parts[at].trim()}${at < parts.length - 1 ? '…' : ''}`;
}

/**
 * Where a hit's payload holds the words that no other field shows, by top-level data key: the reason the event is a
 * hit. Without it "Platform script …: Failed (exit: 0)" reads as unrelated to the question its stderr answers. Words
 * are found by matchConcepts, the rule the score was given by; undefined when the shown fields hold every word.
 */
export function matchedDataOf(e: EventEntry, matcher: ConceptMatcher): Record<string, string> | undefined {
  let open = matchConcepts(e, matcher).flatMap((field, concept) => (field === DATA_FIELD ? [concept] : []));
  const foundIn = (key: string, value: string): number[] => {
    const fieldOf = matchConcepts({ data: { [key]: value } }, matcher);
    return open.filter((concept) => fieldOf[concept] >= 0);
  };
  const values = Object.entries(e.data ?? {}).map(([key, value]) =>
    [key, (typeof value === 'string' ? value : JSON.stringify(value) ?? '').replace(/\s+/g, ' ').trim()] as const);
  const quoted: Record<string, string> = {};
  while (open.length > 0 && Object.keys(quoted).length < MAX_QUOTED_KEYS) {
    let best: { key: string; value: string; found: number[] } | undefined;
    for (const [key, value] of values) {
      const found = foundIn(key, value);
      if (found.length > (best?.found.length ?? 0)) best = { key, value, found };
    }
    if (!best) break;
    const { key, value, found } = best;
    quoted[key] = excerptOf(value, (part) => foundIn(key, part).length);
    open = open.filter((concept) => !found.includes(concept));
  }
  return Object.keys(quoted).length > 0 ? quoted : undefined;
}

/** Rank an event gains per error code of the query it carries: more than any event without the code can reach. */
const ERROR_CODE_RANK = 2;
/** What is left of the rank of an event that carries none of the error codes the query names. */
const ERROR_CODE_MISSING_FACTOR = 0.5;

type ScoredEvent = {
  index: number;
  /** The rank as a relevance from 0 to 1: what the caller sees and minScore cuts. */
  score: number;
  /**
   * What results are ordered by: the score before it is capped at 1. The failure boost alone lifts three matched words
   * of four over the cap, so ordered by the capped score every failure of a type tied, whatever else it matched.
   */
  rank: number;
  matchedKeywords: string[];
  bestFields: string[];
};

/**
 * Severity-intent multiplier. When the query signals a problem (`boostFailures`),
 * lift events whose severity/type marks a failure and damp benign Info/Trace
 * events so a successful `enrollment_complete` can't outrank a real error just
 * because it incidentally matched a keyword. A no-op (1.0) when intent is absent.
 *
 * `entityTypeMatch` is set when this event's TYPE was matched by a rare, non-problem entity
 * keyword (e.g. "bitlocker" → bitlocker_status): such an event is exactly what the user named,
 * so it gets ENTITY_BOOST instead of the benign-Info damp — see scoreEvent. The benign-health
 * detection guard still wins (a mis-stamped compliant detection is never the named entity).
 */
function severityIntentFactor(e: EventEntry, boostFailures: boolean, entityTypeMatch = false): number {
  if (!boostFailures) return 1;
  // A compliant health-script detection mis-stamped script_failed/Error is benign — damp it
  // like an Info event so it can't outrank (or sit alongside) real failures on a problem query.
  if (isBenignHealthDetectionReport(e.eventType, e.data)) return 0.6;
  if (entityTypeMatch) return ENTITY_BOOST;
  const sev = (e.severity ?? '').toLowerCase();
  const type = (e.eventType ?? '').toLowerCase();
  if (sev === 'error' || sev === 'critical' || type.includes('failed')) return 1.5;
  if (sev === 'warning') return 1.15;
  if (sev === 'info' || sev === 'trace' || sev === 'verbose' || sev === 'debug') return 0.6;
  return 1;
}

/**
 * Score an event against query keywords with weighted, synonym-aware field matching.
 *
 * `semanticTypeScores` (optional) carries the cosine score of each event type that was
 * selected semantically for the cross-session walk. An event whose type appears there gets
 * a semantic FLOOR, so it survives and ranks even with zero literal keyword overlap — this
 * is what keeps the semantic type-selection from being silently neutralized by the lexical
 * gate (e.g. `system_reboot_detected` for "machine restarted unexpectedly"). A strong
 * lexical match still outranks a semantic-only one. Omitted (single-session / legacy) → the
 * scorer behaves exactly as a pure-keyword scorer and returns null on no keyword match.
 *
 * `keywordSpecificity` (optional) carries each query keyword's type-match count. When a RARE,
 * non-problem keyword matches the event TYPE, the event is the specifically-named entity and
 * earns the ENTITY_BOOST (not the benign-Info damp) on a problem query — see severityIntentFactor.
 * Omitted → no entity boost (old behavior), which is why the existing unit tests are unaffected.
 *
 * `matcher` is the query compiled by compileConcepts. It is query-invariant, so scoreEvents compiles it
 * once for every fetched event; standalone callers (unit tests) omit it and get it compiled here.
 *
 * `isGeneric` (optional, genericWordTest) withholds the entity boost from a keyword that is everyday product
 * language: "device" is in three type names, but a question about a device is not about device_location.
 */
export function scoreEvent(
  e: EventEntry,
  queryKeywords: string[],
  boostFailures = false,
  semanticTypeScores?: Map<string, number>,
  keywordSpecificity?: Map<string, number>,
  matcher: ConceptMatcher = compileConcepts(queryKeywords),
  isGeneric?: (keyword: string) => boolean,
): ScoredEvent | null {
  // The concepts are the keywords collapsed to one per synonym group, so two query words expressing ONE
  // idea (e.g. "stuck" + "timeout") don't double-count coverage/score against an off-topic type
  // (hello_wait_timeout) and outrank the actually-named entity (app_download_started).
  const { concepts } = matcher;
  const fieldOf = matchConcepts(e, matcher);

  let totalScore = 0;
  const matched: string[] = [];
  const bestFields = new Set<string>();
  let entityTypeMatch = false;
  let codes = 0;
  let codesFound = 0;

  for (let c = 0; c < concepts.length; c++) {
    const isCode = typeof matcher.rules[c] === 'object';
    if (isCode) codes++;
    if (fieldOf[c] < 0) continue;
    if (isCode) codesFound++;
    const kw = concepts[c];
    const field = SCORED_FIELDS[fieldOf[c]];
    totalScore += field.weight;
    matched.push(kw);
    bestFields.add(field.name);
    // A rare, non-problem keyword that is not everyday product language, matching the event TYPE, marks this as
    // the named entity.
    if (field.name === 'eventType' && !isProblemIntentKeyword(kw)
      && (keywordSpecificity?.get(kw) ?? Infinity) <= RARE_THRESHOLD && !isGeneric?.(kw)) {
      entityTypeMatch = true;
    }
  }

  // Semantic floor for events whose type was selected by the vector index.
  const cosine = semanticTypeScores?.get(e.eventType ?? '') ?? 0;
  const semanticFloor = cosine >= SEMANTIC_TYPE_MIN_SCORE
    ? SEMANTIC_FLOOR_MIN + clamp01((cosine - SEMANTIC_TYPE_MIN_SCORE) / (1 - SEMANTIC_TYPE_MIN_SCORE)) * SEMANTIC_FLOOR_SPAN
    : 0;

  if (matched.length === 0 && semanticFloor === 0) return null;

  // Lexical score: normalize (max = all concepts matching in eventType, weight 3.0) +
  // coverage bonus, then align with problem intent.
  const maxPossible = concepts.length * FIELD_WEIGHTS.eventType;
  const normalizedScore = maxPossible > 0 ? totalScore / maxPossible : 0;
  const coverageBonus = concepts.length > 0 ? (matched.length / concepts.length) * 0.2 : 0;
  const intent = severityIntentFactor(e, boostFailures, entityTypeMatch);
  const lexicalScore = (normalizedScore + coverageBonus) * intent;

  // Semantic-only matches are damped by intent too, so a benign Info event of a
  // loosely-related type can't outrank a real failure on a problem query.
  const semanticScore = semanticFloor * intent;

  const rank = Math.max(lexicalScore, semanticScore) * (codes > 0 && codesFound === 0 ? ERROR_CODE_MISSING_FACTOR : 1)
    + codesFound * ERROR_CODE_RANK;

  return {
    index: 0, // set by caller
    score: Math.min(rank, 1),
    rank,
    matchedKeywords: matched,
    // No literal keyword hit → the event surfaced purely on semantic type-relevance.
    bestFields: matched.length > 0 ? Array.from(bestFields) : ['eventType(semantic)'],
  };
}

/**
 * The highest rank an event of this type can reach for the query: that of an error whose message holds every word of
 * it. Computed by scoreEvent itself, so it stays the limit when the scoring changes. A word in the type's own name
 * weighs most, and nothing an event of the type carries can add one there.
 */
export function rankCeiling(
  eventType: string,
  queryKeywords: string[],
  boostFailures: boolean,
  semanticTypeScores: Map<string, number>,
  keywordSpecificity: Map<string, number>,
  matcher: ConceptMatcher = compileConcepts(queryKeywords),
  isGeneric?: (keyword: string) => boolean,
): number {
  const strongest: EventEntry = { eventType, severity: 'Error', message: matcher.concepts.join(' ') };
  return scoreEvent(strongest, queryKeywords, boostFailures, semanticTypeScores, keywordSpecificity, matcher, isGeneric)?.rank ?? 0;
}

/** Events scored between two yields to the event loop. */
const SCORE_YIELD_INTERVAL = 256;

/**
 * Score fetched events against the query, keeping those at or above `minScore`. Yields to the event
 * loop every SCORE_YIELD_INTERVAL events: one process serves every tenant, and a cross-session search
 * ranks tens of thousands of events, which in one synchronous pass would stall every other request
 * (and /health) until it finished. Stops once the caller has gone, since nobody reads the result.
 */
export async function scoreEvents(
  events: EventEntry[],
  queryKeywords: string[],
  boostFailures: boolean,
  semanticTypeScores: Map<string, number>,
  keywordSpecificity: Map<string, number>,
  minScore: number,
  isGeneric?: (keyword: string) => boolean,
): Promise<Array<ScoredEvent & { event: EventEntry }>> {
  const matcher = compileConcepts(queryKeywords);
  const scored: Array<ScoredEvent & { event: EventEntry }> = [];
  for (let i = 0; i < events.length; i++) {
    if (i > 0 && i % SCORE_YIELD_INTERVAL === 0) {
      await new Promise<void>((resolve) => setImmediate(resolve));
      getCallerSignal()?.throwIfAborted();
    }
    const result = scoreEvent(events[i], queryKeywords, boostFailures, semanticTypeScores, keywordSpecificity, matcher, isGeneric);
    if (result && result.score >= minScore) scored.push({ ...result, index: i, event: events[i] });
  }
  return scored;
}

/**
 * Keeps the hits at or above `minScore`. `hits` reach down to the default threshold, so when the caller's own higher
 * one is all that emptied the answer, the note says so and names the best score there was.
 */
export function cutAtMinScore<T extends { score: number }>(
  hits: readonly T[], minScore: number, defaultMinScore: number,
): { kept: T[]; note: { minScoreNote?: string } } {
  const kept = hits.filter((hit) => hit.score >= minScore);
  if (kept.length > 0 || hits.length === 0) return { kept, note: {} };
  // Rounded down: a best score just under minScore must not read as if it had reached it.
  const best = Math.floor(hits.reduce((max, hit) => Math.max(max, hit.score), 0) * 1000) / 1000;
  return {
    kept,
    note: { minScoreNote: `minScore=${minScore} left out every match; the best one scores ${best}. Lower it or leave it out (default ${defaultMinScore}).` },
  };
}

/**
 * Orders scored events for the result list: strongest first, among equals those of the types close to the question
 * (`isRelated`), then the newest where `newestFirst` (a search across sessions, whose question is about now). One
 * session's events keep the order they were recorded in.
 */
export function rankEvents<T extends RankedEvent>(scored: T[], newestFirst: boolean, isRelated: IsRelatedType): T[] {
  const at = new Map(newestFirst ? scored.map((s) => [s, eventTime(s.event)] as const) : []);
  return scored.sort((a, b) => b.rank - a.rank
    || Number(isRelated(b.event.eventType)) - Number(isRelated(a.event.eventType))
    || (at.get(b) ?? 0) - (at.get(a) ?? 0));
}

/** Default minScore of search_knowledge. */
const KNOWLEDGE_MIN_SCORE = 0.25;

/** Results of one session in a cross-session list, beyond those the top ranks lock in. */
const RESULTS_PER_SESSION = 2;

const sessionKey = (e: EventEntry): string => e._sessionId ?? e.sessionId ?? '';

/**
 * Spread the top-scored events across distinct sessions so one session's many
 * same-type events don't monopolize the list — cross-session search otherwise keeps
 * surfacing the same session first (the index returns a session's events contiguously).
 *
 * `guaranteedTop` events (by pure score) are locked to the head in exact rank order and
 * are NEVER displaced by diversification — set it high to trust the ranking, or 0 for
 * maximum spread. The remaining slots are filled greedily in score order, capped at
 * `perSession` per session, then backfilled. The caller exposes `guaranteedTop` as a
 * per-query knob so the model picks the relevance↔diversity balance it wants.
 *
 * Single-session (scoped) searches are unaffected: backfill restores pure score order.
 */
export function diversifyBySession<T extends { event: EventEntry }>(
  scoredDesc: T[],
  topK: number,
  perSession = RESULTS_PER_SESSION,
  guaranteedTop = 3,
): T[] {
  const counts = new Map<string, number>();
  const picked: T[] = [];
  const deferred: T[] = [];

  // Head: the strongest hits, locked in score order and exempt from the per-session cap.
  const headSize = Math.min(Math.max(guaranteedTop, 0), topK, scoredDesc.length);
  for (let i = 0; i < headSize; i++) {
    const s = scoredDesc[i];
    const sid = sessionKey(s.event);
    picked.push(s);
    counts.set(sid, (counts.get(sid) ?? 0) + 1); // head still counts toward the tail cap
  }

  // Tail: diversify the rest, accounting for what the head already surfaced.
  for (let i = headSize; i < scoredDesc.length; i++) {
    if (picked.length >= topK) break;
    const s = scoredDesc[i];
    const sid = sessionKey(s.event);
    const c = counts.get(sid) ?? 0;
    if (c < perSession) {
      picked.push(s);
      counts.set(sid, c + 1);
    } else {
      deferred.push(s);
    }
  }
  for (const s of deferred) {
    if (picked.length >= topK) break;
    picked.push(s);
  }
  return picked;
}

/**
 * Per error code of the query, how many of the scored events carry it; undefined for a query without one. A code no
 * event carries is the answer to such a question, and results that match only the other words must not hide it.
 */
export function errorCodeHits(
  keywords: string[], scored: ReadonlyArray<{ matchedKeywords: string[] }>,
): { hitsInScan: Record<string, number>; note?: string } | undefined {
  const codes = keywords.flatMap((keyword) => {
    const term = errorCodeOf(keyword);
    return term ? [{ code: term.code, hits: scored.filter((s) => s.matchedKeywords.includes(keyword)).length }] : [];
  });
  if (codes.length === 0) return undefined;
  const absent = codes.filter((c) => c.hits === 0).map((c) => c.code);
  return {
    hitsInScan: Object.fromEntries(codes.map((c) => [c.code, c.hits])),
    ...(absent.length > 0 ? { note: `No scanned event carries ${absent.join(', ')}; the results match the other words of the query.` } : {}),
  };
}

const asEnrollmentEvent = (e: EventEntry): Partial<EnrollmentEvent> => ({ eventType: e.eventType, data: e.data });

/** The script events by the tenant whose Intune names the script (`tenantId` when the search has one). */
function scriptEventsByTenant(events: EventEntry[], tenantId: string | undefined): Map<string | undefined, Array<Partial<EnrollmentEvent>>> {
  const byTenant = new Map<string | undefined, Array<Partial<EnrollmentEvent>>>();
  for (const e of events) {
    const event = asEnrollmentEvent(e);
    if (scriptRefOf(event) === undefined) continue;
    const tenant = tenantId ?? e.tenantId;
    const own = byTenant.get(tenant);
    if (own) own.push(event);
    else byTenant.set(tenant, [event]);
  }
  return byTenant;
}

/** The events with the names of their scripts, one lookup per tenant. */
async function withScriptNames(events: EventEntry[], tenantId: string | undefined): Promise<EventEntry[]> {
  const byTenant = scriptEventsByTenant(events, tenantId);
  const names = new Map((await Promise.all([...byTenant].map(([tenant, own]) => scriptNamesOf(own, tenant)))).flatMap((m) => [...m]));
  return names.size === 0 ? events : events.map((e) => ({ ...e, ...scriptNameField(asEnrollmentEvent(e), names) }));
}

export interface MatchedType {
  eventType: string;
  bestScore: number;
  /** Scored events of the type among the events this search read — not a platform total. */
  hitsInScan: number;
  /** Distinct sessions behind `hitsInScan`. */
  sessionsInScan: number;
}

/**
 * Every event type with a scored hit, strongest first. The events of one type score alike, so the
 * strongest type can fill every result slot (live: all 50 of topK 50) while a weaker but right type
 * stays out of view; this overview names each type the search scored, ordered like the results: by the best
 * rank, ties in the order of `scored` (the handler passes it ranked). Counts cover the scanned events only. At most `limit` entries — as many as the
 * index walk takes types — the rest are only counted (`matchedTypesOmitted`; the legacy fallback can score more).
 */
export function summarizeMatchedTypes<T extends { score: number; rank: number; event: EventEntry }>(
  scored: T[],
  limit = MAX_EVENT_TYPE_CANDIDATES,
): { matchedTypes: MatchedType[]; omitted: number } {
  const byType = new Map<string, { best: number; bestRank: number; first: number; hits: number; sessions: Set<string> }>();
  scored.forEach((s, i) => {
    const type = s.event.eventType ?? 'unknown';
    let entry = byType.get(type);
    if (!entry) {
      entry = { best: s.score, bestRank: s.rank, first: i, hits: 0, sessions: new Set() };
      byType.set(type, entry);
    }
    entry.best = Math.max(entry.best, s.score);
    entry.bestRank = Math.max(entry.bestRank, s.rank);
    entry.hits++;
    const sid = s.event._sessionId ?? s.event.sessionId;
    if (sid) entry.sessions.add(sid);
  });
  const ranked = [...byType.entries()].sort(([, a], [, b]) => b.bestRank - a.bestRank || a.first - b.first);
  return {
    matchedTypes: ranked.slice(0, limit).map(([eventType, e]) => ({
      eventType,
      bestScore: Math.round(e.best * 1000) / 1000,
      hitsInScan: e.hits,
      sessionsInScan: e.sessions.size,
    })),
    omitted: Math.max(0, ranked.length - limit),
  };
}

/**
 * Terms from a natural-language query that are worth matching literally.
 *
 * Only distinctive words: short and common ones ("how", "the", "does") appear in
 * nearly every chunk, so matching on them would return the whole corpus in
 * arbitrary order. What is left is the vocabulary literal matching is actually good
 * at — product names, setting names, identifiers — which is exactly what embeddings
 * are bad at.
 */
const KEYWORD_STOPWORDS = new Set([
  'about', 'after', 'again', 'also', 'been', 'before', 'being', 'between', 'both', 'can',
  'could', 'does', 'doing', 'during', 'each', 'from', 'have', 'having', 'here', 'how',
  'into', 'just', 'more', 'most', 'much', 'must', 'need', 'only', 'other', 'over',
  'same', 'should', 'some', 'such', 'than', 'that', 'their', 'them', 'then', 'there',
  'these', 'they', 'this', 'those', 'through', 'under', 'until', 'very', 'were', 'what',
  'when', 'where', 'which', 'while', 'will', 'with', 'would', 'your',
]);

/**
 * Below this best-hit cosine score, the semantic pass is treated as having found
 * nothing convincing, and exact keyword matches are allowed to take the front.
 * Chosen by measurement, not intuition — see scripts/eval-docs-search.ts.
 */
export const WEAK_SEMANTIC_SCORE = 0.35;

export function extractDistinctiveTerms(query: string): string[] {
  const seen = new Set<string>();
  for (const raw of query.toLowerCase().split(/[^a-z0-9_.-]+/)) {
    const term = raw.replace(/^[.-]+|[.-]+$/g, '');
    if (term.length < 4 || KEYWORD_STOPWORDS.has(term)) continue;
    seen.add(term);
    if (seen.size >= 6) break;
  }
  return [...seen];
}

/**
 * The least share of a query's weight a docs keyword-fallback hit must contain in a search of the whole corpus.
 * Chosen by measurement (scripts/eval-docs-search.ts): with "any two terms", a chunk holding only the common
 * words of an off-topic question ("deployment", "backend") came back as a hit; with this share, most off-topic
 * questions get none and no labelled question loses its expected page.
 */
export const KEYWORD_MIN_SHARE = 0.5;

/** How a keyword hit's score reads; sent with every answer that carries one. */
const KEYWORD_SCORING = 'share of the query\'s words found, not a similarity; minScore does not apply';

/**
 * The literal hits of the docs keyword fallback that count, best first, each scored by the share of the query's
 * terms it contains.
 *
 * `hits` is the provider's ANY-term scan (`lexicalMatch(terms)`): every chunk that contains at least one term,
 * so each term's document frequency is counted from it. A hit needs two terms (one for a one-term query) and
 * at least `minShare` of the query's weight, where a term weighs ln((N+1)/(df+1))+1 over the N chunks of the
 * corpus: a word in every second changelog section counts little, a word the corpus never names counts most,
 * because a section without it cannot answer the question. `minShare` 0 leaves the two terms as the only
 * condition. The weight only decides whether a hit counts. The order stays by the number of terms, ties in
 * corpus order: measured, ordering by the weight let an incidental rare word ("separate") push the right page
 * out of the answer.
 */
export function rankKeywordHits(hits: SearchResult[], terms: string[], corpusSize: number, minShare = KEYWORD_MIN_SHARE): SearchResult[] {
  if (terms.length === 0) return [];
  const containing = hits.map((hit) => {
    const haystack = hit.text.toLowerCase();
    return { hit, has: terms.map((t) => haystack.includes(t)) };
  });
  // df never exceeds the hits the scan returned; the floor keeps every weight >= 1 even for a provider whose
  // size counts fewer documents than it scans.
  const n = Math.max(corpusSize, hits.length);
  const weights = terms.map((_, i) => Math.log((n + 1) / (containing.filter((c) => c.has[i]).length + 1)) + 1);
  const total = weights.reduce((sum, w) => sum + w, 0);
  const required = Math.min(2, terms.length);
  return containing
    .map(({ hit, has }) => ({
      hit,
      matched: has.filter(Boolean).length,
      share: has.reduce((sum, h, i) => sum + (h ? weights[i] : 0), 0) / total,
    }))
    .filter(({ matched, share }) => matched >= required && share >= minShare)
    .sort((a, b) => b.matched - a.matched)
    .map(({ hit, matched }) => ({ ...hit, score: matched / terms.length }));
}

/**
 * Folds the docs sections that name an error code verbatim into the semantic results, best score first. They all
 * score 1, so the order among them is a choice: a guide says what to do about the code, the changelog only that
 * something about it changed, so changelog sections stand behind. scripts/eval-docs-search.ts measures this function,
 * not a copy.
 */
export function foldErrorCodeHits(results: SearchResult[], hits: SearchResult[]): SearchResult[] {
  const byId = new Map(results.map((r) => [r.id, r] as const));
  for (const hit of hits) {
    const existing = byId.get(hit.id);
    if (!existing || hit.score > existing.score) byId.set(hit.id, hit);
  }
  const isChangelog = (r: SearchResult) => Number(r.metadata.section === 'changelog');
  return [...byId.values()].sort((a, b) => b.score - a.score || isChangelog(a) - isChangelog(b));
}

/**
 * Puts the docs keyword-fallback hits into the semantic result list; scripts/eval-docs-search.ts measures this
 * function, not a copy. Free slots are filled at the tail, so semantic hits keep the head. With no free slot and
 * a weak semantic head, the keyword hits take the front, keeping one semantic hit so a weak-but-correct one is
 * never pushed out entirely.
 */
export function mergeKeywordHits(
  results: SearchResult[], fresh: SearchResult[], topK: number, semanticIsWeak: boolean,
): { results: SearchResult[]; added: string[] } {
  if (results.length < topK) {
    const added = fresh.slice(0, topK - results.length);
    return { results: [...results, ...added], added: added.map((h) => h.id) };
  }
  if (semanticIsWeak && fresh.length > 0) {
    const front = fresh.slice(0, topK - 1);
    return { results: [...front, ...results].slice(0, topK), added: front.map((h) => h.id) };
  }
  return { results, added: [] };
}

// ── Registration ────────────────────────────────────────────────────────

/** Catalog scan for the literal fallback; a catalog that failed to load costs the fallback, never the tool. */
function safeCatalogScan(needles: string[]): ReturnType<typeof scanLexical> {
  try {
    return scanLexical(errorCodeSearchDocuments(), needles);
  } catch {
    return [];
  }
}

export function addSearchOperations(reg: OperationRegistry, ctx: CatalogContext): void {
  const { knowledgeBase, eventTypeIndex, docs, ga, delegated } = ctx;
  // query_events(mode="search") — hybrid keyword + semantic event search (depth: fast | deep)
  reg.add('query_events', 'search', defineOp({
    annotations: READ_ONLY,
    input: {
      query: z.string().max(MAX_SEARCH_QUERY_CHARS).describe('Natural-language description of what to find (e.g. "machine restarted unexpectedly", "app download stuck", "certificate error")'),
      sessionId: SessionIdSchema.optional().describe('Search within one session (complete scan). Omitted: cross-session search by event type.'),
      tenantId: TenantGuidSchema.optional().describe(tenantIdDescription(ga, delegated)),
      depth: z.enum(['fast', 'deep']).optional().default('fast')
        .describe('"fast" (default): the best hits. "deep": more pages per type and a lower threshold, for exhaustive recall.'),
      topK: z.coerce.number().min(1).max(50).optional()
        .describe('Number of matching events to return (1-50). Defaults: 10 (fast) / 20 (deep).'),
      minScore: z.coerce.number().min(0).max(1).optional()
        .describe('Minimum relevance score (0-1). Defaults: 0.1 (fast) / 0.05 (deep). Lower surfaces weaker matches.'),
      keywords: z.array(z.string().max(MAX_SEARCH_KEYWORD_CHARS)).max(MAX_SEARCH_KEYWORDS).optional()
        .describe('Additional exact keywords, merged (case-insensitively) with those auto-extracted from the query.'),
      eventType: boundedText().optional().describe('Search only events of this type.'),
      ...boundedWindowInput(),
      guaranteedTopRanked: z.coerce.number().min(0).max(50).optional().default(3)
        .describe('How many top hits (by pure score) stay at the head in rank order, exempt from cross-session diversification (default 3). Set =topK to disable diversification, 0 for maximum session spread. Ignored with sessionId.'),
    },
    argPolicy: { query: 'text', depth: 'plain', topK: 'plain', minScore: 'plain', keywords: 'text', eventType: 'plain', guaranteedTopRanked: 'plain' },
    run: async (args) => {
      const { query, sessionId, tenantId: rawTenantId, depth, keywords, eventType, guaranteedTopRanked } = args;
      const window = windowBounds(args);
      // Delegated (MSP): require a managed tenantId (no cross-tenant aggregate); no-op for others.
      const tenantId = enforceDelegatedTenant(rawTenantId);
      const preset = DEPTH_PRESETS[depth];
      const topK = args.topK ?? preset.defaultTopK;
      const minScore = args.minScore ?? preset.defaultMinScore;

      // Extract keywords FIRST so we can use them for index-based pre-filtering. Everything below
      // sees only the first MAX_SCORED_KEYWORDS; the response reports the rest as dropped.
      const allKeywords = resolveQueryKeywords(query, keywords);
      const queryKeywords = allKeywords.slice(0, MAX_SCORED_KEYWORDS);
      const keywordsDropped = allKeywords.length - queryKeywords.length;
      if (queryKeywords.length === 0) {
        logSearchZeroHit('query_events.search', query, { reason: 'no_keywords' });
        return toolResultText(
          { query, resultCount: 0, results: [], note: 'No searchable keywords extracted from query.' },
          MAX_RESULT_SIZE_CHARS.small);
      }

      // Keyword specificity and everyday product language drive the candidate-walk order (the named
      // type first, no starvation), the scorer's named-entity boost and the recall hint.
      const keywordSpecificity = computeKeywordSpecificity(queryKeywords);
      const isGeneric = genericWordTest([knowledgeBase, docs?.vector]);

      const { events: fetched, sessionIds, searchMethod, truncated, settled, semanticTypeScores, nameTypeScores, semanticRan } =
        await fetchSessionEvents(sessionId, tenantId, queryKeywords, { preset, topK, minScore }, query, eventTypeIndex, keywordSpecificity, isGeneric, { eventType, ...window });

      // A script's message holds only its id, so its name has to be there before the scoring to count as a match. That
      // is one lookup while one tenant is behind the search; otherwise only the hits returned are named.
      const oneTenant = scriptEventsByTenant(fetched, tenantId).size <= 1;
      const events = oneTenant ? await withScriptNames(fetched, tenantId) : fetched;

      const boostFailures = queryHasProblemIntent(queryKeywords);
      const { kept: scored, note: minScoreNote } = cutAtMinScore(
        await scoreEvents(events, queryKeywords, boostFailures, semanticTypeScores, keywordSpecificity, Math.min(minScore, preset.defaultMinScore), isGeneric),
        minScore, preset.defaultMinScore);

      rankEvents(scored, !sessionId, relatedTypes(semanticTypeScores));
      const errorCodes = errorCodeHits(queryKeywords, scored);
      const top = diversifyBySession(scored, topK, RESULTS_PER_SESSION, guaranteedTopRanked);
      const topEvents = top.map((s) => s.event);
      const shown = oneTenant ? topEvents : await withScriptNames(topEvents, tenantId);
      const matcher = compileConcepts(queryKeywords);
      const results = top.map((s, i) => ({
        score: Math.round(s.score * 1000) / 1000,
        matchedKeywords: s.matchedKeywords,
        bestFields: s.bestFields,
        // Present only when true — surfaced purely on semantic type-relevance, no keyword hit.
        semanticOnly: s.matchedKeywords.length === 0 ? true : undefined,
        sessionId: s.event._sessionId ?? sessionId,
        ...(sessionId || tenantId ? {} : { tenantId: s.event.tenantId }),
        eventType: s.event.eventType,
        severity: s.event.severity,
        source: s.event.source,
        phase: s.event.phase,
        timestamp: s.event.timestamp,
        message: s.event.message,
        scriptName: shown[i].scriptName,
        matchedData: matchedDataOf(s.event, matcher),
        ...keyEventErrorCode(s.event.data, s.event.source),
      }));

      // Distinct session UUIDs behind the ranked hits — the set to drill into next.
      const matchedSessionIds = [...new Set(results.map((r) => r.sessionId).filter(Boolean))];
      const semanticOnlyCount = results.filter((r) => r.semanticOnly).length;
      // Across sessions one type's alike-scored events can fill every result; the overview names every type
      // that scored. A single-session scan reads every event of the session and has no type walk to report.
      const typeOverview = sessionId ? undefined : summarizeMatchedTypes(scored);

      if (results.length === 0) {
        logSearchZeroHit('query_events.search', query, { eventsFetched: events.length, sessionsSearched: sessionIds.length });
      }

      // Judged by what was read, not by what matched: a misspelled type reads nothing.
      const { eventTypeNote } = withEventTypeNote({ count: events.length }, eventType, !sessionId && !window.from && !window.to);

      return toolResultText({
        query,
        ...(window.from || window.to ? { window } : {}),
        // Honest reporting: semantic type-selection contributed only when the
        // per-type cosine map is non-empty. Single-session, legacy-fallback,
        // fuse-backend and embedder-failure paths all rank purely by keyword.
        searchBackend: semanticTypeScores.size > 0 ? 'hybrid-keyword-semantic' : 'keyword-only',
        searchProvider: eventTypeIndex?.name,
        depth,
        searchMethod,
        keywordsUsed: queryKeywords,
        ...(keywordsDropped > 0 ? { keywordsDropped, keywordNote: KEYWORDS_DROPPED_NOTE } : {}),
        sessionsSearchedCount: sessionIds.length,
        eventsFetched: events.length,
        eventsMatched: scored.length,
        resultCount: results.length,
        semanticOnlyCount,
        ...(typeOverview ? { matchedTypes: typeOverview.matchedTypes } : {}),
        ...(typeOverview && typeOverview.omitted > 0 ? { matchedTypesOmitted: typeOverview.omitted } : {}),
        matchedSessionIds,
        ...(errorCodes ? { errorCodes } : {}),
        ...recallSummary(searchMethod, truncated, truncated
          ? entityRecallHint(queryKeywords, keywordSpecificity, { semanticTypeScores, nameTypeScores, semanticRan, isGeneric })
          : undefined, settled),
        ...(eventTypeNote ? { eventTypeNote } : {}),
        ...minScoreNote,
        results,
      }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // search_knowledge (unchanged — vector, pre-indexed at startup)
  reg.add('search_knowledge', 'rules', defineOp({
    annotations: READ_ONLY,
    input: {
      query: z.string().max(MAX_SEARCH_QUERY_CHARS).describe('Natural language search query (e.g. "app download timeout", "TPM not ready", "ESP stuck")'),
      topK: z.coerce.number().min(1).max(20).optional().default(5).describe('Number of results to return (1-20, default 5)'),
      type: z.enum(['all', 'analyze-rule', 'gather-rule', 'ime-log-pattern', 'error-code']).optional().default('all')
        .describe('Filter by document type. Default: search all types.'),
      minScore: z.coerce.number().min(0).max(1).optional().default(KNOWLEDGE_MIN_SCORE)
        .describe('Minimum similarity (0-1, default 0.25). Short keyword queries score low on all-MiniLM embeddings ' +
          '(a relevant-but-marginal hit lands ~0.25-0.35), so the default keeps that band; error-code hits bypass it.'),
    },
    argPolicy: { query: 'text', topK: 'plain', type: 'plain', minScore: 'plain' },
    run: async (args) => {
      const { query, topK, type, minScore } = args;
      if (!knowledgeBase || knowledgeBase.size === 0) {
        return {
          isError: true,
          content: [{
            type: 'text' as const,
            text: JSON.stringify({ error: 'Knowledge base not initialized. The server may still be loading.' }),
          }],
          _meta: { 'anthropic/maxResultSizeChars': MAX_RESULT_SIZE_CHARS.small },
        };
      }

      // A type filter takes every document above minScore before it filters: an over-fetch of topK*3 dropped
      // the type's own hits whenever other types scored higher. The provider scores every document either way.
      const fetchK = type === 'all' ? topK : knowledgeBase.size;
      const ofType = (r: SearchResult): boolean => type === 'all' || r.metadata.type === type;
      const found = await knowledgeBase.search(query, { topK: fetchK, minScore: Math.min(minScore, KNOWLEDGE_MIN_SCORE) });
      const { kept, note: minScoreNote } = cutAtMinScore(found.filter(ofType), minScore, KNOWLEDGE_MIN_SCORE);
      let results = kept;

      // Error-code fallback: opaque HRESULT/Win32 tokens embed poorly, so the semantic score for a
      // query like "0x87D1041C" can fall below minScore even though a rule names the code verbatim.
      // Fold in literal substring matches, exempt from minScore and scored 1.0 so they rank first.
      // A rule or pattern id the query names exactly is folded in the same way, ahead of everything:
      // the caller asked for that document.
      const needles = extractErrorCodeNeedles(query);
      const ruleIds = extractRuleIdNeedles(query);
      const errorCodeHitIds = new Set<string>();
      const idHitIds = new Set<string>();
      if (needles.length > 0 || ruleIds.length > 0) {
        const byId = new Map(results.map((r) => [r.id, r] as const));
        const fold = (hits: SearchResult[], marks: Set<string>): void => {
          for (const hit of hits) {
            marks.add(hit.id);
            const existing = byId.get(hit.id);
            if (!existing || hit.score > existing.score) byId.set(hit.id, hit);
          }
        };
        if (needles.length > 0) {
          // Rules that name the code verbatim, plus the catalog entry for the code itself (the
          // catalog is lexical-only: it never enters the vector index, see error-code-catalog.ts).
          fold([
            ...(knowledgeBase.lexicalMatch ? knowledgeBase.lexicalMatch(needles) : []),
            ...safeCatalogScan(needles),
          ], errorCodeHitIds);
        }
        if (ruleIds.length > 0 && knowledgeBase.lexicalMatch) {
          // Every document's text starts with "[<id>]"; a text that only mentions the id is no id hit.
          fold(knowledgeBase.lexicalMatch(ruleIds).filter((hit) => ruleIds.includes(hit.id.toUpperCase())), idHitIds);
        }
        results = [...byId.values()].sort((a, b) => Number(idHitIds.has(b.id)) - Number(idHitIds.has(a.id)) || b.score - a.score);
      }

      results = results.filter(ofType).slice(0, topK);

      const formatted = results.map((r) => {
        // `type` and `title` are lifted to the top level — the remaining metadata (severity,
        // category, tags, action) is what a caller cannot get from the lifted fields or `content`.
        const { type: _type, title: _title, ...metadata } = r.metadata;
        return {
          id: r.id,
          score: Math.round(r.score * 1000) / 1000,
          type: r.metadata.type,
          title: r.metadata.title ?? r.metadata.description ?? r.id,
          content: r.text,
          metadata,
          // Surfaced by an exact id or a literal error-code match rather than (or in addition to) semantic similarity.
          matchType: idHitIds.has(r.id) ? ('id' as const) : errorCodeHitIds.has(r.id) ? ('error-code' as const) : undefined,
        };
      });

      if (formatted.length === 0) logSearchZeroHit('search_knowledge.rules', query);

      return toolResultText({
        query,
        searchBackend: knowledgeBase.name,
        resultCount: formatted.length,
        ...(needles.length > 0 ? { errorCodeFallback: { codes: needles, matchedCount: errorCodeHitIds.size } } : {}),
        ...minScoreNote,
        results: formatted,
      }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // search_knowledge(source="error_code") — point lookup in the error-code catalog. Every role: the
  // catalog is public reference data (Windows / MSI / Intune codes), no tenant data.
  reg.add('search_knowledge', 'error_code', defineOp({
    annotations: READ_ONLY,
    input: {
      query: z.string().min(1).max(80).describe('The code, symbol or enforcement state to explain (one value).'),
    },
    argPolicy: { query: 'text' },
    run: async (args) => {
      const result = lookupErrorCode(args.query);
      if (result.found) return toolResultText(result, MAX_RESULT_SIZE_CHARS.small);
      logSearchZeroHit('search_knowledge.error_code', args.query, { normalizedHex: result.normalizedHex });
      return toolResultText({ ...result, ...codeNamedElsewhere(result.normalizedHex, knowledgeBase) }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));

  // search_knowledge(source="docs") — semantic search over the published customer documentation.
  //
  // Registered for EVERY role, unlike the platform tools: this is public product
  // documentation (docs.autopilotmonitor.com), carries no tenant data, and a
  // normal tenant user has exactly as much business asking "how do I deploy the
  // agent" as a Global Admin. It is skipped entirely when no corpus was baked
  // into the image, so a doc-less build advertises no broken tool.
  if (docs && docs.vector.size > 0) {
    const docsIndex = docs.vector;
    reg.add('search_knowledge', 'docs', defineOp({
    annotations: READ_ONLY,
    input: {
        query: z.string().max(MAX_SEARCH_QUERY_CHARS).describe('Natural language question (e.g. "how do I deploy the agent with Intune", "where is my data stored", "which roles exist")'),
        topK: z.coerce.number().min(1).max(20).optional().default(5).describe('Number of results to return (1-20, default 5)'),
        section: z.enum(docs.sections).optional()
          .describe('Restrict to one documentation area (a top-level folder of the docs). Omit to search everything.'),
        minScore: z.coerce.number().min(0).max(1).optional().default(KNOWLEDGE_MIN_SCORE)
          .describe('Minimum similarity (0-1, default 0.25). Short keyword queries score low on all-MiniLM ' +
            'embeddings, so the default keeps the relevant-but-marginal band.'),
      },
    argPolicy: { query: 'text', topK: 'plain', section: 'plain', minScore: 'plain' },
    run: async (args) => {
        const { query, topK, section, minScore } = args;

        // Over-fetch before filtering by section — filtering a topK-sized result set
        // would otherwise return fewer than topK hits whenever the top matches sit in
        // other sections. Unlike source="rules", the cut stays: measured, taking every
        // chunk of the section let weak semantic hits push an exact heading match out,
        // because keyword hits only fill free slots.
        const fetchK = section ? topK * 4 : topK;
        const inSection = (r: SearchResult): boolean => !section || r.metadata.section === section;
        const found = await docsIndex.search(query, { topK: fetchK, minScore: Math.min(minScore, KNOWLEDGE_MIN_SCORE) });
        const { kept, note: minScoreNote } = cutAtMinScore(found.filter(inSection), minScore, KNOWLEDGE_MIN_SCORE);
        let results = kept;

        // Same rationale as search_knowledge: opaque HRESULT/Win32 tokens embed
        // poorly, and the troubleshooting pages name them verbatim.
        const needles = extractErrorCodeNeedles(query);
        const errorCodeHitIds = new Set<string>();
        if (needles.length > 0 && docsIndex.lexicalMatch) {
          const hits = docsIndex.lexicalMatch(needles);
          for (const hit of hits) errorCodeHitIds.add(hit.id);
          results = foldErrorCodeHits(results, hits);
        }

        results = results.filter(inSection).slice(0, topK);

        // Keyword fallback: exact, literal term matching to top up a short result set.
        //
        // Proper nouns embed poorly — measured on this corpus, "RealmJoin" appears in
        // 3 chunks yet scores below the semantic threshold. Fuzzy matching is the wrong
        // remedy: at a threshold low enough to surface "RealmJoin" (0.28), Fuse also
        // returns 5 hits for "SCEPman", a word that appears in the corpus zero times.
        // Literal containment has neither problem — it finds the first and returns
        // nothing for the second.
        //
        // APPENDED, never merged: these carry no cosine similarity, so semantic hits
        // keep the head of the list and keyword hits fill the tail, flagged for the
        // caller. Ranked among themselves by how many query terms they contain; the
        // share of terms is their score (rankKeywordHits).
        const keywordHitIds = new Set<string>();
        const terms = extractDistinctiveTerms(query);
        // A weak semantic head means "nothing here really matches" — measured, that
        // is where exact matches belong in front. Topping up only when the list is
        // SHORT misses this: a pasted identifier like "WOW6432Node" returns three
        // chunks at 0.29 that do not contain the word, while the one chunk that does
        // never gets considered. Measured with scripts/eval-docs-search.ts, topping up
        // only short lists loses the page in 1389 of 9813 literal calls; 0.40 finds
        // more literal pages but starts losing known items.
        const semanticIsWeak = (results[0]?.score ?? 0) < WEAK_SEMANTIC_SCORE;
        if ((results.length < topK || semanticIsWeak) && terms.length > 0 && docsIndex.lexicalMatch) {
          // lexicalMatch is ANY-of-needles, which alone is far too generous: for
          // "how do I bake sourdough bread" the single word "bake" matches "baked
          // into the image". A hit of a multi-term query needs two of its terms and
          // half of its weight, rare terms weighing more, so two common words
          // ("deployment", "backend") do not make a question about Kubernetes a hit.
          // A single-term query ("RealmJoin") still needs just that one, which is
          // the case this fallback exists for. minScore is a similarity bound and
          // leaves keyword hits alone: measured, applying it dropped correct sections.
          // A section search needs the two terms only: its semantic part is cut
          // before the section filter, so keyword hits carry much of its answer,
          // and measured, the share dropped correct sections there.
          const seen = new Set(results.map((r) => r.id));
          const fresh = rankKeywordHits(docsIndex.lexicalMatch(terms), terms, docsIndex.size, section ? 0 : KEYWORD_MIN_SHARE)
            .filter((hit) => !seen.has(hit.id) && inSection(hit));
          const merged = mergeKeywordHits(results, fresh, topK, semanticIsWeak);
          results = merged.results;
          for (const id of merged.added) keywordHitIds.add(id);
        }

        const formatted = results.map((r) => ({
          id: r.id,
          score: Math.round(r.score * 1000) / 1000,
          title: r.metadata.title,
          heading: r.metadata.heading,
          section: r.metadata.section,
          path: r.metadata.path,
          url: r.metadata.url,
          tags: r.metadata.tags,
          content: r.text,
          matchType: errorCodeHitIds.has(r.id)
            ? ('error-code' as const)
            : keywordHitIds.has(r.id)
              ? ('keyword' as const)
              : undefined,
        }));

        // Keyword hits alone mean the semantic pass found nothing at minScore: logged like an empty answer and
        // flagged, so a docs gap stays visible in the zero-hit telemetry although a few words occur somewhere.
        const keywordOnly = formatted.length > 0 && formatted.every((r) => r.matchType === 'keyword');
        if (formatted.length === 0 || keywordOnly) {
          logSearchZeroHit('search_knowledge.docs', query, { ...(section ? { section } : {}), ...(keywordOnly ? { keywordOnly: true } : {}) });
        }

        return toolResultText({
          query,
          searchBackend: docsIndex.name,
          ...(section ? { section } : {}),
          resultCount: formatted.length,
          ...(needles.length > 0 ? { errorCodeFallback: { codes: needles, matchedCount: errorCodeHitIds.size } } : {}),
          ...(keywordHitIds.size > 0 ? { keywordFallback: { used: true, added: keywordHitIds.size, scoring: KEYWORD_SCORING } } : {}),
          ...minScoreNote,
          results: formatted,
        }, MAX_RESULT_SIZE_CHARS.small);
    },
  }));
  }
}
