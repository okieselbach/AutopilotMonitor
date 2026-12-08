import { describe, expect, it } from "vitest";
import {
  buildOwnOriginNonApiPatterns,
  isExcludedRequest,
  PAGE_VIEW_BASE_TYPES,
  redactCredentialQuery,
  scrubDependencyUrls,
  scrubPageViewUrls,
  shouldDropDependency,
  stripUrlFragment,
} from "../webTelemetryExclusions";

const PORTAL = "https://portal.example.test";
const WWW = "https://www.example.test";
const API = "https://api.example.test";

describe("web telemetry dependency exclusions", () => {
  const patterns = buildOwnOriginNonApiPatterns([PORTAL, WWW, "http://localhost:3000"]);

  it.each([
    ["relative static JSON", "/whats-new.json"],
    ["relative version probe", "/version.json?ts=1"],
    ["router HEAD self-request (page URL)", `${PORTAL}/dashboard/?ruleId=ANALYZE-ESP-005`],
    ["RSC segment payload", `${PORTAL}/fleet-health/__next.fleet-health.__PAGE__.txt?_rsc=abc`],
    ["RSC full payload", `${WWW}/get-started/index.txt?_rsc=abc`],
    ["landing manifest on www", `${WWW}/platform-stats.json`],
    ["mixed case is normalised like the SDK does", `${PORTAL.toUpperCase()}/Dashboard/`],
  ])("drops %s", (_name, url) => {
    expect(isExcludedRequest(url, patterns)).toBe(true);
  });

  it.each([
    ["API call on the API host", `${API}/api/stats/sessions?days=7`],
    ["SignalR negotiate", `${API}/api/realtime/negotiate?negotiateVersion=1`],
    ["same-origin API through the dev proxy", "http://localhost:3000/api/auth/me"],
    ["relative API call", "/api/sessions?pageSize=10"],
    ["Entra token endpoint", "https://login.microsoftonline.com/organizations/oauth2/v2.0/token"],
    ["Graph photo", "https://graph.microsoft.com/v1.0/me/photos/64x64/$value"],
    ["a foreign origin that merely starts like ours", `${PORTAL}.evil.test/x`],
  ])("keeps %s", (_name, url) => {
    expect(isExcludedRequest(url, patterns)).toBe(false);
  });

  it("dedupes origins and skips values that are not URLs", () => {
    const p = buildOwnOriginNonApiPatterns([PORTAL, `${PORTAL}/some/path`, "not a url", "", PORTAL.toUpperCase()]);
    // the relative rule plus exactly one origin rule
    expect(p).toHaveLength(2);
    expect(isExcludedRequest(`${PORTAL}/about/`, p)).toBe(true);
  });

  it("always carries the relative rule even without origins", () => {
    const p = buildOwnOriginNonApiPatterns([]);
    expect(p).toHaveLength(1);
    expect(isExcludedRequest("/whats-new.json", p)).toBe(true);
    expect(isExcludedRequest("/api/x", p)).toBe(false);
  });
  describe("dependency initializer decision (URL-object fetches bypass the SDK's own pattern check)", () => {
    it.each([
      ["router segment prefetch", { name: "GET /apps/__next._tree.txt?_rsc=x", target: `${PORTAL}/apps/__next._tree.txt?_rsc=x` }],
      ["router HEAD self-request", { name: "HEAD https://portal.example.test/apps/", target: `${PORTAL}/apps/` }],
      ["full route payload, only data carries the URL", { name: "GET /audit/index.txt?_rsc=y", data: `${WWW}/audit/index.txt?_rsc=y` }],
      ["static JSON resolved from a relative fetch", { name: "GET /whats-new.json", target: `${WWW}/whats-new.json` }],
    ])("drops %s", (_name, item) => {
      expect(shouldDropDependency(item, patterns)).toBe(true);
    });

    it.each([
      ["API call", { name: "GET /api/stats/sessions?days=7", target: `${API}/api/stats/sessions?days=7` }],
      ["same-origin API through the dev proxy", { name: "POST /api/realtime/groups/join", target: "http://localhost:3000/api/realtime/groups/join" }],
      ["token endpoint (relative name, foreign host)", { name: "POST /organizations/oauth2/v2.0/token", target: "https://login.microsoftonline.com/organizations/oauth2/v2.0/token" }],
      ["only a relative name, no absolute URL to judge", { name: "GET /whats-new.json" }],
      ["a bare host as target", { target: "portal.example.test" }],
      ["empty item", {}],
    ])("keeps %s", (_name, item) => {
      expect(shouldDropDependency(item, patterns)).toBe(false);
    });
  });
});

