/**
 * Offline evaluation of the recall hint of query_events(mode="search"): the event types a search that stopped at
 * its budget tells the caller to scan exhaustively.
 *
 * A wrong type there costs more than none: the caller scans a type that cannot hold the answer and may conclude
 * there is nothing. So the script counts, over labelled questions, the right and the wrong types the hint names,
 * for the shipped rule (entityRecallHint with the search's semantic ranking and genericWordTest over the rules and
 * docs corpora) and for the rule before it (every word in at most three type names, cut at three in word order).
 *
 * Labels: `ok` lists the types that hold what the question asks for; an empty list means no type does, and the
 * right hint names nothing. Two sets: `own`, written while the rule was designed, and `independent`, written
 * afterwards in two batches by writers who did not know the rule. The thresholds were chosen on `own`;
 * `independent` is the check.
 *
 * Usage: npx tsx scripts/eval-event-search-hint.ts [docsDir]
 * docsDir defaults to an autopilotmonitor-docs clone next to this repository.
 */

import { fileURLToPath } from 'node:url';
import { loadDocsCorpus } from '../src/docs-corpus.js';
import { loadKnowledgeDocs } from '../src/knowledge-base.js';
import { buildEventTypeSearchDocs } from '../src/resource-catalog.js';
import { scanLexical, type SearchDocument, type SearchProvider } from '../src/search-provider.js';
import { VectorSearchProvider } from '../src/vector-search-provider.js';
import {
  computeKeywordSpecificity,
  entityRecallHint,
  extractEventTypeCandidates,
  genericWordTest,
  isProblemIntentKeyword,
  resolveQueryKeywords,
  selectEventTypeCandidates,
} from '../src/tools/search.js';

const DOCS_DIR = process.argv[2] ?? fileURLToPath(new URL('../../../../../autopilotmonitor-docs', import.meta.url));
const RULES_DIR = fileURLToPath(new URL('../../../../rules', import.meta.url));

type Labelled = [question: string, ok: string[]];

