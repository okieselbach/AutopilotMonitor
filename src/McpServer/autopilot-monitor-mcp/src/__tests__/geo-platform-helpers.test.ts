/**
 * Unit tests for the metrics-tool helpers that fix three MCP findings:
 *  - inferGeoGroupBy / buildGeoLocationParams: the geographic drilldown was dead
 *    for country/region keys because groupBy was never forwarded on the
 *    raw-locationKey path (backend defaulted to "city" → 0 matches).
 *  - platformWindowEcho: get_metrics(metric="agent_performance") silently capped at the newest 100
 *    sessions; the cap and a truncated flag are now surfaced.
 */
import { describe, it, expect } from 'vitest';
import { inferGeoGroupBy, buildGeoLocationParams, platformWindowEcho, paginateInventory } from '../tools/admin.js';
import { offsetNextLink, type OffsetPage } from '../tools/shared.js';

describe('inferGeoGroupBy', () => {
  it('treats a single-segment key as country', () => {
    expect(inferGeoGroupBy('US')).toBe('country');
  });

  it('treats a two-segment key as region', () => {
    expect(inferGeoGroupBy('Saxony, DE')).toBe('region');
  });

  it('treats a three-segment key as city', () => {
    expect(inferGeoGroupBy('Falkenstein, Saxony, DE')).toBe('city');
  });
});

describe('buildGeoLocationParams', () => {
  it('forwards a raw locationKey with an inferred groupBy (country key resolves)', () => {
    expect(buildGeoLocationParams({ locationKey: 'US' })).toEqual({ locationKey: 'US', groupBy: 'country' });
  });

  it('forwards a region locationKey with groupBy=region', () => {
    expect(buildGeoLocationParams({ locationKey: 'Saxony, DE' })).toEqual({ locationKey: 'Saxony, DE', groupBy: 'region' });
  });

  it('locationKey wins over structured filters', () => {
    const out = buildGeoLocationParams({ locationKey: 'US', country: 'DE', region: 'Saxony' });
    expect(out).toEqual({ locationKey: 'US', groupBy: 'country' });
    expect(out.country).toBeUndefined();
  });

  it('forwards structured country-only filter (no locationKey reconstruction)', () => {
    expect(buildGeoLocationParams({ country: 'US' })).toEqual({ country: 'US', region: undefined, city: undefined });
  });

  it('forwards country + region + city verbatim', () => {
    expect(buildGeoLocationParams({ country: 'DE', region: 'Saxony', city: 'Falkenstein' }))
      .toEqual({ country: 'DE', region: 'Saxony', city: 'Falkenstein' });
  });

  it('returns no location params when nothing is provided', () => {
    expect(buildGeoLocationParams({})).toEqual({});
  });
});

describe('platformWindowEcho', () => {
  it('prefers the backend-clamped window + limit over the requested values', () => {
    const echo = platformWindowEcho({ windowDays: 365, sessionLimit: 2000 }, { days: 99999, limit: 99999 }, 2000);
    expect(echo.windowDays).toBe(365);
    expect(echo.sessionLimit).toBe(2000);
  });

  it('decides truncated on sessionsScanned when the backend sends it', () => {
    // The formerly-dishonest case: the cap WAS hit (2000 scanned) but only 1400
    // sessions carried snapshots — the analyzed-count comparison read false.
    const echo = platformWindowEcho({ sessionLimit: 2000, sessionsScanned: 2000 }, { days: 30, limit: 2000 }, 1400);
    expect(echo.truncated).toBe(true);
    expect(echo.sessionsScanned).toBe(2000);
  });

  it('does not flag truncated when the scan stayed under the cap, even if every session analyzed', () => {
    const echo = platformWindowEcho({ sessionLimit: 100, sessionsScanned: 80 }, { days: 30, limit: 100 }, 80);
    expect(echo.truncated).toBe(false);
    expect(echo.sessionsScanned).toBe(80);
  });

  it('legacy fallback: flags truncated on the analyzed count when sessionsScanned is absent (old backend)', () => {
    const echo = platformWindowEcho({ sessionLimit: 100 }, { days: 30, limit: 100 }, 100);
    expect(echo.truncated).toBe(true);
    expect(echo.sessionsScanned).toBeUndefined();
  });

  it('legacy fallback: does not flag truncated when fewer sessions than the cap were analyzed', () => {
    const echo = platformWindowEcho({ sessionLimit: 100 }, { days: 30, limit: 100 }, 42);
    expect(echo.truncated).toBe(false);
  });

  it('falls back to the requested values when the backend omits its echo', () => {
    const echo = platformWindowEcho({}, { days: 7, limit: 250 }, 0);
    expect(echo).toEqual({ windowDays: 7, sessionLimit: 250, truncated: false });
  });
});

