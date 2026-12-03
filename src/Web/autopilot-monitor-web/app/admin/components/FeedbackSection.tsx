"use client";

import { useCallback, useEffect, useState, type ReactNode } from "react";
import { useSearchParams } from "next/navigation";
import { api } from "@/lib/api";
import { apiErrorText, fetchJson, jsonBody } from "@/lib/apiClient";
import type {
  FeedbackEntryWire,
  FeedbackListResponse,
  UpdateFeedbackTriageRequest,
  UpdateFeedbackTriageResponse,
} from "@/lib/generated/wire-types.generated";
import { SHARED_MANIFEST } from "@/lib/generated/shared-manifests.generated";
import {
  avgRating,
  isActionable,
  isOpen,
  locateFeedback,
  paginate,
  partitionFeedback,
  type FeedbackTab,
} from "@/lib/feedbackPartition";
import { useCanMutatePlatform } from "@/hooks/useCanMutatePlatform";
import { CopyButton } from "./CopyButton";
import { AdminNoteField } from "./AdminNoteField";

/** One stored feedback entry — the wire shape (fields absent on dismissals). */
type FeedbackEntry = FeedbackEntryWire;

/** "open" narrows any tab to the entries nobody has marked Done; the other two narrow the Ratings tab. */
type ListFilter = "all" | "open" | "submitted" | "dismissed";

const NOTE_MAX_CHARS = SHARED_MANIFEST.submissionLimits.feedbackTextMaxChars;

interface FeedbackSectionProps {
  getAccessToken: () => Promise<string | null>;
  setError: (error: string | null) => void;
}