const OWN: Labelled[] = [
  ['bitlocker failed', ['bitlocker_status']],
  ['which devices have bitlocker problems', ['bitlocker_status']],
  ['tpm attestation failed', ['tpm_status']],
  ['tpm not ready', ['tpm_status']],
  ['proxy blocks download', ['proxy_configuration', 'app_download_started', 'download_progress', 'download_progress_throttled']],
  ['dns resolution problems', ['dns_configuration']],
  ['wifi signal weak', ['wifi_signal_info']],
  ['disk space low', ['disk_space_low']],
  ['hybrid join pending', ['hybrid_login_pending', 'aad_join_status']],
  ['timezone wrong', ['timezone_auto_set', 'ntp_time_check', 'system_clock_changed']],
  ['certificate error during enrollment', ['cert_validation']],
  ['secure boot disabled', ['secureboot_status']],
  ['system clock changed during setup', ['system_clock_changed', 'ntp_time_check']],
  ['power plugged in during enrollment', ['power_state_check', 'power_state_change']],
  ['app stuck downloading', ['app_download_started', 'download_progress', 'download_progress_throttled', 'do_telemetry']],
  ['download failed', ['app_download_started', 'download_progress', 'download_progress_throttled', 'do_telemetry']],
  ['delivery optimization peer caching', ['do_telemetry', 'do_group_id_auto_set']],
  ['hardware specs of failed devices', ['hardware_spec']],
  ['realmjoin timeout', ['realmjoin_timeout', 'realmjoin_timeout_extended']],
  ['configmgr client detected', ['configmgr_client_detected']],
  ['autopilot profile missing', ['autopilot_profile_missing', 'autopilot_profile']],
  ['local admin account created', ['local_admin_analysis']],
  ['autologon configured', ['autologon_analysis']],
  ['provisioning package found', ['provisioning_package_scan']],
  ['diagnostics upload failed', ['diagnostics_upload_failed', 'diagnostics_uploaded', 'diagnostics_collecting']],
  ['vulnerability report', ['vulnerability_report', 'software_inventory_analysis']],
  ['outbound ip address', ['outbound_ip']],
  ['network bandwidth slow', ['network_bandwidth_estimate']],
  ['keep awake engaged', ['keep_awake_engaged', 'keep_awake_released']],
  ['device went to sleep during enrollment', ['system_sleep_episode', 'power_state_change']],
  ['os build changed after update', ['os_build_changed']],
  ['spool pressure', ['spool_pressure_detected']],
  ['remote config fetch failed', ['remote_config_fetch_failed']],
  ['ime token failure', ['ime_token_failure']],
  ['rules collection', ['gather_rules_collection_started', 'gather_rules_collection_completed']],
  ['gather rule result', ['gather_result', 'gather_rules_collection_started', 'gather_rules_collection_completed']],
  ['entra user affinity', ['entra_user_affinity_pending']],
  ['device registration failed', ['device_registration_event']],
  ['device location', ['device_location']],
  ['blocked device', ['device_blocked']],
  ['performance snapshot cpu', ['performance_snapshot']],
  ['security warning', ['security_warning', 'security_audit']],
  ['detection rule', []],
  ['device restarted unexpectedly', ['system_reboot_detected', 'previous_crash_detected', 'reboot_triggered']],
  ['device stuck at account setup', ['esp_phase_changed', 'esp_state_change', 'esp_provisioning_status', 'aad_user_joined_observed', 'hybrid_login_pending']],
  ['device model Surface', ['hardware_spec']],
  ['shutdown during esp', ['system_reboot_detected', 'previous_crash_detected', 'agent_shutdown', 'agent_shutting_down', 'prior_run_died_with_state', 'reboot_triggered']],
  ['group tag missing', ['autopilot_profile']],
  ['Microsoft ClickToRun app install completed', ['app_install_completed', 'office_install_completed']],
  ['user logged in during esp', ['desktop_real_user_detected', 'aad_user_joined_observed', 'ime_user_session_completed']],
  ['devices with slow enrollment', []],
  ['which rule fired most', []],
  ['apps failed on many devices', ['app_install_failed', 'esp_apps_failure_correlation']],
  ['lid closed during setup', ['power_state_change', 'system_sleep_episode']],
  ['pending reboot', ['windows_update_reboot_pending', 'mdm_policy_reboot_required', 'reboot_triggered']],
];

