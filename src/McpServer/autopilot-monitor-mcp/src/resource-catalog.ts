/**
 * Source-of-truth for the static resource catalogs (event types, device
 * properties, diagnostics ZIP layout). Consumed by both `resources.ts`
 * (MCP-protocol resources) and the `get_resource` tool (workaround for
 * stateless-HTTP MCP clients whose resource discovery is broken).
 */
import { extractItems } from './client.js';
import { InvalidArgumentsError } from './tools/shared.js';
import { DIAG_ZIP_MAP } from './diag-zip-map.js';
import { EVENT_TYPE_DESCRIPTIONS } from './event-type-descriptions.js';
import { RULE_AUTHORING_GUIDE } from './rule-authoring-guide.js';
import { GATHER_RULE_SCHEMA, ANALYZE_RULE_SCHEMA, RULE_GUARDRAILS } from './rule-authoring.generated.js';
import {
  OPS_EVENT_CATEGORIES,
  OPS_EVENT_SEVERITIES,
  OPS_EVENT_TYPES,
} from './generated/wire-vocabularies.generated.js';

// Single source of truth for the model-facing event-type catalog. MUST stay in
// sync with C# `Constants.EventTypes` (Shared) — enforced by the vitest drift test
// in __tests__/event-types-drift.test.ts, which reads Constants.cs and asserts
// (all catalog values ∪ INTERNAL_EVENT_TYPES) === the C# const values. When the
// agent adds a new event type to Constants.EventTypes, add it to a group here too.
// Gather-rule output types ("gather_dsregcmd_status", ...) are rule data, not code-emitted
// types, and stay OUT of the catalog on purpose — see withEventTypeNote below.
export const EVENT_TYPES_CATALOG = {
  phase_events: [
    'phase_transition',
    'esp_phase_changed',
    'esp_provisioning_status',
    'esp_ui_state',
    'esp_provisioning_raw',
    'esp_failure',
    'esp_failure_advisory',
    'esp_failure_settle_started',
    'esp_failure_settle_recovered',
    'esp_failure_retry_detected',
    'esp_failure_recovered',
    'esp_failure_advisory_resolved',
    'esp_exiting',
    'mdm_policy_reboot_required',
    'esp_config_detected',
    'completion_check',
    'completion_waiting',
    'completion_wait_expired',
    'oobe_update_phase_shadow',
    'enrollment_complete',
    'enrollment_failed',
    'desktop_arrived',
    'desktop_detector_started',
    'desktop_detector_first_poll',
    'desktop_detector_no_candidate',
    // DesktopArrivalDetector owner-resolution trace: which explorer.exe owner was seen on
    // the way to desktop_arrived — a real user, or an excluded system/placeholder identity.
    'desktop_real_user_detected',
    'desktop_excluded_user',
    'oobe_state_completed',
  ],
  whiteglove_events: [
    'whiteglove_complete',
    'whiteglove_started',
    'whiteglove_resumed',
    'whiteglove_part1_complete',
    'whiteglove_classification',
  ],
  hello_events: [
    'hello_policy_detected',
    'hello_policy_detection_mismatch',
    'hello_wait_timeout',
    'hello_completion_timeout',
    'hello_wizard_started',
    'hello_processing_started',
    'hello_processing_stopped',
    'hello_provisioning_completed',
    'hello_provisioning_failed',
    'hello_provisioning_blocked',
    'hello_pin_status',
    'hello_skipped',
    'waiting_for_hello',
  ],
  app_events: [
    'app_install_started',
    'app_install_completed',
    'app_install_failed',
    'app_download_started',
    'app_install_skipped',
    'app_post_install_detection',
    'app_install_starved',
    'esp_apps_failure_correlation',
    'esp_appx_failure_analysis',
    'download_progress',
    'download_progress_throttled',
    'do_telemetry',
    'app_tracking_summary',
    'office_install_started',
    'office_install_progress',
    'office_install_completed',
    'office_install_failed',
    'office_preinstalled_detected',
  ],
  script_events: ['script_started', 'script_completed', 'script_failed', 'script_output_reconciliation', 'script_timeout_suspected', 'script_recurrence_summary', 'historic_ime_replay_detected'],
  network_events: [
    'network_state_change',
    'network_connectivity_check',
    'network_adapters',
    'network_interface_info',
    'dns_configuration',
    'proxy_configuration',
    'wifi_signal_info',
    'network_bandwidth_estimate',
  ],
  device_info_events: [
    'os_info',
    'boot_time',
    'hardware_spec',
    'tpm_status',
    'secureboot_status',
    'bitlocker_status',
    'autopilot_profile',
    'autopilot_profile_missing',
    'enrollment_type_detected',
    'aad_join_status',
    'cert_validation',
    'device_location',
    'outbound_ip',
    'timezone_auto_set',
    'do_group_id_auto_set',
    'ntp_time_check',
    'power_state_check',
    'power_state_change',
    'system_clock_changed',
  ],
  identity_events: [
    'aad_placeholder_user_detected',
    'aad_user_joined_observed',
    // Hybrid: 10 min after a reboot still no real-user desktop — the sign-in is overdue.
    // Measures desktop absence only; the JoinInfo placeholder is a fact in the payload, not evidence.
    'hybrid_login_pending',
    // Entra user affinity after the real-user desktop: IME acquired the signed-in user's token
    // (Info, established) vs. still none after the delay (Warning, pending, carrying the IME
    // token-failure codes observed since the desktop).
    'ime_user_token_acquired',
    'entra_user_affinity_pending',
    // User Device Registration/Admin 304/305: automatic hybrid device registration failed at
    // the join / authentication phase (Warning) — the OS-side failure record on the timeline.
    'device_registration_event',
  ],
  realmjoin_events: [
    'realmjoin_detected',
    'realmjoin_phase_changed',
    'realmjoin_resolved',
    'realmjoin_timeout',
    'realmjoin_timeout_extended',
    'realmjoin_first_deployment_incomplete',
    'realmjoin_package_started',
    'realmjoin_package_completed',
    'realmjoin_autoupdate_detected',
  ],
  deployment_events: [
    'modern_deployment_log',
    'modern_deployment_warning',
    'modern_deployment_error',
    'configmgr_client_detected',
  ],
  windows_update_events: [
    'windows_update_succeeded',
    'windows_update_failed',
    'windows_update_started',
    'windows_update_servicing',
    'windows_update_activity_summary',
    'oobe_update_page',
    'oobe_update_state',
    'windows_update_reboot_pending',
    'windows_update_history',
    'os_build_changed',
    'windows_update_channel_census',
  ],
  lifecycle_events: [
    'agent_started',
    'agent_shutting_down',
    'agent_shutdown',
    'agent_version_check',
    'ime_agent_version',
    'ime_token_failure',
    'registry_app_state',
    'registry_app_baseline',
    'app_state_reconciliation',
    'ime_user_session_completed',
    'ime_session_change',
    'ime_process_exited',
    'system_reboot_detected',
    'system_sleep_episode',
    'prior_run_died_with_state',
    'previous_crash_detected',
    'agent_emergency_break',
    'performance_collector_stopped',
    'agent_metrics_collector_stopped',
    'keep_awake_engaged',
    'keep_awake_released',
    'agent_unrestricted_mode_changed',
    'remote_config_fetch_failed',
    'endpoint_fallback',
    'agent_trace',
  ],
  health_events: [
    'stall_probe_check',
    'stall_probe_result',
    'session_stalled',
    'spool_pressure_detected',
    'collector_degraded',
    'state_quarantine_recovered',
    'telemetry_upload_poisoned',
    'telemetry_upload_blocked',
    'session_parked_without_deadline',
    'disk_space_low',
    'esp_policy_provider_stalled',
    'agent_late_start',
    'ime_tracker_degraded',
  ],
  metrics_events: ['performance_snapshot', 'agent_metrics_snapshot', 'ingress_backpressure', 'ime_pattern_hits'],
  security_events: [
    'integrity_bypass_analysis',
    'local_admin_analysis',
    'autologon_analysis',
    'oobe_console_spawned',
    'console_prefetch_detected',
    'console_script_activity',
    'security_warning',
    'security_audit',
    'provisioning_package_scan',
  ],
  vulnerability_events: ['software_inventory_analysis', 'vulnerability_report'],
  diagnostics_events: ['diagnostics_collecting', 'diagnostics_uploaded', 'diagnostics_upload_failed'],
  server_action_events: [
    'server_action_received',
    'server_action_executed',
    'server_action_failed',
    'admin_marked_session',
  ],
  gather_events: ['gather_result', 'gather_rules_collection_started', 'gather_rules_collection_completed'],
  termination_events: ['enrollment_summary_shown', 'reboot_triggered', 'session_timeout', 'device_blocked'],
  classification_events: ['enrollment_type_mismatch', 'decision_process_completion'],
  other: ['esp_resumed', 'esp_provisioning_settle_started'],
} as const;

