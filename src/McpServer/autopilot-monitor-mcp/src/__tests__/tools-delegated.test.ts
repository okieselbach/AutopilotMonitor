/**
 * Unit tests for delegated (MSP) per-operation tenant enforcement + routing (Phase 6, PR3).
 *
 * A delegated caller has NO platform scope but a managed tenant set. Every tenant-boundable operation must:
 *   - route to the cross-tenant /api/global/* path (so the backend delegated-rescue can authorize it),
 *   - REQUIRE a tenantId that is in the managed set (no aggregate; out-of-scope rejected),
 * all enforced client-side by enforceDelegatedTenant before any backend call. GA/Reader behavior
 * (tenantId optional, same routing) must be unchanged.
 *
 * These are pure unit tests: fetch is stubbed, so no backend/token is needed. We invoke the registered
 * tool handler directly inside a runWithCaller scope and inspect the URL it would have fetched.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { z } from 'zod';
import { runWithCaller } from '../client.js';
import { tenantIdDescription } from '../tools/shared.js';
import { delegatedTenantListView } from '../tools/admin.js';
import { LEAN_SESSION_FIELDS } from '../tools/session-fields.js';
import type { CatalogContext } from '../tools/catalog.js';
import { callTool, captureTools, resultText, ROLES, type ToolCallResult } from './helpers/catalog-harness.js';

type Caller = Parameters<typeof runWithCaller>[0];

const MANAGED = 'aaaa1111-0000-4000-8000-00000000000a';
const UNMANAGED = 'cccc3333-0000-4000-8000-00000000000c';
const MSP: Caller = { token: 'msp', isGlobalAdmin: false, delegatedTenantIds: [MANAGED] };

/** One call of a tool from the role's catalog, made as the given caller. */
function call(role: Partial<CatalogContext>, caller: Caller, tool: string, args: Record<string, unknown>): Promise<ToolCallResult> {
  return runWithCaller(caller, () => callTool(role, tool, args));
}

/** The role lists the tool and its discriminator offers the operation. */
function offers(role: Partial<CatalogContext>, tool: string, discriminator: string, op: string): boolean {
  const t = captureTools(role)[tool];
  return t !== undefined && z.safeParse(t.inputSchema.shape[discriminator], op).success;
}

/** Stub global fetch; capture every requested URL and return an empty-OK JSON body. */
function stubFetchCapture(): { urls: string[] } {
  const urls: string[] = [];
  const fn = vi.fn(async (url: string) => {
    urls.push(String(url));
    const body = { success: true, sessions: [], events: [], count: 0 };
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  });
  vi.stubGlobal('fetch', fn);
  return { urls };
}

afterEach(() => vi.unstubAllGlobals());

describe('delegated tenant enforcement — find_sessions(by="filters", format="raw") (single-fetch, representative)', () => {
  const rawSessions = (args: Record<string, unknown>) =>
    call(ROLES.delegated, MSP, 'find_sessions', { by: 'filters', format: 'raw', ...args });

  it('routes to /api/global/* and forwards a managed tenantId', async () => {
    const { urls } = stubFetchCapture();

    await rawSessions({ tenantId: MANAGED });

    expect(urls).toHaveLength(1);
    expect(urls[0]).toContain('/api/global/raw/sessions');
    expect(urls[0]).toContain(`tenantId=${MANAGED}`);
  });

  it('rejects a call with no tenantId (no aggregate) before any backend call', async () => {
    const { urls } = stubFetchCapture();

    const r = await rawSessions({});

    expect(urls).toHaveLength(0);
    expect(r.isError).toBe(true);
    expect(resultText(r)).toMatch(/tenantId is required/i);
  });

  it('rejects an out-of-scope tenantId before any backend call', async () => {
    const { urls } = stubFetchCapture();

    const r = await rawSessions({ tenantId: UNMANAGED });

    expect(urls).toHaveLength(0);
    expect(r.isError).toBe(true);
    expect(resultText(r)).toMatch(/not authorized for tenant/i);
  });

  it('accepts the documented page-2 call carrying the tenant in the continuation nextLink only', async () => {
    const { urls } = stubFetchCapture();
    const nextLink = `/api/global/raw/sessions?pageSize=100&continuation=opaque-cursor&tenantId=${MANAGED}`;

    const r = await rawSessions({ continuation: nextLink });

    // Must NOT be rejected as "tenantId is required" — and the verbatim nextLink is what gets fetched.
    expect(r.isError).toBeFalsy();
    expect(urls).toHaveLength(1);
    expect(urls[0]).toContain(nextLink);
  });

  it('rejects a page-2 continuation that points at an unmanaged tenant', async () => {
    const { urls } = stubFetchCapture();
    const nextLink = `/api/global/raw/sessions?continuation=opaque&tenantId=${UNMANAGED}`;

    const r = await rawSessions({ continuation: nextLink });

    expect(urls).toHaveLength(0);
    expect(r.isError).toBe(true);
    expect(resultText(r)).toMatch(/not authorized for tenant/i);
  });
});

