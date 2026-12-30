/**
 * Centralized application configuration
 * All configuration values are defined here for easy maintenance
 */

/**
 * API Base URL
 *
 * Sources (in priority order):
 * 1. NEXT_PUBLIC_API_BASE_URL environment variable
 * 2. Default: http://localhost:7071 (local development)
 *
 * Production: the build sets NEXT_PUBLIC_API_BASE_URL to the portal API ({@link PORTAL_API_URL_PROD})
 */
export const API_BASE_URL = process.env.NEXT_PUBLIC_API_BASE_URL || "http://localhost:7071";

/**
 * Well-known base URLs — single registry (counterpart of Constants.cs on the
 * C# side). Every own or Microsoft host used in code MUST reference these
 * constants instead of repeating the literal; hardcodedUrls.guard.test.ts
 * enforces this. The EU cutover missed hardcoded copies of the blob host
 * precisely because they did not go through a registry.
 */

/** Published customer documentation. */
export const DOCS_URL = "https://docs.autopilotmonitor.com";

/** Public marketing/product website (also feeds metadataBase/sitemap/robots). */
export const SITE_URL = "https://www.autopilotmonitor.com";

/** The imprint of the provider, glueckkanja AG (counterpart of Constants.ProviderImprintUrl). */
export const IMPRINT_URL = "https://www.glueckkanja.com/en/imprint";

/**
 * Absolute URL of a public page in the /page/ form the site serves: the static
 * export writes page/index.html (next.config trailingSlash: true) and SWA
 * 301-redirects /page to /page/. Next applies that form to metadata URLs
 * (canonical, og:url) itself; every page URL built outside metadata (sitemap,
 * JSON-LD, absolute links) goes through here, so crawlers get the canonical URL
 * instead of a redirect. sitePageUrl.guard.test.ts pins the coupling.
 */
export function sitePageUrl(path: `/${string}`): string {
  const slashed = path.endsWith("/") ? path : `${path}/`;
  return `${SITE_URL}${slashed}`;
}

/** Customer portal (deep links rendered into generated bootstrap scripts). */
export const PORTAL_URL = "https://portal.autopilotmonitor.com";

/**
 * Customer-facing OOBE bootstrap short-URL base (irm {BOOTSTRAP_GO_URL}/{code} | iex).
 * Front Door rewrites onto the backend's /api/bootstrap/go/{code}; counterpart of
 * Constants.BootstrapGoBaseUrl on the C# side, which is the single URL producer —
 * this constant exists only for display in the sessions list.
 */
export const BOOTSTRAP_GO_URL = "https://go.autopilotmonitor.com";

/** Entra ID login/token authority host (no trailing slash). */
export const ENTRA_LOGIN_URL = "https://login.microsoftonline.com";

/** Microsoft Graph origin (CSP connect-src: the browser loads the signed-in user's profile photo). */
export const GRAPH_URL = "https://graph.microsoft.com";

/**
 * Production origin of the portal API (CSP connect-src): what the portal build calls through
 * NEXT_PUBLIC_API_BASE_URL. No route on it authenticates by client certificate.
 */
export const PORTAL_API_URL_PROD = "https://api.autopilotmonitor.com";

/**
 * The legacy device host, compiled into every shipped agent (Constants.ApiBaseUrl on the C# side), so the
 * TLS-inspection list offers it for the exclusion. The background jobs app answers there. It stays in the
 * CSP connect-src next to the portal API: the service worker of a phone paired before the portal API got its
 * own host keeps calling it.
 */
export const LEGACY_DEVICE_HOST_URL_PROD = "https://autopilotmonitor-api-eu.azurewebsites.net";

/**
 * Production origin of the device API app (Constants.DeviceApiBaseUrl on the C# side). The browser
 * never calls it: it takes no request without a client certificate. The operator views name it, and
 * the TLS-inspection list offers it for the exclusion.
 */
export const DEVICE_API_URL_PROD = "https://agent.autopilotmonitor.com";

/** Production blob origin (CSP connect-src: diagnostics SAS uploads). */
export const BLOB_URL_PROD = "https://autopilotmonitoreu.blob.core.windows.net";

/**
 * Customer-facing download alias for agent artifacts and helper scripts
 * (Front Door in front of the blob origin). Counterpart of
 * Constants.AgentDownloadBaseUrl on the C# side.
 */
export const AGENT_DOWNLOAD_URL = "https://download.autopilotmonitor.com/agent";

/** The MCP endpoint every AI client connects to. Counterpart of Constants.McpServerBaseUrl + "/mcp". */
export const MCP_SERVER_URL = "https://mcp.autopilotmonitor.com/mcp";

/**
 * The OAuth callback Microsoft 365 Copilot uses for an MCP server, the same for every tenant. A
 * registration with this callback is the tenant's Copilot registration (Settings → Tenant → AI Integration).
 */
export const COPILOT_CALLBACK_URL = "https://teams.microsoft.com/api/platform/v1.0/oAuthRedirect";

/** Teams Developer Portal, Tools: where the OAuth client for Microsoft 365 Copilot is registered. */
export const TEAMS_DEVELOPER_PORTAL_URL = "https://dev.teams.microsoft.com/tools";

/** Microsoft 365 admin center: where the MCP server is added as a Copilot connector. */
export const M365_ADMIN_CENTER_URL = "https://admin.cloud.microsoft";

/**
 * Issue form of the public repository for an AI client that cannot sign in yet. Counterpart of
 * AI_CLIENT_REQUEST_URL in the MCP server's config.ts, which names it when it refuses a sign-in.
 */
export const AI_CLIENT_REQUEST_URL = "https://github.com/okieselbach/AutopilotMonitor/issues/new?template=ai-client.yml";
