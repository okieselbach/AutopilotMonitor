/**
 * Unit tests for the tool catalog: ordering AND the exact per-role surface.
 *
 * MCP clients render tools in the exact order the server lists them, and the SDK
 * lists them in registration order. registerTools() sorts the catalog after all
 * modules have registered so the surface is stable and grouped by verb prefix
 * (find_* / get_* / manage_* / query_* / …). The ordering tests lock that in.
 *
 * The "role catalog snapshot" block is a fail-closed privilege-leak guard: it
 * pins the EXACT operation set each role sees (`tool.operation`, or the bare tool
 * name for a tool with one operation), derived from one master set (Global Admin)
 * minus named difference lists — the same discipline as the backend
 * EndpointAccessPolicyCatalog. The role boundary runs through tools now (a Global
 * Reader sees query_logs but not its telemetry source), so the snapshot pins
 * operations, not tool names. A new operation added with the wrong (or a
 * copy-pasted) role guard cannot ship silently: it either breaks the GA master
 * assertion (forcing a conscious placement decision in the same PR) or lands in
 * the wrong derived set and breaks that role's assertion.
 *
 * All of this needs no backend token — registration only wires handlers, it
 * never calls the API.
 */
import { describe, it, expect } from 'vitest';
import { McpServer } from '@modelcontextprotocol/server';
import { registerTools } from '../tools.js';
import { registerCatalog, strictGaSurface, type CatalogContext } from '../tools/catalog.js';
import { RETIRED_TOOL_NAMES } from '../tools/retired-tools.js';
import type { SearchProvider } from '../search-provider.js';
import { ROLES } from './helpers/catalog-harness.js';

/** Names of the listed tools (registered minus the hidden retired names), in registry order. */
function listedToolNames(ga: boolean, strictGa: boolean = ga, delegated: boolean = false, ruleDryRun: boolean = ga): string[] {
  const server = new McpServer({ name: 'test', version: '0.0.0' });
  // knowledgeBase / eventTypeIndex are optional — pass undefined so this stays a
  // pure unit test with no search-provider or backend dependency.
  registerTools(server, undefined, undefined, undefined, ga, strictGa, delegated, ruleDryRun);
  const internal = server as unknown as { _registeredTools: Record<string, unknown> };
  return Object.keys(internal._registeredTools).filter((n) => !RETIRED_TOOL_NAMES.has(n));
}

/** Minimal stand-in for an indexed docs corpus — registration only checks `size`. */
function stubDocsIndex(size = 3): SearchProvider {
  return {
    name: 'stub',
    semanticCapable: true,
    size,
    index: async () => {},
    search: async () => [],
  };
}

const label = (tool: string, op: string) => (op === '' ? tool : `${tool}.${op}`);

/** Every operation the role may run, as sorted `tool.operation` labels. */
function operationLabels(ctx: CatalogContext): string[] {
  const fake = { registerTool: () => undefined } as unknown as McpServer;
  return registerCatalog(fake, ctx)
    .flatMap((t) => t.operations.map((op) => label(t.name, op)))
    .sort();
}

describe('search_knowledge(source="docs") registration', () => {
  const docs = (size: number) => ({ vector: stubDocsIndex(size), sections: ['concepts', 'trust'] });

  it('is NOT registered when no documentation corpus was baked into the image', () => {
    expect(operationLabels(ROLES.globalAdmin)).not.toContain('search_knowledge.docs');
  });

  it('is registered when a corpus is present — for EVERY role, including a plain tenant user', () => {
    // Published product documentation carries no tenant data, so unlike the
    // platform operations it is deliberately ungated. A tenant user asking "how do I
    // deploy the agent" has exactly as much business here as a Global Admin.
    for (const role of Object.values(ROLES)) {
      expect(operationLabels({ ...role, docs: docs(3) })).toContain('search_knowledge.docs');
    }
  });

  it('is skipped for an empty corpus, so a doc-less build advertises no broken operation', () => {
    expect(operationLabels({ ...ROLES.globalAdmin, docs: docs(0) })).not.toContain('search_knowledge.docs');
  });
});