/**
 * Event types that exist on the wire but are intentionally NOT advertised in the
 * public catalog (TEMP / internal). They ARE searchable (kept in ALL_EVENT_TYPES)
 * so historical recall works, but the model shouldn't treat them as a normal type.
 */
export const INTERNAL_EVENT_TYPES = ['shadow_discrepancy'] as const;

/**
 * Flat list of every known event type (public catalog + internal). Used by the
 * search tools for keyword→event-type candidate matching, where complete recall
 * matters more than hiding TEMP types.
 */
export const ALL_EVENT_TYPES: readonly string[] = [
  ...Object.values(EVENT_TYPES_CATALOG).flat(),
  ...INTERNAL_EVENT_TYPES,
];

type EventTypeSearchDoc = { id: string; text: string; alternates?: readonly string[]; metadata: { eventType: string; group: string } };

/**
 * Event-type catalog as search documents for semantic candidate selection. Indexed
 * into a SearchProvider at startup so a query ("app stuck downloading") can map to the
 * closest event types ("download_progress", "do_telemetry") even without lexical overlap.
 * Text is the de-snaked type plus its group, which embeds far better than snake_case; the
 * alternate adds the type's sentence (EVENT_TYPE_DESCRIPTIONS) as a second vector. The
 * search takes the better of the two, and only the name vector confirms a type the
 * question names (selectEventTypeCandidates). Keep the sentence out of `text`: appended
 * to the name, it diluted the near-literal match of a short question ("download failed")
 * with its type.
 */
