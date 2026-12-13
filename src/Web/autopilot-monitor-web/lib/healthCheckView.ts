import type { HealthCheck, IngestEndpointBuild, IngestHealthCheckResponse } from "@/lib/generated/wire-types.generated";
import type { SignalRTransport } from "@/lib/signalrTransport";

/**
 * Presentation-side mirror of the server's operator-only rule for the detailed health report
 * (HealthCheckFunction.GetDetailedHealthCheck): the server strips these for non-Global-Admins,
 * and this makes the page match that shape when the Global-Admin VIEW is off (demo mode), so a
 * live demo looks exactly like a tenant admin's page. Pure logic, no DOM — see lib/demoMode.ts.
 *
 * NOT a security boundary: the real gate is the server, which never sends this data to non-GAs.
 */

/** Checks the server only returns to Global Admins: internal infrastructure topology. */
export const OPERATOR_ONLY_CHECKS: ReadonlySet<string> = new Set(["SignalR Quota", "Poison Queues"]);

/** True for detail values that are URLs — the server includes these only for Global Admins. */
export function isUrlDetail(value: unknown): value is string {
  return typeof value === "string" && /^https?:\/\//i.test(value);
}

/**
 * Drops the operator-only cards and the endpoint-URL detail rows unless the operator view is on.
 * Returns the input untouched (same reference) when nothing needs hiding.
 */
export function visibleHealthChecks(checks: readonly HealthCheck[], operatorView: boolean): HealthCheck[] {
  if (operatorView) return checks as HealthCheck[];
  return checks
    .filter((c) => !OPERATOR_ONLY_CHECKS.has(c.name))
    .map((c) => ({ ...c, details: visibleHealthDetails(c.details, false) }));
}

// ── Overall banner ──────────────────────────────────────────────────────────────

export interface HealthBanner {
  /** The worst status over the server's aggregate, the live connection and the rated probes. */
  status: "healthy" | "warning" | "unhealthy";
  healthy: number;
  total: number;
}

/**
 * The overall banner. It counts the cards on the page: the batch cards the viewer sees, the
 * live-connection card and each probe card that is rated. A probe that is still checking,
 * warming or not viewable rates as null and counts nowhere, so a cold start never flips the
 * banner. Pass the visible batch cards, not the server's full list: with the Global-Admin view
 * off the count then equals a tenant admin's, whose list the server already shortened.
 */
export function summarizeHealthBanner(args: {
  visibleChecks: readonly HealthCheck[];
  serverOverallStatus: string;
  connectionStatus: string;
  ratedProbes: readonly (string | null)[];
}): HealthBanner {
  const rated = args.ratedProbes.filter((status): status is string => status !== null);
  const statuses = [args.serverOverallStatus, args.connectionStatus, ...rated];
  return {
    status: statuses.includes("unhealthy") ? "unhealthy" : statuses.includes("warning") ? "warning" : "healthy",
    healthy:
      args.visibleChecks.filter((check) => check.status === "healthy").length +
      (args.connectionStatus === "healthy" ? 1 : 0) +
      rated.filter((status) => status === "healthy").length,
    total: args.visibleChecks.length + 1 + rated.length,
  };
}

// ── Probe cards (MCP server, device endpoints): fetched on their own track ──────

/**
 * The MCP Container App runs minReplicas=0. A cold start is 20-30s of Container Apps
 * activation, so the backend probe gives up after ~3s and answers status "warming"
 * (see HealthCheckService.CheckMcpServerAsync) rather than holding the request. The card
 * then re-polls on its own until the replica is up.
 *
 * 5s x 12 attempts ≈ 60s of coverage. The measured activation is 13-25s (worst observed
 * first byte 31.5s), but a 40s budget was seen to expire on a real cold start — Container
 * Apps activation has no upper bound we control — so the budget is 60s. Shorter intervals
 * buy nothing (every attempt costs the backend a 3s held request), and stretching it much
 * further would turn a genuinely broken container into a silent forever-spinner instead of
 * an honest warning.
 */
export const MCP_WARMING_POLL_MS = 5_000;
export const MCP_WARMING_MAX_ATTEMPTS = 12;

