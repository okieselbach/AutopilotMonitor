import { describe, expect, it } from "vitest";
import type { HealthCheck } from "@/lib/generated/wire-types.generated";
import {
  isUrlDetail,
  visibleHealthChecks,
  visibleHealthDetails,
  resolveMcpCardState,
  resolveIngestCardState,
  ingestEndpointBuilds,
  resolveLiveConnectionView,
  probeRequestFailure,
  summarizeHealthBanner,
  MCP_CARD,
  INGEST_CARD,
  MCP_WARMING_MAX_ATTEMPTS,
  MCP_WARMING_POLL_MS,
} from "../healthCheckView";

const checks: HealthCheck[] = [
  {
    name: "Storage Backend",
    description: "Data storage connectivity",
    status: "healthy",
    message: "Storage reachable (0ms)",
    details: { "Table endpoint": "https://example.table.core.windows.net" },
  },
  {
    name: "Agent Binaries",
    description: "Agent download package availability",
    status: "healthy",
    message: "Agent package and bootstrap script available (48ms)",
    details: {
      "Agent ZIP": "https://download.example.com/agent/Agent.zip",
      "Bootstrap script": "https://download.example.com/agent/Install.ps1",
      "Legacy blob (keepalive)": "https://legacy.blob.core.windows.net/agent",
    },
  },
  {
    name: "SignalR Quota",
    description: "Connection + daily message usage vs. plan limits",
    status: "healthy",
    message: "Within plan limits",
    details: { "Connections (max/1h)": "6/1000 (0%)", Resource: "/subscriptions/x" },
  },
  {
    name: "Poison Queues",
    description: "Async-worker dead-letter backlog",
    status: "healthy",
    message: "All poison queues empty",
    details: { "foo-poison": "0 messages" },
  },
  {
    name: "MCP Server",
    description: "AI query interface availability",
    status: "healthy",
    message: "MCP server reachable (6ms)",
    details: { "Server URL": "https://mcp.example.com", Version: "1.6.410" },
  },
];

describe("isUrlDetail", () => {
  it("recognises http(s) strings only", () => {
    expect(isUrlDetail("https://a.b")).toBe(true);
    expect(isUrlDetail("HTTP://a.b")).toBe(true);
    expect(isUrlDetail("1.6.410")).toBe(false);
    expect(isUrlDetail("/subscriptions/x")).toBe(false);
    expect(isUrlDetail(42)).toBe(false);
    expect(isUrlDetail(undefined)).toBe(false);
  });
});

describe("visibleHealthChecks", () => {
  it("returns the same reference in the operator view — nothing is hidden", () => {
    expect(visibleHealthChecks(checks, true)).toBe(checks);
  });

  it("drops SignalR Quota and Poison Queues outside the operator view, like the server does", () => {
    const names = visibleHealthChecks(checks, false).map((c) => c.name);
    expect(names).toEqual(["Storage Backend", "Agent Binaries", "MCP Server"]);
  });

  it("strips endpoint URLs from the remaining cards but keeps non-URL rows", () => {
    const visible = visibleHealthChecks(checks, false);
    expect(visible.find((c) => c.name === "Storage Backend")?.details).toBeUndefined();
    expect(visible.find((c) => c.name === "Agent Binaries")?.details).toBeUndefined();
    expect(visible.find((c) => c.name === "MCP Server")?.details).toEqual({ Version: "1.6.410" });
  });

  it("does not mutate the input", () => {
    const before = JSON.stringify(checks);
    visibleHealthChecks(checks, false);
    expect(JSON.stringify(checks)).toBe(before);
  });
});

describe("visibleHealthDetails", () => {
  it("passes undefined through and leaves the operator view untouched", () => {
    expect(visibleHealthDetails(undefined, false)).toBeUndefined();
    const d = { "Server URL": "https://mcp.example.com" };
    expect(visibleHealthDetails(d, true)).toBe(d);
  });

  it("returns undefined rather than an empty object when every row was a URL", () => {
    expect(visibleHealthDetails({ "Server URL": "https://mcp.example.com" }, false)).toBeUndefined();
  });
});

