/**
 * Per-request McpServer construction: instructions, capabilities, cache hints
 * and the role-tailored tool/resource/prompt catalog. Pure with respect to the
 * process — everything it needs (server version, search indexes) is passed in
 * once as `ServerDeps`, so the same factory serves index.ts in production and
 * an in-process HTTP test with the real 2026-07-28 client.
 */
import { McpServer } from '@modelcontextprotocol/server';
import { registerTools } from './tools.js';
import { RETIRED_TOOL_NAMES } from './tools/retired-tools.js';
import { registerResources } from './resources.js';
import { registerPrompts } from './prompts.js';
import type { DocsSearchBundle, SearchProvider } from './search-provider.js';
import { hasGlobalScope, isGlobalAdmin, isDelegated, getDelegatedTenantIds, getHomeTenantId, canRunRuleDryRun } from './client.js';
import { WEBSITE_BASE_URL } from './config.js';

/**
 * serverInfo metadata (MCP `Implementation`). Hosts such as VS Code render `description`
 * as a one-liner under the server name — omit it and they show "No description provided".
 * Convention (spec + servers like Context7): one plain sentence on WHAT the server exposes,
 * `websiteUrl` = product homepage. Role/safety guidance belongs in `instructions`, not here.
 */
export const SERVER_INFO = {
  name: 'Autopilot-Monitor',
  description:
    'Autopilot Monitor provides troubleshooting for Windows Autopilot enrollments, including session timelines, analyze rules, error codes, and fleet analytics.',
  websiteUrl: WEBSITE_BASE_URL,
} as const;

export interface ServerDeps {
  /** Advertised in serverInfo (initialize / discover / every 2026 result `_meta`) and on /health. */
  serverVersion: string;
  knowledgeBase: SearchProvider | undefined;
  eventTypeIndex: SearchProvider | undefined;
  /** Documentation corpus; undefined ⇒ search_knowledge has no docs source and the instructions omit it. */
  docs: DocsSearchBundle | undefined;
}

