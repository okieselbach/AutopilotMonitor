/**
 * Offline evaluation of two parts of query_events(mode="search") that depend on which event types a question names:
 * the recall hint (the event types a search that stopped at its budget tells the caller to scan exhaustively) and
 * the walk order (which candidate types the budgeted cross-session walk fetches first).
 *
 * A wrong type there costs more than none: the caller scans a type that cannot hold the answer and may conclude
 * there is nothing. So the script counts, over labelled questions, the right and the wrong types the hint names,
 * for the shipped rule (entityRecallHint with the search's semantic ranking and genericWordTest over the rules and
 * docs corpora) and for the rule before it (every word in at most three type names, cut at three in word order).
 *
 * Labels: `ok` lists the types that hold what the question asks for; an empty list means no type does, and the
 * right hint names nothing. Five sets: `own`, written while the hint rule was designed, `independent`, written
 * afterwards in two batches by writers who did not know the rule, `fresh`, written after the walk order was chosen,
 * and `fifth` and `sixth`, written by writers who knew only the type names. The hint thresholds were chosen on `own`
 * with `independent` as the check; the walk order on `own` and `independent`, with `fresh` as the check; the use
 * of the type sentences on the first three, with `fifth` and then `sixth` as the checks.
 *
 * Walk order: for each question some type answers, the position of the first right type among the walked types, for
 * the shipped order (orderByRelevance over the type index as shipped, which embeds each type's name and its sentence),
 * the same order over an index of the names alone, and the order before both (orderBySelectivity, names alone). The
 * first wave is what the walk fetches at the same time (TYPE_WALK_CONCURRENCY); a search that stops at its budget may
 * never reach the later types. The hint confirms a named type by its name alone, so the sentences leave it unchanged.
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
  MAX_EVENT_TYPE_CANDIDATES,
  orderByRelevance,
  orderBySelectivity,
  resolveQueryKeywords,
  selectEventTypeCandidates,
  TYPE_WALK_CONCURRENCY,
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

/**
 * Written after the walk order (orderByRelevance) was chosen on `own` and `independent`, by a writer who knew
 * neither rule and was told to avoid the questions above: the check for the walk order.
 */