describe('delegated tenant enforcement — session-id operation (get_session(view="summary"))', () => {
  const SESSION = '11111111-1111-1111-1111-111111111111';

  it('requires a managed tenantId on the /api/sessions/{id} path', async () => {
    const { urls } = stubFetchCapture();

    const r = await call(ROLES.delegated, MSP, 'get_session', { view: 'summary', sessionId: SESSION });

    // Reject path: tenantId omitted ⇒ enforce throws ⇒ no backend call.
    expect(urls).toHaveLength(0);
    expect(r.isError).toBe(true);
    expect(resultText(r)).toMatch(/tenantId is required/i);
  });

  it('forwards the managed tenantId to every backend sub-call', async () => {
    const { urls } = stubFetchCapture();

    await call(ROLES.delegated, MSP, 'get_session', { view: 'summary', sessionId: SESSION, tenantId: MANAGED });

    expect(urls.length).toBeGreaterThan(0);
    for (const u of urls) {
      expect(u).toContain(`/api/sessions/${SESSION}`);
      expect(u).toContain(`tenantId=${MANAGED}`);
    }
  });
});

describe('GA routing is unchanged by the delegated enforcement (regression)', () => {
  it('a Global Admin still routes to /api/global/* and may omit tenantId', async () => {
    const { urls } = stubFetchCapture();

    await call(ROLES.globalAdmin, { token: 'ga', isGlobalAdmin: true }, 'find_sessions', { by: 'filters', format: 'raw' });

    expect(urls).toHaveLength(1);
    expect(urls[0]).toContain('/api/global/raw/sessions');
    expect(urls[0]).not.toContain('tenantId=');
  });
});

describe('tenantId arg description is role-aware (delegated = required, not optional)', () => {
  const GA = 'Tenant ID. Omit for cross-tenant view (Global Admin only).';
  const TENANT = 'Optional tenant ID. Defaults to your tenant.';

  it('tells a delegated caller the tenantId is required and must be a managed tenant', () => {
    const d = tenantIdDescription(false, true, GA, TENANT);
    expect(d).toMatch(/required/i);
    expect(d).toMatch(/managed/i);
    // Must NOT inherit the misleading "defaults to your tenant" / GA-omit wording.
    expect(d).not.toContain('Defaults to your tenant');
    expect(d).not.toContain('Omit for cross-tenant');
  });

  it('leaves GA and plain-tenant wording unchanged', () => {
    expect(tenantIdDescription(true, false, GA, TENANT)).toBe(GA);
    expect(tenantIdDescription(false, false, GA, TENANT)).toBe(TENANT);
  });
});

