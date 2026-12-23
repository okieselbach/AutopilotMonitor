"use client";

import { useState, useMemo } from "react";
import Link from "next/link";
import { networkTimelineUrl } from "@/lib/routes";
import { EnrollmentEvent, Session } from "@/types";
import OobeConfigModal from "./OobeConfigModal";
import { compareVersions, stripGitHashSuffix } from "@/lib/bootstrapVersion";

// Minimal structural shapes for the event payloads this card reads. Values arrive as
// deserialized JSON; only the fields the JSX uses in a typed position (string props,
// arithmetic, Date construction) are declared — everything else stays `unknown`.
interface AgentStartedData { [key: string]: unknown; agentVersion?: string }
interface BootTimeData { [key: string]: unknown; bootTimeUtc?: string; bootTime?: string; uptimeMinutes?: number }
interface OsInfoData { [key: string]: unknown; osVersion?: string; displayVersion?: string; currentBuild?: string; buildRevision?: string; edition?: string; compositionEdition?: string; buildBranch?: string }
interface NetworkAdaptersData { [key: string]: unknown; adapters?: unknown[] }
interface DnsConfigData { [key: string]: unknown; dnsEntries?: unknown[] }
interface NetworkInterfaceInfoData { [key: string]: unknown; status?: string; connectionType?: string; adapterDescription?: string; linkSpeedMbps?: number; gateways?: string }
interface WifiSignalInfoData { [key: string]: unknown; wifiSsid?: string; wifiSignalPercent?: number; wifiRadioType?: string; wifiChannel?: number; wifiDataLimitedReason?: string }
interface ProxyConfigData { [key: string]: unknown; proxyType?: string; type?: string; proxyServer?: string; autoConfigUrl?: string; winHttpProxy?: string }
interface AutopilotProfileData { [key: string]: unknown; PolicyDownloadDate?: string; AutopilotCreationDate?: string; autopilotModeLabel?: string; domainJoinMethodLabel?: string }
interface ImeVersionData { [key: string]: unknown; version?: string; agentVersion?: string }
interface RealmJoinInfoData { [key: string]: unknown; productVersion?: string; releaseChannel?: string }
interface RealmJoinAutoUpdateData { [key: string]: unknown; previousVersion?: string; newVersion?: string; releaseChannel?: string }
interface TpmStatusData { [key: string]: unknown; specVersion?: string }
interface BitLockerStatusData { [key: string]: unknown; volumes?: unknown[] }
interface DeviceLocationData { [key: string]: unknown; country?: string; Country?: string; timezone?: string; Timezone?: string; asn?: string; asOrg?: string }
interface HwSpecData { [key: string]: unknown; cpuName?: string; cpuCores?: string; cpuLogicalProcessors?: string; cpuMaxClockSpeedGHz?: string; cpuArchitecture?: string; ramTotalGB?: string; biosVersion?: string; biosReleaseDate?: string; smbiosVersion?: string; disks?: unknown[]; gpus?: unknown[] }

/** "Example Networks GmbH (AS64496)"; either part alone when the geo provider sent only one. */
function describeNetwork(asOrg?: string, asn?: string): string {
  if (asOrg && asn) return `${asOrg} (${asn})`;
  return asOrg || asn || "";
}

