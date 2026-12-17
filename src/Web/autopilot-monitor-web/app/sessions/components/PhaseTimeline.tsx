"use client";

import React, { useMemo } from "react";
import { EnrollmentEvent } from "@/types";
import { REALMJOIN_STEP_ID, resolvePhaseLayout, withRealmJoinStep } from "../lib/phaseConstants";
import type { RealmJoinStep, RealmJoinStepState } from "../lib/realmJoinStep";
import { summarizeEventsByPhase } from "./phaseEventSummary";

interface PhaseTimelineProps {
  currentPhase: number;
  completedPhases: number[];
  events?: EnrollmentEvent[];
  sessionStatus?: string;
  enrollmentType?: string;
  isPreProvisioned?: boolean;
  isSkipUserStatusPage?: boolean;
  onPhaseClick?: (phaseName: string) => void;
  /** RealmJoin's step, in sessions where the agent found RealmJoin; it sits right before Finalizing. */
  realmJoin?: RealmJoinStep | null;
}

/** The line that names how RealmJoin's step ended, where it did not simply finish. */
const REALMJOIN_END_LABEL: Partial<Record<RealmJoinStepState, { text: string; className: string }>> = {
  first_deployment_incomplete: { text: 'Incomplete', className: 'text-amber-700' },
  timed_out: { text: 'Did not finish', className: 'text-amber-700' },
  unknown: { text: 'No end reported', className: 'text-gray-500' },
};