describe("page-view fragment stripping (the pairing code never reaches pageViews.url)", () => {
  const PAIR = `${PORTAL}/push/pair/#p=7Q3MK9T2XH4`;

  it("cuts the fragment and keeps the rest of the URL", () => {
    expect(stripUrlFragment(PAIR)).toBe(`${PORTAL}/push/pair/`);
    expect(stripUrlFragment(`${PORTAL}/push/#e/abc`)).toBe(`${PORTAL}/push/`);
    expect(stripUrlFragment(`${PORTAL}/sessions?id=1#x#y`)).toBe(`${PORTAL}/sessions?id=1`);
    expect(stripUrlFragment(`${PORTAL}/sessions?id=1`)).toBe(`${PORTAL}/sessions?id=1`);
    expect(stripUrlFragment("")).toBe("");
  });

  it.each(PAGE_VIEW_BASE_TYPES.map((t) => [t]))("strips uri and refUri of a %s item in place", (baseType) => {
    const envelope = { baseType, baseData: { name: "Pair", uri: PAIR, refUri: `${PORTAL}/push/#e/abc`, duration: 12 } };
    expect(scrubPageViewUrls(envelope)).toBe(true);
    expect(envelope.baseData).toEqual({ name: "Pair", uri: `${PORTAL}/push/pair/`, refUri: `${PORTAL}/push/`, duration: 12 });
  });

  it("reports no change for a page view without a fragment and never touches other fields", () => {
    const envelope = { baseType: "PageviewData", baseData: { uri: `${PORTAL}/dashboard/`, name: "Dashboard#1" } };
    expect(scrubPageViewUrls(envelope)).toBe(false);
    expect(envelope.baseData).toEqual({ uri: `${PORTAL}/dashboard/`, name: "Dashboard#1" });
  });

  it("leaves other item kinds and malformed items alone", () => {
    const dependency = { baseType: "RemoteDependencyData", baseData: { uri: PAIR, target: PAIR } };
    expect(scrubPageViewUrls(dependency)).toBe(false);
    expect(dependency.baseData.uri).toBe(PAIR);
    expect(scrubPageViewUrls({ baseType: "PageviewData" })).toBe(false);
    expect(scrubPageViewUrls({ baseData: { uri: PAIR } })).toBe(false);
    expect(scrubPageViewUrls({ baseType: "PageviewData", baseData: { uri: 42, refUri: null } })).toBe(false);
  });
});

describe("credential query values (the invitation token and the unsubscribe token never reach telemetry)", () => {
  it.each([
    [`${PORTAL}/delegations/accept/?token=eyJ.payload.sig`, `${PORTAL}/delegations/accept/?token=redacted`],
    [`${API}/api/notifications/email-updates/unsubscribe?t=AbC123_-xyzAbC123_-xy`, `${API}/api/notifications/email-updates/unsubscribe?t=redacted`],
    [`${API}/api/ops/alert-webhook?secret=s3cr3t`, `${API}/api/ops/alert-webhook?secret=redacted`],
    // Names compare decoded and without case, the way the server reads them.
    [`${API}/api/x?T=1&TOKEN=2&%74=3`, `${API}/api/x?T=redacted&TOKEN=redacted&%74=redacted`],
    // Every occurrence; the other parameters and the fragment stay as written.
    [`${API}/api/x?tenantId=abc&t=1&t=2&days=7#t=frag`, `${API}/api/x?tenantId=abc&t=redacted&t=redacted&days=7#t=frag`],
    ["/api/delegations/accept?token=abc", "/api/delegations/accept?token=redacted"],
    ["GET /api/delegations/accept?token=abc", "GET /api/delegations/accept?token=redacted"],
    [`${API}/api/x?t=`, `${API}/api/x?t=redacted`],
  ])("redacts %s", (url, expected) => {
    expect(redactCredentialQuery(url)).toBe(expected);
  });

  it.each([
    `${PORTAL}/sessions?tenantId=abc&days=7`,
    `${PORTAL}/sessions?tt=1&at=2&tokens=3`,
    `${PORTAL}/sessions?t`,
    `${PORTAL}/sessions?a=1&&b=2`,
    `${PORTAL}/push/pair/#p=7Q3MK9T2XH4?t=x`,
    `${PORTAL}/dashboard/`,
    `${API}/api/x?%E0%A4%A=1`,
    "",
  ])("leaves %s exactly as written", (url) => {
    expect(redactCredentialQuery(url)).toBe(url);
  });

  it.each(PAGE_VIEW_BASE_TYPES.map((t) => [t]))("cuts the fragment and redacts the query of a %s item", (baseType) => {
    const envelope = {
      baseType,
      baseData: { uri: `${PORTAL}/delegations/accept/?token=abc#x`, refUri: `${PORTAL}/settings/?token=def` },
    };
    expect(scrubPageViewUrls(envelope)).toBe(true);
    expect(envelope.baseData).toEqual({
      uri: `${PORTAL}/delegations/accept/?token=redacted`,
      refUri: `${PORTAL}/settings/?token=redacted`,
    });
  });

  it("redacts name, target and data of a kept dependency in place and nothing else", () => {
    const item = {
      name: "POST /api/notifications/email-updates/unsubscribe?t=abc",
      target: `${API}/api/notifications/email-updates/unsubscribe?t=abc`,
      data: `${API}/api/notifications/email-updates/unsubscribe?t=abc`,
      duration: 12,
    };
    expect(scrubDependencyUrls(item)).toBe(true);
    expect(item).toEqual({
      name: "POST /api/notifications/email-updates/unsubscribe?t=redacted",
      target: `${API}/api/notifications/email-updates/unsubscribe?t=redacted`,
      data: `${API}/api/notifications/email-updates/unsubscribe?t=redacted`,
      duration: 12,
    });
  });

  it("reports no change for a dependency without credentials or without URL fields", () => {
    const item = { name: "GET /api/sessions?days=7", target: `${API}/api/sessions?days=7` };
    expect(scrubDependencyUrls(item)).toBe(false);
    expect(item).toEqual({ name: "GET /api/sessions?days=7", target: `${API}/api/sessions?days=7` });
    expect(scrubDependencyUrls({})).toBe(false);
  });
});
