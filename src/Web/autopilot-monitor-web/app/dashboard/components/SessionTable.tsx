"use client";

import { sessionUrl } from "@/lib/routes";
import { useRouter } from "next/navigation";
import Link from "next/link";
import type { Route } from "next";
import { useState, useEffect, useRef, useMemo, useDeferredValue } from "react";
import { Session } from "../types";
import { trackEvent } from "@/lib/appInsights";
import { fuzzyContains } from "@/lib/fuzzy";
import { isTypingInField } from "@/lib/keyboardTarget";
import { buildUniqueValuesByField } from "./uniqueValuesByField";
import {
  SESSION_SEARCH_FIELDS,
  buildSessionSearchMatcher,
  matchedSearchField,
  parseSessionSearchQuery,
} from "../lib/sessionSearchQuery";
import { SessionStatusBadge } from "@/components/SessionStatusBadge";
import { startedLabel } from "../lib/startedLabel";
import { BLOCKED_ICON_PATH, sessionBlockOf, sessionBlockTooltip } from "@/lib/sessionBlock";
import { TenantFilterBar } from "./TenantFilterBar";
import type { DeleteTarget } from "../hooks/useDeleteSession";
import type { BlockTarget } from "../hooks/useBlockDevice";
import { BULK_MAX_TARGETS, addSelections } from "../hooks/bulkActions";
import { canAdministerTenant, type TenantScopeUser } from "@/lib/tenantScope";

// Column definition for the session table
interface ColumnDef {
  key: string;
  label: string;
  defaultVisible: boolean;
  adminOnly?: boolean;
  globalOnly?: boolean;
  sortKey?: keyof Session;
  // Session field used for column-level filtering; if set, column is filterable
  filterKey?: keyof Session;
}

const ALL_COLUMNS: ColumnDef[] = [
  { key: "device", label: "Device", defaultVisible: true, sortKey: "deviceName" },
  { key: "tenantId", label: "Tenant ID", defaultVisible: false, globalOnly: true },
  { key: "model", label: "Model", defaultVisible: true, sortKey: "model", filterKey: "manufacturer" },
  { key: "status", label: "Status", defaultVisible: true, sortKey: "status", filterKey: "status" },
  { key: "eventCount", label: "Events", defaultVisible: true, sortKey: "eventCount" },
  { key: "duration", label: "Duration", defaultVisible: true, sortKey: "durationSeconds" },
  { key: "started", label: "Started", defaultVisible: true, sortKey: "startedAt" },
  { key: "country", label: "Country", defaultVisible: false, sortKey: "geoCountry", filterKey: "geoCountry" },
  { key: "apiLatency", label: "API Latency", defaultVisible: false, sortKey: "avgApiLatencyMs" },
  { key: "connection", label: "Connection", defaultVisible: false, sortKey: "connectionType", filterKey: "connectionType" },
  { key: "agentVersion", label: "Agent Version", defaultVisible: false, sortKey: "agentVersion", filterKey: "agentVersion" },
  { key: "osName", label: "OS Name", defaultVisible: false, sortKey: "osName", filterKey: "osName" },
  { key: "osBuild", label: "OS Build", defaultVisible: false, sortKey: "osBuild", filterKey: "osBuild" },
  { key: "osDisplayVersion", label: "OS Version", defaultVisible: false, sortKey: "osDisplayVersion", filterKey: "osDisplayVersion" },
  { key: "osEdition", label: "OS Edition", defaultVisible: false, sortKey: "osEdition", filterKey: "osEdition" },
  { key: "osLanguage", label: "OS Language", defaultVisible: false, sortKey: "osLanguage", filterKey: "osLanguage" },
  { key: "groupTag", label: "Group Tag", defaultVisible: false, sortKey: "autopilotGroupTag", filterKey: "autopilotGroupTag" },
  { key: "actions", label: "Actions", defaultVisible: true, adminOnly: true },
];

const STORAGE_KEY = "sessionTable_visibleColumns";

/** Search operators shown as marks inside the empty search field (lib/sessionSearchQuery.ts parses them). */
const SEARCH_OPERATOR_HINTS = ["model=", "manufacturer=", "-term", ">30"] as const;

// Toolbar actions are tertiary: plain text buttons, a tint only while their mode is on.
const TOOL_BUTTON = "inline-flex items-center gap-1.5 px-2.5 py-1.5 rounded-md text-sm font-medium transition-colors";
const TOOL_BUTTON_IDLE = "text-gray-600 hover:bg-gray-100 hover:text-gray-900";
const TOOL_BUTTON_ON = "text-blue-700 bg-blue-50 hover:bg-blue-100";
const PAGER_BUTTON = "px-3 py-1.5 rounded-md border border-gray-300 bg-white text-sm font-medium text-gray-700 hover:bg-gray-50 transition-colors disabled:opacity-50 disabled:cursor-not-allowed";

/** Context labels beside the status (join type, profile, device kind): neutral outline, never a state color. */
const CONTEXT_PILL = "px-2 inline-flex items-center gap-1 text-xs leading-[18px] font-medium rounded-full border border-gray-300 bg-gray-50 text-gray-600";

function getInitialVisibleColumns(): Set<string> {
  if (typeof window !== "undefined") {
    try {
      const stored = localStorage.getItem(STORAGE_KEY);
      if (stored) {
        return new Set(JSON.parse(stored));
      }
    } catch { /* ignore */ }
  }
  return new Set(ALL_COLUMNS.filter((c) => c.defaultVisible).map((c) => c.key));
}

interface SessionTableProps {
  sessions: Session[];
  filteredSessions: Session[];
  sortedSessions: Session[];
  paginatedSessions: Session[];
  searchQuery: string;
  onSearchQueryChange: (query: string) => void;
  statusFilter: string | null;
  onStatusFilterChange: (status: string | null) => void;
  sortColumn: keyof Session | null;
  sortDirection: "asc" | "desc";
  onSort: (column: keyof Session) => void;
  currentPage: number;
  totalPages: number;
  onPreviousPage: () => void;
  onNextPage: () => void;
  sessionsPerPage: number;
  onSessionsPerPageChange: (value: number) => void;
  hasMore: boolean;
  loadingMore: boolean;
  loadingAll: boolean;
  onLoadAll: () => void;
  /** Server-side search sweep for the current search query (dropdown "Search all sessions"). */
  onSearchAll: () => void;
  adminMode: boolean;
  globalAdminMode: boolean;
  tenantIdFilter: string;
  onTenantIdFilterChange: (value: string) => void;
  onTenantIdFilterSubmit: () => void;
  onTenantIdFilterClear: () => void;
  tenantList: { tenantId: string; domainName: string }[];
  /** tenantId -> domain, shared with the dashboard's search filter (one source for display and search). */
  tenantDomainById: Map<string, string>;
  blockedDevicesSet: Set<string>;
  isActivationPending: boolean;
  user: TenantScopeUser | null;
  /** The caller's own tenant: a tenant Admin may delete only its sessions (canAdministerTenant). */
  ownTenantId: string;
  columnFilters: Record<string, Set<string>>;
  onColumnFiltersChange: (filters: Record<string, Set<string>>) => void;
  /** Opens the delete confirm for one session (row icon) or many (Select mode). */
  onDeleteSessions: (targets: DeleteTarget[]) => void;
  /**
   * Sessions currently awaiting the cascade worker's `sessionDeleted` SignalR notification.
   * When this set contains a session id, the action cell renders a spinner instead of the
   * delete button so the user can see that the click was accepted and the row is being
   * drained server-side.
   */
  pendingDeletions: ReadonlySet<string>;
  /** Opens the block confirm for one device (row icon) or many (Select mode). */
  onBlockDevices: (targets: BlockTarget[]) => void;
  fullWidth: boolean;
  onToggleFullWidth: () => void;
  /** Builds the row's navigation target. Defaults to `/sessions/{id}`; a cross-tenant viewer overrides it to
   * append `?tenantId=` so a delegated viewer opens the session in the managed tenant's (read-only) context.
   * Receives the whole session because the target tenant is per-row (session.tenantId), not derivable from id. */
  sessionLinkTarget?: (session: Session) => Route;
}

