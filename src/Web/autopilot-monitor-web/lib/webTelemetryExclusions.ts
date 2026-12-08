/**
 * Requests the web SDK must NOT record as dependencies: everything the page fetches from the
 * site's own origins that is not an API call — the router's RSC route payloads (`__next.*.txt`,
 * `index.txt`, prefetched on hover and on navigation), static JSON (whats-new, version,
 * platform-stats) and the router's HEAD self-requests. Measured 2026-09-23 over 7 days: 20k of
 * 62k dependency rows and 21 of 67 MB, none of it useful — the field measurement needs the API,
 * SignalR and token calls only, and those stay tracked.
 *
 * Two layers, same patterns: `excludeRequestFromAutoTrackingPatterns` stops the SDK from even
 * instrumenting a matching request, but the SDK (3.4.4, `_isDisabledRequest`) reads the URL
 * only from a string or a `Request` — Next's router calls `fetch` with `URL` objects, for which
 * it sees an empty string and never matches (verified 2026-09-23 against the ingest batch). The
 * dependency initializer therefore drops the finished item by the URL the SDK resolved.
 * The SDK lowercases the URL before testing; a relative fetch stays relative
 * (`/whats-new.json`), an absolute one keeps its origin, both shapes are covered. `/api/` is
 * carved out so the dev proxy (`http://localhost:3000/api/...`) and any same-origin API call
 * remain dependencies.
 */
