"use client";

import { useMemo } from "react";
import { EnrollmentEvent, Session } from "@/types";
import { V1_PHASE_NAMES, V2_PHASE_NAMES, V1_PHASE_ORDER, V2_PHASE_ORDER } from "../lib/phaseConstants";
import { detectSkipUserStatusPage } from "../lib/espConfig";
import { computeWhiteGloveDurations, computeWhiteGloveSplitSequence, groupEventsByPhase } from "../lib/eventHelpers";
import type { WhiteGloveDurations } from "../lib/eventHelpers";
import { enrollmentWindowOf, sumStandbySeconds } from "@/lib/standby";
import { deriveOsUpdateLive, type OsUpdateLiveFacts } from "@/lib/osUpdateLive";
import { deriveRealmJoinFacts, type RealmJoinFacts } from "../lib/realmJoinStep";

interface PhaseGrouping {
  eventsByPhase: Record<string, EnrollmentEvent[]>;
  orderedPhases: string[];
}

export interface UseSessionDerivedDataReturn {
  filteredEvents: EnrollmentEvent[];
  appSummaryStats: {
    totalApps: number; completedApps: number; downloading: number; installing: number;
    installed: number; skipped: number; failed: number; pending: number; likelyStuck: number;
  } | null;
  ntpOffset: { offsetSeconds: number; ntpServer: string | undefined } | null;
  configMgrDetected: {
    ccmVersion: string | undefined; ccmServiceState: string | undefined;
    siteCode: string | undefined; confidenceScore: number;
  } | null;
  isGatherRulesSession: boolean;
  gatherRulesSucceeded: boolean;
  displayStatus: string;
  enrollmentDurationFromEvents: string | null;
  lastObservedAtMs: number | null;
  /** When the server last received anything from the agent. Server clock, unlike lastObservedAtMs. */
  lastIngestAtMs: number | null;
  standbySeconds: number | null;
  /** The OOBE quality update of a running session (null otherwise); its label depends on the clock. */
  osUpdateLive: OsUpdateLiveFacts | null;
  /** RealmJoin in this session, when the agent found it. */
  realmJoinFacts: RealmJoinFacts | null;
  phaseNamesMap: Record<number, string>;
  phaseOrder: string[];
  isSkipUserStatusPage: boolean;
  isWhiteGloveSession: boolean;
  whiteGloveSplitSequence: number;
  preProvEvents: EnrollmentEvent[];
  userEnrollEvents: EnrollmentEvent[];
  whiteGloveDurations: WhiteGloveDurations;
  eventsByPhase: Record<string, EnrollmentEvent[]>;
  orderedPhases: string[];
  preProvGrouped: PhaseGrouping;
  userEnrollGrouped: PhaseGrouping;
}

/**
 * Pure derivations on top of events + session + severityFilters.
 * All useMemo — no side effects. Keeps page.tsx render body lean and
 * makes these derivations testable in isolation.
 */
