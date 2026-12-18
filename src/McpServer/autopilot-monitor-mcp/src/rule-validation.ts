/**
 * MCP-local validation of draft gather/analyze rules for the `test_rule(mode="validate")` tool.
 *
 * Three layers:
 * 1. JSON-Schema validation (ajv, draft 2020-12) against the baked schemas — the same
 *    contract CI enforces on the built-in rule catalog.
 * 2. Guardrail checks for gather targets, mirroring the AGENT's enforcement semantics
 *    (GatherRuleGuards.cs): hive-stripped, segment-bounded prefix matching for
 *    registry/file paths, whitespace-bounded prefixes for WMI, EXACT matching for
 *    commands, '/'-bounded channel matching for event logs, plus the hard blocks that
 *    config can never lift.
 * 3. Semantic lint that catches rules which would be schema-valid but silently dead or
 *    misleading in production (unreachable confidence threshold, non-evaluable factor
 *    DSL, unknown event types, unanchored allow-list regex, unresolvable {{tokens}}).
 *
 * Everything here is advisory pre-flight: the agent re-enforces guardrails on-device
 * and the backend re-validates structure on dry-run. This module must therefore only
 * ever REJECT things production would reject or silently ignore — never invent its
 * own stricter contract.
 */
import { Ajv2020 } from 'ajv/dist/2020.js';
import addFormatsModule from 'ajv-formats';

// ajv-formats ships CJS with `export =` typings that Node16 module resolution
// refuses to treat as callable through the default import — at runtime the
// default IS the plugin function. Narrow cast, no behaviour involved.
const addFormats = addFormatsModule as unknown as (ajv: Ajv2020) => void;
import { GATHER_RULE_SCHEMA, ANALYZE_RULE_SCHEMA, RULE_GUARDRAILS } from './rule-authoring.generated.js';
import { isKnownEventType } from './resource-catalog.js';
import { RULE_TEMPLATE_AUTO_FIELDS } from './interpolate-rule-template.js';
import { ANALYZE_RULE_EVIDENCE_KEYS } from './generated/wire-vocabularies.generated.js';

export type FindingLevel = 'error' | 'warning' | 'info';

export interface ValidationFinding {
  level: FindingLevel;
  message: string;
}

export interface ValidationResult {
  ruleType: 'gather' | 'analyze' | 'unknown';
  /** true when no error-level findings exist (warnings/info allowed). */
  valid: boolean;
  findings: ValidationFinding[];
}

// ── ajv setup (module-level: compiled once per process) ─────────────────────

const ajv = new Ajv2020({ allErrors: true, strict: false });
addFormats(ajv);
ajv.addSchema(GATHER_RULE_SCHEMA);
ajv.addSchema(ANALYZE_RULE_SCHEMA);

/** Validate against the single-rule $def directly — the top-level oneOf (rule |
 * {rules:[...]} wrapper) would produce confusing double errors for drafts. */
function schemaValidate(schemaId: unknown, defName: string, rule: unknown): ValidationFinding[] {
  const validate = ajv.getSchema(`${String(schemaId)}#/$defs/${defName}`);
  if (!validate) throw new Error(`Schema $defs/${defName} not found — generated schema changed shape`);
  if (validate(rule)) return [];
  return (validate.errors ?? []).map((e) => ({
    level: 'error' as const,
    message: `schema: ${e.instancePath || '(root)'} ${e.message}${e.keyword === 'enum' ? ` (${JSON.stringify((e.params as { allowedValues?: unknown[] }).allowedValues)})` : ''}`,
  }));
}

// ── Guardrail matching (mirrors GatherRuleGuards.cs) ────────────────────────

const flatRegistryPrefixes = RULE_GUARDRAILS.registryPrefixes.flatMap((g) => [...g.prefixes]);
const flatCommands = RULE_GUARDRAILS.allowedCommands.flatMap((g) => [...g.commands]);
const flatEventLogChannels = RULE_GUARDRAILS.eventLogChannels.flatMap((g) => [...g.channels]);

// Canonical WMI allowlist entry: exactly "SELECT * FROM <class>". Such entries
// contribute their class name; any other entry (none today) stays on the legacy
// literal-prefix path. Mirrors GatherRuleGuards.cs.
const CANONICAL_WMI_ENTRY_REGEX = /^SELECT\s+\*\s+FROM\s+([A-Za-z_][A-Za-z0-9_]*)$/i;

// WQL shape "SELECT <* | property-list> FROM <class>", class token bounded by
// whitespace or end of string (trailing WHERE permitted, Win32_BIOSX cannot
// pass as Win32_BIOS).
const WMI_QUERY_REGEX =
  /^SELECT\s+(?:\*|[A-Za-z_][A-Za-z0-9_]*(?:\s*,\s*[A-Za-z_][A-Za-z0-9_]*)*)\s+FROM\s+([A-Za-z_][A-Za-z0-9_]*)(?=\s|$)/i;