describe('get_tenants(view="list") is available to delegated callers (display-name resolution)', () => {
  const HOME = 'bbbb-2222-home';

  /** Stub fetch with a config/all-shaped envelope (paginated { tenants } shape). */
  function stubTenantsFetch(tenants: unknown[]): { urls: string[] } {
    const urls: string[] = [];
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      urls.push(String(url));
      const body = { count: tenants.length, tenants, nextLink: null };
      return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
    }));
    return { urls };
  }

  it('is registered for a delegated caller and NOT for a plain tenant user', () => {
    expect(offers(ROLES.delegated, 'get_tenants', 'view', 'list')).toBe(true);
    expect(offers(ROLES.tenantUser, 'get_tenants', 'view', 'list')).toBe(false);
  });

  it('returns the managed subset with domain names, plus a synthesized isHome entry labeled with the UPN domain', async () => {
    const { urls } = stubTenantsFetch([
      { tenantId: MANAGED, domainName: 'fabrikam.com', planTier: 'Enterprise' },
      // Backend must already bound the response; an out-of-scope row here must still be dropped (defense-in-depth).
      { tenantId: 'zzzz-not-mine', domainName: 'other-customer.com' },
    ]);

    const r = await call(
      ROLES.delegated,
      { token: 'msp', isGlobalAdmin: false, delegatedTenantIds: [MANAGED], homeTenantId: HOME, upn: 'alice@contoso.com' },
      'get_tenants', { view: 'list' });

    expect(urls).toHaveLength(1);
    expect(urls[0]).toContain('/api/config/all');
    const body = JSON.parse(resultText(r)) as { count: number; tenants: Array<Record<string, unknown>> };
    expect(body.tenants).toHaveLength(2);
    expect(body.count).toBe(2);
    const ids = body.tenants.map((t) => t.tenantId);
    expect(ids).toContain(MANAGED);
    expect(ids).toContain(HOME);
    expect(ids).not.toContain('zzzz-not-mine');
    const home = body.tenants.find((t) => t.tenantId === HOME)!;
    expect(home.isHome).toBe(true);
    expect(home.domainName).toBe('contoso.com');
  });

  it('keeps the real config row (flagged isHome) when the home tenant is itself managed', async () => {
    stubTenantsFetch([{ tenantId: HOME, domainName: 'contoso-real.com' }]);

    const r = await call(
      ROLES.delegated,
      { token: 'msp', isGlobalAdmin: false, delegatedTenantIds: [MANAGED, HOME], homeTenantId: HOME, upn: 'alice@contoso.com' },
      'get_tenants', { view: 'list' });

    const body = JSON.parse(resultText(r)) as { tenants: Array<Record<string, unknown>> };
    const homes = body.tenants.filter((t) => t.isHome === true);
    expect(homes).toHaveLength(1);
    expect(homes[0].domainName).toBe('contoso-real.com');
  });

  it('does not duplicate the home entry on a paginated follow-up call', async () => {
    stubTenantsFetch([{ tenantId: MANAGED, domainName: 'fabrikam.com' }]);

    const r = await call(
      ROLES.delegated,
      { token: 'msp', isGlobalAdmin: false, delegatedTenantIds: [MANAGED], homeTenantId: HOME, upn: 'alice@contoso.com' },
      'get_tenants', { view: 'list', continuation: '/api/config/all?pageSize=100&continuation=opaque' });

    const body = JSON.parse(resultText(r)) as { tenants: Array<Record<string, unknown>> };
    expect(body.tenants.map((t) => t.tenantId)).toEqual([MANAGED]);
  });

  it('GA behavior is unchanged: no isHome synthesis, out-of-managed rows kept', async () => {
    stubTenantsFetch([
      { tenantId: 'any-tenant', domainName: 'any.com', teamsWebhookUrl: 'https://secret' },
    ]);

    const r = await call(
      ROLES.globalAdmin,
      { token: 'ga', isGlobalAdmin: true, homeTenantId: HOME, upn: 'admin@contoso.com' },
      'get_tenants', { view: 'list' });

    const body = JSON.parse(resultText(r)) as { tenants: Array<Record<string, unknown>> };
    expect(body.tenants).toHaveLength(1);
    expect(body.tenants[0].tenantId).toBe('any-tenant');
    expect(body.tenants[0].isHome).toBeUndefined();
    // Keep-list projection still strips secrets on the GA path.
    expect(body.tenants[0].teamsWebhookUrl).toBeUndefined();
  });
});

