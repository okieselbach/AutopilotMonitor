/**
 * manage_session(action="annotate"): an omitted field stays, null clears it, both cleared delete.
 *
 * The backend PUT replaces the whole lane and deletes it when both fields are empty; the portal's
 * form always sends both. The operation therefore reads the current platform annotation when a
 * call names one field only, and refuses a call that names neither, which would otherwise delete
 * the annotation as a side effect. The handler runs for real against a stubbed fetch.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { captureTools, resultText, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };
const SESSION = 'e259c121-1234-4abc-9def-0123456789ab';
const TENANT = 'a1b2c3d4-e5f6-4890-abcd-ef1234567890';
const LANE_PATH = `/api/sessions/${SESSION}/annotations/globaladmin`;

interface SentRequest { method: string; path: string; search: string; body?: unknown }

/** Serves the session's annotations on GET and echoes a stored annotation on PUT; returns the requests. */
function stubBackend(stored: Array<Record<string, unknown>>): SentRequest[] {
  const sent: SentRequest[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const u = new URL(String(url));
    const method = (init?.method ?? 'GET').toUpperCase();
    const body = typeof init?.body === 'string' ? JSON.parse(init.body) as unknown : undefined;
    sent.push({ method, path: u.pathname, search: u.search, body });
    const answer = method === 'GET'
      ? { success: true, sessionId: SESSION, tenantId: TENANT, annotations: stored, writableLanes: ['globaladmin'] }
      : { success: true, annotation: { lane: 'globaladmin', ...(body as object) } };
    return { ok: true, status: 200, json: async () => answer, text: async () => JSON.stringify(answer) } as unknown as Response;
  }));
  return sent;
}

async function annotate(args: Record<string, unknown>): Promise<ToolCallResult> {
  const { handler, inputSchema } = captureTools(ROLES.globalAdmin).manage_session;
  return runWithCaller(GA, () => handler(inputSchema.parse({ action: 'annotate', sessionId: SESSION, ...args })));
}

/** The platform lane plus another lane, whose note must never leak into the platform one. */
const STORED = [
  { lane: 'operator', note: 'operator lane note' },
  { lane: 'globaladmin', verdict: 'inconclusive', note: 'wifi switch during ESP' },
];

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('manage_session(action="annotate")', () => {
  it('refuses a call without verdict and note before any backend call', async () => {
    const sent = stubBackend(STORED);

    const result = await annotate({});

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain('Pass verdict and/or note');
    expect(sent).toHaveLength(0);
  });

  it('keeps the stored note when only the verdict is set', async () => {
    const sent = stubBackend(STORED);

    const result = await annotate({ verdict: 'root_cause_confirmed' });

    expect(result.isError, resultText(result)).toBeFalsy();
    expect(sent.map((r) => `${r.method} ${r.path}`)).toEqual([
      `GET /api/sessions/${SESSION}/annotations`,
      `PUT ${LANE_PATH}`,
    ]);
    expect(sent[1].body).toEqual({ verdict: 'root_cause_confirmed', note: 'wifi switch during ESP' });
  });

  it('keeps the stored verdict when only the note is cleared', async () => {
    const sent = stubBackend(STORED);

    await annotate({ note: null });

    expect(sent[1].body).toEqual({ verdict: 'inconclusive' });
  });

  it('deletes with both cleared, without reading first', async () => {
    const sent = stubBackend(STORED);

    await annotate({ verdict: null, note: null });

    expect(sent.map((r) => r.method)).toEqual(['PUT']);
    expect(sent[0].body).toEqual({});
  });

  it('replaces both when both are given, without reading first', async () => {
    const sent = stubBackend(STORED);

    await annotate({ verdict: 'analysis_wrong', note: 'a different cause' });

    expect(sent.map((r) => r.method)).toEqual(['PUT']);
    expect(sent[0].body).toEqual({ verdict: 'analysis_wrong', note: 'a different cause' });
  });

  it('writes only the given field when the session has no platform annotation yet', async () => {
    const sent = stubBackend([{ lane: 'operator', note: 'operator lane note' }]);

    await annotate({ verdict: 'inconclusive' });

    expect(sent[1].body).toEqual({ verdict: 'inconclusive' });
  });

  it('reads and writes in the tenant it is given', async () => {
    const sent = stubBackend(STORED);

    await annotate({ tenantId: TENANT, note: 'checked again' });

    expect(sent.map((r) => r.search)).toEqual([`?tenantId=${TENANT}`, `?tenantId=${TENANT}`]);
    expect(sent[1].body).toEqual({ verdict: 'inconclusive', note: 'checked again' });
  });
});
