/**
 * Shared test factories for wire-shaped fixtures.
 *
 * The wire types (lib/generated/wire-types.generated.ts) carry the exact C# optionality —
 * plain-`bool`/`int` fields are required, so hand-built object literals in tests broke
 * on every contract change. Build fixtures through these factories instead and only
 * spell out the fields the test is actually about.
 *
 * Object.assign (not object spread) applies the overrides: spreading a Partial<T>
 * re-widens every property to `T | undefined`, while Object.assign keeps the full
 * wire type AND still lets a test force `data: undefined` at runtime to probe
 * legacy-payload tolerance.
 */
import type { EnrollmentEvent, RuleResult, Session } from "@/types";
import type { GlobalAverages, LocationMetrics } from "@/lib/generated/wire-types.generated";

export function makeSession(overrides: Partial<Session> = {}): Session {
  return Object.assign(
    {
      sessionId: "session-1",
      tenantId: "tenant-1",
      serialNumber: "SN-0001",
      deviceName: "TEST-DEVICE",
      manufacturer: "",
      model: "",
      startedAt: "2026-08-28T10:00:00Z",
      currentPhase: 0,
      currentPhaseDetail: "",
      status: "InProgress" as const,
      failureReason: "",
      failureSource: "",
      reconcileReason: "",
      espSoftFailure: false,
      completionSource: "",
      validatedBy: "",
      eventCount: 0,
      enrollmentType: "v1",
      diagnosticsBlobName: "",
      isPreProvisioned: false,
      isHybridJoin: false,
      isSelfDeployingProfile: false,
      isCloudPc: false,
      osName: "",
      osBuild: "",
      osDisplayVersion: "",
      osEdition: "",
      osLanguage: "",
      isUserDriven: true,
      agentVersion: "",
      imeAgentVersion: "",
      geoCountry: "",
      geoRegion: "",
      geoCity: "",
      geoLoc: "",
      geoAsn: "",
      geoAsOrg: "",
      platformScriptCount: 0,
      remediationScriptCount: 0,
      rebootCount: 0,
      excessiveEventsAlerted: false,
      pendingActionsJson: "",
      failureSnapshotJson: "",
      deletionState: "",
    },
    overrides,
  );
}

export function makeEvent(overrides: Partial<EnrollmentEvent> = {}): EnrollmentEvent {
  return Object.assign(
    {
      eventId: "evt-1",
      sessionId: "session-1",
      timestamp: "2026-08-28T10:00:00Z",
      eventType: "info_event",
      severity: "Info",
      source: "Test",
      phase: 0,
      phaseName: "",
      message: "",
      data: {} as Record<string, unknown>,
      sequence: 1,
      timestampClamped: false,
      rowKey: "",
    },
    overrides,
  );
}

export function makeRuleResult(overrides: Partial<RuleResult> = {}): RuleResult {
  return Object.assign(
    {
      resultId: "result-1",
      sessionId: "session-1",
      tenantId: "tenant-1",
      ruleId: "ANALYZE-TEST-001",
      ruleTitle: "Test rule",
      severity: "warning",
      category: "apps",
      confidenceScore: 80,
      explanation: "",
      remediation: [],
      relatedDocs: [],
      matchedConditions: {} as Record<string, unknown>,
      detectedAt: "2026-10-13T14:45:00Z",
      isInterim: false,
    },
    overrides,
  );
}

export function makeLocationMetrics(overrides: Partial<LocationMetrics> = {}): LocationMetrics {
  return Object.assign(
    {
      locationKey: "Berlin, DE",
      country: "DE",
      region: "BE",
      city: "Berlin",
      loc: "52.52,13.40",
      sessionCount: 10,
      succeeded: 8,
      failed: 2,
      successRate: 80,
      avgDurationMinutes: 50,
      medianDurationMinutes: 48,
      p95DurationMinutes: 70,
      avgAppCount: 12,
      minutesPerApp: 4,
      appLoadScore: 100,
      avgThroughputBytesPerSec: 1024 * 1024,
      totalDownloadBytes: 0,
      durationVsGlobalPct: 0,
      throughputVsGlobalPct: 0,
      avgApiLatencyMs: 300,
      medianApiLatencyMs: 300,
      apiLatencySessionCount: 5,
      apiLatencyVsGlobalPct: 0,
      isOutlier: false,
      doSessionCount: 5,
      avgDoPercentPeerCaching: 30,
      totalDoBytesFromPeers: 0,
      totalDoBytesFromHttp: 0,
      totalDoBytesFromLanPeers: 0,
      totalDoBytesFromGroupPeers: 0,
      totalDoBytesFromInternetPeers: 0,
      totalDoBytesFromLinkLocalPeers: 0,
      totalDoBytesFromCacheServer: 0,
    },
    overrides,
  );
}

export function makeGlobalAverages(overrides: Partial<GlobalAverages> = {}): GlobalAverages {
  return Object.assign(
    {
      avgDurationMinutes: 100,
      medianDurationMinutes: 95,
      avgMinutesPerApp: 5,
      avgThroughputBytesPerSec: 1024 * 1024,
      stdDevDurationMinutes: 20,
      avgApiLatencyMs: 250,
      medianApiLatencyMs: 250,
      avgDoPercentPeerCaching: 20,
      totalDoBytesFromPeers: 0,
      totalDoBytesFromHttp: 0,
    },
    overrides,
  );
}