/**
 * Client-side budget for one probe. Comfortably above the backend's ~3s answer, and
 * deliberately NOT tighter: authenticatedFetch reuses the caller's signal for its 401
 * retry, so a nearly-spent budget would abort the retry on arrival.
 */
export const MCP_PROBE_TIMEOUT_MS = 10_000;

/**
 * A card whose check the page fetches on its own request, beside the batch of the other cards:
 * the probed service can take seconds to answer (or to fail), and must not hold the others back.
 */
export interface ProbeCard {
  name: string;
  description: string;
  /** The line shown while the first probe is in flight. */
  probing: string;
  /** The line for a caller the server refuses (403). */
  notPermitted: string;
  /** Subject of the lines about a status request that itself failed, e.g. "MCP status check". */
  requestLabel: string;
  /** What the page's own request budget running out means for this card. */
  onTimeout: { status: string; message: string };
}

export const MCP_CARD: ProbeCard = {
  name: "MCP Server",
  description: "AI query interface availability",
  probing: "Probing MCP server…",
  notPermitted: "Not permitted to view the MCP server status",
  requestLabel: "MCP status check",
  // The same thing the server's own budget means: the container is still starting. Staying on
  // the warming track keeps the re-poll going. Never rendered: resolveMcpCardState writes the
  // warming line itself; it keeps the object honest for anything that reads the raw check.
  onTimeout: { status: "warming", message: "MCP server is starting (probe timed out)" },
};

/**
 * The device endpoints: the addresses enrolling devices report to, each a Function App of its
 * own, probed from the API the portal talks to (HealthCheckService.CheckTelemetryIngestAsync).
 * The probe answers once, within a budget that covers a cold start, so this card has no re-poll
 * loop. The server writes the card: its status, its message and one row per address.
 */
export const INGEST_CARD: ProbeCard = {
  name: "Telemetry Ingest",
  description: "Device endpoint availability",
  probing: "Probing device endpoints…",
  notPermitted: "Not permitted to view the device endpoint status",
  requestLabel: "Device endpoint status check",
  onTimeout: { status: "warning", message: "Device endpoint status check timed out" },
};

/**
 * The card for a status request that itself failed, as opposed to the probed service answering
 * with a verdict. A refusal (403) stays neutral; any other HTTP error is a fault.
 */
export function probeRequestFailure(
  card: ProbeCard,
  failure: { httpStatus?: number; timedOut?: boolean; message?: string },
): HealthCheck {
  const base = { name: card.name, description: card.description };
  if (failure.httpStatus === 403) return { ...base, status: "unknown", message: card.notPermitted };
  if (failure.httpStatus !== undefined) {
    return { ...base, status: "unhealthy", message: `${card.requestLabel} failed (HTTP ${failure.httpStatus})` };
  }
  if (failure.timedOut) return { ...base, ...card.onTimeout };
  return { ...base, status: "warning", message: failure.message ?? `${card.requestLabel} could not complete` };
}

export interface McpCardState {
  /** What the card renders. */
  display: HealthCheck;
  /** What the overall banner and the healthy/total counts may use — null = stay neutral. */
  ratedStatus: string | null;
  /** Whether the page should keep re-probing on the warming cadence. */
  shouldPoll: boolean;
}

/**
 * Single source of truth for the MCP card: display, banner rating and whether to keep
 * polling. Pure so it can be tested without a DOM (the web suite runs on node).
 *
 * A cold start must never colour the overall banner — scaling from zero is expected
 * behaviour, not a degraded platform — so "warming" rates as null exactly the way
 * "unknown" already does. Only once the re-polls are exhausted does it become a real
 * warning, because by then the container genuinely is not coming up.
 */
export function resolveMcpCardState(args: {
  check: HealthCheck | null;
  loading: boolean;
  attempts: number;
}): McpCardState {
  return resolveProbeCardState(MCP_CARD, args);
}

/**
 * The device endpoint card: display and banner rating. It never polls: a probe that is still
 * running shows "checking" and rates nothing, like the MCP card's first probe.
 */
export function resolveIngestCardState(args: { check: HealthCheck | null; loading: boolean }): McpCardState {
  return resolveProbeCardState(INGEST_CARD, { ...args, attempts: 0 });
}