const INDEPENDENT: Labelled[] = [
  ['Why didn\'t our users get the Windows Hello PIN setup screen after Autopilot?', [
    'hello_policy_detected', 'hello_policy_detection_mismatch', 'hello_provisioning_blocked', 'hello_skipped',
    'hello_wait_timeout',
  ]],
  ['hello pin setup error codes', ['hello_provisioning_failed']],
  ['Which Win32 apps failed to install during the device setup part of the ESP?', ['app_install_failed', 'esp_apps_failure_correlation']],
  ['How long did the Microsoft 365 Apps install take on each device?', ['office_install_started', 'office_install_completed']],
  ['Find Delivery Optimization stats showing how much content came from peers versus the CDN.', ['do_telemetry']],
  ['proxy / PAC settings during OOBE', ['proxy_configuration']],
  ['Did these devices actually pick up an Autopilot deployment profile, and which one?', ['autopilot_profile', 'autopilot_profile_missing']],
  ['Which deployment mode did each device really run: user-driven, self-deploying or pre-provisioning?', [
    'enrollment_type_detected', 'enrollment_type_mismatch', 'autopilot_profile', 'whiteglove_classification',
  ]],
  ['pre-provisioned devices where the technician phase finished but the user part never started', [
    'whiteglove_part1_complete', 'whiteglove_resumed',
  ]],
  ['hybrid join stuck waiting for the first domain logon', ['hybrid_login_pending']],
  ['Is our firewall\'s TLS inspection breaking the connections to the Microsoft enrollment endpoints?', [
    'cert_validation', 'network_connectivity_check',
  ]],
  ['tpm 2.0 ready for attestation?', ['tpm_status']],
  ['Did somebody open a command prompt with Shift+F10 during OOBE, and what did they run?', [
    'oobe_console_spawned', 'console_prefetch_detected', 'console_script_activity',
  ]],
  ['Why is the end user a local administrator on the new laptops?', ['local_admin_analysis', 'autopilot_profile']],
  ['How long did devices sit on the \'checking for updates\' screen in OOBE?', ['oobe_update_page', 'oobe_update_state', 'oobe_update_phase_shadow']],
  ['RealmJoin deployments running into timeouts', ['realmjoin_timeout', 'realmjoin_timeout_extended']],
  ['List the sessions where a platform script exited with an error.', ['script_failed']],
  ['bitlocker on? which encryption method?', ['bitlocker_status']],
  ['What ESP settings did the device receive: timeout, blocking apps, show progress?', ['esp_config_detected']],
  ['Do freshly enrolled devices have software with known CVEs?', ['vulnerability_report']],
  ['The user clicked \'Try again\' on the ESP error screen. Did setup recover afterwards?', [
    'esp_failure_retry_detected', 'esp_failure_recovered', 'esp_failure_settle_recovered',
    'esp_failure_advisory_resolved',
  ]],
  ['Enrollment took forever on some devices - where did the time go?', [
    'phase_transition', 'esp_phase_changed', 'esp_provisioning_status', 'app_tracking_summary',
    'app_install_completed', 'download_progress', 'windows_update_activity_summary', 'session_stalled',
  ]],
  ['what went wrong on these machines', [
    'enrollment_failed', 'esp_failure', 'esp_failure_advisory', 'esp_apps_failure_correlation',
    'esp_appx_failure_analysis', 'app_install_failed', 'script_failed', 'office_install_failed',
    'hello_provisioning_failed', 'windows_update_failed', 'modern_deployment_error', 'error_detected',
    'ime_token_failure', 'session_timeout',
  ]],
  ['Devices sit on the Enrollment Status Page for hours and nothing moves.', [
    'esp_provisioning_status', 'session_stalled', 'stall_probe_result', 'esp_policy_provider_stalled',
    'app_install_starved',
  ]],
  ['How did each enrollment end: success, failure or timeout?', ['enrollment_complete', 'enrollment_failed', 'session_timeout']],
  ['After the ESP was done, users still waited ages before they could actually work. Why?', [
    'esp_exiting', 'waiting_for_hello', 'hello_wizard_started', 'hello_provisioning_completed',
    'hello_completion_timeout', 'desktop_arrived',
  ]],
  ['devices reboot over and over during setup', [
    'system_reboot_detected', 'mdm_policy_reboot_required', 'windows_update_reboot_pending', 'reboot_triggered',
  ]],
  ['the network kept dropping out during enrollment', ['network_state_change', 'network_connectivity_check', 'wifi_signal_info']],
  ['Machines feel sluggish during Autopilot. Is the hardware just too weak?', ['performance_snapshot', 'hardware_spec']],
  ['Enrollment reports success, but users are missing apps.', [
    'app_install_failed', 'app_install_skipped', 'app_post_install_detection', 'app_tracking_summary',
    'office_install_failed',
  ]],
  ['Any signs that someone tampered with the device or bypassed the ESP during setup?', [
    'integrity_bypass_analysis', 'oobe_console_spawned', 'console_prefetch_detected', 'console_script_activity',
    'security_warning',
  ]],
  ['app downloads were painfully slow', ['download_progress', 'download_progress_throttled', 'do_telemetry', 'network_bandwidth_estimate']],
  ['How many Intune licenses do we still have unassigned?', []],
  ['Who changed the Enrollment Status Page profile in Intune last week?', []],
  ['Give me the BitLocker recovery key for this laptop.', []],
  ['Which of these devices are non-compliant in Intune right now?', []],
  ['When was the hardware hash for this serial number uploaded to Autopilot?', []],
  ['warranty end date for the new Lenovo batch', []],
  ['Which Autopilot-registered devices have never been switched on?', []],
  ['How do I reset a user\'s Windows Hello PIN remotely?', []],
  // Second batch, by another writer who did not know the rule either and was told to avoid the questions above.
  ['Did the laptops come from the vendor with Microsoft 365 Apps already installed?', ['office_preinstalled_detected']],
  ['intune management extension version on the devices', ['ime_agent_version']],
  ['Did the Intune Management Extension service crash or restart in the middle of the app installs?', ['ime_process_exited']],
  ['which policy forced a restart during device setup', ['mdm_policy_reboot_required']],
  ['What did the Autopilot event log in Event Viewer record during setup?', [
    'modern_deployment_log', 'modern_deployment_warning', 'modern_deployment_error',
  ]],
  ['powershell script runs over and over instead of once', ['script_recurrence_summary', 'script_started']],
  ['Which platform scripts hung until IME gave up on them?', ['script_timeout_suspected', 'script_failed']],
  ['MSIX packages failing to install during ESP', ['esp_appx_failure_analysis', 'app_install_failed']],
  ['Which RealmJoin packages were rolled out, and how long did each one take?', ['realmjoin_package_started', 'realmjoin_package_completed']],
  ['How long did the technician part of pre-provisioning take before the device was resealed?', ['whiteglove_started', 'whiteglove_part1_complete']],
  ['device clock off compared to internet time', ['ntp_time_check']],
  ['Did the devices really end up Entra joined, or does dsregcmd still say AzureAdJoined: NO?', ['aad_join_status']],
  ['When did IME get a token for the signed-in user so the user-assigned apps could start?', ['ime_user_token_acquired']],
  ['full list of software installed on the laptops at the end of enrollment', ['software_inventory_analysis']],
  ['Is the monitoring agent itself eating CPU or memory on the devices?', ['agent_metrics_snapshot']],
  ['Did the remote command I sent from the portal ever run on the device?', [
    'server_action_received', 'server_action_executed', 'server_action_failed',
  ]],
  ['ESP sits at \'Apps (Identifying)\' for ages. What is it waiting on?', ['esp_policy_provider_stalled', 'esp_provisioning_status']],
  ['How long did users take to set up their Windows Hello PIN?', ['hello_wizard_started', 'hello_provisioning_completed']],
  ['Which KBs did Windows Update install while the device was in setup?', [
    'windows_update_succeeded', 'windows_update_history', 'windows_update_activity_summary',
  ]],
  ['What does the Win32Apps registry key say about each app\'s enforcement state and error code?', [
    'registry_app_state', 'registry_app_baseline', 'app_state_reconciliation',
  ]],
  ['Why do some sessions still show as running when the users have been working on their laptops for hours?', [
    'completion_check', 'completion_waiting', 'completion_wait_expired',
  ]],
  ['failed enrollments all from the same office?', ['enrollment_failed', 'device_location', 'outbound_ip']],
  ['At which stage of setup do most of our enrollments fail?', ['enrollment_failed', 'esp_failure', 'phase_transition', 'esp_phase_changed']],
  ['The ESP ran into its time limit. What was it still waiting for?', [
    'esp_failure', 'esp_provisioning_status', 'esp_apps_failure_correlation', 'app_tracking_summary',
    'esp_policy_provider_stalled',
  ]],
  ['Do devices on Wi-Fi fail more often than the ones plugged into a network cable?', [
    'enrollment_failed', 'enrollment_complete', 'network_interface_info', 'network_adapters',
  ]],
  ['Did our enrollment problems start when we moved the image to Windows 11 24H2?', ['os_info', 'enrollment_failed', 'enrollment_complete']],
  ['Which setup errors went away on their own without anyone touching the device?', [
    'esp_failure_settle_recovered', 'esp_failure_advisory_resolved',
  ]],
  ['which apps slow the ESP down the most', [
    'app_install_started', 'app_install_completed', 'app_download_started', 'app_tracking_summary',
    'office_install_started', 'office_install_completed',
  ]],
  ['The device froze during setup. Which ESP step was on screen at that moment?', ['esp_ui_state', 'esp_phase_changed']],
  ['Why did some devices skip the account setup part of the ESP completely?', ['esp_config_detected', 'enrollment_type_detected']],
  ['Users saw an error on the Enrollment Status Page. What exactly did it say?', ['esp_failure', 'enrollment_failed']],
  ['Which devices failed their first enrollment but went through after a reset?', ['enrollment_failed', 'enrollment_complete']],
  ['Which conditional access policy blocked the user\'s sign-in on the new laptop?', []],
  ['How do I raise the ESP timeout from 60 to 120 minutes in Intune?', []],
  ['company portal app assigned to which groups', []],
  ['Does the new hire already have an Exchange Online mailbox?', []],
  ['intune scope tags on these devices', []],
  ['What alerts has Defender for Endpoint raised on these laptops since they were handed out?', []],
  ['Is the Intune Connector for Active Directory on our server up to date?', []],
  ['List the members of our dynamic Autopilot device group in Entra.', []],
];

