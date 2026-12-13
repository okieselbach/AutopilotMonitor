import { describe, it, expect } from "vitest";
import type { TenantDeviceEndpointItem } from "@/lib/generated/wire-types.generated";
import {
  endpointBadges,
  endpointFacetValues,
  endpointKind,
  indexTenantEndpoints,
  parseMigrationSetting,
  targetLabel,
  tenantKey,
} from "../tenantEndpoints";

// The hosts as the backend stores them: lower case, the name a request arrived at.
const DEVICE = "agent.autopilotmonitor.com";
const PREVIOUS = "autopilotmonitor-api-eu.azurewebsites.net";
const DEVICE_PLATFORM_NAME = "autopilotmonitor-device-api-eu.azurewebsites.net";
const PORTAL = "api.autopilotmonitor.com";

// With letters, so that upper case is another spelling of the same tenant.
const TENANT = "abcdef01-2222-3333-4444-555555555555";
const OTHER_TENANT = "66666666-7777-8888-9999-000000000000";

// Times as the route serializes them: UTC with seven fractional digits.
const T1 = "2026-12-14T08:00:00.1234567Z";
const T2 = "2026-12-15T09:30:00.7654321Z";
const T3 = "2026-12-16T10:45:00.0000000Z";
const ms = (iso: string) => Date.parse(iso);
const iso = (value: number) => new Date(value).toISOString();

function entry(host: string, lastSeenAt: string, rest: Partial<TenantDeviceEndpointItem> = {}): TenantDeviceEndpointItem {
  return { tenantId: TENANT, host, lastSeenAt, ...rest };
}

/** A sighting that was a fallback: the backend stamps both times with the same instant. */
function fallbackEntry(host: string, at: string, reason: string, rest: Partial<TenantDeviceEndpointItem> = {}): TenantDeviceEndpointItem {
  return entry(host, at, { lastFallbackAt: at, lastFallbackReason: reason, ...rest });
}

function viewOf(...items: TenantDeviceEndpointItem[]) {
  return indexTenantEndpoints(items).get(tenantKey(TENANT));
}

describe("endpointKind", () => {
  it("tells the device endpoint and the previous one from every other backend address", () => {
    expect(endpointKind(DEVICE)).toBe("device");
    expect(endpointKind(PREVIOUS)).toBe("previous");
    expect(endpointKind(DEVICE_PLATFORM_NAME)).toBe("other");
    expect(endpointKind(PORTAL)).toBe("other");
  });
});