function escapeRegExp(value: string): string {
  return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

/** Relative own-origin fetch that is not an API call. */
const RELATIVE_NON_API = /^\/(?!api\/)/;

export function buildOwnOriginNonApiPatterns(origins: readonly string[]): RegExp[] {
  const patterns: RegExp[] = [RELATIVE_NON_API];
  const seen = new Set<string>();
  for (const candidate of origins) {
    let origin: string;
    try {
      origin = new URL(candidate).origin.toLowerCase();
    } catch {
      continue;
    }
    if (seen.has(origin)) continue;
    seen.add(origin);
    patterns.push(new RegExp(`^${escapeRegExp(origin)}/(?!api/)`));
  }
  return patterns;
}

/** True when the SDK would drop the request (mirrors its pattern loop, for tests and reasoning). */
export function isExcludedRequest(url: string, patterns: readonly RegExp[]): boolean {
  const lowered = url.toLowerCase();
  return patterns.some((pattern) => pattern.test(lowered));
}

/**
 * The fields of the SDK's dependency item this module reads and writes (IDependencyTelemetry).
 * `target` is the absolute URL the SDK resolved through an anchor element (relative fetches and URL
 * objects included); `name` is `METHOD url-as-written` and is deliberately NOT used to decide a drop —
 * a relative name like `POST /organizations/oauth2/v2.0/token` says nothing about the host — but it
 * carries the query, so `scrubDependencyUrls` redacts it like the other two.
 */
export interface DependencyItemLike {
  name?: string;
  target?: string;
  data?: string;
}

/**
 * For `addDependencyInitializer`: true when the finished dependency item is one of the excluded
 * own-origin fetches (the initializer then returns false and the SDK drops the item). Only an
 * absolute URL can be judged; a bare host or a missing field keeps the item.
 */
export function shouldDropDependency(item: DependencyItemLike, patterns: readonly RegExp[]): boolean {
  return [item.target, item.data].some((url) => typeof url === "string" && /^https?:\/\//i.test(url) && isExcludedRequest(url, patterns));
}

// --- Credential query values never leave the browser --------------------------------------------
//
// Same rule as the backend's request rows (RequestTelemetryMiddleware.RedactQuery): the value of a
// query parameter that is a credential is replaced before an item leaves the browser. In this app
// the delegation invitation carries one (`/delegations/accept/?token=` and its preview call) and the
// e-mail updates unsubscribe call does (`?t=`); the SDK records page URLs and fetched URLs whole.

/** Query parameters whose value is a credential: the backend's `CredentialQueryParameters`. */
const CREDENTIAL_QUERY_PARAMETERS: readonly string[] = ["t", "token", "secret"];

const REDACTED_VALUE = "redacted";

function isCredentialParameter(name: string): boolean {
  let decoded = name.replace(/\+/g, " ");
  try {
    decoded = decodeURIComponent(decoded);
  } catch {
    // A malformed escape is compared as written.
  }
  return CREDENTIAL_QUERY_PARAMETERS.includes(decoded.toLowerCase());
}

/**
 * The URL with the value of every credential query parameter replaced by `redacted`, names compared
 * decoded and without case, the way a server reads them. Everything else stays exactly as written,
 * the fragment included; a URL without a query is returned unchanged.
 */
export function redactCredentialQuery(url: string): string {
  const hash = url.indexOf("#");
  const beforeFragment = hash >= 0 ? url.slice(0, hash) : url;
  const question = beforeFragment.indexOf("?");
  if (question < 0) return url;
  const parameters = beforeFragment
    .slice(question + 1)
    .split("&")
    .map((part) => {
      const equals = part.indexOf("=");
      return equals >= 0 && isCredentialParameter(part.slice(0, equals)) ? `${part.slice(0, equals)}=${REDACTED_VALUE}` : part;
    });
  return beforeFragment.slice(0, question + 1) + parameters.join("&") + url.slice(beforeFragment.length);
}

/**
 * For `addDependencyInitializer`, on an item that is kept: redacts the credential query values in
 * `name`, `target` and `data`, in place. Missing or non-string fields are left alone. Returns true
 * when something was redacted, for the tests.
 */
export function scrubDependencyUrls(item: DependencyItemLike): boolean {
  let changed = false;
  for (const field of ["name", "target", "data"] as const) {
    const value = item[field];
    if (typeof value !== "string") continue;
    const scrubbed = redactCredentialQuery(value);
    if (scrubbed !== value) {
      item[field] = scrubbed;
      changed = true;
    }
  }
  return changed;
}

// --- Page-view URLs: no fragment, no credential value --------------------------------------------
//
// The SDK records the document URL on page views (`pageViews.url`, from `baseData.uri`, plus the
// previous URL in `refUri` for auto route tracking) and on the page-load timings
// (`browserTimings.url`, same field). It copies `location.href` with the fragment, and the push
// receiver carries a one-shot pairing code in its fragment (`/push/pair/#p=<code>`, K8) — a
// secret that must not reach telemetry. The telemetry initializer below cuts every fragment off
// those two item kinds and redacts credential query values; no page of this app keys anything on a
// fragment that telemetry needs.

/** `baseType` of the SDK items whose `baseData.uri`/`refUri` carry the document URL. */
export const PAGE_VIEW_BASE_TYPES: readonly string[] = ["PageviewData", "PageviewPerformanceData"];

/** The URL up to (excluding) its first `#`; a URL without a fragment is returned unchanged. */
export function stripUrlFragment(url: string): string {
  const hash = url.indexOf("#");
  return hash >= 0 ? url.slice(0, hash) : url;
}

/** The fields of an ITelemetryItem this initializer reads and writes. */
export interface PageViewEnvelopeLike {
  baseType?: string;
  baseData?: Record<string, unknown>;
}

/**
 * For `addTelemetryInitializer`: removes the fragment from `uri` and `refUri` of a page view or
 * page-view-performance item and redacts their credential query values, in place. Other item kinds
 * and missing fields are left alone. Returns true when something changed, for the tests.
 */
export function scrubPageViewUrls(envelope: PageViewEnvelopeLike): boolean {
  if (!envelope.baseType || !PAGE_VIEW_BASE_TYPES.includes(envelope.baseType) || !envelope.baseData) return false;
  let changed = false;
  for (const field of ["uri", "refUri"]) {
    const value = envelope.baseData[field];
    if (typeof value !== "string") continue;
    const scrubbed = redactCredentialQuery(stripUrlFragment(value));
    if (scrubbed !== value) {
      envelope.baseData[field] = scrubbed;
      changed = true;
    }
  }
  return changed;
}
