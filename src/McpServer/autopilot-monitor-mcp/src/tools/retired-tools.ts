/**
 * Tool names the server listed before the operation tools replaced them. A client that still
 * holds the old catalog (a cached tools/list, a saved prompt, an older skill) gets one answer
 * that names the replacement call instead of "Tool not found", so the model fixes its call in
 * one turn. The names are registered but never listed; each answers only when the caller may
 * run the replacement, so a tenant user learns nothing about the platform surface.
 *
 * This map is the one place the old names may appear in the source (a test enforces it).
 * Remove it, and the registration in tools.ts, when the answers stop showing up as
 * tool_call_rejected in the MCP log.
 */
import { z } from 'zod';
import type { McpServer } from '@modelcontextprotocol/server';
import { READ_ONLY } from './shared.js';
import type { RegisteredOperationTool } from './operation-tool.js';

interface Replacement {
  tool: string;
  /** Discriminator (and other fixed arguments) of the replacement call. */
  args?: Record<string, string>;
  /** Renamed arguments: old name → new name. */
  renames?: Record<string, string>;
  /** Extra guidance when the old tool covered more than one operation. */
  note?: string;
}

const DATES = { startedAfter: 'from', startedBefore: 'to' };
const WINDOW = { dateFrom: 'from', dateTo: 'to' };

export const RETIRED_TOOLS: Readonly<Record<string, Replacement>> = {
  search_sessions: { tool: 'find_sessions', args: { by: 'filters' }, renames: DATES },
  search_sessions_by_event: { tool: 'find_sessions', args: { by: 'event' } },
  search_sessions_by_cve: { tool: 'find_sessions', args: { by: 'cve' } },
  get_geographic_sessions: { tool: 'find_sessions', args: { by: 'location' } },
  query_raw_sessions: { tool: 'find_sessions', args: { by: 'filters', format: 'raw' }, renames: DATES },
  get_session_summary: { tool: 'get_session', args: { view: 'summary' } },
  get_session_diagnostics: { tool: 'get_session', args: { view: 'diagnostics' } },
  get_time_attribution: { tool: 'get_session', args: { view: 'timing' }, note: 'Without a sessionId: get_metrics(metric="time").' },
  get_session_events: { tool: 'query_events', args: { mode: 'timeline' } },
  search_events: { tool: 'query_events', args: { mode: 'search' } },
  query_raw_events: { tool: 'query_events', args: { mode: 'raw' }, renames: DATES },
  get_usage_metrics: { tool: 'get_metrics', args: { metric: 'enrollments' } },
  get_app_install_metrics: { tool: 'get_metrics', args: { metric: 'apps' } },
  get_device_history: { tool: 'get_metrics', args: { metric: 'devices' } },
  get_geographic_metrics: { tool: 'get_metrics', args: { metric: 'geography' } },
  get_rule_stats: { tool: 'get_metrics', args: { metric: 'rules' }, renames: { startDate: 'from', endDate: 'to' } },
  get_vulnerability_summary: { tool: 'get_metrics', args: { metric: 'vulnerabilities' } },
  get_software_inventory: { tool: 'get_metrics', args: { metric: 'software' } },
  get_peer_benchmark: { tool: 'get_metrics', args: { metric: 'peers' } },
  get_ime_version_history: { tool: 'get_metrics', args: { metric: 'ime_versions' } },
  get_fleet_overview: { tool: 'get_metrics', args: { metric: 'fleet' } },
  get_platform_metrics: { tool: 'get_metrics', args: { metric: 'agent_performance' } },
  get_agent_efficiency_metrics: { tool: 'get_metrics', args: { metric: 'agent_efficiency' } },
  get_verdict_calibration: { tool: 'get_metrics', args: { metric: 'verdicts' } },
  get_ime_pattern_health: { tool: 'get_metrics', args: { metric: 'ime_patterns' } },
  get_growth_metrics: { tool: 'get_metrics', args: { metric: 'growth' } },
  get_tenant_activity: { tool: 'get_metrics', args: { metric: 'tenant_activity' } },
  get_api_usage: { tool: 'get_metrics', args: { metric: 'mcp_usage' } },
  lookup_error_code: { tool: 'search_knowledge', args: { source: 'error_code' }, renames: { code: 'query' } },
  search_docs: { tool: 'search_knowledge', args: { source: 'docs' } },
  validate_rule: { tool: 'test_rule', args: { mode: 'validate' } },
  test_analyze_rule: { tool: 'test_rule', args: { mode: 'session' } },
  test_log_pattern: { tool: 'test_rule', args: { mode: 'log_pattern' } },
  get_audit_logs: { tool: 'query_logs', args: { source: 'audit' }, renames: WINDOW },
  get_ops_events: { tool: 'query_logs', args: { source: 'ops' }, renames: WINDOW },
  query_backend_logs: { tool: 'query_logs', args: { source: 'telemetry' }, renames: { source: 'store' } },
  list_tenants: { tool: 'get_tenants', args: { view: 'list' } },
  get_tenant_config: { tool: 'get_tenants', args: { view: 'config' } },
  get_tenant_config_schema: { tool: 'get_tenants', args: { view: 'config_schema' } },
  list_tenant_config_backups: { tool: 'get_tenants', args: { view: 'config_backups' } },
  get_deployment_state: { tool: 'get_platform', args: { view: 'deployment' } },
  get_maintenance_tasks: { tool: 'get_platform', args: { view: 'maintenance' } },
  list_blocked_devices: { tool: 'get_platform', args: { view: 'blocked_devices' } },
  list_session_reports: { tool: 'get_platform', args: { view: 'session_reports' } },
  get_session_report_download: { tool: 'get_platform', args: { view: 'report_download' } },
  list_session_annotations: { tool: 'get_platform', args: { view: 'annotations' }, renames: WINDOW },
  list_rule_submissions: { tool: 'get_platform', args: { view: 'rule_submissions' } },
  get_rule_submission: { tool: 'get_platform', args: { view: 'rule_submissions' } },
  list_tables: { tool: 'query_table', note: 'Omit tableName to list the tables.' },
  update_tenant_config: { tool: 'manage_tenant_config', args: { action: 'update' } },
  revert_tenant_config: { tool: 'manage_tenant_config', args: { action: 'revert' } },
  review_rule_submission: { tool: 'manage_rules', args: { action: 'review' } },
  delete_rule_submission: { tool: 'manage_rules', args: { action: 'delete_submission' } },
  reseed_rules_from_github: { tool: 'manage_rules', args: { action: 'reseed' } },
  annotate_session: { tool: 'manage_session', args: { action: 'annotate' } },
  session_data: { tool: 'manage_session', args: { action: 'copy' } },
};