export function buildEventTypeSearchDocs(): EventTypeSearchDoc[] {
  const docs: EventTypeSearchDoc[] = [];
  const deSnake = (s: string) => s.replace(/_/g, ' ');
  const doc = (t: string, text: string, group: string): EventTypeSearchDoc => {
    const sentence = EVENT_TYPE_DESCRIPTIONS[t];
    return { id: t, text, ...(sentence ? { alternates: [`${text}: ${sentence}`] } : {}), metadata: { eventType: t, group } };
  };
  for (const [group, types] of Object.entries(EVENT_TYPES_CATALOG)) {
    const groupWords = deSnake(group).replace(/ events$/, '');
    for (const t of types) docs.push(doc(t, `${deSnake(t)} (${groupWords})`, group));
  }
  for (const t of INTERNAL_EVENT_TYPES) docs.push(doc(t, deSnake(t), 'internal'));
  return docs;
}

/**
 * The deviceProperties keys, grouped by the event type they come from. The groups are exactly the event types the
 * backend's device snapshot keeps (a test compares the two lists): a key of any other type can never match. A name is
 * listed only when devices really store it, checked against __tests__/fixtures/device-snapshot-properties.json. Of the
 * Autopilot profile only what is listed here is stored on its own; the rest sits inside PolicyJsonCache and
 * diagnosticsRegistry, where the filter does not look.
 */