describe("indexTenantEndpoints", () => {
  it("shows a single plain sighting as it is", () => {
    expect(viewOf(entry(DEVICE, T1, { lastAgentVersion: "2.0.1520" }))).toEqual({
      latest: { host: DEVICE, kind: "device", seenAtMs: ms(T1), agentVersion: "2.0.1520" },
      fallback: null,
      fallsBack: false,
    });
  });

  it("takes the newest sighting over all addresses, whatever their order", () => {
    expect(viewOf(entry(PREVIOUS, T1), entry(DEVICE, T2))?.latest.host).toBe(DEVICE);
    expect(viewOf(entry(DEVICE, T2), entry(PREVIOUS, T1))?.latest.host).toBe(DEVICE);
    expect(viewOf(entry(DEVICE, T1), entry(PREVIOUS, T2))?.latest.host).toBe(PREVIOUS);
  });

  it("names no agent version when the device named none", () => {
    expect(viewOf(entry(PREVIOUS, T1))?.latest.agentVersion).toBeNull();
    expect(viewOf(entry(PREVIOUS, T1, { lastAgentVersion: "" }))?.latest.agentVersion).toBeNull();
  });

  it("says the tenant falls back when its newest sighting was a fallback", () => {
    const view = viewOf(entry(DEVICE, T1), fallbackEntry(PREVIOUS, T2, "server_certificate"));
    expect(view?.fallsBack).toBe(true);
    expect(view?.fallback).toEqual({ host: PREVIOUS, atMs: ms(T2), reason: "server_certificate" });
    expect(view?.latest.host).toBe(PREVIOUS);
  });

  it("keeps an earlier fallback on record once a device reports to another address again", () => {
    const view = viewOf(fallbackEntry(PREVIOUS, T1, "tls"), entry(DEVICE, T2));
    expect(view?.fallsBack).toBe(false);
    expect(view?.fallback).toEqual({ host: PREVIOUS, atMs: ms(T1), reason: "tls" });
    expect(view?.latest.host).toBe(DEVICE);
  });

  it("does not call it a fallback when a later plain sighting reached the same address", () => {
    // An agent without the device address in the same tenant: only the "seen" time moved.
    const view = viewOf(entry(PREVIOUS, T2, { lastFallbackAt: T1, lastFallbackReason: "timeout" }));
    expect(view?.fallsBack).toBe(false);
    expect(view?.fallback).toEqual({ host: PREVIOUS, atMs: ms(T1), reason: "timeout" });
  });

  it("still calls it a fallback when the plain sighting was written late with an older time", () => {
    const view = viewOf(entry(PREVIOUS, T1, { lastFallbackAt: T2, lastFallbackReason: "connect" }));
    expect(view?.fallsBack).toBe(true);
  });

  it("prefers the fallback when two addresses were seen at the same instant", () => {
    expect(viewOf(entry(DEVICE, T2), fallbackEntry(PREVIOUS, T2, "dns"))?.latest.host).toBe(PREVIOUS);
    expect(viewOf(fallbackEntry(PREVIOUS, T2, "dns"), entry(DEVICE, T2))?.latest.host).toBe(PREVIOUS);
  });

  it("reports the newest of several fallbacks", () => {
    const view = viewOf(
      fallbackEntry(PREVIOUS, T1, "dns"),
      fallbackEntry(DEVICE_PLATFORM_NAME, T2, "timeout"),
      entry(DEVICE, T3),
    );
    expect(view?.fallback).toEqual({ host: DEVICE_PLATFORM_NAME, atMs: ms(T2), reason: "timeout" });
    expect(view?.fallsBack).toBe(false);
  });

  it("takes host, time and reason of a current fallback from the newest sighting alone", () => {
    // A late write left a newer fallback time at the other address than that address was last seen.
    const view = viewOf(
      entry(DEVICE_PLATFORM_NAME, T1, { lastFallbackAt: T3, lastFallbackReason: "dns" }),
      fallbackEntry(PREVIOUS, T2, "tls"),
    );
    expect(view?.latest.host).toBe(PREVIOUS);
    expect(view?.fallsBack).toBe(true);
    expect(view?.fallback).toEqual({ host: PREVIOUS, atMs: ms(T2), reason: "tls" });
  });

  it("keeps a fallback without a reason and names none", () => {
    expect(viewOf(entry(PREVIOUS, T1, { lastFallbackAt: T1 }))?.fallback).toEqual({ host: PREVIOUS, atMs: ms(T1), reason: null });
  });

  it("keeps the tenants apart and finds each without regard to case", () => {
    const views = indexTenantEndpoints([
      entry(DEVICE, T1, { tenantId: TENANT.toUpperCase() }),
      entry(PREVIOUS, T2, { tenantId: TENANT }),
      entry(PREVIOUS, T3, { tenantId: OTHER_TENANT }),
    ]);
    expect(views.size).toBe(2);
    expect(views.get(tenantKey(TENANT.toUpperCase()))?.latest).toMatchObject({ host: PREVIOUS, seenAtMs: ms(T2) });
    expect(views.get(tenantKey(OTHER_TENANT))?.latest).toMatchObject({ host: PREVIOUS, seenAtMs: ms(T3) });
  });

  it("leaves out an entry it cannot read, and a tenant with no readable entry", () => {
    expect(viewOf(entry(PREVIOUS, "soon"), entry(DEVICE, T1))?.latest.host).toBe(DEVICE);
    expect(viewOf(entry("", T2), entry(DEVICE, T1))?.latest.host).toBe(DEVICE);
    expect(viewOf(entry(PREVIOUS, "soon"))).toBeUndefined();
    expect(indexTenantEndpoints([]).size).toBe(0);
  });

  it("reads a fallback time it cannot parse as no fallback", () => {
    const view = viewOf(entry(PREVIOUS, T1, { lastFallbackAt: "soon", lastFallbackReason: "dns" }));
    expect(view?.fallback).toBeNull();
    expect(view?.fallsBack).toBe(false);
  });

  it("ranks an entry without a sighting time behind every real sighting", () => {
    // What the route sends for a row whose "seen" column is missing.
    expect(viewOf(entry(PREVIOUS, "0001-01-01T00:00:00"), entry(DEVICE, T1))?.latest.host).toBe(DEVICE);
  });
});

