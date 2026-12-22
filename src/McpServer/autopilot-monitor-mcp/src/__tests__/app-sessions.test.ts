/**
 * find_sessions(by="app"): the installs of one app. The route matches the whole name, so an empty answer must not
 * read as "no device has it": it names the apps the caller could have meant, or finds the RealmJoin package of that name.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { callTool, resultText, ROLES } from './helpers/catalog-harness.js';
import { similarAppNames } from '../tools/admin.js';
import type { AppsListItem } from '../generated/wire-types.generated.js';

const TENANT = 'a1b2c3d4-e5f6-4890-abcd-ef1234567890';
const GA = { token: 'ga', isGlobalAdmin: true };
const MEMBER = { token: 'member', isGlobalAdmin: false, homeTenantId: TENANT };

interface Sent { method: string; path: string; body?: unknown }

/** Answers by path; an undefined answer is a 500. Records what was sent. */
function stubBackend(answer: (url: URL) => unknown): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal('fetch', vi.fn(async (input: string | URL, init?: RequestInit) => {
    const url = new URL(String(input), 'http://backend');
    sent.push({ method: init?.method ?? 'GET', path: `${url.pathname}${url.search}`, ...(init?.body ? { body: JSON.parse(String(init.body)) as unknown } : {}) });
    const body = answer(url);
    const status = body === undefined ? 500 : 200;
    return { ok: status < 400, status, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body ?? {}) } as unknown as Response;
  }));
  return sent;
}

afterEach(() => vi.unstubAllGlobals());

const app = (appName: string, totalInstalls: number, failed = 0, source = 'ime') => ({ appName, totalInstalls, failed, source }) as AppsListItem;
const install = {
  sessionId: 's1', tenantId: TENANT, deviceName: 'PC-1', manufacturer: 'Contoso', model: 'Book', appVersion: '', status: 'Failed', installerPhase: 'Detection',
  failureCode: '0x87d1041c', attemptNumber: 2, startedAt: '2026-12-20T10:00:00Z', durationSeconds: 65, installPassCount: 1,
};

async function find(args: Record<string, unknown>, role = ROLES.globalAdmin as (typeof ROLES)[keyof typeof ROLES], caller: typeof GA | typeof MEMBER = GA) {
  const result = await runWithCaller(caller, () => callTool(role, 'find_sessions', { by: 'app', ...args }));
  return { result, body: result.isError ? {} : JSON.parse(resultText(result)) as Record<string, unknown> };
}