const FRESH: Labelled[] = [
  ['Are any of the new laptops running Windows 11 Home instead of Pro or Enterprise?', ['os_info']],
  ['Users say the laptop restarted on its own a few minutes after setup finished.', [
    'reboot_triggered', 'system_reboot_detected', 'mdm_policy_reboot_required', 'windows_update_reboot_pending',
  ]],
  ['When does our Apple MDM push certificate expire?', []],
  ['Were the devices freshly booted when setup started, or had they been sitting powered on for days?', ['boot_time']],
  ['Which sessions came from Hyper-V or VMware test VMs instead of real hardware?', ['hardware_spec']],
  ['The ESP failed even though every app shows as installed. What else could have failed?', [
    'esp_failure', 'esp_provisioning_status', 'esp_policy_provider_stalled', 'modern_deployment_error',
  ]],
  ['What device name template did the Autopilot profile give the machines?', ['autopilot_profile']],
  ['Which Intune remediation scripts are scheduled to run every day?', []],
  ['Did these devices go through Autopilot device preparation or the classic Autopilot profile flow?', [
    'enrollment_type_detected', 'autopilot_profile',
  ]],
  ['Pre-provisioning ends with the red screen at the technician step. What broke?', [
    'esp_failure', 'enrollment_failed', 'app_install_failed', 'esp_apps_failure_correlation',
    'modern_deployment_error',
  ]],
  ['Which devices were still running under the fooUser placeholder account when setup ended?', [
    'aad_placeholder_user_detected', 'aad_user_joined_observed',
  ]],
  ['DO group ID per site - did the laptops land in the right peering group?', ['do_group_id_auto_set']],
  ['Some laptops come out of Autopilot still on an old Windows build. Did the updates during setup fail or never run?', [
    'os_info', 'os_build_changed', 'oobe_update_state', 'windows_update_failed', 'windows_update_activity_summary',
    'windows_update_history',
  ]],
  ['Did the new hire sign in during OOBE with a Temporary Access Pass or with their password?', []],
  ['Were any devices stuck behind a captive portal, like a hotel or guest Wi-Fi login page?', ['network_connectivity_check', 'network_state_change']],
  ['Get the local IP address and default gateway each device had during enrollment.', ['network_interface_info', 'network_adapters']],
  ['The portal shows the enrollment as failed, but the user says everything worked fine. Why?', [
    'enrollment_failed', 'esp_failure', 'decision_process_completion',
  ]],
  ['apps that didn\'t install because requirement rules weren\'t met (wrong architecture, too little disk space)', ['app_install_skipped']],
  ['M365 Apps install failed - which Click-to-Run error code?', ['office_install_failed', 'app_install_failed']],
  ['Why did the ESP let users through to the desktop before all the required apps were installed?', [
    'esp_config_detected', 'esp_exiting', 'app_install_completed', 'app_tracking_summary', 'all_apps_completed',
  ]],
  ['How many devices does each user have registered in Entra ID?', []],
  ['Show me what our PowerShell platform script wrote to its output during setup.', [
    'script_completed', 'script_failed', 'script_output_reconciliation',
  ]],
  ['SCEP cert profile never arrives, ESP hangs at \'Certificates\'', ['esp_provisioning_status']],
  ['The session shows no app installs at all, but the device definitely got its apps.', [
    'ime_tracker_degraded', 'agent_late_start', 'registry_app_baseline', 'registry_app_state',
    'app_state_reconciliation',
  ]],
  ['Which sessions did someone on our team manually flag as failed or successful in the portal?', ['admin_marked_session']],
  ['Did users actually get to see the summary window at the end of setup?', ['enrollment_summary_shown']],
  ['Did Microsoft report an Intune service incident on Monday morning?', []],
  ['Data from some devices shows up late or not at all. Is something blocking the agent\'s uploads?', [
    'telemetry_upload_blocked', 'telemetry_upload_poisoned', 'ingress_backpressure', 'spool_pressure_detected',
    'endpoint_fallback',
  ]],
  ['monitoring agent version on the devices - any outdated?', ['agent_version_check', 'agent_started']],
  ['Did the monitoring agent crash, or switch itself off because something was wrong with it, on any device?', [
    'previous_crash_detected', 'prior_run_died_with_state', 'agent_emergency_break',
  ]],
  ['After the reboot in the middle of setup, the device never picked up the ESP again.', [
    'system_reboot_detected', 'esp_resumed', 'session_stalled', 'stall_probe_result',
  ]],
  ['Why do the CPU and memory charts stop halfway through some sessions?', ['performance_collector_stopped', 'collector_degraded']],
  ['Who wiped this laptop from the Intune portal?', []],
  ['Laptops we reset and gave to a new user show app and script results from their previous setup.', [
    'historic_ime_replay_detected', 'registry_app_baseline',
  ]],
  ['A technician signed in with a local admin account during setup. Did the monitor count that as the user reaching the desktop?', [
    'desktop_excluded_user', 'desktop_real_user_detected', 'desktop_arrived',
  ]],
  ['The same app keeps installing again and again during setup.', [
    'app_install_started', 'app_install_completed', 'app_install_failed', 'app_post_install_detection',
  ]],
  ['Until when will Windows 10 22H2 get security updates?', []],
  ['Did RealmJoin update itself while the enrollment was still running?', ['realmjoin_autoupdate_detected']],
  ['Account setup sits on \'Joining your organization\'s network\' for ages.', ['device_registration_event', 'aad_join_status']],
  ['How many help desk tickets did the new laptops generate in their first week?', []],
];

/**
 * Written by a writer who knew only the type names, before the type sentences existed: the first check for the
 * sentences.
 */