describe("resolveMcpCardState", () => {
  const warming = (message = "MCP server is starting (no answer within 3s; it scales to zero when idle)"): HealthCheck => ({
    name: "MCP Server",
    description: "AI query interface availability",
    status: "warming",
    message,
  });

  it("shows a checking card and rates nothing while the first probe is in flight", () => {
    const s = resolveMcpCardState({ check: null, loading: true, attempts: 0 });
    expect(s.display.status).toBe("checking");
    expect(s.ratedStatus).toBeNull();
    expect(s.shouldPoll).toBe(false);
  });

  it("stays neutral and not-yet-checked before anything ran", () => {
    const s = resolveMcpCardState({ check: null, loading: false, attempts: 0 });
    expect(s.display.status).toBe("unknown");
    expect(s.ratedStatus).toBeNull();
    expect(s.shouldPoll).toBe(false);
  });

  it("polls on a warming server and keeps it out of the banner", () => {
    const s = resolveMcpCardState({ check: warming(), loading: false, attempts: 0 });
    expect(s.display.status).toBe("warming");
    expect(s.ratedStatus).toBeNull();
    expect(s.shouldPoll).toBe(true);
    expect(s.display.message).toBe(`Starting instance… (attempt 1 of ${MCP_WARMING_MAX_ATTEMPTS})`);
  });

  it("does not carry the server's explanation into the card", () => {
    const s = resolveMcpCardState({ check: warming(), loading: false, attempts: 0 });
    expect(s.display.message).not.toContain("scales to zero");
  });

  it("keeps showing warming while the next probe runs, so the card cannot flicker", () => {
    const s = resolveMcpCardState({ check: warming(), loading: true, attempts: 3 });
    expect(s.display.status).toBe("warming");
    expect(s.display.message).toContain(`attempt 4 of ${MCP_WARMING_MAX_ATTEMPTS}`);
    expect(s.shouldPoll).toBe(true);
  });

  it("turns a never-arriving container into a real warning once the re-polls are spent", () => {
    const s = resolveMcpCardState({ check: warming(), loading: false, attempts: MCP_WARMING_MAX_ATTEMPTS });
    expect(s.display.status).toBe("warning");
    expect(s.ratedStatus).toBe("warning");
    expect(s.shouldPoll).toBe(false);
    // The stated budget must be the one actually spent, not a number that drifted.
    expect(s.display.message).toContain(
      `~${Math.round((MCP_WARMING_MAX_ATTEMPTS * MCP_WARMING_POLL_MS) / 1000)}s`,
    );
  });

  it("rates a healthy server and stops polling", () => {
    const check: HealthCheck = { name: "MCP Server", description: "d", status: "healthy", message: "MCP server reachable (41ms)" };
    const s = resolveMcpCardState({ check, loading: false, attempts: 2 });
    expect(s.display).toBe(check);
    expect(s.ratedStatus).toBe("healthy");
    expect(s.shouldPoll).toBe(false);
  });

  it("keeps a not-permitted (unknown) card out of the banner", () => {
    const check: HealthCheck = { name: "MCP Server", description: "d", status: "unknown", message: "Not permitted" };
    const s = resolveMcpCardState({ check, loading: false, attempts: 0 });
    expect(s.ratedStatus).toBeNull();
    expect(s.shouldPoll).toBe(false);
  });

  it("rates an unhealthy server into the banner", () => {
    const check: HealthCheck = { name: "MCP Server", description: "d", status: "unhealthy", message: "MCP server returned 503" };
    const s = resolveMcpCardState({ check, loading: false, attempts: 0 });
    expect(s.ratedStatus).toBe("unhealthy");
    expect(s.shouldPoll).toBe(false);
  });
});