describe('paginateInventory', () => {
  const inventory = Array.from({ length: 5 }, (_, i) => ({ normalizedName: `app-${i}`, cpeUri: '' }));
  const payload = { success: true, tenantId: 't1', total: 5, matched: 0, unmatched: 5, inventory };
  const path = '/api/vulnerability/software-inventory?tenantId=t1';
  const page = (offset: number, pageSize = 2): OffsetPage => ({ path, offset, pageSize });

  it('slices the first page and emits a nextLink while more remain, echoing summary fields', () => {
    const out = paginateInventory(payload, page(0));
    expect(out.success).toBe(true);
    expect(out.tenantId).toBe('t1'); // top-level summary fields echoed verbatim
    expect(out.total).toBe(5);
    expect(out.matched).toBe(0);
    expect(out.count).toBe(2);
    expect(out.offset).toBe(0);
    expect(out.inventory).toEqual(inventory.slice(0, 2));
    expect(out.nextLink).toBe(`${path}&offset=2&pageSize=2`);
  });

  it('serves the slice at the offset of a follow-up page', () => {
    const out = paginateInventory(payload, page(2));
    expect(out.offset).toBe(2);
    expect(out.inventory).toEqual(inventory.slice(2, 4));
    expect(out.nextLink).toBe(`${path}&offset=4&pageSize=2`);
  });

  it('drops nextLink on the final page', () => {
    const out = paginateInventory(payload, page(4));
    expect(out.count).toBe(1);
    expect(out.inventory).toEqual(inventory.slice(4));
    expect(out.nextLink).toBeNull();
  });

  it('passes an unexpected shape (no inventory array) through untouched', () => {
    const weird = { success: true, tenantId: 't1', somethingElse: 42 };
    expect(paginateInventory(weird, page(0, 200))).toEqual(weird);
  });

  it('handles a null/non-object payload defensively', () => {
    expect(paginateInventory(null, page(0, 200))).toEqual({ inventory: [], total: 0, count: 0, offset: 0, nextLink: null });
  });
});

describe('offsetNextLink', () => {
  const path = '/api/vulnerability/unmatched-software';
  const page = (offset: number, pageSize: number): OffsetPage => ({ path, offset, pageSize });

  it('advances by the rows that arrived when the backend serves fewer than asked for', () => {
    // 500 asked, the backend's page cap is 200: the next page starts at 200, not at 500.
    expect(offsetNextLink(page(0, 500), 716, 200)).toBe(`${path}?offset=200&pageSize=500`);
    expect(offsetNextLink(page(200, 500), 716, 200)).toBe(`${path}?offset=400&pageSize=500`);
  });

  it('advances by the page size for a slice', () => {
    expect(offsetNextLink(page(50, 50), 120)).toBe(`${path}?offset=100&pageSize=50`);
  });

  it('ends at the total', () => {
    expect(offsetNextLink(page(600, 200), 716, 116)).toBeNull();
    expect(offsetNextLink(page(0, 50), 50, 50)).toBeNull();
  });

  it('ends on an empty page instead of repeating the same position', () => {
    expect(offsetNextLink(page(200, 200), 716, 0)).toBeNull();
  });
});
