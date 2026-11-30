import { describe, it, expect } from "vitest";
import { KNOWN_REGIONS, entraNotFoundPill, regionCode, regionFacetValue, regionOverview, regionTitle } from "../tenantRegions";

describe("regionCode / regionTitle", () => {
  it("shows Microsoft's codes on the pill and the plain words in its tooltip", () => {
    expect(regionCode({ tenantRegionScope: "EU" })).toBe("EU");
    expect(regionTitle({ tenantRegionScope: "EU" })).toBe("Entra tenant region: Europe");
  });

  it("adds the sub-scope of a government community tenant", () => {
    const gcc = { tenantRegionScope: "NA", tenantRegionSubScope: "GCC" };
    expect(regionCode(gcc)).toBe("NA · GCC");
    expect(regionTitle(gcc)).toBe("Entra tenant region: North America (US Government Community Cloud)");
  });

  it("shows a code it does not know as Microsoft sent it", () => {
    expect(regionCode({ tenantRegionScope: "JPR" })).toBe("JPR");
    expect(regionTitle({ tenantRegionScope: "JPR" })).toBe("Entra tenant region: JPR");
  });

  it("has nothing to show before the region is looked up", () => {
    expect(regionCode({})).toBeNull();
    expect(regionTitle({ tenantRegionScope: null })).toBeNull();
    expect(regionFacetValue({ tenantRegionScope: "" })).toBe("none");
  });
});

describe("entraNotFoundPill", () => {
  const since = "2026-11-30T14:07:01.123Z";

  it("says since when Entra does not know the tenant, the date in UTC as stored", () => {
    const pill = entraNotFoundPill({ entraTenantNotFoundSince: since });
    expect(pill?.text).toBe("Entra: not found since 2026-11-30");
    expect(pill?.title).toBe(
      "Microsoft Entra answers that it knows no such tenant (AADSTS90002), first seen 2026-11-30 14:07 UTC." +
        " Nothing is restricted; a sign-in of its users or a check Entra answers clears the mark.",
    );
  });

  it("names the last region Entra published, which the mark outranks", () => {
    const pill = entraNotFoundPill({ entraTenantNotFoundSince: since, tenantRegionScope: "NA", tenantRegionSubScope: "GCC" });
    expect(pill?.title).toContain("Last known region: North America (US Government Community Cloud).");
    expect(regionFacetValue({ entraTenantNotFoundSince: since, tenantRegionScope: "EU" })).toBe("notfound");
  });

  it("is nothing while Entra knows the tenant", () => {
    expect(entraNotFoundPill({ tenantRegionScope: "EU" })).toBeNull();
    expect(entraNotFoundPill({ entraTenantNotFoundSince: null })).toBeNull();
    expect(regionFacetValue({ entraTenantNotFoundSince: null, tenantRegionScope: "EU" })).toBe("EU");
  });
});

describe("KNOWN_REGIONS", () => {
  it("places every continent on the map and Worldwide nowhere", () => {
    const placed = KNOWN_REGIONS.filter((r) => r.anchor).map((r) => r.code);
    expect(placed).toEqual(["EU", "NA", "SA", "AS", "OC", "AF"]);
    for (const r of KNOWN_REGIONS) {
      if (!r.anchor) continue;
      const [lat, lon] = r.anchor;
      expect(Math.abs(lat), r.code).toBeLessThanOrEqual(85);
      expect(Math.abs(lon), r.code).toBeLessThanOrEqual(180);
    }
  });
});

describe("regionOverview", () => {
  it("counts per region, the largest first, a sub-scope inside its region and the unresolved apart", () => {
    const o = regionOverview([
      { tenantRegionScope: "NA" },
      { tenantRegionScope: "EU" },
      { tenantRegionScope: "eu" },
      { tenantRegionScope: "NA", tenantRegionSubScope: "GCC" },
      { tenantRegionScope: "EU" },
      { tenantRegionScope: "WW" },
      { tenantRegionScope: "JPR" },
      { tenantRegionScope: null },
      {},
    ]);
    expect(o.regions.map((r) => [r.code, r.label, r.count])).toEqual([
      ["EU", "Europe", 3],
      ["NA", "North America", 2],
      ["WW", "Worldwide", 1],
      ["JPR", "JPR", 1],
    ]);
    expect(o.regions.find((r) => r.code === "EU")?.anchor).toEqual([50, 12]);
    expect(o.regions.find((r) => r.code === "JPR")?.anchor).toBeUndefined();
    expect(o.unresolved).toBe(2);
  });

  it("counts a tenant Entra no longer knows apart, out of its last region, as the Region filter files it", () => {
    const since = "2026-11-30T14:07:01Z";
    const o = regionOverview([
      { tenantRegionScope: "NA" },
      { tenantRegionScope: "NA", entraTenantNotFoundSince: since },
      { entraTenantNotFoundSince: since },
      {},
    ]);
    expect(o.regions.map((r) => [r.code, r.count])).toEqual([["NA", 1]]);
    expect(o.notInEntra).toBe(2);
    expect(o.unresolved).toBe(1);
  });

  it("is empty for no tenants", () => {
    expect(regionOverview([])).toEqual({ regions: [], notInEntra: 0, unresolved: 0 });
  });
});