export function SessionTable({
  sessions,
  filteredSessions,
  sortedSessions,
  paginatedSessions,
  searchQuery,
  onSearchQueryChange,
  statusFilter,
  onStatusFilterChange,
  sortColumn,
  sortDirection,
  onSort,
  currentPage,
  totalPages,
  onPreviousPage,
  onNextPage,
  sessionsPerPage,
  onSessionsPerPageChange,
  hasMore,
  loadingMore,
  loadingAll,
  onLoadAll,
  onSearchAll,
  adminMode,
  globalAdminMode,
  tenantIdFilter,
  onTenantIdFilterChange,
  onTenantIdFilterSubmit,
  onTenantIdFilterClear,
  tenantList,
  tenantDomainById,
  blockedDevicesSet,
  isActivationPending,
  user,
  ownTenantId,
  columnFilters,
  onColumnFiltersChange,
  onDeleteSessions,
  pendingDeletions,
  onBlockDevices,
  fullWidth,
  onToggleFullWidth,
  sessionLinkTarget,
}: SessionTableProps) {
  const router = useRouter();
  const linkFor = (session: Session) =>
    sessionLinkTarget ? sessionLinkTarget(session) : sessionUrl(session.sessionId);
  const [visibleColumns, setVisibleColumns] = useState<Set<string>>(getInitialVisibleColumns);
  const [showColumnSelector, setShowColumnSelector] = useState(false);
  const [openFilterColumn, setOpenFilterColumn] = useState<string | null>(null);
  const columnSelectorRef = useRef<HTMLDivElement>(null);
  const filterDropdownRef = useRef<HTMLDivElement>(null);
  const searchDropdownRef = useRef<HTMLDivElement>(null);
  const [showSearchSuggestions, setShowSearchSuggestions] = useState(false);
  const [searchSelectedIndex, setSearchSelectedIndex] = useState(-1);

  // Select mode: opt-in multi-select for bulk delete / block. Off by default so the table
  // looks and navigates exactly as before; while on, row clicks toggle selection instead of
  // opening the session and a checkbox column appears that is NOT part of the column selector.
  const [selectMode, setSelectMode] = useState(false);
  const [selectedIds, setSelectedIds] = useState<Set<string>>(() => new Set());
  // Anchor for Shift+click range selection (within the current page).
  const lastToggledIdRef = useRef<string | null>(null);

  // Fuzzy-match sessions by multiple fields for search dropdown (two-phase: exact then Levenshtein)
  interface SearchSuggestion {
    session: Session;
    matchedField: string;
    matchedValue: string;
    isExact: boolean;
  }

  // Defer expensive suggestion scans so rapid typing keeps the input responsive.
  const deferredSearchQuery = useDeferredValue(searchQuery);

  const searchSuggestions = useMemo<SearchSuggestion[]>(() => {
    const q = deferredSearchQuery.trim().toLowerCase();
    if (q.length < 2 || sessions.length === 0) return [];
    if (/^[><]=?\s*\d+$/.test(q)) return [];
    // Same grammar as the list filter (terms AND-ed, `-`, quotes, `field=value`).
    const parsed = parseSessionSearchQuery(deferredSearchQuery);
    const matcher = buildSessionSearchMatcher(deferredSearchQuery);
    if (!matcher) return [];

    const exactResults: SearchSuggestion[] = [];
    const fuzzyResults: SearchSuggestion[] = [];
    const seen = new Set<string>();

    // Phase 1: sessions the query matches (highest priority), labelled with the field
    // that satisfied it — a qualified term names the field the user meant.
    for (const session of sessions) {
      if (exactResults.length >= 8) break;
      if (seen.has(session.sessionId)) continue;
      // Tenant domain is not a Session field -- it comes from the tenant list (cross-tenant only).
      const domain = globalAdminMode ? tenantDomainById.get(session.tenantId) : undefined;
      if (!matcher(session, domain)) continue;
      const hit = matchedSearchField(parsed, session) ?? (domain ? { label: "Tenant", value: domain } : null);
      if (!hit) continue;
      seen.add(session.sessionId);
      exactResults.push({ session, matchedField: hit.label, matchedValue: hit.value, isExact: true });
    }

    // Phase 2: Levenshtein fuzzy matches (fill remaining slots) — only for a single free
    // term of 3+ chars; a qualifier or an exclusion states intent too precisely to fuzz.
    const [only] = parsed.include;
    const fuzzable = parsed.include.length === 1 && parsed.exclude.length === 0 && !only.field && only.text.length >= 3;
    if (fuzzable && exactResults.length < 8) {
      const needle = only.text;
      const maxDist = needle.length <= 4 ? 1 : 2;
      for (const session of sessions) {
        if (exactResults.length + fuzzyResults.length >= 8) break;
        if (seen.has(session.sessionId)) continue;
        for (const f of SESSION_SEARCH_FIELDS) {
          const val = session[f.key];
          if (val != null && fuzzyContains(String(val), needle, maxDist)) {
            seen.add(session.sessionId);
            fuzzyResults.push({ session, matchedField: f.label, matchedValue: String(val), isExact: false });
            break;
          }
        }
      }
    }

    return [...exactResults, ...fuzzyResults];
  }, [deferredSearchQuery, sessions, globalAdminMode, tenantDomainById]);

  // Persist visible columns to localStorage
  useEffect(() => {
    localStorage.setItem(STORAGE_KEY, JSON.stringify([...visibleColumns]));
  }, [visibleColumns]);

  // Close dropdowns on outside click
  useEffect(() => {
    function handleClickOutside(e: MouseEvent) {
      if (columnSelectorRef.current && !columnSelectorRef.current.contains(e.target as Node)) {
        setShowColumnSelector(false);
      }
      if (filterDropdownRef.current && !filterDropdownRef.current.contains(e.target as Node)) {
        setOpenFilterColumn(null);
      }
      if (searchDropdownRef.current && !searchDropdownRef.current.contains(e.target as Node)) {
        setShowSearchSuggestions(false);
      }
    }
    if (showColumnSelector || openFilterColumn || showSearchSuggestions) {
      document.addEventListener("mousedown", handleClickOutside);
      return () => document.removeEventListener("mousedown", handleClickOutside);
    }
  }, [showColumnSelector, openFilterColumn, showSearchSuggestions]);

  // Compute unique values for every filterable field in a single pass over sessions.
  // Memoized so that header re-renders pay only a map lookup, not N × O(sessions).
  const uniqueValuesByField = useMemo(
    () =>
      buildUniqueValuesByField(
        sessions,
        ALL_COLUMNS.map((c) => c.filterKey).filter((k): k is keyof Session => !!k),
      ),
    [sessions],
  );

  // Status pill counts in one pass, keyed on the list — the pills used to filter it once per status.
  const statusCounts = useMemo(() => {
    const counts: Record<string, number> = {};
    for (const s of sessions) counts[s.status] = (counts[s.status] ?? 0) + 1;
    return counts;
  }, [sessions]);

  const activeFilterCount = Object.values(columnFilters).reduce(
    (sum, s) => sum + (s.size > 0 ? 1 : 0), 0
  );

  const toggleColumn = (key: string) => {
    setVisibleColumns((prev) => {
      const next = new Set(prev);
      if (next.has(key)) {
        next.delete(key);
      } else {
        next.add(key);
      }
      return next;
    });
  };

  const resetColumns = () => {
    setVisibleColumns(new Set(ALL_COLUMNS.filter((c) => c.defaultVisible).map((c) => c.key)));
  };

  // Filter columns based on mode and visibility
  const activeColumns = ALL_COLUMNS.filter((col) => {
    if (col.adminOnly && !adminMode) return false;
    if (col.globalOnly && !globalAdminMode) return false;
    return visibleColumns.has(col.key);
  });

  // Columns available for the selector (exclude mode-gated ones that aren't applicable)
  const selectableColumns = ALL_COLUMNS.filter((col) => {
    if (col.adminOnly && !adminMode) return false;
    if (col.globalOnly && !globalAdminMode) return false;
    return true;
  });

  // Select mode needs the admin-only actions; derive instead of syncing state when admin
  // mode flips off underneath an open selection.
  const selecting = selectMode && adminMode;
  const canBlock = globalAdminMode && !!user?.isGlobalAdmin;
  const colSpan = activeColumns.length + (selecting ? 1 : 0);

  // A delegated admin or Global Reader with an own Admin role sees foreign tenants' rows too; the
  // backend refuses every write there, so those rows get no delete icon and no checkbox.
  const canAdminister = (s: Session) => canAdministerTenant(user, s.tenantId, ownTenantId);
  const isSelectable = (s: Session) => !pendingDeletions.has(s.sessionId) && canAdminister(s);

  // Effective selection = selected ∩ currently visible (filtered) ∩ not already queued for
  // deletion, cut to BULK_MAX_TARGETS. Derived at read time so rows that vanish (deleted,
  // filtered out) or get queued drop out of the count without an effect. The cut is the
  // invariant every bulk action relies on; the handlers below only keep the UI honest.
  const selectedSessions = useMemo(() => {
    if (!selecting || selectedIds.size === 0) return [] as Session[];
    return sortedSessions
      .filter((s) => selectedIds.has(s.sessionId) && !pendingDeletions.has(s.sessionId))
      .slice(0, BULK_MAX_TARGETS);
  }, [selecting, selectedIds, sortedSessions, pendingDeletions]);

  // Remaining capacity under the cap, measured against the effective selection so stale ids
  // (rows deleted or filtered out since they were picked) never block new picks.
  const selectionRoom = Math.max(0, BULK_MAX_TARGETS - selectedSessions.length);
  const atSelectionCap = selecting && selectionRoom === 0;

  const exitSelectMode = () => {
    setSelectMode(false);
    setSelectedIds(new Set());
    lastToggledIdRef.current = null;
  };

  const toggleSelection = (session: Session, shiftKey: boolean) => {
    if (!isSelectable(session)) return;
    const anchor = lastToggledIdRef.current;
    setSelectedIds((prev) => {
      if (shiftKey && anchor) {
        const ids = paginatedSessions.map((s) => s.sessionId);
        const a = ids.indexOf(anchor);
        const b = ids.indexOf(session.sessionId);
        if (a >= 0 && b >= 0) {
          const range = paginatedSessions.slice(Math.min(a, b), Math.max(a, b) + 1).filter(isSelectable);
          return addSelections(prev, range.map((s) => s.sessionId), selectionRoom);
        }
      }
      if (prev.has(session.sessionId)) {
        const next = new Set(prev);
        next.delete(session.sessionId);
        return next;
      }
      return addSelections(prev, [session.sessionId], selectionRoom);
    });
    lastToggledIdRef.current = session.sessionId;
  };

  const selectablePage = paginatedSessions.filter(isSelectable);
  const pageSelectedCount = selectablePage.filter((s) => selectedIds.has(s.sessionId)).length;
  const allPageSelected = selectablePage.length > 0 && pageSelectedCount === selectablePage.length;
  const togglePage = () => {
    setSelectedIds((prev) => {
      if (allPageSelected) {
        const next = new Set(prev);
        for (const s of selectablePage) next.delete(s.sessionId);
        return next;
      }
      return addSelections(prev, selectablePage.map((s) => s.sessionId), selectionRoom);
    });
  };

  // Esc leaves Select mode — unless the user is typing in a field (search, filters).
  useEffect(() => {
    if (!selecting) return;
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key !== "Escape" || isTypingInField(e.target)) return;
      setSelectMode(false);
      setSelectedIds(new Set());
      lastToggledIdRef.current = null;
    };
    document.addEventListener("keydown", onKeyDown);
    return () => document.removeEventListener("keydown", onKeyDown);
  }, [selecting]);

  const requestBulkDelete = () => {
    if (selectedSessions.length === 0) return;
    trackEvent("session_bulk_delete_requested", { count: selectedSessions.length });
    onDeleteSessions(selectedSessions.map((s) => ({
      sessionId: s.sessionId,
      tenantId: s.tenantId,
      deviceName: s.deviceName || s.serialNumber,
    })));
  };

  const requestBulkBlock = () => {
    if (selectedSessions.length === 0) return;
    trackEvent("session_bulk_block_requested", { count: selectedSessions.length });
    onBlockDevices(selectedSessions.map((s) => ({
      serialNumber: s.serialNumber,
      tenantId: s.tenantId,
      deviceName: s.deviceName || s.serialNumber,
    })));
  };

  return (
    <div className="mt-4 bg-white shadow rounded-lg">
      <div className="px-6 pt-5">
      <div className="flex items-center justify-between mb-3 gap-3 flex-wrap">
        <h2 className="text-base font-semibold text-gray-900">
          Sessions{" "}
          <span className="font-normal text-gray-500">{sessions.length}{hasMore ? '+' : ''}</span>
          {filteredSessions.length !== sessions.length && (
            <span className="text-sm font-normal text-gray-500 ml-2">
              ({filteredSessions.length} filtered)
            </span>
          )}
        </h2>
        <div className="flex items-center gap-2">
          {/* Activation status badge - only shown while the tenant is not activated yet */}
          {isActivationPending && (
            <span className="inline-flex items-center gap-1.5 px-3 py-1 rounded-full text-xs font-semibold bg-amber-100 text-amber-800 border border-amber-200 shrink-0">
              <svg className="w-3 h-3" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2.5} d="M12 8v4l3 3m6-3a9 9 0 11-18 0 9 9 0 0118 0z" />
              </svg>
              Activation pending
            </span>
          )}

          {/* Select mode toggle — admin only, because every bulk action needs the admin actions */}
          {adminMode && (
            <button
              onClick={() => {
                if (selecting) { exitSelectMode(); return; }
                trackEvent("session_select_mode_entered", {});
                setSelectMode(true);
              }}              className={`${TOOL_BUTTON} ${selecting ? TOOL_BUTTON_ON : TOOL_BUTTON_IDLE}`}
              title={selecting ? "Leave selection mode" : "Select multiple sessions to delete or block them at once"}
              aria-pressed={selecting}
            >
              <svg className="w-3.5 h-3.5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M9 12l2 2 4-4M5 4h14a1 1 0 011 1v14a1 1 0 01-1 1H5a1 1 0 01-1-1V5a1 1 0 011-1z" />
              </svg>
              {selecting ? "Done" : "Select"}
            </button>
          )}

          {/* Full-width toggle */}
          <button
            onClick={onToggleFullWidth}            className={`${TOOL_BUTTON} ${fullWidth ? TOOL_BUTTON_ON : TOOL_BUTTON_IDLE}`}
            title={fullWidth ? "Switch to default width" : "Expand to full width"}
            aria-pressed={fullWidth}
          >
            {fullWidth ? (
              // collapse: arrows pointing inward (>-<)
              <svg className="w-3.5 h-3.5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M3 12h18M3 8l4 4-4 4M21 8l-4 4 4 4" />
              </svg>
            ) : (
              // expand: arrows pointing outward (<-->)
              <svg className="w-3.5 h-3.5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M3 12h18M7 8l-4 4 4 4M17 8l4 4-4 4" />
              </svg>
            )}
            <span className="hidden sm:inline">{fullWidth ? "Default" : "Full width"}</span>
          </button>

          {/* Column Selector */}
          <div className="relative" ref={columnSelectorRef}>
            <button
              onClick={() => setShowColumnSelector(!showColumnSelector)}              className={`${TOOL_BUTTON} ${TOOL_BUTTON_IDLE}`}
              title="Configure visible columns"
            >
              <svg className="w-3.5 h-3.5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M9 17V7m0 10a2 2 0 01-2 2H5a2 2 0 01-2-2V7a2 2 0 012-2h2a2 2 0 012 2m0 10a2 2 0 002 2h2a2 2 0 002-2M9 7a2 2 0 012-2h2a2 2 0 012 2m0 10V7m0 10a2 2 0 002 2h2a2 2 0 002-2V7a2 2 0 00-2-2h-2a2 2 0 00-2 2" />
              </svg>
              Columns
            </button>
            {showColumnSelector && (
              <div className="absolute left-0 sm:left-auto sm:right-0 top-full mt-1 w-56 bg-white rounded-lg shadow-lg border border-gray-200 z-50 py-2">
                <div className="px-3 py-1.5 text-xs font-semibold text-gray-400 uppercase tracking-wider flex items-center justify-between">
                  <span>Toggle Columns</span>
                  <button
                    onClick={resetColumns}
                    className="text-blue-500 hover:text-blue-700 normal-case font-medium tracking-normal"
                  >
                    Reset
                  </button>
                </div>
                <div className="border-t border-gray-100 mt-1 pt-1">
                  {selectableColumns.map((col) => (
                    <label
                      key={col.key}
                      className="flex items-center gap-2 px-3 py-1.5 hover:bg-gray-50 cursor-pointer text-sm text-gray-700"
                    >
                      <input
                        type="checkbox"
                        checked={visibleColumns.has(col.key)}
                        onChange={() => toggleColumn(col.key)}
                        className="rounded border-gray-300 text-green-600 focus:ring-green-500 h-3.5 w-3.5"
                      />
                      {col.label}
                    </label>
                  ))}
                </div>
              </div>
            )}
          </div>
        </div>
      </div>

      {/* Tenant ID Filter (Global Admin only) */}
      {globalAdminMode && (
        <TenantFilterBar
          tenantIdFilter={tenantIdFilter}
          onChange={onTenantIdFilterChange}
          onSubmit={onTenantIdFilterSubmit}
          onClear={onTenantIdFilterClear}
          tenantList={tenantList}
        />
      )}

      {/* Search Input with Fuzzy Suggestions */}
      <div className="mb-3 relative" ref={searchDropdownRef}>
        <svg className="pointer-events-none absolute left-3 top-1/2 h-4 w-4 -translate-y-1/2 text-gray-400" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2} aria-hidden="true">
          <path strokeLinecap="round" strokeLinejoin="round" d="M21 21l-6-6m2-5a7 7 0 11-14 0 7 7 0 0114 0z" />
        </svg>
        <input
          type="text"
          aria-label="Search sessions. Narrow with model=, manufacturer=, -term, or a duration such as >30"
          placeholder="Search by device, serial, model, status, session ID or country"
          value={searchQuery}
          onChange={(e) => {
            onSearchQueryChange(e.target.value);
            setShowSearchSuggestions(true);
            setSearchSelectedIndex(-1);
          }}
          onFocus={() => {
            if (searchSuggestions.length > 0) setShowSearchSuggestions(true);
          }}
          onKeyDown={(e) => {
            if (showSearchSuggestions && searchSuggestions.length > 0) {
              if (e.key === "ArrowDown") {
                e.preventDefault();
                setSearchSelectedIndex((i) => Math.min(i + 1, searchSuggestions.length - 1));
                return;
              }
              if (e.key === "ArrowUp") {
                e.preventDefault();
                setSearchSelectedIndex((i) => Math.max(i - 1, -1));
                return;
              }
              if (e.key === "Enter" && searchSelectedIndex >= 0) {
                e.preventDefault();
                const selected = searchSuggestions[searchSelectedIndex];
                setShowSearchSuggestions(false);
                setSearchSelectedIndex(-1);
                router.push(linkFor(selected.session));
                return;
              }
              if (e.key === "Escape") {
                setShowSearchSuggestions(false);
                return;
              }
            }
          }}
          className="w-full pl-9 pr-10 py-2 border border-gray-300 rounded-lg text-base sm:text-sm text-gray-900 placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
        />
        {!searchQuery && (
          <span className="pointer-events-none absolute inset-y-0 right-3 hidden lg:flex items-center gap-1.5 font-mono text-xs text-gray-500" aria-hidden="true">
            {SEARCH_OPERATOR_HINTS.map((hint) => (
              <span key={hint} className="rounded bg-gray-100 px-1.5 py-0.5">{hint}</span>
            ))}
          </span>
        )}
        {searchQuery && (
          <button
            onClick={() => {
              onSearchQueryChange("");
              setShowSearchSuggestions(false);
            }}
            className="absolute right-3 top-1/2 -translate-y-1/2 text-gray-400 hover:text-gray-600 transition-colors"
            title="Clear search"
          >
            <svg className="w-5 h-5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M6 18L18 6M6 6l12 12" />
            </svg>
          </button>
        )}
        {/* Search suggestions dropdown */}
        {showSearchSuggestions && searchSuggestions.length > 0 && (
          <div className="absolute z-50 mt-1 w-full bg-white border border-gray-200 rounded-lg shadow-lg max-h-80 overflow-y-auto">
            {searchSuggestions.map((s, idx) => {
              const statusColors: Record<string, string> = {
                Succeeded: "text-green-600",
                Failed: "text-red-600",
                InProgress: "text-blue-600",
                Pending: "text-amber-600",
                Stalled: "text-orange-600",
                // Reclassification states — mirror SessionStatusBadge (sky = awaiting user, slate = incomplete)
                AwaitingUser: "text-sky-600",
                Incomplete: "text-slate-600",
              };
              return (
                <button
                  key={s.session.sessionId}
                  onClick={() => {
                    setShowSearchSuggestions(false);
                    setSearchSelectedIndex(-1);
                    router.push(linkFor(s.session));
                  }}
                  className={`w-full text-left px-4 py-2.5 flex items-center gap-3 transition-colors ${
                    idx === searchSelectedIndex ? "bg-blue-50" : "hover:bg-gray-50"
                  }`}
                >
                  <span className="text-gray-400 flex-shrink-0">
                    <svg className="w-4 h-4" fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2}>
                      <path strokeLinecap="round" strokeLinejoin="round" d="M9 5H7a2 2 0 00-2 2v12a2 2 0 002 2h10a2 2 0 002-2V7a2 2 0 00-2-2h-2M9 5a2 2 0 002 2h2a2 2 0 002-2M9 5a2 2 0 012-2h2a2 2 0 012 2" />
                    </svg>
                  </span>
                  <div className="min-w-0 flex-1">
                    <div className="flex items-center gap-2">
                      <p className="text-sm font-medium text-gray-900 truncate">
                        {s.session.deviceName || s.session.serialNumber || s.session.sessionId}
                      </p>
                      <span className={`text-[10px] font-semibold ${statusColors[s.session.status] ?? "text-gray-500"}`}>
                        {s.session.status}
                      </span>
                      {!s.isExact && (
                        <span className="text-[9px] font-medium text-amber-600 bg-amber-50 px-1.5 py-0.5 rounded-full">
                          fuzzy
                        </span>
                      )}
                    </div>
                    <p className="text-xs text-gray-500 truncate">
                      <span className="text-gray-400">Matched: </span>
                      <span className="font-medium text-blue-600">{s.matchedField}</span>
                      <span className="text-gray-300 mx-1">&middot;</span>
                      {s.matchedValue}
                      {s.session.serialNumber && s.matchedField !== "Serial" && (
                        <span><span className="text-gray-300 mx-1">&middot;</span>{s.session.serialNumber}</span>
                      )}
                    </p>
                  </div>
                </button>
              );
            })}
            {/* Hint when more sessions may exist on the server */}
            {hasMore && searchSuggestions.length < 8 && (
              <div className="border-t border-gray-100 px-4 py-2.5 flex items-center justify-between">
                {loadingMore ? (
                  <span className="text-xs text-gray-400 flex items-center gap-1.5">
                    <svg className="w-3 h-3 animate-spin" viewBox="0 0 24 24" fill="none">
                      <circle className="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" strokeWidth="4" />
                      <path className="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z" />
                    </svg>
                    Searching... ({sessions.length} sessions loaded)
                  </span>
                ) : (
                  <>
                    <span className="text-xs text-gray-400">
                      Searching {sessions.length} loaded sessions
                    </span>
                    <button
                      onClick={() => {
                        setShowSearchSuggestions(false);
                        onSearchAll();
                      }}
                      className="text-xs font-medium text-green-700 hover:text-green-800 transition-colors"
                    >
                      Search all sessions
                    </button>
                  </>
                )}
              </div>
            )}
          </div>
        )}
      </div>

      {/* Status Filter Badges */}
      <div className="mb-4 flex items-center gap-2 flex-wrap">
        {(["Succeeded", "InProgress", "Pending", "Stalled", "AwaitingUser", "Failed", "Incomplete"] as const).map((status) => {
          // Dot and active tint mirror SessionStatusBadge.
          const config: Record<string, { dot: string; active: string; label: string }> = {
            Succeeded: { dot: "bg-green-600", active: "bg-green-50 text-green-800 border-green-300 dark:text-green-300", label: "Succeeded" },
            InProgress: { dot: "bg-blue-600", active: "bg-blue-50 text-blue-800 border-blue-300 dark:text-blue-300", label: "In Progress" },
            Pending: { dot: "bg-amber-500", active: "bg-amber-50 text-amber-800 border-amber-300 dark:text-amber-300", label: "Pending" },
            Stalled: { dot: "bg-orange-600", active: "bg-orange-50 text-orange-800 border-orange-300 dark:text-orange-300", label: "Stalled" },
            AwaitingUser: { dot: "bg-sky-600", active: "bg-sky-50 text-sky-800 border-sky-300 dark:text-sky-300", label: "Awaiting User" },
            Failed: { dot: "bg-red-600", active: "bg-red-50 text-red-800 border-red-300 dark:text-red-300", label: "Failed" },
            Incomplete: { dot: "bg-slate-500", active: "bg-slate-100 text-slate-700 border-slate-300 dark:text-slate-300", label: "Incomplete" },
          };
          const c = config[status];
          const count = statusCounts[status] ?? 0;
          const isActive = statusFilter === status;
          return (
            <button
              key={status}
              onClick={() => { if (!isActive) trackEvent("session_filter_applied", { filterType: "status", value: status }); onStatusFilterChange(isActive ? null : status); }}              aria-pressed={isActive}
              className={`inline-flex items-center gap-1.5 px-2.5 py-1 rounded-full text-xs font-medium border transition-colors cursor-pointer ${
                isActive ? c.active : `bg-white border-gray-200 hover:bg-gray-50 ${count === 0 ? "text-gray-500" : "text-gray-700"}`
              }`}
            >
              <span className={`h-2 w-2 rounded-full ${c.dot}`} aria-hidden="true" />
              {c.label}
              <span className={`tabular-nums ${isActive ? "" : "text-gray-500"}`}>{count}</span>
            </button>
          );
        })}
        {statusFilter && (
          <button
            onClick={() => onStatusFilterChange(null)}
            className="inline-flex items-center gap-1 px-2 py-1 rounded-full text-xs text-gray-500 hover:text-gray-700 hover:bg-gray-100 transition-colors cursor-pointer"
            title="Clear filter"
          >
            <svg className="w-3 h-3" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M6 18L18 6M6 6l12 12" />
            </svg>
            Clear
          </button>
        )}
        {activeFilterCount > 0 && (
          <span className="inline-flex items-center gap-1.5 ml-2 px-2.5 py-1 rounded-full text-xs font-medium bg-blue-50 text-blue-700 border border-blue-200">
            <svg className="w-3 h-3" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M3 4a1 1 0 011-1h16a1 1 0 011 1v2.586a1 1 0 01-.293.707l-6.414 6.414a1 1 0 00-.293.707V17l-4 4v-6.586a1 1 0 00-.293-.707L3.293 7.293A1 1 0 013 6.586V4z" />
            </svg>
            {activeFilterCount} column filter{activeFilterCount > 1 ? "s" : ""} active
            <button
              onClick={() => onColumnFiltersChange({})}
              className="ml-0.5 hover:text-blue-900 transition-colors"
              title="Clear all column filters"
            >
              <svg className="w-3 h-3" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M6 18L18 6M6 6l12 12" />
              </svg>
            </button>
          </span>
        )}
      </div>

      {/* Bulk action bar — only while selecting, sits directly above the table so the
          status / column filters above stay usable (filter Failed → select page → delete). */}
      {selecting && (
        <div className="mb-3 flex items-center gap-2 flex-wrap rounded-lg border border-blue-200 bg-blue-50 px-3 py-2">
          <span className="text-sm font-medium text-blue-900 mr-1">
            {selectedSessions.length} selected
          </span>
          <button
            onClick={requestBulkDelete}
            disabled={selectedSessions.length === 0}
            className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg text-xs font-medium text-white bg-red-600 hover:bg-red-700 transition-colors disabled:opacity-50 disabled:cursor-not-allowed"
            title="Delete the selected sessions"
          >
            <svg className="h-3.5 w-3.5" fill="none" viewBox="0 0 24 24" stroke="currentColor">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M19 7l-.867 12.142A2 2 0 0116.138 21H7.862a2 2 0 01-1.995-1.858L5 7m5 4v6m4-6v6m1-10V4a1 1 0 00-1-1h-4a1 1 0 00-1 1v3M4 7h16" />
            </svg>
            Delete{selectedSessions.length > 0 ? ` ${selectedSessions.length}` : ""}
          </button>
          {canBlock && (
            <button
              onClick={requestBulkBlock}
              disabled={selectedSessions.length === 0}
              className="inline-flex items-center gap-1.5 px-3 py-1.5 rounded-lg text-xs font-medium text-white bg-orange-600 hover:bg-orange-700 transition-colors disabled:opacity-50 disabled:cursor-not-allowed"
              title="Block the devices of the selected sessions for 24 hours"
            >
              <svg className="h-3.5 w-3.5" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M18.364 18.364A9 9 0 005.636 5.636m12.728 12.728A9 9 0 015.636 5.636m12.728 12.728L5.636 5.636" />
              </svg>
              Block{selectedSessions.length > 0 ? ` ${selectedSessions.length}` : ""}
            </button>
          )}
          <button
            onClick={() => { setSelectedIds(new Set()); lastToggledIdRef.current = null; }}
            disabled={selectedIds.size === 0}
            className="px-2 py-1.5 text-xs font-medium text-blue-700 hover:text-blue-900 transition-colors disabled:opacity-50 disabled:cursor-not-allowed"
          >
            Clear
          </button>
          {atSelectionCap ? (
            <span className="text-xs font-medium text-blue-800 ml-1">
              Limit of {BULK_MAX_TARGETS} sessions per bulk action reached
            </span>
          ) : (
            <span className="hidden md:inline text-xs text-blue-700/70 ml-1">
              Click rows to select · Shift+click for a range · Esc when done
            </span>
          )}
          <button
            onClick={exitSelectMode}
            className="ml-auto px-3 py-1.5 rounded-lg text-xs font-medium text-blue-700 bg-white border border-blue-200 hover:bg-blue-100 transition-colors"
          >
            Done
          </button>
        </div>
      )}

      </div>

      <div className="overflow-x-auto border-t border-gray-200">
        <table className="min-w-full divide-y divide-gray-200">
          <thead>
            <tr>
              {selecting && (
                <th scope="col" className="w-8 pl-4 pr-1 py-3">
                  <input
                    type="checkbox"
                    checked={allPageSelected}
                    ref={(el) => { if (el) el.indeterminate = pageSelectedCount > 0 && !allPageSelected; }}
                    onChange={togglePage}
                    disabled={selectablePage.length === 0 || (atSelectionCap && !allPageSelected)}
                    className="rounded border-gray-300 text-blue-600 focus:ring-blue-500 h-4 w-4 cursor-pointer disabled:cursor-not-allowed"
                    title={allPageSelected ? "Deselect this page" : "Select this page"}
                    aria-label={allPageSelected ? "Deselect all sessions on this page" : "Select all sessions on this page"}
                  />
                </th>
              )}
              {activeColumns.map((col) => {
                if (col.sortKey) {
                  return (
                    <SortableHeader
                      key={col.key}
                      column={col.sortKey}
                      currentSort={sortColumn}
                      direction={sortDirection}
                      onSort={onSort}
                      className={["eventCount", "duration", "started", "country", "apiLatency", "connection", "agentVersion", "osName", "osBuild", "osDisplayVersion", "osEdition", "osLanguage", "groupTag"].includes(col.key) ? "px-3" : undefined}
                      align={col.key === "eventCount" || col.key === "duration" ? "right" : undefined}
                      filterKey={col.filterKey}
                      filterValues={col.filterKey ? uniqueValuesByField[col.filterKey] : undefined}
                      activeFilter={col.filterKey ? columnFilters[col.filterKey] : undefined}
                      isFilterOpen={openFilterColumn === col.key}
                      onFilterToggle={() => setOpenFilterColumn(openFilterColumn === col.key ? null : col.key)}
                      onFilterChange={(field, values) => {
                        onColumnFiltersChange({ ...columnFilters, [field]: values });
                      }}
                      filterDropdownRef={openFilterColumn === col.key ? filterDropdownRef : undefined}
                    >
                      {col.label}
                    </SortableHeader>
                  );
                }
                // Non-sortable headers (tenantId, actions)
                if (col.key === "actions") {
                  return (
                    <th key={col.key} scope="col" className="pl-3 pr-4 py-3 text-right text-xs font-medium text-gray-500 uppercase tracking-wider">
                      Actions
                    </th>
                  );
                }
                return (
                  <th key={col.key} scope="col" className="px-6 py-3 text-left text-xs font-medium text-gray-500 uppercase tracking-wider">
                    {col.label}
                  </th>
                );
              })}
            </tr>
          </thead>
          <tbody className={`divide-y divide-gray-100 ${selecting ? "select-none" : ""}`}>
            {paginatedSessions.length === 0 ? (
              <tr>
                <td colSpan={colSpan} className="px-6 py-8 text-center text-gray-500">
                  {loadingMore ? (
                    <span className="inline-flex items-center gap-2">
                      <svg className="animate-spin h-4 w-4" viewBox="0 0 24 24">
                        <circle className="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" strokeWidth="4" fill="none" />
                        <path className="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z" />
                      </svg>
                      Loading sessions...
                    </span>
                  ) : (
                    "No sessions found matching your search."
                  )}
                </td>
              </tr>
            ) : (
              paginatedSessions.map((session) => {
                const isSelected = selecting && selectedIds.has(session.sessionId);
                // At the cap only deselecting is left; unselected rows read as inert.
                const selectable = isSelectable(session) && (isSelected || !atSelectionCap);
                return (
              <tr
                key={session.sessionId}
                onClick={(e) => {
                  if (selecting) { toggleSelection(session, e.shiftKey); return; }
                  trackEvent("session_opened", { sessionId: session.sessionId, status: session.status ?? "" });
                  router.push(linkFor(session));
                }}
                aria-selected={selecting ? isSelected : undefined}
                className={`transition-colors ${
                  isSelected ? "bg-blue-50 hover:bg-blue-100" : "hover:bg-gray-50"
                } ${selecting && !selectable ? "cursor-default" : "cursor-pointer"}`}
              >
                {selecting && (
                  <td className="w-8 pl-4 pr-1 py-3">
                    <input
                      type="checkbox"
                      checked={isSelected}
                      readOnly
                      disabled={!selectable}
                      onClick={(e) => { e.stopPropagation(); toggleSelection(session, e.shiftKey); }}
                      className="rounded border-gray-300 text-blue-600 focus:ring-blue-500 h-4 w-4 cursor-pointer disabled:cursor-not-allowed"
                      aria-label={`Select ${session.deviceName || session.serialNumber}`}
                    />
                  </td>
                )}
                {activeColumns.map((col) => (
                  <SessionCell
                    key={col.key}
                    columnKey={col.key}
                    session={session}
                    href={selecting ? null : linkFor(session)}
                    globalAdminMode={globalAdminMode}
                    blockedDevicesSet={blockedDevicesSet}
                    user={user}
                    selectMode={selecting}
                    canDelete={canAdminister(session)}
                    onDeleteSessions={onDeleteSessions}
                    isDeletionPending={pendingDeletions.has(session.sessionId)}
                    onBlockDevices={onBlockDevices}
                    tenantDomainById={tenantDomainById}
                  />
                ))}
              </tr>
                );
              })
            )}
          </tbody>
        </table>
      </div>

      {/* Footer — the page size, plus a single Prev/Next surface that transparently fetches the next
          server batch when the user pages past locally-loaded sessions. Paging renders whenever there's
          somewhere to navigate (more local pages OR more on the server); the page size always does. */}
      <div className="px-6 py-3 border-t border-gray-200 flex items-center justify-between gap-3 flex-wrap">
        {/* On phones the page info and "Load all" stack vertically so the link sits
            far left on its own line — not right next to the Previous button where
            it gets tapped by accident. */}
        <div className="flex flex-col items-start gap-1 sm:flex-row sm:items-center sm:gap-3">
          {(totalPages > 1 || hasMore) && (
            <>
              <span className="text-sm text-gray-600">
                Page {currentPage} of {totalPages}{hasMore ? '+' : ''} ({sortedSessions.length}{hasMore ? '+' : ''} total sessions)
              </span>
              {hasMore && (
                <button
                  onClick={() => {
                    trackEvent("session_load_all_clicked", { loadedSessions: sessions.length });
                    onLoadAll();
                  }}
                  disabled={loadingMore}
                  className="whitespace-nowrap text-sm font-medium text-green-700 hover:text-green-800 hover:underline transition-colors disabled:opacity-50 disabled:cursor-not-allowed disabled:no-underline"
                  title="Fetch all remaining sessions from the server so sorting and filters cover everything"
                >
                  {loadingAll ? "Loading all..." : "Load all"}
                </button>
              )}
            </>
          )}
        </div>
        <div className="flex shrink-0 items-center gap-2">
          <select
            value={sessionsPerPage}
            onChange={(e) => onSessionsPerPageChange(Number(e.target.value))}
            className="px-2 py-1.5 rounded-md text-sm text-gray-700 bg-white border border-gray-300 hover:bg-gray-50 transition-colors cursor-pointer focus:outline-none focus:ring-2 focus:ring-green-500"
            title="Sessions per page"
          >
            {[5, 10, 15, 20, 50, 100].map((n) => (
              <option key={n} value={n}>{n} per page</option>
            ))}
          </select>
          {(totalPages > 1 || hasMore) && (
            <>
              <button
                onClick={onPreviousPage}
                disabled={currentPage === 1 || loadingMore}
                className={PAGER_BUTTON}
              >
                <span className="sm:hidden">← Prev.</span>
                <span className="hidden sm:inline">← Previous</span>
              </button>
              <button
                onClick={onNextPage}
                disabled={(currentPage >= totalPages && !hasMore) || loadingMore}
                className={`${PAGER_BUTTON} inline-flex items-center gap-2`}
              >
                {loadingMore && (
                  <svg className="animate-spin h-4 w-4" viewBox="0 0 24 24">
                    <circle className="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" strokeWidth="4" fill="none" />
                    <path className="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z" />
                  </svg>
                )}
                Next →
              </button>
            </>
          )}
        </div>
      </div>
    </div>
  );
}

