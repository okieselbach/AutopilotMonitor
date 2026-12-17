/**
 * Canonical in-app URL builders — the single definition of every deep-linkable
 * route shape. All link sites MUST build URLs through these helpers; never
 * hand-concatenate `/sessions/...` etc. in components.
 *
 * The detail routes are query-string based (`/sessions?id=...`) because the
 * portal is a static export: path parameters would require prerendering
 * unbounded id spaces. Legacy path-shape URLs (`/sessions/{id}` from old
 * Teams/Slack/webhook notifications) are rewritten client-side by
 * LegacyPathRedirect using the same builders.
 *
 * Rule: the fragment (#...) always comes AFTER the query string.
 */

import type { Route } from "next";
import { appInstallSourceParam } from "@/lib/appInstallSources";
import { VIEW_AS_PARAM, VIEW_AS_ROLE_PARAM } from "@/lib/viewAs";
import type { TenantRole } from "@/types/auth";

function withQuery<T extends string>(
  path: Route<T>,
  params: Record<string, string | undefined>,
  hash?: string,
): Route {
  const qs = Object.entries(params)
    .filter(([, v]) => v !== undefined && v !== "")
    .map(([k, v]) => `${k}=${encodeURIComponent(v as string)}`)
    .join("&");
  const fragment = hash ? (hash.startsWith("#") ? hash : `#${hash}`) : "";
  // Appending a query/fragment to an already-validated Route keeps it valid.
  return `${path}${qs ? `?${qs}` : ""}${fragment}` as Route;
}

export function sessionUrl(
  sessionId: string,
  opts?: { tenantId?: string; hash?: string },
): Route {
  return withQuery("/sessions", { id: sessionId, tenantId: opts?.tenantId }, opts?.hash);
}

/** Fleet Health; `tenantId` seeds a cross-tenant caller's tenant selection (GA and delegated). */
export function fleetHealthUrl(opts?: { tenantId?: string; hash?: string }): Route {
  return withQuery("/fleet-health", { tenantId: opts?.tenantId }, opts?.hash);
}

export function networkTimelineUrl(
  sessionId: string,
  opts?: { tenantId?: string },
): Route {
  return withQuery("/sessions/network-timeline", { id: sessionId, tenantId: opts?.tenantId });
}

export function diagnosisUrl(sessionId: string, opts?: { tenantId?: string }): Route {
  return withQuery("/diagnosis", { id: sessionId, tenantId: opts?.tenantId });
}

/** `source` is the install channel; the Intune default ("ime") is left out of the URL. */
export function appDetailUrl(
  appName: string,
  opts?: { days?: string; tenantId?: string; source?: string },
): Route {
  return withQuery("/apps/detail", {
    name: appName,
    days: opts?.days,
    tenantId: opts?.tenantId,
    source: appInstallSourceParam(opts?.source),
  });
}

/** Software hub tabs a link can open; Installs is the default and never in the URL. */
export type AppsHubTab = "inventory" | "vulnerabilities";

/**
 * The Software hub. `days` carries a window other than the hub's default. `tenantId` opens a Global
 * Admin on that tenant (the hub seeds its scope from it on first load); everyone else keeps their scope.
 */
export function appsHubUrl(opts?: { tab?: AppsHubTab; days?: number; tenantId?: string }): Route {
  return withQuery("/apps", { tab: opts?.tab, days: opts?.days?.toString(), tenantId: opts?.tenantId });
}

export function dashboardUrl(opts?: {
  status?: string;
  search?: string;
  tenant?: string;
  ruleId?: string;
}): Route {
  return withQuery("/dashboard", {
    status: opts?.status,
    search: opts?.search,
    tenant: opts?.tenant,
    ruleId: opts?.ruleId,
  });
}

export function backupUrl(backupId: string): Route {
  return withQuery("/admin/backups/detail", { id: backupId });
}

export function deviceBlockUrl(
  sessionId: string,
  reason: string,
  action?: "Block" | "Kill",
): Route {
  return withQuery("/admin/security/device-block", { sessionId, reason, action });
}

/** Tenant Management narrowed to one tenant (its search box takes the id). */
export function tenantManagementUrl(tenantId: string): Route {
  return withQuery("/admin/tenants/management", { tenantId });
}

/** A tenant's portal as one of its members sees it, read-only (Global Admin only; lib/viewAs.ts). Admin unless a role is named. */
export function viewAsUrl(tenantId: string, role?: Exclude<TenantRole, "Admin">): Route {
  return withQuery("/dashboard", { [VIEW_AS_PARAM]: tenantId, [VIEW_AS_ROLE_PARAM]: role });
}

export function customsArchiveUrl(tenantId: string, historyRowKey: string): Route {
  return withQuery("/admin/customs-archive/detail", {
    tenantId,
    rowKey: historyRowKey,
  });
}

/** Anchor of the TLS-inspection device list under Settings → Autopilot Validation. */
export const TLS_INSPECTION_ANCHOR = "tls-inspection";

/** The TLS-inspection device list (dashboard notice); the bell links the same place (Constants.PortalTlsInspectionPath). */
export function tlsInspectionUrl(): Route {
  return withQuery("/settings/tenant/autopilot", {}, TLS_INSPECTION_ANCHOR);
}

/** The push receiver's history; `fragment` is pushCore's entryFragment(id) to open one entry. */
export function pushHistoryUrl(fragment?: string): Route {
  return withQuery("/push", {}, fragment);
}

/**
 * Compile-time validates a route literal that targets a DYNAMIC route (e.g.
 * `/admin/settings/[section]`): the bare `Route` type only covers static
 * routes, so dynamic-section literals — nav configs, section index redirects —
 * go through this identity helper, where inference of `T` runs the literal
 * against the generated route union. A typo'd prefix is a compile error.
 */
export function route<T extends string>(href: Route<T>): Route {
  return href as Route;
}

/**
 * Brands an in-app href that only exists at runtime (backend-emitted
 * notification deep links, the persisted post-login return URL) for the typed
 * router APIs. The compiler cannot validate data, only literals — producers of
 * these hrefs are responsible for emitting canonical shapes (ideally via the
 * builders above). Keep every such cast behind this single seam.
 */
export function trustedRoute(href: string): Route {
  return href as Route;
}
