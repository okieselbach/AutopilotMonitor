/**
 * Unit tests for the tool catalog: ordering AND the exact per-role surface.
 *
 * MCP clients render tools in the exact order the server lists them, and the SDK
 * lists them in registration order. registerTools() sorts the catalog after all
 * modules have registered so the surface is stable and grouped by verb prefix
 * (get_* / list_* / query_* / search_*). The ordering tests lock that in.
 *
 * The "role catalog snapshot" block is a fail-closed privilege-leak guard: it
 * pins the EXACT tool-name set each role sees, derived from one master set
 * (Global Admin) minus named difference lists — the same discipline as the
 * backend EndpointAccessPolicyCatalog. A new tool added with the wrong (or a
 * copy-pasted) role guard cannot ship silently: it either breaks the GA master
 * assertion (forcing a conscious placement decision in the same PR) or lands in
 * the wrong derived set and breaks that role's assertion.
 *
 * All of this needs no backend token — registerTools only wires handlers, it
 * never calls the API.
 */
import { describe, it, expect } from 'vitest';
import { McpServer } from '@modelcontextprotocol/server';
import { registerTools } from '../tools.js';
import { GA_STRICT_TOOL_NAMES } from '../tools/admin.js';
import type { SearchProvider } from '../search-provider.js';