export function FeedbackSection({ getAccessToken, setError }: FeedbackSectionProps) {
  const canMutate = useCanMutatePlatform();
  // true from the start: the fetch fires on mount, and a false initial value
  // flashes the empty state for one paint.
  const [loading, setLoading] = useState(true);
  const [entries, setEntries] = useState<FeedbackEntry[]>([]);
  const [activeTab, setActiveTab] = useState<FeedbackTab>("General");
  const [filter, setFilter] = useState<ListFilter>("all");
  const [currentPage, setCurrentPage] = useState(0);
  // Triage requests in flight (their checkbox is locked) and the one entry whose note editor is open.
  const [pendingIds, setPendingIds] = useState<ReadonlySet<string>>(new Set());
  const [editingNoteId, setEditingNoteId] = useState<string | null>(null);
  // Reference clock for the "Xm ago" labels — render must stay pure
  // (react-hooks/purity), so it's captured at mount and refreshed per fetch,
  // keeping the labels in step with the data they describe.
  const [nowMs, setNowMs] = useState(() => Date.now());
  const entriesPerPage = 5;

  const fetchFeedback = useCallback(async () => {
    try {
      setLoading(true);
      setError(null);

      const data = await fetchJson<FeedbackListResponse>(api.feedback.all(), getAccessToken);
      // Sort by interactedAt descending (newest first)
      const sorted = (data.feedback || []).sort((a: FeedbackEntry, b: FeedbackEntry) => {
        const dateA = a.interactedAt ? new Date(a.interactedAt).getTime() : 0;
        const dateB = b.interactedAt ? new Date(b.interactedAt).getTime() : 0;
        return dateB - dateA;
      });
      setEntries(sorted);
      setNowMs(Date.now());
    } catch (err) {
      console.error("Error fetching feedback:", err);
      setError(apiErrorText(err, "Failed to load feedback"));
    } finally {
      setLoading(false);
    }
  }, [getAccessToken, setError]);

  useEffect(() => {
    const run = async () => {
      await fetchFeedback();
    };
    void run();
  }, [fetchFeedback]);

  // Deep link from the bell and the ops alert: ?feedbackId=… opens the entry's tab and page and
  // highlights it once the list has loaded. Adjust-during-render like SessionReportsSection, keyed
  // on the id so a bell click while the page is open is followed as well; the miss is routed to the
  // parent's setError by the effect below, never during this render.
  const searchParams = useSearchParams();
  const feedbackIdParam = searchParams?.get("feedbackId") || null;
  const [consumedFeedbackId, setConsumedFeedbackId] = useState<string | null>(null);
  const [highlightedId, setHighlightedId] = useState<string | null>(null);
  const [missedFeedbackId, setMissedFeedbackId] = useState<string | null>(null);
  if (!loading && feedbackIdParam && feedbackIdParam !== consumedFeedbackId) {
    setConsumedFeedbackId(feedbackIdParam);
    const target = locateFeedback(entries, feedbackIdParam, entriesPerPage);
    if (target) {
      setActiveTab(target.tab);
      setFilter("all");
      setCurrentPage(target.page);
      setHighlightedId(feedbackIdParam);
    } else {
      setMissedFeedbackId(feedbackIdParam);
    }
  }

  useEffect(() => {
    if (missedFeedbackId === null) return;
    setError(`Feedback ${missedFeedbackId} is not in the list.`);
    // setError intentionally excluded from deps: the hint fires once per missed id and must not
    // re-surface after dismissal just because the parent's setError identity churns.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [missedFeedbackId]);

  useEffect(() => {
    if (highlightedId === null) return;
    document.getElementById(`feedback-${highlightedId}`)?.scrollIntoView({ block: "center" });
  }, [highlightedId]);

  const highlightRing = (id: string | null | undefined) =>
    id && id === highlightedId ? " ring-2 ring-purple-400 dark:ring-purple-500" : "";

  // ── Triage (Global Admin): the Done mark and the internal note ────────────────────

  const replaceEntry = (updated: FeedbackEntry) =>
    setEntries(prev => prev.map(e => (e.feedbackId === updated.feedbackId ? updated : e)));

  const saveTriage = async (feedbackId: string, body: UpdateFeedbackTriageRequest) => {
    const response = await fetchJson<UpdateFeedbackTriageResponse>(api.feedback.triage(feedbackId), getAccessToken, {
      method: "PATCH",
      body: jsonBody<UpdateFeedbackTriageRequest>(body),
    });
    replaceEntry(response.feedback);
  };

  const setPending = (feedbackId: string, pending: boolean) =>
    setPendingIds(prev => {
      const next = new Set(prev);
      if (pending) next.add(feedbackId);
      else next.delete(feedbackId);
      return next;
    });

  // Optimistic: the box flips at once and flips back with the error if the save fails; the stored
  // entry from the answer replaces the guess.
  const toggleDone = async (entry: FeedbackEntry) => {
    const feedbackId = entry.feedbackId;
    if (!feedbackId || pendingIds.has(feedbackId)) return;
    const handled = !entry.handledAt;
    setPending(feedbackId, true);
    // The stamp is newer than the page clock; formatTimeAgo clamps it to "0m ago".
    replaceEntry({ ...entry, handledAt: handled ? new Date().toISOString() : undefined, handledBy: undefined });
    try {
      await saveTriage(feedbackId, { handled });
    } catch (err) {
      replaceEntry(entry);
      setError(apiErrorText(err, "Failed to update feedback"));
    } finally {
      setPending(feedbackId, false);
    }
  };

  const saveNote = async (feedbackId: string, adminNote: string) => {
    await saveTriage(feedbackId, { adminNote });
    setEditingNoteId(null);
  };

  // Partition by tab. Server returns mixed; client splits + filters per active tab so the
  // lists never share render code (different shapes: General carries a message + reply
  // address, In-App has stars, Offboarding has a domain + history-row reference).
  const { general: generalEntries, inApp: inAppEntries, offboarding: offboardingEntries } = partitionFeedback(entries);
  const openCount = {
    General: generalEntries.filter(isOpen).length,
    InApp: inAppEntries.filter(isOpen).length,
    Offboarding: offboardingEntries.filter(isOpen).length,
  } satisfies Record<FeedbackTab, number>;

  // Stats — In-App only (the other tabs show a plain count).
  const submittedEntries = inAppEntries.filter(e => e.submitted);
  const dismissedEntries = inAppEntries.filter(e => e.dismissed && !e.submitted);
  const averageRating = avgRating(inAppEntries);

  const tabEntries = activeTab === "General"
    ? generalEntries
    : activeTab === "InApp" ? inAppEntries : offboardingEntries;
  // Click a stat to narrow the list: "open" on every tab, Submitted/Dismissed on Ratings.
  const activeEntries = filter === "open"
    ? tabEntries.filter(isOpen)
    : activeTab === "InApp" && filter === "submitted"
      ? submittedEntries
      : activeTab === "InApp" && filter === "dismissed" ? dismissedEntries : tabEntries;
  // The page is clamped: marking the last open entry of a page Done under the "open" filter shrinks the list.
  const { items: paginatedEntries, totalPages, page } = paginate(activeEntries, currentPage, entriesPerPage);

  const switchTab = (tab: FeedbackTab) => {
    setActiveTab(tab);
    setFilter("all");
    setCurrentPage(0);
  };

  // Click a stat to filter; click the active one again to clear back to "all".
  const toggleFilter = (next: Exclude<ListFilter, "all">) => {
    setFilter(prev => (prev === next ? "all" : next));
    setCurrentPage(0);
  };

  const formatTimeAgo = (dateStr: string | null): string => {
    if (!dateStr) return "unknown";
    // Clamped: an optimistic stamp or a server clock ahead of this one never reads "-1m ago".
    const diff = Math.max(0, nowMs - new Date(dateStr).getTime());
    const minutes = Math.floor(diff / 60000);
    if (minutes < 60) return `${minutes}m ago`;
    const hours = Math.floor(minutes / 60);
    if (hours < 24) return `${hours}h ago`;
    const days = Math.floor(hours / 24);
    if (days < 7) return `${days}d ago`;
    const weeks = Math.floor(days / 7);
    return `${weeks}w ago`;
  };

  const renderStars = (rating: number | null) => {
    if (rating == null) return null;
    return (
      <span className="inline-flex gap-0.5">
        {[1, 2, 3, 4, 5].map(s => (
          <svg
            key={s}
            className={`w-4 h-4 ${s <= rating ? "text-yellow-400" : "text-gray-300 dark:text-gray-600"}`}
            fill="currentColor"
            viewBox="0 0 20 20"
          >
            <path d="M9.049 2.927c.3-.921 1.603-.921 1.902 0l1.07 3.292a1 1 0 00.95.69h3.462c.969 0 1.371 1.24.588 1.81l-2.8 2.034a1 1 0 00-.364 1.118l1.07 3.292c.3.921-.755 1.688-1.54 1.118l-2.8-2.034a1 1 0 00-1.175 0l-2.8 2.034c-.784.57-1.838-.197-1.539-1.118l1.07-3.292a1 1 0 00-.364-1.118L2.98 8.72c-.783-.57-.38-1.81.588-1.81h3.461a1 1 0 00.951-.69l1.07-3.292z" />
          </svg>
        ))}
      </span>
    );
  };

  /** The Done mark and the note under a card someone wrote text on; nothing on dismissals and bare ratings. */
  const renderTriage = (entry: FeedbackEntry) => {
    const feedbackId = entry.feedbackId;
    if (!feedbackId || !isActionable(entry)) return null;
    const editing = editingNoteId === feedbackId;
    const done = !!entry.handledAt;
    return (
      <div className="mt-2 pt-2 border-t border-gray-100 dark:border-gray-700">
        {entry.adminNote && !editing && (
          <p className="mb-2 flex items-start gap-1.5 text-xs text-gray-600 dark:text-gray-300 bg-gray-50 dark:bg-gray-700/50 rounded px-2 py-1.5">
            <svg className="w-3.5 h-3.5 mt-px flex-shrink-0 text-gray-400" fill="currentColor" viewBox="0 0 24 24" aria-label="Admin note">
              <path d="M3 17.25V21h3.75L17.81 9.94l-3.75-3.75L3 17.25zM20.71 7.04a1 1 0 000-1.41l-2.34-2.34a1 1 0 00-1.41 0l-1.83 1.83 3.75 3.75 1.83-1.83z" />
            </svg>
            <span className="whitespace-pre-wrap break-words min-w-0">{entry.adminNote}</span>
          </p>
        )}
        {editing && (
          <div className="mb-2">
            <AdminNoteField
              note={entry.adminNote ?? ""}
              canMutate={canMutate}
              onSave={note => saveNote(feedbackId, note)}
              onCancel={() => setEditingNoteId(null)}
              placeholder="Internal note, e.g. replied by mail, backlog item…"
              rows={2}
              maxLength={NOTE_MAX_CHARS}
              autoFocus
            />
          </div>
        )}
        <div className="flex items-center justify-between gap-2 min-h-8">
          <label
            className={`inline-flex items-center gap-2 text-sm select-none ${canMutate ? "cursor-pointer" : "cursor-not-allowed"}`}
            title={!canMutate ? "Only a Global Admin can change this" : entry.handledBy ? `Marked Done by ${entry.handledBy}` : undefined}
          >
            <input
              type="checkbox"
              checked={done}
              disabled={!canMutate || pendingIds.has(feedbackId)}
              onChange={() => void toggleDone(entry)}
              className="h-5 w-5 rounded border-gray-300 dark:border-gray-600 text-green-600 focus:ring-green-500 disabled:opacity-60"
            />
            <span className={done ? "text-green-700 dark:text-green-400 font-medium" : "text-gray-600 dark:text-gray-300"}>
              Done
            </span>
            {done && (
              <span className="text-xs text-gray-500 dark:text-gray-400">· {formatTimeAgo(entry.handledAt ?? null)}</span>
            )}
          </label>
          {canMutate && !editing && (
            <button
              type="button"
              onClick={() => setEditingNoteId(feedbackId)}
              className="text-xs font-medium text-purple-600 hover:text-purple-700 dark:text-purple-400 dark:hover:text-purple-300 px-1 py-1"
            >
              {entry.adminNote ? "Edit note" : "Add note"}
            </button>
          )}
        </div>
      </div>
    );
  };

  const openStat = (
    <StatButton
      value={openCount[activeTab]}
      label="open"
      active={filter === "open"}
      onClick={() => toggleFilter("open")}
      activeLabel="Show all"
      inactiveLabel="Show only entries not marked Done"
    />
  );

  return (
    <div className="bg-white dark:bg-gray-800 rounded-lg shadow overflow-hidden border border-purple-200 dark:border-purple-800">
      {/* Header */}
      <div className="w-full px-6 py-4 flex items-center justify-between">
        <div className="flex items-center gap-3">
          <div className="w-8 h-8 bg-purple-100 dark:bg-purple-900 rounded-lg flex items-center justify-center">
            <svg className="w-4 h-4 text-purple-600 dark:text-purple-400" fill="currentColor" viewBox="0 0 20 20">
              <path d="M9.049 2.927c.3-.921 1.603-.921 1.902 0l1.07 3.292a1 1 0 00.95.69h3.462c.969 0 1.371 1.24.588 1.81l-2.8 2.034a1 1 0 00-.364 1.118l1.07 3.292c.3.921-.755 1.688-1.54 1.118l-2.8-2.034a1 1 0 00-1.175 0l-2.8 2.034c-.784.57-1.838-.197-1.539-1.118l1.07-3.292a1 1 0 00-.364-1.118L2.98 8.72c-.783-.57-.38-1.81.588-1.81h3.461a1 1 0 00.951-.69l1.07-3.292z" />
            </svg>
          </div>
          <div className="text-left">
            <h2 className="text-lg font-semibold text-gray-900 dark:text-white">User Feedback</h2>
            <p className="text-sm text-gray-500 dark:text-gray-400">Feedback from portal users</p>
          </div>
        </div>
      </div>

      {/* Tabs */}
      <div className="px-6 border-t border-gray-200 dark:border-gray-700 flex flex-wrap gap-2 pt-3">
        <TabButton active={activeTab === "General"} openCount={openCount.General} onClick={() => switchTab("General")}>
          Feedback ({generalEntries.length})
        </TabButton>
        <TabButton active={activeTab === "InApp"} openCount={openCount.InApp} onClick={() => switchTab("InApp")}>
          Ratings ({inAppEntries.length})
        </TabButton>
        <TabButton active={activeTab === "Offboarding"} openCount={openCount.Offboarding} onClick={() => switchTab("Offboarding")}>
          Offboarding Feedback ({offboardingEntries.length})
        </TabButton>
      </div>

      {/* Content */}
      <div className="px-6 pb-6 border-t border-gray-200 dark:border-gray-700">
        {loading ? (
          <div className="flex items-center justify-center py-8">
            <div className="animate-spin rounded-full h-8 w-8 border-b-2 border-purple-600" />
          </div>
        ) : tabEntries.length === 0 ? (
          <div className="text-center py-8 text-gray-500 dark:text-gray-400">
            {activeTab === "General"
              ? "No feedback received yet"
              : activeTab === "InApp" ? "No ratings received yet" : "No offboarding feedback received yet"}
          </div>
        ) : (
          <>
            {/* Stats — only meaningful for In-App; the other tabs get a simpler summary */}
            <div className="flex flex-wrap items-center gap-x-4 gap-y-2 py-4 text-sm">
              {activeTab === "General" ? (
                <>
                  <span className="text-gray-600 dark:text-gray-300">
                    <span className="font-semibold text-purple-600 dark:text-purple-400">{generalEntries.length}</span> Messages
                  </span>
                  <span className="text-gray-400">|</span>
                  {openStat}
                </>
              ) : activeTab === "InApp" ? (
                <>
                  <StatButton
                    value={submittedEntries.length}
                    label="Submitted"
                    active={filter === "submitted"}
                    onClick={() => toggleFilter("submitted")}
                    activeLabel="Show all"
                    inactiveLabel="Show only submitted"
                  />
                  <span className="text-gray-400">|</span>
                  <StatButton
                    value={dismissedEntries.length}
                    label="Dismissed"
                    active={filter === "dismissed"}
                    onClick={() => toggleFilter("dismissed")}
                    activeLabel="Show all"
                    inactiveLabel="Show only dismissed"
                    muted
                  />
                  <span className="text-gray-400">|</span>
                  <span className="text-gray-600 dark:text-gray-300">
                    Avg <span className="font-semibold text-yellow-500">{averageRating}</span>
                  </span>
                  <span className="text-gray-400">|</span>
                  {openStat}
                </>
              ) : (
                <>
                  <span className="text-gray-600 dark:text-gray-300">
                    <span className="font-semibold text-purple-600 dark:text-purple-400">{offboardingEntries.length}</span> Departing tenants left a comment
                  </span>
                  <span className="text-gray-400">|</span>
                  {openStat}
                </>
              )}
              {filter !== "all" && (
                <button
                  onClick={() => { setFilter("all"); setCurrentPage(0); }}
                  className="text-xs text-purple-600 hover:text-purple-700 dark:text-purple-400 dark:hover:text-purple-300 underline"
                >
                  Clear filter
                </button>
              )}
              <button
                onClick={fetchFeedback}
                className="ml-auto text-sm text-purple-600 hover:text-purple-700 dark:text-purple-400 dark:hover:text-purple-300"
              >
                Refresh
              </button>
            </div>

            {activeEntries.length === 0 && (
              <div className="text-center py-6 text-sm text-gray-500 dark:text-gray-400">
                {filter === "open" ? "Nothing open — every entry here is marked Done." : "No entries match the filter."}
              </div>
            )}

            {/* Entries — distinct render path per tab so the General and Offboarding shapes
                don't get distorted into the In-App star UI. */}
            {activeTab === "General" ? (
              <div className="space-y-2">
                {paginatedEntries.map((entry) => (
                  <div
                    key={entry.feedbackId ?? `${entry.upn}-${entry.interactedAt}`}
                    id={entry.feedbackId ? `feedback-${entry.feedbackId}` : undefined}
                    className={`border border-gray-200 dark:border-gray-700 rounded-lg p-3 bg-white dark:bg-gray-800${highlightRing(entry.feedbackId)}`}
                  >
                    <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-1">
                      <div className="flex items-center gap-2 min-w-0">
                        <span className="text-sm font-medium text-gray-900 dark:text-gray-100 truncate" title={entry.upn}>
                          {entry.upn}
                        </span>
                        <span className="text-xs text-gray-500 dark:text-gray-400 truncate" title={entry.tenantId}>
                          {entry.domainName || entry.tenantId?.substring(0, 8) + "…"}
                        </span>
                      </div>
                      <div className="flex items-center gap-2 text-xs text-gray-500 dark:text-gray-400 flex-shrink-0">
                        <span>{formatTimeAgo(entry.interactedAt ?? null)}</span>
                        <FeedbackIdTag id={entry.feedbackId} />
                      </div>
                    </div>
                    {entry.contactEmail && (
                      <p className="mt-1 text-xs text-gray-500 dark:text-gray-400">
                        Reply to{" "}
                        <a href={`mailto:${entry.contactEmail}`} className="text-purple-600 dark:text-purple-400 hover:underline">
                          {entry.contactEmail}
                        </a>
                      </p>
                    )}
                    {entry.comment && (
                      <p className="mt-2 text-sm text-gray-700 dark:text-gray-300 whitespace-pre-wrap break-words">
                        {entry.comment}
                      </p>
                    )}
                    {renderTriage(entry)}
                  </div>
                ))}
              </div>
            ) : activeTab === "InApp" ? (
              <div className="space-y-2">
                {paginatedEntries.map((entry) => (
                  <div
                    key={entry.upn}
                    id={entry.feedbackId ? `feedback-${entry.feedbackId}` : undefined}
                    className={`border rounded-lg p-3 transition-all ${
                      entry.dismissed && !entry.submitted
                        ? "bg-gray-50 dark:bg-gray-750 border-gray-200 dark:border-gray-700 opacity-60"
                        : "bg-white dark:bg-gray-800 border-gray-200 dark:border-gray-700"
                    }${highlightRing(entry.feedbackId)}`}
                  >
                    <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-1">
                      <div className="flex items-center gap-2 min-w-0 flex-1">
                        <span
                          className="text-sm font-medium text-gray-900 dark:text-gray-100 truncate"
                          title={entry.upn}
                        >
                          {entry.upn}
                        </span>
                        {entry.submitted ? renderStars(entry.rating ?? null) : (
                          <span className="text-xs text-gray-400 dark:text-gray-500 italic flex-shrink-0">
                            {(entry.dismissCount ?? 0) >= 2 ? "dismissed twice" : "dismissed"}
                          </span>
                        )}
                      </div>
                      <div className="flex items-center gap-2 text-xs text-gray-500 dark:text-gray-400 flex-shrink-0">
                        <span>{formatTimeAgo(entry.interactedAt ?? null)}</span>
                        <FeedbackIdTag id={entry.feedbackId} />
                        <span className="hidden sm:inline">·</span>
                        <span className="hidden sm:inline" title={entry.tenantId}>
                          {entry.tenantId?.substring(0, 8)}...
                        </span>
                      </div>
                    </div>
                    {entry.comment && (
                      <p className="mt-1 text-sm text-gray-600 dark:text-gray-300 italic">
                        &quot;{entry.comment}&quot;
                      </p>
                    )}
                    {renderTriage(entry)}
                  </div>
                ))}
              </div>
            ) : (
              <div className="space-y-2">
                {paginatedEntries.map((entry) => (
                  <div
                    key={entry.historyRowKey ?? `${entry.tenantId}-${entry.interactedAt}`}
                    id={entry.feedbackId ? `feedback-${entry.feedbackId}` : undefined}
                    className={`border border-red-200 dark:border-red-800 rounded-lg p-3 bg-red-50/30 dark:bg-red-950/20${highlightRing(entry.feedbackId)}`}
                  >
                    <div className="flex flex-col sm:flex-row sm:items-center sm:justify-between gap-1">
                      <div className="flex items-center gap-2 min-w-0">
                        <span className="text-xs font-medium px-2 py-0.5 rounded bg-red-100 text-red-700 dark:bg-red-900 dark:text-red-200 flex-shrink-0">
                          Offboarded
                        </span>
                        <span className="text-sm font-medium text-gray-900 dark:text-gray-100 truncate">
                          {entry.domainName || entry.tenantId?.substring(0, 8) + "…"}
                        </span>
                      </div>
                      <div className="flex items-center gap-2 text-xs text-gray-500 dark:text-gray-400 min-w-0">
                        <span className="flex-shrink-0">{formatTimeAgo(entry.interactedAt ?? null)}</span>
                        <FeedbackIdTag id={entry.feedbackId} />
                        <span className="hidden sm:inline flex-shrink-0">·</span>
                        <span className="hidden sm:inline truncate" title={entry.upn}>
                          {entry.upn}
                        </span>
                      </div>
                    </div>
                    {entry.comment && (
                      <p className="mt-2 text-sm text-gray-700 dark:text-gray-300 whitespace-pre-wrap">
                        &quot;{entry.comment}&quot;
                      </p>
                    )}
                    {renderTriage(entry)}
                  </div>
                ))}
              </div>
            )}

            {/* Pagination */}
            {totalPages > 1 && (
              <div className="flex items-center justify-between pt-4 border-t border-gray-200 dark:border-gray-700 mt-4">
                <button
                  onClick={() => setCurrentPage(Math.max(0, page - 1))}
                  disabled={page === 0}
                  className="px-4 py-2 text-sm font-medium text-gray-700 dark:text-gray-300 bg-white dark:bg-gray-700 border border-gray-300 dark:border-gray-600 rounded-lg hover:bg-gray-50 dark:hover:bg-gray-650 disabled:opacity-50 disabled:cursor-not-allowed transition-colors"
                >
                  Previous
                </button>
                <span className="text-sm text-gray-600 dark:text-gray-400">
                  Page {page + 1} of {totalPages}
                </span>
                <button
                  onClick={() => setCurrentPage(Math.min(totalPages - 1, page + 1))}
                  disabled={page >= totalPages - 1}
                  className="px-4 py-2 text-sm font-medium text-gray-700 dark:text-gray-300 bg-white dark:bg-gray-700 border border-gray-300 dark:border-gray-600 rounded-lg hover:bg-gray-50 dark:hover:bg-gray-650 disabled:opacity-50 disabled:cursor-not-allowed transition-colors"
                >
                  Next
                </button>
              </div>
            )}
          </>
        )}
      </div>
    </div>
  );
}

/** One tab with its total in the label and, while any entry on it is open, the open count beside it. */
function TabButton({
  active,
  openCount,
  onClick,
  children,
}: {
  active: boolean;
  openCount: number;
  onClick: () => void;
  children: ReactNode;
}) {
  return (
    <button
      onClick={onClick}
      className={`inline-flex items-center gap-1.5 px-3 py-1.5 text-sm font-medium rounded-md transition-colors ${
        active
          ? "bg-purple-100 text-purple-700 dark:bg-purple-900 dark:text-purple-200"
          : "text-gray-600 hover:text-gray-900 dark:text-gray-400 dark:hover:text-gray-200"
      }`}
    >
      {children}
      {openCount > 0 && (
        <span
          className="px-1.5 py-0.5 text-xs font-semibold rounded-full bg-purple-600 text-white dark:bg-purple-500"
          title={`${openCount} not marked Done`}
        >
          {openCount} open
        </span>
      )}
    </button>
  );
}

/** A count in the stats row that narrows the list when clicked; clicking it again clears the filter. */
function StatButton({
  value,
  label,
  active,
  onClick,
  activeLabel,
  inactiveLabel,
  muted = false,
}: {
  value: number;
  label: string;
  active: boolean;
  onClick: () => void;
  activeLabel: string;
  inactiveLabel: string;
  muted?: boolean;
}) {
  return (
    <button
      onClick={onClick}
      aria-pressed={active}
      title={active ? activeLabel : inactiveLabel}
      className={`text-gray-600 dark:text-gray-300 px-2 py-0.5 rounded-md transition-colors ${
        active
          ? muted
            ? "bg-gray-200 dark:bg-gray-700 ring-1 ring-gray-300 dark:ring-gray-600"
            : "bg-purple-100 dark:bg-purple-900 ring-1 ring-purple-300 dark:ring-purple-700"
          : "hover:bg-gray-100 dark:hover:bg-gray-700"
      }`}
    >
      <span className={`font-semibold ${muted ? "text-gray-500" : "text-purple-600 dark:text-purple-400"}`}>{value}</span> {label}
    </button>
  );
}

/** The entry's reference as people quote it (same shape as a session report id), after a separator dot. */
function FeedbackIdTag({ id }: { id?: string | null }) {
  if (!id) return null;
  return (
    <>
      <span aria-hidden="true">·</span>
      <span className="inline-flex items-center font-mono flex-shrink-0">
        {id}
        <CopyButton value={id} title="Copy feedback id" />
      </span>
    </>
  );
}
