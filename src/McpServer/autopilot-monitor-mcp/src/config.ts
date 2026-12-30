/**
 * Central configuration for the MCP server.
 *
 * Single source of truth for the backend API base URL. Previously the
 * hard-coded production host was copy-pasted into client.ts, access-guard.ts
 * and the test helpers — three independent fallbacks that could drift and
 * silently send real user Bearer tokens to the wrong host. This module makes
 * the resolution one decision, logs the effective value at boot, and fails
 * fast in production rather than defaulting (matching the fail-fast posture in
 * oauth.ts).
 */
import type { Request } from 'express';

/**
 * The backend runs as three Function Apps from one build. The background jobs app runs every timer
 * and queue trigger and still serves the legacy device host, which is this address;
 * get_platform(view="deployment") reads its live build. The app for devices has no URL here: it takes no request without a client certificate.
 */
export const JOBS_API_BASE_URL = 'https://autopilotmonitor-api-eu.azurewebsites.net';

/**
 * The portal API serves everything that needs no device certificate: the portal and this
 * server. It is the backend this server calls unless AUTOPILOT_API_URL says otherwise.
 */
export const PORTAL_API_BASE_URL = 'https://api.autopilotmonitor.com';

const DEFAULT_API_BASE_URL = PORTAL_API_BASE_URL;

function resolveApiBaseUrl(): string {
  const fromEnv = process.env.AUTOPILOT_API_URL?.trim();
  if (fromEnv) return fromEnv.replace(/\/+$/, '');
  if (process.env.NODE_ENV === 'production') {
    throw new Error(
      'AUTOPILOT_API_URL must be set in production — refusing to default to ' +
      `${DEFAULT_API_BASE_URL} and risk forwarding user tokens to the wrong host.`,
    );
  }
  return DEFAULT_API_BASE_URL;
}

/** Resolved backend API base URL (no trailing slash). */
export const API_BASE_URL = resolveApiBaseUrl();

/** Entra ID login/token authority host (no trailing slash). */
export const ENTRA_LOGIN_BASE_URL = 'https://login.microsoftonline.com';

/** The product homepage — advertised as serverInfo.websiteUrl. */
export const WEBSITE_BASE_URL = 'https://www.autopilotmonitor.com';

/** Published customer documentation — base for citable search_knowledge(source="docs") links. */
export const DOCS_BASE_URL = 'https://docs.autopilotmonitor.com';

/** The customer portal (SWA); serves /version.json with the deployed commit. */
export const PORTAL_BASE_URL = 'https://portal.autopilotmonitor.com';

/**
 * Where someone whose AI client cannot sign in yet asks for it: the issue form of the public
 * repository. The OAuth proxy names it when it refuses a callback address it does not know.
 */
export const AI_CLIENT_REQUEST_URL = 'https://github.com/okieselbach/AutopilotMonitor/issues/new?template=ai-client.yml';

/** The customer documentation's page on connecting an AI client; where a browser opening this server's root lands. */
export const MCP_DOCS_URL = `${DOCS_BASE_URL}/integrations/ai-integration-mcp`;

/** The customer documentation's list of supported AI clients, named next to the request form. */
export const AI_CLIENT_DOCS_URL = `${MCP_DOCS_URL}#supported-ai-clients`;

/** The customer documentation on why event times step back or forward in a session's timeline. */
export const TIMELINE_ORDER_DOCS_URL = `${DOCS_BASE_URL}/troubleshooting-and-support/event-timeline-out-of-order`;

/**
 * Cross-component deploy records (versions/{backend,mcp,web}.json), written by each deploy
 * workflow only after it verified the live endpoint. Blob origin on purpose: the pipelines and
 * the operator skill read the same URL, and the download. alias is documented for /agent only.
 */
export const VERSIONS_BASE_URL = 'https://autopilotmonitoreu.blob.core.windows.net/versions';

/** Agent release line (Front Door alias, route caching disabled): version.json is the current manifest. */
export const AGENT_DOWNLOAD_BASE_URL = 'https://download.autopilotmonitor.com/agent';

/**
 * Pretty-print EVERY tool result (2-space indentation) instead of compact JSON. Off by default:
 * the consumer of a tool result is a language model whose context window is not gzipped —
 * measured with an OpenAI-family tokenizer, indentation adds 14–46 % tokens per response for
 * zero information. Prefer the per-client `X-MCP-Pretty: 1` request header (client.ts
 * wantsPrettyJson) so only the humans who read results pay for them; this global switch is
 * the debugger escape hatch.
 */
