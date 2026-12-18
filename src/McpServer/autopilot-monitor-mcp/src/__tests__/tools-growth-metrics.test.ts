/**
 * Unit tests for get_metrics(metric="growth"): platform roles only, and every argument reaches the backend
 * query, so the join of signups, counters and daily usage rows stays server-side.
 *
 * apiFetch is mocked so these run with no backend / token.
 */
import { describe, it, expect, beforeEach, vi } from 'vitest';
import { z } from 'zod';

const { apiFetchMock } = vi.hoisted(() => ({ apiFetchMock: vi.fn() }));

vi.mock('../client.js', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../client.js')>();
  return { ...actual, apiFetch: apiFetchMock };
});

import type { CatalogContext } from '../tools/catalog.js';
import { callTool, captureTools, ROLES } from './helpers/catalog-harness.js';

/** get_metrics(metric="growth") as a Global Admin. */
const growth = (args: Record<string, unknown>) => callTool(ROLES.globalAdmin, 'get_metrics', { metric: 'growth', ...args });

function offersGrowth(role: Partial<CatalogContext>): boolean {
  const tool = captureTools(role).get_metrics;
  return tool !== undefined && z.safeParse(tool.inputSchema.shape.metric, 'growth').success;
}

const params = (path: string) => new URLSearchParams(path.slice(path.indexOf('?') + 1));

describe('get_metrics(metric="growth") — registration', () => {
  it('is listed for Global Admins and Global Readers only', () => {
    expect(offersGrowth(ROLES.globalAdmin)).toBe(true);
    expect(offersGrowth(ROLES.globalReader)).toBe(true);
    expect(offersGrowth(ROLES.tenantUser)).toBe(false);
  });
});

describe('get_metrics(metric="growth") — request', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('forwards days, timeZone and includeTenants to the growth route', async () => {
    apiFetchMock.mockResolvedValueOnce({ windowDays: 90 });

    await growth({ days: 90, timeZone: 'Europe/Berlin', includeTenants: true });

    const path = apiFetchMock.mock.calls[0][0] as string;
    expect(path.startsWith('/api/global/metrics/growth?')).toBe(true);
    const q = params(path);
    expect(q.get('days')).toBe('90');
    expect(q.get('timeZone')).toBe('Europe/Berlin');
    expect(q.get('includeTenants')).toBe('true');
  });

  it('sends the excluded tenants as one comma-separated parameter', async () => {
    apiFetchMock.mockResolvedValueOnce({ windowDays: 30, excludedTenants: 2 });
    const ids = ['aaaaaaaa-0000-4000-8000-000000000000', 'bbbbbbbb-0000-4000-8000-000000000000'];

    await growth({ excludeTenantIds: ids });

    const q = params(apiFetchMock.mock.calls[0][0] as string);
    expect(q.getAll('excludeTenantIds')).toEqual([ids.join(',')]);
  });

  it('leaves unset arguments to the backend defaults', async () => {
    apiFetchMock.mockResolvedValueOnce({ windowDays: 30 });

    await growth({});

    expect(apiFetchMock.mock.calls[0][0]).toBe('/api/global/metrics/growth');
  });
});
