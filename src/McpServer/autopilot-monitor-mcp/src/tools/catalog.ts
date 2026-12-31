/**
 * The tool catalog: every tool the server lists, the text the model reads about it, and the
 * role context the operations are collected for.
 *
 * Text placement (D-269 budget: the catalog is re-sent on every turn, hosts cut each
 * description at 2048 characters):
 *  - a tool's summary and one line per operation say WHICH call answers a question;
 *  - argument descriptions say how to fill an argument;
 *  - an operation's notes say how to READ its result. They travel with the first page of a
 *    successful result, so they cost context only when the operation runs.
 */
import { z } from 'zod';
import type { McpServer } from '@modelcontextprotocol/server';
import type { SearchProvider, DocsSearchBundle } from '../search-provider.js';
import { MCP_USAGE_VIEWS } from '../api-usage-shape.js';
import { TENANT_ACTIVITY_VIEWS } from '../tenant-activity-shape.js';
import { MAX_SEARCH_QUERY_CHARS } from './search.js';
import { ContinuationSchema, CONTINUATION_DESCRIPTION, SessionIdSchema, TenantGuidSchema, pageSizeDescription, tenantIdDescription, windowWireArgs } from './shared.js';
import { DEFAULT_FIRST_PAGE_SIZE } from '../client.js';
import { SESSION_STATUSES } from '../generated/wire-vocabularies.generated.js';
import { TIMELINE_ORDER_DOCS_URL } from '../config.js';

/**
 * How a page of a filtered list reads: the backend fills it within a budget per call, and the tool
 * scans on past pages that came back empty. Said in the notes of every operation that pages that way.
 */
const FILLED_PAGE_NOTE =
  'A filtered page holds pageSize matches unless the backend\'s budget per call ran out first (partial=true: ' +
  'nothing is missing up to its nextLink). count 0 without nextLink means no matches among the tenants this read ' +
  'covers; moreToScan=true means this call met only empty pages — continue with the nextLink.';
import { OperationRegistry, registerOperationTool, SOLE_OPERATION, type RegisteredOperationTool, type ToolSpec } from './operation-tool.js';
import { addSessionOperations } from './sessions.js';
import { addSearchOperations } from './search.js';
import { addAdminOperations } from './admin.js';
import { addRuleOperations } from './rules.js';

/** Who is calling, as far as the catalog is concerned (see tools.ts for the role model). */
export interface CatalogContext {
  /** Platform scope: Global Admin or Global Reader. */
  ga: boolean;
  /** A real Global Admin: raw tools, tenant configuration, every write. */
  strictGa: boolean;
  /** Delegated (MSP) caller: tenantId required, bounded to the managed tenants. */
  delegated: boolean;
  /** Platform role or Tenant Admin: the rule dry-runs. */
  ruleDryRun: boolean;
  knowledgeBase?: SearchProvider;
  eventTypeIndex?: SearchProvider;
  docs?: DocsSearchBundle;
}

const SESSION_TENANT = 'Optional; resolved from the session when omitted.';

/** Wire `view` of get_metrics: the views of mcp_usage and tenant_activity; each operation validates its own. */
const METRIC_VIEWS = [...new Set<string>([...MCP_USAGE_VIEWS, ...TENANT_ACTIVITY_VIEWS])] as [string, ...string[]];

/** Collect every operation the caller may run. */
export function collectOperations(ctx: CatalogContext): OperationRegistry {
  const reg = new OperationRegistry();
  addSessionOperations(reg, ctx);
  addSearchOperations(reg, ctx);
  addAdminOperations(reg, ctx);
  addRuleOperations(reg, ctx);
  return reg;
}