describe('tool catalog ordering', () => {
  it('lists tools in alphabetical order for a Global Admin', () => {
    const names = listedToolNames(true);
    expect(names.length).toBeGreaterThan(0);
    expect(names).toEqual([...names].sort());
  });

  it('lists tools in alphabetical order for a tenant user', () => {
    const names = listedToolNames(false);
    expect(names.length).toBeGreaterThan(0);
    expect(names).toEqual([...names].sort());
  });

  it('groups tools by verb prefix as a side effect of the sort', () => {
    const names = listedToolNames(true);
    const prefixes = names.map((n) => n.split('_')[0]);
    // Every prefix forms one contiguous run: once it ends, it never reappears.
    const runs = prefixes.filter((p, i) => i === 0 || p !== prefixes[i - 1]);
    expect(runs).toEqual([...new Set(runs)]);
    expect(runs).toEqual(['find', 'get', 'manage', 'query', 'run', 'search', 'test']);
  });
});

describe('role catalog snapshot — privilege-leak guard', () => {
  // ── The master set: every operation a real Global Admin (ga + strictGa) may run. ──
  // This is the source of truth. A new operation MUST be added here, or the GA test
  // fails — that failure is the deliberate prompt to decide its role placement.
  const GA_FULL = [
    // Every role: apps/sessions is MemberRead, its global twin GlobalReadOrAdmin.
    'find_sessions.app',
    'find_sessions.cve',
    'find_sessions.event',
    'find_sessions.filters',
    'find_sessions.location',
    // Platform scope (GA + Global Reader): GlobalReadOrAdmin endpoints, operator views.
    'get_metrics.agent_efficiency',
    'get_metrics.agent_performance',
    // Every role: MemberRead endpoints with TenantScoping.QueryParam / role-aware routing.
    'get_metrics.apps',
    'get_metrics.devices',
    'get_metrics.enrollments',
    // Platform scope + delegated (MSP): the bounded fleet aggregate over the two
    // GlobalReadOrDelegatedSubset routes (global/stats/sessions + global/sessions).
    'get_metrics.fleet',
    'get_metrics.geography',
    'get_metrics.growth',
    'get_metrics.ime_patterns',
    'get_metrics.ime_versions',
    'get_metrics.mcp_usage',
    'get_metrics.outcomes',
    // Every role: one MemberRead endpoint — the backend decides who sees the comparison
    // (PeerBenchmarkVisibility).
    'get_metrics.peers',
    'get_metrics.rules',
    'get_metrics.software',
    'get_metrics.tenant_activity',
    'get_metrics.time',
    'get_metrics.verdicts',
    'get_metrics.vulnerabilities',
    // Platform scope (GA + Global Reader): the operator inbox and platform state.
    'get_platform.annotations',
    'get_platform.blocked_devices',
    'get_platform.deployment',
    'get_platform.maintenance',
    'get_platform.report_download',
    'get_platform.rule_submissions',
    'get_platform.session_reports',
    'get_resource',
    'get_session.diagnostics',
    // Session export (strictGa): every row of one session of the caller's own tenant.
    'get_session.export',
    'get_session.record',
    'get_session.summary',
    'get_session.timing',
    // Every role: the stored report only (MemberRead); the re-scan of the same route is never sent.
    'get_session.vulnerabilities',
    'get_tenants.config',
    'get_tenants.config_backups',
    'get_tenants.config_schema',
    'get_tenants.list',
    // Community rule submission write surface (strictGa).
    'manage_rules.delete_submission',
    'manage_rules.reseed',
    'manage_rules.review',
    // Session write surface (strictGa): the GA annotation lane and the copy into any tenant.
    'manage_session.annotate',
    'manage_session.copy',
    'manage_tenant_config.revert',
    'manage_tenant_config.update',
    'query_events.raw',
    'query_events.search',
    'query_events.timeline',
    'query_logs.audit',
    'query_logs.ops',
    'query_logs.telemetry',
    'query_table',
    // Maintenance write surface (strictGa): queues a maintenance run (GlobalAdminOnly route).
    'run_maintenance',
    // Every role: the analysis-rule corpus and the shared error-code catalog (public
    // reference data, no tenant data).
    'search_knowledge.error_code',
    'search_knowledge.rules',
    // validate is MCP-local (no backend call) and listed for every role; session and
    // log_pattern call routes that are TenantAdminOrGlobalReader, so they are listed only
    // where the backend would answer (RULE_DRY_RUN below).
    'test_rule.log_pattern',
    'test_rule.session',
    'test_rule.validate',
  ];

  // ── Named difference lists (each a deliberate role-boundary decision). ──
  // Secret-bearing raw reads: their backend endpoints stay GlobalAdminOnly, so a
  // read-only Global Reader must NOT see them (they can dump tables the Reader's
  // config redaction would otherwise hide, and the KQL proxy reaches portal user
  // telemetry and the MCP container logs). strictGa gate.
  const RAW_GA_STRICT = ['query_logs.telemetry', 'query_table'];

  // Tenant-config surface (writes + the full-config reads and backup list): strictGa
  // only, matching the GlobalAdminOnly backend routes. A read-only Global Reader must
  // see NONE of these — not even the config read (redacted or not, the full operational
  // config is a GA surface; Readers use get_tenants(view="list")'s keep-list view).
  const CONFIG_GA_STRICT = [
    'get_tenants.config',
    'get_tenants.config_backups',
    'get_tenants.config_schema',
    'manage_tenant_config.revert',
    'manage_tenant_config.update',
  ];

  // Session-annotation write: strictGa only — a read-only Global Reader reads annotations
  // (get_platform(view="annotations")) but never writes the GA lane.
  const ANNOTATION_WRITE_GA_STRICT = ['manage_session.annotate'];

  // Community rule submission writes: strictGa only — a Global Reader lists and reads
  // submissions but never decides one or triggers the reseed that publishes.
  const RULE_SUBMISSION_WRITE_GA_STRICT = ['manage_rules.delete_submission', 'manage_rules.reseed', 'manage_rules.review'];

  // Maintenance write: strictGa only — a Global Reader reads the task catalog
  // (get_platform(view="maintenance")) but never queues a run (POST maintenance/trigger is GlobalAdminOnly).
  const MAINTENANCE_WRITE_GA_STRICT = ['run_maintenance'];

  // Session copy: strictGa only — a copy writes into any tenant
  // (POST global/sessions/{sessionId}/copy is GlobalAdminOnly).
  const SESSION_COPY_GA_STRICT = ['manage_session.copy'];

  // Session export: strictGa only, like the copy that feeds it with sessions of other tenants
  // (POST global/sessions/{sessionId}/export-ticket is GlobalAdminOnly and reads the caller's own tenant only).
  const SESSION_EXPORT_GA_STRICT = ['get_session.export'];

  const GA_STRICT = [
    ...RAW_GA_STRICT,
    ...CONFIG_GA_STRICT,
    ...ANNOTATION_WRITE_GA_STRICT,
    ...RULE_SUBMISSION_WRITE_GA_STRICT,
    ...MAINTENANCE_WRITE_GA_STRICT,
    ...SESSION_COPY_GA_STRICT,
    ...SESSION_EXPORT_GA_STRICT,
  ];

  // Platform-only operations: a non-platform caller (tenant or delegated) gets no
  // cross-fleet aggregate surface at all. Superset of GA_STRICT plus the curated
  // cross-tenant aggregates and the operator inbox.
  const PLATFORM_ONLY = [
    ...GA_STRICT,
    'get_metrics.agent_efficiency',
    'get_metrics.agent_performance',
    'get_metrics.fleet',
    'get_metrics.growth',
    'get_metrics.ime_patterns',
    'get_metrics.mcp_usage',
    'get_metrics.tenant_activity',
    'get_metrics.verdicts',
    'get_platform.annotations',
    'get_platform.blocked_devices',
    'get_platform.deployment',
    'get_platform.maintenance',
    'get_platform.report_download',
    'get_platform.rule_submissions',
    'get_platform.session_reports',
    'get_tenants.list',
    'query_logs.ops',
  ];

  // Deltas between a plain tenant user and a delegated (MSP) caller: the global
  // (non-tenant) IME-version archive is hidden, while get_tenants(view="list") —
  // platform-only for tenant users — is ADDED back so a delegated caller can resolve
  // its managed tenants' display names (backend bounds config/all to the managed subset).
  const DELEGATED_HIDDEN = ['get_metrics.ime_versions'];
  // get_metrics(metric="fleet") is the ONE delegated operation without a tenantId: the backend
  // bounds the two subset-tier routes it calls to the caller's managed set (never a client-side fan-out).
  const DELEGATED_ADDED = ['get_metrics.fleet', 'get_tenants.list'];

  // Rule dry-runs: listed for platform roles and a Tenant Admin of the token's tenant only
  // (ruleDryRun gate = client.ts canRunRuleDryRun); an Operator or Viewer would only collect a 403.
  const RULE_DRY_RUN = ['test_rule.log_pattern', 'test_rule.session'];

  const without = (set: string[], remove: string[]) => set.filter((n) => !remove.includes(n));

  it('Global Admin sees exactly the master set', () => {
    expect(operationLabels(ROLES.globalAdmin)).toEqual(GA_FULL);
  });

  it('Global Reader = GA minus the secret-bearing raw reads, the config surface and every write (strictGa split)', () => {
    expect(operationLabels(ROLES.globalReader)).toEqual(without(GA_FULL, GA_STRICT));
  });

  it('Tenant Admin = GA minus all platform-only operations', () => {
    expect(operationLabels(ROLES.tenantAdmin)).toEqual(without(GA_FULL, PLATFORM_ONLY));
  });

  it('tenant Operator / Viewer = Tenant Admin minus the rule dry-runs', () => {
    expect(operationLabels(ROLES.tenantUser)).toEqual(without(GA_FULL, [...PLATFORM_ONLY, ...RULE_DRY_RUN]));
  });

  it('delegated (MSP) caller = tenant member minus the global IME archive, plus the tenant list and the fleet aggregate', () => {
    const tenant = without(GA_FULL, [...PLATFORM_ONLY, ...RULE_DRY_RUN]);
    const expected = [...without(tenant, DELEGATED_HIDDEN), ...DELEGATED_ADDED].sort();
    expect(operationLabels(ROLES.delegated)).toEqual(expected);
  });

  it('a delegated caller who is Tenant Admin of the home tenant keeps the rule dry-runs', () => {
    const tenant = without(GA_FULL, PLATFORM_ONLY);
    const expected = [...without(tenant, DELEGATED_HIDDEN), ...DELEGATED_ADDED].sort();
    expect(operationLabels({ ...ROLES.delegated, ruleDryRun: true })).toEqual(expected);
  });

  it('lists only the tools with at least one visible operation', () => {
    const toolsOf = (labels: string[]) => [...new Set(labels.map((l) => l.split('.')[0]))].sort();
    expect(listedToolNames(true, true)).toEqual(toolsOf(GA_FULL));
    expect(listedToolNames(true, false)).toEqual(toolsOf(without(GA_FULL, GA_STRICT)));
    expect(listedToolNames(false, false, false, false)).toEqual(toolsOf(without(GA_FULL, [...PLATFORM_ONLY, ...RULE_DRY_RUN])));
    expect(listedToolNames(false, false, true, false)).toEqual(
      toolsOf([...without(without(GA_FULL, [...PLATFORM_ONLY, ...RULE_DRY_RUN]), DELEGATED_HIDDEN), ...DELEGATED_ADDED]));
  });

  // ── Consistency of the difference lists themselves (catch stale entries). ──
  it('every difference-list entry is a real GA operation', () => {
    for (const [name, list] of [
      ['GA_STRICT', GA_STRICT],
      ['PLATFORM_ONLY', PLATFORM_ONLY],
      ['DELEGATED_HIDDEN', DELEGATED_HIDDEN],
      ['DELEGATED_ADDED', DELEGATED_ADDED],
      ['RULE_DRY_RUN', RULE_DRY_RUN],
    ] as const) {
      const stale = list.filter((n) => !GA_FULL.includes(n));
      expect(stale, `${name} lists operations not present in the GA master set`).toEqual([]);
    }
  });

  // The surface the assume-breach probe (ga-tool-probe.ts) classifies against is derived from
  // the catalog (GA minus Global Reader). It must equal the hand-written strict list: a new
  // `if (strictGa)` site shows up here as a conscious decision, and a strict operation that
  // drifts to `if (ga)` breaks the Reader assertion above.
  it('strictGaSurface() equals the hand-written strictGa difference', () => {
    const surface = strictGaSurface();
    const labels = [
      ...[...surface.tools].flatMap((t) => GA_FULL.filter((l) => l === t || l.startsWith(`${t}.`))),
      ...[...surface.operations].flatMap(([t, { keys }]) => [...keys].map((k) => label(t, k))),
    ].sort();
    expect(labels).toEqual([...GA_STRICT].sort());
    expect([...surface.tools].sort()).toEqual(['manage_rules', 'manage_session', 'manage_tenant_config', 'query_table', 'run_maintenance']);
  });
});