describe("resolveIngestCardState", () => {
  it("shows the device card as checking, under its own name, while the probe runs", () => {
    const s = resolveIngestCardState({ check: null, loading: true });
    expect(s.display).toMatchObject({ name: "Telemetry Ingest", status: "checking", message: "Probing device endpoints…" });
    expect(s.ratedStatus).toBeNull();
    expect(s.shouldPoll).toBe(false);
  });

  it("rates the answer into the banner and never asks for a re-poll", () => {
    const healthy: HealthCheck = { name: "Telemetry Ingest", description: "d", status: "healthy", message: "Device endpoints reachable" };
    const slow: HealthCheck = { ...healthy, status: "warning", message: "Device endpoint did not answer within 10s" };
    expect(resolveIngestCardState({ check: healthy, loading: false })).toEqual({ display: healthy, ratedStatus: "healthy", shouldPoll: false });
    expect(resolveIngestCardState({ check: slow, loading: false })).toEqual({ display: slow, ratedStatus: "warning", shouldPoll: false });
  });

  it("keeps a refused caller's card out of the banner", () => {
    const refused = probeRequestFailure(INGEST_CARD, { httpStatus: 403 });
    expect(resolveIngestCardState({ check: refused, loading: false }).ratedStatus).toBeNull();
  });
});

describe("ingestEndpointBuilds", () => {
  const check: HealthCheck = { name: "Telemetry Ingest", description: "d", status: "healthy", message: "Device endpoints reachable" };

  it("hands out the build of each address in the order the server sent them", () => {
    const builds = [
      { key: "device", endpoint: "Device endpoint", version: "1.5.1371", commitHash: "ea5eece", buildUtc: "2026-12-12T22:10:00Z" },
      { key: "legacy", endpoint: "Background Jobs", note: "What it does.", version: "1.5.1370" },
    ];
    expect(ingestEndpointBuilds({ timestamp: "2026-12-13T10:00:00Z", check, builds })).toEqual(builds);
  });

  it("has no build before the probe answered, and none from a backend that sends no list yet", () => {
    expect(ingestEndpointBuilds(null)).toEqual([]);
    // What a backend older than this page answers: the build of one address as top-level keys.
    const older = JSON.parse('{"timestamp":"2026-12-13T10:00:00Z","check":{"name":"Telemetry Ingest","description":"d","status":"healthy","message":"m"},"version":"1.5.1371","commitHash":"ea5eece"}');
    expect(ingestEndpointBuilds(older)).toEqual([]);
  });
});

describe("probeRequestFailure", () => {
  it("keeps a refusal neutral and names the card", () => {
    expect(probeRequestFailure(MCP_CARD, { httpStatus: 403 })).toEqual({
      name: "MCP Server",
      description: "AI query interface availability",
      status: "unknown",
      message: "Not permitted to view the MCP server status",
    });
    expect(probeRequestFailure(INGEST_CARD, { httpStatus: 403 })).toMatchObject({
      name: "Telemetry Ingest",
      status: "unknown",
      message: "Not permitted to view the device endpoint status",
    });
  });

  it("reports any other HTTP error of the status request as a fault", () => {
    expect(probeRequestFailure(MCP_CARD, { httpStatus: 500 })).toMatchObject({ status: "unhealthy", message: "MCP status check failed (HTTP 500)" });
    expect(probeRequestFailure(INGEST_CARD, { httpStatus: 502 })).toMatchObject({
      status: "unhealthy",
      message: "Device endpoint status check failed (HTTP 502)",
    });
  });

  it("reads the page's own timeout as a starting MCP container, and as a warning for the device API", () => {
    // The MCP card keeps polling on "warming"; the device API has no cold start that long.
    expect(probeRequestFailure(MCP_CARD, { timedOut: true }).status).toBe("warming");
    expect(probeRequestFailure(INGEST_CARD, { timedOut: true })).toMatchObject({
      status: "warning",
      message: "Device endpoint status check timed out",
    });
  });

  it("falls back to a warning with the error's own words", () => {
    expect(probeRequestFailure(MCP_CARD, { message: "Your session has expired." })).toMatchObject({ status: "warning", message: "Your session has expired." });
    expect(probeRequestFailure(INGEST_CARD, {})).toMatchObject({ status: "warning", message: "Device endpoint status check could not complete" });
  });
});