export function useSessionDerivedData(
  events: EnrollmentEvent[],
  session: Session | null,
  severityFilters: Set<string>,
): UseSessionDerivedDataReturn {
  // Filter events by severity for the timeline.
  // Trace events are always excluded — they are for backend-side auditing only.
  const filteredEvents = useMemo(
    () => events.filter(e => e.severity !== "Trace" && severityFilters.has(e.severity)),
    [events, severityFilters]
  );

  // Extract latest app_tracking_summary state-breakdown for progress headers.
  // Schema is the flat V1 shape — see AppTrackingSummaryBuilder.cs for the contract.
  // Known legacy limitation: on sessions recorded by agents without the tracker-level
  // historic-replay guard, the snapshot may count apps replayed from a previous
  // enrollment's IME log — accepted; fixed agents keep replayed apps out of the summary
  // at the source (ImeLogTracker AppMutatingActions guard).
  const appSummaryStats = useMemo(() => {
    const summaryEvents = events.filter(e => e.eventType === "app_tracking_summary");
    if (summaryEvents.length === 0) return null;
    const latest = summaryEvents[summaryEvents.length - 1];
    // Flat V1 summary schema; counters are serialized as strings on the wire.
    const d = latest.data as Record<string, string | undefined> | undefined;
    if (!d) return null;
    return {
      totalApps: parseInt(d.totalApps ?? "0", 10),
      completedApps: parseInt(d.completedApps ?? "0", 10),
      downloading: parseInt(d.downloading ?? "0", 10),
      installing: parseInt(d.installing ?? "0", 10),
      installed: parseInt(d.installed ?? "0", 10),
      skipped: parseInt(d.skipped ?? "0", 10),
      failed: parseInt(d.failed ?? "0", 10),
      pending: parseInt(d.pending ?? "0", 10),
      // c117946b debrief (2026-05-12) — subset of `failed` whose failureType is
      // `esp_apps_timeout`; rendered separately by InstallProgress so the user
      // sees confirmed failures and ESP-timeout-induced presumptions side by side.
      likelyStuck: parseInt(d.likelyStuck ?? "0", 10),
      // Names of apps the tracker knows about that have not produced any install/download
      // event yet — the only way the progress panels can render the "missing" rows that
      // make their "X of Y" headers add up (session 502274b4: Windows Media Player).
      pendingNames: Array.isArray(d.pendingNames)
        ? (d.pendingNames as unknown[]).filter((n): n is string => typeof n === "string")
        : [],
    };
  }, [events]);

  // Extract NTP offset from the first ntp_time_check event (if present)
  const ntpOffset = useMemo(() => {
    const ntpEvent = events.find(e => e.eventType === "ntp_time_check");
    if (!ntpEvent?.data?.offsetSeconds) return null;
    return {
      offsetSeconds: ntpEvent.data.offsetSeconds as number,
      ntpServer: ntpEvent.data.ntpServer as string | undefined,
    };
  }, [events]);

  // Latest ConfigMgr client detection — the agent reports again when the client's state changes.
  // Only show badge when confidence >= 50 (directory-only is too weak).
  // Default to 100 for backward compat with old agent events that lack confidenceScore.
  const configMgrDetected = useMemo(() => {
    const detections = events.filter(e => e.eventType === "configmgr_client_detected");
    const evt = detections[detections.length - 1];
    if (!evt?.data) return null;
    const confidence = (evt.data.confidenceScore as number) ?? 100;
    if (confidence < 50) return null;
    return {
      ccmVersion: evt.data.ccmVersion as string | undefined,
      ccmServiceState: evt.data.ccmServiceState as string | undefined,
      siteCode: evt.data.siteCode as string | undefined,
      confidenceScore: confidence,
    };
  }, [events]);

  const isGatherRulesSession = session?.enrollmentType === "gather_rules";
  // For gather_rules sessions: if the completed event is present, derive status as Succeeded
  // (the backend never sets this status automatically for one-shot gather runs).
  const gatherRulesSucceeded = isGatherRulesSession &&
    events.some(e => e.eventType === "gather_rules_collection_completed");
  const displayStatus = gatherRulesSucceeded ? "Succeeded" : (session?.status ?? "");

  // Calculate enrollment duration from events (first event → enrollment_complete or last event)
  // More accurate than session.durationSeconds which is based on registration StartedAt.
  // System-timeline-watcher rows (clock steps, sleep episodes) are excluded: they are
  // backfilled from the Windows event log with original timestamps up to 24h before the
  // agent started — environment observation, not enrollment activity — and would drag the
  // start toward pre-enrollment OOBE idle time (mirrors the backend anchor eligibility;
  // field case d0c5b672).
  const enrollmentWindow = useMemo(() => enrollmentWindowOf(events), [events]);

  const enrollmentDurationFromEvents = useMemo(() => {
    if (!enrollmentWindow) return null;
    const durationSec = Math.round((enrollmentWindow.endMs - enrollmentWindow.startMs) / 1000);
    if (durationSec < 60) return `${durationSec}s`;
    if (durationSec < 3600) return `${Math.floor(durationSec / 60)}m ${durationSec % 60}s`;
    return `${Math.floor(durationSec / 3600)}h ${Math.floor((durationSec % 3600) / 60)}m`;
  }, [enrollmentWindow]);

  // Last moment the agent reported anything — the end of the observation window, in the
  // device clock frame the event timestamps share. Deliberately NOT the enrollment duration
  // above: that stops at enrollment_complete, while apps keep installing after the verdict
  // for as long as the agent still watches. `session.lastEventAt` is the server-tracked
  // maximum over every event; the loaded events are the fallback for rows predating it.
  const sessionLastEventAt = session?.lastEventAt ?? null;
  const lastObservedAtMs = useMemo(() => {
    const fromSession = sessionLastEventAt ? new Date(sessionLastEventAt).getTime() : NaN;
    if (Number.isFinite(fromSession)) return fromSession;
    let max: number | null = null;
    for (const e of events) {
      if (e.source === "SystemTimelineWatcher") continue;
      const t = new Date(e.timestamp).getTime();
      if (Number.isFinite(t) && (max === null || t > max)) max = t;
    }
    return max;
  }, [events, sessionLastEventAt]);

  // The session row is not refreshed with every event, the event's own receipt time is.
  const sessionLastIngestAt = session?.lastIngestAt ?? null;
  const lastIngestAtMs = useMemo(() => {
    const fromSession = sessionLastIngestAt ? new Date(sessionLastIngestAt).getTime() : NaN;
    let max: number | null = Number.isFinite(fromSession) ? fromSession : null;
    for (const e of events) {
      if (!e.receivedAt) continue;
      const t = new Date(e.receivedAt).getTime();
      if (Number.isFinite(t) && (max === null || t > max)) max = t;
    }
    return max;
  }, [events, sessionLastIngestAt]);

  // The OOBE quality update while the session runs — the live counterpart of the time
  // attribution's os_update / awaiting_sign_in segments, which exist only once it ended.
  const sessionStatus = session?.status;
  const sessionStartedAt = session?.startedAt;
  const sessionResumedAt = session?.resumedAt;
  const sessionIsPreProvisioned = session?.isPreProvisioned;
  const osUpdateLive = useMemo(
    () => deriveOsUpdateLive(events, {
      status: sessionStatus,
      startedAt: sessionStartedAt,
      resumedAt: sessionResumedAt,
      isPreProvisioned: sessionIsPreProvisioned,
    }),
    [events, sessionStatus, sessionStartedAt, sessionResumedAt, sessionIsPreProvisioned],
  );

  const realmJoinFacts = useMemo(() => deriveRealmJoinFacts(events), [events]);

  const phaseNamesMap = session?.enrollmentType === "v2" ? V2_PHASE_NAMES : V1_PHASE_NAMES;
  const phaseOrder = session?.enrollmentType === "v2" ? V2_PHASE_ORDER : V1_PHASE_ORDER;

  const isSkipUserStatusPage = useMemo(
    () => detectSkipUserStatusPage(events, session?.enrollmentType),
    [events, session?.enrollmentType],
  );

  // Detect WhiteGlove session and find the split point
  const isWhiteGloveSession = session?.isPreProvisioned === true ||
    events.some(e => e.eventType === "whiteglove_complete");

  const whiteGloveSplitSequence = useMemo(() => {
    if (!isWhiteGloveSession) return -1;
    return computeWhiteGloveSplitSequence(events);
  }, [events, isWhiteGloveSession]);

  // For WhiteGlove sessions: split filtered events into pre-provisioning and user-enrollment parts.
  // Events are assigned purely by sequence number — no special-casing for whiteglove_complete.
  // In the race-condition case (Windows writes the WhiteGlove success event after the reboot),
  // whiteglove_complete naturally lands in the user-enrollment part, preserving chronological order.
  // When no split point exists yet (pre-provisioning still in progress), all events belong to Part 1.
  const preProvEvents = useMemo(() => {
    if (!isWhiteGloveSession) return [] as EnrollmentEvent[];
    if (whiteGloveSplitSequence < 0) return filteredEvents;
    return filteredEvents.filter(e => e.sequence <= whiteGloveSplitSequence);
  }, [filteredEvents, isWhiteGloveSession, whiteGloveSplitSequence]);

  const userEnrollEvents = useMemo(() => {
    if (!isWhiteGloveSession || whiteGloveSplitSequence < 0) return [] as EnrollmentEvent[];
    return filteredEvents.filter(e => e.sequence > whiteGloveSplitSequence);
  }, [filteredEvents, isWhiteGloveSession, whiteGloveSplitSequence]);

  // Compute per-block durations for WhiteGlove sessions (using unfiltered events for accuracy).
  // Duration 1 = pre-provisioning, Duration 2 = user enrollment, combined = D1 + D2 (pause excluded).
  const whiteGloveDurations = useMemo<WhiteGloveDurations>(() => {
    if (!isWhiteGloveSession) {
      return { preProvDuration: null, userEnrollDuration: null, combinedDuration: null, preProvWindowMs: null, userEnrollWindowMs: null };
    }
    return computeWhiteGloveDurations(events, whiteGloveSplitSequence, session?.startedAt);
  }, [events, isWhiteGloveSession, whiteGloveSplitSequence, session?.startedAt]);

  // Sleep/standby seconds inside the span(s) the Duration cell is measured over
  // (system_sleep_episode ground truth): the two WhiteGlove parts when the card shows the
  // combined WhiteGlove duration (the shelf pause between them contributes nothing), otherwise
  // the enrollment window above. The wall-clock duration deliberately keeps the pause — this
  // number tells the story next to it ("1h 20m, 56m of it standby") and, clipped to the same
  // spans, agrees with the time-attribution chip; sleep after the verdict is not enrollment time.
  const standbySeconds = useMemo(() => {
    const windows = isWhiteGloveSession && whiteGloveDurations.combinedDuration
      ? [whiteGloveDurations.preProvWindowMs, whiteGloveDurations.userEnrollWindowMs].filter((w): w is NonNullable<typeof w> => w !== null)
      : enrollmentWindow ? [enrollmentWindow] : null;
    return sumStandbySeconds(events, windows);
  }, [events, enrollmentWindow, isWhiteGloveSession, whiteGloveDurations]);

  // Group events by phase — single timeline for normal sessions, two groups for WhiteGlove
  const { eventsByPhase, orderedPhases } = useMemo(() => {
    if (isWhiteGloveSession) return { eventsByPhase: {} as Record<string, EnrollmentEvent[]>, orderedPhases: [] as string[] };
    return groupEventsByPhase(filteredEvents, phaseNamesMap, phaseOrder, { preventPhaseRegression: true });
  }, [filteredEvents, isWhiteGloveSession, phaseNamesMap, phaseOrder]);

  const preProvGrouped = useMemo(() =>
    isWhiteGloveSession && preProvEvents.length > 0
      ? groupEventsByPhase(preProvEvents, phaseNamesMap, phaseOrder, { preventPhaseRegression: true })
      : { eventsByPhase: {} as Record<string, EnrollmentEvent[]>, orderedPhases: [] as string[] },
    [preProvEvents, isWhiteGloveSession, phaseNamesMap, phaseOrder]
  );

  const userEnrollGrouped = useMemo(() =>
    isWhiteGloveSession && userEnrollEvents.length > 0
      ? groupEventsByPhase(userEnrollEvents, phaseNamesMap, phaseOrder, { preventPhaseRegression: true })
      : { eventsByPhase: {} as Record<string, EnrollmentEvent[]>, orderedPhases: [] as string[] },
    [userEnrollEvents, isWhiteGloveSession, phaseNamesMap, phaseOrder]
  );

  return {
    filteredEvents,
    appSummaryStats,
    ntpOffset,
    configMgrDetected,
    isGatherRulesSession: !!isGatherRulesSession,
    gatherRulesSucceeded: !!gatherRulesSucceeded,
    displayStatus,
    enrollmentDurationFromEvents,
    lastObservedAtMs,
    lastIngestAtMs,
    standbySeconds,
    osUpdateLive,
    realmJoinFacts,
    phaseNamesMap,
    phaseOrder,
    isSkipUserStatusPage,
    isWhiteGloveSession,
    whiteGloveSplitSequence,
    preProvEvents,
    userEnrollEvents,
    whiteGloveDurations,
    eventsByPhase,
    orderedPhases,
    preProvGrouped,
    userEnrollGrouped,
  };
}
