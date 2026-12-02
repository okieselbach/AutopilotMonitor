/**
 * Unit tests for the maintenance tools (D-460): get_maintenance_tasks (platform read) and run_maintenance (real Global
 * Admin write) — role placement, request shapes, the 202 answer naming its runId, and a 409 surfacing as an error with
 * the backend's hint and wait. apiFetch is mocked so these run with no backend / token.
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

const QUEUED = {
  message: 'Maintenance run queued',
  runId: '4f6c0a52b3e14b2c9d0a7e3f1c2b5a6d',
  triggeredBy: 'admin@contoso.com',
  triggeredAt: '2026-12-02T09:30:05Z',
  tasks: ['aggregateMetrics', 'platformStats'],
};

describe('maintenance tool registration', () => {
  it('lists the catalog for the platform roles and queues runs for a real Global Admin only', () => {
    const ga = captureToolHandlers(true, true);
    const reader = captureToolHandlers(true, false);
    const tenant = captureToolHandlers(false, false);

    expect(ga).toHaveProperty('get_maintenance_tasks');
    expect(reader).toHaveProperty('get_maintenance_tasks');
    expect(tenant).not.toHaveProperty('get_maintenance_tasks');
    expect(ga).toHaveProperty('run_maintenance');
    expect(reader).not.toHaveProperty('run_maintenance');
    expect(tenant).not.toHaveProperty('run_maintenance');
  });
});

describe('get_maintenance_tasks', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('GETs the task overview', async () => {
    apiFetchMock.mockResolvedValueOnce({ runActive: false, tasks: [] });

    const result = await captureToolHandlers(true, false).get_maintenance_tasks({});

    expect(apiFetchMock).toHaveBeenCalledTimes(1);
    expect(apiFetchMock.mock.calls[0][0]).toBe('/api/maintenance/tasks');
    expect(apiFetchMock.mock.calls[0][1]).toBeUndefined();
    expect(result.isError).toBeFalsy();
  });
});

describe('run_maintenance', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('POSTs the named tasks and answers with the runId and where to read the outcome', async () => {
    apiFetchMock.mockResolvedValueOnce(QUEUED);

    const result = await captureToolHandlers(true, true).run_maintenance({ tasks: ['platformStats', 'aggregateMetrics'] });

    const [path, init] = apiFetchMock.mock.calls[0] as [string, RequestInit];
    expect(path).toBe('/api/maintenance/trigger');
    expect(init.method).toBe('POST');
    expect(JSON.parse(init.body as string)).toEqual({ tasks: ['platformStats', 'aggregateMetrics'], all: false });
    const text = result.content[0].text;
    expect(text).toContain(`Queued as run ${QUEUED.runId}`);
    expect(text).toContain('get_maintenance_tasks');
    expect(result.isError).toBeFalsy();
  });

  it('passes all and the date through, so the backend resolves and checks them', async () => {
    apiFetchMock.mockResolvedValueOnce({ ...QUEUED, targetDate: '2026-11-30' });

    await captureToolHandlers(true, true).run_maintenance({ all: true, date: '2026-11-30' });

    const init = apiFetchMock.mock.calls[0][1] as RequestInit;
    expect(JSON.parse(init.body as string)).toEqual({ all: true, date: '2026-11-30' });
  });

  it('turns a 409 into an error that carries the hint and the wait', async () => {
    apiFetchMock.mockRejectedValueOnce(new ApiError(409, JSON.stringify({
      error: 'A maintenance run is active.',
      code: 'Conflict',
      correlationId: 'corr-1',
      hint: 'Request the run again once it has finished; GET maintenance/tasks shows the task it is on.',
      retryAfterSeconds: 120,
    }), 'corr-1', '120'));

    const result = await captureToolHandlers(true, true).run_maintenance({ all: true });

    expect(result.isError).toBe(true);
    const text = result.content[0].text;
    expect(text).toContain('A maintenance run is active.');
    expect(text).toContain('Request the run again once it has finished');
    expect(text).toContain('120 s');
  });
});
