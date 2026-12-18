/**
 * The retired tool names (tools/retired-tools.ts): a client that still holds the catalog from
 * before the operation tools gets one answer naming the replacement call. These tests pin that
 * every former tool is accounted for, that each answer names a call that exists, that a role
 * reaches only the answers for operations it may run, and that the old names survive nowhere
 * else in the server's source.
 */
import { describe, it, expect } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join, relative } from 'node:path';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { z } from 'zod';
import { RETIRED_TOOLS, RETIRED_TOOL_NAMES } from '../tools/retired-tools.js';
import { catalogSpecs, collectOperations, type CatalogContext } from '../tools/catalog.js';
import type { SearchProvider } from '../search-provider.js';
import { captureTools, resultText, ROLES } from './helpers/catalog-harness.js';

/** The catalog as it stood before the operation tools (every role, docs corpus present). */
const FORMER_CATALOG = [
  'annotate_session', 'delete_rule_submission', 'get_agent_efficiency_metrics', 'get_api_usage',
  'get_app_install_metrics', 'get_audit_logs', 'get_deployment_state', 'get_device_history',
  'get_fleet_overview', 'get_geographic_metrics', 'get_geographic_sessions', 'get_growth_metrics',
  'get_ime_pattern_health', 'get_ime_version_history', 'get_maintenance_tasks', 'get_metrics',
  'get_ops_events', 'get_peer_benchmark', 'get_platform_metrics', 'get_resource', 'get_rule_stats',
  'get_rule_submission', 'get_session', 'get_session_diagnostics', 'get_session_events',
  'get_session_report_download', 'get_session_summary', 'get_software_inventory', 'get_tenant_activity',
  'get_tenant_config', 'get_tenant_config_schema', 'get_time_attribution', 'get_usage_metrics',
  'get_verdict_calibration', 'get_vulnerability_summary', 'list_blocked_devices', 'list_rule_submissions',
  'list_session_annotations', 'list_session_reports', 'list_tables', 'list_tenant_config_backups',
  'list_tenants', 'lookup_error_code', 'query_backend_logs', 'query_raw_events', 'query_raw_sessions',
  'query_table', 'reseed_rules_from_github', 'revert_tenant_config', 'review_rule_submission',
  'run_maintenance', 'search_docs', 'search_events', 'search_knowledge', 'search_sessions',
  'search_sessions_by_cve', 'search_sessions_by_event', 'session_data', 'test_analyze_rule',
  'test_log_pattern', 'update_tenant_config', 'validate_rule',
];

const DOCS = {
  vector: { name: 'stub', semanticCapable: true, size: 3, index: async () => {}, search: async () => [] } as SearchProvider,
  sections: ['concepts'],
};
const FULL: CatalogContext = { ...ROLES.globalAdmin, docs: DOCS };

describe('every former tool is accounted for', () => {
  it('is a current tool or a retired name, never both', () => {
    const current = new Set(catalogSpecs(FULL).map((s) => s.name));
    const missing = FORMER_CATALOG.filter((n) => !current.has(n) && !RETIRED_TOOL_NAMES.has(n));
    expect(missing, 'former tools that answer "not found" now').toEqual([]);
    expect([...RETIRED_TOOL_NAMES].filter((n) => current.has(n)), 'retired names that shadow a current tool').toEqual([]);
    expect([...RETIRED_TOOL_NAMES].filter((n) => !FORMER_CATALOG.includes(n)), 'retired names that never existed').toEqual([]);
  });
});

describe('each answer names a call that exists', () => {
  const ops = collectOperations(FULL);
  const discriminators = new Map(catalogSpecs(FULL).map((s) => [s.name, s.discriminator?.name]));

  it.each(Object.entries(RETIRED_TOOLS))('%s', (_name, r) => {
    const disc = discriminators.get(r.tool);
    const fixed = { ...(r.args ?? {}) };
    const opKey = disc ? fixed[disc] : '';
    if (disc) delete fixed[disc];
    const op = ops.operations(r.tool).get(opKey ?? '');
    expect(op, `${r.tool} has no operation "${opKey}"`).toBeDefined();
    for (const [arg, value] of Object.entries(fixed)) {
      expect(op!.input, `${arg} is not an argument of ${r.tool}.${opKey}`).toHaveProperty(arg);
      expect(z.safeParse(op!.input[arg], value).success, `${arg}="${value}" is refused by ${r.tool}.${opKey}`).toBe(true);
    }
    for (const [from, to] of Object.entries(r.renames ?? {})) {
      expect(op!.input, `rename target ${to} is not an argument of ${r.tool}.${opKey}`).toHaveProperty(to);
      expect(op!.input, `${from} is still an argument of ${r.tool}.${opKey}: nothing to rename`).not.toHaveProperty(from);
    }
  });
});