export const DEVICE_PROPERTIES_CATALOG = {
  _usage: {
    note: 'Use these keys in the deviceProperties parameter of find_sessions(by="filters").',
    booleanFormat: 'Use "True" or "False" (case-insensitive)',
    numericOperators: 'Prefix value with >=, <=, >, or < for range filters (e.g. ">=8")',
    arraySearch: 'For array properties, value is matched as substring in any array element',
  },
  tpm_status: {
    'tpm_status.specVersion': { type: 'string', description: 'TPM specification version (e.g. "2.0", "1.2")' },
    'tpm_status.manufacturerName': { type: 'string', description: 'TPM manufacturer (e.g. "NTC", "STM", "IFX", "INTC"; "MSFT" = virtual TPM)' },
    'tpm_status.manufacturerVersion': { type: 'string', description: 'TPM firmware version' },
    'tpm_status.isActivated': { type: 'boolean', description: 'TPM activation status' },
    'tpm_status.isEnabled': { type: 'boolean', description: 'TPM enabled status' },
    'tpm_status.isOwned': { type: 'boolean', description: 'TPM ownership status' },
  },
  secureboot_status: {
    'secureboot_status.uefiSecureBootEnabled': { type: 'boolean', description: 'Secure Boot enabled' },
    'secureboot_status.uefiCA2023Status': { type: 'string', description: 'Windows servicing rollout status of the UEFI CA 2023 certificate (registry; "Updated" = rollout verified). Lags behind actual firmware state — prefer the firmware fields below' },
    'secureboot_status.uefiFirmwareReadStatus': { type: 'string', description: 'Result of the direct UEFI variable read: ok, not_uefi (legacy BIOS), variable_not_found, privilege_denied, or error_<code>' },
    'secureboot_status.uefiDbHasWindowsUefiCa2023': { type: 'boolean', description: 'Firmware db contains "Windows UEFI CA 2023" (authoritative 2023-cert deployment state; read directly from UEFI, only present when the read succeeded)' },
    'secureboot_status.uefiDbHasWindowsProductionPca2011': { type: 'boolean', description: 'Firmware db still contains the expired "Microsoft Windows Production PCA 2011"' },
    'secureboot_status.uefiKekHasMicrosoftKek2kCa2023': { type: 'boolean', description: 'Firmware KEK contains "Microsoft Corporation KEK 2K CA 2023" (required to keep receiving db/dbx updates after the 2011 KEK expiry)' },
    'secureboot_status.uefiCa2023FirmwareConfirmed': { type: 'boolean', description: 'One-sided marker: present (true) only when the firmware db positively confirms the 2023 certificate — suppresses ANALYZE-SEC-001 via not_exists precondition. Never emitted as false' },
  },
  bitlocker_status: {
    'bitlocker_status.systemDriveProtected': { type: 'boolean', description: 'System drive (C:) BitLocker protection' },
    'bitlocker_status.volumes': { type: 'array', description: 'All BitLocker volumes — search by volume letter or protection status' },
  },
  autopilot_profile: {
    'autopilot_profile.domainJoinMethodLabel': { type: 'string', description: 'Join method (e.g. "Entra Join", "Hybrid Azure AD Join")' },
  },
  hardware_spec: {
    'hardware_spec.cpuName': { type: 'string', description: 'CPU model name (e.g. "Intel Core i7-1265U")' },
    'hardware_spec.cpuCores': { type: 'number', description: 'Number of physical CPU cores' },
    'hardware_spec.cpuLogicalProcessors': { type: 'number', description: 'Number of logical processors' },
    'hardware_spec.cpuArchitecture': { type: 'string', description: 'CPU/device architecture: "x86", "x64", "ARM", "ARM64". Use "ARM*" to match all ARM devices (ARM + ARM64), "x*" for all Intel/AMD.' },
    'hardware_spec.ramTotalGB': { type: 'number', description: 'RAM Windows can use, in GB, always a bit below the installed size: 8 GB reads 7.7 to 8, 16 GB 14.7 to 15.8, 32 GB 27.6 to 31.7. Set a minimum below the size: ">=7" for 8 GB and more, ">=14" for 16, ">=27" for 32, ">=55" for 64' },
    'hardware_spec.ramSpeed': { type: 'number', description: 'RAM speed in MHz, without the unit (e.g. "3200", ">=5600"); absent on some devices' },
    'hardware_spec.ramType': { type: 'string', description: 'RAM type: "DDR4", "DDR5", "LPDDR5"; older agents send LPDDR5 as "Type 35", so ask for both values' },
    'hardware_spec.diskCount': { type: 'number', description: 'Number of physical disks' },
    'hardware_spec.hasSSD': { type: 'boolean', description: 'Has SSD or NVMe storage (computed)' },
    'hardware_spec.disks': { type: 'array', description: 'Disk details — search for "NVMe", "SSD", disk model names' },
    'hardware_spec.systemDriveFreeGB': { type: 'number', description: 'Free space on C: in GB' },
    'hardware_spec.systemDriveTotalGB': { type: 'number', description: 'Total C: drive size in GB' },
    'hardware_spec.biosVersion': { type: 'string', description: 'BIOS/UEFI version string' },
    'hardware_spec.batteryPresent': { type: 'boolean', description: 'Device has a battery' },
    'hardware_spec.batteryHealthPercent': { type: 'number', description: 'Full charge capacity as a share of the design capacity in percent, e.g. "<=80" for a worn battery; only from agent 2.0.1522 on, which reports a new battery above 100; later agents cap it' },
    'hardware_spec.gpus': { type: 'array', description: 'GPU details — search for GPU model names' },
  },
  network_interface_info: {
    'network_interface_info.connectionType': { type: 'string', description: 'Connection type: "WiFi" or "Ethernet"' },
    'network_interface_info.linkSpeedMbps': { type: 'number', description: 'Link speed in Mbps' },
    'network_interface_info.adapterName': { type: 'string', description: 'Network adapter name' },
    'network_interface_info.macAddress': { type: 'string', description: 'MAC address of active adapter, without separators (e.g. "00155D0A1B2C")' },
  },
  aad_join_status: {
    'aad_join_status.joinType': { type: 'string', description: 'Entra join state: "Azure AD Joined" or "Not Joined"' },
    'aad_join_status.tenantId': { type: 'string', description: 'Entra ID tenant; absent while not joined' },
  },
} as const;

