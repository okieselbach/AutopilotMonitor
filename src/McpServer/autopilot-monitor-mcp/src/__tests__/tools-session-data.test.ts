/**
 * Unit tests for session_data (real Global Admin write): role placement, the request the copy sends (dry run and
 * token call share one body), the deadline, a 409 surfacing with the backend's hint, and the tool log keeping the
 * replacement values out. apiFetch is mocked so these run with no backend / token.
 */
import { describe, it, expect, beforeEach, vi } from 'vitest';

const { apiFetchMock } = vi.hoisted(() => ({ apiFetchMock: vi.fn() }));

vi.mock('../client.js', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../client.js')>();
  return { ...actual, apiFetch: apiFetchMock };
});

import { ApiError } from '../client.js';
import { registerAdminTools } from '../tools/admin.js';

type Handler = (args: Record<string, unknown>) => Promise<{ content: Array<{ text: string }>; isError?: boolean }>;

function captureToolHandlers(ga: boolean, strictGa: boolean): Record<string, Handler> {
  const handlers: Record<string, Handler> = {};
  const fake = { registerTool: (name: string, _def: unknown, handler: Handler) => { handlers[name] = handler; } };
  registerAdminTools(fake as never, ga, strictGa, false);
  return handlers;
}

const SESSION = '0b6f7a37-2222-4d61-9c93-0aa222222222';
const TARGET = '7b7b46b3-41c3-4a3a-8b2c-7e0a2b3c4d5e';
const TOKEN = `v1.0b6f7a37-1111-4d61-9c93-0aa111111111.${'a'.repeat(64)}`;

const PLANNED = {
  outcome: 'planned',
  message: 'Dry run: nothing was written.',
  planToken: TOKEN,
  newSessionId: '0b6f7a37-1111-4d61-9c93-0aa111111111',
  sourceTenantId: '6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d',
  sourceSessionId: SESSION,
  targetTenantId: TARGET,
  targetDomain: 'tatooine.example',
  scrub: true,
  timeShiftDays: 0,
  inventoryCounters: 3,
  durationMs: 840,
};

describe('session_data registration', () => {
  it('is listed for a real Global Admin only', () => {
    expect(captureToolHandlers(true, true)).toHaveProperty('session_data');
    expect(captureToolHandlers(true, false)).not.toHaveProperty('session_data');
    expect(captureToolHandlers(false, false)).not.toHaveProperty('session_data');
  });
});

describe('session_data action=copy', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('POSTs the dry run with the body the copy will get again, under the long deadline', async () => {
    apiFetchMock.mockResolvedValueOnce(PLANNED);

    const result = await captureToolHandlers(true, true).session_data({
      action: 'copy',
      sessionId: SESSION,
      targetTenantId: TARGET,
      replacements: [{ from: 'Contoso', to: 'Tatooine' }],
      timeShiftDays: 14,
      note: 'Partner demo',
    });

    const [path, init] = apiFetchMock.mock.calls[0] as [string, RequestInit];
    expect(path).toBe(`/api/global/sessions/${SESSION}/copy`);
    expect(init.method).toBe('POST');
    expect(JSON.parse(init.body as string)).toEqual({
      targetTenantId: TARGET,
      replacements: [{ from: 'Contoso', to: 'Tatooine' }],
      timeShiftDays: 14,
      note: 'Partner demo',
    });
    expect(init.signal).toBeInstanceOf(AbortSignal);
    expect(result.isError).toBeFalsy();
    expect(result.content[0].text).toContain(TOKEN);
  });

  it('sends the plan token with the same body', async () => {
    apiFetchMock.mockResolvedValueOnce({ ...PLANNED, outcome: 'copied', planToken: undefined, verification: { ok: true, rowsByTable: {}, problems: [] } });

    await captureToolHandlers(true, true).session_data({ action: 'copy', sessionId: SESSION, targetTenantId: TARGET, planToken: TOKEN });

    expect(JSON.parse((apiFetchMock.mock.calls[0][1] as RequestInit).body as string)).toEqual({ targetTenantId: TARGET, planToken: TOKEN });
  });

  it('turns a changed plan into an error with the hint, without echoing the replacement values', async () => {
    apiFetchMock.mockRejectedValueOnce(new ApiError(409, JSON.stringify({
      error: 'The plan token does not match: the source session or the request changed since the dry run.',
      code: 'Conflict',
      correlationId: 'corr-1',
      hint: 'Run the dry run again with this body and use its new plan token.',
    }), 'corr-1'));

    const result = await captureToolHandlers(true, true).session_data({
      action: 'copy',
      sessionId: SESSION,
      targetTenantId: TARGET,
      replacements: [{ from: 'jdoe@contoso.com', to: 'leia.organa@tatooine.example' }],
      note: 'Story for the jdoe@contoso.com account',
      planToken: TOKEN,
    });

    expect(result.isError).toBe(true);
    const text = result.content[0].text;
    expect(text).toContain('The plan token does not match');
    expect(text).toContain('Run the dry run again');
    expect(text).not.toContain('jdoe@contoso.com');
  });
});