/** The catalog text, tailored to the caller (a tenant user reads no platform wording). */
export function catalogSpecs(ctx: CatalogContext): ToolSpec[] {
  const { ga, delegated } = ctx;
  const tenantId = z.string().optional().describe(tenantIdDescription(ga, delegated));
  const pageSize = z.coerce.number().int().min(1).max(1000).optional()
    .describe('Rows per page (default 50 on the first page; bounds per operation).');
  const continuation = ContinuationSchema.optional().describe(CONTINUATION_DESCRIPTION);

  return [
    {
      name: 'get_session',
      title: 'Session',
      summary: 'One enrollment session. Start every session investigation with view=summary, then drill in.',
      discriminator: { name: 'view', default: 'summary' },
      args: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated, SESSION_TENANT, SESSION_TENANT)),
      },
      scopedArgs: ['tenantId', 'includeAnalysis'],
      operations: {
        summary: {
          line: 'status, observation coverage, backend verdict (headline), key-event timeline, rule analysis, stats.',
          notes:
            'headline is the backend verdict (outcome, cause, failed ESP step, culprit apps, what an unfinished session ' +
            'waited for; null when unavailable). coverage says from when the agent actually watched and how healthy its ' +
            'IME log tracker, collectors, upload and diagnostics package were; coverage.gaps lists one line per known ' +
            'blind spot — read it before treating a missing event as proof that something did not happen. ' +
            'coverage.clockSteps (only after a device clock step of 5 minutes or more) says which times around each step ' +
            `are off: ${TIMELINE_ORDER_DOCS_URL}#the-device-clock-was-wrong. The timeline ` +
            'keeps the 50 most relevant key events: errors, phase transitions, warnings, starts of apps and scripts that ' +
            'failed or never ended, outcomes (app installed or skipped, script completed, app summary), other starts, and ' +
            'last remediations that found nothing to fix and starts of scripts that ended; noise filtered. stats.keyEventsDropped counts per ' +
            'eventType what the cap left out, with its time span: query_events(mode="timeline", sessionId, eventType) ' +
            'returns those. A row with repeated stands for count events that say the same (only a duration in the ' +
            'message may differ), from timestamp to lastAt. stats.keyEventsFolded counts the events behind such rows, ' +
            'app summaries the next one superseded and an app\'s second Installing after its download. phase is left out where the event has none. A key event with an error code ' +
            'shows errorCode and errorText. Event payloads (data) are not included: query_events(mode="timeline") ' +
            'returns them, view=record the full metadata. stats.appInstalls with source=app_tracking_summary is the ' +
            'IME\'s own state of every app it tracked in every ESP phase, each app once, as of reportedAt; the ' +
            'portal\'s "X of Y installed" shows the same figures. notStarted = known to the IME, no download or ' +
            'install begun by then; inProgress = downloading or installing then; likelyStuck = counted as failed ' +
            'because the ESP app phase timed out, not because the IME reported an error. installed and skipped are ' +
            'each app\'s final state there: its own app_install_* events keep Installed once seen, so they can show ' +
            'a few more installed and fewer skipped. source=events means the agent sent no such summary: the figures ' +
            'count app events, which repeat per download, retry and skip. Apps that RealmJoin installs are counted ' +
            'in neither. Other app counts measure other sets and can differ: the ESP step texts in headline are ' +
            'Windows\' own count for that phase (Office included), headline.espConfig.blockingAppCount the apps the ' +
            'ESP lists as blocking. ignoredCount in the raw app_tracking_summary payload counts app IDs the tracker ' +
            'stopped following (user-targeted apps during device setup, the apps of a finished phase), not apps.',
        },
        vulnerabilities: {
          line: 'the stored vulnerability report of the device: vulnerable software, installed versions, CVEs.',
          notes:
            'cves rows follow cveColumns: the most urgent CVEs of a finding, while totalCves counts all. notEvaluated ' +
            'and unmatched software was not checked against CVEs: unknown, never clean. find_sessions(by="cve") finds the ' +
            'other devices with one of them.',
        },
        record: { line: 'the full stored record with all device metadata; includeAnalysis=true adds the rule analysis.' },
        timing: {
          line: 'where the enrollment time went: wall-clock spans, ESP-blocking app installs on the critical path, reboot outages.',
          notes:
            'The spans (device_prep, esp_apps, os_update, awaiting_sign_in, identity_hello, user_esp, ' +
            'waiting_for_realmjoin, realmjoin, desktop_handoff) plus an explicit unattributed remainder partition the ' +
            'session\'s authoritative duration exactly; the WhiteGlove pause is excluded by design. os_update is the OOBE ' +
            'quality update (outcome, installed and missing KBs, restarts in osUpdates); awaiting_sign_in runs from its ' +
            'restart until the user is back; waiting_for_realmjoin = only RealmJoin was left and had not begun, realmjoin ' +
            '= its deployment from then on. An app\'s seconds are its ACTIVE install time across all IME passes and ' +
            'attempts (broader than get_metrics(metric="apps"), which measures the final attempt). breakdown=null means ' +
            'no computable attribution (pre-feature, non-terminal or Incomplete, or no such session): unknown, never zero.',
        },
        diagnostics: {
          line: 'a ~10-minute download URL for the agent diagnostics ZIP (agent and IME logs, DecisionCore journal); needs a client that can download and unzip.',
          notes:
            'Download from downloadUrl without an auth header (it carries a signed ticket until expiresAt; call this view ' +
            'again for a fresh one) and unzip locally; the backend never parses the archive. Read the files in the order of ' +
            'get_resource(name="diag_zip_layout"); AppWorkload*.log can be hundreds of MB — grep it, never read it whole. ' +
            'Correlating the agent log with query_events is the strongest root-cause path; search_knowledge(source="rules") ' +
            'finds the rules and patterns for what it shows.',
        },
        export: {
          line: 'a ~10-minute download URL for every stored row of a session of your own tenant, to fill a local emulator; sessions of other tenants are refused.',
          notes:
            'Download from downloadUrl without an auth header (it carries a signed ticket until expiresAt; call this view ' +
            'again for a fresh one) and save it as fileName: gzip-compressed JSON with every stored row of the session, each ' +
            'column with its storage type, built when you download it. Takes no tenantId: the session must belong to your ' +
            'own tenant. For a session of another tenant, copy it into your own tenant with manage_session(action="copy") ' +
            'first, which replaces its identities, then export the copy.',
        },
      },
    },
    {
      name: 'query_events',
      title: 'Events',
      summary: 'Enrollment events. mode=search ranks events by relevance (try it first); timeline and raw return the unranked stream.',
      discriminator: { name: 'mode' },
      args: {
        query: z.string().max(MAX_SEARCH_QUERY_CHARS)
          .describe('search: what to find, in natural language (e.g. "machine restarted unexpectedly", "app download stuck").'),
        sessionId: SessionIdSchema.optional()
          .describe('timeline: required on the first page. search: scan this one session completely (every field). raw: filter to it.'),
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated,
          'Scope to one tenant; omit for cross-tenant, or to resolve it from sessionId.', 'Optional; defaults to your tenant.')),
        eventType: z.string().optional()
          .describe('A value from get_resource(name="event_types") or a gather rule\'s own outputEventType.'),
        source: z.string().optional()
          .describe('Collector that recorded the event, or a part of its name (e.g. "ImeLogTracker", "DecisionEngine").'),
        fields: z.string().optional().describe(
          'Projection. timeline: camelCase keys; an unfiltered read omits the multi-KB "data" payload unless fields lists ' +
          '"data" or "data.<key>" (e.g. "data.errorCode"). raw: PascalCase column names (PartitionKey and RowKey always ' +
          'kept; DataJson is the raw payload string, by default only on a filtered read).'),
        pageSize: z.coerce.number().int().min(1).max(1000).optional()
          .describe('Rows per page (default 50 on the first page). raw with DataJson in the projection: at most 100.'),
        ...windowWireArgs({
          days: 'window on the event time, days before to or now.',
          to: 'window end (default now).',
        }),
      },
      scopedArgs: ['severity', 'source', 'pageSize', 'continuation', 'days', 'from', 'to', 'topK', 'minScore'],
      operations: {
        search: {
          line: 'ranked hybrid keyword + semantic search, across sessions or inside one (sessionId); depth="deep" for exhaustive recall.',
          notes:
            'Candidate event types are chosen semantically and lexically, then each event is scored by prefix- and ' +
            'synonym-aware keyword matching blended with its type\'s relevance, so intent-only queries hit without ' +
            'literal overlap. semanticOnly flags hits without a keyword match; matchedData quotes the payload where ' +
            'only it holds the words (key: excerpt; in full with mode="timeline", fields="data.<key>"). Problem ' +
            'wording (error, fail, stuck, timeout) lifts failure and Warning events; among equal hits those of the ' +
            'event types closest to the question come first, across sessions then the newest. An event ' +
            'with an error code the query names leads, in any spelling (0x80070002 = -2147024894); errorCodes counts the ' +
            'scanned events per code. The words of a script\'s name count when the search covers one tenant or session. ' +
            'Only the top topK return: compare resultCount with eventsMatched; matchedSessionIds are the sessions to drill into. Without sessionId, recall is driven by ' +
            'event TYPES: a concept with no related type does not surface even inside another event\'s data — pass a ' +
            'sessionId for a complete scan. One type\'s events score alike and can fill every result: matchedTypes lists ' +
            'each type with a hit, strongest first, counted in this scan only; read it before ruling a type out, and list ' +
            'a type completely with find_sessions(by="event"). truncated=true: not every matching event was ' +
            'read; recallNote says whether the results are final all the same or were cut short.',
        },
        timeline: {
          line: 'every event of one session, filterable by eventType, severity and source.',
          notes:
            `${FILLED_PAGE_NOTE} An empty first page for an eventType outside the catalog carries eventTypeNote with ` +
            'the closest built-in types. Pages follow the device time; each page is sorted by sequence, the order the ' +
            'agent recorded the events and the portal lists them. A row read back from a log later, or stamped by a ' +
            'wrong device clock, can sit on another page than its portal neighbours: when that order matters, read ' +
            'every page and sort by sequence. Times that step back or jump between rows are expected, not corrupt data: ' +
            `${TIMELINE_ORDER_DOCS_URL}.`,
        },
        raw: {
          line: 'the literal stored Events rows across sessions (PascalCase, DataJson unparsed, Severity and Phase as ints), filtered by type, session, source or time.',
          notes:
            'Deliberately unenriched: no decoded error meanings (timeline and search have them). With a filter the tool ' +
            'scans past empty pages: count 0 without nextLink = no matches; moreToScan=true = the scan budget was hit, ' +
            'continue with the nextLink. pageSize is the index-scan cadence (one indexed session can contribute several ' +
            'events); partial=true marks a page that ended early — nothing is missing up to its nextLink. After a ' +
            'timeout the tool retries once with half the pageSize on the same cursor (retriedWithPageSize). from/to ' +
            'filter on the event time, not on the storage write time. Order: without sessionId the first page holds the ' +
            'sessions that started last, but the rows of a page run oldest to newest, so its latest event stands at the ' +
            'end; a session that started earlier can hold a later event on a following page. With sessionId the pages ' +
            'run oldest to newest too.',
        },
      },
    },
    {
      name: 'find_sessions',
      title: 'Find Sessions',
      summary: 'Find enrollment sessions.',
      discriminator: { name: 'by', default: 'filters' },
      args: {
        tenantId,
        pageSize: z.coerce.number().int().min(1).max(1000).optional()
          .describe(pageSizeDescription(DEFAULT_FIRST_PAGE_SIZE, 1000, 'Raise it for full sweeps.')),
        continuation,
        ...windowWireArgs({
          days: 'window on the session start: days before to or now (by=location, app: default 30).',
          to: 'window end (default now); by=location and app always end now.',
        }),
        // by=app takes the outcome of the install, two of these values.
        status: z.enum(SESSION_STATUSES).optional().describe(
          'Enrollment status. Pending = White Glove pre-provisioning done, awaiting user enrollment; Stalled = no ' +
          'progress for a while (non-terminal, can heal back to InProgress). by=app: Failed or Succeeded installs.'),
      },
      operations: {
        filters: {
          line: 'by status, device, versions, dates, network, Autopilot profile or deviceProperties; format="raw" returns the literal stored rows.',
          notes: `${FILLED_PAGE_NOTE} For counting, fields="sessionId,status" is enough.`,
        },
        event: {
          line: 'sessions that contain an event type (e.g. app_install_failed).',
          notes: `${FILLED_PAGE_NOTE} The newest session comes first${ga ? ', across tenants too' : ''}.`,
        },
        cve: {
          line: 'sessions whose software inventory reported the CVE cveId (needs vulnerability scanning).',
          notes: `${FILLED_PAGE_NOTE}${ga ? ' Without tenantId one tenant follows the other.' : ''}`,
        },
        app: {
          line: 'installs of one app (appName), failed first.',
          notes:
            'One row per enrollment that installed the app in window; installStatus, installStartedAt and installSeconds ' +
            `are the install's, not the session's. The name matches whole${ga ? '; without tenantId its case counts too' : ', ignoring case'}: ` +
            'similar names are other apps. ' +
            'An app that Intune and RealmJoin both install shows its Intune installs.',
        },
        location: { line: 'sessions of one location from get_metrics(metric="geography"): country, region, city or locationKey.' },
      },
    },
    metricsSpec(ctx, tenantId, continuation),
    {
      name: 'search_knowledge',
      title: 'Search Knowledge',
      summary:
        'Search a knowledge corpus. Query in ENGLISH: the corpora and the embedding model are English-only, so translate ' +
        'the user\'s question and answer in their language.',
      discriminator: { name: 'source' },
      args: {
        query: z.string().min(1).max(MAX_SEARCH_QUERY_CHARS)
          .describe('What to find, in natural language; source="error_code": the one code, symbol or state to explain.'),
        minScore: z.coerce.number().min(0).max(1).optional()
          .describe('Minimum similarity (0-1, default 0.25); short keyword queries score low, so the default keeps the marginal band.'),
      },
      scopedArgs: ['topK', 'minScore'],
      operations: {
        rules: { line: 'analysis/gather rules and IME log patterns: why an enrollment failed, how to fix it; error codes, and rule ids in short queries, match literally.' },
        ...(ctx.docs ? { docs: { line: 'the published customer documentation: how the product works (setup, features, roles, settings, security); quote the result url.' } } : {}),
        error_code: { line: 'explain one Windows / MSI / Intune error code (hex, decimal, symbol or IME enforcement state).' },
      },
    },
    {
      name: 'get_resource',
      title: 'Get Resource',
      summary:
        'A static catalog for hosts that cannot read MCP resources: event_types (valid eventType values), ' +
        'device_properties (deviceProperties filter keys), ops_event_types, diag_zip_layout, rule_authoring_guide ' +
        '(read first when writing a rule), rule_schemas, rule_guardrails. The rule trio is tens of KB: pass section ' +
        'to read one top-level key.',
      operations: { [SOLE_OPERATION]: { line: '' } },
    },
    {
      name: 'test_rule',
      title: 'Test Rule',
      summary: 'Check and dry-run a draft gather or analyze rule; nothing is deployed or stored.',
      discriminator: { name: 'mode' },
      args: {
        rule: z.record(z.string(), z.unknown())
          .describe('The draft rule JSON object (validate: gather or analyze, detected automatically; session: an analyze rule).'),
      },
      operations: {
        validate: { line: 'local check: JSON schema, guardrail pre-flight for gather targets, semantic lint. Fix every error before a dry-run.' },
        session: {
          line: 'dry-run a draft analyze rule against one real session: verdict, per-condition evidence, confidence, rendered text.',
          notes:
            'matchingEventCount is how many session events have the condition\'s eventType at all — check it first when a ' +
            'condition misses. Use a recent session (older ones predate new gather rules) and test both directions: a ' +
            'session where the rule should fire and one where it should stay silent.',
        },
        log_pattern: { line: 'test a logparser regex against pasted log lines with the agent\'s .NET semantics (case-sensitive).' },
      },
    },
    {
      name: 'query_logs',
      title: 'Logs',
      summary: ga ? 'Audit, operations and telemetry logs.' : 'The audit trail of administrative actions.',
      discriminator: { name: 'source' },
      args: {
        tenantId,
        ...windowWireArgs({
          days: ga
            ? 'window: days before to or now (default 30 days, telemetry 1 hour; ops at most 90).'
            : 'window: days before to or now (default 30).',
          to: 'window end (default now).',
        }),
        pageSize,
        continuation,
      },
      scopedArgs: ['tenantId', 'pageSize', 'continuation', 'eventType', 'severity'],
      operations: {
        audit: { line: 'administrative actions (config changes, device blocks, user management, report submissions); filters are exact matches.' },
        ops: {
          line: 'operational events (consent, maintenance runs, security blocks, agent timeouts, storage health); filter first by eventType, severity, category and window.',
          notes: 'eventType is an exact, case-sensitive match: get_resource(name="ops_event_types") lists them; an unknown type is an empty result, not an error.',
        },
        telemetry: {
          line: 'KQL against a telemetry store (store=backend|web|mcp); summarize and take instead of retrying a timeout.',
        },
      },
    },
    {
      name: 'get_tenants',
      title: 'Tenants',
      summary: delegated
        ? 'The tenants you can query: your managed tenants plus your home tenant (isHome). Resolve a name to its tenantId here.'
        : 'Onboarded tenants and their configuration.',
      discriminator: { name: 'view', default: 'list' },
      args: {
        tenantId: z.string().optional().describe('list: fetch exactly this tenant. config, config_backups: required, the tenant (GUID).'),
      },
      scopedArgs: ['pageSize', 'continuation'],
      operations: {
        list: {
          line: 'identity, plan, region and lifecycle per tenant; query= resolves a name to its tenantId in one call.',
          notes: 'Secrets are stripped server-side. With query or tenantId the tool pages internally and returns every match without a continuation.',
        },
        config: { line: 'one tenant\'s full configuration; secrets read "***REDACTED***".' },
        config_schema: { line: 'every configuration field\'s name, JSON type, nullability and writability; read it once before manage_tenant_config.' },
        config_backups: { line: 'a tenant\'s pre-write configuration snapshots, newest first (the last 10, at most 90 days; masked diffs; backupId for a revert).' },
      },
    },
    {
      name: 'get_platform',
      title: 'Platform',
      summary: 'Platform operations and support queues.',
      discriminator: { name: 'view' },
      args: {
        tenantId: z.string().optional().describe(tenantIdDescription(ga, delegated)),
        ...windowWireArgs({
          days: 'window on the last update, days before to or now.',
          to: 'window end (default now).',
        }),
      },
      scopedArgs: ['tenantId', 'days', 'from', 'to', 'pageSize', 'continuation'],
      operations: {
        deployment: {
          line: 'live vs CI-verified deploy state of backend, web, MCP and agent, with drift.',
          notes:
            'drift="drifted": the running instance changed after a verified deploy (rollback, stale revision, failed ' +
            'restart); "unknown" carries a note naming the missing half. Commits are 7-character SHAs: compare them ' +
            'with git merge-base --is-ancestor.',
        },
        maintenance: {
          line: 'the maintenance task catalog: cadence, next due, last run and failures per task; the active run.',
          notes:
            'periodHours 2 = every run of the 2-hour timer, 24 = daily at anchorHourUtc, null = on request only. Only ' +
            'succeeded settles a period; partial = some elements failed (the summary names them). A task row shows its ' +
            'latest run; the record of one run is its MaintenanceCompleted ops event.',
        },
        blocked_devices: { line: 'devices currently blocked from enrolling (platform-wide list).' },
        session_reports: { line: 'session reports submitted by tenant admins (comment, screenshots, logs).' },
        report_download: {
          line: 'a ~10-minute download URL for one session-report blob (blobName from session_reports); needs a client that can download and unzip.',
          notes:
            'Download without an auth header and unzip locally. Read report-metadata.json first, then session.csv, ' +
            'events.csv, ruleresults.csv and timeline.txt (what the reporter saw), screenshots and attached logs; unzip ' +
            'nested ZIPs too. A preserved diagnostics copy has the layout of get_resource(name="diag_zip_layout").',
        },
        annotations: {
          line: 'human session annotations across tenants (verdict, note, fired rule ids): the rule-quality stream.',
          notes:
            'Rule quality: filter by verdict and ruleId for confirmed vs. false-positive rates; lane=globaladmin is the ' +
            `platform team's own labels. ${FILLED_PAGE_NOTE}`,
        },
        rule_submissions: {
          line: 'community rule submissions with effective status; with submissionId one submission in full (frozen rule, findings, fire stats, repo file).',
          notes:
            'Publishing an approved rule: commit repoFile under rules/, push, then manage_rules(action="reseed"); the ' +
            'status turns "published" once the id is in the global catalog.',
        },
      },
    },
    {
      name: 'query_table',
      title: 'Query Table',
      summary:
        'Query any Azure Table Storage table with OData filters; omit tableName to list the tables (a guessed name is a ' +
        'NotFound, not an empty result). Rows can be 1 KB+ each: pass a lean fields= keep-list for counting.',
      operations: { [SOLE_OPERATION]: { line: '' } },
    },
    {
      name: 'manage_tenant_config',
      title: 'Manage Tenant Configuration',
      summary:
        'Change a tenant\'s configuration: the backend snapshots the row first (fail-closed), writes, re-reads and ' +
        'rolls back on any drift. Read get_tenants(view="config_schema") once before a patch. "***REDACTED***" is ' +
        'refused, except inside notificationChannelsJson, where it keeps the stored value.',
      discriminator: { name: 'action' },
      args: {
        tenantId: TenantGuidSchema.describe('The tenant (GUID) whose configuration to change.'),
        reason: z.string().min(1).describe('Required: why. Stored with the backup snapshot and the audit entry.'),
      },
      operations: {
        update: {
          line:
            'set ONLY the given fields (omitted ones stay; JSON null clears a nullable field). Not writable: identity, ' +
            'plan and trial, system-owned and stamped fields. The answer carries the backupId of the snapshot.',
        },
        revert: {
          line:
            'restore a named snapshot (backupId required: a revert snapshots the current state first, so a repeated ' +
            '"latest" revert would undo itself). Protected fields keep their current values unless includeProtectedFields=true.',
        },
      },
    },
    {
      name: 'manage_rules',
      title: 'Manage Rules',
      summary: 'Decide community rule submissions and publish the rule catalog.',
      discriminator: { name: 'action' },
      operations: {
        review: {
          line:
            'approve (publishedRuleId = the reserved id, usually suggestedPublishedRuleId) or decline (reviewComment ' +
            'required; the submitter sees it). pending → approved | declined; approved → declined until published. ' +
            'Approving does not publish: commit the repo file, push, then reseed.',
        },
        delete_submission: { line: 'hard-delete a test or demo submission, or one a tenant asked to remove; a published rule stays.' },
        reseed: {
          line:
            'pull one catalog kind from the public repository\'s main branch into the global rule partition (makes a ' +
            'pushed rule live; also sunsets rules the repository dropped, so run it only after the push landed).',
        },
      },
    },
    {
      name: 'manage_session',
      title: 'Manage Session',
      summary: 'Write to one enrollment session.',
      discriminator: { name: 'action' },
      scopedArgs: ['tenantId'],
      args: {
        sessionId: SessionIdSchema.describe('The session to annotate or to copy.'),
        note: z.string().max(4096).nullable().optional()
          .describe('annotate: free-text note, or null. copy: operator note of the copy (the receiving tenant sees it).'),
      },
      operations: {
        annotate: {
          line:
            'set the platform team\'s annotation (globaladmin lane, invisible to tenants): verdict and/or note; an ' +
            'omitted one stays, null clears it, both cleared delete it. The backend stamps the author and snapshots ' +
            'the fired rule ids.',
        },
        copy: {
          line:
            'copy one finished session into a tenant under a new session id, for demos. Without planToken a dry run ' +
            'reports identities found (replacements), unresolved values, leaks, blockers, freeStrings (read them for ' +
            'names) and time changes; a clean plan carries planToken. The SAME arguments plus planToken write the copy ' +
            '(a changed body answers 409, the same token again alreadyCopied). Across tenants identities are always ' +
            'replaced, within one only with scrub=true. Check targetDomain: it names the receiving tenant.',
        },
      },
    },
    {
      name: 'run_maintenance',
      title: 'Run Maintenance',
      summary:
        'Queue a maintenance run of the named tasks (catalog order) or of every task (all=true; includes on-request ' +
        'repairs and full scans). Answers at once with the runId; the run takes seconds to minutes. date (yyyy-MM-dd, at ' +
        'most yesterday UTC) points the date-taking tasks at that day. Outcome: query_logs(source="ops", ' +
        'eventType="MaintenanceCompleted"), the event whose details.runId is this run; progress: ' +
        'get_platform(view="maintenance"). 409: another run holds the lease. The 2-hour timer runs what is due by ' +
        'itself; run a task when it failed, runs on request only, or a day needs redoing.',
      operations: { [SOLE_OPERATION]: { line: '' } },
    },
  ];
}

