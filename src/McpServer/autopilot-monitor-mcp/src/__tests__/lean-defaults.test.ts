/**
 * The lean-by-default result contract (perf audit 2026-09-02): compact JSON, a 50-row first
 * page, the payload-less event projections unless a caller asks for the payload, the summary's
 * `data.<key>` slices, and the row-based auto-exhaust budget that keeps scan coverage constant
 * across page sizes.
 *
 * Pure unit tests: fetch is stubbed and the registered tool handlers are invoked directly.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import {
  runWithCaller,
  wantsPrettyJson,
  DEFAULT_FIRST_PAGE_SIZE,
  DEFAULT_SCAN_BUDGET,
  DEFAULT_SCAN_ROW_BUDGET,
  MAX_SCAN_PAGES,
  scanBudgetForPageSize,
} from '../client.js';
import {
  LEAN_EVENT_FIELDS,
  LEAN_RAW_EVENT_FIELDS,
  SUMMARY_EVENT_FIELDS,
  stringifyResult,
  toolResultText,
} from '../tools/shared.js';
import { callTool, resultText, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';
const GA = { token: 'ga', isGlobalAdmin: true };

/** One call of a Global Admin's tool, as that caller. */
function call(tool: string, args: Record<string, unknown>): Promise<ToolCallResult> {
  return runWithCaller(GA, () => callTool(ROLES.globalAdmin, tool, args));
}
const timeline = (args: Record<string, unknown>) => call('query_events', { mode: 'timeline', ...args });
const rawEvents = (args: Record<string, unknown>) => call('query_events', { mode: 'raw', ...args });
const sessionSummary = (args: Record<string, unknown>) => call('get_session', { view: 'summary', ...args });

/** Stub fetch; capture every URL (decoded, so `fields=` lists read as written) and answer with an empty page. */
function stubFetchCapture(body: Record<string, unknown> = { success: true, events: [], count: 0 }): { urls: string[] } {
  const urls: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    urls.push(decodeURIComponent(String(url)));
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  return { urls };
}

afterEach(() => vi.unstubAllGlobals());

/** Parsed JSON body of a tool result: its first content block (a first page carries the notes as a second block). */
function resultJson(r: ToolCallResult): Record<string, unknown> {
  return JSON.parse(resultText(r)) as Record<string, unknown>;
}

describe('first-page defaults', () => {
  it('query_events(mode="timeline") sends the lean projection and the 50-row page on a first-page call, and says so in-band', async () => {
    const { urls } = stubFetchCapture();

    const result = await timeline({ sessionId: SESSION });

    expect(urls).toHaveLength(1);
    expect(urls[0]).toContain(`fields=${LEAN_EVENT_FIELDS}`);
    expect(urls[0]).toContain(`pageSize=${DEFAULT_FIRST_PAGE_SIZE}`);
    expect(urls[0]).not.toContain('fields=data');
    // The omission is announced in the result, with the argument that brings the payload back.
    const body = resultJson(result);
    expect(body.omittedFields).toEqual(['data']);
    expect(String(body.omittedNote)).toContain(`fields="${LEAN_EVENT_FIELDS},data"`);
    expect(String(body.omittedNote)).toContain('data.<key>');
  });

  it('a FILTERED query_events(mode="timeline") read stays complete: no projection, no omission marker', async () => {
    // Usage telemetry: filtered reads target specific events and want their payload about half the
    // time (and operator tooling reads data.msiDownloadUrl after an eventType filter).
    const { urls } = stubFetchCapture();

    const result = await timeline({ sessionId: SESSION, eventType: 'ime_agent_version' });

    expect(urls).toHaveLength(1);
    expect(urls[0]).not.toContain('fields=');
    expect(urls[0]).toContain('eventType=ime_agent_version');
    expect(urls[0]).toContain(`pageSize=${DEFAULT_FIRST_PAGE_SIZE}`);
    expect(resultJson(result)).not.toHaveProperty('omittedFields');
  });

  it('a FILTERED query_events(mode="raw") read stays complete: no projection, no omission marker', async () => {
    const { urls } = stubFetchCapture();

    const result = await rawEvents({ sessionId: SESSION, source: 'RealmJoin' });

    expect(urls).toHaveLength(1);
    expect(urls[0]).not.toContain('fields=');
    expect(resultJson(result)).not.toHaveProperty('omittedFields');
  });

  it('query_events(mode="timeline") forwards an explicit projection verbatim (payload on request) without the omission marker', async () => {
    const { urls } = stubFetchCapture();

    const result = await timeline({ sessionId: SESSION, fields: 'eventType,data.errorCode' });

    expect(urls[0]).toContain('fields=eventType,data.errorCode');
    expect(urls[0]).not.toContain(LEAN_EVENT_FIELDS);
    expect(resultJson(result)).not.toHaveProperty('omittedFields');
  });

  it('a continuation without fields keeps the projection and page size the nextLink carries', async () => {
    const { urls } = stubFetchCapture();
    const nextLink = `/api/sessions/${SESSION}/events?pageSize=200&continuation=abc&fields=eventType`;

    const result = await timeline({ sessionId: SESSION, continuation: nextLink });

    expect(urls[0]).toContain('pageSize=200');
    expect(urls[0]).toContain('fields=eventType');
    expect(urls[0]).not.toContain(LEAN_EVENT_FIELDS);
    expect(resultJson(result)).not.toHaveProperty('omittedFields');
  });

  it('query_events(mode="raw") sends every column but DataJson and the 50-row page by default, and says so in-band', async () => {
    const { urls } = stubFetchCapture();

    const result = await rawEvents({ sessionId: SESSION });

    expect(urls).toHaveLength(1);
    expect(urls[0]).toContain(`fields=${LEAN_RAW_EVENT_FIELDS}`);
    expect(urls[0]).not.toContain('DataJson');
    expect(urls[0]).toContain(`pageSize=${DEFAULT_FIRST_PAGE_SIZE}`);
    const body = resultJson(result);
    expect(body.omittedFields).toEqual(['DataJson']);
    expect(String(body.omittedNote)).toContain(',DataJson"');
  });

  it('get_session(view="summary") fetches the timeline with the data.<key> slice projection', async () => {
    const { urls } = stubFetchCapture({
      success: true,
      session: { sessionId: SESSION, tenantId: 't', status: 'Succeeded', startedAt: '2026-09-01T00:00:00Z' },
      events: [],
      results: [],
      annotations: [],
      count: 0,
    });

    await sessionSummary({ sessionId: SESSION });

    const eventsUrl = urls.find((u) => u.includes(`/api/sessions/${SESSION}/events`));
    expect(eventsUrl).toBeDefined();
    expect(eventsUrl).toContain(`fields=${SUMMARY_EVENT_FIELDS}`);
    expect(eventsUrl).not.toContain('pageSize=');
    // The guards' payload keys travel as slices, never the whole payload.
    expect(SUMMARY_EVENT_FIELDS.split(',')).not.toContain('data');
    expect(SUMMARY_EVENT_FIELDS).toContain('data.rejectedSourceTimestamp');
    // The error-code keys and their enriched siblings travel as slices too (errorCode/errorText).
    expect(SUMMARY_EVENT_FIELDS.split(',')).toEqual(expect.arrayContaining(['data.errorCode', 'data.errorCodeInfo', 'data.hresultSymbol', 'data.exitCodeInfo']));
    // The coverage block's payload keys travel as slices too (session-coverage.ts).
    expect(SUMMARY_EVENT_FIELDS.split(',')).toEqual(expect.arrayContaining(['data.firstSkippedPattern', 'data.bootToAgentStartSeconds', 'data.collector', 'data.skippedByReason']));
  });

  it('get_session(view="summary") places coverage right after overview, then the headline, and reports gaps', async () => {
    stubFetchCapture({
      success: true,
      session: { sessionId: SESSION, tenantId: 't', status: 'Succeeded', startedAt: '2026-09-01T00:00:00Z' },
      events: [
        { eventType: 'agent_started', severity: 'Info', timestamp: '2026-09-01T00:00:05Z', data: {} },
        { eventType: 'ime_tracker_degraded', severity: 'Warning', timestamp: '2026-09-01T00:10:00Z', data: { file: 'AppWorkload.log', lineBudgetBreaks: 1, firstSkippedPattern: 'IME-NO-ACTION' } },
      ],
      results: [],
      annotations: [],
      count: 0,
    });

    const result = await sessionSummary({ sessionId: SESSION });
    const body = resultJson(result);
    expect(Object.keys(body).slice(0, 4)).toEqual(['overview', 'coverage', 'headline', 'keyEvents']);
    const coverage = body.coverage as { imeTracker: { degraded: boolean }; gaps: string[]; window: { observedFrom: string } };
    expect(coverage.window.observedFrom).toBe('2026-09-01T00:00:05Z');
    expect(coverage.imeTracker.degraded).toBe(true);
    expect(coverage.gaps).toEqual([expect.stringContaining('IME-NO-ACTION')]);
  });
});