export const PRETTY_JSON = process.env.MCP_PRETTY_JSON?.trim().toLowerCase() === 'true';

/**
 * Parse a positive-integer environment variable, falling back to `fallback`
 * for missing, non-numeric, or non-positive values. A bare `parseInt` returns
 * NaN for garbage input, and `NaN` silently breaks every `>=` comparison it
 * feeds — e.g. an unguarded rate-limit cap of NaN makes `count >= NaN` always
 * false, disabling the limiter entirely. Centralized so every tunable (rate
 * limits, cache caps, timeouts) is validated the same way.
 */
export function parsePositiveInt(raw: string | undefined, fallback: number): number {
  if (raw === undefined) return fallback;
  const n = Number.parseInt(raw, 10);
  return Number.isFinite(n) && n > 0 ? n : fallback;
}

/**
 * Public base URL of this MCP server, used verbatim for OAuth issuer /
 * WWW-Authenticate / redirect metadata.
 *
 * Pinned via MCP_PUBLIC_URL. When unset, it is derived from the
 * X-Forwarded-Host / X-Forwarded-Proto headers set by the Container Apps
 * ingress — but those headers are caller-supplied and spoofable, so a request
 * with a forged Host could make the server advertise an attacker-chosen issuer
 * / redirect / WWW-Authenticate metadata URL. In production we therefore REFUSE
 * to start without the pin (mirrors the AUTOPILOT_API_URL fail-fast above).
 *
 * This does not break the documented two-stage deploy (infra/mcp-server.bicep):
 * the stage-1 deploy that exists only to emit the containerAppUrl runs with
 * minReplicas=0, so no container boots and this check never fires; the operator
 * then re-deploys with mcpPublicUrl pinned before any traffic arrives.
 */
/**
 * Validates a pinned public base URL. It becomes the OAuth issuer, the RFC 9207
 * `iss` value, and the Entra redirect_uri — an http:// pin (a typo away) would
 * advertise a downgrade-able issuer and get rejected by Entra's redirect_uri
 * registration anyway. https is required; http is tolerated only for loopback
 * hosts so a local dev pin like http://localhost:3000 keeps working. Trailing
 * slashes are stripped — consumers do `${baseUrl}/mcp` string joins.
 */
export function validatePublicUrl(raw: string): string {
  let parsed: URL;
  try {
    parsed = new URL(raw);
  } catch {
    throw new Error(`MCP_PUBLIC_URL is not a valid URL: ${raw}`);
  }
  const host = parsed.hostname.toLowerCase();
  const isLoopback = host === 'localhost' || host === '127.0.0.1' || host === '[::1]' || host === '::1';
  if (parsed.protocol !== 'https:' && !(parsed.protocol === 'http:' && isLoopback)) {
    throw new Error(
      `MCP_PUBLIC_URL must be an https:// URL (got ${raw}) — it is published as the OAuth ` +
      'issuer and redirect_uri base. http:// is allowed for loopback hosts only (local dev).',
    );
  }
  return raw.replace(/\/+$/, '');
}

const rawPublicUrl = process.env.MCP_PUBLIC_URL?.trim() || undefined;
const MCP_PUBLIC_URL = rawPublicUrl ? validatePublicUrl(rawPublicUrl) : undefined;
if (!MCP_PUBLIC_URL && process.env.NODE_ENV === 'production') {
  throw new Error(
    'MCP_PUBLIC_URL must be set in production — refusing to derive the OAuth issuer / ' +
    'redirect_uri / WWW-Authenticate metadata from caller-supplied X-Forwarded-Host headers ' +
    '(host-spoofing risk). Pin it via the bicep `mcpPublicUrl` parameter (two-stage deploy).',
  );
}

export { MCP_PUBLIC_URL };

/**
 * Derives the public base URL of this MCP server for the current request.
 * Prefers the MCP_PUBLIC_URL pin (production); falls back to the forwarded
 * headers only in dev, where the boot-time guard above is not enforced.
 * Typed structurally on the two fields it reads so config.ts needs no runtime
 * express dependency.
 */
export function getPublicBaseUrl(req: Pick<Request, 'headers' | 'protocol'>): string {
  if (MCP_PUBLIC_URL) return MCP_PUBLIC_URL;
  const proto = (req.headers['x-forwarded-proto'] as string) ?? req.protocol;
  const host = (req.headers['x-forwarded-host'] as string) ?? (req.headers.host as string);
  return `${proto}://${host}`;
}