function metricsSpec(ctx: CatalogContext, tenantId: z.ZodType, continuation: z.ZodType): ToolSpec {
  const { ga, delegated } = ctx;
  return {
    name: 'get_metrics',
    title: 'Metrics',
    summary: 'Aggregated enrollment and platform metrics over a trailing window (days or from).',
    discriminator: { name: 'metric' },
    args: {
      tenantId,
      ...windowWireArgs({
        days: 'window: days before to or now (default 30, fleet 7; maximum per metric). Not for time (always 30 days), ' +
          `peers, software${delegated ? '' : ', ime_versions'}${ga ? ', ime_patterns' : ''}.`,
        to: 'window end; only metric=rules takes a past one, the others end now.',
      }),
      view: z.enum(METRIC_VIEWS)
        .optional().describe('mcp_usage, tenant_activity: which view (default summary).'),
      pageSize: z.coerce.number().int().min(1).max(500).optional()
        .describe('Rows per page: fleet sessions (default 25, max 200), software (100, max 500), geography (120, max 150)' +
          `${ga ? ', ranking (50, max 300)' : ''}.`),
      continuation,
      maxSessions: z.coerce.number().int().min(1).max(2000).optional()
        .describe('Newest N sessions in the window to analyze (default 100 for agent_performance, 500 for agent_efficiency).'),
    },
    scopedArgs: ['tenantId', 'continuation'],
    operations: {
      enrollments: {
        line: 'session volumes, success rate, durations, hardware, active users.',
        notes:
          'sessions, tenants, performance, hardware, deploymentTypes and appScripts count the sessions started in the ' +
          'window (window.start to window.end): tenants.total = the tenants with such sessions, sessions.today = since ' +
          '00:00 UTC; a 7- or 30-day figure that would reach past a shorter window is left out (omitted names it). ' +
          'The status counts add up to total (other = no known status). successRate = succeeded / (succeeded + failed) in ' +
          'percent: Incomplete and the open states are not in it. ' +
          'performance covers every session with a duration (sampleCount), whatever its outcome; an open one counts ' +
          `until now, at most 7 days${ga || delegated ? ': longer than the durations of get_metrics(metric="fleet"), which cover the succeeded ones' : ''}. ` +
          'Tenant scope adds sessions.totalAllTime (since signup, unaffected by days). users counts sign-ins to the ' +
          'portal and the MCP, not the people who enrolled devices, whatever the window: total = accounts on record, ' +
          'dailyLogins since 00:00 UTC, active7Days and active30Days the last 7 and 30 days. platformStats is ' +
          'cumulative since release. Hardware lists rank by sessions; deviceCount = the distinct devices behind them. ' +
          'fromCache=true: the figures were taken at computedAt.',
      },
      outcomes: {
        line: 'status counts and failure rate per tenant.',
        notes:
          'Rows run from the most failed sessions (then the most sessions); tenants with as many failed sessions share ' +
          'a rank; a status count missing from a row is 0. totals sums the rows; its failureRate is taken from those sums. ' +
          'failureRate = failed / (succeeded + failed) in percent: Incomplete and the open states (InProgress, ' +
          'Pending, Stalled, AwaitingUser) are not in it. The window is rolling: sessions started in the last ' +
          'windowDays x 24 h. Tenant names: get_tenants(view="list").',
      },
      apps: {
        line: 'failing and slowest app installs, Delivery Optimization peer/cache share.',
        notes:
          'Counts the installs that started in window. ' +
          'Durations measure the FINAL install attempt (evaluation passes and time queued behind other apps are not ' +
          'counted; rows before 2026-08 span first observation to last terminal state). source is "ime" for Intune apps, ' +
          '"realmjoin" for RealmJoin packages. peerOffloadPercent = bandwidth served by peers or Connected Cache instead of the CDN.',
      },
      time: {
        line: 'where enrollment time went in the last 30 days: median/p75/p90, total and per segment, by class; top time-consuming apps.',
        notes:
          'Rows are tables: total is the enrollment duration and segments maps segmentKey, both with the values of ' +
          'segmentColumns; a topBlockingApps row follows ' +
          'appColumns, and appIds gives each app label its id. Rolling 30 days; date = the UTC day the sessions ' +
          'started; enrollment classes are never mixed. Figures ' +
          'cover clean sessions only: flaggedExcludedCount sessions had untrustworthy segment durations (clock skew, ' +
          'partial observation, incomplete WhiteGlove anchors, a previous enrollment\'s residue). A segment\'s ' +
          'figures count 0 for a session without it, so the segments\' medians do not add up to the median of total: ' +
          'never sum them. A row without total has none stored. topBlockingApps: apps with 5+ clean sessions in the row, longest ' +
          'median first, at most 20; the what-if savings are upper bounds ("up to").',
      },
      devices: {
        line: 'first-time-right rollup and repeat devices; serialNumber = one device\'s attempt history.',
        notes:
          'A journey is the attempts until the first success; a gap over 30 days starts a new one. Open journeys (not ' +
          'enrolled yet, WhiteGlove awaiting its user) never count toward first-time-right. Daily counts are additive: a ' +
          'window rate is the ratio of sums. A journey counts on the UTC day its successful enrollment started; ' +
          'window.start and window.through are such days, both included. ' +
          'history=null: no recorded history (unknown device, placeholder serial).',
      },
      geography: {
        line: 'enrollments per location: success, duration, API latency, outliers; find_sessions(by="location") drills in.',
        notes:
          'Counts the sessions started in window, which only the first page states. ' +
          'globalAverages is the typical location, not the average enrollment: its duration figures ' +
          '(stdDevDurationMinutes = the spread between locations) are taken over the per-location averages of ' +
          'locations with 3+ sessions, avgMinutesPerApp and avgThroughputBytesPerSec over every location with a value, ' +
          'each location counting once, so they shift with groupBy. durationVsGlobalPct, throughputVsGlobalPct and the ' +
          'outliers (3+ sessions, more than 2 stdDev off) compare a location with that typical location; appLoadScore ' +
          '100 = the median location\'s minutesPerApp. Fleet-wide enrollment durations: metric="enrollments" or "time". ' +
          'medianApiLatencyMs is the robust distance measure (apiLatencyVsGlobalPct compares it with the median over ' +
          'all sessions); avgApiLatencyMs is request-weighted and one corrupt session can inflate it; ' +
          'avgDoPercentPeerCaching weighs bytes. Cloud PCs come apart in cloudPcLocations (location = Azure region; ' +
          'first page only); locations, globalAverages and outliers are physical devices only. successRate = succeeded / ' +
          '(succeeded + failed) in percent: open and Incomplete sessions are not in it. A row leaves out each figure it ' +
          'has no data for instead of showing 0: successRate without a finished session, durations, apps, throughput, ' +
          'API latency or peer caching without a measurement, and the comparisons with globalAverages along with them.',
      },
      rules: {
        line: 'rule fire counts and hit rates per rule; tenant scope adds frequency regressions.',
        notes:
          'rules are the rules that fired, most fires first; rules with the same fireCount share a rank. silentRules ' +
          'were evaluated but never fired (fireCount, hitRate and avgConfidenceScore 0), most evaluations first; ' +
          'silentRulesEvaluated states their evaluationCount and sessionsEvaluated once when all share them. ' +
          'topRuleByFireCount is absent unless one rule has the most fires alone. hitRate and overallHitRate are ' +
          'percent: fireCount per evaluationCount. A rule counts on the UTC day its analysis ran (enrollment end), ' +
          'not the day the session started; period.start and period.end are such days, both included. ' +
          'regressions: analyze rules whose 7-day hit rate rose at least 2x over their 28-day baseline ' +
          '(disjoint Wilson intervals) — correlation, never cause. includeTrends=true adds per rule the days it was ' +
          'evaluated: keep the window short.',
      },
      vulnerabilities: {
        line: 'CVE exposure: affected sessions, KEV, priority, top CVEs and most exposed products.',
        notes:
          'priority: "act" = in CISA KEV, "attend" = EPSS >= 0.1 or CVSS >= 9.0, "track" = the rest; rank remediation by ' +
          'priority, then EPSS, not by CVSS alone. The index keeps per product and device every KEV CVE and the five ' +
          'most urgent others. Affected counts are sessions: a device enrolled twice counts twice. window is when a ' +
          'CVE was found on a session (about its enrollment), not when the CVE was published. topCves = the topN ' +
          'CVEs with the most affected sessions, then up to 25 KEV CVEs from below that cut; topSoftware = the first ' +
          'min(topN, 20) products, then up to 10 with a KEV CVE from below. kevAddition=true marks these additions in both ' +
          'lists: they are not the next ranks. ' +
          'truncated: counts are a lower bound. Empty = no findings (scanning may be off), not "not affected".',
      },
      software: {
        line: ga
          ? 'installed software per tenant (normalized, CPE-mapped); scope="unmatched": software without a CPE mapping, cross-tenant.'
          : 'installed software on the enrolled devices, deduplicated.',
      },
      peers: {
        line: `${delegated ? 'this' : 'your'} organization against others: enrollment duration, success and first-time-right rates per group.`,
        notes:
          'betterThanPct = share of organizations it beats (lower is better for durations, higher for rates). Groups ' +
          'never mix join types; Cloud PCs apart; virtual machines in no group. Each figure combines at least 10 other ' +
          'organizations; smallGroup = the typical value can still shift. notCompared says why a group has no ' +
          'comparison; viewOnly figures include virtual machines and count for no one else. Recomputed daily.',
      },
      ...(delegated ? {} : {
        ime_versions: { line: 'every IME agent version seen, first and last seen (platform-wide archive, no tenantId).' },
      }),
      ...(ga || delegated ? {
        fleet: {
          line: delegated
            ? 'enrollment stats plus the newest sessions across ALL your managed tenants (the one call without tenantId).'
            : 'enrollment stats plus the newest sessions across every tenant.',
          notes:
            'stats and window come with the first page only. activeCount = InProgress; it and the other status counts add up ' +
            'to totalLastNDays. The average and median duration cover the succeeded sessions; ' +
            'get_metrics(metric="enrollments") counts every session with a duration and reads longer.',
        },
      } : {}),
      ...(ga ? {
        agent_performance: {
          line: 'agent CPU, memory, network, spool and crash rates over the newest maxSessions sessions.',
          notes:
            'cpu, memory, network, spool and the top lists are over sessionsAnalyzed: the scanned sessions with ' +
            'performance snapshots; network.avgLatencyMs over ' +
            'network.latencySessions of them. crashRate counts the agent starts of every scanned session, ' +
            'deliveryLatency samples the newest 20. totalBytesDown is the agent\'s own traffic to the backend, not app ' +
            'downloads. truncated=true (sessionsScanned = sessionLimit): only the newest sessions of window were read, ' +
            'so the figures begin after window.start.',
        },
        agent_efficiency: {
          line: 'agent resource percentiles per agent version (server-side) and top offender sessions.',
          notes:
            'overall = every agent version together; it is left out when byVersion has a single row, which it would ' +
            'repeat. sessionsScanned = sessionLimit: only the newest sessions of window were read, so the figures begin ' +
            'after window.start. topOffenders are sessions.',
        },
        verdicts: {
          line: 'which verdict path decided sessions and whether one looks wrong (re-enrollment rate, overrides, trend).',
          notes:
            'reEnrolled7d = the same device registered another terminal session within 7 days (reEnrollRatePct null below ' +
            '20 eligible). Overrides count against the PRIOR path. A Succeeded path with a Failed-level re-enrollment rate ' +
            'reconciles too boldly; a rising sweep:* or maxlife:* share is an agent-liveness signal. lift and ' +
            'reEnrollRatePct null = withheld. Rows come from the 4-hourly maintenance sweep (computedAt).',
        },
        ime_patterns: {
          line: 'IME log-pattern drift per IME version and the open drift alerts.',
          notes:
            'An alert is a pattern expected on the baseline (the version with the most sessions, at least ' +
            'minBaselineSessions; hit rate there at least expectedHitRate) that matched in none of at least ' +
            'minCandidateSessions sessions on another version — Microsoft probably changed the log wording. ' +
            'It stays open only while that version\'s cell has no hit; its baselineVersion and baselineRate are today\'s, ' +
            'not those of flaggedAt. Figures are cumulative since the agent began sending pattern counts, without a ' +
            'window. versions[].sessions = sessions that sent pattern counts on that version (the most any pattern saw); ' +
            'fleetSessions = every session seen on it. Versions without pattern counts are missing here: ' +
            'get_metrics(metric="ime_versions") lists them all. With imeAgentVersion each pattern row carries rate, ' +
            'sessionsWithHit and hits on that version beside baselineRate, the largest drop first; sessions stands in a ' +
            'row only when fewer sessions counted that pattern. enabled=false marks a retired pattern. ' +
            'Next for an alert: find_sessions with imeAgentVersion, ' +
            'get_session(view="diagnostics"), validate the pattern against the real IME log, fix rules/ime-log-patterns.',
        },
        growth: { line: 'signups per day and whether they started enrolling; segments and plans.' },
        tenant_activity: {
          line: 'usage and lifecycle stage per customer tenant (view summary | ranking | lifecycle, stage).',
          notes:
            'enrollments = sessions started in the window in any status, counted per full UTC day (window.start through ' +
            'window.through, today not included). The ranking (and mostActive, its head) holds only the tenants with ' +
            'enrollments in the window, total their number; it orders by enrollments, then lifetimeEnrollments, then ' +
            'tenantId, and tenants with as many enrollments share a rank. tenantsWithEnrollments counts the same ' +
            'tenants. Every tenant has the first stage that applies: neverEnrolled = no enrollment on record; dormant ' +
            '= no day with sessions in the last 30 UTC days, today included, whatever the window; new = its first day ' +
            'with sessions lies in the window (decided for signups of the last 180 days); declining = at least 5 ' +
            'enrollments in the previous window and at most half as many in this one; active = enrollments in the ' +
            'window; quiet = sessions in the last 30 days but none in the window.',
        },
        mcp_usage: { line: `MCP calls and quota (view ${MCP_USAGE_VIEWS.join(' | ')}; organization needs tenantId, account userId).` },
      } : {}),
    },
  };
}