describe("parseMigrationSetting", () => {
  it("reads nothing from an empty setting", () => {
    for (const blank of [undefined, null, "", "   "]) {
      const setting = parseMigrationSetting(blank, blank);
      expect(setting.globalTarget).toBeNull();
      expect(setting.entries.size).toBe(0);
    }
  });

  it("keeps the global target as stored, without the blanks around it", () => {
    expect(parseMigrationSetting("  https://autopilotmonitor-api-eu.azurewebsites.net ", "").globalTarget)
      .toBe("https://autopilotmonitor-api-eu.azurewebsites.net");
  });

  it("reads each tenant's own entry, an entry without a target included", () => {
    const setting = parseMigrationSetting("", JSON.stringify({
      [TENANT.toUpperCase()]: "https://autopilotmonitor-api-eu.azurewebsites.net",
      [OTHER_TENANT]: "",
    }));
    expect(setting.entries.get(tenantKey(TENANT))).toBe("https://autopilotmonitor-api-eu.azurewebsites.net");
    expect(setting.entries.get(tenantKey(OTHER_TENANT))).toBe("");
    expect(setting.entries.has(tenantKey("99999999-0000-0000-0000-000000000000"))).toBe(false);
  });

  it("reads an entry whose target is null as an entry without a target", () => {
    expect(parseMigrationSetting("", `{"${TENANT}": null}`).entries.get(tenantKey(TENANT))).toBe("");
  });

  it("reads no entries at all from a value the backend cannot use", () => {
    const unusable = [
      "{ not json",
      "[]",
      `["${TENANT}"]`,
      '"text"',
      "7",
      "null",
      // One value that is no text spoils the whole object.
      `{"${TENANT}": "https://autopilotmonitor-api-eu.azurewebsites.net", "${OTHER_TENANT}": 5}`,
      `{"${TENANT}": {"target": "x"}}`,
      // The same tenant twice, told apart only by case.
      `{"${TENANT}": "", "${TENANT.toUpperCase()}": ""}`,
    ];
    for (const json of unusable) {
      expect(parseMigrationSetting("", json).entries.size, json).toBe(0);
    }
  });
});

describe("targetLabel", () => {
  it("shows the host of a stored URL and any other text as it is", () => {
    expect(targetLabel("https://autopilotmonitor-api-eu.azurewebsites.net")).toBe(PREVIOUS);
    expect(targetLabel("https://autopilotmonitor-api-eu.azurewebsites.net/")).toBe(PREVIOUS);
    expect(targetLabel("somewhere else")).toBe("somewhere else");
  });
});

describe("endpointFacetValues", () => {
  it("files a tenant under the address of its newest sighting", () => {
    expect(endpointFacetValues(viewOf(entry(DEVICE, T1)), undefined)).toEqual(["device"]);
    expect(endpointFacetValues(viewOf(entry(PREVIOUS, T1)), undefined)).toEqual(["previous"]);
    expect(endpointFacetValues(viewOf(entry(PORTAL, T1)), undefined)).toEqual(["other"]);
    expect(endpointFacetValues(undefined, undefined)).toEqual(["none"]);
  });

  it("adds whether the tenant falls back now or fell back earlier, never both", () => {
    expect(endpointFacetValues(viewOf(fallbackEntry(PREVIOUS, T2, "tls")), undefined)).toEqual(["previous", "falls-back"]);
    expect(endpointFacetValues(viewOf(fallbackEntry(PREVIOUS, T1, "tls"), entry(DEVICE, T2)), undefined))
      .toEqual(["device", "fell-back"]);
  });

  it("adds the pin for an entry of its own, with or without a target or a sighting", () => {
    expect(endpointFacetValues(viewOf(entry(PREVIOUS, T1)), "https://autopilotmonitor-api-eu.azurewebsites.net"))
      .toEqual(["previous", "pinned"]);
    expect(endpointFacetValues(viewOf(entry(DEVICE, T1)), "")).toEqual(["device", "pinned"]);
    expect(endpointFacetValues(undefined, "")).toEqual(["none", "pinned"]);
  });
});