// Server-level guidance. The host surfaces this once per connection, so it is
// the right home for cross-cutting strategy that would otherwise be duplicated
// into every tool description (and re-sent on every tools/list). Keep it short:
// it is always-on context, not a manual.
//
// Role-aware: only a platform-scope caller (Global Admin or read-only Global
// Reader) sees the cross-tenant scope hint. A normal tenant user gets
// instructions with no mention of cross-tenant capability at all — the surface
// is scoped to what they can actually do.
export function buildInstructions(deps: ServerDeps, ga: boolean, strictGa: boolean, delegated: boolean, managedTenants: string[], homeTenantId?: string): string {
  // Delegated (MSP) callers get a tenant-bounded surface: cross-tenant ROUTING, but every query MUST name
  // a tenant — no platform aggregate. Spell that out once here (the host surfaces it per connection) so the
  // model passes tenantId up front instead of discovering it via a tool error. A delegated admin who is
  // also a member of their own home tenant may name it too (routed to the member path), so surface it.
  const scopeLine = ga
    ? 'Scope: omit tenantId for cross-tenant queries (platform scope); pass tenantId to scope to one tenant. ' +
      'Platform scope omits tenants flagged detectionImprovementOptOut (get_tenants) from session, event and device ' +
      'lists, not from counts; support use only.'
    : delegated
      ? 'Scope: delegated (MSP) administrator — every call MUST name a tenantId (only ' +
        'get_metrics(metric="fleet") spans all your managed tenants). ' +
        `Managed tenants: ${managedTenants.join(', ')}.` +
        (homeTenantId ? ` Your home tenant ${homeTenantId} too, if you are a member there.` : '') +
        ' get_tenants maps IDs to domain names.'
      : 'Scope: all queries are automatically limited to your tenant.';
  // Role-aware headline: everyone below a real Global Admin keeps the exact READ-ONLY
  // contract (and wording) this server has always advertised. A strict GA additionally
  // holds the write tools — say so once, with the safety model, so the model reaches for
  // them instead of assuming writes are impossible.
  const headline = strictGa
    ? 'Autopilot-Monitor is a telemetry server for Windows Autopilot enrollment sessions. Every tool reads except ' +
      'manage_* and run_maintenance (Global Admin). Configuration writes are snapshotted and verified: read ' +
      'get_tenants(view="config_schema") before a patch; manage_tenant_config(action="revert") rolls back.'
    : 'Autopilot-Monitor is a READ-ONLY telemetry server for Windows Autopilot enrollment sessions.';
  // Hosts truncate this text (Claude Code: silently at 2048 characters), so the lines are ordered by
  // what the model must not lose: the role's scope first, then the workflow, then the mechanics.
  return [
    headline,
    scopeLine,
    'Each tool picks its operation with one argument (view, mode, metric, by, source, action) listed in its ' +
      'description; the first result page may add Notes.',
    '',
    'One session: get_session (view="summary") FIRST, then drill in. Read coverage.gaps before treating a missing event as evidence: the agent watches only from its own start, and a degraded tracker or collector makes an absence unprovable.',
    ...(deps.docs
      ? ['Product questions ("how do I…", "what does X mean"): search_knowledge(source="docs") = the published customer documentation. ' +
         'source="rules" is a DIFFERENT corpus (analysis rules, IME log patterns): why an enrollment failed, not how the product works.']
      : []),
    'Events: query_events(mode="search") for ranked hits (depth="fast", then "deep" for exhaustive recall); mode="timeline" or "raw" for the unranked stream.',
    'Counting: pass a lean `fields=` projection; sweep versions with `agentVersionPrefix=` / `imeAgentVersionPrefix=`.',
    'Pagination: pass a response\'s whole `nextLink` back as `continuation`; stop when absent. Nothing is cut silently: a page above the response cap is refused with an error naming the pageSize that fits — re-send with it. A follow-up keeps the nextLink\'s pageSize and projection unless you pass new ones.',
    'Catalogs: get_resource(name="event_types"|"device_properties") lists valid eventType strings and deviceProperties keys.',
    'Error codes: search_knowledge(source="error_code") explains one code, symbol or IME enforcement state; source="rules" finds the rules naming it.',
  ].join('\n');
}

/**
 * Two corrections of the SDK's `tools/list` answer. The SDK converts every zod inputSchema with a
 * `$schema` draft URL on top (a few KB across the catalog that no host needs; the draft is fixed
 * by the protocol), and it lists every registered tool, the retired names included — those are
 * registered only to answer a stale call with its replacement. Wrap the handler the SDK
 * registered; like sortToolCatalog this touches one SDK-internal field (`_requestHandlers`, the
 * plain method → handler map) and nothing else.
 */
function tidyToolList(s: McpServer): void {
  type ListHandler = (...args: unknown[]) => Promise<{ tools?: Array<{ name?: string; inputSchema?: Record<string, unknown> }> }>;
  const internal = s.server as unknown as { _requestHandlers?: Map<string, ListHandler> };
  const prev = internal._requestHandlers?.get('tools/list');
  if (!prev) return;
  internal._requestHandlers!.set('tools/list', async (...args) => {
    const result = await prev(...args);
    if (result.tools) result.tools = result.tools.filter((tool) => !RETIRED_TOOL_NAMES.has(tool.name ?? ''));
    for (const tool of result.tools ?? []) delete tool.inputSchema?.['$schema'];
    return result;
  });
}

/** Cache lifetime advertised on role-dependent list/discover results (2026-07-28 `ttlMs`). */
const LIST_CACHE_TTL_MS = 5 * 60 * 1000;
/** Cache lifetime advertised on resource reads — static per deployment. */
const RESOURCE_CACHE_TTL_MS = 60 * 60 * 1000;

/**
 * Creates a fresh McpServer instance per request (each needs its own protocol).
 * The tool catalog, descriptions and instructions are tailored to the caller's
 * role: a non-Global-Admin never sees GA-only tools or any cross-tenant / GA
 * wording — reducing both confusion and attack surface.
 */