/** Invisible cell-filling anchor so the browser's native context menu (open in new
 * tab, copy link) and middle/ctrl+click work on session rows. Visually nothing — the
 * row keeps its exact current look; navigation UX is unchanged because plain clicks
 * still do an SPA push via Link. Cells with their own interactive content or title
 * tooltips (status badges, tenant copy button, actions) must NOT render this overlay
 * as it would sit above them and swallow their hover/click. aria-hidden + tabIndex -1
 * keep it out of tab order and screen readers — the row's click target is unchanged. */
function RowLinkOverlay({ href, session }: { href: Route | null; session: Session }) {
  // Select mode passes null: rows toggle selection instead of navigating.
  if (!href) return null;
  return (
    <Link
      href={href}
      prefetch={false}
      tabIndex={-1}
      aria-hidden="true"
      draggable={false}
      className="absolute inset-0"
      onClick={(e) => {
        // Link handles the navigation itself; stop the row's onClick from double-pushing.
        e.stopPropagation();
        trackEvent("session_opened", { sessionId: session.sessionId, status: session.status ?? "" });
      }}
    />
  );
}

function SessionCell({
  columnKey,
  session,
  href,
  globalAdminMode,
  blockedDevicesSet,
  user,
  selectMode,
  canDelete,
  onDeleteSessions,
  isDeletionPending,
  onBlockDevices,
  tenantDomainById,
}: {
  columnKey: string;
  session: Session;
  /** Null while selecting — cells then render no navigation overlay. */
  href: Route | null;
  globalAdminMode: boolean;
  blockedDevicesSet: Set<string>;
  user: { isGlobalAdmin?: boolean } | null;
  /** Row-level action icons are hidden while selecting; the bulk bar owns the actions then. */
  selectMode: boolean;
  /** The caller may delete this session (canAdministerTenant); otherwise the row shows no delete icon. */
  canDelete: boolean;
  onDeleteSessions: (targets: DeleteTarget[]) => void;
  /** True when the V2 cascade has been queued for this session and we're awaiting `sessionDeleted`. */
  isDeletionPending: boolean;
  onBlockDevices: (targets: BlockTarget[]) => void;
  tenantDomainById: Map<string, string>;
}) {
  // The session's own block record reaches every role; the GA live list adds whole-device blocks.
  const sessionBlock = sessionBlockOf(session);
  switch (columnKey) {
    case "device":
      return (
        <td className="relative px-6 py-3 whitespace-nowrap">
          <RowLinkOverlay href={href} session={session} />
          <div className="text-sm font-medium text-gray-900">
            {session.deviceName || session.serialNumber}
          </div>
          <div className="text-sm text-gray-500">
            {session.serialNumber}
          </div>
        </td>
      );

    case "tenantId": {
      const tenantDomain = tenantDomainById.get(session.tenantId);
      return (
        <td className="px-6 py-3 whitespace-nowrap">
          <button
            onClick={(e) => {
              e.stopPropagation();
              navigator.clipboard.writeText(session.tenantId);
            }}
            className="group flex items-center gap-1 text-xs font-mono text-gray-600 hover:text-green-600 transition-colors"
            title={session.tenantId}
          >
            <span>{session.tenantId.split('-').slice(0, 2).join('-')}...</span>
            <svg className="w-3 h-3 opacity-0 group-hover:opacity-100 transition-opacity flex-shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M8 16H6a2 2 0 01-2-2V6a2 2 0 012-2h8a2 2 0 012 2v2m-6 12h8a2 2 0 002-2v-8a2 2 0 00-2-2h-8a2 2 0 00-2 2v8a2 2 0 002 2z" />
            </svg>
          </button>
          {tenantDomain && (
            <div
              className="mt-0.5 text-xs text-gray-500 truncate max-w-[220px]"
              title={tenantDomain}
            >
              {tenantDomain}
            </div>
          )}
        </td>
      );
    }

    case "model":
      return (
        <td className="relative px-6 py-3 whitespace-nowrap">
          <RowLinkOverlay href={href} session={session} />          <div className="text-sm text-gray-700">
            {session.model || "Unknown model"}
          </div>
          <div className="text-sm text-gray-500">
            {session.manufacturer || "Unknown manufacturer"}
          </div>
        </td>
      );

    case "status":
      return (
        <td className="px-6 py-3 whitespace-nowrap">
          {/* Qualifier pills stack BELOW the status badge (flex-col) so extra badges
              (Hybrid / Self-Deploying / Blocked) never widen the status column. */}
          <div className="flex flex-col items-start gap-1">
            <SessionStatusBadge status={session.status} failureReason={session.failureReason} adminMarkedAction={session.adminMarkedAction} reconcileReason={session.reconcileReason} espSoftFailure={session.espSoftFailure} />
            {session.isHybridJoin && (
              <span
                className={CONTEXT_PILL}
                title="Hybrid Azure AD Join"
              >
                Hybrid
              </span>
            )}
            {session.isSelfDeployingProfile && (
              <span
                className={CONTEXT_PILL}
                title="Self-deploying Autopilot profile (kiosk/shared device)"
              >
                Self-Deploying
              </span>
            )}
            {session.isCloudPc && (
              <span
                className={CONTEXT_PILL}
                title="Windows 365 Cloud PC (agent-detected W365 markers)"
              >
                Cloud PC
              </span>
            )}
            {(sessionBlock || blockedDevicesSet.has(`${session.tenantId}:${session.serialNumber}`)) && (
              <span
                className="px-2 inline-flex items-center gap-1 text-xs leading-5 font-semibold rounded-full bg-orange-100 text-orange-800"
                title={sessionBlock ? sessionBlockTooltip(sessionBlock) : "Device is currently blocked"}
              >
                <svg className="w-3 h-3" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d={BLOCKED_ICON_PATH} />
                </svg>
                Blocked
              </span>
            )}
          </div>
        </td>
      );

    case "eventCount":
      return (        <td className="relative px-3 py-3 whitespace-nowrap text-right text-sm tabular-nums text-gray-600">
          <RowLinkOverlay href={href} session={session} />
          {session.eventCount}
        </td>
      );

    case "duration":
      return (        <td className="relative px-3 py-3 whitespace-nowrap text-right text-sm tabular-nums text-gray-600">
          <RowLinkOverlay href={href} session={session} />
          {Math.round((session.durationSeconds ?? 0) / 60)} min
        </td>
      );

    case "started": {      // Two lines keep the column narrow so more columns fit on one page; the tooltip has the full timestamp.
      const started = startedLabel(session.startedAt);
      return (
        <td className="relative px-3 py-3 whitespace-nowrap" title={new Date(session.startedAt).toLocaleString()}>
          <RowLinkOverlay href={href} session={session} />
          <div className="text-sm text-gray-700">{started.time}</div>
          <div className="text-sm text-gray-500">{started.day}</div>
        </td>
      );
    }

    case "country":
      return (
        <td className="px-3 py-3 whitespace-nowrap text-sm text-gray-500">
          {session.geoCountry ? (
            <span title={[session.geoCity, session.geoRegion, session.geoCountry].filter(Boolean).join(", ")}>
              {session.geoCountry}
            </span>
          ) : (
            <span className="text-gray-300">—</span>
          )}
        </td>
      );

    case "apiLatency":
      return (
        <td className="px-3 py-3 whitespace-nowrap text-sm text-gray-500">
          {(session.avgApiLatencyMs ?? 0) > 0 ? (
            <span title={`Agent→backend HTTP round-trip${session.apiRequestCount ? ` across ${session.apiRequestCount} requests` : ""}`}>
              {Math.round(session.avgApiLatencyMs!)} ms
            </span>
          ) : (
            <span className="text-gray-300">—</span>
          )}
        </td>
      );

    case "connection":
      return (
        <td className="px-3 py-3 whitespace-nowrap text-sm text-gray-500">
          {session.connectionType ? (
            <span title="Active network connection during enrollment (last reported state)">
              {session.connectionType}
            </span>
          ) : (
            <span className="text-gray-300">—</span>
          )}
        </td>
      );

    case "agentVersion": {
      const fullVersion = session.agentVersion || "";
      const shortVersion = fullVersion.split("+")[0];
      return (
        <td className="px-3 py-3 whitespace-nowrap text-sm text-gray-500 font-mono">
          {shortVersion ? (
            <span title={fullVersion}>{shortVersion}</span>
          ) : (
            <span className="text-gray-300">—</span>
          )}
        </td>
      );
    }

    case "osName":
      return (
        <td className="relative px-3 py-3 whitespace-nowrap text-sm text-gray-500">
          <RowLinkOverlay href={href} session={session} />
          {session.osName || <span className="text-gray-300">—</span>}
        </td>
      );

    case "osBuild":
      return (
        <td className="relative px-3 py-3 whitespace-nowrap text-sm text-gray-500 font-mono">
          <RowLinkOverlay href={href} session={session} />
          {session.osBuild || <span className="text-gray-300">—</span>}
        </td>
      );

    case "osDisplayVersion":
      return (
        <td className="relative px-3 py-3 whitespace-nowrap text-sm text-gray-500">
          <RowLinkOverlay href={href} session={session} />
          {session.osDisplayVersion || <span className="text-gray-300">—</span>}
        </td>
      );

    case "osEdition":
      return (
        <td className="relative px-3 py-3 whitespace-nowrap text-sm text-gray-500">
          <RowLinkOverlay href={href} session={session} />
          {session.osEdition || <span className="text-gray-300">—</span>}
        </td>
      );

    case "osLanguage":
      return (
        <td className="relative px-3 py-3 whitespace-nowrap text-sm text-gray-500">
          <RowLinkOverlay href={href} session={session} />
          {session.osLanguage || <span className="text-gray-300">—</span>}
        </td>
      );

    case "groupTag":
      return (
        <td className="relative px-3 py-3 whitespace-nowrap text-sm text-gray-500">
          <RowLinkOverlay href={href} session={session} />
          {session.autopilotGroupTag || <span className="text-gray-300">—</span>}
        </td>
      );

    case "actions":
      return (
        <td className="pl-3 pr-4 py-3 whitespace-nowrap text-right text-sm font-medium">
          <div className="flex items-center justify-end gap-2">
            {globalAdminMode && user?.isGlobalAdmin && !isDeletionPending && !selectMode && (
              <button
                onClick={(e) => {
                  e.stopPropagation();
                  onBlockDevices([{ serialNumber: session.serialNumber, tenantId: session.tenantId, deviceName: session.deviceName || session.serialNumber }]);
                }}
                className="text-gray-400 hover:text-orange-600 transition-colors"
                title="Block device"
              >
                <svg className="h-5 w-5" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M18.364 18.364A9 9 0 005.636 5.636m12.728 12.728A9 9 0 015.636 5.636m12.728 12.728L5.636 5.636" />
                </svg>
              </button>
            )}
            {isDeletionPending ? (
              // V2 cascade in flight — render a disabled spinner so the user knows the click
              // was accepted and the row will disappear when the worker fires `sessionDeleted`.
              // Plan §5 PR5 finding 3.
              <span
                className="inline-flex items-center text-gray-400"
                title="Deletion queued — cascade worker is draining this session"
                aria-label="Deletion in progress"
              >
                <svg className="animate-spin h-5 w-5" viewBox="0 0 24 24" fill="none" stroke="currentColor">
                  <circle cx="12" cy="12" r="10" strokeWidth="3" className="opacity-25" />
                  <path d="M4 12a8 8 0 018-8" strokeWidth="3" className="opacity-75" />
                </svg>
              </span>
            ) : selectMode || !canDelete ? null : (
              <button
                onClick={(e) => {
                  e.stopPropagation();
                  onDeleteSessions([{ sessionId: session.sessionId, tenantId: session.tenantId, deviceName: session.deviceName || session.serialNumber }]);
                }}
                className="text-gray-400 hover:text-red-600 transition-colors"
                title="Delete session"
              >
                <svg className="h-5 w-5" fill="none" viewBox="0 0 24 24" stroke="currentColor">
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M19 7l-.867 12.142A2 2 0 0116.138 21H7.862a2 2 0 01-1.995-1.858L5 7m5 4v6m4-6v6m1-10V4a1 1 0 00-1-1h-4a1 1 0 00-1 1v3M4 7h16" />
                </svg>
              </button>
            )}
          </div>
        </td>
      );

    default:
      return <td className="px-3 py-3" />;
  }
}

