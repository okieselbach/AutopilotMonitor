"use client";
import { useState, useCallback, useEffect } from "react";
import { api } from "@/lib/api";
import { RuleResult } from "@/types";
import { isGuid } from "@/lib/inputValidation";
import type { GetRuleResultsResponse, GetVulnerabilityReportResponse } from "@/lib/generated/wire-types.generated";
import { fetchJson } from "@/lib/apiClient";
import { retryCutOffCall } from "@/lib/retryCutOffCall";
import { useLatest } from "@/hooks/useLatest";

export function useSessionAnalysis(
  sessionId: string,
  sessionTenantId: string | null,
  getAccessToken: (forceRefresh?: boolean) => Promise<string | null>,
  /** withVulnerabilityReport false: a page without the report (diagnosis) never reads it, also not on pushes.
   *  notifyError: shows a failed "Analyze Now" click (busy backend, error) to the user; reads stay silent. */
  opts?: { withVulnerabilityReport?: boolean; notifyError?: (title: string, err: unknown, key?: string, fallback?: string) => void }
) {
  const withVulnerabilityReport = opts?.withVulnerabilityReport ?? true;
  const notifyError = opts?.notifyError;
  const [analysisResults, setAnalysisResults] = useState<RuleResult[]>([]);
  const [loadingAnalysis, setLoadingAnalysis] = useState(false);
  // True after the first successful read: before it (and after only failed reads) an empty list means
  // "unknown", not "no rule fired" — the failed-session hint must not claim the latter on a guess.
  const [analysisLoaded, setAnalysisLoaded] = useState(false);
  const [vulnerabilityReport, setVulnerabilityReport] = useState<unknown>(null);
  // Rule IDs whose results failed to persist during the most recent reanalyze.
  // Backend reports them in /sessions/{id}/analysis response so the UI can render
  // a warning banner without blocking the rules that DID persist.
  const [persistFailureRuleIds, setPersistFailureRuleIds] = useState<string[]>([]);
  // Rule IDs the most recent reanalyze stopped at its time limit; they kept their previous result.
  const [stoppedRuleIds, setStoppedRuleIds] = useState<string[]>([]);

  // Reads get a second try when the network cut them off; a click runs once and reports.
  const sessionIdRef = useLatest(sessionId);
  const read = useCallback(<T,>(url: string, clicked: boolean): Promise<T> => {
    const load = () => fetchJson<T>(url, getAccessToken);
    return clicked ? load() : retryCutOffCall(load, () => sessionIdRef.current !== sessionId);
  }, [sessionId, sessionIdRef, getAccessToken]);

  const fetchAnalysisResults = useCallback(async (reanalyze = false) => {
    if (!sessionTenantId || !isGuid(sessionTenantId)) return;
    try {
      setLoadingAnalysis(true);

      const data = await read<GetRuleResultsResponse>(
        api.sessions.analysis(sessionId, sessionTenantId, reanalyze || undefined),
        reanalyze
      );
      if (data.results) {
        setAnalysisResults([...data.results].sort((a: RuleResult, b: RuleResult) => b.confidenceScore - a.confidenceScore));
      }
      // persistFailureRuleIds is null/undefined for the happy path and a string[] when one or
      // more StoreRuleResultAsync calls returned false during the reanalyze loop. We always
      // set it so a successful retry clears a previous warning.
      setPersistFailureRuleIds(Array.isArray(data.persistFailureRuleIds) ? data.persistFailureRuleIds : []);
      setStoppedRuleIds(Array.isArray(data.stoppedRuleIds) ? data.stoppedRuleIds : []);
      setAnalysisLoaded(true);
    } catch (error) {
      console.error("Failed to fetch analysis results:", error);
      // A click deserves an answer: the server's text says whether trying again in a moment helps.
      if (reanalyze) notifyError?.("Re-analysis failed", error, "reanalyze-error", "The analysis could not be started.");
    } finally {
      setLoadingAnalysis(false);
    }
  }, [sessionId, sessionTenantId, read, notifyError]);

  const fetchVulnerabilityReport = useCallback(async (rescan = false) => {
    if (!withVulnerabilityReport || !sessionTenantId || !isGuid(sessionTenantId)) return;
    try {
      const data = await read<GetVulnerabilityReportResponse>(
        api.sessions.vulnerabilityReport(sessionId, sessionTenantId, rescan || undefined),
        rescan
      );
      setVulnerabilityReport(data.report ?? null);
    } catch (error) {
      console.error("Failed to fetch vulnerability report:", error);
    }
  }, [withVulnerabilityReport, sessionId, sessionTenantId, read]);

  // Initial fetch on mount / when sessionTenantId resolves. Without these calls the
  // page-reload path shows empty placeholders ("No issues detected yet" / "No vulnerability
  // findings reported") for completed sessions whose results are already stored — the only
  // previous trigger paths were manual "Analyze Now" / "Re-Scan" clicks or live SignalR
  // pushes. fired in parallel via Promise.all so a slow vulnerability fetch does not
  // delay the analysis render.
  useEffect(() => {
    if (!sessionId || !sessionTenantId || !isGuid(sessionTenantId)) return;
    const run = async () => {
      await Promise.all([fetchAnalysisResults(), fetchVulnerabilityReport()]);
    };
    void run();
  }, [sessionId, sessionTenantId, fetchAnalysisResults, fetchVulnerabilityReport]);

  return {
    analysisResults,
    loadingAnalysis,
    analysisLoaded,
    vulnerabilityReport,
    setVulnerabilityReport,
    fetchAnalysisResults,
    fetchVulnerabilityReport,
    persistFailureRuleIds,
    stoppedRuleIds,
  };
}