// ── Filter-key validation ─────────────────────────────────────────────────
//
// Without these, an invalid eventType / deviceProperties key produces the SAME
// `count: 0` as a genuine miss, so "bad filter" is indistinguishable from "no
// matches". The tools refuse a deviceProperties key of an event type the device snapshot
// does not keep, and mark an empty result for an uncatalogued eventType or property name
// with a correctable note.

/** Set form of ALL_EVENT_TYPES for O(1) membership checks. */
const EVENT_TYPE_SET = new Set<string>(ALL_EVENT_TYPES);

/**
 * True if `s` is a built-in event type (public catalog ∪ internal). Strict on purpose:
 * rule-validation relies on it for its outputEventType collision check.
 */
export function isKnownEventType(s: string): boolean {
  return EVENT_TYPE_SET.has(s);
}

/**
 * Every catalogued deviceProperties key, flattened across event-type groups
 * (excluding the `_usage` doc block). The groups are complete, the names inside one are a
 * CURATED subset: the snapshot keeps every property of its event types. Use it for hints,
 * never for hard rejection of a full key.
 */
export const ALL_DEVICE_PROPERTY_KEYS: readonly string[] = Object.entries(DEVICE_PROPERTIES_CATALOG)
  .filter(([group]) => group !== '_usage')
  .flatMap(([, props]) => Object.keys(props as Record<string, unknown>));

/** Event-type prefix of a deviceProperties key ("tpm_status.specVersion" → "tpm_status"). */
export function eventTypePrefixOf(key: string): string {
  const dot = key.indexOf('.');
  return dot === -1 ? key : key.slice(0, dot);
}

/** The event types the backend's device snapshot keeps, and with them the prefixes a deviceProperties key can have. */
export const DEVICE_PROPERTY_EVENT_TYPES: readonly string[] = [...new Set(ALL_DEVICE_PROPERTY_KEYS.map(eventTypePrefixOf))];

/** True for a list page without a row, whether or not more pages follow. */
function isEmptyPage(page: Record<string, unknown>): boolean {
  return typeof page.count === 'number' ? page.count === 0 : extractItems(page)?.length === 0;
}

/** Up to 5 catalogued event types that loosely resemble `input`, for "did you mean" hints. */
function suggestEventTypes(input: string): string[] {
  const lower = input.toLowerCase();
  const token = lower.split(/[_.]/)[0] ?? '';
  return ALL_EVENT_TYPES
    .filter((t) => t.includes(lower) || (token.length >= 3 && t.includes(token)))
    .slice(0, 5);
}

/**
 * eventType filters take ANY type and pass it on as given. Gather-rule output types
 * (`outputEventType`, e.g. "gather_dsregcmd_status", "HPiA-UpdateStatus") are rule DATA — built-in
 * and tenant-authored — so they are deliberately NOT catalogued (D-072), yet they are real events
 * on the wire, and the portal suggests free names like "CustomNetworkStatus". A gate on the catalog
 * (or on a naming prefix) locked those out. What the gate protected — a typo must not read as
 * "nothing happened" — this note keeps: when the uncatalogued type was the only filter of a first
 * call and the answer is an exhausted empty result, it says so and names the closest built-in
 * types. With other filters or on a continued sweep the emptiness proves nothing about the type,
 * and non-empty or still-continuable pages pass unchanged.
 */
