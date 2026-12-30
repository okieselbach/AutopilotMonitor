/**
 * Where a tenant's devices report to, for the Tenant Management list.
 *
 * The backend keeps one entry per tenant and backend address (GET
 * global/metrics/tenant-device-endpoints). This file turns a tenant's entries and its entry in the
 * agent migration setting into what the list shows: the address of the newest sighting, whether a
 * device fell back to it, and whether the tenant is pinned by hand. Everything here is pure.
 */

import { DEVICE_API_URL_PROD, LEGACY_DEVICE_HOST_URL_PROD } from "@/lib/config";
import type { TenantDeviceEndpointItem } from "@/lib/generated/wire-types.generated";

/** The device endpoint, the one every shipped agent has compiled in, or any other backend address. */
export type EndpointKind = "device" | "previous" | "other";

const DEVICE_HOST = new URL(DEVICE_API_URL_PROD).host;
const PREVIOUS_HOST = new URL(LEGACY_DEVICE_HOST_URL_PROD).host;

export function endpointKind(host: string): EndpointKind {
  return host === DEVICE_HOST ? "device" : host === PREVIOUS_HOST ? "previous" : "other";
}

export interface EndpointSighting {
  host: string;
  kind: EndpointKind;
  seenAtMs: number;
  /** Agent version of the device that was seen; null when it named none. */
  agentVersion: string | null;
}

export interface EndpointFallback {
  host: string;
  atMs: number;
  /** The device's word for why it left its preferred address; null when the entry carries none. */
  reason: string | null;
}

export interface TenantEndpointView {
  /** The newest sighting over all addresses. */
  latest: EndpointSighting;
  /**
   * The fallback of the newest sighting when that was one, otherwise the newest fallback on
   * record at whichever address.
   */
  fallback: EndpointFallback | null;
  /** The newest sighting was itself a fallback. */
  fallsBack: boolean;
}

interface ParsedEntry {
  host: string;
  seenAtMs: number;
  agentVersion: string | null;
  fallbackAtMs: number | null;
  reason: string | null;
}

function parseEntry(item: TenantDeviceEndpointItem): ParsedEntry | null {
  const seenAtMs = Date.parse(item.lastSeenAt);
  if (!item.host || Number.isNaN(seenAtMs)) return null;
  const fallbackAtMs = item.lastFallbackAt ? Date.parse(item.lastFallbackAt) : NaN;
  return {
    host: item.host,
    seenAtMs,
    agentVersion: item.lastAgentVersion || null,
    fallbackAtMs: Number.isNaN(fallbackAtMs) ? null : fallbackAtMs,
    reason: item.lastFallbackReason || null,
  };
}

// The backend writes a fallback sighting with one time for both fields, and a plain sighting moves
// only the "seen" time. An entry whose fallback is not older than its sighting was therefore last
// reached by a fallback.
function lastSightingWasFallback(e: ParsedEntry): boolean {
  return e.fallbackAtMs !== null && e.fallbackAtMs >= e.seenAtMs;
}

function viewOf(entries: readonly ParsedEntry[]): TenantEndpointView {
  let latest = entries[0];
  let fallback: ParsedEntry | null = null;
  for (const e of entries) {
    // Same instant at two addresses: the fallback is the one worth showing.
    if (e.seenAtMs > latest.seenAtMs || (e.seenAtMs === latest.seenAtMs && lastSightingWasFallback(e))) latest = e;
    if (e.fallbackAtMs !== null && (fallback === null || e.fallbackAtMs > fallback.fallbackAtMs!)) fallback = e;
  }
  const fallsBack = lastSightingWasFallback(latest);
  // A tenant that falls back shows that fallback, so that host, time and reason of the pill come
  // from one entry even when a late write left a newer fallback time at another address.
  const shown = fallsBack ? latest : fallback;
  return {
    latest: { host: latest.host, kind: endpointKind(latest.host), seenAtMs: latest.seenAtMs, agentVersion: latest.agentVersion },
    fallback: shown ? { host: shown.host, atMs: shown.fallbackAtMs!, reason: shown.reason } : null,
    fallsBack,
  };
}

/** Lookup key of a tenant: tenant ids are compared without case, like the backend does. */
export function tenantKey(tenantId: string): string {
  return tenantId.toLowerCase();
}

/** The view of every tenant that has at least one readable entry, by `tenantKey`. */
export function indexTenantEndpoints(items: readonly TenantDeviceEndpointItem[]): Map<string, TenantEndpointView> {
  const byTenant = new Map<string, ParsedEntry[]>();
  for (const item of items) {
    const entry = parseEntry(item);
    if (!entry) continue;
    const key = tenantKey(item.tenantId);
    const list = byTenant.get(key);
    if (list) list.push(entry);
    else byTenant.set(key, [entry]);
  }
  const views = new Map<string, TenantEndpointView>();
  for (const [key, entries] of byTenant) views.set(key, viewOf(entries));
  return views;
}