/**
 * The builds the device endpoints named, one per address that sent one. An answer without the
 * list comes from a backend older than this page (a deploy in between): no build then, as before
 * the probe has answered.
 */
export function ingestEndpointBuilds(data: IngestHealthCheckResponse | null): IngestEndpointBuild[] {
  return data?.builds ?? [];
}

function resolveProbeCardState(
  card: ProbeCard,
  args: { check: HealthCheck | null; loading: boolean; attempts: number },
): McpCardState {
  const { check, loading, attempts } = args;
  const base = { name: card.name, description: card.description };

  if (check?.status === "warming") {
    const exhausted = attempts >= MCP_WARMING_MAX_ATTEMPTS;
    if (exhausted) {
      return {
        display: {
          ...base,
          status: "warning",
          message: `Instance did not start within ~${Math.round((MCP_WARMING_MAX_ATTEMPTS * MCP_WARMING_POLL_MS) / 1000)}s — use Re-check.`,
        },
        ratedStatus: "warning",
        shouldPoll: false,
      };
    }
    // Deliberately keeps showing "warming" while the next probe is in flight: switching to
    // "checking" every 5s would make the card flicker for the whole cold start.
    //
    // The card owns this wording and ignores check.message on purpose: a scale-from-zero is
    // routine, nobody watching the page needs the probe budget or the mechanics of it (they
    // stay in the backend log and in the API message), and the two warming sources — the
    // server's own "warming" and a client-side probe timeout — must read identically.
    return {
      display: {
        ...base,
        status: "warming",
        message: `Starting instance… (attempt ${attempts + 1} of ${MCP_WARMING_MAX_ATTEMPTS})`,
        details: check.details,
      },
      ratedStatus: null,
      shouldPoll: true,
    };
  }

  if (loading) {
    return {
      display: { ...base, status: "checking", message: card.probing },
      ratedStatus: null,
      shouldPoll: false,
    };
  }

  if (!check) {
    return {
      display: { ...base, status: "unknown", message: "Not checked yet" },
      ratedStatus: null,
      shouldPoll: false,
    };
  }

  return {
    display: check,
    ratedStatus: check.status === "unknown" ? null : check.status,
    shouldPoll: false,
  };
}

/** Removes URL-valued rows unless the operator view is on; undefined when nothing is left. */
export function visibleHealthDetails(
  details: Record<string, unknown> | undefined,
  operatorView: boolean,
): Record<string, unknown> | undefined {
  if (!details || operatorView) return details;
  const kept = Object.entries(details).filter(([, v]) => !isUrlDetail(v));
  return kept.length > 0 ? Object.fromEntries(kept) : undefined;
}

// ── Live Updates card: transport, and the hint when the network is in the way ──

const TRANSPORT_LABELS: Record<SignalRTransport, string> = {
  WebSockets: "WebSockets",
  ServerSentEvents: "Server-Sent Events",
  LongPolling: "LongPolling",
  Unknown: "Unknown",
};

export interface LiveConnectionView {
  /** The Transport detail row; "—" while there is no connection. */
  transportLabel: string;
  /** A sentence about the browser's network, shown with the article link; null when nothing is in the way. */
  hint: string | null;
  /** Whether the card offers Try again: only after the first start gave up. */
  canRetry: boolean;
}

/**
 * The client tries WebSockets first, so a connection on a fallback transport means the browser's network
 * refused WebSockets to the live-update service; a start that gave up means it refused the service as a whole.
 * "Unknown" proves neither and stays without a hint.
 */
export function resolveLiveConnectionView(
  startFailed: boolean,
  transport: SignalRTransport | null,
): LiveConnectionView {
  if (startFailed) {
    return {
      transportLabel: "—",
      hint: "This browser's network blocks the live-update service.",
      canRetry: true,
    };
  }
  if (transport === "ServerSentEvents" || transport === "LongPolling") {
    return {
      transportLabel: TRANSPORT_LABELS[transport],
      hint: "This browser's network blocks WebSockets, so live updates take a slower fallback.",
      canRetry: false,
    };
  }
  return { transportLabel: transport ? TRANSPORT_LABELS[transport] : "—", hint: null, canRetry: false };
}
