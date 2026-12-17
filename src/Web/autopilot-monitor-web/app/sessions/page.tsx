"use client";

import { appsHubUrl, diagnosisUrl, fleetHealthUrl } from "@/lib/routes";
import { Suspense, useEffect, useMemo, useState } from "react";
import { useRouter, useSearchParams } from "next/navigation";
import Link from "next/link";
import { useSignalR } from "../../contexts/SignalRContext";
import { useTenant } from "../../contexts/TenantContext";
import { useAuth } from "../../contexts/AuthContext";
import { useNotifications } from "../../contexts/NotificationContext";
import { ProtectedRoute } from '../../components/ProtectedRoute';
import PerformanceChart from '../../components/PerformanceChart';
import DownloadProgress from '../../components/DownloadProgress';
import InstallProgress from '../../components/InstallProgress';
import ScriptExecutions from '../../components/ScriptExecutions';
import { findUserPhaseBoundary } from '@/lib/userPhaseBoundary';
import { useLatestVersions } from '@/lib/useLatestVersions';
import { useScriptDisplayNames } from '@/lib/scriptDisplayNames';
import { api } from "@/lib/api";
import { isGuid } from "@/lib/inputValidation";
import { isTerminalStatus } from "@/lib/sessionStatus";
import { hasTenantReadScope } from "@/lib/tenantScope";
import { ApiError, fetchBlob, fetchOk, jsonBody } from "@/lib/apiClient";

import { useSessionAnalysis } from "./hooks/useSessionAnalysis";
import { useAutoScroll } from "./hooks/useAutoScroll";
import { useSessionDetail } from "./hooks/useSessionDetail";
import { useSessionEvents } from "./hooks/useSessionEvents";
import { useSessionSignalR } from "./hooks/useSessionSignalR";
import { useSessionDerivedData } from "./hooks/useSessionDerivedData";
import { useAgentSilence } from "./hooks/useAgentSilence";
import { useSessionTenantConfig } from "./hooks/useSessionTenantConfig";
import { useSessionTimeAttribution } from "./hooks/useSessionTimeAttribution";

import SessionInfoCard from "./components/SessionInfoCard";
import DeviceHistoryBanner from "./components/DeviceHistoryBanner";
import PhaseTimeline from "./components/PhaseTimeline";
import TimeAttributionLane from "./components/TimeAttributionLane";
import PeerBenchmarkSessionHint from "./components/PeerBenchmarkSessionHint";
import { HOW_YOU_COMPARE_ANCHOR } from "@/lib/peerBenchmark";
import OsUpdateLiveHint from "./components/OsUpdateLiveHint";
import RealmJoinHint from "./components/RealmJoinHint";
import { realmJoinStep } from "./lib/realmJoinStep";
import EventTimeline from "./components/EventTimeline";
import AnalysisResultsSection from "./components/AnalysisResultsSection";
import { DiagnosticsSetupHint } from "./components/DiagnosticsSetupHint";
import { showDiagnosisButton, showDiagnosticsSetupHint, showInvestigateHint } from "./components/sessionHintsLogic";
import { InvestigateWithAiHint } from "@/components/InvestigateWithAiHint";
import VulnerabilityReportSection from "./components/VulnerabilityReportSection";
import IntegrityBypassSection from "./components/IntegrityBypassSection";
import AdminOverrideModal from "./components/AdminOverrideModal";
import ReportSessionModal, { type ReportSubmission } from "./components/ReportSessionModal";
import CollectLogsButton from "./components/CollectLogsButton";
import SessionWatchButton from "./components/SessionWatchButton";
import SessionAnnotationsCard from "./components/SessionAnnotationsCard";
import { usePageSections } from "../../hooks/usePageSections";
import { PageSectionItem } from "../../contexts/SidebarContext";
import { InformationCircleIcon, ComputerDesktopIcon, PlayCircleIcon, SparklesIcon, ChartBarIcon, CodeBracketIcon, ArrowDownTrayIcon, ListBulletIcon, ClockIcon, ShieldCheckIcon, PencilSquareIcon } from "../../lib/sidebarIcons";
import DeviceDetailsCard from "./components/DeviceDetailsCard";
import { generateUiExport, generateCsvExport, generateSessionCsvExport, generateRuleResultsCsvExport, SessionExportEvent } from "@/lib/sessionExportUtils";
import { trackEvent } from "@/lib/appInsights";
import { bytesToBase64 } from "@/lib/base64";
import { fitsReportRequest } from "@/lib/reportAttachments";
import { useAdminMode } from "@/hooks/useAdminMode";
import { DocsLink } from "@/components/DocsLink";
import { SupportOnlyBadge } from "@/components/SupportOnlyBadge";
import { DOCS_PATHS } from "@/lib/docsPaths";
import type { SubmitSessionReportRequest } from "@/lib/generated/wire-types.generated";

export default function SessionDetailPage() {
  // useSearchParams() below requires a Suspense boundary for static prerender.
  return (
    <Suspense fallback={null}>
      <SessionDetailForCurrentId />
    </Suspense>
  );
}

function SessionDetailForCurrentId() {
  // A link to another session only changes `?id=`, so this route stays mounted. The key
  // gives every session its own state: without it the previous session's events stay in
  // the append-only list and mix into the new session's timeline.
  const id = useSearchParams()?.get("id") ?? "";
  return <SessionDetailContent key={id} />;
}