export default function PhaseTimeline({ currentPhase, completedPhases, events = [], sessionStatus, enrollmentType, isPreProvisioned, isSkipUserStatusPage, onPhaseClick, realmJoin = null }: PhaseTimelineProps) {
  const layout = resolvePhaseLayout({ enrollmentType, isSkipUserStatusPage, isPreProvisioned });
  const { useSkipLayout, skippedPhaseIds } = layout;
  const phases = realmJoin ? withRealmJoinStep(layout.phases) : layout.phases;
  const realmJoinIndex = phases.findIndex(p => p.id === REALMJOIN_STEP_ID);
  // Windows setup was done when RealmJoin's step began: the steps before it end there, however
  // late their own events run, and the step after them is RealmJoin's.
  const realmJoinBeginMs = realmJoin?.beginMs ?? null;
  // While RealmJoin holds the session, every step before it is done and every step after it waits.
  const realmJoinHolds = realmJoin?.state === 'waiting' || realmJoin?.state === 'running';

  // One pass over the list per change of `events`: first/last timestamps, live activity and the
  // WhiteGlove signals per phase. Every per-phase helper below is a lookup into this.
  const phaseSummary = useMemo(() => summarizeEventsByPhase(events), [events]);

  // Derive current activity for the active phase from events
  const getCurrentActivity = (phaseId: number): string | null => {
    if (sessionStatus === 'Succeeded' || sessionStatus === 'Failed') return null;
    if (phaseId !== effectiveCurrentPhase) return null;
    return phaseSummary.byPhase.get(phaseId)?.currentActivity ?? null;
  };

  // Helper: get first/last event timestamp for a phase
  const getFirstEventTime = (phaseId: number): number | null =>
    phaseSummary.byPhase.get(phaseId)?.firstMs ?? null;
  const getLastEventTime = (phaseId: number): number | null =>
    phaseSummary.byPhase.get(phaseId)?.lastMs ?? null;

  const formatDuration = (ms: number): string | null => {
    const durationSec = Math.round(ms / 1000);
    if (durationSec < 5) return null;
    if (durationSec < 60) return `${durationSec}s`;
    if (durationSec < 3600) return `${Math.floor(durationSec / 60)}m ${durationSec % 60}s`;
    return `${Math.floor(durationSec / 3600)}h ${Math.floor((durationSec % 3600) / 60)}m`;
  };

  // The start of Finalizing as the end of the phases before it — RealmJoin's step when there is one.
  const getNextStepStart = (phaseId: number): number | null =>
    phaseId === 6 && realmJoinBeginMs !== null ? realmJoinBeginMs : getFirstEventTime(phaseId);

  const capAtRealmJoin = (phaseId: number, end: number | null): number | null =>
    end !== null && realmJoinBeginMs !== null && phaseIndex(phaseId) < realmJoinIndex ? Math.min(end, realmJoinBeginMs) : end;

  // Calculate phase durations using phase-transition timestamps
  // Parent phases (Device Setup, Account Setup) span until the next major phase starts
  // Sub-phases (Apps Device, Apps User) show only their own event range
  const getPhaseDuration = (phaseId: number): string | null => {
    const isV2 = enrollmentType === "v2";

    // No timing for Start and Device Preparation (agent not active yet)
    if (phaseId === 0 || phaseId === 1) return null;
    // No timing for Complete
    if (phaseId === 7) return null;

    if (isV2) {
      // V2: simpler phases — no sub-phase nesting
      // Phase 3 (App Installation): first phase 3 event → first phase 6 event (or last phase 3)
      // Phase 6 (Finalizing): first phase 6 event → first phase 7 event (or last phase 6)
      const start = getFirstEventTime(phaseId);
      if (!start) return null;

      const nextPhaseMap: Record<number, number> = { 3: 6, 6: 7 };
      const nextPhase = nextPhaseMap[phaseId];
      const end = capAtRealmJoin(phaseId, (nextPhase !== undefined ? getNextStepStart(nextPhase) : null) ?? getLastEventTime(phaseId));
      if (!end || end <= start) return null;

      return formatDuration(end - start);
    }

    const start = getFirstEventTime(phaseId);
    if (!start) return null;

    let end: number | null = null;

    if (useSkipLayout) {
      // V1 SkipUser: Device Setup(2) → Apps Device(3) → [AccountSetup(4) skipped] →
      // [AppsUser(5) skipped] → Finalizing(6) → Complete(7).
      // AccountSetup/AppsUser render as 'skipped' so no duration is shown for them.
      switch (phaseId) {
        case 2: // Device Setup → ends when Finalizing Setup starts
          end = getNextStepStart(6) ?? getLastEventTime(3) ?? getLastEventTime(2);
          break;
        case 3: // Apps (Device) — sub-phase, own event range
          end = getLastEventTime(3);
          break;
        case 6: // Finalizing Setup → ends when Complete starts (AppsUser is skipped)
          end = getFirstEventTime(7) ?? getLastEventTime(6);
          break;
        default:
          end = getLastEventTime(phaseId);
          break;
      }
    } else {
      // V1 normal phase-transition-based durations:
      // Device Setup (2): first phase 2 → first phase 4 (includes Apps Device sub-phase)
      // Apps Device (3): first phase 3 → last phase 3 (sub-phase only)
      // Account Setup (4): first phase 4 → first phase 6 (includes Apps User sub-phase)
      // Apps User (5): first phase 5 → last phase 5 (sub-phase only)
      // Finalizing (6): first phase 6 → first phase 7 (or last phase 6)
      switch (phaseId) {
        case 2: // Device Setup → ends when Account Setup starts
          end = getFirstEventTime(4) ?? getLastEventTime(3) ?? getLastEventTime(2);
          break;
        case 3: // Apps (Device) — sub-phase, own event range
          end = getLastEventTime(3);
          break;
        case 4: // Account Setup → ends when Finalizing starts
          end = getNextStepStart(6) ?? getLastEventTime(5) ?? getLastEventTime(4);
          break;
        case 5: // Apps (User) — sub-phase, own event range
          end = getLastEventTime(5);
          break;
        case 6: // Finalizing → ends when Complete starts
          end = getFirstEventTime(7) ?? getLastEventTime(6);
          break;
        default:
          end = getLastEventTime(phaseId);
          break;
      }
    }

    end = capAtRealmJoin(phaseId, end);
    if (!end || end <= start) return null;
    return formatDuration(end - start);
  };

  // Check if a phase is a sub-phase (Apps Device / Apps User in V1)
  // When SkipUserStatusPage: only Apps Device (3) is a sub-phase — Apps User (5) is top-level
  // since there is no Account Setup parent phase.
  const isSubPhase = (phaseId: number): boolean => {
    if (enrollmentType === "v2") return false;
    if (useSkipLayout) return phaseId === 3;
    return phaseId === 3 || phaseId === 5;
  };

  // WhiteGlove signal detection: check if pre-provisioning completed and/or user enrollment resumed
  const hasWhiteGloveComplete = isPreProvisioned && phaseSummary.hasWhiteGloveComplete;
  const hasWhiteGloveResumed = isPreProvisioned && phaseSummary.hasWhiteGloveResumed;

  // Helper: get display-order index of a phase ID in the phases array.
  // Handles non-sequential phase IDs (e.g. SkipUser: 0,1,2,3,6,5,7).
  const phaseIndex = (id: number): number => {
    const idx = phases.findIndex(p => p.id === id);
    return idx >= 0 ? idx : -1;
  };

  // Derive the furthest-reached phase seen in events using display-order index.
  // Skipped phases (e.g. AccountSetup/AppsUser when SkipUserStatusPage=true) are excluded:
  // background events with their phase tag (e.g. esp_phase_changed → AccountSetup) must
  // not pull the active marker into a phase the policy says is skipped.
  const maxEventPhase = (() => {
    let maxPhase = -1;
    let maxIdx = -1;
    for (const p of phaseSummary.byPhase.keys()) {
      if (p < 0 || p > 7 || skippedPhaseIds.has(p)) continue;
      const idx = phaseIndex(p);
      if (idx > maxIdx) {
        maxIdx = idx;
        maxPhase = p;
      }
    }

    // WhiteGlove phase capping:
    // Part 1 only (no resume yet): cap at Apps (Device) — post-completion cleanup events
    // (local_admin_analysis, agent_shutdown) carry Phase=Complete as an artifact, but the
    // session hasn't actually reached user enrollment phases yet.
    // Part 2 started: ensure at least AccountSetup is shown as reached.
    if (hasWhiteGloveComplete && !hasWhiteGloveResumed) {
      const capIdx = phaseIndex(3); // Apps (Device) = last pre-provisioning phase
      if (maxIdx > capIdx) { maxIdx = capIdx; maxPhase = 3; }
    } else if (hasWhiteGloveResumed && phaseIndex(4) > maxIdx) {
      maxPhase = 4;
    }

    return maxPhase;
  })();

  // Determine the actual failure phase from events when session has failed
  // currentPhase=99 means "Failed" but we need to know WHICH phase it failed in
  const failurePhase = (() => {
    if (sessionStatus !== 'Failed' || currentPhase !== 99) return null;
    return maxEventPhase >= 0 ? maxEventPhase : 0;
  })();

  // Effective current phase: use the further-reached of backend currentPhase and events phase
  // (compared by display-order index, not numeric value).
  const effectiveCurrentPhase = (() => {
    if (sessionStatus === 'Succeeded') return currentPhase;
    if (sessionStatus === 'Failed') return failurePhase !== null ? failurePhase : currentPhase;
    // WG Part 1 (sealed, awaiting user): trust the already-capped maxEventPhase.
    // Older sessions may still carry currentPhase=7 (Complete) from before the backend cap;
    // without this guard the `>=` comparison below would ignore the cap and mark all user phases as completed.
    if (sessionStatus === 'Pending' && hasWhiteGloveComplete && !hasWhiteGloveResumed) {
      return maxEventPhase >= 0 ? maxEventPhase : currentPhase;
    }
    if (maxEventPhase < 0) return currentPhase;
    // If backend currentPhase is itself skipped (e.g. an esp_phase_changed → AccountSetup
    // event nudged Sessions.CurrentPhase=4 but SkipUserStatusPage marks it as skipped),
    // trust the highest non-skipped event phase instead so the active marker stays where
    // real activity is happening.
    if (skippedPhaseIds.has(currentPhase)) return maxEventPhase;
    return phaseIndex(maxEventPhase) >= phaseIndex(currentPhase) ? maxEventPhase : currentPhase;
  })();

  const getRealmJoinStatus = (): string => {
    switch (realmJoin?.state) {
      case 'waiting':
      case 'running':
        return 'current';
      case 'completed':
        return 'completed';
      case 'first_deployment_incomplete':
      case 'timed_out':
      case 'not_started':
        return 'attention';
      case 'unknown':
        return 'unknown';
      default:
        return 'pending';
    }
  };

  const getPhaseStatus = (phaseId: number): string => {
    if (phaseId === REALMJOIN_STEP_ID) return getRealmJoinStatus();

    // Skipped wins over everything: ESP policy explicitly disables the phase, so it can
    // never be "current" or "completed" regardless of stray phase-tagged events.
    if (skippedPhaseIds.has(phaseId)) return 'skipped';

    // Agent starts at MDM phase (3) - Pre-Flight(0)/Network(1)/Identity(2) are inferred as completed
    // since the machine reached MDM enrollment
    if (phaseId >= 0 && phaseId <= 2) return 'completed'; // Pre-Flight(0), Network(1), Identity(2)

    // If phase is completed, show as completed (green)
    if (completedPhases.includes(phaseId)) return 'completed';

    if (realmJoinHolds) return phaseIndex(phaseId) < realmJoinIndex ? 'completed' : 'pending';

    // Use display-order index for phase comparisons (handles non-sequential IDs)
    const thisIdx = phaseIndex(phaseId);
    const effectiveIdx = phaseIndex(effectiveCurrentPhase);
    const failureIdx = failurePhase !== null ? phaseIndex(failurePhase) : -1;

    // Handle failed sessions
    if (sessionStatus === 'Failed' && failurePhase !== null) {
      if (phaseId === failurePhase) return 'failed';
      if (thisIdx < failureIdx) return 'completed';
      return 'pending';
    }

    // WhiteGlove Pending: pre-provisioning is complete, all reached phases are done
    if (sessionStatus === 'Pending') {
      if (thisIdx <= effectiveIdx) return 'completed';
      return 'pending';
    }

    // Normal in-progress logic (using display-order index to stay in sync with events)
    if (phaseId === effectiveCurrentPhase) return 'current';
    if (thisIdx < effectiveIdx) return 'completed';
    return 'pending';
  };

  const getPhaseColor = (status: string) => {
    switch (status) {
      case 'completed': return 'bg-green-500 text-white border-green-500';
      case 'current': return 'bg-blue-500 text-white border-blue-500 ring-4 ring-blue-200';
      case 'failed': return 'bg-red-500 text-white border-red-500 ring-4 ring-red-200';
      case 'attention': return 'bg-amber-500 text-white border-amber-500';
      // Reached, but the session ended before the step reported its end.
      case 'unknown': return 'bg-gray-400 text-white border-gray-400';
      case 'skipped': return 'bg-gray-100 text-gray-400 border-gray-300 border-dashed';
      case 'pending': return 'bg-gray-200 text-gray-500 border-gray-300';
      default: return 'bg-gray-200 text-gray-500 border-gray-300';
    }
  };

  const getConnectorColor = (fromPhase: number) => {
    const fromStatus = getPhaseStatus(fromPhase);
    if (fromStatus === 'completed') return 'bg-green-500';
    if (fromStatus === 'failed') return 'bg-red-500';
    if (fromStatus === 'attention') return 'bg-amber-500';
    return 'bg-gray-300';
  };

  // Numbers follow the phase ids; RealmJoin's step takes Finalizing's number and moves the steps after it on by one.
  const getStepNumber = (phase: typeof phases[number]): number => {
    if (realmJoinIndex < 0) return phase.id + 1;
    if (phase.id === REALMJOIN_STEP_ID) {
      const next = phases[realmJoinIndex + 1];
      return next ? next.id + 1 : phases[realmJoinIndex - 1].id + 2;
    }
    return phaseIndex(phase.id) > realmJoinIndex ? phase.id + 2 : phase.id + 1;
  };

  // Under RealmJoin's circle: what it does while it runs, then how it ended, how long it ran and how long it was waited for.
  const renderRealmJoinDetail = (status: string) => {
    if (!realmJoin) return null;
    if (status === 'current') {
      return realmJoin.activity && (
        <div className="mt-1 max-w-[140px]">
          <div className="text-[10px] text-blue-600 font-medium line-clamp-2 animate-pulse" title={realmJoin.activity}>
            {realmJoin.activity}
          </div>
        </div>
      );
    }
    const wait = realmJoin.waitSeconds !== null ? formatDuration(realmJoin.waitSeconds * 1000) : null;
    if (realmJoin.state === 'not_started') {
      return (
        <>
          <div className="mt-0.5 text-[10px] text-amber-700 font-semibold">Did not start</div>
          {wait && <div className="text-[10px] text-amber-700">waited {wait}</div>}
        </>
      );
    }
    const label = REALMJOIN_END_LABEL[realmJoin.state];
    if (status !== 'completed' && !label) return null;
    const run = realmJoin.runSeconds !== null ? formatDuration(realmJoin.runSeconds * 1000) : null;
    return (
      <>
        {label && <div className={`mt-0.5 text-[10px] font-semibold ${label.className}`}>{label.text}</div>}
        {run && <div className={`${label ? '' : 'mt-0.5 '}text-[10px] text-gray-500 font-medium`}>{run}</div>}
        {wait && <div className={`${label || run ? '' : 'mt-0.5 '}text-[10px] text-gray-500 italic`}>after {wait} wait</div>}
      </>
    );
  };

  // WhiteGlove V1: determine where to visually split pre-provisioning from user enrollment.
  // Pre-provisioning covers phases 0-3 (Start → Apps Device), user enrollment covers 4-7.
  const isWhiteGloveV1 = isPreProvisioned && enrollmentType !== "v2";
  const preProvPhaseIds = new Set([0, 1, 2, 3]);
  const splitIndex = isWhiteGloveV1
    ? phases.findIndex(p => !preProvPhaseIds.has(p.id))
    : -1;

  const renderPhaseNode = (phase: typeof phases[number], index: number) => {
    const isRealmJoinStep = phase.id === REALMJOIN_STEP_ID;
    const status = getPhaseStatus(phase.id);
    const prevStatus = index > 0 ? getPhaseStatus(phases[index - 1].id) : null;
    const connColor = index > 0 ? getConnectorColor(phases[index - 1].id) : '';
    // Suppress the directional arrow when pointing into a skipped phase — the user is not
    // actually moving toward it; the run will visually jump past skipped phases.
    const showArrow = (prevStatus === 'current' || prevStatus === 'failed') && status !== 'skipped';
    const isSplitBoundary = isWhiteGloveV1 && index === splitIndex;

    return (
      <div key={phase.id} className="flex-1 relative flex flex-col items-center min-w-0">
        {/* Connector line — suppress at WhiteGlove split boundary */}
        {index > 0 && !isSplitBoundary && (
          <div
            className={`absolute h-1 ${connColor}`}
            style={{ top: '22px', left: '-50%', right: '50%' }}
          />
        )}
        {/* Arrow when previous phase is current or failed — suppress at split boundary */}
        {index > 0 && showArrow && !isSplitBoundary && (
          <div
            className="absolute z-20"
            style={{ top: '16px', left: 'calc(50% - 36px)' }}
          >
            <div
              className={`w-0 h-0 border-t-[8px] border-t-transparent border-b-[8px] border-b-transparent border-l-[12px] ${
                connColor === 'bg-green-500' ? 'border-l-green-500' :
                connColor === 'bg-red-500' ? 'border-l-red-500' : 'border-l-gray-300'
              }`}
              style={{
                filter: connColor === 'bg-green-500'
                  ? 'drop-shadow(0 0 3px rgba(34, 197, 94, 0.5))'
                  : connColor === 'bg-red-500'
                  ? 'drop-shadow(0 0 3px rgba(239, 68, 68, 0.5))'
                  : 'drop-shadow(0 0 3px rgba(209, 213, 219, 0.5))'
              }}
            />
          </div>
        )}
        {/* Circle + Labels — clickable to scroll to phase in timeline (RealmJoin's step has no phase section there) */}
        <div
          className={onPhaseClick && status !== 'skipped' && !isRealmJoinStep ? 'cursor-pointer' : ''}
          onClick={onPhaseClick && status !== 'skipped' && !isRealmJoinStep ? () => onPhaseClick(phase.name) : undefined}
          title={status === 'skipped' ? 'Skipped — SkipUserStatusPage policy is enabled' : undefined}
        >
          <div className={`relative z-10 w-12 h-12 rounded-full flex items-center justify-center border-2 transition-all font-semibold mx-auto ${getPhaseColor(status)}`}>
            {status === 'completed' ? '✓' : status === 'failed' ? '✕' : status === 'skipped' ? '⊘' : status === 'attention' ? '!' : getStepNumber(phase)}
          </div>
          <div className="mt-3 text-center">
            {/* No whitespace-nowrap: long names ("Device Preparation") wrap inside their own
                column instead of overlapping the neighbours when columns get narrow. */}
            <div className={`text-xs font-medium break-words px-0.5 ${status === 'skipped' ? 'text-gray-400' : 'text-gray-700'}`}>
              {phase.shortName}
            </div>
          {isRealmJoinStep ? renderRealmJoinDetail(status) : (<>
          {(status === 'completed' || status === 'failed') && getPhaseDuration(phase.id) && (
            <div className={`mt-0.5 text-[10px] ${
              status === 'failed' ? 'text-red-400' :
              isSubPhase(phase.id) ? 'text-gray-400 italic' : 'text-gray-500 font-medium'
            }`}>
              {isSubPhase(phase.id) ? `(${getPhaseDuration(phase.id)})` : getPhaseDuration(phase.id)}
            </div>
          )}
          {status === 'failed' && (
            <div className="mt-0.5 text-[10px] text-red-500 font-semibold">Failed</div>
          )}
          {status === 'skipped' && (
            <div className="mt-0.5 text-[10px] text-gray-400 italic">Skipped</div>
          )}
          {status === 'current' && getCurrentActivity(phase.id) && (
            <div className="mt-1 max-w-[140px]">
              <div className="text-[10px] text-blue-600 font-medium line-clamp-2 animate-pulse" title={getCurrentActivity(phase.id) || undefined}>
                {getCurrentActivity(phase.id)}
              </div>
            </div>
          )}
          </>)}
          </div>
        </div>
      </div>
    );
  };

  // Mobile: below ~80px per phase the 48px circles and their labels physically overlap,
  // so give the timeline a minimum width and let it scroll horizontally instead of
  // squeezing. On desktop the container is wider than the minimum → no scrollbar.
  // RealmJoin's ninth step narrows the minimum so that 1024px with the sidebar open still fits.
  const minStepWidth = realmJoinIndex < 0 ? 80 : 70;
  const minTimelineWidth = phases.length * minStepWidth + (isWhiteGloveV1 && splitIndex > 0 ? 32 : 0);

  return (
    <div className="w-full py-4 overflow-x-auto">
      <div style={{ minWidth: `${minTimelineWidth}px` }}>
      {/* Group labels for WhiteGlove sessions */}
      {isWhiteGloveV1 && splitIndex > 0 && (
        <div className="flex w-full mb-3">
          <div style={{ flex: splitIndex }} className="text-center">
            <span className="text-xs font-semibold text-amber-700 bg-amber-50 px-2.5 py-0.5 rounded-full border border-amber-200">
              Pre-Provisioning
            </span>
          </div>
          <div className="w-8 flex-shrink-0" />
          <div style={{ flex: phases.length - splitIndex }} className="text-center">
            <span className="text-xs font-semibold text-blue-700 bg-blue-50 px-2.5 py-0.5 rounded-full border border-blue-200">
              User Enrollment
            </span>
          </div>
        </div>
      )}
      <div className="flex w-full">
        {phases.map((phase, index) => {
          const isSplitPoint = isWhiteGloveV1 && index === splitIndex;
          return (
            <React.Fragment key={phase.id}>
              {/* Vertical dashed separator at the WhiteGlove split point */}
              {isSplitPoint && (
                <div className="flex-shrink-0 flex flex-col items-center justify-start px-1" style={{ width: '32px' }}>
                  <div className="w-px h-12 border-l-2 border-dashed border-gray-300" style={{ marginTop: '10px' }} />
                </div>
              )}
              {renderPhaseNode(phase, index)}
            </React.Fragment>
          );
        })}
      </div>
      </div>
    </div>
  );
}