describe('find_sessions(by="app")', () => {
  it('names the install figures as the install\'s, drops empty columns and asks no second question on a hit', async () => {
    const sent = stubBackend(() => ({ success: true, total: 1, offset: 0, limit: 50, items: [install] }));

    const { body } = await find({ appName: 'Contoso VPN', status: 'Failed', tenantId: TENANT });

    expect(body.total).toBe(1);
    expect(body.sessions).toEqual([{
      sessionId: 's1', tenantId: TENANT, deviceName: 'PC-1', manufacturer: 'Contoso', model: 'Book', installerPhase: 'Detection', failureCode: '0x87d1041c',
      attemptNumber: 2, installPassCount: 1, installStatus: 'Failed', installStartedAt: '2026-12-20T10:00:00Z', installSeconds: 65,
    }]);
    expect(body).not.toHaveProperty('similarApps');
    expect(sent.map((s) => s.path)).toEqual([
      `/api/global/apps/sessions?appName=Contoso+VPN&status=failed&days=30&tenantId=${TENANT}&offset=0&limit=50`,
    ]);
  });

  it('leaves the install seconds out where none were measured', async () => {
    stubBackend(() => ({ success: true, total: 1, offset: 0, limit: 50, items: [{ ...install, durationSeconds: 0 }] }));

    const { body } = await find({ appName: 'Contoso VPN', tenantId: TENANT });

    expect((body.sessions as object[])[0]).not.toHaveProperty('installSeconds');
  });

  it('answers an unknown name with the similar ones and their installs', async () => {
    stubBackend((url) => url.pathname.endsWith('/list')
      ? { success: true, apps: [app('Contoso VPN Client', 40, 3), app('Fabrikam Notes', 90), app('Contoso Portal', 70)] }
      : { success: true, total: 0, offset: 0, limit: 50, items: [] });

    const { body } = await find({ appName: 'contoso vpn' });

    expect(body.total).toBe(0);
    expect(body.appNameNote).toBe('No install matches. Apps of the last 7 days with a similar name:');
    expect(body.similarApps).toEqual([
      { appName: 'Contoso VPN Client', installs: 40, failed: 3 },
      { appName: 'Contoso Portal', installs: 70, failed: 0 },
    ]);
  });

  it('looks for the written name across all tenants, and names similar apps from a week at most', async () => {
    const sent = stubBackend((url) => url.pathname.endsWith('/list')
      ? { success: true, apps: [] }
      : { success: true, total: 0, offset: 0, limit: 50, items: [] });

    const platform = (await find({ appName: 'zz', days: 90 })).body;
    await find({ appName: 'zz', days: 2 });
    const tenant = (await find({ appName: 'zz', days: 90, tenantId: TENANT })).body;

    expect(sent.map((s) => s.path)).toEqual([
      '/api/global/apps/sessions?appName=zz&exactName=true&days=90&offset=0&limit=50', '/api/global/apps/list?days=7',
      '/api/global/apps/sessions?appName=zz&exactName=true&days=2&offset=0&limit=50', '/api/global/apps/list?days=2',
      `/api/global/apps/sessions?appName=zz&days=90&tenantId=${TENANT}&offset=0&limit=50`, `/api/global/apps/list?days=90&tenantId=${TENANT}`,
    ]);
    expect(platform.appNameNote).toBe('No install matches, and no app of the last 7 days has a similar name.');
    expect(tenant.appNameNote).toBe('No install matches, and no app of this window has a similar name.');
  });

  it('reads the spelling of the list when the name was written in another case', async () => {
    const sent = stubBackend((url) => url.pathname.endsWith('/list')
      ? { success: true, apps: [app('Contoso VPN', 4, 1)] }
      : url.searchParams.get('appName') === 'Contoso VPN'
        ? { success: true, total: 1, offset: 0, limit: 50, items: [install] }
        : { success: true, total: 0, offset: 0, limit: 50, items: [] });

    const { body } = await find({ appName: 'contoso vpn' });

    expect(body.total).toBe(1);
    expect(body).not.toHaveProperty('similarApps');
    expect(sent.at(-1)!.path).toBe('/api/global/apps/sessions?appName=Contoso+VPN&exactName=true&source=ime&days=30&offset=0&limit=50');
  });

  it('continues where the page ended, with the search of the first page', async () => {
    const sent = stubBackend((url) => ({ success: true, total: 5, offset: Number(url.searchParams.get('offset')), limit: 2, items: [install, install] }));

    const first = (await find({ appName: 'Contoso VPN', status: 'Failed', days: 7, pageSize: 2 })).body;
    const second = (await find({ continuation: first.nextLink })).body;

    expect(sent[1].path).toBe('/api/global/apps/sessions?appName=Contoso+VPN&exactName=true&status=failed&days=7&offset=2&limit=2');
    expect([first.offset, second.offset, second.count]).toEqual([0, 2, 2]);
    expect(second.nextLink).toContain('offset=4');
    expect(second).not.toHaveProperty('window');
  });

  it('shows an app that exists but has no install of the asked status', async () => {
    stubBackend((url) => url.pathname.endsWith('/list')
      ? { success: true, apps: [app('Contoso VPN', 40, 0), app('Fabrikam Sync', 9, 0, 'realmjoin')] }
      : { success: true, total: 0, offset: 0, limit: 50, items: [] });

    expect((await find({ appName: 'Contoso VPN', status: 'Failed' })).body.similarApps).toEqual([{ appName: 'Contoso VPN', installs: 40, failed: 0 }]);
    // Also when the second try, here the RealmJoin package, has none either.
    expect((await find({ appName: 'Fabrikam Sync', status: 'Failed' })).body.similarApps).toEqual([{ appName: 'Fabrikam Sync', installs: 9, failed: 0 }]);
  });

  it('finds a RealmJoin package of that name on the second try', async () => {
    const sent = stubBackend((url) => url.pathname.endsWith('/list')
      ? { success: true, apps: [app('Contoso VPN', 4, 1, 'realmjoin')] }
      : url.searchParams.get('source') === 'realmjoin'
        ? { success: true, total: 1, offset: 0, limit: 50, items: [install] }
        : { success: true, total: 0, offset: 0, limit: 50, items: [] });

    const { body } = await find({ appName: 'Contoso VPN' });

    expect(body.total).toBe(1);
    expect(body).not.toHaveProperty('similarApps');
    expect(sent).toHaveLength(3);
  });

  it('reads a tenant user\'s own tenant and refuses a status an install cannot have', async () => {
    const sent = stubBackend(() => ({ success: true, total: 1, offset: 0, limit: 50, items: [install] }));

    await find({ appName: 'Contoso VPN', days: 7 }, ROLES.tenantUser, MEMBER);
    const refused = await find({ appName: 'Contoso VPN', status: 'Stalled' }, ROLES.tenantUser, MEMBER);

    expect(sent.map((s) => s.path)).toEqual(['/api/apps/sessions?appName=Contoso+VPN&days=7&offset=0&limit=50']);
    expect(refused.result.isError).toBe(true);
  });
});

describe('similarAppNames', () => {
  it('ranks a name that contains the text first, then by shared words, then by installs, ten at most', () => {
    const apps = [app('Microsoft Teams', 900), app('Microsoft 365 Apps for Enterprise', 500), app('Microsoft 365 Apps (32-bit)', 800), app('Contoso', 1)];
    expect(similarAppNames(apps, 'microsoft 365 apps').map((a) => a.appName))
      .toEqual(['Microsoft 365 Apps (32-bit)', 'Microsoft 365 Apps for Enterprise', 'Microsoft Teams']);
    expect(similarAppNames(Array.from({ length: 30 }, (_, i) => app(`Tool ${i}`, i)), 'tool')).toHaveLength(10);
    expect(similarAppNames(apps, 'zz')).toEqual([]);
  });
});