export default function DeviceDetailsCard({ events, latestAgentVersion, session }: { events: EnrollmentEvent[]; latestAgentVersion?: string | null; session?: Session | null }) {
  const [expanded, setExpanded] = useState(false);
  const [showIpv6, setShowIpv6] = useState<Record<number, boolean>>({});
  const [showOobeModal, setShowOobeModal] = useState(false);

  // Latest event per type in one pass over the list (the card reads ~24 types per render).
  // Highest sequence, not "last element": the merged event list is not guaranteed to be
  // sequence-sorted when handed to this card, and periodic snapshots must show the latest;
  // a tie keeps the first one seen.
  const latestEventByType = useMemo(() => {
    const byType = new Map<string, EnrollmentEvent>();
    for (const e of events) {
      const best = byType.get(e.eventType);
      if (!best || e.sequence > best.sequence) byType.set(e.eventType, e);
    }
    return byType;
  }, [events]);

  const getEventData = <T extends Record<string, unknown> = Record<string, unknown>>(eventType: string): T | null =>
    (latestEventByType.get(eventType)?.data as T | undefined) ?? null;

  const isIpv6 = (ip: string): boolean => {
    if (!ip || typeof ip !== 'string') return false;
    const colonCount = (ip.match(/:/g) || []).length;
    return colonCount >= 2;
  };

  const splitIpAddresses = (ipAddresses: string | string[]): { ipv4: string[]; ipv6: string[] } => {
    let ips: string[];
    if (Array.isArray(ipAddresses)) {
      ips = ipAddresses;
    } else if (typeof ipAddresses === 'string') {
      ips = ipAddresses.split(',').map(ip => ip.trim()).filter(ip => ip.length > 0);
    } else {
      ips = [];
    }

    const ipv4: string[] = [];
    const ipv6: string[] = [];

    for (const ip of ips) {
      if (typeof ip === 'string' && ip.trim()) {
        if (isIpv6(ip)) {
          ipv6.push(ip);
        } else {
          ipv4.push(ip);
        }
      }
    }

    return { ipv4, ipv6 };
  };

  const getBitLockerEncryptionMethodLabel = (value: unknown): string => {
    const method = value?.toString();
    const names: Record<string, string> = {
      "0": "None / Unknown",
      "1": "AES-128 mit Diffuser (legacy)",
      "2": "AES-256 mit Diffuser (legacy)",
      "3": "AES-128",
      "4": "AES-256",
      "5": "Hardware Encryption",
      "6": "XTS-AES 256",
      "7": "XTS-AES 128",
      "8": "Hardware Encryption (Full Disk)",
      "9": "Hardware Encryption (Data Only)",
    };

    if (!method) return "Unknown";
    return names[method] ?? `Unknown (${method})`;
  };

  const normalizeAutopilotProfile = (profile: AutopilotProfileData | null): AutopilotProfileData | null => {
    if (!profile) return null;

    const normalized = { ...profile };
    const policyJsonCache = normalized.PolicyJsonCache ?? normalized.policyJsonCache;

    if (typeof policyJsonCache === "string" && policyJsonCache.trim()) {
      try {
        const parsed = JSON.parse(policyJsonCache);
        if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) {
          Object.assign(normalized, parsed);
        }
      } catch {
        // Ignore malformed cache payload and keep original fields
      }
    }

    const aadServerData = normalized.CloudAssignedAadServerData;
    if (typeof aadServerData === "string" && aadServerData.trim()) {
      try {
        const parsed = JSON.parse(aadServerData);
        const zeroTouchConfig = parsed?.ZeroTouchConfig;
        if (!normalized.CloudAssignedTenantDomain && zeroTouchConfig?.CloudAssignedTenantDomain) {
          normalized.CloudAssignedTenantDomain = zeroTouchConfig.CloudAssignedTenantDomain;
        }
        if (normalized.CloudAssignedForcedEnrollment === undefined && zeroTouchConfig?.ForcedEnrollment !== undefined) {
          normalized.CloudAssignedForcedEnrollment = zeroTouchConfig.ForcedEnrollment;
        }
      } catch {
        // Ignore malformed nested JSON
      }
    }

    return normalized;
  };

  // Type predicate so guarded fields (e.g. PolicyDownloadDate) narrow away undefined.
  const hasValue = (value: unknown): value is NonNullable<unknown> => value !== undefined && value !== null && `${value}` !== "";

  const agentStarted = getEventData<AgentStartedData>("agent_started");
  const bootTime = getEventData<BootTimeData>("boot_time");

  const estimatedBootTime = (bootTime?.bootTimeUtc || bootTime?.bootTime)
    // Non-null: the surrounding guard proves one of the two fields is set.
    ? new Date((bootTime?.bootTimeUtc ?? bootTime?.bootTime)!)
    : null;

  const uptimeUntilEnrollment = useMemo(() => {
    // bootTime is derived from events inside the memo: the outer const is a live alias
    // into event data, which the compiler treats as maybe-mutated and would refuse to
    // memoize against (preserve-manual-memoization).
    const bootEvents = events.filter(e => e.eventType === "boot_time");
    const bootTime = (bootEvents[bootEvents.length - 1]?.data as BootTimeData | undefined) ?? null;
    if (!bootTime || events.length === 0) return null;
    const bootTimeStr = bootTime.bootTimeUtc ?? bootTime.bootTime;
    if (!bootTimeStr) return null;
    const bootTimeMs = new Date(bootTimeStr).getTime();
    if (isNaN(bootTimeMs)) return null;

    const firstEventMs = Math.min(...events.map(e => new Date(e.timestamp).getTime()));
    const diffMs = firstEventMs - bootTimeMs;

    if (diffMs >= 0) {
      const totalMinutes = Math.floor(diffMs / 60000);
      const hours = Math.floor(totalMinutes / 60);
      const minutes = totalMinutes % 60;
      return `${hours}h ${minutes}m`;
    }

    const uptimeMinutes = typeof bootTime.uptimeMinutes === 'number' ? bootTime.uptimeMinutes : null;
    if (uptimeMinutes !== null && uptimeMinutes >= 0) {
      const hours = Math.floor(uptimeMinutes / 60);
      const minutes = uptimeMinutes % 60;
      return `${hours}h ${minutes}m`;
    }

    return null;
  }, [events]);

  const osInfo = getEventData<OsInfoData>("os_info");
  const networkAdapters = getEventData<NetworkAdaptersData>("network_adapters");
  const dnsConfig = getEventData<DnsConfigData>("dns_configuration");
  const proxyConfig = getEventData<ProxyConfigData>("proxy_configuration");
  const networkInterfaceInfo = getEventData<NetworkInterfaceInfoData>("network_interface_info");
  const wifiSignalInfo = getEventData<WifiSignalInfoData>("wifi_signal_info");
  const autopilotProfile = normalizeAutopilotProfile(getEventData<AutopilotProfileData>("autopilot_profile"));
  // Explicit agent signal (new sessions) OR ProfileAvailable=0 in the cached profile
  // (also covers sessions recorded before autopilot_profile_missing existed).
  const autopilotProfileMissingEvent = getEventData("autopilot_profile_missing");
  const autopilotProfileMissing =
    autopilotProfileMissingEvent !== null ||
    (autopilotProfile !== null && `${autopilotProfile.ProfileAvailable}` === "0");
  // Windows 365 Cloud PCs have no Autopilot profile by design — session flag (covers
  // historic sessions, sticky-true) OR the event's own isCloudPc marker (newer agents).
  const profileMissingIsCloudPc =
    session?.isCloudPc === true || `${autopilotProfileMissingEvent?.isCloudPc}` === "true";
  // The device's Autopilot registration in Intune, read by the Autopilot device validation at
  // registration (server fact, not the device's own profile cache shown below it).
  const hasAutopilotRegistration = !!(
    session?.autopilotGroupTag ||
    session?.autopilotPurchaseOrderId ||
    session?.autopilotDisplayName ||
    session?.autopilotUserAssigned != null
  );
  const aadJoinStatus = getEventData("aad_join_status");
  const imeVersion = getEventData<ImeVersionData>("ime_agent_version");
  // realmjoin_detected carries the MSI-shipped build; the tray often self-updates minutes later
  // (realmjoin_autoupdate_detected). The latest auto-update is the version that ran the deployment.
  const realmJoinDetected = getEventData<RealmJoinInfoData>("realmjoin_detected");
  const realmJoinAutoUpdate = getEventData<RealmJoinAutoUpdateData>("realmjoin_autoupdate_detected");
  const realmJoinInfo: RealmJoinInfoData | null = realmJoinAutoUpdate?.newVersion
    ? { productVersion: realmJoinAutoUpdate.newVersion, releaseChannel: realmJoinAutoUpdate.releaseChannel ?? realmJoinDetected?.releaseChannel }
    : realmJoinDetected;
  const realmJoinInitialVersion =
    realmJoinAutoUpdate?.newVersion && realmJoinDetected?.productVersion && realmJoinDetected.productVersion !== realmJoinAutoUpdate.newVersion
      ? realmJoinDetected.productVersion
      : null;
  const bitLockerStatus = getEventData<BitLockerStatusData>("bitlocker_status");
  const secureBootStatus = getEventData("secureboot_status");
  const tpmStatus = getEventData<TpmStatusData>("tpm_status");
  const deviceLocation = getEventData<DeviceLocationData>("device_location");
  const hwSpec = getEventData<HwSpecData>("hardware_spec");

  // Connectivity: agent→backend measurements. Latency comes from the session row (persisted
  // at ingest from the cumulative snapshot counters); bandwidth/volume from their events.
  const bandwidthEstimate = getEventData("network_bandwidth_estimate");
  const metricsSnapshot = getEventData("agent_metrics_snapshot");
  const imeTracker = metricsSnapshot && metricsSnapshot.ime_files_tailed !== undefined ? metricsSnapshot : null;
  const patternHits = getEventData("ime_pattern_hits");
  const imeSkipCounters: Array<[string, unknown]> = [
    ["oversized lines", patternHits?.oversizedLines ?? imeTracker?.ime_oversized_lines],
    ["regex timeouts", patternHits?.regexTimeouts ?? imeTracker?.ime_regex_timeouts],
    ["budget breaks", patternHits?.lineBudgetBreaks ?? imeTracker?.ime_line_budget_breaks],
  ];
  const imeSkipParts = imeSkipCounters.filter(([, v]) => Number(v) > 0).map(([k, v]) => `${v} ${k}`);
  const imeSkips = imeSkipParts.length;
  // Log blocks a concurrent Intune process wrote over after the agent had read them, re-read by
  // the agent (agents ≥ 2.0.1458). Recovered data — shown apart from "Skipped work" on purpose.
  const imeOverwriteRewinds = patternHits?.overwriteRewinds ?? imeTracker?.ime_overwrite_rewinds;
  const imeOverwriteBytes = Number(patternHits?.overwriteBytesReprocessed ?? imeTracker?.ime_overwrite_bytes_reprocessed ?? 0);
  const apiLatencyMs = session?.avgApiLatencyMs ?? 0;
  const hasConnectivity = apiLatencyMs > 0 || bandwidthEstimate || metricsSnapshot;

  const hasData = agentStarted || bootTime || osInfo || networkAdapters || dnsConfig || proxyConfig || networkInterfaceInfo || wifiSignalInfo ||
                  autopilotProfile || aadJoinStatus || imeVersion || bitLockerStatus || secureBootStatus || deviceLocation || hwSpec || hasConnectivity;

  if (!hasData) return null;

  return (
    <div className="bg-white shadow rounded-lg p-6 mb-6">
      <button
        onClick={() => setExpanded(!expanded)}
        className="flex items-center justify-between w-full text-left"
      >
        <div className="flex items-center space-x-2">
          <svg className="w-5 h-5 text-gray-600" fill="none" viewBox="0 0 24 24" stroke="currentColor">
            <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M9 3v2m6-2v2M9 19v2m6-2v2M5 9H3m2 6H3m18-6h-2m2 6h-2M7 19h10a2 2 0 002-2V7a2 2 0 00-2-2H7a2 2 0 00-2 2v10a2 2 0 002 2zM9 9h6v6H9V9z" />
          </svg>
          <h2 className="text-xl font-semibold text-gray-900">Device Details</h2>
        </div>
        <svg className={`w-5 h-5 text-gray-400 transition-transform duration-200 ${expanded ? 'rotate-90' : ''}`} fill="none" stroke="currentColor" viewBox="0 0 24 24">
          <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M9 5l7 7-7 7" />
        </svg>
      </button>

      {expanded && (
        <div className="mt-4 flex flex-col md:flex-row gap-6">
          {/* Left Column: OS, Network, Security */}
          <div className="flex-1 flex flex-col gap-6">
            {/* OS Information */}
            {osInfo && (
              <DetailSection title="Operating System">
                {osInfo.osVersion && <DetailRow label="Version" value={osInfo.osVersion} />}
                {osInfo.displayVersion && <DetailRow label="Display Version" value={osInfo.displayVersion} />}
                {osInfo.currentBuild && osInfo.buildRevision && (
                  <DetailRow label="Build" value={`${osInfo.currentBuild}.${osInfo.buildRevision}`} />
                )}
                {osInfo.currentBuild && !osInfo.buildRevision && (
                  <DetailRow label="Build" value={osInfo.currentBuild} />
                )}
                {osInfo.edition && <DetailRow label="Edition" value={osInfo.edition} />}
                {osInfo.compositionEdition && <DetailRow label="Composition Edition" value={osInfo.compositionEdition} />}
                {osInfo.buildBranch && <DetailRow label="Build Branch" value={osInfo.buildBranch} />}
              </DetailSection>
            )}

            {/* Network */}
            {(networkAdapters || dnsConfig || proxyConfig || networkInterfaceInfo || wifiSignalInfo) && (
              <DetailSection title="Network">
                {/* Deep link to the network timeline page */}
                {session && (
                  <div className="-mt-1 mb-2">
                    <Link
                      href={networkTimelineUrl(session.sessionId, { tenantId: session.tenantId })}
                      className="text-xs text-green-700 hover:text-green-800 hover:underline inline-flex items-center gap-1"
                    >
                      <span>Network timeline</span>
                      <span aria-hidden>→</span>
                    </Link>
                  </div>
                )}
                {networkAdapters && networkAdapters.adapters && (
                  (networkAdapters.adapters as unknown[]).map((adapter, i: number) => {
                    const a = adapter as { [key: string]: unknown; macAddress?: string };
                    const { ipv4, ipv6 } = a.ipAddresses ? splitIpAddresses(a.ipAddresses as string) : { ipv4: [], ipv6: [] };
                    const hasIpv6 = ipv6.length > 0;
                    const isIpv6Shown = showIpv6[i] ?? false;

                    return (
                      <div key={i} className="mb-3 pb-3 border-b border-gray-100 last:border-b-0 last:mb-0 last:pb-0">
                        <div className="text-sm font-medium text-gray-700 mb-1">{(a.description || a.name || `Adapter ${i + 1}`) as string}</div>
                        {a.dhcpEnabled !== undefined && <DetailRow label="DHCP" value={a.dhcpEnabled ? "Enabled" : "Disabled"} />}
                        {a.macAddress && <DetailRow label="MAC" value={a.macAddress as string} />}
                        {ipv4.length > 0 && <DetailRow label="IPv4" value={ipv4.join(", ")} />}
                        {hasIpv6 && (
                          <div className="mt-1">
                            <button
                              onClick={() => setShowIpv6(prev => ({ ...prev, [i]: !isIpv6Shown }))}
                              className="text-xs text-green-700 hover:text-green-800 flex items-center space-x-1"
                            >
                              <svg className={`w-3 h-3 transition-transform duration-200 ${isIpv6Shown ? 'rotate-90' : ''}`} fill="none" stroke="currentColor" viewBox="0 0 24 24">
                                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2.5} d="M9 5l7 7-7 7" />
                              </svg>
                              <span>IPv6 ({ipv6.length})</span>
                            </button>
                            {isIpv6Shown && (
                              <div className="mt-1 pl-4 text-xs text-gray-600 space-y-0.5">
                                {ipv6.map((ip, idx) => (
                                  <div key={idx} className="font-mono">{ip}</div>
                                ))}
                              </div>
                            )}
                          </div>
                        )}
                        {dnsConfig?.dnsEntries && Array.isArray(dnsConfig.dnsEntries) && (
                          (dnsConfig.dnsEntries as unknown[])
                            .map(e => e as Record<string, unknown>)
                            .filter(entry => entry.adapter === a.description || entry.adapter === a.name)
                            .map((entry, dnsIdx: number) => (
                              <DetailRow key={`dns-${dnsIdx}`} label="DNS" value={(entry.servers || "N/A") as string} />
                            ))
                        )}
                      </div>
                    );
                  })
                )}

                {networkInterfaceInfo && networkInterfaceInfo.status !== "no_active_interface" && (
                  <div className="mt-3 pt-3 border-t border-gray-200">
                    <div className="text-sm font-medium text-gray-700 mb-1">Active Interface</div>
                    <DetailRow label="Connection" value={networkInterfaceInfo.connectionType === "WiFi" ? "WiFi" : "Ethernet"} />
                    {networkInterfaceInfo.adapterDescription && <DetailRow label="Adapter" value={networkInterfaceInfo.adapterDescription} />}
                    {networkInterfaceInfo.linkSpeedMbps !== undefined && (
                      <DetailRow label="Link Speed" value={
                        networkInterfaceInfo.linkSpeedMbps >= 1000
                          ? `${(networkInterfaceInfo.linkSpeedMbps / 1000).toFixed(1)} Gbps`
                          : `${networkInterfaceInfo.linkSpeedMbps} Mbps`
                      } />
                    )}
                    {networkInterfaceInfo.gateways && <DetailRow label="Gateway" value={networkInterfaceInfo.gateways} />}
                  </div>
                )}

                {wifiSignalInfo && (
                  <div className="mt-3 pt-3 border-t border-gray-200">
                    <div className="text-sm font-medium text-gray-700 mb-1">WiFi</div>
                    {wifiSignalInfo.wifiSsid && <DetailRow label="SSID" value={wifiSignalInfo.wifiSsid} />}
                    {wifiSignalInfo.wifiSignalPercent !== undefined && (
                      <DetailRow label="Signal" value={`${wifiSignalInfo.wifiSignalPercent}%`} />
                    )}
                    {wifiSignalInfo.wifiRadioType && <DetailRow label="Radio" value={wifiSignalInfo.wifiRadioType} />}
                    {wifiSignalInfo.wifiChannel !== undefined && <DetailRow label="Channel" value={`${wifiSignalInfo.wifiChannel}`} />}
                    {wifiSignalInfo.wifiDataLimitedReason === "location_services_off" && (
                      <div className="mt-2 text-xs text-gray-500">
                        {"Signal, radio and channel are unavailable because Location services are off on this device. Since Windows 11 24H2 those Wi-Fi details require location access, and the agent runs as SYSTEM with no way to ask for it. The SSID is unaffected. To collect the full details, enable Location services via Intune (Privacy → Let Apps Access Location → Force Allow)."}
                      </div>
                    )}
                  </div>
                )}

                {proxyConfig && (
                  <div className="mt-3 pt-3 border-t border-gray-200">
                    <div className="text-sm font-medium text-gray-700 mb-1">Proxy</div>
                    <DetailRow label="Type" value={proxyConfig.proxyType ?? proxyConfig.type ?? "Direct"} />
                    {proxyConfig.proxyServer && <DetailRow label="Server" value={proxyConfig.proxyServer} />}
                    {proxyConfig.autoConfigUrl && <DetailRow label="PAC URL" value={proxyConfig.autoConfigUrl} />}
                    {proxyConfig.winHttpProxy && <DetailRow label="WinHTTP" value={proxyConfig.winHttpProxy} />}
                  </div>
                )}
              </DetailSection>
            )}

            {/* Connectivity: agent→backend measurements collected during the enrollment */}
            {hasConnectivity && (
              <DetailSection title="Connectivity">
                {apiLatencyMs > 0 && (
                  <DetailRow
                    label="API Latency (avg)"
                    value={`${Math.round(apiLatencyMs)} ms${session?.apiRequestCount ? ` (${session.apiRequestCount} requests)` : ""}`}
                  />
                )}
                {bandwidthEstimate?.estimatedWanMbps !== undefined && (
                  <DetailRow
                    label="Est. Internet Bandwidth"
                    value={`~${bandwidthEstimate.estimatedWanMbps} Mbit/s${bandwidthEstimate.confidence ? ` (${bandwidthEstimate.confidence} confidence)` : ""}`}
                  />
                )}
                {bandwidthEstimate?.doThrottleConfigured === true && (
                  <DetailRow label="DO Throttle Policy" value="Configured (measured rate reflects the throttle)" />
                )}
                {metricsSnapshot?.net_total_bytes_up !== undefined && (
                  <DetailRow label="Telemetry Uploaded" value={formatBytesCompact(Number(metricsSnapshot.net_total_bytes_up))} />
                )}
                {/* Outbound IP is deliberately NOT rendered here — the outbound_ip trace event
                    stays available for analysis (timeline, MCP). */}
              </DetailSection>
            )}

            {/* Security */}
            {(bitLockerStatus || secureBootStatus || tpmStatus) && (
              <DetailSection title="Security">
                {secureBootStatus && (
                  <>
                    <DetailRow label="SecureBoot" value={secureBootStatus.uefiSecureBootEnabled ? "Enabled" : "Disabled"} />
                    {/* Firmware verdict (direct UEFI db read, new agents) beats the servicing
                        registry status, which only reflects the Windows Update rollout. */}
                    {secureBootStatus.uefiDbHasWindowsUefiCa2023 !== undefined ? (
                      <DetailRow
                        label="UEFI CA 2023 (firmware)"
                        value={secureBootStatus.uefiDbHasWindowsUefiCa2023 ? "Deployed" : "Missing"}
                      />
                    ) : secureBootStatus.uefiFirmwareReadStatus ? (
                      <DetailRow
                        label="UEFI CA 2023 (firmware)"
                        value={`Unknown (${secureBootStatus.uefiFirmwareReadStatus})`}
                      />
                    ) : null}
                    {secureBootStatus.uefiCA2023Status && (
                      <DetailRow label="UEFI CA 2023 (servicing)" value={`${secureBootStatus.uefiCA2023Status}`} />
                    )}
                  </>
                )}
                {tpmStatus && (
                  <>
                    <DetailRow label="TPM" value={tpmStatus.available === false ? "Not Available" : `${tpmStatus.manufacturerName ?? "Unknown"} (${tpmStatus.manufacturerVersion ?? "?"})`} />
                    {tpmStatus.specVersion && (
                      <DetailRow label="TPM Spec Version" value={tpmStatus.specVersion} />
                    )}
                  </>
                )}
                {bitLockerStatus && (
                  <>
                    <DetailRow label="BitLocker" value={bitLockerStatus.systemDriveProtected ? "Protected" : "Not Protected"} />
                    {bitLockerStatus.volumes && Array.isArray(bitLockerStatus.volumes) && bitLockerStatus.volumes.length > 0 && (
                      <div className="mt-1 text-xs text-gray-500">
                        {(bitLockerStatus.volumes as unknown[]).map((vol, i: number) => {
                          const v = vol as Record<string, unknown>;
                          return (
                          <div key={i}>
                            {v.driveLetter as string} {v.protectionStatus === "1" ? "Protected" : "Not Protected"}
                            {v.encryptionMethod !== undefined && v.encryptionMethod !== null && v.encryptionMethod !== "" && (
                              ` (Method: ${getBitLockerEncryptionMethodLabel(v.encryptionMethod)})`
                            )}
                          </div>
                          );
                        })}
                      </div>
                    )}
                  </>
                )}
              </DetailSection>
            )}
          </div>

          {/* Right Column: System, Autopilot Profile, Hardware, IME Tracker */}
          <div className="flex-1 flex flex-col gap-6">
            {/* System */}
            {(estimatedBootTime || agentStarted?.agentVersion || imeVersion || realmJoinInfo?.productVersion || aadJoinStatus?.joinType || deviceLocation?.country || deviceLocation?.Country || deviceLocation?.timezone || deviceLocation?.Timezone || deviceLocation?.asn || deviceLocation?.asOrg) && (
              <DetailSection title="System">
                {estimatedBootTime && (
                  <DetailRow label="Boot Time" value={estimatedBootTime.toLocaleString([], { dateStyle: "short", timeStyle: "medium" })} />
                )}
                {uptimeUntilEnrollment && <DetailRow label="Uptime until enrollment starts" value={uptimeUntilEnrollment} />}
                {agentStarted?.agentVersion && typeof agentStarted.agentVersion === 'string' && (() => {
                  const displayVersion = agentStarted.agentVersion.replace(/\+([0-9a-f]{7})[0-9a-f]+$/, '+$1');
                  const installedCleaned = stripGitHashSuffix(agentStarted.agentVersion);
                  const isOutdated = !!latestAgentVersion && compareVersions(installedCleaned, latestAgentVersion) < 0;
                  return (
                    <div className="flex justify-between text-xs py-0.5">
                      <span className="text-gray-500">Monitor Agent Version</span>
                      <span className="text-gray-900 font-mono ml-2 text-right break-all flex items-center justify-end gap-1" title={displayVersion}>
                        <span>{displayVersion}</span>
                        {isOutdated && (
                          <span
                            className="text-[10px] px-1.5 py-0.5 rounded-full font-medium bg-amber-100 text-amber-800 border border-amber-200"
                            title={`latest: v${latestAgentVersion}`}
                          >
                            outdated
                          </span>
                        )}
                      </span>
                    </div>
                  );
                })()}
                {imeVersion && <DetailRow label="IME Agent Version" value={imeVersion.version ?? imeVersion.agentVersion ?? "Unknown"} />}
                {realmJoinInfo?.productVersion && (
                  <DetailRow
                    label="RealmJoin Agent Version"
                    value={
                      (realmJoinInfo.releaseChannel && realmJoinInfo.releaseChannel !== "release"
                        ? `${realmJoinInfo.productVersion} (${realmJoinInfo.releaseChannel})`
                        : realmJoinInfo.productVersion!) +
                      (realmJoinInitialVersion ? ` — auto-updated from ${realmJoinInitialVersion}` : "")
                    }
                  />
                )}
                {(deviceLocation?.country || deviceLocation?.Country) && (
                  <DetailRow label="Country" value={(deviceLocation.country ?? deviceLocation.Country)!} />
                )}
                {(deviceLocation?.timezone || deviceLocation?.Timezone) && (
                  <DetailRow label="Timezone" value={(deviceLocation.timezone ?? deviceLocation.Timezone)!} />
                )}
                {(deviceLocation?.asOrg || deviceLocation?.asn) && (
                  <DetailRow label="Network" value={describeNetwork(deviceLocation.asOrg, deviceLocation.asn)} />
                )}
              </DetailSection>
            )}

            {/* Autopilot Registration (Intune) */}
            {hasAutopilotRegistration && (
              <DetailSection title="Autopilot Registration (Intune)">
                {session?.autopilotGroupTag && <DetailRow label="Group Tag" value={session.autopilotGroupTag} />}
                {session?.autopilotPurchaseOrderId && <DetailRow label="Purchase Order" value={session.autopilotPurchaseOrderId} />}
                {session?.autopilotDisplayName && <DetailRow label="Autopilot Device Name" value={session.autopilotDisplayName} />}
                {session?.autopilotUserAssigned != null && (
                  <DetailRow label="User Assigned" value={session.autopilotUserAssigned ? "Yes" : "No"} />
                )}
              </DetailSection>
            )}

            {/* Autopilot Profile */}
            {autopilotProfile && (
              <DetailSection title="Autopilot Profile">
                {autopilotProfileMissing && profileMissingIsCloudPc && (
                  <div className="my-1 rounded-md border border-blue-200 bg-blue-50 px-2.5 py-2 text-xs text-blue-800">
                    <div className="flex items-start gap-1.5">
                      <svg className="w-3.5 h-3.5 mt-0.5 flex-shrink-0" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M13 16h-1v-4h-1m1-4h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z" />
                      </svg>
                      <span>
                        <span className="font-semibold">No Autopilot profile — expected for this Cloud PC.</span>{" "}
                        Windows 365 Cloud PCs are provisioned by the Windows 365 service and do
                        not use Autopilot deployment profiles. OOBE ran as a standard Entra ID
                        join, which is the normal path for Cloud PCs.
                      </span>
                    </div>
                  </div>
                )}
                {autopilotProfileMissing && !profileMissingIsCloudPc && (
                  <div className="my-1 rounded-md border border-amber-200 bg-amber-50 px-2.5 py-2 text-xs text-amber-800">
                    <div className="flex items-start gap-1.5">
                      <svg className="w-3.5 h-3.5 mt-0.5 flex-shrink-0" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 9v2m0 4h.01M10.29 3.86L1.82 18a2 2 0 001.71 3h16.94a2 2 0 001.71-3L13.71 3.86a2 2 0 00-3.42 0z" />
                      </svg>
                      <span>
                        <span className="font-semibold">No Autopilot profile was applied during OOBE.</span>{" "}
                        The Autopilot service returned no profile for this device when OOBE ran —
                        most likely no deployment profile was assigned to the device, or the
                        assignment was still propagating (&quot;assigning&quot;) and the user went
                        through OOBE before it arrived. The enrollment therefore ran as a standard
                        Entra ID join instead of an Autopilot deployment.
                      </span>
                    </div>
                  </div>
                )}
                {hasValue(autopilotProfile.CloudAssignedTenantDomain) && <DetailRow label="Tenant Domain" value={`${autopilotProfile.CloudAssignedTenantDomain}`} />}
                {hasValue(autopilotProfile.DeploymentProfileName) && <DetailRow label="Profile Name" value={`${autopilotProfile.DeploymentProfileName}`} />}
                {hasValue(autopilotProfile.CloudAssignedTenantId) && <DetailRow label="Tenant ID" value={`${autopilotProfile.CloudAssignedTenantId}`} />}
                {hasValue(autopilotProfile.PolicyDownloadDate) && <DetailRow label="Policy Downloaded" value={new Date(autopilotProfile.PolicyDownloadDate).toLocaleString()} />}
                {hasValue(autopilotProfile.CloudAssignedOobeConfig) && (
                  <>
                    <div className="flex items-center justify-between py-1">
                      <span className="text-xs text-gray-500 min-w-[120px]">OOBE Config</span>
                      <button
                        onClick={() => setShowOobeModal(true)}
                        className="text-xs text-right text-green-700 hover:text-green-800 hover:underline cursor-pointer font-mono transition-colors"
                        title="Click to decode bitmask"
                      >
                        {`${autopilotProfile.CloudAssignedOobeConfig}`}
                        <svg className="w-3 h-3 inline ml-1 -mt-0.5" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                          <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M13 16h-1v-4h-1m1-4h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z" />
                        </svg>
                      </button>
                    </div>
                    <OobeConfigModal
                      show={showOobeModal}
                      value={Number(autopilotProfile.CloudAssignedOobeConfig)}
                      onClose={() => setShowOobeModal(false)}
                    />
                  </>
                )}
                {hasValue(autopilotProfile.ZtdRegistrationId) && <DetailRow label="ZTD Registration ID" value={`${autopilotProfile.ZtdRegistrationId}`} />}
                {hasValue(autopilotProfile.AadDeviceId) && <DetailRow label="AAD Device ID" value={`${autopilotProfile.AadDeviceId}`} />}
                {autopilotProfile.AutopilotMode !== undefined && (
                  <DetailRow label="Autopilot Mode" value={autopilotProfile.autopilotModeLabel ?? (
                    `${autopilotProfile.AutopilotMode}` === "0" ? "User Driven (0)" :
                    `${autopilotProfile.AutopilotMode}`
                  )} />
                )}
                {autopilotProfile.CloudAssignedDomainJoinMethod !== undefined && (
                  <DetailRow label="Domain Join Method" value={autopilotProfile.domainJoinMethodLabel ?? (
                    `${autopilotProfile.CloudAssignedDomainJoinMethod}` === "0" ? "Entra Join" :
                    `${autopilotProfile.CloudAssignedDomainJoinMethod}` === "1" ? "Hybrid Azure AD Join" :
                    `${autopilotProfile.CloudAssignedDomainJoinMethod}`
                  )} />
                )}
                {autopilotProfile.HybridJoinSkipDCConnectivityCheck !== undefined && (
                  <DetailRow label="Skip DC Connectivity Check" value={`${autopilotProfile.HybridJoinSkipDCConnectivityCheck}` === "1" ? "Yes" : "No"} />
                )}
                {autopilotProfile.CloudAssignedForcedEnrollment !== undefined && (
                  <DetailRow label="Forced Enrollment" value={`${autopilotProfile.CloudAssignedForcedEnrollment}` === "1" ? "Yes" : "No"} />
                )}
                {hasValue(autopilotProfile.AutopilotCreationDate) && <DetailRow label="Autopilot Created" value={new Date(autopilotProfile.AutopilotCreationDate).toLocaleString()} />}
                {hasValue(autopilotProfile.ProfileAvailable) && (
                  <DetailRow label="Profile Available" value={`${autopilotProfile.ProfileAvailable}` === "1" ? "Yes" : `${autopilotProfile.ProfileAvailable}` === "0" ? "No" : `${autopilotProfile.ProfileAvailable}`} />
                )}
              </DetailSection>
            )}

            {/* Hardware */}
            {hwSpec && (
              <DetailSection title="Hardware">
                {hwSpec.cpuName && <DetailRow label="CPU" value={String(hwSpec.cpuName)} />}
                {(hwSpec.cpuCores || hwSpec.cpuLogicalProcessors) && (
                  <DetailRow label="CPU Cores" value={`${hwSpec.cpuCores ?? '?'} cores / ${hwSpec.cpuLogicalProcessors ?? '?'} threads`} />
                )}
                {hwSpec.cpuMaxClockSpeedGHz && <DetailRow label="Max Clock" value={`${hwSpec.cpuMaxClockSpeedGHz} GHz`} />}
                {hwSpec.cpuArchitecture && <DetailRow label="Architecture" value={String(hwSpec.cpuArchitecture)} />}

                {hwSpec.ramTotalGB && (
                  <DetailRow label="RAM" value={`${hwSpec.ramTotalGB} GB${hwSpec.ramType ? ` ${hwSpec.ramType}` : ''}${hwSpec.ramSpeed ? ` @ ${hwSpec.ramSpeed} MHz` : ''}`} />
                )}
                {hwSpec.ramDimmCount !== undefined && (
                  <DetailRow label="DIMMs" value={`${hwSpec.ramDimmCount}${hwSpec.ramFormFactor ? ` (${hwSpec.ramFormFactor})` : ''}`} />
                )}

                {hwSpec.disks && Array.isArray(hwSpec.disks) && (hwSpec.disks as unknown[]).map((disk, i: number) => {
                  const d = disk as Record<string, unknown>;
                  return (
                  <DetailRow key={`disk-${i}`} label={hwSpec.disks!.length > 1 ? `Disk ${i + 1}` : 'Disk'} value={`${d.model || 'Unknown'}${d.sizeGB ? ` (${d.sizeGB} GB)` : ''}${d.mediaType && d.mediaType !== 'Unknown' ? ` — ${d.mediaType}` : ''}`} />
                  );
                })}
                {hwSpec.systemDriveFreeGB !== undefined && hwSpec.systemDriveTotalGB !== undefined && (
                  <DetailRow label="C: Free Space" value={`${hwSpec.systemDriveFreeGB} / ${hwSpec.systemDriveTotalGB} GB`} />
                )}

                {hwSpec.biosVersion && <DetailRow label="BIOS" value={String(hwSpec.biosVersion)} />}
                {hwSpec.biosReleaseDate && <DetailRow label="BIOS Date" value={String(hwSpec.biosReleaseDate)} />}
                {hwSpec.smbiosVersion && <DetailRow label="SMBIOS" value={String(hwSpec.smbiosVersion)} />}

                {hwSpec.batteryPresent === true && (
                  <>
                    {hwSpec.batteryHealthPercent !== undefined && (
                      <DetailRow label="Battery Health" value={`${Math.min(100, Number(hwSpec.batteryHealthPercent))}%`} />
                    )}
                    {hwSpec.batteryDesignCapacityMWh && hwSpec.batteryFullChargeCapacityMWh && (
                      <DetailRow label="Battery Capacity" value={`${hwSpec.batteryFullChargeCapacityMWh} / ${hwSpec.batteryDesignCapacityMWh} mWh`} />
                    )}
                    {hwSpec.batteryChargePercent !== undefined && (
                      <DetailRow label="Battery Charge" value={`${hwSpec.batteryChargePercent}%`} />
                    )}
                  </>
                )}
                {hwSpec.batteryPresent === false && <DetailRow label="Battery" value="Not present (Desktop)" />}

                {hwSpec.gpus && Array.isArray(hwSpec.gpus) && (hwSpec.gpus as unknown[]).map((gpu, i: number) => {
                  const g = gpu as Record<string, unknown>;
                  return (
                  <DetailRow key={`gpu-${i}`} label={hwSpec.gpus!.length > 1 ? `GPU ${i + 1}` : 'GPU'} value={`${g.name || 'Unknown'}${g.adapterRAMGB ? ` (${g.adapterRAMGB} GB)` : ''}`} />
                  );
                })}
              </DetailSection>
            )}

            {/* IME log tracker health: queue depth + skip counters from the periodic snapshot,
                session totals from the terminal ime_pattern_hits event. Skip counters are
                expected to be 0 — any other value is a reason to look at the client log. */}
            {(imeTracker || patternHits) && (
              <DetailSection title="IME Tracker">
                {imeTracker?.ime_files_tailed !== undefined && (
                  <DetailRow label="Log files tailed" value={String(imeTracker.ime_files_tailed)} />
                )}
                {imeTracker?.ime_backlog_bytes !== undefined && (
                  <DetailRow label="Unread backlog" value={Number(imeTracker.ime_backlog_bytes) > 0 ? formatBytesCompact(Number(imeTracker.ime_backlog_bytes)) : "0 (caught up)"} />
                )}
                {(patternHits?.linesRead ?? imeTracker?.ime_lines_read) !== undefined && (
                  <DetailRow label="Lines read" value={Number(patternHits?.linesRead ?? imeTracker?.ime_lines_read).toLocaleString()} />
                )}
                {(patternHits?.entriesMatched ?? imeTracker?.ime_entries_matched) !== undefined && (
                  <DetailRow label="Pattern matches" value={Number(patternHits?.entriesMatched ?? imeTracker?.ime_entries_matched).toLocaleString()} />
                )}
                {patternHits?.matchedPatterns !== undefined && patternHits?.patternCount !== undefined && (
                  <DetailRow label="Patterns matched" value={`${patternHits.matchedPatterns} / ${patternHits.patternCount}`} />
                )}
                <DetailRow
                  label="Skipped work"
                  value={imeSkips > 0 ? imeSkipParts.join(", ") : "none"}
                  title={imeSkips > 0
                    ? "Matching was cut short on some log lines — pattern coverage may be incomplete for this session. Nothing to fix on your side; use Report Session if the stats look wrong."
                    : undefined}
                />
                {imeOverwriteRewinds !== undefined && (
                  <DetailRow
                    label="Overwritten log blocks recovered"
                    value={Number(imeOverwriteRewinds) > 0
                      ? `${Number(imeOverwriteRewinds)}${imeOverwriteBytes > 0 ? ` (${formatBytesCompact(imeOverwriteBytes)} re-read)` : ""}`
                      : "none"}
                    title={Number(imeOverwriteRewinds) > 0
                      ? "Intune processes wrote over log lines the agent had already read; the agent re-read them, so script results and exit codes in those blocks are complete. Nothing to fix on your side."
                      : undefined}
                  />
                )}
                {(patternHits?.unanchoredPatterns ?? imeTracker?.ime_unanchored_patterns) !== undefined && Number(patternHits?.unanchoredPatterns ?? imeTracker?.ime_unanchored_patterns) > 0 && (
                  <DetailRow label="Unanchored patterns" value={String(patternHits?.unanchoredPatterns ?? imeTracker?.ime_unanchored_patterns)} />
                )}
              </DetailSection>
            )}
          </div>
        </div>
      )}
    </div>
  );
}

function DetailSection({ title, children }: { title: string; children: React.ReactNode }) {
  return (
    <div className="border border-gray-200 rounded-lg p-3">
      <h3 className="text-sm font-semibold text-gray-700 mb-2 border-b border-gray-100 pb-1">{title}</h3>
      <div>{children}</div>
    </div>
  );
}

function formatBytesCompact(bytes: number): string {
  if (!bytes || bytes <= 0 || isNaN(bytes)) return "—";
  if (bytes >= 1024 * 1024 * 1024) return `${(bytes / 1024 / 1024 / 1024).toFixed(1)} GB`;
  if (bytes >= 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
  return `${(bytes / 1024).toFixed(0)} KB`;
}

function DetailRow({ label, value, title }: { label: string; value: string; title?: string }) {
  return (
    <div className="flex justify-between text-xs py-0.5">
      <span className="text-gray-500">{label}</span>
      <span className="text-gray-900 font-mono ml-2 text-right break-all" title={title ?? value}>{value}</span>
    </div>
  );
}