describe('delegatedTenantListView — pure projection of the delegated tenant list', () => {
  const HOME = 'bbbb-2222-home';

  it('intersects case-insensitively with the managed set and sorts by domainName', () => {
    const view = delegatedTenantListView(
      [
        { tenantId: MANAGED.toUpperCase(), domainName: 'zeta.com' },
        { tenantId: 'not-mine', domainName: 'alpha.com' },
      ],
      [MANAGED], undefined, undefined, true);
    expect(view.map((t) => t.tenantId)).toEqual([MANAGED.toUpperCase()]);
  });

  it('synthesizes the home entry only on the first page and only when absent', () => {
    const first = delegatedTenantListView([], [MANAGED], HOME, 'contoso.com', true);
    expect(first).toEqual([{ tenantId: HOME, domainName: 'contoso.com', isHome: true }]);

    const followUp = delegatedTenantListView([], [MANAGED], HOME, 'contoso.com', false);
    expect(followUp).toEqual([]);
  });

  it('falls back to an empty label when no UPN domain is known', () => {
    const view = delegatedTenantListView([], [MANAGED], HOME, undefined, true);
    expect(view[0].domainName).toBe('');
  });
});

describe('get_metrics(metric="software") exposes a required tenantId selector to delegated callers', () => {
  it('is registered for a delegated caller and requires a managed tenantId', async () => {
    const { urls } = stubFetchCapture();

    const denied = await call(ROLES.delegated, MSP, 'get_metrics', { metric: 'software' });
    expect(urls).toHaveLength(0);
    expect(denied.isError).toBe(true);

    const ok = await call(ROLES.delegated, MSP, 'get_metrics', { metric: 'software', tenantId: MANAGED });
    // With a managed tenantId the call proceeds to the per-tenant inventory endpoint.
    expect(urls.some((u) => u.includes('software-inventory') && u.includes(`tenantId=${MANAGED}`))).toBe(true);
    expect(ok.isError).toBeFalsy();
  });
});