const FIFTH: Labelled[] = [
  ['windows hello for business policy: enabled or disabled?', [
    'hello_policy_detected', 'hello_policy_detection_mismatch',
  ]],
  ['Users had to sign in twice during setup.', [
    'hybrid_login_pending', 'system_reboot_detected', 'mdm_policy_reboot_required',
  ]],
  ['How long did the pre-provisioned laptops sit on the shelf between the technician\'s reseal and the user\'s first power-on?', [
    'whiteglove_part1_complete', 'whiteglove_resumed',
  ]],
  ['What\'s the LAPS password for the local admin account on this laptop?', []],
  ['ESP hangs on \'Preparing your device for mobile management\'', [
    'esp_policy_provider_stalled', 'esp_provisioning_status', 'esp_provisioning_raw',
  ]],
  ['This session has a 40-minute gap with no events in the middle. What happened?', [
    'system_sleep_episode', 'system_reboot_detected', 'power_state_change', 'agent_started',
  ]],
  ['Were the laptops on a USB-C dock or an Ethernet dongle during setup?', [
    'network_adapters', 'network_interface_info',
  ]],
  ['bios version on the latitude 7450s', ['hardware_spec']],
  ['Which group policies applied at the first logon on the hybrid-joined devices?', []],
  ['Did our enrollments start failing after we changed the ESP settings yesterday?', [
    'esp_config_detected', 'enrollment_failed', 'enrollment_complete',
  ]],
  ['Did the monitoring agent come up too late on some devices and miss the start of setup?', [
    'agent_late_start', 'agent_started',
  ]],
  ['Did the monitoring agent wind down properly once enrollment was done?', ['agent_shutting_down', 'agent_shutdown']],
  ['The profile says self-deploying, yet someone still had to sign in on these devices.', [
    'enrollment_type_mismatch', 'autopilot_profile', 'enrollment_type_detected',
  ]],
  ['Did Windows Update replace the Wi-Fi or graphics driver while setup was running?', [
    'windows_update_started', 'windows_update_succeeded', 'windows_update_failed', 'windows_update_history',
  ]],
  ['Which of the new hires still haven\'t registered an MFA method?', []],
  ['m365 apps install stuck at 40%', ['office_install_progress', 'office_install_started']],
  ['The PIN setup screen came up, but some users never finished it.', [
    'hello_wizard_started', 'hello_completion_timeout', 'hello_pin_status',
  ]],
  ['Did the Company Portal app actually get installed during setup?', [
    'app_install_completed', 'app_install_failed', 'app_tracking_summary',
  ]],
  ['msi error 1603', ['app_install_failed', 'registry_app_state']],
  ['Pre-provisioned laptops still take ages once the user signs in for the first time.', [
    'whiteglove_resumed', 'phase_transition', 'esp_phase_changed', 'app_install_started', 'app_install_completed',
  ]],
  ['Which apps did users install themselves from the Company Portal in the weeks after setup?', []],
  ['Which OOBE screens did our Autopilot profile hide: license terms, privacy settings, language?', [
    'autopilot_profile',
  ]],
  ['Is there one error that all of today\'s failed enrollments have in common?', ['enrollment_failed', 'esp_failure']],
  ['When did each user first land on their desktop?', ['desktop_arrived', 'desktop_real_user_detected']],
  ['Which Entra account signed in on each laptop during setup?', [
    'aad_user_joined_observed', 'desktop_real_user_detected',
  ]],
  ['Devices restarted in the middle of the Office install, and now Office is broken.', [
    'office_install_started', 'office_install_progress', 'office_install_failed', 'system_reboot_detected',
  ]],
  ['What\'s the per-user device limit in our Intune enrollment restrictions?', []],
  ['RealmJoin never got through its initial deployment on some laptops', [
    'realmjoin_first_deployment_incomplete', 'realmjoin_phase_changed', 'realmjoin_timeout',
  ]],
  ['The new ARM laptops fail setup while the Intel ones go through fine.', [
    'hardware_spec', 'enrollment_failed', 'esp_failure', 'app_install_failed',
  ]],
  ['List the apps IME had already installed before the monitoring agent started.', [
    'registry_app_baseline', 'app_state_reconciliation',
  ]],
  ['Our onboarding PowerShell script never ran on some of the laptops.', [
    'script_started', 'script_completed', 'script_failed',
  ]],
  ['Has OneDrive Known Folder Move finished for the users of the new laptops?', []],
  ['Which apps were the biggest downloads during setup?', ['download_progress', 'do_telemetry']],
  ['ESP error 0x81036502 on several devices', ['esp_failure', 'esp_apps_failure_correlation', 'app_install_failed']],
  ['app install tally per device: succeeded, failed, still pending', ['app_tracking_summary']],
  ['What sign-in risk did Entra ID Protection flag for the new users on their first day?', []],
  ['For the failed sessions, did the device collect and upload a diagnostics package I can download?', [
    'diagnostics_collecting', 'diagnostics_uploaded', 'diagnostics_upload_failed',
  ]],
  ['Every ESP item shows complete, but the screen never moves on.', [
    'esp_provisioning_status', 'esp_provisioning_raw', 'esp_ui_state',
  ]],
  ['When did Windows mark OOBE as finished on each device?', ['oobe_state_completed']],
  ['Which Intune configuration profiles report a conflict on these devices?', []],
];