const allowedWmiClasses = new Set<string>();
const residualWmiPrefixes: string[] = [];
for (const entry of RULE_GUARDRAILS.wmiQueryPrefixes) {
  const m = CANONICAL_WMI_ENTRY_REGEX.exec(entry.trim());
  if (m) allowedWmiClasses.add(m[1].toLowerCase());
  else residualWmiPrefixes.push(entry);
}

/** Hard blocks enforced in agent CODE (not liftable via guardrails.json — the JSON
 * mirrors them for display and pre-flight; an agent-side parity test pins the two
 * equal). Additions in GatherRuleGuards.cs are fail-safe: the agent still blocks,
 * missing ones here just cost a pre-flight warning. */
const HARD_BLOCKED_PATH_PREFIXES: readonly string[] = RULE_GUARDRAILS.blockedFilePrefixes;
const HARD_BLOCKED_COMMAND_PATTERNS: readonly string[] = RULE_GUARDRAILS.blockedCommandPatterns;
const MAX_COMMAND_LENGTH: number = RULE_GUARDRAILS.maxCommandLength;

/** Segment-bounded prefix match: target equals the prefix or continues with '\'. */
function pathPrefixAllowed(target: string, prefixes: readonly string[]): boolean {
  const t = target.toLowerCase();
  return prefixes.some((p) => {
    const pl = p.toLowerCase();
    return t === pl || t.startsWith(pl + '\\');
  });
}

// The agent expands environment variables and the custom %LOGGED_ON_USER_PROFILE% token
// BEFORE it guards a path (FileCollector/LogParserCollector -> UserProfileResolver ->
// GatherRuleGuards). Judging the raw spelling instead reported targets as blocked that the
// device happily reads (%ProgramData%\...) and made token targets unjudgeable altogether.
// The profile name is unknown here, so the token resolves to a placeholder profile — the
// same device-independent stand-in the portal validator uses.
const COMMON_ENV_VARS: Record<string, string> = {
  '%ProgramData%': 'C:\\ProgramData',
  '%SystemRoot%': 'C:\\Windows',
  '%windir%': 'C:\\Windows',
  '%SystemDrive%': 'C:',
};
const USER_PROFILE_TOKEN = '%LOGGED_ON_USER_PROFILE%';
const USER_PROFILE_PLACEHOLDER = 'C:\\Users\\__AGENT_RESOLVED__';

/** The only profile subdirectories the C:\Users hard block ever releases. */
const ALLOWED_USER_PROFILE_SUBDIRS: readonly string[] = ['AppData\\Local', 'AppData\\Roaming'];

/** Vendor folders below the profile, relative to its root (GatherRuleGuards.AllowedUserProfileFilePrefixes). */
const USER_PROFILE_FILE_PREFIXES: readonly string[] = RULE_GUARDRAILS.userProfileFilePrefixes ?? [];