describe('get_metrics(metric="fleet") — the ONE delegated operation without a tenantId (bounded server-side)', () => {
  /** Stub fetch with per-path bodies; capture every URL. */
  function stubFleetFetch(bodies: Record<string, unknown>): { urls: string[] } {
    const urls: string[] = [];
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      const u = String(url);
      urls.push(u);
      const key = Object.keys(bodies).find((k) => u.includes(k));
      const body = key ? bodies[key] : { success: true, sessions: [], count: 0 };
      return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
    }));
    return { urls };
  }

  it('is registered for a delegated caller and a platform caller, never for a plain tenant user', () => {
    expect(offers(ROLES.delegated, 'get_metrics', 'metric', 'fleet')).toBe(true);
    expect(offers(ROLES.globalAdmin, 'get_metrics', 'metric', 'fleet')).toBe(true);
    expect(offers(ROLES.tenantUser, 'get_metrics', 'metric', 'fleet')).toBe(false);
  });

  it('calls the two subset-tier routes WITHOUT a tenantId and merges them; a stray quotaExcludedTenants echo is never forwarded', async () => {
    // The call is charged to the caller's own organization ("the budget follows the delegating tenant"), so no
    // managed tenant is ever skipped for its budget. A body that still carries the retired quotaExcludedTenants
    // key (an older backend) must not resurrect the exclusion keys in the overview.
    const { urls } = stubFleetFetch({
      '/api/global/stats/sessions': { success: true, stats: { days: 7, activeCount: 1 }, quotaExcludedTenants: ['cccc-3333'] },
      '/api/global/sessions': { success: true, count: 1, sessions: [{ sessionId: 's1' }], nextLink: '/api/global/sessions?days=7&pageSize=25&continuation=x', quotaExcludedTenants: ['cccc-3333', 'dddd-4444'] },
    });

    const r = await call(
      ROLES.delegated,
      { token: 'msp', isGlobalAdmin: false, delegatedTenantIds: [MANAGED, 'cccc-3333', 'dddd-4444'] },
      'get_metrics', { metric: 'fleet', days: 7 });

    expect(r.isError).toBeFalsy();
    expect(urls).toHaveLength(2);
    expect(urls.some((u) => u.includes('/api/global/stats/sessions?') && u.includes('days=7'))).toBe(true);
    expect(urls.some((u) => u.includes('/api/global/sessions?') && u.includes('days=7'))).toBe(true);
    expect(urls.every((u) => !u.includes('tenantId='))).toBe(true);
    const body = JSON.parse(resultText(r));
    expect(body.stats).toEqual({ days: 7, activeCount: 1 });
    expect(body.sessions).toMatchObject([{ sessionId: 's1' }]);
    expect(body.nextLink).toContain('/api/global/sessions');
    expect(body.managedTenants).toEqual([MANAGED, 'cccc-3333', 'dddd-4444']);
    expect(body).not.toHaveProperty('quotaExcludedTenants');
    expect(body).not.toHaveProperty('quotaNote');
  });

  it('answers the lean rows of every session list and says, on its first page, where the other columns are', async () => {
    const full = { sessionId: 's1', status: 'Failed', failureReason: 'enrollment_failed', osBuild: '26200.8524', failureSnapshotJson: '' };
    stubFleetFetch({
      '/api/global/stats/sessions': { success: true, stats: { days: 7 } },
      '/api/global/sessions': { success: true, count: 1, sessions: [full] },
    });
    const first = JSON.parse(resultText(await call(ROLES.delegated, MSP, 'get_metrics', { metric: 'fleet' })));
    const next = JSON.parse(resultText(await call(ROLES.delegated, MSP, 'get_metrics',
      { metric: 'fleet', continuation: '/api/global/sessions?days=7&pageSize=25&continuation=abc' })));

    for (const page of [first, next]) {
      expect(Object.keys(page.sessions[0])).toEqual([...LEAN_SESSION_FIELDS]);
      expect(page.sessions[0]).toMatchObject({ sessionId: 's1', status: 'Failed', failureReason: 'enrollment_failed' });
    }
    expect(first.omittedFields).toContain('osBuild');
    // The operation takes no fields=, so its marker names the search that does.
    expect(first.omittedNote).toContain('find_sessions(by="filters") lists the same sessions with the columns its fields= names');
    expect(first.omittedNote).not.toContain('Re-run with fields=');
    expect(next).not.toHaveProperty('omittedFields');
  });

  it('a follow-up page fetches only the session list (stats are first-page only) and never carries quota-exclusion keys', async () => {
    const { urls } = stubFleetFetch({
      '/api/global/sessions': { success: true, count: 0, sessions: [] },
    });

    const r = await call(ROLES.delegated, MSP, 'get_metrics',
      { metric: 'fleet', continuation: '/api/global/sessions?days=7&pageSize=25&continuation=abc' });

    expect(urls).toHaveLength(1);
    expect(urls[0]).toContain('/api/global/sessions?days=7&pageSize=25&continuation=abc');
    const body = JSON.parse(resultText(r));
    expect(body).not.toHaveProperty('stats');
    expect(body).not.toHaveProperty('quotaExcludedTenants');
    expect(body).not.toHaveProperty('quotaNote');
  });

  it('every OTHER delegated tool still requires a tenantId (the invariant is unchanged)', async () => {
    const { urls } = stubFleetFetch({});
    const r = await call(ROLES.delegated, MSP, 'find_sessions', { by: 'filters' });
    expect(urls).toHaveLength(0);
    expect(r.isError).toBe(true);
    expect(resultText(r)).toMatch(/tenantId is required/i);
    expect(resultText(r)).toMatch(/get_metrics\(metric="fleet"\)/);
  });
});