/** Register the caller's catalog; returns what was registered (tests and the catalog audit read it). */
export function registerCatalog(server: McpServer, ctx: CatalogContext): RegisteredOperationTool[] {
  const reg = collectOperations(ctx);
  const registered: RegisteredOperationTool[] = [];
  const specs = catalogSpecs(ctx);
  const specNames = new Set(specs.map((s) => s.name));
  for (const tool of reg.toolNames()) {
    if (!specNames.has(tool)) throw new Error(`Operations registered for ${tool}, which has no tool spec`);
  }
  for (const spec of specs) {
    const r = registerOperationTool(server, spec, reg);
    if (r) registered.push(r);
  }
  return registered;
}

/** What only a real Global Admin may run: whole tools, and operations of tools a Global Reader also sees. */
export interface StrictGaSurface {
  tools: ReadonlySet<string>;
  operations: ReadonlyMap<string, { discriminator: string; keys: ReadonlySet<string> }>;
}

let strictSurface: StrictGaSurface | undefined;

/**
 * Derived, never listed by hand: the Global Admin catalog minus the Global Reader catalog. The
 * probe in ga-tool-probe.ts reports a non-admin caller who names anything in it.
 */
export function strictGaSurface(): StrictGaSurface {
  if (strictSurface) return strictSurface;
  const admin: CatalogContext = { ga: true, strictGa: true, delegated: false, ruleDryRun: true };
  const full = collectOperations(admin);
  const reader = collectOperations({ ...admin, strictGa: false });
  const discriminators = new Map(catalogSpecs(admin).map((s) => [s.name, s.discriminator?.name]));
  const tools = new Set<string>();
  const operations = new Map<string, { discriminator: string; keys: ReadonlySet<string> }>();
  for (const tool of full.toolNames()) {
    const readerOps = reader.operations(tool);
    if (readerOps.size === 0) {
      tools.add(tool);
      continue;
    }
    const extra = [...full.operations(tool).keys()].filter((k) => !readerOps.has(k));
    const discriminator = discriminators.get(tool);
    if (extra.length > 0 && discriminator) operations.set(tool, { discriminator, keys: new Set(extra) });
  }
  strictSurface = { tools, operations };
  return strictSurface;
}