function registeredToolNames(ga: boolean, strictGa: boolean = ga, delegated: boolean = false, ruleDryRun: boolean = ga): string[] {
  const server = new McpServer({ name: 'test', version: '0.0.0' });
  // knowledgeBase / eventTypeIndex are optional — pass undefined so this stays a
  // pure unit test with no search-provider or backend dependency.
  registerTools(server, undefined, undefined, undefined, ga, strictGa, delegated, ruleDryRun);
  const internal = server as unknown as { _registeredTools: Record<string, unknown> };
  return Object.keys(internal._registeredTools);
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

function namesWithDocs(ga: boolean, strictGa: boolean = ga, delegated: boolean = false): string[] {
  const server = new McpServer({ name: 'test', version: '0.0.0' });
  registerTools(server, undefined, undefined, { vector: stubDocsIndex(), sections: ['concepts', 'trust'] }, ga, strictGa, delegated);
  const internal = server as unknown as { _registeredTools: Record<string, unknown> };
  return Object.keys(internal._registeredTools);
}

describe('search_docs registration', () => {
  it('is NOT registered when no documentation corpus was baked into the image', () => {
    expect(registeredToolNames(true)).not.toContain('search_docs');
  });

  it('is registered when a corpus is present — for EVERY role, including a plain tenant user', () => {
    // Published product documentation carries no tenant data, so unlike the
    // platform tools it is deliberately ungated. A tenant user asking "how do I
    // deploy the agent" has exactly as much business here as a Global Admin.
    expect(namesWithDocs(true, true)).toContain('search_docs');
    expect(namesWithDocs(false, false)).toContain('search_docs');
    expect(namesWithDocs(false, false, true)).toContain('search_docs');
  });

  it('is skipped for an empty corpus, so a doc-less build advertises no broken tool', () => {
    const server = new McpServer({ name: 'test', version: '0.0.0' });
    registerTools(server, undefined, undefined, { vector: stubDocsIndex(0), sections: [] }, true, true, false);
    const internal = server as unknown as { _registeredTools: Record<string, unknown> };
    expect(Object.keys(internal._registeredTools)).not.toContain('search_docs');
  });

  it('keeps the catalog alphabetically sorted once it joins', () => {
    const names = namesWithDocs(true);
    expect(names).toEqual([...names].sort());
  });
});

describe('tool catalog ordering', () => {
  it('lists tools in alphabetical order for a Global Admin', () => {
    const names = registeredToolNames(true);
    expect(names.length).toBeGreaterThan(0);
    expect(names).toEqual([...names].sort());
  });

  it('lists tools in alphabetical order for a tenant user', () => {
    const names = registeredToolNames(false);
    expect(names.length).toBeGreaterThan(0);
    expect(names).toEqual([...names].sort());
  });

  it('groups tools by verb prefix as a side effect of the sort', () => {
    const names = registeredToolNames(true);
    // Once sorted, every tool sharing a prefix is contiguous: the index of the
    // last get_* is below the index of the first list_*, etc.
    const lastIndexOfPrefix = (p: string) =>
      names.reduce((acc, n, i) => (n.startsWith(p) ? i : acc), -1);
    const firstIndexOfPrefix = (p: string) => names.findIndex((n) => n.startsWith(p));

    expect(lastIndexOfPrefix('get_')).toBeLessThan(firstIndexOfPrefix('list_'));
    expect(lastIndexOfPrefix('list_')).toBeLessThan(firstIndexOfPrefix('query_'));
    expect(lastIndexOfPrefix('query_')).toBeLessThan(firstIndexOfPrefix('search_'));
  });
});

describe('role catalog snapshot — privilege-leak guard', () => {
  // ── The master set: every tool a real Global Admin (ga + strictGa) sees. ──
  // This is the source of truth. A new tool MUST be added here, or the GA test
  // fails — that failure is the deliberate prompt to decide its role placement.
  const GA_FULL = [
    'annotate_session',
    // Community rule submission write surface (strictGa): operator hard delete.
    'delete_rule_submission',
    'get_agent_efficiency_metrics',
    'get_api_usage',
    'get_app_install_metrics',
    'get_audit_logs',
    // Platform scope (GA + Global Reader): public endpoints only (health, manifests), operator view.
    'get_deployment_state',
    // Available to every role: backed by MemberRead endpoints with TenantScoping.QueryParam /
    // role-aware routing to the GlobalReadOrAdmin fleet variant — same placement as
    // get_time_attribution (F2 counterpart).
    'get_device_history',
    // Platform scope + delegated (MSP): the bounded fleet aggregate over the two
    // GlobalReadOrDelegatedSubset routes (global/stats/sessions + global/sessions).
    'get_fleet_overview',
    'get_geographic_metrics',
    'get_geographic_sessions',
    // Platform scope (GA + Global Reader): GlobalReadOrAdmin endpoint, operator growth figures.
    'get_growth_metrics',
    'get_ime_pattern_health',
    'get_ime_version_history',
    // Platform scope (GA + Global Reader): GlobalReadOrAdmin endpoint, the maintenance catalog and its last runs.
    'get_maintenance_tasks',
    'get_metrics',
    'get_ops_events',
    // Available to every role: one MemberRead endpoint with TenantScoping.QueryParam — the backend decides
    // who sees the comparison (PeerBenchmarkVisibility).
    'get_peer_benchmark',
    'get_platform_metrics',
    'get_resource',
    'get_rule_stats',
    // Platform scope (GA + Global Reader): one community rule submission with its frozen rule.
    'get_rule_submission',
    'get_session',
    'get_session_diagnostics',
    'get_session_events',
    // Platform scope (GA + Global Reader): ticket-gated download of a submitted report ZIP /
    // preserved diagnostics copy — the report counterpart of get_session_diagnostics.
    'get_session_report_download',
    'get_session_summary',
    'get_software_inventory',
    // Platform scope (GA + Global Reader): GlobalReadOrAdmin endpoint, usage per signed-up customer tenant.
    'get_tenant_activity',
    'get_tenant_config',
    'get_tenant_config_schema',
    // Available to every role: backed by MemberRead endpoints (tenant) with role-aware
    // routing to the GlobalReadOrAdmin variant — same placement as get_app_install_metrics.
    'get_time_attribution',
    'get_usage_metrics',
    // Platform scope (GA + Global Reader): GlobalReadOrAdmin endpoint, operator-only
    // classifier diagnostics.
    'get_verdict_calibration',
    'get_vulnerability_summary',
    'list_blocked_devices',
    // Platform scope (GA + Global Reader): community rule submissions across tenants.
    'list_rule_submissions',
    'list_session_annotations',
    'list_session_reports',
    'list_tables',
    'list_tenant_config_backups',
    'list_tenants',
    // Every role: public reference data (the shared error-code catalog), no tenant data.
    'lookup_error_code',
    'query_backend_logs',
    'query_raw_events',
    'query_raw_sessions',
    'query_table',
    // Community rule submission write surface (strictGa): the publish step and the decision.
    'reseed_rules_from_github',
    'revert_tenant_config',
    'review_rule_submission',
    // Maintenance write surface (strictGa): queues a maintenance run (GlobalAdminOnly route).
    'run_maintenance',
    'search_events',
    'search_knowledge',
    'search_sessions',
    'search_sessions_by_cve',
    'search_sessions_by_event',
    // Session data write surface (strictGa): copies a session into a tenant (GlobalAdminOnly route).
    'session_data',
    // Rule-authoring trio: validate_rule is MCP-local (no backend call) and listed
    // for every role; test_analyze_rule and test_log_pattern call routes that are
    // TenantAdminOrGlobalReader, so they are listed only where the backend would
    // answer (RULE_DRY_RUN below).
    'test_analyze_rule',
    'test_log_pattern',
    'update_tenant_config',
    'validate_rule',
  ];

  // ── Named difference lists (each a deliberate role-boundary decision). ──
  // Secret-bearing raw tools: their backend endpoints stay GlobalAdminOnly, so a
  // read-only Global Reader must NOT see them (they can dump tables the Reader's
  // config redaction would otherwise hide). strictGa gate.
  const RAW_GA_STRICT = ['list_tables', 'query_backend_logs', 'query_table'];

  // Tenant-config write surface (+ its full-config read and backup list): strictGa
  // only, matching the GlobalAdminOnly backend routes. A read-only Global Reader must
  // see NONE of these — not even get_tenant_config (redacted or not, the full
  // operational config is a GA surface; Readers use list_tenants' keep-list view).
  const CONFIG_WRITE_GA_STRICT = [
    'get_tenant_config',
    'get_tenant_config_schema',
    'list_tenant_config_backups',
    'revert_tenant_config',
    'update_tenant_config',
  ];

  // Session-annotation write surface: strictGa only — a read-only Global Reader
  // reads annotations (list_session_annotations) but never writes the GA lane.
  const ANNOTATION_WRITE_GA_STRICT = ['annotate_session'];

  // Community rule submission write surface: strictGa only — a read-only Global Reader
  // lists and reads submissions but never decides one or triggers the reseed that publishes.
  const RULE_SUBMISSION_WRITE_GA_STRICT = ['delete_rule_submission', 'reseed_rules_from_github', 'review_rule_submission'];

  // Maintenance write surface: strictGa only — a read-only Global Reader reads the task catalog
  // (get_maintenance_tasks) but never queues a run (POST maintenance/trigger is GlobalAdminOnly).
  const MAINTENANCE_WRITE_GA_STRICT = ['run_maintenance'];

  // Session data write surface: strictGa only — a copy writes into any tenant
  // (POST global/sessions/{sessionId}/copy is GlobalAdminOnly).
  const SESSION_DATA_GA_STRICT = ['session_data'];

  // Platform-only tools: a non-platform caller (tenant or delegated) gets no
  // cross-fleet aggregate surface at all. Superset of RAW_GA_STRICT and
  // CONFIG_WRITE_GA_STRICT (those are also platform-only) plus the curated
  // cross-tenant aggregates.
  const PLATFORM_ONLY = [
    'annotate_session',
    'delete_rule_submission',
    'get_agent_efficiency_metrics',
    'get_api_usage',
    'get_deployment_state',
    'get_fleet_overview',
    'get_growth_metrics',
    'get_ime_pattern_health',
    'get_maintenance_tasks',
    'get_ops_events',
    'get_platform_metrics',
    'get_rule_submission',
    'get_session_report_download',
    'get_tenant_activity',
    'get_tenant_config',
    'get_tenant_config_schema',
    'get_verdict_calibration',
    'list_blocked_devices',
    'list_rule_submissions',
    'list_session_annotations',
    'list_session_reports',
    'list_tables',
    'list_tenant_config_backups',
    'list_tenants',
    'query_backend_logs',
    'query_table',
    'reseed_rules_from_github',
    'revert_tenant_config',
    'review_rule_submission',
    'run_maintenance',
    'session_data',
    'update_tenant_config',
  ];

  // Deltas between a plain tenant user and a delegated (MSP) caller: the global
  // (non-tenant) IME-version archive is hidden, while list_tenants — platform-only
  // for tenant users — is ADDED back so a delegated caller can resolve its managed
  // tenants' display names (backend bounds config/all to the managed subset).
  const DELEGATED_HIDDEN = ['get_ime_version_history'];
  // get_fleet_overview is the ONE delegated tool without a tenantId: the backend bounds the two
  // subset-tier routes it calls to the caller's managed set (never a client-side fan-out).
  const DELEGATED_ADDED = ['get_fleet_overview', 'list_tenants'];

  // Rule dry-runs: listed for platform roles and a Tenant Admin of the token's tenant only
  // (ruleDryRun gate = client.ts canRunRuleDryRun); an Operator or Viewer would only collect a 403.
  const RULE_DRY_RUN = ['test_analyze_rule', 'test_log_pattern'];

  const without = (set: string[], remove: string[]) => set.filter((n) => !remove.includes(n));

  it('Global Admin sees exactly the master set', () => {
    expect(registeredToolNames(true, true)).toEqual(GA_FULL);
  });

  it('Global Reader = GA minus the secret-bearing raw tools, the config-write surface and the annotation write (strictGa split)', () => {
    expect(registeredToolNames(true, false)).toEqual(
      without(GA_FULL, [...RAW_GA_STRICT, ...CONFIG_WRITE_GA_STRICT, ...ANNOTATION_WRITE_GA_STRICT, ...RULE_SUBMISSION_WRITE_GA_STRICT, ...MAINTENANCE_WRITE_GA_STRICT, ...SESSION_DATA_GA_STRICT]));
  });

  it('Tenant Admin = GA minus all platform-only tools', () => {
    expect(registeredToolNames(false, false, false, true)).toEqual(without(GA_FULL, PLATFORM_ONLY));
  });

  it('tenant Operator / Viewer = Tenant Admin minus the rule dry-runs', () => {
    expect(registeredToolNames(false, false, false, false)).toEqual(without(GA_FULL, [...PLATFORM_ONLY, ...RULE_DRY_RUN]));
  });

  it('delegated (MSP) caller = tenant member minus the global IME archive, plus list_tenants + get_fleet_overview', () => {
    const tenant = without(GA_FULL, [...PLATFORM_ONLY, ...RULE_DRY_RUN]);
    const expected = [...without(tenant, DELEGATED_HIDDEN), ...DELEGATED_ADDED].sort();
    expect(registeredToolNames(false, false, true)).toEqual(expected);
  });

  it('a delegated caller who is Tenant Admin of the home tenant keeps the rule dry-runs', () => {
    const tenant = without(GA_FULL, PLATFORM_ONLY);
    const expected = [...without(tenant, DELEGATED_HIDDEN), ...DELEGATED_ADDED].sort();
    expect(registeredToolNames(false, false, true, true)).toEqual(expected);
  });

  // ── Consistency of the difference lists themselves (catch stale entries). ──
  it('every difference-list entry is a real GA tool', () => {
    for (const [label, list] of [
      ['RAW_GA_STRICT', RAW_GA_STRICT],
      ['CONFIG_WRITE_GA_STRICT', CONFIG_WRITE_GA_STRICT],
      ['ANNOTATION_WRITE_GA_STRICT', ANNOTATION_WRITE_GA_STRICT],
      ['RULE_SUBMISSION_WRITE_GA_STRICT', RULE_SUBMISSION_WRITE_GA_STRICT],
      ['MAINTENANCE_WRITE_GA_STRICT', MAINTENANCE_WRITE_GA_STRICT],
      ['SESSION_DATA_GA_STRICT', SESSION_DATA_GA_STRICT],
      ['PLATFORM_ONLY', PLATFORM_ONLY],
      ['DELEGATED_HIDDEN', DELEGATED_HIDDEN],
      ['DELEGATED_ADDED', DELEGATED_ADDED],
      ['RULE_DRY_RUN', RULE_DRY_RUN],
    ] as const) {
      const stale = list.filter((n) => !GA_FULL.includes(n));
      expect(stale, `${label} lists tools not present in the GA master set`).toEqual([]);
    }
  });

  // The static set the assume-breach probe (ga-tool-probe.ts) classifies against must equal the
  // REGISTERED strictGa difference — a new `if (strictGa)` site that forgets the set would leave
  // that tool's probes unreported; a stale entry would report a tool Readers legitimately see.
  it('GA_STRICT_TOOL_NAMES equals the registered strictGa difference (GA minus Global Reader)', () => {
    const readerNames = registeredToolNames(true, false);
    const registeredDiff = registeredToolNames(true, true).filter((n) => !readerNames.includes(n)).sort();
    expect([...GA_STRICT_TOOL_NAMES].sort()).toEqual(registeredDiff);
    expect([...GA_STRICT_TOOL_NAMES].sort()).toEqual(
      [...RAW_GA_STRICT, ...CONFIG_WRITE_GA_STRICT, ...ANNOTATION_WRITE_GA_STRICT, ...RULE_SUBMISSION_WRITE_GA_STRICT, ...MAINTENANCE_WRITE_GA_STRICT, ...SESSION_DATA_GA_STRICT].sort());
  });

  it('the secret-bearing raw tools are a subset of the platform-only tools', () => {
    // A raw GA-strict tool is by definition also platform-only; this documents
    // (and enforces) that the Reader split never re-exposes a tenant-hidden tool.
    const leaked = RAW_GA_STRICT.filter((n) => !PLATFORM_ONLY.includes(n));
    expect(leaked, 'a raw GA-strict tool is not also marked platform-only').toEqual([]);
  });

  it('the config-write tools are a subset of the platform-only tools', () => {
    const leaked = CONFIG_WRITE_GA_STRICT.filter((n) => !PLATFORM_ONLY.includes(n));
    expect(leaked, 'a config-write GA-strict tool is not also marked platform-only').toEqual([]);
  });

  it('the annotation write tool is a subset of the platform-only tools', () => {
    const leaked = ANNOTATION_WRITE_GA_STRICT.filter((n) => !PLATFORM_ONLY.includes(n));
    expect(leaked, 'the annotation write tool is not also marked platform-only').toEqual([]);
  });
});