export const RETIRED_TOOL_NAMES: ReadonlySet<string> = new Set(Object.keys(RETIRED_TOOLS));

/** The caller may run the replacement (a tenant user never learns of a platform tool this way). */
function isReachable(r: Replacement, registered: RegisteredOperationTool[]): boolean {
  const tool = registered.find((t) => t.name === r.tool);
  if (!tool) return false;
  const fixed = Object.values(r.args ?? {});
  return fixed.length === 0 || fixed.some((v) => tool.operations.includes(v));
}

function retiredAnswer(name: string, r: Replacement): string {
  const call = `${r.tool}(${Object.entries(r.args ?? {}).map(([k, v]) => `${k}="${v}"`).join(', ')})`;
  const renames = Object.entries(r.renames ?? {}).map(([a, b]) => `${a} → ${b}`);
  return (
    `MCP error -32602: Tool ${name} was replaced: call ${call}` +
    (renames.length > 0 ? ` and rename ${renames.join(', ')}` : '') +
    '; the other arguments stay the same.' +
    (r.note ? ` ${r.note}` : '')
  );
}

/**
 * Register the retired names the caller may still reach. mcp-server-factory.ts hides them from
 * tools/list.
 * The schema accepts anything: the answer never runs the call, it only names the replacement.
 */
export function registerRetiredTools(server: McpServer, registered: RegisteredOperationTool[]): void {
  for (const [name, replacement] of Object.entries(RETIRED_TOOLS)) {
    if (registered.some((t) => t.name === name)) continue;
    if (!isReachable(replacement, registered)) continue;
    const text = retiredAnswer(name, replacement);
    server.registerTool(
      name,
      { description: `Replaced by ${replacement.tool}.`, inputSchema: z.looseObject({}), annotations: READ_ONLY },
      () => ({ content: [{ type: 'text' as const, text }], isError: true as const }),
    );
  }
}
