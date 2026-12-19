/**
 * Unit tests for get_session(view="export") (real Global Admin, own tenant only): role placement, the ticket request,
 * the absolute download URL, the refusal of a tenantId, and a 404 for a session of another tenant surfacing with the
 * backend's copy hint. apiFetch is mocked so these run with no backend / token.
 */
import { describe, it, expect, beforeEach, vi } from 'vitest';
import { z } from 'zod';

const { apiFetchMock } = vi.hoisted(() => ({ apiFetchMock: vi.fn() }));

vi.mock('../client.js', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../client.js')>();
  return { ...actual, apiFetch: apiFetchMock };
});

import { ApiError } from '../client.js';
import { API_BASE_URL } from '../config.js';
import { callTool, captureTools, resultText, ROLES } from './helpers/catalog-harness.js';

const SESSION = '0b6f7a37-1111-4d61-9c93-0aa111111111';
const TENANT = '6a6a35a2-30b2-4f2f-9a1b-6d9f1a2b3c4d';
const RELATIVE_URL = '/api/global/session-exports/download?t=dGVzdC10aWNrZXQ%3D';

const TICKET = {
  success: true,
  url: RELATIVE_URL,
  expiresAt: '2026-12-19T12:40:00Z',
  tenantId: TENANT,
  sessionId: SESSION,
  fileName: `session-export_${SESSION}.json.gz`,
};

const exportView = (args: Record<string, unknown>) => callTool(ROLES.globalAdmin, 'get_session', { view: 'export', ...args });

describe('get_session(view="export") registration', () => {
  it('is offered to a real Global Admin only', () => {
    const viewOf = (role: (typeof ROLES)[keyof typeof ROLES]) => captureTools(role).get_session.inputSchema.shape.view;
    expect(z.safeParse(viewOf(ROLES.globalAdmin), 'export').success).toBe(true);
    for (const role of [ROLES.globalReader, ROLES.tenantAdmin, ROLES.tenantUser, ROLES.delegated]) {
      expect(z.safeParse(viewOf(role), 'export').success).toBe(false);
      expect(captureTools(role).get_session.description).not.toContain('export');
    }
  });
});

describe('get_session(view="export")', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('POSTs the ticket route of the session and answers with an absolute download URL', async () => {
    apiFetchMock.mockResolvedValueOnce(TICKET);

    const result = await exportView({ sessionId: SESSION });

    const [path, init] = apiFetchMock.mock.calls[0] as [string, RequestInit];
    expect(path).toBe(`/api/global/sessions/${SESSION}/export-ticket`);
    expect(init.method).toBe('POST');
    expect(result.isError).toBeFalsy();
    const body = JSON.parse(resultText(result).split('\n')[0]) as Record<string, unknown>;
    expect(body).toMatchObject({ sessionId: SESSION, tenantId: TENANT, fileName: TICKET.fileName, expiresAt: TICKET.expiresAt });
    expect(body.downloadUrl).toBe(`${API_BASE_URL}${RELATIVE_URL}`);
  });

  it('refuses a tenantId before any backend call: only sessions of the own tenant are exported', async () => {
    const result = await exportView({ sessionId: SESSION, tenantId: TENANT });

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain('tenantId');
    expect(apiFetchMock).not.toHaveBeenCalled();
  });

  it('surfaces the 404 for a session of another tenant with the copy hint', async () => {
    apiFetchMock.mockRejectedValueOnce(new ApiError(404, JSON.stringify({
      error: `Session ${SESSION} was not found in your own tenant; only sessions of your own tenant are exported.`,
      code: 'NotFound',
      correlationId: 'corr-1',
      hint: 'For a session of another tenant, copy it into your own tenant first with manage_session(action="copy"), then export the copy.',
    }), 'corr-1'));

    const result = await exportView({ sessionId: SESSION });

    expect(result.isError).toBe(true);
    expect(resultText(result)).toContain('manage_session(action="copy")');
  });
});