describe('the answer', () => {
  const retired = captureTools(FULL, { retired: true });

  it('names the replacement call and the renamed arguments, as a refusal', async () => {
    const result = await retired.query_raw_events.handler({ startedAfter: '2026-12-01' });
    expect(result.isError).toBe(true);
    expect(resultText(result)).toBe(
      'MCP error -32602: Tool query_raw_events was replaced: call query_events(mode="raw") and rename ' +
      'startedAfter → from, startedBefore → to; the other arguments stay the same.');
  });

  it('adds the note where one former tool split into two operations', async () => {
    expect(resultText(await retired.get_time_attribution.handler({}))).toBe(
      'MCP error -32602: Tool get_time_attribution was replaced: call get_session(view="timing"); the other ' +
      'arguments stay the same. Without a sessionId: get_metrics(metric="time").');
  });

  it('keeps the arguments the replacement shares', async () => {
    expect(resultText(await retired.session_data.handler({ action: 'copy' }))).toBe(
      'MCP error -32602: Tool session_data was replaced: call manage_session(action="copy"); the other arguments stay the same.');
  });
});

describe('a role reaches only the answers for operations it may run', () => {
  const reachable = (ctx: Partial<CatalogContext>) => {
    const listed = captureTools(ctx);
    return Object.keys(captureTools(ctx, { retired: true })).filter((n) => !(n in listed)).sort();
  };

  it('a Global Admin with the docs corpus reaches every retired name', () => {
    expect(reachable(FULL)).toEqual([...RETIRED_TOOL_NAMES].sort());
  });

  it('search_docs answers only when the docs corpus is baked in', () => {
    expect(reachable(ROLES.globalAdmin)).not.toContain('search_docs');
  });

  it('a Global Reader: platform reads yes, GA-only tools and writes no', () => {
    const names = reachable(ROLES.globalReader);
    expect(names).toEqual(expect.arrayContaining(['get_ops_events', 'list_tenants', 'get_rule_submission', 'get_tenant_activity']));
    for (const n of ['list_tables', 'query_backend_logs', 'get_tenant_config', 'update_tenant_config', 'session_data', 'annotate_session', 'review_rule_submission']) {
      expect(names, `${n} answers a Global Reader`).not.toContain(n);
    }
  });

  it('a tenant user: own-tenant tools yes, nothing of the platform surface', () => {
    const names = reachable(ROLES.tenantUser);
    expect(names).toEqual(expect.arrayContaining(['get_session_summary', 'lookup_error_code', 'validate_rule', 'get_ime_version_history']));
    for (const n of ['list_tenants', 'get_fleet_overview', 'get_ops_events', 'get_api_usage', 'query_backend_logs', 'test_analyze_rule', 'get_deployment_state']) {
      expect(names, `${n} answers a tenant user`).not.toContain(n);
    }
  });

  it('a delegated caller: the tenant list and the fleet aggregate yes, the global IME archive no', () => {
    const names = reachable(ROLES.delegated);
    expect(names).toEqual(expect.arrayContaining(['list_tenants', 'get_fleet_overview']));
    expect(names).not.toContain('get_ime_version_history');
    expect(names).not.toContain('get_ops_events');
  });
});

describe('the old names survive nowhere else in the source', () => {
  const SRC = join(dirname(fileURLToPath(import.meta.url)), '..');

  function sourceFiles(dir: string): string[] {
    return readdirSync(dir).flatMap((entry) => {
      const path = join(dir, entry);
      if (statSync(path).isDirectory()) return entry === '__tests__' ? [] : sourceFiles(path);
      return path.endsWith('.ts') ? [path] : [];
    });
  }

  it('only retired-tools.ts names a retired tool', () => {
    const pattern = new RegExp(`\\b(${[...RETIRED_TOOL_NAMES].join('|')})\\b`, 'g');
    const files = sourceFiles(SRC);
    // Plausibility floor: a moved source folder must not turn this into a vacuous pass.
    expect(files.length).toBeGreaterThan(30);
    const hits = files
      .filter((f) => !f.endsWith(join('tools', 'retired-tools.ts')))
      .flatMap((f) => [...readFileSync(f, 'utf8').matchAll(pattern)].map((m) => `${relative(SRC, f)}: ${m[1]}`));
    expect(hits, 'a prompt, description or comment still names a retired tool; name the operation instead').toEqual([]);
  });
});
