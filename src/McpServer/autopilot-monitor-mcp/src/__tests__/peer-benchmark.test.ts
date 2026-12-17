/**
 * get_peer_benchmark: one route for every role. The tool names the tenant (?tenantId=) only when the caller
 * did, a delegated caller must name one of its tenants, and the backend's "not available" answer reads as a
 * plain statement instead of an error.
 *
 * apiFetch is mocked so these run with no backend / token.
 */
import { describe, it, expect, beforeEach, vi } from 'vitest';

const { apiFetchMock } = vi.hoisted(() => ({ apiFetchMock: vi.fn() }));

vi.mock('../client.js', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../client.js')>();
  return { ...actual, apiFetch: apiFetchMock };
});

import { ApiError, runWithCaller } from '../client.js';
import { registerAdminTools } from '../tools/admin.js';
import type { PeerBenchmarkResponse } from '../generated/wire-types.generated.js';

const TENANT = 'aaaaaaaa-0000-4000-8000-00000000000a';
const MANAGED = 'bbbbbbbb-0000-4000-8000-00000000000b';

type Handler = (args: Record<string, unknown>) => Promise<{ content: Array<{ text: string }>; isError?: boolean }>;

function handler(ga: boolean, delegated = false): Handler {
  const handlers: Record<string, Handler> = {};
  const fake = { registerTool: (name: string, _def: unknown, h: Handler) => { handlers[name] = h; } };
  registerAdminTools(fake as never, ga, ga, delegated);
  return handlers.get_peer_benchmark;
}

const RESPONSE: PeerBenchmarkResponse = {
  success: true,
  computedAtUtc: '2026-12-17T02:04:00Z',
  detailsIncluded: false,
  groups: [],
  notCompared: [{ group: 'cloud_pc', reason: 'too_few_organizations', windowDays: 60, minEnrollments: 10, ownSucceeded: 4 }],
  virtualMachineEnrollments: 0,
  viewOnly: false,
};

describe('get_peer_benchmark', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('reads the caller\'s own tenant without a tenantId and a named tenant with one', async () => {
    apiFetchMock.mockResolvedValue(RESPONSE);

    const own = await handler(false)({});
    await handler(true)({ tenantId: TENANT });

    expect(apiFetchMock.mock.calls[0][0]).toBe('/api/metrics/peer-benchmark');
    expect(apiFetchMock.mock.calls[1][0]).toBe(`/api/metrics/peer-benchmark?tenantId=${TENANT}`);
    expect(own.isError).toBeUndefined();
    expect(JSON.parse(own.content[0].text).notCompared[0].reason).toBe('too_few_organizations');
  });

  it('answers "not available" as a statement, not as an error', async () => {
    apiFetchMock.mockRejectedValueOnce(new ApiError(404, JSON.stringify({
      success: false, error: 'The peer benchmark is not available.', code: 'PeerBenchmarkNotAvailable',
    })));

    const result = await handler(true)({ tenantId: TENANT });

    expect(result.isError).toBeUndefined();
    expect(JSON.parse(result.content[0].text)).toEqual({
      available: false, message: 'The peer benchmark is not available for this organization.',
    });
  });

  it('keeps any other failure an error', async () => {
    apiFetchMock.mockRejectedValueOnce(new ApiError(404, JSON.stringify({ success: false, error: 'Not found', code: 'NotFound' })));

    const result = await handler(true)({ tenantId: TENANT });

    expect(result.isError).toBe(true);
  });

  it('a delegated caller names one of its managed tenants', async () => {
    apiFetchMock.mockResolvedValue(RESPONSE);
    const caller = { token: 't', isGlobalAdmin: false, isGlobalReader: false, upn: 'msp@contoso.com', delegatedTenantIds: [MANAGED] };

    const missing = await runWithCaller(caller, () => handler(false, true)({}));
    await runWithCaller(caller, () => handler(false, true)({ tenantId: MANAGED }));

    expect(missing.isError).toBe(true);
    expect(missing.content[0].text).toMatch(/tenantId is required/);
    expect(apiFetchMock).toHaveBeenCalledTimes(1);
    expect(apiFetchMock.mock.calls[0][0]).toBe(`/api/metrics/peer-benchmark?tenantId=${MANAGED}`);
  });
});
