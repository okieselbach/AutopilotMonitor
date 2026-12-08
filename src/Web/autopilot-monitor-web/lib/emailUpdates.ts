/**
 * E-mail updates (plan email-updates-subscription): a portal user's own subscription to What's new and Service
 * announcements by e-mail, with a double opt-in. The rules the dialog and the two pages behind the mail links
 * share, kept free of React and fetch so vitest covers them; the calls are in lib/emailUpdatesApi.ts.
 */
import { ApiError } from "@/lib/apiClient";
import type { ApiErrorCode } from "@/lib/apiErrorCodes";
import { SHARED_MANIFEST } from "@/lib/generated/shared-manifests.generated";
import type { EmailUpdatesStatusResponse, EmailUpdatesSubscribeRequest } from "@/lib/generated/wire-types.generated";
import { hasOwnTenantOrPlatformRole, type TenantScopeUser } from "@/lib/tenantScope";

/** How long a confirmation link works (Constants.EmailUpdates.ConfirmationHours): the texts say it, the backend enforces it. */
export const CONFIRMATION_HOURS = SHARED_MANIFEST.emailUpdates.limits.confirmationHours;

/** The longest address the backend takes (RFC 5321). */
export const MAX_ADDRESS_CHARS = 254;

const STATUSES = SHARED_MANIFEST.emailUpdates.statuses;

/** none · pending (a confirmation link is out) · confirmed (updates go out). */
export type EmailUpdatesStatus = (typeof STATUSES)[number];

const LINK_UNUSABLE = "EmailUpdatesLinkUnusable" satisfies ApiErrorCode;
const CONFIRMATION_LIMIT = "EmailUpdatesConfirmationLimit" satisfies ApiErrorCode;

/**
 * The portal routes are MemberRead: a role in the own tenant, or a platform role. Delegated-only and role-less
 * sign-ins get no entry point, because the backend would refuse them.
 */
export function canUseEmailUpdates(user: TenantScopeUser | null | undefined): boolean {
  return hasOwnTenantOrPlatformRole(user);
}

/** The state of a status response; a value this build does not know reads as none. */
export function statusOf(response: EmailUpdatesStatusResponse): EmailUpdatesStatus {
  return (STATUSES as readonly string[]).includes(response.status) ? (response.status as EmailUpdatesStatus) : "none";
}

/** What the dialog's form holds: the topics and the address as typed. */
export interface EmailUpdatesForm {
  email: string;
  whatsNew: boolean;
  announcements: boolean;
}

/** A plain address with a dotted domain: enough to turn Subscribe or Save on. The backend's check stays the authority. */
export function isPlausibleEmail(value: string): boolean {
  const address = value.trim();
  return address.length <= MAX_ADDRESS_CHARS && /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(address);
}

/** The address as the backend stores it: outer spaces trimmed, the domain in lower case, the local part as typed. */
export function normalizeAddress(value: string): string {
  const trimmed = value.trim();
  const at = trimmed.lastIndexOf("@");
  return at < 0 ? trimmed : trimmed.slice(0, at + 1) + trimmed.slice(at + 1).toLowerCase();
}

/** Why Subscribe or Save stays off (the disabled button's tooltip), or null when the form can be sent. */
export function formProblem(form: EmailUpdatesForm): string | null {
  if (!isPlausibleEmail(form.email)) return "Enter a valid e-mail address.";
  if (!form.whatsNew && !form.announcements) return "Choose at least one topic.";
  return null;
}

/**
 * The form a status opens with: its topics and address, or both topics and the sign-in name when that is an
 * address and nothing is stored.
 */
export function initialForm(status: EmailUpdatesStatusResponse | null, upn: string | null | undefined): EmailUpdatesForm {
  if (status?.email) return { email: status.email, whatsNew: status.whatsNew, announcements: status.announcements };
  return { email: upn && isPlausibleEmail(upn) ? upn : "", whatsNew: true, announcements: true };
}

/** Save turns on once the topics or the address differ from the stored subscription. */
export function formChanged(form: EmailUpdatesForm, status: EmailUpdatesStatusResponse): boolean {
  return (
    form.whatsNew !== status.whatsNew ||
    form.announcements !== status.announcements ||
    normalizeAddress(form.email) !== (status.email ?? "")
  );
}

/**
 * The PUT body. `resend` asks for a new link for a pending address. Subscribe always asks: the request is stored
 * before its mail goes out, so after a mail that never left a second Subscribe has to send one instead of
 * counting as a change of topics. Save does not ask: changed topics stay in place, and a new address gets a
 * link anyway.
 */
export function subscribeRequest(form: EmailUpdatesForm, resend: boolean): EmailUpdatesSubscribeRequest {
  return { email: form.email.trim(), whatsNew: form.whatsNew, announcements: form.announcements, resend };
}

/** "both", "whatsNew" or "announcements": the topics as a telemetry dimension. */
export function topicsLabel(topics: { whatsNew: boolean; announcements: boolean }): string {
  if (topics.whatsNew && topics.announcements) return "both";
  return topics.whatsNew ? "whatsNew" : "announcements";
}

/** "What's new and Service announcements now go to", or the one topic with its verb. */
export function topicsNowGoTo(whatsNew: boolean, announcements: boolean): string {
  if (whatsNew && announcements) return "What's new and Service announcements now go to";
  return whatsNew ? "What's new now goes to" : "Service announcements now go to";
}

/**
 * The confirmation-mail limit (429 EmailUpdatesConfirmationLimit) carries its own sentence: the wait, and that the
 * last link still works only while one does. Null for every other error.
 */
export function confirmationLimitText(err: unknown): string | null {
  return err instanceof ApiError && err.code === CONFIRMATION_LIMIT && err.message ? err.message : null;
}

/** What a page behind a mail link shows for a failed call: its own text per case, never the API's message. */
export type LinkFailure = "unusable" | "busy" | "failed";

export function linkFailure(err: unknown): LinkFailure {
  if (err instanceof ApiError && err.status === 404 && err.code === LINK_UNUSABLE) return "unusable";
  if (err instanceof ApiError && err.status === 429) return "busy";
  return "failed";
}

/** The secret a mail link carries in its fragment: `#c=…` on the confirmation link, `#t=…` on the unsubscribe link. */
export function linkSecret(hash: string, key: "c" | "t"): string | null {
  return new URLSearchParams(hash.replace(/^#/, "")).get(key) || null;
}
