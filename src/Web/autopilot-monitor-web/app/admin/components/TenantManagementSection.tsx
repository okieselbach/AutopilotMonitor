"use client";

import { Suspense, useState, useEffect, useMemo } from "react";
import type {
  AppHomingDeniedResponse,
  AppHomingRequest,
  DelegatedSlotUsageResponse,
  GetPreviewNotificationEmailResponse,
  GetTenantDeviceEndpointsResponse,
  OffboardResponse,
  PatchTenantPlanRequest,
  PlanTierDefinitionsResponse,
  PreviewWhitelistActionResponse,
  ReleaseDelegatedSlotHoldRequest,
  SaveNotificationEmailRequest,
  SetTenantPlanTierResponse,
  TenantConfiguration as WireTenantConfiguration,
  TenantDeviceEndpointItem,
  TenantOffboardingStatusResponse,
  UpdateTenantAppHomingResponse,
} from "@/lib/generated/wire-types.generated";
import { useSearchParams } from "next/navigation";
import { api } from "@/lib/api";
import { ApiError, apiErrorText, fetchJson, fetchOk, jsonBody } from "@/lib/apiClient";
import { CONFIG_PATH_PREFIX, invalidateCachedAuthFetch } from "@/lib/cachedAuthFetch";
import { classifyClientId, legacyConfigured } from "@/lib/authApp";
import { hasAnyDeviceValidation } from "@/lib/deviceValidation";
import { appHomingErrorMessage } from "@/lib/appHoming";
import { trackEvent } from "@/lib/appInsights";
import { patchTenantConfigFields } from "@/lib/tenantConfigSave";
import { tenantEditorPatch } from "./tenantEditorFields";
import { PEER_BENCHMARK_CHOICES, peerBenchmarkParticipation } from "./peerBenchmarkParticipation";
import { AdminNotifications } from "../AdminNotifications";
import { TenantAdminSection } from "./TenantAdminSection";
import { IdentityBindingsSection } from "./IdentityBindingsSection";
import { TenantDomainsSection } from "./TenantDomainsSection";
import { AppHomingConfirmDialog } from "./AppHomingConfirmDialog";
import { OffboardTenantConfirmDialog } from "./OffboardTenantConfirmDialog";
import { useCanMutatePlatform } from "@/hooks/useCanMutatePlatform";
import { viewAsUrl } from "@/lib/routes";
import { matchesTenantSearch, notificationEmailFor, parseTenantSearch } from "./tenantSearch";
import {
  EMPTY_FILTERS,
  activeFilterCount,
  editionLabel,
  effectiveEdition,
  facetCounts,
  facetOption,
  isOffboardingTombstone,
  matchesTenantFilters,
  onWaitlist,
  planOverview,
  toggleFacetValue,
  visibleFacets,
  type FacetKey,
  type TenantFilterContext,
  type TenantFilters,
} from "./tenantFilters";
import { TenantFilterChips, TenantFilterMenu } from "./TenantFilterMenu";
import { entraNotFoundPill, regionCode, regionOverview, regionTitle, type TenantRegionFields } from "./tenantRegions";
import { RegionBreakdown } from "./RegionBreakdown";
import {
  endpointBadges,
  endpointFacetValues,
  indexTenantEndpoints,
  parseMigrationSetting,
  targetLabel,
  tenantKey,
  type TenantEndpointView,
} from "./tenantEndpoints";
import { ModalPortal } from "@/components/ModalPortal";

/** "Pro (MSP)" / "Pro (Trial)" / "Pro" / "Community" for the plan-save confirmation. */
function effectiveEditionLabel(edition: unknown, source: unknown): string {
  if (edition !== "pro") return "Community";
  if (source === "msp") return "Pro (MSP)";
  if (source === "trial") return "Pro (Trial)";
  return "Pro";
}

/**
 * The tenant row as the backend serves it. Saves send only what changed: the editor's fields via
 * PATCH config/{tenantId}/fields (D-290), plan and trial via the presence-sensitive PATCH plan.
 * D-207 types the bodies against the wire.
 */
export type TenantConfiguration = WireTenantConfiguration;

/** Small "New app" / "Legacy app" indicator for the dual app-reg parallel window. */
function HomingBadge({ clientId }: { clientId?: string | null }) {
  const kind = classifyClientId(clientId);
  const styles =
    kind === "primary" ? "bg-sky-100 text-sky-800"
    : kind === "legacy" ? "bg-gray-100 text-gray-600"
    : "bg-amber-100 text-amber-800";
  const label = kind === "primary" ? "New app" : kind === "legacy" ? "Legacy app" : "Unknown app";
  return (
    <span className={`inline-flex items-center px-2 py-1 rounded-full text-xs font-medium ${styles}`}>
      {label}
    </span>
  );
}

// The neutral outline pill for context that is no state (D-100). A fixed height keeps it as high as
// the filled badges beside it at any zoom (the browser rounds a 1px border to device pixels).
const CONTEXT_PILL = "inline-flex h-6 items-center px-2 rounded-full text-xs font-medium border border-gray-300 bg-gray-100 text-gray-600";

/**
 * The tenant's Entra region as a neutral context pill (D-100); nothing until the region is known. While Entra
 * does not know the tenant the same pill says so instead (D-453).
 */
function RegionPill({ tenant }: { tenant: TenantRegionFields }) {
  const notFound = entraNotFoundPill(tenant);
  const code = notFound?.text ?? regionCode(tenant);
  if (!code) return null;
  return (
    <span className={CONTEXT_PILL} title={notFound?.title ?? regionTitle(tenant) ?? undefined}>
      {code}
    </span>
  );
}

/**
 * Where the tenant's devices report to, and whether the agent migration setting pins the tenant
 * (tenantEndpoints.ts). The address is context like the region; a fallback and a pin are states.
 */
function EndpointPills({ view, ownEntry }: { view: TenantEndpointView | undefined; ownEntry: string | undefined }) {
  return (
    <>
      {endpointBadges(view, ownEntry, (ms) => new Date(ms).toLocaleString()).map((badge) => (
        <span
          key={badge.tone}
          title={badge.title}
          className={
            badge.tone === "context"
              ? CONTEXT_PILL
              : `inline-flex items-center px-2 py-1 rounded-full text-xs font-medium ${facetOption("endpoint", badge.tone === "attention" ? "falls-back" : "pinned")?.badgeClass}`
          }
        >
          {badge.text}
        </span>
      ))}
    </>
  );
}

export interface TenantManagementSectionProps {
  tenants: TenantConfiguration[];
  loadingTenants: boolean;
  fetchTenants: () => void;
  previewApproved: Set<string>;
  setPreviewApproved: React.Dispatch<React.SetStateAction<Set<string>>>;
  /** Welcome-mail addresses keyed by lowercased tenant id (see AdminConfigContext). */
  notificationEmails: Record<string, string>;
  setNotificationEmails: React.Dispatch<React.SetStateAction<Record<string, string>>>;
  /**
   * The saved agent migration setting of the platform configuration: the global target and the
   * tenants' own entries as JSON. Both null while that configuration is not loaded; the list
   * then marks no tenant as pinned.
   */
  migrateGlobalTarget: string | null;
  migrateTenantOverridesJson: string | null;
  setTenants: React.Dispatch<React.SetStateAction<TenantConfiguration[]>>;
  getAccessToken: () => Promise<string | null>;
  setError: (error: string | null) => void;
  setSuccessMessage: (message: string | null) => void;
}

export function TenantManagementSection(props: TenantManagementSectionProps) {
  // useSearchParams() in the inner component requires a Suspense boundary for
  // static prerender (this section renders inside the prerendered
  // /admin/tenants/management page).
  return (
    <Suspense fallback={null}>
      <TenantManagementSectionInner {...props} />
    </Suspense>
  );
}