describe('result serialization', () => {
  const payload = { sessions: [{ id: 1, tags: ['a', 'b'] }], nested: { deep: { x: null } } };

  it('tool results are compact JSON (no indentation whitespace) by default', () => {
    const text = toolResultText(payload, 1000).content[0].text;
    expect(text).toBe(JSON.stringify(payload));
    expect(text).not.toContain('\n');
    expect(stringifyResult(payload)).toBe(text);
  });

  it('a caller that opted in via X-MCP-Pretty gets indented JSON for the same payload', () => {
    const text = runWithCaller({ ...GA, prettyJson: true }, () => toolResultText(payload, 1000).content[0].text);
    expect(text).toBe(JSON.stringify(payload, null, 2));
    // The opt-in is scoped to that caller's async context — the next caller is compact again.
    expect(runWithCaller(GA, () => stringifyResult(payload))).toBe(JSON.stringify(payload));
  });

  it('accepts "1" and "true" (any case) as the header opt-in and nothing else', () => {
    expect(wantsPrettyJson('1')).toBe(true);
    expect(wantsPrettyJson('true')).toBe(true);
    expect(wantsPrettyJson(' TRUE ')).toBe(true);
    expect(wantsPrettyJson(['1'])).toBe(true);
    expect(wantsPrettyJson('0')).toBe(false);
    expect(wantsPrettyJson('yes')).toBe(false);
    expect(wantsPrettyJson(undefined)).toBe(false);
  });
});

describe('scan budget', () => {
  it('keeps the row coverage constant across page sizes, within the page caps', () => {
    expect(scanBudgetForPageSize(DEFAULT_FIRST_PAGE_SIZE).maxPages).toBe(DEFAULT_SCAN_ROW_BUDGET / DEFAULT_FIRST_PAGE_SIZE);
    expect(scanBudgetForPageSize(200).maxPages).toBe(DEFAULT_SCAN_BUDGET.maxPages);
    expect(scanBudgetForPageSize(1000).maxPages).toBe(DEFAULT_SCAN_BUDGET.maxPages);
    expect(scanBudgetForPageSize(10).maxPages).toBe(MAX_SCAN_PAGES);
    expect(scanBudgetForPageSize(50).wallClockMs).toBe(DEFAULT_SCAN_BUDGET.wallClockMs);
  });
});