describe("endpointBadges", () => {
  it("shows nothing for a tenant without a sighting and without an entry", () => {
    expect(endpointBadges(undefined, undefined, iso)).toEqual([]);
  });

  it("names the address of the newest sighting with its time and agent version", () => {
    expect(endpointBadges(viewOf(entry(DEVICE, T1, { lastAgentVersion: "2.0.1520" })), undefined, iso)).toEqual([{
      text: "agent.",
      tone: "context",
      title: `Devices last reported to ${DEVICE} on ${iso(ms(T1))}, agent 2.0.1520.`,
    }]);
    expect(endpointBadges(viewOf(entry(PREVIOUS, T2)), undefined, iso)).toEqual([{
      text: "Previous endpoint",
      tone: "context",
      title: `Devices last reported to ${PREVIOUS} on ${iso(ms(T2))}.`,
    }]);
    expect(endpointBadges(viewOf(entry(PORTAL, T1)), undefined, iso)[0]).toMatchObject({ text: "Other endpoint", tone: "context" });
  });

  it("turns into one Falls back pill when the newest sighting was a fallback", () => {
    const view = viewOf(entry(DEVICE, T1), fallbackEntry(PREVIOUS, T2, "server_certificate", { lastAgentVersion: "2.0.1520" }));
    expect(endpointBadges(view, undefined, iso)).toEqual([{
      text: "Falls back",
      tone: "attention",
      title: `A device fell back to ${PREVIOUS} on ${iso(ms(T2))} (server_certificate), agent 2.0.1520.`,
    }]);
  });

  it("names the time of the fallback, not an older sighting time a late write left behind", () => {
    const view = viewOf(entry(PREVIOUS, T1, { lastFallbackAt: T2, lastFallbackReason: "connect" }));
    expect(endpointBadges(view, undefined, iso)[0].title).toBe(`A device fell back to ${PREVIOUS} on ${iso(ms(T2))} (connect).`);
  });

  it("leaves the reason out when the entry carries none", () => {
    const view = viewOf(entry(PREVIOUS, T2, { lastFallbackAt: T2 }));
    expect(endpointBadges(view, undefined, iso)[0].title).toBe(`A device fell back to ${PREVIOUS} on ${iso(ms(T2))}.`);
  });

  it("mentions an earlier fallback in the hover text of the address pill", () => {
    const view = viewOf(fallbackEntry(PREVIOUS, T1, "tls"), entry(DEVICE, T2));
    expect(endpointBadges(view, undefined, iso)).toEqual([{
      text: "agent.",
      tone: "context",
      title: `Devices last reported to ${DEVICE} on ${iso(ms(T2))}. Last fallback: ${iso(ms(T1))} to ${PREVIOUS} (tls).`,
    }]);
  });

  it("shows a target that is no URL as it is stored, without the blanks around it", () => {
    expect(endpointBadges(undefined, "  somewhere else ", iso)[0].title)
      .toBe("Agent migration setting: this tenant's devices are sent to somewhere else.");
  });

  it("adds the pin with the host of its target", () => {
    const badges = endpointBadges(viewOf(entry(PREVIOUS, T1)), " https://autopilotmonitor-api-eu.azurewebsites.net ", iso);
    expect(badges.map((b) => b.text)).toEqual(["Previous endpoint", "Pinned"]);
    expect(badges[1]).toEqual({
      text: "Pinned",
      tone: "pinned",
      title: `Agent migration setting: this tenant's devices are sent to ${PREVIOUS}.`,
    });
  });

  it("says that an entry without a target keeps the tenant out of a global target", () => {
    for (const noTarget of ["", "   "]) {
      expect(endpointBadges(undefined, noTarget, iso)).toEqual([{
        text: "Pinned",
        tone: "pinned",
        title: "Agent migration setting: this tenant has an entry without a target, so a global target does not apply to it.",
      }]);
    }
  });
});