function TenantManagementSectionInner({
  tenants,
  loadingTenants,
  fetchTenants,
  previewApproved,
  setPreviewApproved,
  notificationEmails,
  setNotificationEmails,
  migrateGlobalTarget,
  migrateTenantOverridesJson,
  setTenants,
  getAccessToken,
  setError,
  setSuccessMessage,
}: TenantManagementSectionProps) {
  // Read-only Global Readers may view tenants (incl. config report) but not edit them.
  const canMutate = useCanMutatePlatform();
  // Deep link from GA notifications: ?tenantId=… seeds the search box once, so the
  // list opens filtered to the tenant the notification is about. Seeded via the
  // useState initializer when the param is present at mount; the adjust-during-render
  // block below covers a param that only appears on a later soft navigation.
  const searchParams = useSearchParams();
  const tenantIdParam = searchParams?.get("tenantId") ?? null;
  const [searchQuery, setSearchQuery] = useState(() => tenantIdParam ?? "");
  const [seededSearch, setSeededSearch] = useState(tenantIdParam !== null);
  if (!seededSearch && tenantIdParam) {
    setSeededSearch(true);
    setSearchQuery(tenantIdParam);
  }
  // Mount-time clock for trial-expiry checks — render must stay pure
  // (react-hooks/purity); day-granularity expiry doesn't need a live clock.
  const [nowMs] = useState(() => Date.now());
  const [filters, setFilters] = useState<TenantFilters>(EMPTY_FILTERS);
  // Which backend address every tenant's devices report to: one request for all tenants, repeated
  // by the refresh button. null until it answered and after a failure: the list then says so
  // instead of showing nothing or an older answer.
  const [endpointItems, setEndpointItems] = useState<TenantDeviceEndpointItem[] | null>(null);
  const [endpointsFailed, setEndpointsFailed] = useState(false);
  const [endpointsReload, setEndpointsReload] = useState(0);
  useEffect(() => {
    let cancelled = false;
    fetchJson<GetTenantDeviceEndpointsResponse>(api.metrics.globalTenantDeviceEndpoints(), getAccessToken)
      .then((data) => {
        if (cancelled) return;
        setEndpointItems(data.endpoints ?? []);
        setEndpointsFailed(false);
      })
      .catch(() => {
        if (cancelled) return;
        setEndpointItems(null);
        setEndpointsFailed(true);
      });
    return () => {
      cancelled = true;
    };
  }, [getAccessToken, endpointsReload]);
  const endpointViews = useMemo(() => (endpointItems ? indexTenantEndpoints(endpointItems) : null), [endpointItems]);
  const migrationSetting = useMemo(
    () => (migrateTenantOverridesJson === null ? null : parseMigrationSetting(migrateGlobalTarget, migrateTenantOverridesJson)),
    [migrateGlobalTarget, migrateTenantOverridesJson],
  );
  const ownMigrationEntry = (tenantId: string) => migrationSetting?.entries.get(tenantKey(tenantId));
  const [tenantSectionExpanded, setTenantSectionExpanded] = useState(false);
  const [editingTenant, setEditingTenant] = useState<TenantConfiguration | null>(null);
  const [savingTenant, setSavingTenant] = useState(false);
  const [savingPlan, setSavingPlan] = useState(false);
  // Delegated (MSP) slot usage of the tenant being edited (GET global/delegated-slots/{id}); null = not loaded.
  const [slotUsage, setSlotUsage] = useState<DelegatedSlotUsageResponse | null>(null);
  // SectionUsagePlans plan names — the valid values of the MCP usage-plan override select; null = not loaded.
  const [usagePlanNames, setUsagePlanNames] = useState<string[] | null>(null);
  const [releasingHold, setReleasingHold] = useState<string | null>(null);
  // Support escape hatch: end a removed customer's 24 h slot hold early (GlobalAdminOnly, audited).
  const handleReleaseHold = async (tenantId: string, invitationId: string) => {
    if (!canMutate) return;
    try {
      setReleasingHold(invitationId);
      setError(null);
      await fetchOk(api.delegatedSlots.releaseHold(tenantId), getAccessToken, {
        method: "POST",
        body: jsonBody<ReleaseDelegatedSlotHoldRequest>({ invitationId, all: false }),
      });
      setSlotUsage((prev) => prev
        ? { ...prev, holds: prev.holds.filter((h) => h.invitationId !== invitationId), used: Math.max(0, prev.used - 1) }
        : prev);
      setSuccessMessage("Slot hold released — the managing tenant can invite again now.");
      setTimeout(() => setSuccessMessage(null), 4000);
    } catch (err) {
      setError(apiErrorText(err, "Failed to release the hold"));
    } finally {
      setReleasingHold(null);
    }
  };
  const editingTenantId = editingTenant?.tenantId ?? null;
  useEffect(() => {
    if (!editingTenantId) return;
    let cancelled = false;
    fetchJson<DelegatedSlotUsageResponse>(api.delegatedSlots.get(editingTenantId), getAccessToken)
      .then((usage) => {
        if (!cancelled) setSlotUsage(usage);
      })
      .catch(() => {
        if (!cancelled) setSlotUsage(null);
      });
    return () => {
      cancelled = true;
    };
  }, [editingTenantId, getAccessToken]);
  useEffect(() => {
    // Loaded once per editor open (the definitions rarely change); a failed load leaves the select
    // with just the stored value + "edition default", so the editor stays usable.
    if (!editingTenantId) return;
    let cancelled = false;
    fetchJson<PlanTierDefinitionsResponse>(api.mcpUsage.planTiers(), getAccessToken)
      .then((data) => {
        if (!cancelled) setUsagePlanNames(data.tiers.map((t) => t.name.trim().toLowerCase()).filter(Boolean));
      })
      .catch(() => {
        if (!cancelled) setUsagePlanNames(null);
      });
    return () => {
      cancelled = true;
    };
  }, [editingTenantId, getAccessToken]);
  // Offboarding record, loaded only for a row the cascade owns (the Disabled-gate tombstone).
  // Keyed by the response's tenantId rather than reset on every editor switch: a record is
  // only ever rendered for the tenant it names (editingRecord below), so a stale one from a
  // previously opened editor can never show. null = no marker (never offboarded, or
  // Completed and already cleaned up).
  const [offboardingRecord, setOffboardingRecord] = useState<TenantOffboardingStatusResponse | null>(null);
  const [retryDialogOpen, setRetryDialogOpen] = useState(false);
  const [retrying, setRetrying] = useState(false);
  const [retryError, setRetryError] = useState<string | null>(null);
  const editingIsOffboarding = !!editingTenant && isOffboardingTombstone(editingTenant);
  const editingRecord =
    editingIsOffboarding && offboardingRecord && editingTenantId
      && offboardingRecord.tenantId.toLowerCase() === editingTenantId.toLowerCase()
      ? offboardingRecord
      : null;
  useEffect(() => {
    // A 404 (no marker) and any other failure both leave the card hidden: the Danger Zone then
    // shows the ordinary Offboard action, whose own resume/refusal messages still apply.
    if (!editingTenantId || !editingIsOffboarding) return;
    let cancelled = false;
    fetchJson<TenantOffboardingStatusResponse>(api.tenants.offboardingStatus(editingTenantId), getAccessToken)
      .then((record) => {
        if (!cancelled) setOffboardingRecord(record);
      })
      .catch(() => {
        if (!cancelled) setOffboardingRecord(null);
      });
    return () => {
      cancelled = true;
    };
  }, [editingTenantId, editingIsOffboarding, getAccessToken]);
  const [homingDialogTarget, setHomingDialogTarget] = useState<"primary" | "legacy" | null>(null);
  const [savingHoming, setSavingHoming] = useState(false);
  // Failures of the homing/offboard calls go into these instead of the page-level
  // error banner — that banner sits behind the editor modal (z-50) and the confirm
  // dialogs (z-[60]), so the user would never see the feedback.
  const [homingError, setHomingError] = useState<string | null>(null);
  const [offboardDialogOpen, setOffboardDialogOpen] = useState(false);
  const [offboarding, setOffboarding] = useState(false);
  const [offboardError, setOffboardError] = useState<string | null>(null);
  const [currentPage, setCurrentPage] = useState(0);
  const tenantsPerPage = tenantSectionExpanded ? 7 : 3;

  // Preview Whitelist state
  const [togglingPreviewTenant, setTogglingPreviewTenant] = useState<string | null>(null);
  const [sendingWelcomeEmail, setSendingWelcomeEmail] = useState(false);
  const [notificationEmail, setNotificationEmail] = useState("");

  // Search, then facets. Search matching (incl. the quoted exact mode and the two
  // searchable addresses) lives in tenantSearch.ts, the facet logic in tenantFilters.ts.
  const searchTerm = parseTenantSearch(searchQuery);
  const searchedTenants = tenants.filter(t =>
    matchesTenantSearch(t, searchTerm, notificationEmailFor(notificationEmails, t.tenantId)));
  const filterCtx: TenantFilterContext = {
    nowMs,
    isWaitlisted: (tenantId) => !previewApproved.has(tenantId),
    classifyApp: legacyConfigured() ? classifyClientId : null,
    endpointValues: endpointViews
      ? (tenantId) => endpointFacetValues(endpointViews.get(tenantKey(tenantId)), ownMigrationEntry(tenantId))
      : null,
  };
  const filteredTenants = searchedTenants.filter(t => matchesTenantFilters(t, filters, filterCtx));
  // Counts over the search hits so the popover agrees with the visible list.
  const filterCounts = facetCounts(searchedTenants, filters, filterCtx);
  const filtersActive = activeFilterCount(filters) > 0;
  const toggleFilter = (key: FacetKey, value: string) => setFilters(f => toggleFacetValue(f, key, value));
  const clearFilters = () => setFilters(EMPTY_FILTERS);

  // Statistics (always over all tenants, not filtered)
  const readyCount = tenants.filter(t => hasAnyDeviceValidation(t)).length;
  const waitlistCount = tenants.filter(t => onWaitlist(t, filterCtx)).length;
  const totalCount = tenants.length;
  const plans = planOverview(tenants, nowMs);

  // Pagination
  const totalPages = Math.ceil(filteredTenants.length / tenantsPerPage);
  const startIndex = currentPage * tenantsPerPage;
  const endIndex = startIndex + tenantsPerPage;
  const paginatedTenants = filteredTenants.slice(startIndex, endIndex);

  // Reset to first page when the search or a filter changes (adjust-during-render
  // pattern, see react.dev "storing information from previous renders").
  const [prevFilterKey, setPrevFilterKey] = useState<[string, TenantFilters]>([searchQuery, filters]);
  if (prevFilterKey[0] !== searchQuery || prevFilterKey[1] !== filters) {
    setPrevFilterKey([searchQuery, filters]);
    setCurrentPage(0);
  }

  const handleSaveTenant = async (tenant: TenantConfiguration) => {
    if (!canMutate) return; // read-only Global Reader
    try {
      setSavingTenant(true);
      setError(null);
      setSuccessMessage(null);

      // Only the editor fields the Global Admin changed travel: a row loaded before someone
      // else's write can no longer revert it (D-290).
      const loaded = tenants.find(t => t.tenantId === tenant.tenantId) ?? tenant;
      const fields = tenantEditorPatch(loaded, tenant);
      if (await patchTenantConfigFields(api.config.fields(tenant.tenantId), fields, "admin:tenant-editor", getAccessToken)) {
        invalidateCachedAuthFetch(CONFIG_PATH_PREFIX);
        // The backend verified exactly these fields changed: merge them into the list row.
        setTenants(prev => prev.map(t => (t.tenantId === tenant.tenantId ? ({ ...t, ...fields } as TenantConfiguration) : t)));
      }
      setEditingTenant(null);
      setSuccessMessage(`Tenant ${tenant.tenantId} configuration saved successfully!`);

      // Auto-hide success message after 3 seconds
      setTimeout(() => setSuccessMessage(null), 3000);
    } catch (err) {
      console.error("Error saving tenant configuration:", err);
      setError(apiErrorText(err, "Failed to save tenant configuration"));
    } finally {
      setSavingTenant(false);
    }
  };

  // Plan & trial have their OWN save path (PATCH /config/{id}/plan) — the field PATCH above
  // refuses these fields, so they can only be mutated here.
  const handleSavePlan = async (tenant: TenantConfiguration) => {
    if (!canMutate) return; // read-only Global Reader
    try {
      setSavingPlan(true);
      setError(null);
      setSuccessMessage(null);

      const result = await fetchJson<SetTenantPlanTierResponse>(api.config.plan(tenant.tenantId), getAccessToken, {
        method: "PATCH",
        body: jsonBody<PatchTenantPlanRequest>({
          // The select only offers the two canonical write values (community/pro); legacy stored
          // "enterprise" normalizes to "pro" on save, legacy "free" to "community".
          planTier: tenant.planTier === "pro" || tenant.planTier === "enterprise" ? "pro" : "community",
          trialExpiresUtc: tenant.trialExpiresUtc ?? null,
          maxDelegatedTenants: tenant.maxDelegatedTenantsOverride ?? null,
          mcpUsagePlan: tenant.mcpUsagePlanOverride ?? null,
          payingCustomer: tenant.payingCustomer === true,
        }),
      });
      invalidateCachedAuthFetch(CONFIG_PATH_PREFIX);
      const apply = (t: TenantConfiguration): TenantConfiguration => ({
        ...t,
        planTier: result.planTier,
        trialExpiresUtc: result.trialExpiresUtc ?? null,
        trialConsumed: result.trialConsumed ?? t.trialConsumed,
        maxDelegatedTenantsOverride: result.maxDelegatedTenantsOverride ?? null,
        mcpUsagePlanOverride: result.mcpUsagePlanOverride ?? null,
        payingCustomer: result.payingCustomer === true,
      });
      setSlotUsage((prev) => (prev ? { ...prev, limit: result.maxDelegatedTenants ?? prev.limit, overrideLimit: result.maxDelegatedTenantsOverride ?? undefined } : prev));
      setTenants(prev => prev.map(t => (t.tenantId === tenant.tenantId ? apply(t) : t)));
      setEditingTenant(prev => (prev && prev.tenantId === tenant.tenantId ? apply(prev) : prev));
      setSuccessMessage(`Plan saved — effective edition: ${effectiveEditionLabel(result.effectiveEdition, result.editionSource)}`);
      setTimeout(() => setSuccessMessage(null), 4000);
    } catch (err) {
      setError(apiErrorText(err, "Failed to save plan"));
    } finally {
      setSavingPlan(false);
    }
  };

  // App-reg homing has its OWN save path (POST app-homing) — like plan/trial, the field PATCH
  // refuses the field, so it can only be mutated via the confirm dialog here.
  const handleFlipHoming = async (tenant: TenantConfiguration, target: "primary" | "legacy", force: boolean) => {
    if (!canMutate) return; // read-only Global Reader
    try {
      setSavingHoming(true);
      setHomingError(null);
      setSuccessMessage(null);

      let data: UpdateTenantAppHomingResponse;
      try {
        data = await fetchJson<UpdateTenantAppHomingResponse>(api.config.appHoming(tenant.tenantId), getAccessToken, {
          method: "POST",
          body: jsonBody<AppHomingRequest>({ target, force }),
        });
      } catch (err) {
        if (err instanceof ApiError) {
          trackEvent("app_homing_manual_flip_failed", { tenantId: tenant.tenantId, target, force, reason: err.code || `http-${err.status}` });
          // AppHomingDeniedResponse: the envelope prefix plus the probe that names the missing roles.
          const denied = err.body as Partial<AppHomingDeniedResponse> | null;
          throw new Error(appHomingErrorMessage(err.code, err.message, denied?.probe?.missingRoles));
        }
        throw err;
      }
      invalidateCachedAuthFetch(CONFIG_PATH_PREFIX);
      trackEvent("app_homing_manual_flip", {
        tenantId: tenant.tenantId,
        target,
        force,
        changed: data.changed === true,
      });

      const apply = (t: TenantConfiguration): TenantConfiguration => ({
        ...t,
        homedAppClientId: data.homedAppClientId ?? null,
        lastAuthClientId: data.lastAuthClientId ?? t.lastAuthClientId,
        lastAuthClientIdSince: data.lastAuthClientIdSince ?? t.lastAuthClientIdSince,
      });
      setTenants(prev => prev.map(t => (t.tenantId === tenant.tenantId ? apply(t) : t)));
      setEditingTenant(prev => (prev && prev.tenantId === tenant.tenantId ? apply(prev) : prev));
      setHomingDialogTarget(null);
      setSuccessMessage(
        data.changed
          ? `Tenant ${tenant.tenantId} now uses the ${target === "primary" ? "new" : "legacy"} app registration`
          : `Tenant ${tenant.tenantId} was already on the ${target === "primary" ? "new" : "legacy"} app registration`
      );
      setTimeout(() => setSuccessMessage(null), 4000);
    } catch (err) {
      setHomingError(apiErrorText(err, "Failed to switch app registration"));
    } finally {
      setSavingHoming(false);
    }
  };

  // Offboarding has its OWN path (DELETE tenants/{id}/offboard) — a queued cascade, not part
  // of the modal's Save. The backend suspends the tenant immediately (Disabled-gate) and
  // deletes all data after the drain barrier; the endpoint is idempotent on re-click.
  const handleOffboardTenant = async (tenant: TenantConfiguration) => {
    if (!canMutate) return; // read-only Global Reader
    try {
      setOffboarding(true);
      setOffboardError(null);
      setSuccessMessage(null);

      let data: OffboardResponse;
      try {
        data = await fetchJson<OffboardResponse>(api.tenants.offboard(tenant.tenantId), getAccessToken, { method: "DELETE" });
      } catch (err) {
        trackEvent("admin_tenant_offboard_failed", {
          tenantId: tenant.tenantId,
          reason: err instanceof ApiError ? err.code || `http-${err.status}` : "network",
        });
        throw err;
      }
      invalidateCachedAuthFetch(CONFIG_PATH_PREFIX);
      trackEvent("admin_tenant_offboarded", {
        tenantId: tenant.tenantId,
        status: data.status ?? "unknown",
      });

      setOffboardDialogOpen(false);
      setEditingTenant(null);
      // The tenant now shows as suspended ("Offboarding in progress") until the cascade
      // removes its row entirely — refresh instead of patching local state.
      fetchTenants();
      setSuccessMessage(data.message || `Offboarding queued for tenant ${tenant.tenantId}`);
      setTimeout(() => setSuccessMessage(null), 8000);
    } catch (err) {
      console.error("Error offboarding tenant:", err);
      setOffboardError(apiErrorText(err, "Failed to offboard tenant"));
    } finally {
      setOffboarding(false);
    }
  };

  // Operator retry of a Failed offboarding (POST global/tenants/{id}/offboarding/retry). Failed
  // is fail-closed on the backend: the worker returns and the DELETE re-click refuses, so this
  // is the one path that re-drives the cascade. Same confirm dialog, retry variant.
  const handleRetryOffboarding = async (tenant: TenantConfiguration) => {
    if (!canMutate) return; // read-only Global Reader
    try {
      setRetrying(true);
      setRetryError(null);
      setSuccessMessage(null);
      const data = await fetchJson<OffboardResponse>(
        api.tenants.offboardingRetry(tenant.tenantId), getAccessToken, { method: "POST" });
      invalidateCachedAuthFetch(CONFIG_PATH_PREFIX);
      trackEvent("admin_tenant_offboard_retried", {
        tenantId: tenant.tenantId,
        failedPhase: editingRecord?.failedPhase ?? "unknown",
      });
      setRetryDialogOpen(false);
      setEditingTenant(null);
      fetchTenants();
      setSuccessMessage(data.message || `Offboarding retried for tenant ${tenant.tenantId}`);
      setTimeout(() => setSuccessMessage(null), 8000);
    } catch (err) {
      console.error("Error retrying tenant offboarding:", err);
      setRetryError(apiErrorText(err, "Failed to retry the offboarding"));
    } finally {
      setRetrying(false);
    }
  };

  const handleSendWelcomeEmail = async (tenantId: string, email?: string) => {
    if (!canMutate) return; // read-only Global Reader
    try {
      setSendingWelcomeEmail(true);
      setError(null);
      setSuccessMessage(null);

      const result = await fetchJson<PreviewWhitelistActionResponse>(
        api.preview.sendWelcomeEmail(tenantId),
        getAccessToken,
        {
          method: "POST",
          body: jsonBody<SaveNotificationEmailRequest>({ email: email || "" }),
        }
      );
      // The send persisted the address too — keep the search map in step so the tenant is
      // findable by it right away instead of only after the next list refresh.
      const sentTo = result.email;
      if (sentTo) {
        setNotificationEmails(prev => ({ ...prev, [tenantId.toLowerCase()]: sentTo }));
      }
      setSuccessMessage(`Welcome email sent to ${result.email}`);
      setTimeout(() => setSuccessMessage(null), 4000);
    } catch (err) {
      setError(apiErrorText(err, "Failed to send welcome email"));
    } finally {
      setSendingWelcomeEmail(false);
    }
  };

  const handleTogglePreview = async (tenantId: string) => {
    if (!canMutate) return; // read-only Global Reader
    try {
      setTogglingPreviewTenant(tenantId);
      setError(null);
      setSuccessMessage(null);

      const isCurrentlyApproved = previewApproved.has(tenantId);

      await fetchOk(api.preview.whitelistTenant(tenantId), getAccessToken, { method: isCurrentlyApproved ? "DELETE" : "POST" });

      setPreviewApproved(prev => {
        const next = new Set(prev);
        if (isCurrentlyApproved) {
          next.delete(tenantId);
        } else {
          next.add(tenantId);
        }
        return next;
      });

      setSuccessMessage(
        isCurrentlyApproved
          ? `Preview access revoked for tenant ${tenantId}`
          : `Preview access granted for tenant ${tenantId}`
      );
      setTimeout(() => setSuccessMessage(null), 4000);
    } catch (err) {
      setError(apiErrorText(err, "Failed to update preview access"));
    } finally {
      setTogglingPreviewTenant(null);
    }
  };

  return (
    <>
      {/* While the editor is open, its footer shows the messages instead: this banner would be behind the backdrop. */}
      {!editingTenant && <AdminNotifications />}
      <div className="bg-gradient-to-br from-green-50 to-emerald-50 border-2 border-green-300 rounded-lg shadow-lg">
        <div
          className="p-6 border-b border-green-200 bg-gradient-to-r from-green-100 to-emerald-100 cursor-pointer select-none"
          onClick={() => { setTenantSectionExpanded(v => !v); setCurrentPage(0); }}
        >
          <div className="flex items-center justify-between">
            <div className="flex items-center space-x-2">
              <svg className="w-6 h-6 text-green-600" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M19 21V5a2 2 0 00-2-2H7a2 2 0 00-2 2v16m14 0h2m-2 0h-5m-9 0H3m2 0h5M9 7h1m-1 4h1m4-4h1m-1 4h1m-5 10v-5a1 1 0 011-1h2a1 1 0 011 1v5m-4 0h4" />
              </svg>
              <div>
                <h2 className="text-xl font-semibold text-green-900">Tenant Management</h2>
                <p className="text-sm text-green-600 mt-1">View and manage all tenant configurations</p>
              </div>
            </div>
            <div className="flex items-center space-x-2">
              <button
                onClick={(e) => { e.stopPropagation(); fetchTenants(); setEndpointsReload((n) => n + 1); }}
                disabled={loadingTenants}
                className="p-1.5 rounded-lg text-green-700 hover:bg-green-200 disabled:opacity-50 disabled:cursor-not-allowed transition-colors"
                title="Refresh tenants"
              >
                <svg className={`w-4 h-4 ${loadingTenants ? 'animate-spin' : ''}`} fill="none" stroke="currentColor" viewBox="0 0 24 24">
                  <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M4 4v5h.582m15.356 2A8.001 8.001 0 004.582 9m0 0H9m11 11v-5h-.581m0 0a8.003 8.003 0 01-15.357-2m15.357 2H15" />
                </svg>
              </button>
              <svg
                className={`w-5 h-5 text-green-700 transition-transform duration-200 ${tenantSectionExpanded ? 'rotate-180' : ''}`}
                fill="none" stroke="currentColor" viewBox="0 0 24 24"
              >
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M19 9l-7 7-7-7" />
              </svg>
            </div>
          </div>
        </div>
        <div className="p-6">
          {loadingTenants ? (
            <div className="text-center py-8">
              <div className="animate-spin rounded-full h-8 w-8 border-b-2 border-green-600 mx-auto"></div>
              <p className="mt-3 text-gray-600 text-sm">Loading tenants...</p>
            </div>
          ) : (
            <div className="space-y-4">
              {/* Search */}
              <div className="flex items-center justify-between space-x-2 mb-4">
                <div className="relative flex-1">
                  <svg className="absolute left-3 top-1/2 transform -translate-y-1/2 w-5 h-5 text-gray-400" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                    <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M21 21l-6-6m2-5a7 7 0 11-14 0 7 7 0 0114 0z" />
                  </svg>
                  <input
                    type="text"
                    placeholder={'Search by domain, tenant ID or email (use "..." for exact match)'}
                    value={searchQuery}
                    onChange={(e) => setSearchQuery(e.target.value)}
                    className="w-full pl-10 pr-10 py-2 border border-gray-300 rounded-lg text-gray-900 placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                  />
                  {searchQuery && (
                    <button
                      onClick={() => setSearchQuery('')}
                      className="absolute right-3 top-1/2 transform -translate-y-1/2 text-gray-400 hover:text-gray-600 transition-colors"
                      aria-label="Clear search"
                    >
                      <svg className="w-5 h-5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M6 18L18 6M6 6l12 12" />
                      </svg>
                    </button>
                  )}
                </div>
                <TenantFilterMenu
                  facets={visibleFacets(filterCtx)}
                  filters={filters}
                  counts={filterCounts}
                  onToggle={toggleFilter}
                  onClear={clearFilters}
                />
              </div>
              {(endpointsFailed || migrationSetting?.globalTarget) && (
                <div className="-mt-2 space-y-1 text-xs text-gray-500">
                  {endpointsFailed && (
                    <p>Device endpoints could not be loaded: the list shows no endpoint pills and no endpoint filter.</p>
                  )}
                  {migrationSetting?.globalTarget && (
                    <p>
                      Agent migration setting: devices of every tenant without an entry of its own are sent to{" "}
                      <span className="font-medium text-gray-700">{targetLabel(migrationSetting.globalTarget)}</span>.
                    </p>
                  )}
                </div>
              )}
              {filtersActive && (
                <div className="flex flex-wrap items-center justify-between gap-2 -mt-2">
                  <TenantFilterChips filters={filters} onToggle={toggleFilter} onClear={clearFilters} />
                  <span className="text-sm text-gray-600">
                    <span className="font-semibold text-gray-900">{filteredTenants.length}</span>
                    {' '}of{' '}
                    <span className="font-semibold">{searchedTenants.length}</span>
                    {' '}match
                  </span>
                </div>
              )}

              {/* Tenant List */}
              <div className="space-y-3">
                {paginatedTenants.length === 0 ? (
                  <div className="text-center py-8 text-gray-500">
                    {filtersActive ? "No tenants match the current filters" : searchQuery ? "No tenants found matching your search" : "No tenants registered yet"}
                  </div>
                ) : (
                  <>
                    {paginatedTenants.map((tenant) => (
                      <div
                        key={tenant.tenantId}
                        className={`border rounded-lg p-4 transition-all ${
                          tenant.disabled
                            ? 'bg-red-50 border-red-300'
                            : 'bg-white border-gray-200 hover:border-green-300'
                        }`}
                      >
                        <div className="flex flex-col md:flex-row md:items-center md:justify-between gap-2">
                          <div>
                            <h3 className="font-semibold text-gray-900 text-lg">
                              {tenant.domainName || tenant.tenantId}
                            </h3>
                            <p className="text-sm text-gray-500 mt-0.5">
                              Tenant ID: {tenant.tenantId}
                            </p>
                          </div>
                          <div className="flex flex-wrap items-center gap-2">
                            <div className="flex flex-wrap items-center gap-2">
                              {isOffboardingTombstone(tenant) ? (
                                <span
                                  className={`inline-flex items-center px-2 py-1 rounded-full text-xs font-medium ${facetOption("status", "offboarding")?.badgeClass}`}
                                  title="The offboarding cascade owns this row — open the editor for its status"
                                >
                                  Offboarding
                                </span>
                              ) : tenant.disabled && (
                                <span className="inline-flex items-center px-2 py-1 rounded-full text-xs font-medium bg-red-100 text-red-800">
                                  Suspended
                                </span>
                              )}
                              {tenant.mcpDisabled && (
                                <span
                                  className="inline-flex items-center px-2 py-1 rounded-full text-xs font-medium bg-amber-100 text-amber-800"
                                  title={tenant.mcpDisabledReason || 'MCP access is switched off for this tenant'}
                                >
                                  MCP off
                                </span>
                              )}
                              {tenant.detectionImprovementOptOut && (
                                <span
                                  className="inline-flex items-center px-2 py-1 rounded-full text-xs font-medium bg-indigo-100 text-indigo-800"
                                  title={tenant.detectionImprovementOptOutReason || 'Withdrew detection-improvement analysis: left out of cross-tenant views'}
                                >
                                  Analysis opt-out
                                </span>
                              )}
                              {peerBenchmarkParticipation(tenant) === 'excluded' && (
                                <span
                                  className="inline-flex items-center px-2 py-1 rounded-full text-xs font-medium bg-indigo-100 text-indigo-800"
                                  title={tenant.peerBenchmarkExcludedReason || 'Excluded from the peer benchmark: sees no comparison and counts in no other organization\'s figures'}
                                >
                                  Benchmark excluded
                                </span>
                              )}
                              {peerBenchmarkParticipation(tenant) === 'view_only' && (
                                <span
                                  className="inline-flex items-center px-2 py-1 rounded-full text-xs font-medium bg-indigo-100 text-indigo-800"
                                  title={tenant.peerBenchmarkExcludedReason || 'View only in the peer benchmark: sees its comparison and counts in no other organization\'s figures'}
                                >
                                  Benchmark view only
                                </span>
                              )}
                              {onWaitlist(tenant, filterCtx) && (
                                <span className="inline-flex items-center px-2 py-1 rounded-full text-xs font-medium bg-amber-100 text-amber-800">
                                  Waitlist
                                </span>
                              )}
                              {(() => {
                                const edition = effectiveEdition(tenant, nowMs);
                                return (
                                  <span
                                    className={`inline-flex items-center px-2 py-1 rounded-full text-xs font-medium ${facetOption("plan", edition)?.badgeClass}`}
                                    title={
                                      edition === "pro-msp" ? `Pro conferred by the managing tenant ${tenant.managedByProTenantId}`
                                      : edition === "pro-trial" ? `Trial ends ${new Date(tenant.trialExpiresUtc!).toLocaleDateString()}`
                                      : undefined
                                    }
                                  >
                                    {editionLabel(edition)}
                                  </span>
                                );
                              })()}
                              {tenant.payingCustomer && (
                                <span className="inline-flex items-center px-2 py-1 rounded-full text-xs font-medium bg-emerald-100 text-emerald-800" title="Paying customer (sales bookkeeping)">
                                  Paying
                                </span>
                              )}
                              {hasAnyDeviceValidation(tenant) && (
                                <span className="inline-flex items-center px-2 py-1 rounded-full text-xs font-medium bg-blue-100 text-blue-800">
                                  Ready
                                </span>
                              )}
                              {legacyConfigured() && <HomingBadge clientId={tenant.homedAppClientId} />}
                              <RegionPill tenant={tenant} />
                              <EndpointPills
                                view={endpointViews?.get(tenantKey(tenant.tenantId))}
                                ownEntry={ownMigrationEntry(tenant.tenantId)}
                              />
                            </div>
                            <div className="flex items-center gap-2">
                              <button
                                onClick={() => handleTogglePreview(tenant.tenantId)}
                                disabled={!canMutate || togglingPreviewTenant === tenant.tenantId}
                                className={`px-3 py-2 text-sm rounded-lg transition-colors disabled:opacity-50 disabled:cursor-not-allowed ${
                                  previewApproved.has(tenant.tenantId)
                                    ? 'bg-amber-500 text-white hover:bg-amber-600'
                                    : 'bg-green-600 text-white hover:bg-green-700'
                                }`}
                              >
                                {togglingPreviewTenant === tenant.tenantId
                                  ? "..."
                                  : previewApproved.has(tenant.tenantId)
                                  ? "Revoke"
                                  : "Approve"}
                              </button>
                              {canMutate && (
                                <a
                                  href={viewAsUrl(tenant.tenantId)}
                                  target="_blank"
                                  rel="noopener noreferrer"
                                  title="Open this tenant's portal as its Admin sees it, read-only, in a new tab"
                                  className="px-3 py-2 text-sm rounded-lg border border-purple-300 text-purple-700 hover:bg-purple-50 transition-colors dark:border-purple-700 dark:text-purple-300 dark:hover:bg-purple-900/30"
                                >
                                  View as
                                </a>
                              )}
                              <button
                                onClick={async () => {
                                  // The editor's messages belong to the tenant it shows.
                                  setError(null);
                                  setSuccessMessage(null);
                                  setEditingTenant(tenant);
                                  // Seed from the list's address map so the field is filled
                                  // immediately; the per-tenant read below stays authoritative.
                                  setNotificationEmail(
                                    notificationEmailFor(notificationEmails, tenant.tenantId) ?? "");
                                  try {
                                    const data = await fetchJson<GetPreviewNotificationEmailResponse>(api.preview.notificationEmailTenant(tenant.tenantId), getAccessToken);
                                    setNotificationEmail(data.email || "");
                                  } catch { /* best-effort */ }
                                }}
                                className="px-4 py-2 text-sm bg-green-600 text-white rounded-lg hover:bg-green-700 transition-colors"
                              >
                                Edit
                              </button>
                            </div>
                          </div>
                        </div>
                      </div>
                    ))}

                    {/* Pagination */}
                    {totalPages > 1 && (
                      <div className="flex items-center justify-between pt-4 border-t border-gray-200">
                        <button
                          onClick={() => setCurrentPage(p => Math.max(0, p - 1))}
                          disabled={currentPage === 0}
                          className="px-4 py-2 text-sm font-medium text-gray-700 bg-white border border-gray-300 rounded-lg hover:bg-gray-50 disabled:opacity-50 disabled:cursor-not-allowed transition-colors"
                        >
                          Previous
                        </button>
                        <span className="text-sm text-gray-600">
                          Page {currentPage + 1} of {totalPages}
                        </span>
                        <button
                          onClick={() => setCurrentPage(p => Math.min(totalPages - 1, p + 1))}
                          disabled={currentPage >= totalPages - 1}
                          className="px-4 py-2 text-sm font-medium text-gray-700 bg-white border border-gray-300 rounded-lg hover:bg-gray-50 disabled:opacity-50 disabled:cursor-not-allowed transition-colors"
                        >
                          Next
                        </button>
                      </div>
                    )}
                  </>
                )}
              </div>

              {/* Statistics */}
              {totalCount > 0 && (
                <div className="pt-3 border-t border-green-200 space-y-1.5 text-sm text-gray-600">
                  <div className="flex items-center justify-between gap-4 flex-wrap">
                    <span>
                      <span className="font-semibold text-blue-700">{readyCount}</span>
                      {' '}of{' '}
                      <span className="font-semibold">{totalCount}</span>
                      {' '}Tenant(s) are Ready
                    </span>
                    <span>
                      <span className="font-semibold text-amber-600">{waitlistCount}</span>
                      {' '}of{' '}
                      <span className="font-semibold">{totalCount}</span>
                      {' '}Tenant(s) are on the Waitlist
                    </span>
                  </div>
                  {/* Plan breakdown over all tenants (never filtered); paying counted inside Pro */}
                  <div className="flex items-center gap-x-3 gap-y-1 flex-wrap">
                    <span>Community <span className="font-semibold text-green-700">{plans.community}</span></span>
                    <span aria-hidden="true">·</span>
                    <span>
                      Pro <span className="font-semibold text-purple-700">{plans.pro}</span>
                      {' '}(<span className="font-semibold text-emerald-700">{plans.proPaying}</span> paying)
                    </span>
                    <span aria-hidden="true">·</span>
                    <span>Pro (Trial) <span className="font-semibold text-purple-700">{plans.proTrial}</span></span>
                    <span aria-hidden="true">·</span>
                    <span>Pro (MSP) <span className="font-semibold text-purple-700">{plans.proMsp}</span></span>
                  </div>
                  {/* Entra region breakdown over all tenants (never filtered), the largest first */}
                  <RegionBreakdown overview={regionOverview(tenants)} />
                </div>
              )}
            </div>
          )}
        </div>
      </div>

      {/* Edit Tenant Modal */}
      {editingTenant && (
        <ModalPortal>
          <div className="fixed inset-0 bg-black bg-opacity-50 flex items-center justify-center z-50 p-4">
            <div className="bg-white rounded-lg shadow-xl max-w-2xl w-full max-h-[90vh] overflow-y-auto">
              <div className="sticky top-0 z-10 bg-green-600 text-white p-6 rounded-t-lg">
                <h2 className="text-2xl font-bold">Edit Tenant Configuration</h2>
                <p className="text-green-100 text-sm mt-1">{editingTenant.tenantId}</p>
              </div>

              <div className="p-6 space-y-6">
                {/* Domain names on demand (support cases ask for the onmicrosoft.com domain) */}
                <TenantDomainsSection
                  key={editingTenant.tenantId}
                  tenantId={editingTenant.tenantId}
                  getAccessToken={getAccessToken}
                />

                {/* Plan & Trial (own save path — PATCH plan endpoint; the modal's generic Save
                    never sends these fields) */}
                <div className="bg-purple-50 border border-purple-200 rounded-lg p-4">
                  <div className="flex items-center justify-between mb-3">
                    <h3 className="font-semibold text-purple-900">Plan &amp; Trial</h3>
                    {(() => {
                      // Same derivation as the list badge and the Plan facet (tenantFilters.ts).
                      const edition = effectiveEdition(editingTenant, nowMs);
                      return (
                        <span
                          className={`inline-flex items-center px-2 py-1 rounded-full text-xs font-medium ${
                            edition === "community"
                              ? "bg-gray-100 text-gray-700"
                              : "bg-purple-100 text-purple-800"
                          }`}
                          title={edition === "pro-msp" ? `Pro conferred by the managing tenant ${editingTenant.managedByProTenantId}` : undefined}
                        >
                          Effective: {editionLabel(edition)}
                        </span>
                      );
                    })()}
                  </div>
                  <div className="space-y-3">
                    <div>
                      <label className="block text-sm font-medium text-gray-700 mb-1">Plan Tier</label>
                      <select
                        value={editingTenant.planTier === "pro" || editingTenant.planTier === "enterprise" ? "pro" : "community"}
                        onChange={(e) => setEditingTenant({ ...editingTenant, planTier: e.target.value })}
                        className="w-full px-3 py-2 border border-gray-300 rounded-lg text-sm text-gray-900 focus:outline-none focus:ring-2 focus:ring-purple-500 focus:border-purple-500"
                      >
                        <option value="community">Community</option>
                        <option value="pro">Pro</option>
                      </select>
                      {editingTenant.planTier === "enterprise" && (
                        <p className="text-xs text-amber-600 mt-1">
                          Stored legacy tier &quot;enterprise&quot; resolves to Pro. Saving normalizes it to &quot;pro&quot;.
                        </p>
                      )}
                      {editingTenant.planTier && !["pro", "enterprise", "community"].includes(editingTenant.planTier) && (
                        <p className="text-xs text-amber-600 mt-1">
                          Stored legacy tier &quot;{editingTenant.planTier}&quot; resolves to Community. Saving normalizes it.
                        </p>
                      )}
                      {(editingTenant.planTier === "pro" || editingTenant.planTier === "enterprise") && (!editingTenant.contactEmail || !editingTenant.companyName) && (
                        <p className="text-xs text-amber-600 mt-1">
                          ⚠ Contact profile incomplete ({[!editingTenant.contactEmail && "no contact address", !editingTenant.companyName && "no company name"].filter(Boolean).join(", ")}) —
                          Pro tenants should be reachable and identifiable for service and security
                          matters. Self-service trials are blocked until both are set; GA assignment is
                          not, and the tenant sees a dashboard reminder until an admin completes it
                          (Settings → Tenant → Contact).
                        </p>
                      )}
                    </div>
                    <div>
                      <label className="block text-sm font-medium text-gray-700 mb-1">Trial Ends (UTC)</label>
                      <div className="flex items-center gap-2">
                        <input
                          type="datetime-local"
                          value={editingTenant.trialExpiresUtc ? new Date(editingTenant.trialExpiresUtc).toISOString().slice(0, 16) : ""}
                          onChange={(e) => setEditingTenant({
                            ...editingTenant,
                            trialExpiresUtc: e.target.value ? new Date(e.target.value + "Z").toISOString() : null,
                          })}
                          className="flex-1 px-3 py-2 border border-gray-300 rounded-lg text-sm focus:ring-2 focus:ring-purple-500 focus:border-purple-500"
                        />
                        {editingTenant.trialExpiresUtc && (
                          <button
                            onClick={() => setEditingTenant({ ...editingTenant, trialExpiresUtc: null })}
                            className="px-3 py-2 text-sm text-gray-600 border border-gray-300 rounded-lg hover:bg-gray-50 transition-colors"
                            title="End the trial (saves as no trial)"
                          >
                            Clear
                          </button>
                        )}
                      </div>
                      <p className="text-xs text-gray-500 mt-1">
                        Set a date to grant/extend a Pro trial; clear to end it. Saving does not reset trial consumption.
                      </p>
                      {/* Mirrors PlanManagementFunction.EvaluateTrialEndOnPermanentPro, which refuses a new
                          future date here; a stored one is shown so the admin sees why it does nothing. */}
                      {(editingTenant.planTier === "pro" || editingTenant.planTier === "enterprise") &&
                        editingTenant.trialExpiresUtc && new Date(editingTenant.trialExpiresUtc).getTime() > nowMs && (
                        <p className="text-xs text-amber-600 mt-1">
                          ⚠ Plan Pro has no end date, so this trial end has no effect: the tenant stays Pro after it
                          and sees no countdown. For a time-limited Pro, set Plan Tier to Community and keep the date.
                        </p>
                      )}
                    </div>
                    <label className="flex items-start gap-2 text-sm text-gray-700">
                      <input
                        type="checkbox"
                        checked={editingTenant.payingCustomer === true}
                        onChange={(e) => setEditingTenant({ ...editingTenant, payingCustomer: e.target.checked })}
                        className="mt-0.5 rounded border-gray-300 text-purple-600 focus:ring-purple-500"
                      />
                      <span>
                        <span className="font-medium">Paying customer</span>
                        <span className="block text-xs text-gray-500">
                          Sales bookkeeping only: distinguishes a paid Pro from a support-assigned one or Pro conferred by an MSP. Changes nothing about the plan.
                        </span>
                      </span>
                    </label>
                    <div>
                      <label className="block text-sm font-medium text-gray-700 mb-1">Delegated tenant slots (override)</label>
                      <div className="flex items-center gap-2">
                        <input
                          type="number"
                          min={0}
                          value={editingTenant.maxDelegatedTenantsOverride ?? ""}
                          onChange={(e) => setEditingTenant({
                            ...editingTenant,
                            maxDelegatedTenantsOverride: e.target.value === "" ? null : Math.max(0, Math.floor(Number(e.target.value))),
                          })}
                          placeholder={slotUsage ? `plan: ${slotUsage.catalogLimit}` : "plan default"}
                          className="w-32 px-3 py-2 border border-gray-300 rounded-lg text-sm focus:ring-2 focus:ring-purple-500 focus:border-purple-500"
                        />
                        {editingTenant.maxDelegatedTenantsOverride != null && (
                          <button
                            onClick={() => setEditingTenant({ ...editingTenant, maxDelegatedTenantsOverride: null })}
                            className="px-3 py-2 text-sm text-gray-600 border border-gray-300 rounded-lg hover:bg-gray-50 transition-colors"
                            title="Clear the override (the plan entitlement applies)"
                          >
                            Clear
                          </button>
                        )}
                        {slotUsage && (
                          <span className="text-xs text-gray-600">
                            Slots: {slotUsage.used} of {slotUsage.limit} in use
                            {slotUsage.pendingInvitations > 0 && ` (${slotUsage.pendingInvitations} pending)`}
                            {slotUsage.holds.length > 0 && ` (${slotUsage.holds.length} on hold)`}
                          </span>
                        )}
                      </div>
                      {slotUsage && slotUsage.holds.length > 0 && (
                        <ul className="mt-2 space-y-1">
                          {slotUsage.holds.map((h) => (
                            <li key={h.invitationId} className="flex flex-wrap items-center gap-x-2 text-xs text-gray-600">
                              <span className="font-mono">{h.tenantId ?? "unknown tenant"}</span>
                              <span>held until {new Date(h.holdUntilUtc).toLocaleString()}</span>
                              <span className="text-gray-400">by {h.releasedBy}</span>
                              <button
                                type="button"
                                disabled={!canMutate || releasingHold === h.invitationId}
                                onClick={() => handleReleaseHold(editingTenant.tenantId, h.invitationId)}
                                className="ml-auto text-purple-700 hover:underline disabled:opacity-50"
                                title="End this 24 h hold now (support escape hatch; audited)"
                              >
                                {releasingHold === h.invitationId ? "Releasing…" : "Release now"}
                              </button>
                            </li>
                          ))}
                        </ul>
                      )}
                      <p className="text-xs text-gray-500 mt-1">
                        How many distinct customer tenants this (MSP) tenant&rsquo;s users may manage. Blank = plan entitlement
                        (Community 0, Pro 2); a value applies regardless of plan, using delegation still requires Pro.
                      </p>
                    </div>
                    <div>
                      <label className="block text-sm font-medium text-gray-700 mb-1">MCP usage plan (override)</label>
                      <div className="flex items-center gap-2">
                        <select
                          value={editingTenant.mcpUsagePlanOverride ?? ""}
                          onChange={(e) => setEditingTenant({
                            ...editingTenant,
                            mcpUsagePlanOverride: e.target.value === "" ? null : e.target.value,
                          })}
                          className="w-48 px-3 py-2 border border-gray-300 rounded-lg text-sm focus:ring-2 focus:ring-purple-500 focus:border-purple-500"
                        >
                          <option value="">Edition default</option>
                          {/* The stored value stays selectable even when the definitions failed to load or no longer list it. */}
                          {Array.from(new Set([
                            ...(usagePlanNames ?? []),
                            ...(editingTenant.mcpUsagePlanOverride ? [editingTenant.mcpUsagePlanOverride] : []),
                          ])).map((name) => (
                            <option key={name} value={name}>{name}</option>
                          ))}
                        </select>
                        {editingTenant.mcpUsagePlanOverride != null && (
                          <button
                            onClick={() => setEditingTenant({ ...editingTenant, mcpUsagePlanOverride: null })}
                            className="px-3 py-2 text-sm text-gray-600 border border-gray-300 rounded-lg hover:bg-gray-50 transition-colors"
                            title="Clear the override (the edition's plan applies)"
                          >
                            Clear
                          </button>
                        )}
                      </div>
                      <p className="text-xs text-gray-500 mt-1">
                        Applies a usage plan (Admin → Settings → Usage Plans) to the whole tenant: every member&rsquo;s default
                        MCP budget and the organization-wide windows. Blank = the edition&rsquo;s plan (community/pro). Does not
                        change the edition; a per-user plan on the MCP Users page still wins for that account.
                      </p>
                    </div>
                    <div className="flex items-center justify-between">
                      <span className="text-xs text-gray-500">
                        {editingTenant.trialConsumed
                          ? "Self-service trial: already consumed (re-grants only via this panel)."
                          : "Self-service trial: still available to the tenant."}
                      </span>
                      <button
                        onClick={() => handleSavePlan(editingTenant)}
                        disabled={!canMutate || savingPlan}
                        className="px-3 py-2 text-sm font-medium text-white bg-purple-600 rounded-lg hover:bg-purple-700 disabled:opacity-50 disabled:cursor-not-allowed transition-colors flex items-center gap-1.5"
                      >
                        {savingPlan ? (
                          <>
                            <div className="animate-spin rounded-full h-3.5 w-3.5 border-b-2 border-white"></div>
                            <span>Saving…</span>
                          </>
                        ) : (
                          <span>Save Plan</span>
                        )}
                      </button>
                    </div>
                  </div>
                </div>

                {/* App Registration Homing (own save path — POST app-homing endpoint; the modal's
                    generic Save never sends this field) */}
                {legacyConfigured() && (
                  <div className="bg-sky-50 border border-sky-200 rounded-lg p-4">
                    <div className="flex items-center justify-between mb-3">
                      <h3 className="font-semibold text-sky-900">App Registration Homing</h3>
                      <HomingBadge clientId={editingTenant.homedAppClientId} />
                    </div>
                    <div className="space-y-3">
                      <p className="text-xs text-gray-600">
                        {editingTenant.lastAuthClientId ? (
                          <>
                            Logins arrive via the{" "}
                            <span className="font-medium">
                              {classifyClientId(editingTenant.lastAuthClientId) === "primary" ? "new" : "legacy"} app
                            </span>
                            {editingTenant.lastAuthClientIdSince && (
                              <> since {new Date(editingTenant.lastAuthClientIdSince).toLocaleString()}</>
                            )}
                            .
                          </>
                        ) : (
                          <>No login provenance recorded yet.</>
                        )}
                      </p>
                      {editingTenant.entraAppRolesEnabled && (
                        <p className="text-xs text-amber-700 bg-amber-50 border border-amber-200 rounded-lg p-2">
                          Entra app roles are enabled — switching requires re-assigning the app roles on
                          the other enterprise app, or those users lose their role claims.
                        </p>
                      )}
                      <div className="flex justify-end">
                        {classifyClientId(editingTenant.homedAppClientId) === "primary" ? (
                          <button
                            onClick={() => { setHomingError(null); setHomingDialogTarget("legacy"); }}
                            disabled={!canMutate || savingHoming}
                            className="px-3 py-2 text-sm font-medium text-white bg-amber-600 rounded-lg hover:bg-amber-700 disabled:opacity-50 disabled:cursor-not-allowed transition-colors"
                          >
                            Revert to legacy app
                          </button>
                        ) : (
                          <button
                            onClick={() => { setHomingError(null); setHomingDialogTarget("primary"); }}
                            disabled={!canMutate || savingHoming}
                            className="px-3 py-2 text-sm font-medium text-white bg-sky-600 rounded-lg hover:bg-sky-700 disabled:opacity-50 disabled:cursor-not-allowed transition-colors"
                          >
                            Switch to new app
                          </button>
                        )}
                      </div>
                    </div>
                  </div>
                )}

                {/* Admin Users Info */}
                <TenantAdminSection
                  tenantId={editingTenant.tenantId}
                  getAccessToken={getAccessToken}
                  setError={setError}
                  setSuccessMessage={setSuccessMessage}
                />

                {/* Identity bindings homed in this tenant (cross-tenant role holders) — collapsed, inspect/correct only */}
                <IdentityBindingsSection
                  tenantId={editingTenant.tenantId}
                  getAccessToken={getAccessToken}
                  setError={setError}
                  setSuccessMessage={setSuccessMessage}
                />

                {/* Preview Notification Email */}
                <div className="bg-indigo-50 border border-indigo-200 rounded-lg p-4">
                  <h3 className="font-semibold text-indigo-900 mb-3">Preview Notification Email</h3>
                  <div className="flex flex-wrap items-center gap-2">
                    <input
                      type="email"
                      value={notificationEmail}
                      onChange={(e) => setNotificationEmail(e.target.value)}
                      placeholder="user@example.com"
                      className="flex-1 min-w-0 px-3 py-2 border border-gray-300 rounded-lg text-sm text-gray-900 placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                    />
                    <button
                      onClick={() => handleSendWelcomeEmail(editingTenant.tenantId, notificationEmail)}
                      disabled={!canMutate || sendingWelcomeEmail || !notificationEmail.trim()}
                      className="px-3 py-2 text-sm font-medium text-white bg-indigo-600 rounded-lg hover:bg-indigo-700 disabled:opacity-50 disabled:cursor-not-allowed transition-colors whitespace-nowrap flex items-center gap-1.5"
                      title="Send or resend the activation welcome email"
                    >
                      {sendingWelcomeEmail ? (
                        <>
                          <div className="animate-spin rounded-full h-3.5 w-3.5 border-b-2 border-white"></div>
                          <span>Sending...</span>
                        </>
                      ) : (
                        <>
                          <svg className="w-4 h-4" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                            <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M3 8l7.89 5.26a2 2 0 002.22 0L21 8M5 19h14a2 2 0 002-2V7a2 2 0 00-2-2H5a2 2 0 00-2 2v10a2 2 0 002 2z" />
                          </svg>
                          <span>Send Welcome Email</span>
                        </>
                      )}
                    </button>
                  </div>
                  <p className="text-xs text-indigo-600 mt-2">
                    The email is saved and sent in one step. Also sent automatically on approval if set.
                  </p>
                  {(editingTenant.contactEmail || editingTenant.companyName) && (
                    <p className="text-xs text-indigo-700 mt-2 pt-2 border-t border-indigo-200">
                      <span className="font-medium">Tenant contact:</span>{" "}
                      {editingTenant.companyName && <span>{editingTenant.companyName}{editingTenant.contactEmail ? ", " : ""}</span>}
                      {editingTenant.contactEmail && <span className="font-mono">{editingTenant.contactEmail}</span>}
                      <span className="text-indigo-500"> — maintained by the tenant, for service matters only</span>
                    </p>
                  )}
                </div>

                {/* Device API Rate Limit override */}
                <div>
                  <label className="block text-sm font-medium text-gray-700 mb-1">Device API Rate Limit (Requests/Min)</label>
                  <input
                    type="number"
                    min="1"
                    max="10000"
                    placeholder="Blank = inherit global default"
                    value={editingTenant.customRateLimitRequestsPerMinute ?? ""}
                    onChange={(e) => {
                      const v = e.target.value.trim();
                      setEditingTenant({ ...editingTenant, customRateLimitRequestsPerMinute: v === "" ? null : (parseInt(v) || null) });
                    }}
                    className="w-full px-3 py-2 border border-gray-300 rounded-lg text-sm text-gray-900 placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                  />
                  <p className="mt-1 text-xs text-gray-500">Per-device (agent/cert) limit. Leave blank to inherit the global default.</p>
                </div>

                {/* MCP & integrations API Rate Limit override */}
                <div>
                  <label className="block text-sm font-medium text-gray-700 mb-1">MCP &amp; Integrations API Rate Limit (Requests/Min)</label>
                  <input
                    type="number"
                    min="1"
                    max="10000"
                    placeholder="Blank = inherit global default"
                    value={editingTenant.customUserRateLimitRequestsPerMinute ?? ""}
                    onChange={(e) => {
                      const v = e.target.value.trim();
                      setEditingTenant({ ...editingTenant, customUserRateLimitRequestsPerMinute: v === "" ? null : (parseInt(v) || null) });
                    }}
                    className="w-full px-3 py-2 border border-gray-300 rounded-lg text-sm text-gray-900 placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                  />
                  <p className="mt-1 text-xs text-gray-500">Per-user limit for MCP and integration requests made on behalf of this tenant&apos;s standard users. Portal sessions use the global portal budget and are not affected. Leave blank to inherit the global default. Does not apply to Global Admins.</p>
                </div>

                {/* AI client registrations (raised on request) */}
                <div>
                  <label className="block text-sm font-medium text-gray-700 mb-1">AI Client Registrations</label>
                  <input
                    type="number"
                    min="1"
                    max="10"
                    placeholder="Blank = default (1)"
                    value={editingTenant.mcpClientRegistrationLimit ?? ""}
                    onChange={(e) => {
                      const v = e.target.value.trim();
                      setEditingTenant({ ...editingTenant, mcpClientRegistrationLimit: v === "" ? null : (parseInt(v) || null) });
                    }}
                    className="w-full px-3 py-2 border border-gray-300 rounded-lg text-sm text-gray-900 placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                  />
                  <p className="mt-1 text-xs text-gray-500">How many AI clients this tenant may register under Settings → Tenant → AI Integration (1–10); Microsoft 365 Copilot takes one of them. Leave blank for the default of one; raise it on request.</p>
                </div>

                <label className="flex items-center space-x-2 cursor-pointer">
                  <input
                    type="checkbox"
                    checked={editingTenant.bootstrapTokenEnabled ?? false}
                    onChange={(e) => setEditingTenant({ ...editingTenant, bootstrapTokenEnabled: e.target.checked })}
                    className="w-4 h-4 text-teal-600 border-gray-300 rounded focus:ring-teal-500"
                  />
                  <span className="text-sm font-medium text-gray-700">Enable Bootstrap Token</span>
                </label>

                <label className="flex items-center space-x-2 cursor-pointer">
                  <input
                    type="checkbox"
                    checked={editingTenant.unrestrictedModeEnabled ?? false}
                    onChange={(e) => setEditingTenant({ ...editingTenant, unrestrictedModeEnabled: e.target.checked })}
                    className="w-4 h-4 text-teal-600 border-gray-300 rounded focus:ring-teal-500"
                  />
                  <span className="text-sm font-medium text-gray-700">Enable Unrestricted Mode</span>
                </label>

                <div>
                  <label className="flex items-center space-x-2 cursor-pointer">
                    <input
                      type="checkbox"
                      checked={editingTenant.enableEspContinueAnywayObservation ?? false}
                      onChange={(e) => setEditingTenant({ ...editingTenant, enableEspContinueAnywayObservation: e.target.checked })}
                      className="w-4 h-4 text-teal-600 border-gray-300 rounded focus:ring-teal-500"
                    />
                    <span className="text-sm font-medium text-gray-700">Enable Continue-Anyway Observation</span>
                  </label>
                  <p className="text-xs text-gray-400 mt-1 ml-6">
                    Device-phase ESP terminal failures on profiles that allow &quot;Continue anyway&quot; are
                    observed for up to 60 min instead of failing immediately: a real-user desktop completes
                    the session as Succeeded with an amber &quot;with issues&quot; badge; otherwise it fails with
                    the original reason. Needs agent with ConfigVersion 37+; applies to new sessions only.
                  </p>
                </div>

                <div>
                  <label className="flex items-center space-x-2 cursor-pointer">
                    <input
                      type="checkbox"
                      checked={editingTenant.entraAppRolesEnabled ?? false}
                      onChange={(e) => setEditingTenant({ ...editingTenant, entraAppRolesEnabled: e.target.checked })}
                      className="w-4 h-4 text-teal-600 border-gray-300 rounded focus:ring-teal-500"
                    />
                    <span className="text-sm font-medium text-gray-700">Enable Entra App Roles</span>
                  </label>
                  <p className="text-xs text-gray-400 mt-1 ml-6">
                    Allow Admin/Operator/Viewer roles to be granted via Entra app-role assignments on the Enterprise App (the token&apos;s roles claim), in addition to the member table. The member table always wins.
                  </p>
                </div>

                {/* Data Management */}
                <div>
                  <label className="block text-sm font-medium text-gray-700 mb-1">Data Retention (Days)</label>
                  <input
                    type="number"
                    min="0"
                    value={editingTenant.dataRetentionDays}
                    onChange={(e) => {
                      const val = parseInt(e.target.value);
                      setEditingTenant({ ...editingTenant, dataRetentionDays: isNaN(val) ? 90 : val });
                    }}
                    className="w-full px-3 py-2 border border-gray-300 rounded-lg text-sm text-gray-900 placeholder-gray-500 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 transition-colors"
                  />
                  {editingTenant.dataRetentionDays === 0 ? (
                    <p className="text-xs text-amber-600 mt-1 font-medium">⚠ Infinite retention — data will never be automatically deleted</p>
                  ) : (editingTenant.dataRetentionDays < 7 || editingTenant.dataRetentionDays > 365) ? (
                    <p className="text-xs text-amber-600 mt-1 font-medium">⚠ Outside tenant range (7–365) — field will be locked for tenant admins</p>
                  ) : (
                    <p className="text-xs text-gray-400 mt-1">Tenant range: 7–90 (Community) / 7–365 (Pro). Values above the plan cap are enforced at the cap. Set 0 for infinite retention (Global only).</p>
                  )}
                </div>

                {/* MCP switch (operator control, GA-only field — saved by the modal's generic Save) */}
                <div className="bg-amber-50 border border-amber-200 rounded-lg p-4">
                  <h3 className="font-semibold text-amber-900 mb-1">MCP Access</h3>
                  <p className="text-xs text-gray-600 mb-3">
                    Closes the MCP (AI assistant) surface for this tenant: its members cannot connect,
                    and no MCP call can read it as a target, delegated (MSP) reads included. Portal and
                    API access with a personal token stay unchanged. Platform roles bypass the switch.
                  </p>
                  <div className="space-y-3">
                    <label className="flex items-center space-x-2 cursor-pointer">
                      <input
                        type="checkbox"
                        checked={editingTenant.mcpDisabled}
                        onChange={(e) => setEditingTenant({ ...editingTenant, mcpDisabled: e.target.checked })}
                        className="w-4 h-4 text-amber-600 border-gray-300 rounded focus:ring-amber-500"
                      />
                      <span className="text-sm font-medium text-gray-700">Disable MCP access</span>
                    </label>

                    {editingTenant.mcpDisabled && (
                      <div>
                        <label className="block text-sm font-medium text-gray-700 mb-1">Reason</label>
                        <input
                          type="text"
                          value={editingTenant.mcpDisabledReason || ''}
                          onChange={(e) => setEditingTenant({ ...editingTenant, mcpDisabledReason: e.target.value })}
                          placeholder="Optional: shown to every caller that is refused"
                          className="w-full px-3 py-2 border border-gray-300 rounded-lg text-sm focus:ring-2 focus:ring-amber-500 focus:border-amber-500"
                        />
                      </div>
                    )}
                  </div>
                </div>

                {/* Detection-improvement opt-out (DPA purpose 4, GA-only field — saved by the modal's generic Save) */}
                <div className="bg-indigo-50 border border-indigo-200 rounded-lg p-4">
                  <h3 className="font-semibold text-indigo-900 mb-1">Detection-Improvement Analysis</h3>
                  <p className="text-xs text-gray-600 mb-3">
                    Set when the tenant withdraws its instruction for detection-improvement analysis (DPA
                    purpose 4). Cross-tenant views and MCP queries without a tenant filter then leave its
                    sessions out. Reads that name the tenant or a session keep working for its support
                    cases; aggregate figures still count it.
                  </p>
                  <div className="space-y-3">
                    <label className="flex items-center space-x-2 cursor-pointer">
                      <input
                        type="checkbox"
                        checked={editingTenant.detectionImprovementOptOut}
                        onChange={(e) => setEditingTenant({ ...editingTenant, detectionImprovementOptOut: e.target.checked })}
                        className="w-4 h-4 text-indigo-600 border-gray-300 rounded focus:ring-indigo-500"
                      />
                      <span className="text-sm font-medium text-gray-700">Instruction withdrawn</span>
                    </label>

                    {editingTenant.detectionImprovementOptOut && (
                      <div>
                        <label className="block text-sm font-medium text-gray-700 mb-1">Note</label>
                        <input
                          type="text"
                          value={editingTenant.detectionImprovementOptOutReason || ''}
                          onChange={(e) => setEditingTenant({ ...editingTenant, detectionImprovementOptOutReason: e.target.value })}
                          placeholder="Optional: support ticket and date of the withdrawal"
                          className="w-full px-3 py-2 border border-gray-300 rounded-lg text-sm focus:ring-2 focus:ring-indigo-500 focus:border-indigo-500"
                        />
                      </div>
                    )}
                  </div>
                </div>

                {/* Peer benchmark participation (GA-only fields — saved by the modal's generic Save) */}
                <div className="bg-indigo-50 border border-indigo-200 rounded-lg p-4">
                  <h3 className="font-semibold text-indigo-900 mb-1">Peer Benchmark</h3>
                  <p className="text-xs text-gray-600 mb-3">
                    Excluded hides the comparison at once. Every other change reaches the figures with the
                    next maintenance run.
                  </p>
                  <div className="space-y-3">
                    <fieldset className="space-y-2">
                      <legend className="sr-only">Peer benchmark participation</legend>
                      {PEER_BENCHMARK_CHOICES.map((choice) => (
                        <label key={choice.value} className="flex items-start gap-2 cursor-pointer">
                          <input
                            type="radio"
                            name="peerBenchmarkParticipation"
                            checked={peerBenchmarkParticipation(editingTenant) === choice.value}
                            onChange={() => setEditingTenant({ ...editingTenant, ...choice.flags })}
                            className="mt-0.5 w-4 h-4 text-indigo-600 border-gray-300 focus:ring-indigo-500"
                          />
                          <span className="min-w-0">
                            <span className="block text-sm font-medium text-gray-700">{choice.label}</span>
                            <span className="block text-xs text-gray-500">{choice.description}</span>
                          </span>
                        </label>
                      ))}
                    </fieldset>

                    {peerBenchmarkParticipation(editingTenant) !== 'takes_part' && (
                      <div>
                        <label className="block text-sm font-medium text-gray-700 mb-1">Note</label>
                        <input
                          type="text"
                          value={editingTenant.peerBenchmarkExcludedReason || ''}
                          onChange={(e) => setEditingTenant({ ...editingTenant, peerBenchmarkExcludedReason: e.target.value })}
                          placeholder="Optional: contract, ticket or demo, and the date"
                          className="w-full px-3 py-2 border border-gray-300 rounded-lg text-sm focus:ring-2 focus:ring-indigo-500 focus:border-indigo-500"
                        />
                      </div>
                    )}
                  </div>
                </div>

                {/* Tenant Suspension */}
                <div className="bg-red-50 border border-red-200 rounded-lg p-4">
                  <h3 className="font-semibold text-red-900 mb-1">Tenant Suspension</h3>
                  <p className="text-xs text-gray-600 mb-3">
                    Blocks sign-in and tenant auto-activation while the tenant&apos;s data stays in
                    place — this is the durable lock-out lever for abuse cases (offboarding below is
                    not: it deletes the suspension along with everything else).
                  </p>
                  <div className="space-y-3">
                    <label className="flex items-center space-x-2 cursor-pointer">
                      <input
                        type="checkbox"
                        checked={editingTenant.disabled}
                        onChange={(e) => setEditingTenant({ ...editingTenant, disabled: e.target.checked })}
                        className="w-4 h-4 text-red-600 border-gray-300 rounded focus:ring-red-500"
                      />
                      <span className="text-sm font-medium text-gray-700">Suspend Tenant</span>
                    </label>

                    {editingTenant.disabled && (
                      <>
                        <div>
                          <label className="block text-sm font-medium text-gray-700 mb-1">Reason</label>
                          <input
                            type="text"
                            value={editingTenant.disabledReason || ''}
                            onChange={(e) => setEditingTenant({ ...editingTenant, disabledReason: e.target.value })}
                            placeholder="Optional: Why is this tenant suspended?"
                            className="w-full px-3 py-2 border border-gray-300 rounded-lg text-sm focus:ring-2 focus:ring-red-500 focus:border-red-500"
                          />
                        </div>
                        <div>
                          <label className="block text-sm font-medium text-gray-700 mb-1">Disabled Until</label>
                          <input
                            type="datetime-local"
                            value={editingTenant.disabledUntil ? new Date(editingTenant.disabledUntil).toISOString().slice(0, 16) : ''}
                            onChange={(e) => setEditingTenant({ ...editingTenant, disabledUntil: e.target.value ? new Date(e.target.value).toISOString() : undefined })}
                            className="w-full px-3 py-2 border border-gray-300 rounded-lg text-sm focus:ring-2 focus:ring-red-500 focus:border-red-500"
                          />
                          <p className="text-xs text-gray-500 mt-1">Optional: Auto-enable after this date/time</p>
                        </div>
                      </>
                    )}
                  </div>
                </div>

                {/* Offboarding record — shown instead of the Offboard action while the cascade owns
                    the row. Failed is a dead end on the backend until an operator retries here. */}
                {editingRecord ? (
                  <div className="bg-red-50 border-2 border-red-300 rounded-lg p-4">
                    <div className="flex items-center justify-between mb-2">
                      <h3 className="font-semibold text-red-900">Offboarding</h3>
                      <span
                        className={`inline-flex items-center px-2 py-1 rounded-full text-xs font-medium ${
                          editingRecord.status === "Failed"
                            ? "bg-red-100 text-red-800"
                            : editingRecord.status === "Completed"
                              ? "bg-green-100 text-green-800"
                              : "bg-amber-100 text-amber-800"
                        }`}
                      >
                        {editingRecord.status}
                      </span>
                    </div>
                    <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-xs text-gray-700 mb-3">
                      <dt className="text-gray-500">Started</dt>
                      <dd>{new Date(editingRecord.initiatedAt).toLocaleString()} by {editingRecord.initiatedBy}</dd>
                      <dt className="text-gray-500">Attempts</dt>
                      <dd>{editingRecord.retryCount}</dd>
                      {editingRecord.drainCompletedAt && (
                        <>
                          <dt className="text-gray-500">Drain done</dt>
                          <dd>{new Date(editingRecord.drainCompletedAt).toLocaleString()}</dd>
                        </>
                      )}
                      {editingRecord.status === "Failed" && (
                        <>
                          <dt className="text-gray-500">Failed</dt>
                          <dd>
                            {editingRecord.failedAt ? new Date(editingRecord.failedAt).toLocaleString() : "—"}
                            {" "}in phase <span className="font-mono">{editingRecord.failedPhase || "unknown"}</span>
                          </dd>
                          {editingRecord.errorMessage && (
                            <>
                              <dt className="text-gray-500">Error</dt>
                              <dd className="break-words">{editingRecord.errorMessage}</dd>
                            </>
                          )}
                        </>
                      )}
                    </dl>
                    {editingRecord.status === "Failed" ? (
                      <>
                        <p className="text-xs text-red-700 font-medium mb-3">
                          The cascade stopped and will not resume on its own. The tenant stays suspended and
                          its remaining data stays in place until the offboarding is retried. Fix the cause
                          first if the phase points at one (the backend log carries the details).
                        </p>
                        <button
                          onClick={() => { setRetryError(null); setRetryDialogOpen(true); }}
                          disabled={!canMutate || retrying}
                          className="px-4 py-2 bg-red-600 text-white rounded-md hover:bg-red-700 disabled:opacity-50 text-sm font-medium"
                        >
                          Retry offboarding…
                        </button>
                      </>
                    ) : editingRecord.status === "Completed" ? (
                      <p className="text-xs text-gray-600">
                        The cascade has finished; the tenant row disappears once the marker&apos;s grace window
                        has passed.
                      </p>
                    ) : (
                      <p className="text-xs text-gray-600">
                        The cascade is running. Re-running the Offboard action would only re-queue it; nothing to do here.
                      </p>
                    )}
                  </div>
                ) : (
                  <>
                    {/* Danger Zone — offboarding cascade (own path: DELETE tenants/{id}/offboard;
                        deliberately NOT part of the modal's Save button) */}
                    <div className="bg-red-50 border-2 border-red-300 rounded-lg p-4">
                      <h3 className="font-semibold text-red-900 mb-1">Offboard Tenant</h3>
                      <p className="text-xs text-gray-600 mb-2">
                        Suspends the tenant immediately and permanently deletes all of its data
                        (sessions, events, rules, admins, configuration) after a short drain window.
                        Same cascade as the tenant&apos;s self-service offboarding.
                      </p>
                      <p className="text-xs text-red-700 font-medium mb-3">
                        Not a ban: the deletion includes the suspension, so once the cascade completes a
                        new sign-in re-onboards (and auto-activates) the tenant. To lock a tenant out,
                        suspend it above and leave its data in place.
                      </p>
                      <button
                        onClick={() => { setOffboardError(null); setOffboardDialogOpen(true); }}
                        disabled={!canMutate || offboarding}
                        className="px-4 py-2 bg-red-600 text-white rounded-md hover:bg-red-700 disabled:opacity-50 text-sm font-medium"
                      >
                        Offboard Tenant…
                      </button>
                    </div>
                  </>
                )}

              </div>

              {/* Modal Actions. Every box of the editor reports here (members, identity bindings, plan,
                  save): the footer stays in view however far the editor is scrolled. */}
              <div className="sticky bottom-0 bg-gray-50 px-6 py-4 border-t border-gray-200 rounded-b-lg">
                <AdminNotifications />
                <div className="flex justify-end space-x-3">
                  <button
                    onClick={() => {
                      setError(null);
                      setSuccessMessage(null);
                      setEditingTenant(null);
                    }}
                    disabled={savingTenant}
                    className="px-4 py-2 border border-gray-300 rounded-md text-gray-700 bg-white hover:bg-gray-50 disabled:opacity-50"
                  >
                    Cancel
                  </button>
                  <button
                    onClick={() => handleSaveTenant(editingTenant)}
                    disabled={!canMutate || savingTenant}
                    className="px-4 py-2 bg-green-600 text-white rounded-md hover:bg-green-700 disabled:opacity-50 flex items-center space-x-2"
                  >
                    {savingTenant ? (
                      <>
                        <div className="animate-spin rounded-full h-4 w-4 border-b-2 border-white"></div>
                        <span>Saving...</span>
                      </>
                    ) : (
                      <span>Save Changes</span>
                    )}
                  </button>
                </div>
              </div>
            </div>
          </div>
        </ModalPortal>
      )}

      {/* Offboarding confirmation (renders above the editor modal) */}
      {editingTenant && offboardDialogOpen && (
        <OffboardTenantConfirmDialog
          tenantLabel={editingTenant.domainName || editingTenant.tenantId}
          tenantId={editingTenant.tenantId}
          saving={offboarding}
          error={offboardError}
          onCancel={() => setOffboardDialogOpen(false)}
          onConfirm={() => handleOffboardTenant(editingTenant)}
        />
      )}

      {/* Retry confirmation for a Failed offboarding (same dialog, retry variant) */}
      {editingTenant && retryDialogOpen && editingRecord && (
        <OffboardTenantConfirmDialog
          tenantLabel={editingTenant.domainName || editingTenant.tenantId}
          tenantId={editingTenant.tenantId}
          saving={retrying}
          error={retryError}
          retryOfFailedPhase={editingRecord.failedPhase || "unknown"}
          onCancel={() => setRetryDialogOpen(false)}
          onConfirm={() => handleRetryOffboarding(editingTenant)}
        />
      )}

      {/* App-homing flip confirmation (renders above the editor modal) */}
      {editingTenant && homingDialogTarget && (
        <AppHomingConfirmDialog
          tenantLabel={editingTenant.domainName || editingTenant.tenantId}
          target={homingDialogTarget}
          entraAppRolesEnabled={editingTenant.entraAppRolesEnabled ?? false}
          saving={savingHoming}
          error={homingError}
          onCancel={() => setHomingDialogTarget(null)}
          onConfirm={(force) => handleFlipHoming(editingTenant, homingDialogTarget, force)}
        />
      )}
    </>
  );
}