function escapeRegExp(literal: string): string {
  return literal.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

function expandPathTokens(target: string): string {
  let result = target.replace(
    new RegExp(escapeRegExp(USER_PROFILE_TOKEN), 'gi'), USER_PROFILE_PLACEHOLDER);
  for (const [envVar, replacement] of Object.entries(COMMON_ENV_VARS)) {
    result = result.replace(new RegExp(escapeRegExp(envVar), 'gi'), replacement);
  }
  return result;
}

/** True when the expanded path sits in the part of the profile the hard block releases. */
function isUnderUserProfileException(expanded: string): boolean {
  return ALLOWED_USER_PROFILE_SUBDIRS.some(
    (subdir) => pathPrefixAllowed(expanded, [`${USER_PROFILE_PLACEHOLDER}\\${subdir}`]));
}

/** True when a userProfileFilePrefixes entry admits the expanded path. */
function userProfilePrefixAllowed(expanded: string): boolean {
  return USER_PROFILE_FILE_PREFIXES.some(
    (prefix) => pathPrefixAllowed(expanded, [`${USER_PROFILE_PLACEHOLDER}\\${prefix}`]));
}

function stripRegistryHive(target: string): string {
  return target.replace(/^(HKLM|HKEY_LOCAL_MACHINE|HKCU|HKEY_CURRENT_USER)\\/i, '');
}

function checkGatherTarget(collectorType: string, target: string): ValidationFinding[] {
  const findings: ValidationFinding[] = [];
  switch (collectorType) {
    case 'registry': {
      const subPath = stripRegistryHive(target);
      if (!pathPrefixAllowed(subPath, flatRegistryPrefixes)) {
        findings.push({
          level: 'error',
          message:
            `guardrails: registry target "${target}" is not under any allowed prefix. ` +
            'See get_resource(name="rule_guardrails") → registryPrefixes. Note: the last allowed path segment must be followed by "\\" or end-of-string (segment-bounded matching). ' +
            'Widening the allowlist requires a contribution to rules/guardrails.json in the product repository.',
        });
      }
      break;
    }
    case 'file':
    case 'json':
    case 'xml':
    case 'logparser': {
      const expanded = expandPathTokens(target);

      // C:\Users is hard-blocked; %LOGGED_ON_USER_PROFILE% releases it for AppData\Local
      // and AppData\Roaming and nothing else. The release is not an allowance — the
      // allowlist below still decides, exactly as GatherRuleGuards.IsFilePathAllowed does.
      const blocked = HARD_BLOCKED_PATH_PREFIXES.find((p) => pathPrefixAllowed(expanded, [p]));
      if (blocked && !isUnderUserProfileException(expanded)) {
        findings.push({ level: 'error', message: `guardrails: "${target}" is under the hard-blocked path ${blocked} — the agent always refuses this, it cannot be allow-listed.` });
        break;
      }
      // The agent guards EVERY file collector — logparser included — against
      // filePrefixes alone (GatherRuleGuards.IsFilePathAllowed). diagnosticsPathPrefixes
      // governs admin-configured diagnostics paths, a different surface the collectors
      // never consult; offering it here reported logparser targets as allowed that the
      // agent refuses on the device (C:\Install\Log, winevt\Logs, WER, ProgramData\AutopilotMonitor).
      // logparser targets may carry a glob suffix (*.log) — segment-bounded prefix
      // matching covers that, the glob sits in the last segment.
      if (!pathPrefixAllowed(expanded, RULE_GUARDRAILS.filePrefixes) &&
          !userProfilePrefixAllowed(expanded)) {
        findings.push({
          level: 'error',
          message: `guardrails: ${collectorType} target "${target}" is not under any allowed file prefix (rule_guardrails → filePrefixes, or userProfileFilePrefixes below %LOGGED_ON_USER_PROFILE%).`,
        });
      }
      break;
    }
    case 'wmi': {
      // Trim like the agent does — an untrimmed target must not be a false positive.
      const t = target.trim().toLowerCase();
      const m = WMI_QUERY_REGEX.exec(t);
      let ok = m !== null && allowedWmiClasses.has(m[1]);
      if (!ok) {
        // Non-canonical allowlist entries keep the legacy literal-prefix match.
        ok = residualWmiPrefixes.some((p) => {
          const pl = p.toLowerCase();
          return t === pl || (t.startsWith(pl) && /\s/.test(t.charAt(pl.length)));
        });
      }
      if (!ok) {
        findings.push({
          level: 'error',
          message:
            `guardrails: WMI query "${target}" is not allowed — use "SELECT <properties or *> FROM <class>" against a class from rule_guardrails → wmiQueryPrefixes. ` +
            'Allowing additional classes requires a contribution to rules/guardrails.json in the product repository.',
        });
      }
      break;
    }
    case 'command_allowlisted': {
      // Hard guards enforced in agent CODE even in unrestricted mode (mirrors
      // GatherRuleGuards.IsCommandAllowed order: length cap → blocked patterns → allowlist).
      if (target.length > MAX_COMMAND_LENGTH) {
        findings.push({
          level: 'error',
          message: `guardrails: command exceeds the ${MAX_COMMAND_LENGTH}-character hard limit — the agent always refuses this, even in unrestricted mode.`,
        });
        break;
      }
      const targetLower = target.toLowerCase();
      const blockedPattern = HARD_BLOCKED_COMMAND_PATTERNS.find((p) => targetLower.includes(p.toLowerCase()));
      if (blockedPattern) {
        findings.push({
          level: 'error',
          message: `guardrails: command contains hard-blocked pattern "${blockedPattern}" — the agent always refuses this, even in unrestricted mode. It cannot be allow-listed.`,
        });
        break;
      }
      const t = target.trim().toLowerCase();
      if (!flatCommands.some((c) => c.trim().toLowerCase() === t)) {
        findings.push({
          level: 'error',
          message: `guardrails: command "${target}" is not on the allowlist. Commands match EXACTLY (no extra arguments). See rule_guardrails → allowedCommands.`,
        });
      }
      break;
    }
    case 'eventlog': {
      const channel = target.split('/')[0];
      const blocked = RULE_GUARDRAILS.blockedEventLogChannels.some((b) => b.toLowerCase() === channel.toLowerCase());
      if (blocked) {
        findings.push({ level: 'error', message: `guardrails: event log channel "${channel}" is hard-blocked (security-sensitive) and can never be collected.` });
        break;
      }
      const ok = flatEventLogChannels.some((c) => {
        const cl = c.toLowerCase();
        const tl = target.toLowerCase();
        return tl === cl || tl.startsWith(cl + '/');
      });
      if (!ok) {
        findings.push({ level: 'error', message: `guardrails: event log channel "${target}" is not on the allowlist (rule_guardrails → eventLogChannels).` });
      }
      break;
    }
    default:
      break; // unknown collectorType is already a schema error
  }
  return findings;
}

// ── Analyze-rule semantic lint ──────────────────────────────────────────────

/** The auto-captured fields a token may resolve to — the interpolator's own list. */
const AUTO_FIELDS = RULE_TEMPLATE_AUTO_FIELDS;

/** The only condition strings EvaluateConfidenceFactor parses — anything else is
 * silently false in production. Exact spacing matters. */
const FACTOR_CONDITION_SHAPE = /^(exists|count >= ?\d+|phase_duration > ?\d+)$/;

interface DraftCondition {
  signal?: string;
  source?: string;
  eventType?: string;
  dataField?: string;
  itemField?: string;
  operator?: string;
  value?: string;
  required?: boolean;
  correlateEventType?: string;
  joinField?: string;
  skewMetric?: string;
}

function checkEventTypeKnown(eventType: string | undefined, where: string): ValidationFinding[] {
  if (!eventType) return [];
  if (isKnownEventType(eventType)) return [];
  if (eventType.startsWith('gather_')) {
    return [{
      level: 'info',
      message: `${where}: eventType "${eventType}" follows the gather_ convention — make sure a gather rule with this outputEventType is deployed, otherwise the condition never matches.`,
    }];
  }
  return [{
    level: 'warning',
    message: `${where}: eventType "${eventType}" is not a known built-in event type (see get_resource(name="event_types")). If it is the outputEventType of a custom gather rule this is fine; otherwise the condition will never match.`,
  }];
}

/** Every template string of an analyze rule, with the field it sits in. */
function ruleTemplates(rule: Record<string, unknown>): Array<{ where: string; text: string }> {
  const out: Array<{ where: string; text: string }> = [];
  if (typeof rule.explanation === 'string') out.push({ where: 'explanation', text: rule.explanation });
  if (Array.isArray(rule.remediation)) {
    for (const step of rule.remediation as Array<{ title?: string; steps?: string[] }>) {
      if (typeof step?.title === 'string') out.push({ where: 'remediation', text: step.title });
      for (const s of step?.steps ?? []) if (typeof s === 'string') out.push({ where: 'remediation', text: s });
    }
  }
  const p = rule.presentation as
    | { summary?: unknown; subject?: { key?: unknown; name?: unknown } | null; facts?: Array<{ value?: unknown }> | null }
    | null
    | undefined;
  if (p && typeof p === 'object') {
    if (typeof p.summary === 'string') out.push({ where: 'presentation.summary', text: p.summary });
    if (typeof p.subject?.key === 'string') out.push({ where: 'presentation.subject.key', text: p.subject.key });
    if (typeof p.subject?.name === 'string') out.push({ where: 'presentation.subject.name', text: p.subject.name });
    (Array.isArray(p.facts) ? p.facts : []).forEach((f, i) => {
      if (typeof f?.value === 'string') out.push({ where: `presentation.facts[${i}].value`, text: f.value });
    });
  }
  return out;
}

/** Tokens per template: `token` alone, or `token` + `key` for a qualified `{{signal.key}}`. */
function extractTokenUses(rule: Record<string, unknown>): Array<{ where: string; token: string; key?: string }> {
  const uses: Array<{ where: string; token: string; key?: string }> = [];
  for (const { where, text } of ruleTemplates(rule)) {
    for (const m of text.matchAll(/\{\{\s*([a-zA-Z0-9_]+)(?:\.([a-zA-Z0-9_]+))?\s*\}\}/g)) {
      uses.push({ where, token: m[1], ...(m[2] !== undefined ? { key: m[2] } : {}) });
    }
  }
  return uses;
}

/**
 * Presentation advice beyond the schema: without the block the portal shows the explanation only;
 * subject key and name must come from one evidence entry, which only qualified tokens of a single
 * signal guarantee (a bare token may resolve from a different event than its neighbour).
 */
function lintPresentation(
  rule: Record<string, unknown>,
  uses: Array<{ where: string; token: string; key?: string }>,
): ValidationFinding[] {
  if (!rule.presentation || typeof rule.presentation !== 'object') {
    return [{
      level: 'info',
      message: 'No presentation block: the portal shows the explanation only. Add presentation.role, a summary and key facts so the finding can be grouped and read at a glance.',
    }];
  }
  const subjectUses = uses.filter((u) => u.where.startsWith('presentation.subject.'));
  const findings: ValidationFinding[] = [];
  if (subjectUses.some((u) => u.key === undefined)) {
    findings.push({
      level: 'warning',
      message: 'presentation.subject uses a bare token. Use qualified tokens of one signal, such as {{failed_app.appId}} and {{failed_app.appName}}, so key and name come from the same event.',
    });
  }
  if (new Set(subjectUses.filter((u) => u.key !== undefined).map((u) => u.token)).size > 1) {
    findings.push({
      level: 'warning',
      message: 'presentation.subject key and name read different signals — they may describe different events.',
    });
  }
  return findings;
}

function lintAnalyzeRule(rule: Record<string, unknown>): ValidationFinding[] {
  const findings: ValidationFinding[] = [];
  const conditions = (Array.isArray(rule.conditions) ? rule.conditions : []) as DraftCondition[];

  const seenSignals = new Set<string>();
  for (let i = 0; i < conditions.length; i++) {
    const c = conditions[i];
    const label = `conditions[${i}]`;

    if (c.signal) {
      if (seenSignals.has(c.signal)) {
        findings.push({ level: 'error', message: `${label}: duplicate signal "${c.signal}" — evidence is keyed by signal, the second entry overwrites the first.` });
      }
      seenSignals.add(c.signal);
    }

    if (c.source === 'event_correlation') {
      if (!c.correlateEventType) findings.push({ level: 'error', message: `${label}: event_correlation requires correlateEventType.` });
      if (!c.joinField) findings.push({ level: 'error', message: `${label}: event_correlation requires joinField.` });
      findings.push(...checkEventTypeKnown(c.correlateEventType, `${label}.correlateEventType`));
    }

    if (c.source === 'clock_skew') {
      if (c.skewMetric !== 'clock_jump' && c.skewMetric !== 'sustained_offset') {
        findings.push({ level: 'error', message: `${label}: clock_skew requires skewMetric ("clock_jump" or "sustained_offset").` });
      }
      if (c.operator !== 'gt' && c.operator !== 'gte') {
        findings.push({ level: 'error', message: `${label}: clock_skew supports only gt/gte — the threshold is compared against the skew MAGNITUDE.` });
      }
      const threshold = Number(c.value);
      if (!c.value || !Number.isFinite(threshold) || threshold <= 0) {
        findings.push({ level: 'error', message: `${label}: clock_skew requires a positive numeric value (threshold in seconds).` });
      } else if (threshold < 60) {
        findings.push({ level: 'warning', message: `${label}: clock_skew threshold below 60 s sits inside normal upload-latency noise — expect false positives.` });
      }
      if (c.eventType || c.dataField) {
        findings.push({ level: 'warning', message: `${label}: clock_skew ignores eventType/dataField — it measures Timestamp against ReceivedAt across the whole session.` });
      }
    }

    findings.push(...checkEventTypeKnown(c.eventType, label));

    if ((c.operator === 'regex' || c.operator === 'not_regex') && c.value) {
      try {
        new RegExp(c.value, 'i');
      } catch (e) {
        findings.push({ level: 'error', message: `${label}: value is not a valid regex (${(e as Error).message}). The engine uses .NET regex syntax — stick to the common subset.` });
      }
      if (c.operator === 'not_regex' && !c.value.startsWith('^')) {
        findings.push({
          level: 'warning',
          message: `${label}: not_regex allow-list pattern is not anchored with "^" — unanchored patterns let impostor values (e.g. an allowed name embedded in a longer string) pass. Anchor with ^ and \\b.`,
        });
      }
    }

    if ((c.source === 'event_data' || c.source === 'event_data_array') && !c.dataField) {
      findings.push({ level: 'error', message: `${label}: source ${c.source} requires dataField.` });
    }
  }

  // Precondition event types.
  const preconditions = (Array.isArray(rule.preconditions) ? rule.preconditions : []) as DraftCondition[];
  for (let i = 0; i < preconditions.length; i++) {
    findings.push(...checkEventTypeKnown(preconditions[i].eventType, `preconditions[${i}]`));
  }

  // Absence proves nothing: a required not_exists on an event the agent derives from the IME
  // logs is only as good as the tracker that would have matched it. When the tracker reports
  // ime_tracker_degraded (a line whose remaining patterns were skipped, a regex timeout, an
  // oversized line) the engine still evaluates the absence as true. The precondition below
  // suppresses the rule on those sessions; without it the author has to accept that risk
  // knowingly — hence a warning, never an error (production does not reject the rule).
  const hasTrackerCoverageGate = preconditions.some(
    (p) => p.eventType === IME_TRACKER_DEGRADED_EVENT_TYPE && p.operator === 'not_exists' && !p.dataField,
  );
  if (!hasTrackerCoverageGate) {
    for (let i = 0; i < conditions.length; i++) {
      const c = conditions[i];
      if (c.operator !== 'not_exists' || c.required !== true || !c.eventType || c.dataField) continue;
      if (!IME_LOG_DERIVED_EVENT_TYPES.has(c.eventType)) continue;
      findings.push({
        level: 'warning',
        message:
          `conditions[${i}]: required not_exists on "${c.eventType}" asserts an ABSENCE of an IME-log-derived event — ` +
          'it is only as good as the log tracker that would have matched it. Either add a precondition ' +
          `{ eventType: "${IME_TRACKER_DEGRADED_EVENT_TYPE}", operator: "not_exists" } so the rule stays silent when the tracker ` +
          'skipped work, or build the rule on a positive agent signal instead (pattern: app_install_starved). ' +
          'get_session(view="summary") → coverage.gaps shows the tracker state per session.',
      });
    }
  }

  // Confidence factors: exact DSL shapes; "count >= N" counts EVENTS of type factor.signal.
  const factors = (Array.isArray(rule.confidenceFactors) ? rule.confidenceFactors : []) as Array<{ signal?: string; condition?: string; weight?: number }>;
  let positiveWeights = 0;
  for (let i = 0; i < factors.length; i++) {
    const f = factors[i];
    if (!f.condition || !FACTOR_CONDITION_SHAPE.test(f.condition)) {
      findings.push({
        level: 'error',
        message: `confidenceFactors[${i}]: condition "${f.condition}" is not evaluable — supported shapes (exact spacing): "exists", "count >= N", "phase_duration > N". In production this factor would silently never apply.`,
      });
    } else if (f.condition === 'exists' && f.signal && !seenSignals.has(f.signal)) {
      findings.push({
        level: 'warning',
        message: `confidenceFactors[${i}]: "exists" refers to signal "${f.signal}" but no condition declares that signal — the factor can never apply.`,
      });
    } else if (f.condition.startsWith('count >=')) {
      findings.push(...checkEventTypeKnown(f.signal, `confidenceFactors[${i}].signal (event type for "count >=")`));
    }
    if (typeof f.weight === 'number' && f.weight > 0) positiveWeights += f.weight;
  }

  // Threshold reachability.
  const base = typeof rule.baseConfidence === 'number' ? rule.baseConfidence : 50;
  const threshold = typeof rule.confidenceThreshold === 'number' ? rule.confidenceThreshold : 40;
  if (threshold > base + positiveWeights) {
    findings.push({
      level: 'error',
      message: `confidenceThreshold (${threshold}) exceeds baseConfidence + all positive factor weights (${base} + ${positiveWeights}) — the rule can mathematically never fire.`,
    });
  } else if (threshold > base) {
    findings.push({
      level: 'info',
      message: `confidenceThreshold (${threshold}) is above baseConfidence (${base}) — the rule only fires when confidence factors apply. Intentional for corroborated findings; lower the threshold if the required conditions alone should fire it.`,
    });
  }

  // {{token}} resolvability (interpolation order: dataField → auto fields → signal).
  const resolvable = new Set<string>([...AUTO_FIELDS]);
  for (const c of conditions) {
    if (c.dataField) resolvable.add(c.dataField);
    if (c.signal) resolvable.add(c.signal);
    // event_data_array evidence carries the matched element under field=itemField,
    // so {{itemField}} interpolates at runtime (see EvaluateEventDataArrayCondition).
    if (c.itemField) resolvable.add(c.itemField);
    // clock_skew evidence carries a preformatted summary under field=skewSummary,
    // so {{skewSummary}} interpolates at runtime (see EvaluateClockSkewCondition).
    if (c.source === 'clock_skew') resolvable.add('skewSummary');
  }
  // A qualified {{signal.key}} resolves only from that condition's evidence; which keys an
  // evidence entry carries depends on the condition source (C# RuleEvidenceKeys, pinned against
  // the evaluators). Reported once per token.
  const conditionBySignal = new Map(conditions.filter((c) => c.signal).map((c) => [c.signal!, c]));
  const reported = new Set<string>();
  for (const use of extractTokenUses(rule)) {
    const raw = use.key === undefined ? use.token : `${use.token}.${use.key}`;
    if (reported.has(raw)) continue;
    let problem: string | null = null;
    if (use.key === undefined) {
      if (!resolvable.has(use.token)) {
        problem = `no condition dataField/signal or auto-captured field (${AUTO_FIELDS.join(', ')}) resolves it`;
      }
    } else {
      const condition = conditionBySignal.get(use.token);
      const keys = condition ? ANALYZE_RULE_EVIDENCE_KEYS[condition.source ?? ''] ?? [] : [];
      if (!condition) problem = `no condition has the signal "${use.token}"`;
      else if (!keys.includes(use.key)) {
        problem = `a ${condition.source} condition never records "${use.key}" (it records: ${keys.join(', ')})`;
      }
    }
    if (problem) {
      reported.add(raw);
      findings.push({
        level: 'warning',
        message: `${use.where} references {{${raw}}} but ${problem} — it will render literally as {{${raw}}}.`,
      });
    }
  }

  findings.push(...lintPresentation(rule, extractTokenUses(rule)));

  if (rule.markSessionAsFailedDefault === true) {
    findings.push({
      level: 'info',
      message: 'markSessionAsFailedDefault=true escalates every firing of this rule to a terminal FAILED session status (KO criterion). Dry-run against sessions that should NOT fail before enabling.',
    });
  }

  // ── evaluateOn (interim evaluation) lints — internal/docs/rules/analyze-rule-triggers.md ──
  const evaluateOn = (Array.isArray(rule.evaluateOn) ? rule.evaluateOn : []).filter(
    (t): t is string => typeof t === 'string',
  );
  const interimTriggers = evaluateOn.filter((t) => t !== 'enrollment_end');
  if (interimTriggers.length > 0) {
    for (const trigger of interimTriggers) {
      if (trigger.startsWith('on_event:')) {
        const eventType = trigger.slice('on_event:'.length);
        findings.push(...checkEventTypeKnown(eventType, `evaluateOn "${trigger}"`));
        if (BLOCKED_INTERIM_TRIGGER_EVENT_TYPES.has(eventType)) {
          findings.push({
            level: 'error',
            message: `evaluateOn "${trigger}": ${eventType} is a HARD-BLOCKED high-frequency telemetry event — it occurs on nearly every ingest batch and would run analysis continuously. The backend rejects this trigger on save and the runtime ignores it. Pick a rare, problem-indicating event type instead.`,
          });
        }
      }
    }

    // Terminal-precondition trap: mid-run these gates pass trivially (the session is not
    // terminal yet), so a rule that relies on them as its only suppression will fire on
    // healthy in-flight sessions. Interim-enabled rules need monotonic or repetition-gated
    // conditions instead.
    const terminalEventTypes = new Set(['enrollment_complete', 'enrollment_failed', 'session_timeout']);
    const gates: Array<{ list: DraftCondition[]; label: string }> = [
      { list: preconditions, label: 'preconditions' },
      { list: conditions, label: 'conditions' },
    ];
    for (const { list, label } of gates) {
      for (let i = 0; i < list.length; i++) {
        const g = list[i];
        if (g.operator === 'not_exists' && g.eventType && terminalEventTypes.has(g.eventType)) {
          findings.push({
            level: 'warning',
            message: `${label}[${i}]: not_exists on "${g.eventType}" combined with an interim evaluateOn trigger passes trivially mid-run — the suppression only works at enrollment end. Make the rule's conditions monotonic (e.g. require repetition via a count factor/threshold) or drop the interim trigger.`,
          });
        }
      }
    }

    if (rule.markSessionAsFailedDefault === true && !evaluateOn.includes('enrollment_end')) {
      findings.push({
        level: 'warning',
        message: 'markSessionAsFailedDefault=true with interim-only evaluateOn triggers: the KO escalation is suppressed on interim runs and this rule never runs at enrollment end — the KO would never apply. Add "enrollment_end" to evaluateOn or drop the KO flag.',
      });
    }
  }

  return findings;
}

/**
 * Event types emitted on effectively every batch (telemetry cadence) — an on_event interim
 * trigger keyed to one of these would turn every ingest into an analyze run. Sourced from
 * the baked guardrails mirror (rules/guardrails.json → RULE_GUARDRAILS); enforcement itself
 * is code-only in the backend (AnalyzeRuleTriggers.BlockedOnEventTypes) with a parity test
 * pinning the two sets.
 */
const BLOCKED_INTERIM_TRIGGER_EVENT_TYPES = new Set<string>(
  ((RULE_GUARDRAILS as Record<string, unknown>).blockedInterimTriggerEventTypes as readonly string[] | undefined) ?? [],
);

/**
 * Event types the agent derives from the IME log files (ImeLogTracker + its adapter). Their
 * absence in a session can mean "never happened" OR "the tracker skipped the line" — the
 * absence lint above tells the two apart via the ime_tracker_degraded precondition. Mirrored
 * from rules/guardrails.json (imeLogDerivedEventTypes); the backend catalog-policy test reads
 * the same file, so the built-in catalog and this lint judge by one list.
 */
export const IME_LOG_DERIVED_EVENT_TYPES: ReadonlySet<string> = new Set<string>(
  ((RULE_GUARDRAILS as Record<string, unknown>).imeLogDerivedEventTypes as readonly string[] | undefined) ?? [],
);

/** The tracker's one-shot self-report of skipped work (Constants.EventTypes.ImeTrackerDegraded). */
export const IME_TRACKER_DEGRADED_EVENT_TYPE = 'ime_tracker_degraded';

// ── Gather-rule semantic lint ───────────────────────────────────────────────

function lintGatherRule(rule: Record<string, unknown>): ValidationFinding[] {
  const findings: ValidationFinding[] = [];
  const trigger = rule.trigger as string | undefined;

  // Mirrors GatherRulesFunction.ValidateScopeAndEmitMode: both scope fields set
  // is a 400 at create/update time (the schema enums cover the token values, but
  // cannot express this exclusivity).
  const hasActivePhases = Array.isArray(rule.activePhases) && rule.activePhases.length > 0;
  const hasFromPhase = typeof rule.activeFromPhase === 'string' && rule.activeFromPhase.length > 0;
  if (hasActivePhases && hasFromPhase) {
    findings.push({
      level: 'error',
      message: 'activePhases and activeFromPhase are mutually exclusive — set only one (the backend rejects rules with both, HTTP 400).',
    });
  }

  if (trigger === 'interval' && typeof rule.intervalSeconds !== 'number') {
    findings.push({ level: 'error', message: 'trigger "interval" requires intervalSeconds.' });
  }
  if (trigger === 'on_event' && !rule.triggerEventType) {
    findings.push({ level: 'error', message: 'trigger "on_event" requires triggerEventType.' });
  }
  if ((trigger === 'phase_change' || trigger === 'phase_exit') && !rule.triggerPhase) {
    findings.push({ level: 'info', message: `trigger "${trigger}" without triggerPhase fires on EVERY phase transition — set triggerPhase to collect once at a specific phase.` });
  }

  const outputEventType = rule.outputEventType as string | undefined;
  if (outputEventType) {
    if (isKnownEventType(outputEventType)) {
      findings.push({
        level: 'warning',
        message: `outputEventType "${outputEventType}" collides with a built-in event type — analyze rules and the timeline could no longer tell your collected events from agent events. Use a gather_ prefixed name.`,
      });
    } else if (!outputEventType.startsWith('gather_')) {
      findings.push({ level: 'warning', message: `outputEventType "${outputEventType}" does not follow the gather_ naming convention (e.g. "gather_${outputEventType}").` });
    }
  }

  if (typeof rule.collectorType === 'string' && typeof rule.target === 'string') {
    findings.push(...checkGatherTarget(rule.collectorType, rule.target));
  }

  if (rule.collectorType === 'logparser') {
    findings.push(...lintLogparserParameters(rule));
  }

  return findings;
}

/** logparser-specific parameter lint. Matching runs on the DEVICE with .NET regex —
 * this only pre-checks what would make the rule dead; real pattern testing belongs in
 * test_rule(mode="log_pattern") (agent-exact engine). */
function lintLogparserParameters(rule: Record<string, unknown>): ValidationFinding[] {
  const findings: ValidationFinding[] = [];
  const parameters = (rule.parameters ?? {}) as Record<string, unknown>;
  const pattern = parameters.pattern;

  if (typeof pattern !== 'string' || pattern.length === 0) {
    findings.push({ level: 'error', message: 'logparser requires parameters.pattern — without it the rule can never match.' });
    return findings;
  }

  try {
    // JS compile is only an approximation of the agent's .NET engine — good enough to
    // catch syntax errors, not equivalence.
    new RegExp(pattern);
  } catch (e) {
    findings.push({ level: 'error', message: `parameters.pattern does not compile (${(e as Error).message}). Note the agent uses .NET regex syntax.` });
  }

  findings.push({
    level: 'info',
    message:
      'logparser matching is case-SENSITIVE and runs on the agent\'s .NET regex engine — a pattern verified in a JS/PHP/Python tester can behave differently. ' +
      'Test it with test_rule(mode="log_pattern", pattern, sampleLines) against real lines from the log file before deploying (Tenant Admin).',
  });

  const format = parameters.format;
  if (typeof format === 'string' && format.toLowerCase() !== 'text' && format.toLowerCase() !== 'cmtrace') {
    findings.push({
      level: 'warning',
      message: `parameters.format "${format}" is not a known format — the agent treats anything other than "text" as CMTrace mode.`,
    });
  }

  return findings;
}

// Mirror of AutopilotMonitor.Shared.Models.RuleIdPolicy — keep in sync. The CUSTOM
// category is the sanctioned tenant namespace; everything else in the numeric grid is
// reserved for platform built-ins.
const RESERVED_BUILTIN_ID = /^(ANALYZE|GATHER)-(?!CUSTOM-)[A-Z]+-\d+$/i;

// ── Entry point ─────────────────────────────────────────────────────────────

export function validateRuleDraft(rule: Record<string, unknown>): ValidationResult {
  const ruleId = typeof rule.ruleId === 'string' ? rule.ruleId : '';
  const ruleType: ValidationResult['ruleType'] =
    typeof rule.collectorType === 'string' || ruleId.startsWith('GATHER-')
      ? 'gather'
      : Array.isArray(rule.conditions) || ruleId.startsWith('ANALYZE-')
        ? 'analyze'
        : 'unknown';

  if (ruleType === 'unknown') {
    return {
      ruleType,
      valid: false,
      findings: [{
        level: 'error',
        message:
          'Cannot tell whether this is a gather rule (collectorType/target, ruleId GATHER-…) or an analyze rule (conditions, ruleId ANALYZE-…). ' +
          'Read get_resource(name="rule_authoring_guide") for the two shapes.',
      }],
    };
  }

  const findings = ruleType === 'gather'
    ? [...schemaValidate(GATHER_RULE_SCHEMA.$id, 'gatherRule', rule), ...lintGatherRule(rule)]
    : [...schemaValidate(ANALYZE_RULE_SCHEMA.$id, 'analyzeRule', rule), ...lintAnalyzeRule(rule)];

  // Warning, not error: platform built-ins legitimately live in this namespace, and this
  // module cannot see whether the caller is authoring one. For tenant custom rules the
  // backend enforces the reservation at create/update time (HTTP 409).
  if (RESERVED_BUILTIN_ID.test(ruleId)) {
    findings.push({
      level: 'warning',
      message:
        `ruleId '${ruleId}' lies in the reserved built-in namespace (ANALYZE|GATHER)-<CATEGORY>-<NUMBER> — ` +
        'the backend rejects tenant custom rules with such IDs (gaps included: they are usually retired rules that may return). ' +
        "Use the CUSTOM category instead (e.g. 'ANALYZE-CUSTOM-001'). " +
        'Ignore this warning only when authoring a platform built-in rule.',
    });
  }

  return {
    ruleType,
    valid: !findings.some((f) => f.level === 'error'),
    findings,
  };
}