function SessionDetailContent() {
  const router = useRouter();
  const searchParams = useSearchParams();
  const { getAccessToken, user, hasGlobalScope } = useAuth();
  // Query-string identity (`?id=`) — path params are gone with the static export;
  // legacy /sessions/{id} URLs are rewritten here by LegacyPathRedirect.
  // The raw value is attacker-deliverable (deep link) and useSearchParams returns it
  // percent-DECODED, so anything but a GUID must never reach an API URL builder: an empty
  // sessionId keeps every data hook inert and the page renders the invalid-id branch below.
  const rawSessionId = searchParams?.get("id") ?? "";
  // A member without a tenant role sees ProtectedRoute's notice, but the hooks below run outside its
  // JSX: the empty id keeps them inert, every read would answer 403. Until auth/me has answered `user`
  // is null and nothing changes, so members are never delayed.
  const canReadTenant = !user || hasTenantReadScope(user);
  const sessionId = canReadTenant && isGuid(rawSessionId) ? rawSessionId.trim() : "";
  // Explicit target tenant from the fleet drill-in (`?tenantId=`). Drives the cross-tenant reads for a
  // delegated ("MSP") admin viewing a managed tenant's session, and flips the page into read-only mode.
  const tenantIdOverride = searchParams?.get("tenantId") || undefined;

  // UI-only state (modals, expand/collapse, severity filters)
  const [severityFilters, setSeverityFilters] = useState<Set<string>>(new Set(["Info", "Warning", "Error", "Critical"]));
  const [showMarkFailedConfirm, setShowMarkFailedConfirm] = useState(false);
  const [showMarkSucceededConfirm, setShowMarkSucceededConfirm] = useState(false);
  const [showReportModal, setShowReportModal] = useState(false);
  const [reportSubmitting, setReportSubmitting] = useState(false);
  const [analysisExpanded, setAnalysisExpanded] = useState(true);
  const [vulnerabilityReportExpanded, setVulnerabilityReportExpanded] = useState(false);
  const [integrityBypassExpanded, setIntegrityBypassExpanded] = useState(false);
  const [phaseTimelineExpanded, setPhaseTimelineExpanded] = useState(true);
  const [perfExpanded, setPerfExpanded] = useState(true);
  const [timelineExpanded, setTimelineExpanded] = useState(true);
  // Inverted expansion model: collapsed phases are stored, expansion is derived. A phase
  // that newly appears is expanded by default without any effect-driven state sync.
  const [collapsedPhases, setCollapsedPhases] = useState<Set<string>>(new Set());

  const { adminMode, globalAdminMode } = useAdminMode();

  // Global contexts
  const { on, off, isConnected, joinGroup, leaveGroup } = useSignalR();
  const { tenantId } = useTenant();
  const { addNotification, notifyError } = useNotifications();
  const { latestAgentVersion, latestBootstrapVersion } = useLatestVersions(getAccessToken);

  // Session-scoped hooks (data/SignalR/derivations)
  const detail = useSessionDetail({ sessionId, tenantId, globalAdminMode, tenantIdOverride, user, getAccessToken, addNotification });
  const analysis = useSessionAnalysis(sessionId, detail.sessionTenantId, getAccessToken, { notifyError });
  const tenantConfig = useSessionTenantConfig(detail.sessionTenantId, getAccessToken);
  const eventsApi = useSessionEvents({
    sessionId,
    sessionTenantId: detail.sessionTenantId,
    sessionStatus: detail.session?.status ?? null,
    resolveEffectiveTenantId: detail.resolveEffectiveTenantId,
    sessionRef: detail.sessionRef,
    fetchSessionDetails: detail.fetchSessionDetails,
    setLoading: detail.setLoading,
    isConnected,
    getAccessToken,
    addNotification,
  });
  useSessionSignalR({
    sessionId,
    sessionTenantId: detail.sessionTenantId,
    tenantId,
    sessionTenantIdFromSession: detail.session?.tenantId,
    globalAdminMode,
    sessionIdRef: detail.sessionIdRef,
    sessionRef: detail.sessionRef,
    resolveEffectiveTenantId: detail.resolveEffectiveTenantId,
    signalR: { on, off, isConnected, joinGroup, leaveGroup },
    scheduleFetchEvents: eventsApi.scheduleFetchEvents,
    setSession: detail.setSession,
    setSessionTenantId: detail.setSessionTenantId,
    fetchSessionDetails: detail.fetchSessionDetails,
    fetchAnalysisResults: analysis.fetchAnalysisResults,
    fetchVulnerabilityReport: analysis.fetchVulnerabilityReport,
  });
  const derived = useSessionDerivedData(eventsApi.events, detail.session, severityFilters);
  const { autoScroll, handleAutoScrollToggle } = useAutoScroll(eventsApi.events);

  // Convenience local aliases (keeps the JSX below readable, matches previous names)
  const { session, setSession, sessionTenantId, loading } = detail;
  const events = eventsApi.events;

  // F1 time attribution (null for live, Incomplete and pre-feature sessions: no lane).
  const timeBreakdown = useSessionTimeAttribution(sessionId, session?.status, sessionTenantId || tenantIdOverride, getAccessToken);

  // Cross-tenant read-only view: a delegated ("MSP") admin viewing a MANAGED tenant's session. The backend
  // permits the reads (MemberRead + ?tenantId=, rescued by the delegated scope) but rejects the mutations
  // (mark-failed/succeeded are TenantAdminOrGA, report and actions TenantAdminOrOperator). A Global Admin keeps
  // write rights cross-tenant, and own-tenant viewers are unaffected. `tenantIdOverride` seeds this before the
  // session object has loaded so the write controls never flash in. Succeed/Fail additionally need Admin Mode,
  // which takes effect only for a tenant Admin or Global Admin (useAdminMode).
  const viewedTenantId = (session?.tenantId ?? sessionTenantId ?? tenantIdOverride ?? "").toLowerCase();
  const isCrossTenantView = !!viewedTenantId && !!tenantId && viewedTenantId !== tenantId.toLowerCase();
  const isReadOnlyView = isCrossTenantView && !user?.isGlobalAdmin;
  // Report Session is an Admin/Operator route (Global Admins too); Viewers get no button that ends in a 403.
  const canReportSession = (user?.isTenantAdmin ?? false) || user?.role === "Operator" || (user?.isGlobalAdmin ?? false);
  // The Vulnerability Report's way to the fleet view: the own tenant, or a platform admin's jump into the
  // session's tenant. None for a delegated view — the Software hub takes no tenant from a link for them.
  const vulnFleetHref = !isCrossTenantView
    ? appsHubUrl({ tab: "vulnerabilities" })
    : hasGlobalScope
      ? appsHubUrl({ tab: "vulnerabilities", tenantId: viewedTenantId })
      : undefined;
  // The comparison on Fleet Health, by the same rule. A platform admin always names the tenant:
  // their Fleet Health remembers whichever tenant (or all tenants) they looked at last.
  const peerCompareHref = hasGlobalScope
    ? fleetHealthUrl({ tenantId: viewedTenantId, hash: HOW_YOU_COMPARE_ANCHOR })
    : !isCrossTenantView
      ? fleetHealthUrl({ hash: HOW_YOU_COMPARE_ANCHOR })
      : undefined;

  // Browser-tab title: lead with the device identifier so multiple session tabs stay distinguishable when
  // compared side by side (tabs truncate to the first chars). Pipe separator matches the root layout
  // title. Falls back to the serial number, then to the bare app name while the session is still loading.
  useEffect(() => {
    const label = session?.deviceName || session?.serialNumber;
    document.title = label ? `${label} | Autopilot Monitor` : "Autopilot Monitor";
    return () => {
      document.title = "Autopilot Monitor";
    };
  }, [session?.deviceName, session?.serialNumber]);

  // Resolves Intune script display names via the optional Graph add-on permission.
  // Returns an empty map when the tenant hasn't granted DeviceManagementScripts.Read.All.
  // Map keys are "{Kind}:{Id}" -- the renderer uses lookupScriptDisplayName to read them.
  // The lookup waits for the full event walk, so it runs once with every script of the session.
  const scriptDisplayNamesByRefKey = useScriptDisplayNames(sessionTenantId ?? tenantId, events, getAccessToken, eventsApi.initialWalkComplete);
  const { analysisResults, loadingAnalysis, analysisLoaded, vulnerabilityReport, fetchAnalysisResults, fetchVulnerabilityReport, persistFailureRuleIds, stoppedRuleIds } = analysis;
  const { showScriptOutput, enableSoftwareInventoryAnalyzer, enableIntegrityBypassAnalyzer } = tenantConfig;
  const {
    filteredEvents,
    appSummaryStats,
    ntpOffset,
    configMgrDetected,
    isGatherRulesSession,
    displayStatus,
    enrollmentDurationFromEvents,
    lastObservedAtMs,
    lastIngestAtMs,
    standbySeconds,
    osUpdateLive,
    realmJoinFacts,
    isSkipUserStatusPage,
    isWhiteGloveSession,
    whiteGloveSplitSequence,
    userEnrollEvents,
    whiteGloveDurations,
    eventsByPhase,
    orderedPhases,
    preProvGrouped,
    userEnrollGrouped,
  } = derived;
  // RealmJoin's step: live from the events, its minutes from the time attribution once the session ended.
  const realmJoin = realmJoinFacts && session ? realmJoinStep(realmJoinFacts, session.status, timeBreakdown) : null;

  // Observation end for the progress panels: once the session is terminal, or no data has arrived
  // for a while, a row without a terminal event stops being "still running" — its timer is bounded
  // by the agent's last report. A silent session reads "No data" and goes live again with new
  // data; live sessions pass null and keep ticking.
  const agentSilent = useAgentSilence(displayStatus, lastIngestAtMs);
  const observedUntilMs = isTerminalStatus(displayStatus) || agentSilent ? lastObservedAtMs : null;
  // One boundary for the Download / Install / Script panels, so all three split at the same moment.
  const userPhaseBoundary = useMemo(
    () => findUserPhaseBoundary(events, session?.enrollmentType),
    [events, session?.enrollmentType]
  );

  // Per-panel event slices keyed on the events array. Inlined filters would hand each panel a
  // fresh array identity on every render and defeat its own useMemo([events]); any change to
  // `events` still recomputes all four (D-274: no caching across data changes).
  const performanceEvents = useMemo(
    () => events.filter(e => e.eventType === "performance_snapshot"),
    [events]
  );
  const scriptEvents = useMemo(
    () => events.filter(
      e => e.eventType === "script_started"
        || e.eventType === "script_completed"
        || e.eventType === "script_failed"
        // Corrections of a platform run from IME's saved result (D-316) — applied by the reducer.
        || e.eventType === "script_output_reconciliation"
    ),
    [events]
  );
  const downloadEvents = useMemo(
    () => events.filter(
      e => e.eventType === "download_progress" || e.eventType === "app_download_started" || e.eventType === "app_install_skipped"
        // Long downloads: the panel says when progress was reported less often (D-444).
        || e.eventType === "download_progress_throttled"
    ),
    [events]
  );
  const installEvents = useMemo(
    () => events.filter(
      e => e.eventType === "app_install_started" || e.eventType === "app_install_completed" || e.eventType === "app_install_failed" || e.eventType === "app_install_postponed" || e.eventType === "app_install_skipped"
        || e.eventType === "app_post_install_detection"
        || e.eventType === "office_install_started" || e.eventType === "office_install_completed" || e.eventType === "office_install_failed" || e.eventType === "office_preinstalled_detected"
        || e.eventType === "realmjoin_package_started" || e.eventType === "realmjoin_package_completed"
    ),
    [events]
  );

  // All phase keys currently present. For WhiteGlove sessions we use prefixed keys
  // (pre-X, user-X) to avoid collisions.
  const allPhaseKeys = useMemo(
    () =>
      isWhiteGloveSession
        ? [
            ...preProvGrouped.orderedPhases.map(p => `pre-${p}`),
            ...userEnrollGrouped.orderedPhases.map(p => `user-${p}`),
          ]
        : orderedPhases,
    [orderedPhases, preProvGrouped.orderedPhases, userEnrollGrouped.orderedPhases, isWhiteGloveSession]
  );

  const expandedPhases = useMemo(
    () => new Set(allPhaseKeys.filter(p => !collapsedPhases.has(p))),
    [allPhaseKeys, collapsedPhases]
  );

  const markAsFailed = () => setShowMarkFailedConfirm(true);
  const markAsSucceeded = () => setShowMarkSucceededConfirm(true);
  const cancelMarkFailed = () => setShowMarkFailedConfirm(false);
  const cancelMarkSucceeded = () => setShowMarkSucceededConfirm(false);

  const markSession = async (outcome: 'Failed' | 'Succeeded') => {
    const effectiveTenantId = sessionTenantId || tenantId;
    const url = outcome === 'Failed'
      ? api.sessions.markFailed(sessionId, effectiveTenantId)
      : api.sessions.markSucceeded(sessionId, effectiveTenantId);
    try {
      await fetchOk(url, getAccessToken, { method: 'POST' });
      if (session) setSession({ ...session, status: outcome });
    } catch (error) {
      const verb = outcome.toLowerCase();
      notifyError(`Mark as ${verb}`, error, 'mark-session-error', `The session could not be marked as ${verb}.`);
    } finally {
      if (outcome === 'Failed') setShowMarkFailedConfirm(false);
      else setShowMarkSucceededConfirm(false);
    }
  };
  const confirmMarkFailed = () => markSession('Failed');
  const confirmMarkSucceeded = () => markSession('Succeeded');

  const handleSubmitReport = async (submission: ReportSubmission) => {
    const effectiveTenantId = sessionTenantId || tenantId;
    try {
      setReportSubmitting(true);

      const exportEvents: SessionExportEvent[] = events.map(e => ({
        ...e,
        tenantId: effectiveTenantId || '',
      }));
      const report: SubmitSessionReportRequest = {
        tenantId: effectiveTenantId,
        sessionId,
        comment: submission.comment,
        email: submission.email,
        sessionCsv: session ? generateSessionCsvExport(session) : '',
        ruleResultsCsv: generateRuleResultsCsvExport(analysisResults),
        screenshotBase64: submission.screenshot ? bytesToBase64(submission.screenshot.bytes) : null,
        screenshotFileName: submission.screenshot?.fileName ?? null,
        agentLogBase64: submission.agentLog ? bytesToBase64(submission.agentLog.bytes) : null,
        agentLogFileName: submission.agentLog?.fileName ?? null,
        includeDiagnostics: submission.includeDiagnostics,
        sessionEventCount: session?.eventCount,
        eventStreamActive: eventsApi.isStreamingMore,
      };

      // The event exports (TXT + CSV of the events currently loaded) go along when they fit next
      // to the attachments. Attachments win: only the reporter has them, while the team can read
      // the session's events directly. exportedEventCount lets the operator detect a partial or
      // missing export (0 = left out).
      let body = jsonBody<SubmitSessionReportRequest>({
        ...report,
        eventsCsv: generateCsvExport(exportEvents),
        timelineExportTxt: generateUiExport(exportEvents, sessionId, effectiveTenantId || '', session?.status),
        exportedEventCount: events.length,
      });
      let exportsOmitted = false;
      if (!fitsReportRequest(body)) {
        exportsOmitted = true;
        body = jsonBody<SubmitSessionReportRequest>({ ...report, exportedEventCount: 0 });
        if (!fitsReportRequest(body)) {
          throw new Error("The attachments are too large to send. Remove some files and try again.");
        }
      }

      await fetchOk(api.sessions.report(sessionId, effectiveTenantId), getAccessToken, { method: 'POST', body });

      trackEvent("session_report_submitted", { sessionId, exportsOmitted });
      addNotification('success', 'Report Submitted', 'Session report has been submitted for analysis.', 'report-success');
    } catch (err: unknown) {
      // Re-throw so the modal can show inline error feedback; a backend refusal is also toasted.
      if (err instanceof ApiError) notifyError('Report Failed', err, 'report-error', 'Failed to submit report.');
      else console.error('Error submitting report:', err);
      throw err;
    } finally {
      setReportSubmitting(false);
    }
  };

  const toggleSeverityFilter = (severity: string) => {
    setSeverityFilters(prev => {
      const next = new Set(prev);
      if (next.has(severity)) next.delete(severity);
      else next.add(severity);
      return next;
    });
  };

  const expandAll = () => setCollapsedPhases(new Set());

  const collapseAll = () => setCollapsedPhases(new Set(allPhaseKeys));

  const scrollToPhase = (phaseName: string) => {
    const id = `phase-${phaseName.replace(/[^a-zA-Z0-9]/g, '-')}`;
    const el = document.getElementById(id);
    if (el) {
      setCollapsedPhases(prev => {
        const next = new Set(prev);
        if (isWhiteGloveSession) {
          next.delete(`pre-${phaseName}`);
          next.delete(`user-${phaseName}`);
        } else {
          next.delete(phaseName);
        }
        return next;
      });
      setTimeout(() => {
        el.scrollIntoView({ behavior: 'smooth', block: 'center' });
      }, 50);
    }
  };

  // #event-{eventId}: diagnosis links, evidence chips, shared URLs. The target is kept until its
  // row is on screen — a later page of events, a filtered severity, a collapsed phase or timeline
  // never lose it; only a finished walk without the event gives up. Every state change runs in a
  // timer callback (not the effect body), and the inner delay lets React commit the expansion
  // before the DOM lookup.
  const [eventTarget, setEventTarget] = useState<string | null>(null);
  useEffect(() => {
    const read = () => {
      const hash = window.location.hash;
      setEventTarget(hash.startsWith("#event-") ? decodeURIComponent(hash.slice("#event-".length)) : null);
    };
    const initial = setTimeout(read, 0);
    window.addEventListener("hashchange", read);
    return () => {
      clearTimeout(initial);
      window.removeEventListener("hashchange", read);
    };
  }, []);

  const initialWalkComplete = eventsApi.initialWalkComplete;
  useEffect(() => {
    if (!eventTarget) return;
    const target = events.find((e) => e.eventId === eventTarget);
    if (!target && !initialWalkComplete) return; // a later page may still carry it
    const done = () => {
      setEventTarget(null);
      window.history.replaceState(null, "", window.location.pathname + window.location.search);
    };
    const timer = setTimeout(() => {
      if (!target) return done();
      const severity = target.severity;
      if (severity && severity !== "Trace" && !severityFilters.has(severity)) {
        // Runs again once the filter shows the event's severity.
        setSeverityFilters((prev) => new Set(prev).add(severity));
        return;
      }
      setTimelineExpanded(true);
      setCollapsedPhases(new Set());
      setTimeout(() => {
        const el = document.getElementById(`event-${eventTarget}`);
        if (el) {
          el.scrollIntoView({ behavior: "smooth", block: "center" });
          el.classList.add("ring-2", "ring-amber-400", "ring-offset-1");
          setTimeout(() => el.classList.remove("ring-2", "ring-amber-400", "ring-offset-1"), 3000);
        }
        done();
      }, 100);
    }, 0);
    return () => clearTimeout(timer);
  }, [eventTarget, events, initialWalkComplete, severityFilters]);

  const togglePhase = (phaseName: string) => {
    setCollapsedPhases(prev => {
      const next = new Set(prev);
      if (next.has(phaseName)) next.delete(phaseName);
      else next.add(phaseName);
      return next;
    });
  };

  const sessionSections: PageSectionItem[] = useMemo(() => {
    const s: PageSectionItem[] = [];
    if (session) s.push({ id: "section-session-info", label: "Session Info", icon: <InformationCircleIcon /> });
    if (!isGatherRulesSession) s.push({ id: "section-device-details", label: "Device Details", icon: <ComputerDesktopIcon /> });
    if (!isGatherRulesSession && session) s.push({ id: "section-enrollment-progress", label: "Enrollment Progress", icon: <PlayCircleIcon /> });
    if (!isGatherRulesSession) s.push({ id: "section-analysis", label: "Analysis", icon: <SparklesIcon /> });
    if (!isGatherRulesSession) s.push({ id: "section-annotations", label: "Annotations", icon: <PencilSquareIcon /> });
    if (!isGatherRulesSession && enableSoftwareInventoryAnalyzer) s.push({ id: "section-vulnerability-report", label: "Vulnerability Report", icon: <ShieldCheckIcon /> });
    if (!isGatherRulesSession) s.push({ id: "section-performance", label: "Performance", icon: <ChartBarIcon /> });
    if (!isGatherRulesSession) s.push({ id: "section-scripts", label: "Script Executions", icon: <CodeBracketIcon /> });
    if (!isGatherRulesSession) s.push({ id: "section-downloads", label: "Downloads", icon: <ArrowDownTrayIcon /> });
    if (!isGatherRulesSession) s.push({ id: "section-install-progress", label: "Install Progress", icon: <ListBulletIcon /> });
    s.push({ id: "section-event-timeline", label: "Event Timeline", icon: <ClockIcon /> });
    return s;
  }, [session, isGatherRulesSession, enableSoftwareInventoryAnalyzer]);

  usePageSections(sessionSections, "Sections", "scroll-spy");

  // Only show full-page loading spinner on the very first load (no data yet).
  // Subsequent refreshes (SignalR, 30s poll) keep the existing UI visible.
  // NOTE: this early-return MUST stay wrapped in <ProtectedRoute>. On a fresh
  // direct navigation (new tab, bookmark, shared link) the auth cache is empty,
  // so `loading` never flips and we'd render this branch forever — bypassing the
  // auth gate and hanging on "Loading session details..." without ever triggering
  // the MSAL login redirect. Wrapping here lets ProtectedRoute drive re-auth.
  if (!sessionId) {
    return (
      <ProtectedRoute requireTenantReadScope>
        <div className="min-h-screen bg-gray-50 flex items-center justify-center">
          <div className="text-gray-600">
            {rawSessionId ? "Invalid session id." : "No session id given."}{" "}
            <Link href="/dashboard" className="text-blue-600 hover:underline">Back to dashboard</Link>
          </div>
        </div>
      </ProtectedRoute>
    );
  }

  if (loading && !session && events.length === 0) {
    return (
      <ProtectedRoute requireTenantReadScope>
        <div className="min-h-screen bg-gray-50 flex items-center justify-center">
          <div className="text-gray-600">Loading session details...</div>
        </div>
      </ProtectedRoute>
    );
  }

  return (
<ProtectedRoute requireTenantReadScope>
    <div className="min-h-screen bg-gray-50">
      {/* Header */}
      <header className="bg-white shadow">
        <div className="py-6 px-4 sm:px-6 lg:px-8 flex flex-wrap items-center justify-between gap-y-3 gap-x-4">
          <div className="flex items-center gap-3">
            <h1 className="text-2xl font-normal text-gray-900">
              Session Details
            </h1>
            {/* Platform roles: the tenant withdrew detection-improvement analysis (DPA purpose 4). */}
            {detail.supportOnly && <SupportOnlyBadge />}
          </div>
          <div className="flex flex-wrap items-center gap-3">
            {/* Always rendered (also disabled): the visible button is the nudge towards
                configuring diagnostics upload. Admin capability includes a GA viewing a
                session in their own tenant; cross-tenant is gated inside the component. */}
            <CollectLogsButton
              sessionId={sessionId}
              effectiveTenantId={sessionTenantId || tenantId}
              sessionStatus={session?.status}
              diagnosticsBlobName={session?.diagnosticsBlobName}
              isCrossTenantView={isCrossTenantView}
              isTenantAdmin={!!user?.isTenantAdmin || !!user?.isGlobalAdmin}
              isOperator={user?.role === 'Operator'}
              diagnosticsConfigured={tenantConfig.diagnosticsUploadConfigured}
              onDiagnosticsConfigured={tenantConfig.markDiagnosticsConfigured}
              events={events}
              getAccessToken={getAccessToken}
              addNotification={addNotification}
            />
            {session?.diagnosticsBlobName && (
              <button
                onClick={async () => {
                  try {
                    const blob = await fetchBlob(api.diagnostics.downloadUrl(session.tenantId, session.diagnosticsBlobName!), getAccessToken);
                    const a = document.createElement('a');
                    a.href = URL.createObjectURL(blob);
                    a.download = session.diagnosticsBlobName!;
                    a.click();
                    URL.revokeObjectURL(a.href);
                  } catch (err) {
                    console.error('Diagnostics download failed:', err);
                  }
                }}
                className="px-4 py-2 bg-white border border-gray-200 text-gray-700 rounded-md hover:bg-gray-50 transition-colors flex items-center gap-2 text-sm"
              >
                <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 10v6m0 0l-3-3m3 3l3-3m2 8H7a2 2 0 01-2-2V5a2 2 0 012-2h5.586a1 1 0 01.707.293l5.414 5.414a1 1 0 01.293.707V19a2 2 0 01-2 2z" />
                </svg>
                Download Diagnostics
              </button>
            )}
            {showDiagnosisButton(session?.status, analysis.analysisResults.filter((r) => !r.resolvedAt).length) && (
              <button
                onClick={() => {
                  trackEvent("session_diagnosis_clicked", { status: session?.status ?? "" });
                  router.push(diagnosisUrl(sessionId, { tenantId: isCrossTenantView ? viewedTenantId : undefined }));
                }}
                className="px-4 py-2 bg-amber-500 text-white rounded-md hover:bg-amber-600 transition-colors flex items-center gap-2 text-sm"
              >
                <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M21 21l-6-6m2-5a7 7 0 11-14 0 7 7 0 0114 0z" />
                </svg>
                Diagnosis
              </button>
            )}
            {adminMode && !isReadOnlyView && (session?.status === 'InProgress' || session?.status === 'Pending' || session?.status === 'Stalled') && (
              <>
                <button
                  onClick={markAsSucceeded}
                  className="px-4 py-2 bg-green-600 text-white rounded-md hover:bg-green-700 transition-colors flex items-center gap-2 text-sm"
                >
                  <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                    <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M9 12l2 2 4-4m6 2a9 9 0 11-18 0 9 9 0 0118 0z" />
                  </svg>
                  Succeed
                </button>
                <button
                  onClick={markAsFailed}
                  className="px-4 py-2 bg-red-600 text-white rounded-md hover:bg-red-700 transition-colors flex items-center gap-2 text-sm"
                >
                  <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                    <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 9v2m0 4h.01m-6.938 4h13.856c1.54 0 2.502-1.667 1.732-3L13.732 4c-.77-1.333-2.694-1.333-3.464 0L3.34 16c-.77 1.333.192 3 1.732 3z" />
                  </svg>
                  Fail
                </button>
              </>
            )}
            {!isReadOnlyView && canReportSession && (
              <button
                onClick={() => setShowReportModal(true)}
                className="px-4 py-2 bg-white border border-blue-300 text-blue-700 rounded-md hover:bg-blue-50 transition-colors flex items-center gap-2 text-sm"
              >
                <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M7 8h10M7 12h4m1 8l-4-4H5a2 2 0 01-2-2V6a2 2 0 012-2h14a2 2 0 012 2v8a2 2 0 01-2 2h-3l-4 4z" />
                </svg>
                Report Session
              </button>
            )}
            {/* "Notify me when done" (plan push-relay): same Admin/Operator/GA gate as Report Session; the
                component hides itself once the session is terminal. */}
            {!isReadOnlyView && canReportSession && (
              <SessionWatchButton
                sessionId={sessionId}
                effectiveTenantId={sessionTenantId || tenantId}
                sessionStatus={session?.status}
                getAccessToken={getAccessToken}
                addNotification={addNotification}
              />
            )}
            <DocsLink path={DOCS_PATHS.sessionDetails} label="Docs" />
          </div>
        </div>
      </header>

      <main className="max-w-7xl mx-auto py-6 px-4 sm:px-6 lg:px-8">
        <div className="px-4 py-6 sm:px-0">
          {/* Session Info Card */}
          {session && (
            <div id="section-session-info">
            <SessionInfoCard
              session={session}
              enrollmentDuration={isWhiteGloveSession && whiteGloveDurations.combinedDuration ? whiteGloveDurations.combinedDuration : enrollmentDurationFromEvents}
              displayStatus={displayStatus}
              isGatherRulesSession={isGatherRulesSession}
              ntpOffset={ntpOffset}
              configMgrDetected={configMgrDetected}
              standbySeconds={standbySeconds}
              footerHint={showDiagnosticsSetupHint({
                status: session.status,
                hasDiagnosticsPackage: !!session.diagnosticsBlobName,
                featureFlagsLoaded: tenantConfig.featureFlagsLoaded,
                diagnosticsUploadConfigured: tenantConfig.diagnosticsUploadConfigured,
                isCrossTenantView,
                isGatherRulesSession,
              }) ? <DiagnosticsSetupHint canConfigure={(user?.isTenantAdmin ?? false) || (user?.isGlobalAdmin ?? false)} /> : null}
            />
            </div>
          )}

          {/* F2 device-history banner: "Attempt N for this device" when the device (by serial)
              has prior terminal enrollments — expandable chain with links. Fail-soft; hidden
              when the device has no history row (first enrollment, junk serial). */}
          {!isGatherRulesSession && session?.serialNumber && (
            <DeviceHistoryBanner
              sessionId={sessionId}
              sessionStartedAt={session.startedAt}
              serialNumber={session.serialNumber}
              effectiveTenantId={sessionTenantId || tenantIdOverride || undefined}
              linkTenantId={tenantIdOverride}
              getAccessToken={getAccessToken}
            />
          )}

          {/* Device Details Card (from enrollment tracker events) */}
          {!isGatherRulesSession && <div id="section-device-details"><DeviceDetailsCard events={events} latestAgentVersion={latestAgentVersion} session={session} /></div>}

          {/* Phase Timeline */}
          {!isGatherRulesSession && session && (
            <div id="section-enrollment-progress" className="bg-white shadow rounded-lg p-6 mb-6">
              <button
                onClick={() => setPhaseTimelineExpanded(!phaseTimelineExpanded)}
                className="flex items-center justify-between w-full text-left"
              >
                <h2 className="text-xl font-semibold text-gray-900">Enrollment Progress</h2>
                <svg className={`w-5 h-5 text-gray-400 transition-transform duration-200 ${phaseTimelineExpanded ? 'rotate-90' : ''}`} fill="none" stroke="currentColor" viewBox="0 0 24 24">
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M9 5l7 7-7 7" />
                </svg>
              </button>
              {phaseTimelineExpanded && (
                <>
                  <PhaseTimeline
                    currentPhase={session.currentPhase}
                    completedPhases={session.status === 'Succeeded' ? [7] : []}
                    events={events}
                    sessionStatus={session.status}
                    enrollmentType={session.enrollmentType}
                    isPreProvisioned={isWhiteGloveSession}
                    isSkipUserStatusPage={isSkipUserStatusPage}
                    onPhaseClick={scrollToPhase}
                    realmJoin={realmJoin}
                  />
                  {/* Not before the first full load: its oldest-first pages would show a state the session has left. */}
                  {osUpdateLive && eventsApi.initialWalkComplete && <OsUpdateLiveHint facts={osUpdateLive} />}
                  {realmJoinFacts && realmJoin && eventsApi.initialWalkComplete && (
                    <RealmJoinHint facts={realmJoinFacts} step={realmJoin} sessionStatus={session.status} lastReportMs={lastObservedAtMs} />
                  )}
                  {timeBreakdown && <TimeAttributionLane breakdown={timeBreakdown} />}
                  {timeBreakdown && session.status === "Succeeded" && (
                    <PeerBenchmarkSessionHint
                      tenantId={sessionTenantId}
                      crossTenant={isCrossTenantView}
                      group={detail.peerBenchmarkGroup}
                      breakdown={timeBreakdown}
                      compareHref={peerCompareHref}
                    />
                  )}
                </>
              )}
            </div>
          )}

          {/* Analysis Results */}
          {!isGatherRulesSession && (
            <div id="section-analysis">
            <AnalysisResultsSection
              analysisResults={analysisResults}
              loadingAnalysis={loadingAnalysis}
              analysisExpanded={analysisExpanded}
              setAnalysisExpanded={setAnalysisExpanded}
              onReanalyze={() => { trackEvent("analyze_now_clicked", { sessionId: sessionId ?? "" }); fetchAnalysisResults(true); }}
              // Viewer tier is see-everything/do-nothing: re-analysis is a recompute trigger,
              // so it stays with Admin/GA/Operator (the backend serves it read-tier regardless).
              canReanalyze={!isReadOnlyView && ((user?.isTenantAdmin ?? false) || (user?.isGlobalAdmin ?? false) || user?.role === "Operator")}
              persistFailureRuleIds={persistFailureRuleIds}
              stoppedRuleIds={stoppedRuleIds}
              sessionTenantId={sessionTenantId || undefined}
              emptyState={showInvestigateHint({
                status: session?.status,
                analysisLoaded,
                loadingAnalysis,
                findingCount: analysisResults.length,
              }) ? (
                <InvestigateWithAiHint
                  sessionId={sessionId}
                  tenantId={isCrossTenantView ? viewedTenantId : undefined}
                  mcpAccess={user?.hasMcpAccess ?? false}
                  // The dry-run route resolves another tenant's session only for a platform role; a Tenant
                  // Admin's dry-run stays in their own tenant.
                  canDryRun={(user?.isGlobalAdmin ?? false) || (user?.isGlobalReader ?? false) || ((user?.isTenantAdmin ?? false) && !isCrossTenantView)}
                  canReport={canReportSession && !isReadOnlyView}
                  source="analysis"
                />
              ) : undefined}
            />
            </div>
          )}

          {/* Annotations — human verdict/notes about the analysis (flywheel labels) */}
          {!isGatherRulesSession && (
            <div id="section-annotations">
              <SessionAnnotationsCard
                sessionId={sessionId}
                effectiveTenantId={sessionTenantId || tenantId}
                user={user}
                getAccessToken={getAccessToken}
              />
            </div>
          )}

          {/* Vulnerability Report — only when analyzer is enabled for this tenant */}
          {!isGatherRulesSession && enableSoftwareInventoryAnalyzer && (
            <div id="section-vulnerability-report">
              <VulnerabilityReportSection
                events={events}
                vulnerabilityReport={vulnerabilityReport}
                expanded={vulnerabilityReportExpanded}
                setExpanded={setVulnerabilityReportExpanded}
                onRescan={isReadOnlyView ? undefined : () => fetchVulnerabilityReport(true)}
                fleetHref={vulnFleetHref}
              />
            </div>
          )}

          {/* Integrity Bypass — only when analyzer is enabled for this tenant and the session has produced at least one event */}
          {!isGatherRulesSession && enableIntegrityBypassAnalyzer && (
            <div id="section-integrity-bypass">
              <IntegrityBypassSection
                events={events}
                expanded={integrityBypassExpanded}
                setExpanded={setIntegrityBypassExpanded}
              />
            </div>
          )}

          {/* Performance Metrics (from performance_snapshot events) */}
          {!isGatherRulesSession && (
            <div id="section-performance">
            <PerformanceChart
              events={performanceEvents}
              expanded={perfExpanded}
              setExpanded={setPerfExpanded}
            />
            </div>
          )}

          {/* Script Executions (from script_started, script_completed, script_failed events) */}
          {!isGatherRulesSession && (
            <div id="section-scripts">
            <ScriptExecutions
              events={scriptEvents}
              showScriptOutput={showScriptOutput}
              latestBootstrapVersion={latestBootstrapVersion}
              displayNamesByRefKey={scriptDisplayNamesByRefKey}
              observedUntilMs={observedUntilMs}
              agentSilent={agentSilent}
              userPhaseBoundary={userPhaseBoundary}
            />
            </div>
          )}

          {/* Download Progress (from download_progress, app_download_started, app_install_skipped and download_progress_throttled events) */}
          {!isGatherRulesSession && (
            <div id="section-downloads">
            <DownloadProgress
              events={downloadEvents}
              summaryStats={appSummaryStats}
              observedUntilMs={observedUntilMs}
              agentSilent={agentSilent}
              userPhaseBoundary={userPhaseBoundary}
            />
            </div>
          )}

          {/* Install Progress (from app_install_* events, plus the office_install_* lifecycle — Office
              C2R is not an IME app but is rendered here as a first-class install with a live timer +
              duration via its started/completed/failed events — and the realmjoin_package_* lifecycle.
              Non-Intune sources are rendered with a source pill ("Click-to-Run" / "RealmJoin") and keyed
              per source, so an admin-packaged Win32 app named like the C2R lifecycle stays its own row). */}
          {!isGatherRulesSession && (
            <div id="section-install-progress">
            <InstallProgress
              events={installEvents}
              summaryStats={appSummaryStats}
              observedUntilMs={observedUntilMs}
              agentSilent={agentSilent}
              userPhaseBoundary={userPhaseBoundary}
            />
            </div>
          )}

          {/* Event Timeline (with severity filters, expand/collapse, WhiteGlove split) */}
          <div id="section-event-timeline">
          {eventsApi.isStreamingMore && (
            <div
              className="flex items-center gap-2 mb-2 px-3 py-1.5 rounded-md bg-blue-50 dark:bg-blue-900/20 text-blue-700 dark:text-blue-300 text-xs"
              role="status"
              aria-live="polite"
            >
              <svg className="animate-spin w-3.5 h-3.5" fill="none" viewBox="0 0 24 24">
                <circle className="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" strokeWidth="4" />
                <path className="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z" />
              </svg>
              <span>Loading more events…</span>
            </div>
          )}
          <EventTimeline
            filteredEvents={filteredEvents}
            events={events}
            session={session}
            severityFilters={severityFilters}
            toggleSeverityFilter={toggleSeverityFilter}
            expandedPhases={expandedPhases}
            togglePhase={togglePhase}
            timelineExpanded={timelineExpanded}
            setTimelineExpanded={setTimelineExpanded}
            expandAll={expandAll}
            collapseAll={collapseAll}
            isWhiteGloveSession={isWhiteGloveSession}
            whiteGloveSplitSequence={whiteGloveSplitSequence}
            orderedPhases={orderedPhases}
            eventsByPhase={eventsByPhase}
            preProvGrouped={preProvGrouped}
            userEnrollGrouped={userEnrollGrouped}
            userEnrollEvents={userEnrollEvents}
            preProvDuration={whiteGloveDurations.preProvDuration}
            userEnrollDuration={whiteGloveDurations.userEnrollDuration}
            showScriptOutput={showScriptOutput}
            autoScroll={autoScroll}
            onAutoScrollToggle={handleAutoScrollToggle}
          />
          </div>
        </div>

        {/* Admin Override Confirmation Modals */}
        <AdminOverrideModal
          show={showMarkFailedConfirm}
          action="failed"
          session={session}
          onConfirm={confirmMarkFailed}
          onCancel={cancelMarkFailed}
        />
        <AdminOverrideModal
          show={showMarkSucceededConfirm}
          action="succeeded"
          session={session}
          onConfirm={confirmMarkSucceeded}
          onCancel={cancelMarkSucceeded}
        />

        {/* Report Session Modal */}
        <ReportSessionModal
          show={showReportModal}
          session={session}
          events={events}
          analysisResults={analysisResults}
          onSubmit={handleSubmitReport}
          onCancel={() => setShowReportModal(false)}
          submitting={reportSubmitting}
          eventsStreaming={eventsApi.isStreamingMore}
        />

      </main>
    </div>
  </ProtectedRoute>
  );
}