function SortableHeader({
  column,
  currentSort,
  direction,
  onSort,
  children,
  className,
  filterKey,
  filterValues,
  activeFilter,
  isFilterOpen,
  onFilterToggle,
  onFilterChange,
  filterDropdownRef,
  align,
}: {
  column: keyof Session;
  currentSort: keyof Session | null;
  direction: "asc" | "desc";
  onSort: (column: keyof Session) => void;
  children: React.ReactNode;
  className?: string;
  filterKey?: keyof Session;
  filterValues?: string[];
  activeFilter?: Set<string>;
  isFilterOpen?: boolean;
  onFilterToggle?: () => void;
  onFilterChange?: (field: keyof Session, values: Set<string>) => void;
  filterDropdownRef?: React.Ref<HTMLDivElement>;
  /** Numeric columns align right, header included, so the digits line up for comparison. */
  align?: "right";
}) {
  const isActive = currentSort === column;
  const hasActiveFilter = activeFilter && activeFilter.size > 0;
  const [filterSearch, setFilterSearch] = useState("");

  const filteredFilterValues = filterValues?.filter(v =>
    v.toLowerCase().includes(filterSearch.toLowerCase())
  );

  return (
    <th      className={`py-3 ${align === "right" ? "text-right" : "text-left"} text-xs font-medium text-gray-500 uppercase tracking-wider select-none relative ${className ?? "px-6"}`}
    >
      <div className={`flex items-center gap-1 ${align === "right" ? "justify-end" : ""}`}>
        <button
          onClick={() => onSort(column)}
          className="flex items-center gap-1 hover:text-gray-700 transition-colors cursor-pointer"
        >
          {children}
          <span className="text-gray-400">
            {isActive ? (direction === "asc" ? "↑" : "↓") : "↕"}
          </span>
        </button>
        {filterKey && onFilterToggle && (
          <button
            onClick={(e) => {
              e.stopPropagation();
              onFilterToggle();
            }}
            className={`p-0.5 rounded transition-colors ${hasActiveFilter ? "text-green-700 hover:text-green-800" : "text-gray-300 hover:text-gray-500"}`}
            title={hasActiveFilter ? `Filtered (${activeFilter!.size} selected)` : "Filter this column"}
          >
            <svg className="w-3 h-3" fill={hasActiveFilter ? "currentColor" : "none"} stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M3 4a1 1 0 011-1h16a1 1 0 011 1v2.586a1 1 0 01-.293.707l-6.414 6.414a1 1 0 00-.293.707V17l-4 4v-6.586a1 1 0 00-.293-.707L3.293 7.293A1 1 0 013 6.586V4z" />
            </svg>
          </button>
        )}
      </div>

      {/* Filter Dropdown */}
      {isFilterOpen && filterKey && filterValues && onFilterChange && (
        <div
          ref={filterDropdownRef}
          className="absolute left-0 top-full mt-1 w-52 bg-white rounded-lg shadow-lg border border-gray-200 z-50 py-2"
          onClick={(e) => e.stopPropagation()}
        >
          {/* Search within filter values */}
          {filterValues.length > 8 && (
            <div className="px-2 pb-2">
              <input
                type="text"
                placeholder="Search..."
                value={filterSearch}
                onChange={(e) => setFilterSearch(e.target.value)}
                className="w-full px-2 py-1 text-xs border border-gray-200 rounded text-gray-700 placeholder-gray-400 focus:outline-none focus:ring-1 focus:ring-green-500"
                onClick={(e) => e.stopPropagation()}
              />
            </div>
          )}
          <div className="max-h-48 overflow-y-auto">
            {(filteredFilterValues ?? filterValues).map((value) => {
              const isChecked = activeFilter?.has(value) ?? false;
              return (
                <label
                  key={value}
                  className="flex items-center gap-2 px-3 py-1 hover:bg-gray-50 cursor-pointer text-xs text-gray-700 normal-case tracking-normal font-normal"
                >
                  <input
                    type="checkbox"
                    checked={isChecked}
                    onChange={() => {
                      const next = new Set(activeFilter ?? []);
                      if (isChecked) {
                        next.delete(value);
                      } else {
                        next.add(value);
                      }
                      onFilterChange(filterKey, next);
                    }}
                    className="rounded border-gray-300 text-green-600 focus:ring-green-500 h-3 w-3"
                  />
                  <span className="truncate">{value}</span>
                </label>
              );
            })}
            {filteredFilterValues?.length === 0 && (
              <div className="px-3 py-2 text-xs text-gray-400">No matches</div>
            )}
          </div>
          {hasActiveFilter && (
            <div className="border-t border-gray-100 mt-1 pt-1 px-3">
              <button
                onClick={() => onFilterChange(filterKey, new Set())}
                className="text-xs text-blue-500 hover:text-blue-700 font-medium normal-case tracking-normal"
              >
                Clear filter
              </button>
            </div>
          )}
        </div>
      )}
    </th>
  );
}