describe("summarizeHealthBanner", () => {
  const batch = checks.filter((c) => c.name !== "MCP Server");
  const healthyPage = {
    serverOverallStatus: "healthy",
    connectionStatus: "healthy",
    ratedProbes: ["healthy", "healthy"],
  };

  it("counts the batch cards, the live connection and both probes in the operator view", () => {
    expect(summarizeHealthBanner({ ...healthyPage, visibleChecks: visibleHealthChecks(batch, true) })).toEqual({
      status: "healthy",
      healthy: 7,
      total: 7,
    });
  });

  it("counts only the cards a tenant admin sees when the operator view is off", () => {
    expect(summarizeHealthBanner({ ...healthyPage, visibleChecks: visibleHealthChecks(batch, false) })).toEqual({
      status: "healthy",
      healthy: 5,
      total: 5,
    });
  });

  it("leaves a probe that is still checking out of the count and the status", () => {
    const banner = summarizeHealthBanner({ ...healthyPage, visibleChecks: batch, ratedProbes: [null, "healthy"] });
    expect(banner).toEqual({ status: "healthy", healthy: 6, total: 6 });
  });

  it("counts a rated probe that is not healthy in the total only", () => {
    const banner = summarizeHealthBanner({ ...healthyPage, visibleChecks: batch, ratedProbes: ["healthy", "warning"] });
    expect(banner).toEqual({ status: "warning", healthy: 6, total: 7 });
  });

  it("lets the worst status win, whichever of the three sources reports it", () => {
    const worst = (over: Partial<typeof healthyPage>) =>
      summarizeHealthBanner({ ...healthyPage, visibleChecks: batch, ...over }).status;
    expect(worst({ serverOverallStatus: "warning" })).toBe("warning");
    expect(worst({ serverOverallStatus: "unhealthy", connectionStatus: "warning" })).toBe("unhealthy");
    expect(worst({ connectionStatus: "unhealthy", ratedProbes: ["warning", "healthy"] })).toBe("unhealthy");
    expect(worst({ ratedProbes: ["warning", "unhealthy"] })).toBe("unhealthy");
  });

  it("counts a failing batch card and a lost connection as not healthy", () => {
    const oneDown = batch.map((c) => (c.name === "Agent Binaries" ? { ...c, status: "unhealthy" } : c));
    const banner = summarizeHealthBanner({
      visibleChecks: oneDown,
      serverOverallStatus: "unhealthy",
      connectionStatus: "unhealthy",
      ratedProbes: ["healthy", "healthy"],
    });
    expect(banner).toEqual({ status: "unhealthy", healthy: 5, total: 7 });
  });
});

describe("resolveLiveConnectionView", () => {
  it("shows WebSockets without a hint", () => {
    expect(resolveLiveConnectionView(false, "WebSockets")).toEqual({ transportLabel: "WebSockets", hint: null, canRetry: false });
  });

  it("names the fallback transport and says WebSockets are blocked", () => {
    for (const [transport, label] of [["LongPolling", "LongPolling"], ["ServerSentEvents", "Server-Sent Events"]] as const) {
      const v = resolveLiveConnectionView(false, transport);
      expect(v.transportLabel).toBe(label);
      expect(v.hint).toContain("blocks WebSockets");
      expect(v.canRetry).toBe(false);
    }
  });

  it("offers Try again after a give-up, whatever transport was last seen", () => {
    for (const transport of [null, "LongPolling"] as const) {
      const v = resolveLiveConnectionView(true, transport);
      expect(v).toEqual({ transportLabel: "—", hint: "This browser's network blocks the live-update service.", canRetry: true });
    }
  });

  it("stays quiet while no connection exists yet and when the transport is unknown", () => {
    expect(resolveLiveConnectionView(false, null)).toEqual({ transportLabel: "—", hint: null, canRetry: false });
    expect(resolveLiveConnectionView(false, "Unknown").hint).toBeNull();
  });
});