/** The rule before the evidence: every rare, non-problem word's types in word order, cut at three. */
function wordsOnlyTypes(keywords: string[], specificity: Map<string, number>): string[] {
  return [...new Set(
    keywords
      .filter((kw) => !isProblemIntentKeyword(kw) && (specificity.get(kw) ?? Infinity) <= 3)
      .flatMap((kw) => extractEventTypeCandidates([kw])),
  )].slice(0, 3);
}

function namedTypes(hint: string | undefined): string[] {
  return [...(hint?.split('eventType=')[1] ?? '').matchAll(/"([a-z0-9_]+)"/g)].map((m) => m[1]);
}

function corpus(docs: SearchDocument[]): SearchProvider {
  return {
    name: 'corpus', semanticCapable: false, size: docs.length, index: async () => {}, search: async () => [],
    lexicalMatch: (needles) => scanLexical(docs, needles),
  };
}

interface Tally { right: number; wrong: number; questionsWithRight: number; silentWhereNothingFits: number; nothingFits: number }

async function evaluate(name: string, set: Labelled[], typeIndex: SearchProvider, isGeneric: (kw: string) => boolean): Promise<void> {
  if (set.length === 0) return;
  const tally = { before: blank(), shipped: blank() };
  const changes: string[] = [];
  for (const [question, ok] of set) {
    const keywords = resolveQueryKeywords(question);
    const specificity = computeKeywordSpecificity(keywords);
    const { semanticTypeScores, semanticRan } = await selectEventTypeCandidates(question, keywords, typeIndex);
    const before = wordsOnlyTypes(keywords, specificity);
    const shipped = namedTypes(entityRecallHint(keywords, specificity, { semanticTypeScores, semanticRan, isGeneric }));
    count(tally.before, before, ok);
    count(tally.shipped, shipped, ok);
    const mark = (types: string[]) => types.map((t) => (ok.includes(t) ? t : `WRONG ${t}`)).join(', ') || '-';
    if (before.join() !== shipped.join()) changes.push(`  ${question}\n      before:  ${mark(before)}\n      shipped: ${mark(shipped)}`);
  }
  console.log(`\n${name}: ${set.length} questions`);
  console.log(`  ${'rule'.padEnd(8)} ${'right'.padStart(5)} ${'wrong'.padStart(5)} ${'q-right'.padStart(8)} ${'silent/none-fit'.padStart(16)}`);
  for (const [rule, t] of Object.entries(tally)) {
    console.log(`  ${rule.padEnd(8)} ${String(t.right).padStart(5)} ${String(t.wrong).padStart(5)} ${String(t.questionsWithRight).padStart(8)} ${`${t.silentWhereNothingFits}/${t.nothingFits}`.padStart(16)}`);
  }
  console.log(`  changed (${changes.length}):\n${changes.join('\n')}`);
}

function blank(): Tally {
  return { right: 0, wrong: 0, questionsWithRight: 0, silentWhereNothingFits: 0, nothingFits: 0 };
}

function count(t: Tally, named: string[], ok: string[]): void {
  const right = named.filter((x) => ok.includes(x)).length;
  t.right += right;
  t.wrong += named.length - right;
  if (right > 0) t.questionsWithRight++;
  if (ok.length === 0) {
    t.nothingFits++;
    if (named.length === 0) t.silentWhereNothingFits++;
  }
}

const typeIndex = new VectorSearchProvider();
await typeIndex.index(buildEventTypeSearchDocs());
const isGeneric = genericWordTest([corpus(await loadKnowledgeDocs(RULES_DIR)), corpus(await loadDocsCorpus(DOCS_DIR))]);
await evaluate('own', OWN, typeIndex, isGeneric);
await evaluate('independent', INDEPENDENT, typeIndex, isGeneric);