export function createMcpServer(deps: ServerDeps, ga: boolean, strictGa: boolean, delegated: boolean, managedTenants: string[], homeTenantId?: string, ruleDryRun: boolean = ga): McpServer {
  const s = new McpServer(
    { ...SERVER_INFO, version: deps.serverVersion },
    {
      // Delivered in `initialize` (2025 clients) and `server/discover` (2026-07-28 clients).
      instructions: buildInstructions(deps, ga, strictGa, delegated, managedTenants, homeTenantId),
      // Declare exactly what a stateless per-request server can honour. Left
      // implicit, the SDK advertises `listChanged: true` for every primitive —
      // a notification this server can never send (no connection outlives the
      // response), so it would be a lie to clients that subscribe on it.
      capabilities: {
        tools: { listChanged: false },
        resources: { listChanged: false },
        prompts: { listChanged: false },
      },
      // 2026-07-28 cache hints (`ttlMs` / `cacheScope`) on the cacheable results.
      // Every list and the discover result are ROLE-DEPENDENT (the catalog and the
      // instructions differ for Global Admin / delegated / tenant users), so they
      // must never be `public` — a shared cache would leak one caller's surface to
      // another. `private` + a short TTL lets a client skip re-listing between calls
      // while still picking up a role change within minutes. Resources are static
      // per deployment (catalogs, schemas), so they may live longer.
      cacheHints: {
        'server/discover': { ttlMs: LIST_CACHE_TTL_MS, cacheScope: 'private' },
        'tools/list': { ttlMs: LIST_CACHE_TTL_MS, cacheScope: 'private' },
        'prompts/list': { ttlMs: LIST_CACHE_TTL_MS, cacheScope: 'private' },
        'resources/list': { ttlMs: LIST_CACHE_TTL_MS, cacheScope: 'private' },
        'resources/templates/list': { ttlMs: LIST_CACHE_TTL_MS, cacheScope: 'private' },
        'resources/read': { ttlMs: RESOURCE_CACHE_TTL_MS, cacheScope: 'private' },
      },
    },
  );
  registerTools(s, deps.knowledgeBase, deps.eventTypeIndex, deps.docs, ga, strictGa, delegated, ruleDryRun);
  tidyToolList(s);
  registerResources(s);
  // A delegated caller has no platform scope, so prompts get the tenant-user surface (ga=false) —
  // the cross-tenant prompt wording would be misleading for a tenant-bounded MSP user. strictGa
  // gates the prompt steps that name the strictGa-only raw tools (a Reader must not be told to
  // call tools it cannot see); ruleDryRun does the same for the dry-run steps.
  registerPrompts(s, ga, strictGa, ruleDryRun);
  return s;
}

/**
 * Per-request server factory shared by BOTH protocol eras (see mcp-http.ts).
 * accessGuard ran runWithCaller({ platform role + delegated scope }) around next(),
 * so the caller's resolved scope is readable here (and stays active through the
 * whole dispatch, where tools/list and tool calls execute). Tool catalog +
 * routing key off platform SCOPE (GA or read-only Global Reader, identical
 * cross-tenant reach on this read-only server). A caller with NO platform scope
 * but a delegated (MSP) assignment gets a tenant-bounded variant: cross-tenant
 * routing limited to its managed tenants, the platform-only tools hidden, and a
 * required tenantId per tool. A caller who is BOTH platform and delegated is
 * treated as platform (ga wins ⇒ delegated=false here).
 */
export function createServerForCaller(deps: ServerDeps): McpServer {
  const ga = hasGlobalScope();
  const delegated = !ga && isDelegated();
  const managedTenants = delegated ? (getDelegatedTenantIds() ?? []) : [];
  // Home tenant is only surfaced to a delegated caller (for the "you may also query your home tenant" hint);
  // GA / plain tenant users don't need it in their instructions.
  const homeTenantId = delegated ? getHomeTenantId() : undefined;
  return createMcpServer(deps, ga, isGlobalAdmin(), delegated, managedTenants, homeTenantId, canRunRuleDryRun());
}