/**
 * Written the same way after the use of the sentences (a second vector per type; the name alone confirms a named
 * type) was chosen on `own`, `independent` and `fresh`: the check for that choice.
 */
const SIXTH: Labelled[] = [
  ['esp stuck at security policies', ['esp_provisioning_status', 'esp_provisioning_raw']],
  ['Did anyone hit \'Continue anyway\' on the ESP error screen and go on to the desktop?', [
    'esp_failure', 'esp_failure_advisory', 'esp_exiting', 'desktop_arrived',
  ]],
  ['Once the user had signed in, when was IME actually done with the user-assigned apps?', [
    'ime_user_session_completed',
  ]],
  ['windows update error 0x800f0922 during setup', ['windows_update_failed', 'windows_update_history']],
  ['Did the devices use the offline Autopilot JSON we put on the image, or pull their profile from the cloud?', [
    'autopilot_profile',
  ]],
  ['which enrollments used realmjoin', ['realmjoin_detected']],
  ['platform script run times', ['script_started', 'script_completed', 'script_failed']],
  ['Did BitLocker encrypt the disk in the background during setup and slow everything down?', [
    'bitlocker_status', 'performance_snapshot',
  ]],
  ['Users got the PIN setup prompt even though we turned Windows Hello for Business off in Intune.', [
    'hello_policy_detected', 'hello_policy_detection_mismatch', 'hello_wizard_started',
  ]],
  ['Which app installer asked for a restart and rebooted the device in the middle of setup?', [
    'app_install_completed', 'system_reboot_detected',
  ]],
  ['A couple of required apps stay \'pending\' the whole time and IME never even starts them.', [
    'app_install_starved', 'app_tracking_summary',
  ]],
  ['Which apps went on during the technician phase of pre-provisioning, and which only after the user signed in?', [
    'app_install_completed', 'whiteglove_part1_complete', 'whiteglove_resumed',
  ]],
  ['vc++ runtime dependency installed before the main app?', [
    'app_install_started', 'app_install_completed', 'app_install_failed',
  ]],
  ['mcafee trial still on the laptops after setup', ['software_inventory_analysis']],
  ['Did the hybrid devices actually get joined to our on-prem AD domain, or did the domain join step fail?', [
    'aad_join_status', 'modern_deployment_log', 'modern_deployment_error',
  ]],
  ['tpm manufacturer and firmware version', ['tpm_status']],
  ['The monitor shows an app as failed, but the Win32Apps registry on the device says it installed fine.', [
    'app_state_reconciliation', 'registry_app_state', 'app_install_failed',
  ]],
  ['entra device id of each laptop', ['aad_join_status']],
  ['Why was the session only marked as failed several minutes after the ESP error screen appeared?', [
    'esp_failure', 'esp_failure_advisory', 'esp_failure_settle_started', 'enrollment_failed',
  ]],
  ['Does the monitoring agent let the laptops sleep normally again once setup is done?', ['keep_awake_released']],
  ['enrollment success rate by laptop model', ['enrollment_complete', 'enrollment_failed', 'hardware_spec']],
  ['What\'s a normal enrollment time for us, and how long do the slowest ten percent take?', ['enrollment_complete']],
  ['All of today\'s enrollments succeeded, but did anything fail quietly along the way?', [
    'app_install_failed', 'script_failed', 'office_install_failed', 'windows_update_failed',
    'hello_provisioning_failed', 'modern_deployment_error', 'esp_failure_recovered', 'esp_failure_advisory',
  ]],
  ['Did setup get faster after we switched on Delivery Optimization peer caching?', [
    'enrollment_complete', 'do_telemetry',
  ]],
  ['Which devices looked stuck for a long time but then finished on their own?', [
    'session_stalled', 'stall_probe_result', 'enrollment_complete',
  ]],
  ['Do pre-provisioned devices fail less often than user-driven ones?', [
    'enrollment_complete', 'enrollment_failed', 'enrollment_type_detected', 'whiteglove_classification',
    'whiteglove_complete',
  ]],
  ['Of the 50 laptops we set up yesterday, how many actually made it to the desktop?', [
    'desktop_arrived', 'enrollment_complete',
  ]],
  ['Users saw the device setup screen twice, with a restart in between.', [
    'system_reboot_detected', 'esp_resumed', 'esp_phase_changed', 'mdm_policy_reboot_required',
  ]],
  ['How much of the setup time goes into downloading app content versus actually installing it?', [
    'app_download_started', 'download_progress', 'do_telemetry', 'app_install_started', 'app_install_completed',
  ]],
  ['A few devices never showed the Enrollment Status Page at all and went straight to the desktop.', [
    'esp_config_detected', 'autopilot_profile_missing', 'enrollment_type_detected', 'desktop_arrived',
  ]],
  ['Is our enrollment experience getting better or worse this quarter?', [
    'enrollment_complete', 'enrollment_failed', 'session_timeout',
  ]],
  ['I need one enrollment where nothing went wrong at all, to compare the broken ones against.', [
    'enrollment_complete',
  ]],
  ['Which devices haven\'t synced with Intune in the last 30 days?', []],
  ['Who on our IT team has the Intune Administrator role?', []],
  ['Are regular users allowed to join devices to Entra ID in our tenant settings?', []],
  ['Did the new hires accept our Entra terms of use the first time they signed in?', []],
  ['Which Autopilot devices did we deregister last month before sending them back to the leasing company?', []],
  ['Who has rights in the RealmJoin portal to change our package assignments?', []],
  ['Can I get the vulnerability report emailed to me every Monday?', []],
  ['What Delivery Optimization settings does Microsoft recommend for a site with 500 devices?', []],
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
    const { semanticTypeScores, nameTypeScores, semanticRan } = await selectEventTypeCandidates(question, keywords, typeIndex);
    const before = wordsOnlyTypes(keywords, specificity);
    const shipped = namedTypes(entityRecallHint(keywords, specificity, { semanticTypeScores, nameTypeScores, semanticRan, isGeneric }));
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

/** Questions whose first right type is walked first, in the first wave, in the first six, at all. */
interface WalkTally { first: number; firstWave: number; firstSix: number; walked: number }

async function evaluateWalk(
  name: string, set: Labelled[], typeIndex: SearchProvider, namesOnly: SearchProvider, isGeneric: (kw: string) => boolean,
): Promise<void> {
  const answerable = set.filter(([, ok]) => ok.length > 0);
  if (answerable.length === 0) return;
  const tally: Record<'before' | 'names' | 'shipped', WalkTally> = { before: walkBlank(), names: walkBlank(), shipped: walkBlank() };
  const changes: string[] = [];
  for (const [question, ok] of answerable) {
    const keywords = resolveQueryKeywords(question);
    const specificity = computeKeywordSpecificity(keywords);
    const firstRight = (order: string[]) => order.slice(0, MAX_EVENT_TYPE_CANDIDATES).findIndex((t) => ok.includes(t));
    const relevance = async (index: SearchProvider) => {
      const { candidates, semanticTypeScores, nameTypeScores, semanticRan } = await selectEventTypeCandidates(question, keywords, index);
      return { candidates, order: orderByRelevance(candidates, keywords, specificity, { semanticTypeScores, nameTypeScores, semanticRan, isGeneric }) };
    };
    const byName = await relevance(namesOnly);
    const before = firstRight(orderBySelectivity(byName.candidates, keywords, specificity));
    const names = firstRight(byName.order);
    const shipped = firstRight((await relevance(typeIndex)).order);
    countWalk(tally.before, before);
    countWalk(tally.names, names);
    countWalk(tally.shipped, shipped);
    const at = (i: number) => (i < 0 ? '-' : String(i + 1)).padStart(2);
    if (names !== shipped) changes.push(`  ${at(names)} -> ${at(shipped)}  ${question}`);
  }
  console.log(`\n${name} walk order: ${answerable.length} questions some type answers`);
  console.log(`  ${'order'.padEnd(8)} ${'first'.padStart(5)} ${`first ${TYPE_WALK_CONCURRENCY}`.padStart(8)} ${'first 6'.padStart(8)} ${`in ${MAX_EVENT_TYPE_CANDIDATES}`.padStart(6)}`);
  for (const [order, t] of Object.entries(tally)) {
    console.log(`  ${order.padEnd(8)} ${String(t.first).padStart(5)} ${String(t.firstWave).padStart(8)} ${String(t.firstSix).padStart(8)} ${String(t.walked).padStart(6)}`);
  }
  console.log(`  position of the first right type, names -> shipped (${changes.length}):\n${changes.join('\n')}`);
}

function walkBlank(): WalkTally {
  return { first: 0, firstWave: 0, firstSix: 0, walked: 0 };
}

function countWalk(t: WalkTally, at: number): void {
  if (at < 0) return;
  t.walked++;
  if (at < 6) t.firstSix++;
  if (at < TYPE_WALK_CONCURRENCY) t.firstWave++;
  if (at === 0) t.first++;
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
const namesOnly = new VectorSearchProvider();
await namesOnly.index(buildEventTypeSearchDocs().map(({ alternates: _sentence, ...name }) => name));
const isGeneric = genericWordTest([corpus(await loadKnowledgeDocs(RULES_DIR)), corpus(await loadDocsCorpus(DOCS_DIR))]);
await evaluate('own', OWN, typeIndex, isGeneric);
await evaluate('independent', INDEPENDENT, typeIndex, isGeneric);
await evaluate('fresh', FRESH, typeIndex, isGeneric);
await evaluate('fifth', FIFTH, typeIndex, isGeneric);
await evaluate('sixth', SIXTH, typeIndex, isGeneric);
await evaluateWalk('own', OWN, typeIndex, namesOnly, isGeneric);
await evaluateWalk('independent', INDEPENDENT, typeIndex, namesOnly, isGeneric);
await evaluateWalk('fresh', FRESH, typeIndex, namesOnly, isGeneric);
await evaluateWalk('fifth', FIFTH, typeIndex, namesOnly, isGeneric);
await evaluateWalk('sixth', SIXTH, typeIndex, namesOnly, isGeneric);
