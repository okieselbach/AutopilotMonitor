/**
 * Unit tests for the tenant-config surface (get_tenants views config / config_schema /
 * config_backups, manage_tenant_config actions update / revert):
 *  - the redacted-view pin: get_tenants(view="config") must ALWAYS request ?view=redacted
 *    (this is the guard that keeps clear-text webhook/SAS secrets out of model
 *    context — the backend serves a GA the full secrets without it)
 *  - request shapes of the mutating operations (method, body, path encoding)
 *  - GUID validation on tenantId (path-traversal guard)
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

import { captureTools, ROLES } from './helpers/catalog-harness.js';
import { TenantGuidSchema } from '../tools/shared.js';
import type { CatalogContext } from '../tools/catalog.js';

const TENANT = 'a1b2c3d4-e5f6-7890-abcd-ef1234567890';

const getTenants = (args: Record<string, unknown>) => captureTools(ROLES.globalAdmin).get_tenants.handler(args);
const manageConfig = (args: Record<string, unknown>) => captureTools(ROLES.globalAdmin).manage_tenant_config.handler(args);

/** The role lists the tool and its discriminator offers the operation. */
function offers(role: Partial<CatalogContext>, tool: string, discriminator: string, op: string): boolean {
  const t = captureTools(role)[tool];
  return t !== undefined && z.safeParse(t.inputSchema.shape[discriminator], op).success;
}

describe('tenant-config operation registration', () => {
  it('every config operation exists for a strict Global Admin only', () => {
    const operations: Array<[tool: string, discriminator: string, op: string]> = [
      ['get_tenants', 'view', 'config'], ['get_tenants', 'view', 'config_schema'], ['get_tenants', 'view', 'config_backups'],
      ['manage_tenant_config', 'action', 'update'], ['manage_tenant_config', 'action', 'revert'],
    ];
    for (const [tool, discriminator, op] of operations) {
      const name = `${tool}(${discriminator}="${op}")`;
      expect(offers(ROLES.globalAdmin, tool, discriminator, op), `${name} missing for GA`).toBe(true);
      expect(offers(ROLES.globalReader, tool, discriminator, op), `${name} must be hidden from a Global Reader`).toBe(false);
      expect(offers(ROLES.tenantUser, tool, discriminator, op), `${name} must be hidden from a tenant user`).toBe(false);
    }
  });
});

describe('get_tenants(view="config") — forced redaction pin', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('always requests ?view=redacted — secrets must never reach model context', async () => {
    apiFetchMock.mockResolvedValueOnce({ tenantId: TENANT, teamsWebhookUrl: '***REDACTED***' });
    await getTenants({ view: 'config', tenantId: TENANT });

    expect(apiFetchMock).toHaveBeenCalledTimes(1);
    const path = apiFetchMock.mock.calls[0][0] as string;
    expect(path).toBe(`/api/config/${TENANT}?view=redacted`);
  });

  it('asks for the stored row — the read that checks manage_tenant_config(action="update") must not come from an instance cache', async () => {
    apiFetchMock.mockResolvedValueOnce({ tenantId: TENANT });
    await getTenants({ view: 'config', tenantId: TENANT });

    expect(apiFetchMock.mock.calls[0][1]).toEqual({ headers: { 'X-Tenant-Config': 'stored' } });
  });
});

describe('get_tenants(view="config_schema") — request shape', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('GETs the tenant-independent fields-schema endpoint', async () => {
    apiFetchMock.mockResolvedValueOnce({ count: 90, fields: [] });
    await getTenants({ view: 'config_schema' });

    expect(apiFetchMock).toHaveBeenCalledTimes(1);
    expect(apiFetchMock.mock.calls[0][0]).toBe('/api/config/fields-schema');
  });
});

describe('manage_tenant_config(action="update") — request shape', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('PATCHes the fields endpoint with { fields, reason }', async () => {
    apiFetchMock.mockResolvedValueOnce({ success: true, appliedFields: ['DataRetentionDays'], backupId: 'b1' });
    await manageConfig({
      action: 'update',
      tenantId: TENANT,
      fields: { dataRetentionDays: 90 },
      reason: 'retention bump',
    });

    const [path, options] = apiFetchMock.mock.calls[0] as [string, RequestInit];
    expect(path).toBe(`/api/config/${TENANT}/fields`);
    expect(options.method).toBe('PATCH');
    expect(JSON.parse(options.body as string)).toEqual({
      fields: { dataRetentionDays: 90 },
      reason: 'retention bump',
    });
  });
});

describe('manage_tenant_config(action="revert") — request shape', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('POSTs the revert endpoint; includeProtectedFields defaults to false', async () => {
    apiFetchMock.mockResolvedValueOnce({ success: true });
    await manageConfig({
      action: 'revert',
      tenantId: TENANT,
      backupId: '20260910T000000Z_abcd1234',
      reason: 'undo bad change',
    });

    const [path, options] = apiFetchMock.mock.calls[0] as [string, RequestInit];
    expect(path).toBe(`/api/config/${TENANT}/revert`);
    expect(options.method).toBe('POST');
    expect(JSON.parse(options.body as string)).toEqual({
      backupId: '20260910T000000Z_abcd1234',
      includeProtectedFields: false,
      reason: 'undo bad change',
    });
  });

  it('passes backupId and an explicit includeProtectedFields through', async () => {
    apiFetchMock.mockResolvedValueOnce({ success: true });
    await manageConfig({
      action: 'revert',
      tenantId: TENANT,
      backupId: '0001_abcd1234',
      includeProtectedFields: true,
      reason: 'full restore incl. plan',
    });

    const body = JSON.parse((apiFetchMock.mock.calls[0][1] as RequestInit).body as string);
    expect(body.backupId).toBe('0001_abcd1234');
    expect(body.includeProtectedFields).toBe(true);
  });
});

describe('get_tenants(view="config_backups") — request shape', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('GETs the backups endpoint; there is no limit to pass, the backend keeps two snapshots', async () => {
    apiFetchMock.mockResolvedValue({ tenantId: TENANT, backups: [] });

    await getTenants({ view: 'config_backups', tenantId: TENANT });
    expect(apiFetchMock.mock.calls[0][0]).toBe(`/api/config/${TENANT}/backups`);

    const limited = await getTenants({ view: 'config_backups', tenantId: TENANT, max: 5 });
    expect(limited.isError).toBe(true);
    expect(apiFetchMock).toHaveBeenCalledTimes(1);
  });
});

describe('tenantId GUID validation (path-traversal guard)', () => {
  it('TenantGuidSchema rejects traversal / garbage values', () => {
    for (const bad of ['../admin/foo', 'not-a-guid', '', `${TENANT}/extra`]) {
      expect(TenantGuidSchema.safeParse(bad).success, `"${bad}" must be rejected`).toBe(false);
    }
    expect(TenantGuidSchema.safeParse(TENANT).success).toBe(true);
    expect(TenantGuidSchema.safeParse(TENANT.toUpperCase()).success).toBe(true);
  });
});
