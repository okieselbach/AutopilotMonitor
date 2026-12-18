/**
 * Unit tests for manage_session(action="copy") (real Global Admin write): role placement, the request the copy sends
 * (dry run and token call share one body), the deadline, a 409 surfacing with the backend's hint, and the tool log
 * keeping the replacement values out. apiFetch is mocked so these run with no backend / token.
 */
import { describe, it, expect, beforeEach, vi } from 'vitest';
import { z } from 'zod';

const { apiFetchMock } = vi.hoisted(() => ({ apiFetchMock: vi.fn() }));

vi.mock('../client.js', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../client.js')>();
  return { ...actual, apiFetch: apiFetchMock };
});

import { ApiError } from '../client.js';
import { callTool, captureTools, resultText, ROLES } from './helpers/catalog-harness.js';

/** manage_session(action="copy") as a real Global Admin. */
const copy = (args: Record<string, unknown>) => callTool(ROLES.globalAdmin, 'manage_session', { action: 'copy', ...args });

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

describe('manage_session(action="copy") registration', () => {
  it('is listed for a real Global Admin only', () => {
    const manageSession = captureTools(ROLES.globalAdmin).manage_session;
    expect(manageSession).toBeDefined();
    expect(z.safeParse(manageSession.inputSchema.shape.action, 'copy').success).toBe(true);
    expect(captureTools(ROLES.globalReader)).not.toHaveProperty('manage_session');
    expect(captureTools(ROLES.tenantUser)).not.toHaveProperty('manage_session');
  });
});

describe('manage_session(action="copy")', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('POSTs the dry run with the body the copy will get again, under the long deadline', async () => {
    apiFetchMock.mockResolvedValueOnce(PLANNED);

    const result = await copy({
      sessionId: SESSION,
      targetTenantId: TARGET,
      replacements: [{ from: 'Contoso', to: 'Tatooine' }],
      timeShiftDays: 14,
      note: 'Partner demo',
    });

    const [path, init] = apiFetchMock.mock.calls[0] as [string, RequestInit];
    expect(path).toBe(`/api/global/sessions/${SESSION}/copy`);
    expect(init.method).toBe('POST');
    // The discriminator (action) selects the operation and never reaches the body.
    expect(JSON.parse(init.body as string)).toEqual({
      targetTenantId: TARGET,
      replacements: [{ from: 'Contoso', to: 'Tatooine' }],
      timeShiftDays: 14,
      note: 'Partner demo',
    });
    expect(init.signal).toBeInstanceOf(AbortSignal);
    expect(result.isError).toBeFalsy();
    expect(resultText(result)).toContain(TOKEN);
  });

  it('sends the plan token with the same body', async () => {
    apiFetchMock.mockResolvedValueOnce({ ...PLANNED, outcome: 'copied', planToken: undefined, verification: { ok: true, rowsByTable: {}, problems: [] } });

    await copy({ sessionId: SESSION, targetTenantId: TARGET, planToken: TOKEN });

    expect(JSON.parse((apiFetchMock.mock.calls[0][1] as RequestInit).body as string)).toEqual({ targetTenantId: TARGET, planToken: TOKEN });
  });

  it('turns a changed plan into an error with the hint, without echoing the replacement values', async () => {
    apiFetchMock.mockRejectedValueOnce(new ApiError(409, JSON.stringify({
      error: 'The plan token does not match: the source session or the request changed since the dry run.',
      code: 'Conflict',
      correlationId: 'corr-1',
      hint: 'Run the dry run again with this body and use its new plan token.',
    }), 'corr-1'));

    const result = await copy({
      sessionId: SESSION,
      targetTenantId: TARGET,
      replacements: [{ from: 'jdoe@contoso.com', to: 'leia.organa@tatooine.example' }],
      note: 'Story for the jdoe@contoso.com account',
      planToken: TOKEN,
    });

    expect(result.isError).toBe(true);
    const text = resultText(result);
    expect(text).toContain('The plan token does not match');
    expect(text).toContain('Run the dry run again');
    expect(text).not.toContain('jdoe@contoso.com');
  });
});