export interface MigrationSetting {
  /** The global target as it is stored; null when none is set. */
  globalTarget: string | null;
  /** The tenants' own entries by `tenantKey`: the stored target, "" for an entry without one. */
  entries: ReadonlyMap<string, string>;
}

/**
 * Reads the agent migration setting of the platform configuration. Follows
 * AdminConfiguration.GetAgentMigrateTenantOverrides on the C# side: a value that is no JSON object
 * of texts, or that names a tenant twice, counts as no entries at all, and the global target then
 * applies to every tenant.
 */
export function parseMigrationSetting(
  globalTarget: string | null | undefined,
  tenantOverridesJson: string | null | undefined,
): MigrationSetting {
  return { globalTarget: globalTarget?.trim() || null, entries: parseOverrides(tenantOverridesJson) };
}

function parseOverrides(json: string | null | undefined): ReadonlyMap<string, string> {
  const none = new Map<string, string>();
  if (!json?.trim()) return none;
  let parsed: unknown;
  try {
    parsed = JSON.parse(json);
  } catch {
    return none;
  }
  if (parsed === null || typeof parsed !== "object" || Array.isArray(parsed)) return none;
  const entries = new Map<string, string>();
  for (const [tenantId, target] of Object.entries(parsed)) {
    if (target !== null && typeof target !== "string") return none;
    const key = tenantKey(tenantId);
    if (entries.has(key)) return none;
    entries.set(key, target ?? "");
  }
  return entries;
}

/** The host of a stored target for display; the stored text itself when it is no URL. */
export function targetLabel(target: string): string {
  try {
    return new URL(target).host || target;
  } catch {
    return target;
  }
}

/**
 * The values a tenant carries in the "Device endpoint" facet: where its newest sighting was, whether
 * a device fell back, and whether the tenant has an entry of its own in the migration setting.
 */
export function endpointFacetValues(view: TenantEndpointView | undefined, ownEntry: string | undefined): string[] {
  const values: string[] = [view ? view.latest.kind : "none"];
  if (view?.fallsBack) values.push("falls-back");
  else if (view?.fallback) values.push("fell-back");
  if (ownEntry !== undefined) values.push("pinned");
  return values;
}

export type EndpointBadgeTone = "context" | "attention" | "pinned";

export interface EndpointBadge {
  text: string;
  title: string;
  tone: EndpointBadgeTone;
}

const KIND_TEXT: Record<EndpointKind, string> = {
  device: "agent.",
  previous: "Previous endpoint",
  other: "Other endpoint",
};

function withAgent(version: string | null): string {
  return version ? `, agent ${version}` : "";
}

function withReason(reason: string | null): string {
  return reason ? ` (${reason})` : "";
}

/**
 * The pills of one tenant row: one for the newest sighting, which turns into "Falls back" when
 * that sighting was a fallback, and one for an entry of its own in the migration setting. A tenant
 * without a sighting and without an entry has none.
 */
export function endpointBadges(
  view: TenantEndpointView | undefined,
  ownEntry: string | undefined,
  formatTime: (ms: number) => string,
): EndpointBadge[] {
  const badges: EndpointBadge[] = [];
  if (view) {
    const { latest, fallback } = view;
    if (view.fallsBack && fallback) {
      badges.push({
        text: "Falls back",
        tone: "attention",
        title: `A device fell back to ${latest.host} on ${formatTime(fallback.atMs)}${withReason(fallback.reason)}${withAgent(latest.agentVersion)}.`,
      });
    } else {
      const earlier = fallback
        ? ` Last fallback: ${formatTime(fallback.atMs)} to ${fallback.host}${withReason(fallback.reason)}.`
        : "";
      badges.push({
        text: KIND_TEXT[latest.kind],
        tone: "context",
        title: `Devices last reported to ${latest.host} on ${formatTime(latest.seenAtMs)}${withAgent(latest.agentVersion)}.${earlier}`,
      });
    }
  }
  if (ownEntry !== undefined) {
    const target = ownEntry.trim();
    badges.push({
      text: "Pinned",
      tone: "pinned",
      title: target
        ? `Agent migration setting: this tenant's devices are sent to ${targetLabel(target)}.`
        : "Agent migration setting: this tenant has an entry without a target, so a global target does not apply to it.",
    });
  }
  return badges;
}