export function withEventTypeNote<T extends object>(
  data: T,
  eventType: string | undefined,
  soleFilterOfFirstCall: boolean,
): T & { eventTypeNote?: string } {
  const page = data as Record<string, unknown>;
  if (!eventType || !soleFilterOfFirstCall || isKnownEventType(eventType) || page.nextLink || page.moreToScan) return data;
  if (!isEmptyPage(page)) return data;
  const suggestions = suggestEventTypes(eventType);
  const hint = suggestions.length > 0 ? ` Closest built-in types: ${suggestions.join(', ')}.` : '';
  return {
    ...data,
    eventTypeNote:
      `"${eventType}" is not a built-in event type and no event of it was found here. Gather rules emit their own ` +
      `output types (outputEventType) — check the spelling against the rule.${hint} ` +
      'Built-in types: get_resource(name="event_types").',
  };
}

/**
 * Refuses a deviceProperties key whose event type the device snapshot does not keep: a typo
 * ("tmp_status.x") or a type that is recorded but not kept there ("esp_failure.x"). Neither can ever
 * match. A name the catalog does not list passes, because its lists are a curated subset; an empty
 * answer then says so (withDevicePropertyNote).
 */
export function assertKnownDevicePropertyKeys(keys: string[]): void {
  const bad = keys.filter((k) => !DEVICE_PROPERTY_EVENT_TYPES.includes(eventTypePrefixOf(k).toLowerCase()));
  if (bad.length === 0) return;
  throw new InvalidArgumentsError(
    `Unknown deviceProperties key prefix(es): ${bad.join(', ')}. ` +
    `Each key is "eventType.propertyName", with one of these event types: ${DEVICE_PROPERTY_EVENT_TYPES.join(', ')}. ` +
    'Call get_resource(name="device_properties") for valid keys; find_sessions(by="event") finds the sessions with any other event type.',
  );
}

/** Marks an empty page of a deviceProperties search that used a name the catalog does not list, with the names it does. */
export function withDevicePropertyNote<T extends object>(
  data: T, keys: readonly string[],
): T & { devicePropertiesNote?: string } {
  const listed = new Set(ALL_DEVICE_PROPERTY_KEYS.map((key) => key.toLowerCase()));
  const unlisted = keys.filter((key) => !listed.has(key.toLowerCase()));
  if (unlisted.length === 0 || !isEmptyPage(data as Record<string, unknown>)) return data;
  const types = new Set(unlisted.map((key) => eventTypePrefixOf(key).toLowerCase()));
  const alternatives = ALL_DEVICE_PROPERTY_KEYS.filter((key) => types.has(eventTypePrefixOf(key)));
  return {
    ...data,
    devicePropertiesNote:
      `Not in the key catalog: ${unlisted.join(', ')}. The catalog is not complete, but a misspelled name matches ` +
      `nothing. Catalogued there: ${alternatives.join(', ')}.`,
  };
}

/**
 * The three ops vocabularies in one resource: what query_logs(source="ops") can filter by.
 *
 * GENERATED upstream (C# OpsEventCategory / OpsEventSeverity / OpsEventTypes → shared manifest
 * → wire-vocabularies.generated.ts), so unlike the hand-maintained catalogs above this one
 * cannot drift: a backend type that nobody re-typed here would still show up.
 */
export const OPS_EVENTS_CATALOG = {
  categories: OPS_EVENT_CATEGORIES,
  severities: OPS_EVENT_SEVERITIES,
  eventTypes: OPS_EVENT_TYPES,
} as const;

/**
 * The MCP resource catalog — single source for the get_resource `name` enum and the
 * ResourceName type (an MCP-local vocabulary, not a backend one).
 */
export const RESOURCE_NAMES = [
  'event_types',
  'ops_event_types',
  'device_properties',
  'diag_zip_layout',
  'rule_authoring_guide',
  'rule_schemas',
  'rule_guardrails',
] as const;

export type ResourceName = (typeof RESOURCE_NAMES)[number];

export function getResourceContent(name: ResourceName): unknown {
  switch (name) {
    case 'event_types':
      return EVENT_TYPES_CATALOG;
    case 'ops_event_types':
      return OPS_EVENTS_CATALOG;
    case 'device_properties':
      return DEVICE_PROPERTIES_CATALOG;
    case 'diag_zip_layout':
      return DIAG_ZIP_MAP;
    case 'rule_authoring_guide':
      return RULE_AUTHORING_GUIDE;
    case 'rule_schemas':
      return {
        gatherRuleSchema: GATHER_RULE_SCHEMA,
        analyzeRuleSchema: ANALYZE_RULE_SCHEMA,
      };
    case 'rule_guardrails':
      return RULE_GUARDRAILS;
  }
}
