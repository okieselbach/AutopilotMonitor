import { McpServer } from '@modelcontextprotocol/server';
import type { SearchProvider } from './search-provider.js';
import type { DocsSearchBundle } from './search-provider.js';
import { registerCatalog } from './tools/catalog.js';
import { registerRetiredTools } from './tools/retired-tools.js';

/**
 * Registers the tool catalog for a single request, tailored to the caller's role.
 *
 * `ga` here means platform SCOPE (Global Admin OR read-only Global Reader) — the broad gate for
 * cross-tenant reads (get_platform, the platform metrics, get_tenants list, query_logs ops).
 * `strictGa` is true ONLY for a real Global Admin and gates what stays GlobalAdminOnly in the
 * backend: query_table and query_logs(source="telemetry") — they can dump secret-bearing tables
 * that the GlobalReader config redaction would otherwise hide, and the KQL proxy reaches three
 * telemetry stores incl. portal user telemetry and the MCP container logs — the tenant
 * configuration reads (get_tenants config views) and every write tool (manage_tenant_config,
 * manage_rules, manage_session, run_maintenance). When `ga` is false (normal tenant user) no
 * platform operation is registered at all — it never appears in tools/list, not even as an
 * enum value — and the descriptions carry no cross-tenant wording.
 *
 * `delegated` marks a delegated (scoped-global / MSP) caller — one with NO platform role (so `ga` is
 * false) but a non-empty managed tenant set. Such a caller routes cross-tenant (to /api/global/*) but is
 * bounded to its managed tenants and must name one via `tenantId` on every tool (enforced per-handler by
 * enforceDelegatedTenant); only get_metrics(metric="fleet") aggregates over the managed tenants. A caller
 * that is BOTH platform AND delegated is treated as platform (ga=true ⇒ delegated=false at the call
 * site), so this never strips a GA's tools.
 *
 * `ruleDryRun` gates the rule dry-runs (test_rule session / log_pattern): their backend routes are
 * TenantAdminOrGlobalReader, so they are listed only for a platform role or a Tenant Admin of the token's
 * tenant (client.ts canRunRuleDryRun) — an Operator or Viewer would only collect a 403.
 */
export function registerTools(
  server: McpServer,
  knowledgeBase: SearchProvider | undefined,
  eventTypeIndex: SearchProvider | undefined,
  docs: DocsSearchBundle | undefined,
  ga: boolean,
  strictGa: boolean = ga,
  delegated: boolean = false,
  ruleDryRun: boolean = ga,
): void {
  const registered = registerCatalog(server, { ga, strictGa, delegated, ruleDryRun, knowledgeBase, eventTypeIndex, docs });
  registerRetiredTools(server, registered);
  sortToolCatalog(server);
}

/**
 * MCP clients render the tool catalog in the exact order the server lists it,
 * and the SDK lists tools in registration order (it iterates `Object.entries`
 * over its internal registry). Because the catalog spec lists tools by topic,
 * that raw order would interleave `get_*`, `find_*`, `query_*` and `manage_*`.
 *
 * Re-key the internal registry alphabetically once, after all modules have
 * registered. A plain name sort groups the catalog by verb prefix
 * (`find_*` → `get_*` → `manage_*` → `query_*` → …), and any tool added to any
 * module in the future is sorted in automatically — no per-module ordering to
 * keep in sync. Sorting only reorders the keys; handler lookup is still by name,
 * so behaviour is unchanged.
 *
 * Note: `_registeredTools` is an SDK-internal field with no public reorder API.
 * Touching it is contained to this one helper and is stable across SDK versions
 * (it is the core tool registry, a plain insertion-ordered object).
 */
function sortToolCatalog(server: McpServer): void {
  const internal = server as unknown as { _registeredTools: Record<string, unknown> };
  const registry = internal._registeredTools;
  if (!registry) return;
  const sorted: Record<string, unknown> = {};
  for (const name of Object.keys(registry).sort()) {
    sorted[name] = registry[name];
  }
  internal._registeredTools = sorted;
}
