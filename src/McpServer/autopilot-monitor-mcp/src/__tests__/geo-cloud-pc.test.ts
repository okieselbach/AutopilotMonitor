/**
 * Windows 365 Cloud PCs in the geographic operations: get_metrics(metric="geography") lists them in
 * a list of their own (cloudPcLocations), so the drilldown find_sessions(by="location") has to say
 * which side of a location it wants — the location key alone is the same for a city's physical
 * devices and its Cloud PCs.
 *
 * Pure unit tests: fetch is stubbed. The arguments pass the registered wire schema before the
 * registered handler runs, as in a real call.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { captureTools, ROLES } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };

async function drilldownQuery(args: Record<string, unknown>): Promise<URLSearchParams> {
  const urls: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    urls.push(String(url));
    const body = { success: true, sessions: [], totalCount: 0 };
    return { ok: true, status: 200, json: async () => body, text: async () => JSON.stringify(body) } as unknown as Response;
  }));
  const { handler, inputSchema } = captureTools(ROLES.globalAdmin).find_sessions;

  const result = await runWithCaller(GA, () => handler(inputSchema.parse({ by: 'location', ...args })));

  expect(result.isError).toBeFalsy();
  expect(urls).toHaveLength(1);
  const url = new URL(urls[0]);
  expect(url.pathname).toBe('/api/global/metrics/geographic/sessions');
  return url.searchParams;
}

afterEach(() => vi.unstubAllGlobals());

describe('find_sessions(by="location") cloudPc', () => {
  it.each([
    [true, '1'],
    [false, '0'],
  ])('cloudPc=%s asks the backend for one side only (%s)', async (cloudPc, sent) => {
    const query = await drilldownQuery({ locationKey: 'Frankfurt am Main, Hesse, DE', cloudPc });

    expect(query.get('cloudPc')).toBe(sent);
    expect(query.get('locationKey')).toBe('Frankfurt am Main, Hesse, DE');
  });

  it('sends no side when the call names none, so both come back', async () => {
    const query = await drilldownQuery({ country: 'DE' });

    expect(query.get('country')).toBe('DE'); // the captured query is the real one
    expect(query.has('cloudPc')).toBe(false);
  });
});
