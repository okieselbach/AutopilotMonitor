import { AsyncLocalStorage } from 'node:async_hooks';
import { API_BASE_URL } from './config.js';
import type { ApiErrorResponse } from './generated/wire-types.generated.js';

const BASE_URL = API_BASE_URL;

/** Default timeout for backend API requests (30 seconds) */
const API_TIMEOUT_MS = 30_000;

/**
 * Longest Retry-After (seconds) apiFetch waits for before its one automatic retry on 429/503.
 * A longer wait is the caller's decision: the error carries retryAfterSeconds instead.
 */
export const MAX_AUTO_RETRY_AFTER_SECONDS = 10;

/** The error envelope as the MCP reads it: the generated shape plus whatever domain fields a specialised body adds. */
export type ParsedErrorBody = Partial<ApiErrorResponse> & Record<string, unknown>;

/**
 * Structured error thrown when the backend API returns a non-2xx response.
 * Preserves the HTTP status, raw body, and parsed JSON (when available) so
 * downstream error handlers can format rich, AI-consumable messages.
 */
export class ApiError extends Error {
  readonly status: number;
  readonly body: string;
  readonly parsed: ParsedErrorBody | null;
  /**
   * The request's correlation id: the X-Correlation-ID response header (every backend answer
   * carries it — the MCP is server-side, no CORS in the way), else the error envelope's
   * `correlationId`. The handle an operator pivots on in the backend logs.
   */
  readonly correlationId: string | null;
  /** Seconds the server asked us to wait (Retry-After header, else the envelope's retryAfterSeconds); null when it sent none. */
  readonly retryAfterSeconds: number | null;

  constructor(status: number, body: string, correlationIdHeader: string | null = null, retryAfterHeader: string | null = null) {
    super(`API error ${status}: ${body}`);
    this.name = 'ApiError';
    this.status = status;
    this.body = body;
    try {
      this.parsed = JSON.parse(body) as ParsedErrorBody;
    } catch {
      this.parsed = null;
    }
    const fromBody = typeof this.parsed?.correlationId === 'string' && this.parsed.correlationId ? this.parsed.correlationId : null;
    this.correlationId = correlationIdHeader || fromBody;
    this.retryAfterSeconds = parseRetryAfter(retryAfterHeader) ?? bodyRetryAfter(this.parsed);
  }
}

function parseRetryAfter(header: string | null): number | null {
  if (!header) return null;
  const seconds = Number.parseInt(header, 10);
  return Number.isFinite(seconds) && seconds >= 0 ? seconds : null;
}

function bodyRetryAfter(parsed: ParsedErrorBody | null): number | null {
  return typeof parsed?.retryAfterSeconds === 'number' && Number.isFinite(parsed.retryAfterSeconds) ? parsed.retryAfterSeconds : null;
}

/**
 * Per-request caller context using AsyncLocalStorage.
 *
 * Each incoming MCP request runs inside its own async context (via
 * `runWithCaller`), carrying the Bearer token and the caller's resolved
 * platform role. Tools route on platform SCOPE (Global Admin OR the read-only
 * Global Reader — the server is read-only, so both have identical cross-tenant
 * reach):
 *   - global scope → /api/global/* (cross-tenant; tenantId is a filter param)
 *   - tenant user  → /api/* (tenant-scoped; JWT-tid is authoritative)
 *
 * Concurrent sessions cannot overwrite each other's context even when
 * async operations interleave on the event loop.
 */
interface CallerContext {
  token: string;
  /** True only for a platform Global Admin (write tier — not currently used by the read-only MCP). */
  isGlobalAdmin: boolean;
  /** True for the read-only Global Reader platform tier. */
  isGlobalReader?: boolean;
  /**
   * Managed tenant IDs (lowercase) when the caller is a delegated (scoped-global / MSP) admin. A
   * delegated caller has NO platform role (isGlobalAdmin/isGlobalReader both false) yet still gets
   * cross-tenant ROUTING bounded to exactly these tenants — see `hasCrossTenantRouting` /
   * `enforceDelegatedTenant`. Absent/empty ⇒ not delegated.
   */
  delegatedTenantIds?: string[];
  /** Strongest delegated role ("DelegatedAdmin" | "DelegatedReader"); informational (read-only server). */
  delegatedRole?: string;
  /**
   * The caller's member role ("Admin" | "Operator" | "Viewer") in the tenant the token was issued for, as the
   * backend's access check reports it (client-capped). Gates the tools whose backend route needs the
   * Tenant Admin role — see `canRunRuleDryRun`. Absent without a role and for platform roles.
   */
  tenantRole?: string;
  /**
   * The caller's home tenant (lowercase JWT `tid`). Set for every caller (harmless for GA / plain tenant
   * users, who never consult it). Its purpose is the delegated (MSP) case: a delegated caller who is ALSO
   * a member/operator of their OWN home tenant must keep reading it over MCP. That access is member-based
   * (JWT-bound `/api/*`), NOT a delegated grant — the home tenant is not in `delegatedTenantIds` and the
   * `/api/global/*` drill is bounded to the managed set (would return empty for it). So the home tenant is
   * accepted by `enforceDelegatedTenant` and routed to the tenant-scoped member path by
   * `pickGlobalOrTenantPath`. The backend is authoritative: a delegated caller who is NOT a member of their
   * home tenant is simply denied there (MemberRead), so accepting the id here never leaks.
   */
  homeTenantId?: string;
  /**
   * The caller's UPN (lowercase). Used only to derive a display label for the SYNTHESIZED home-tenant
   * entry in get_tenants(view="list") for a delegated caller: the home tenant is never in the backend-bounded
   * config/all subset, and the backend derives a tenant's DomainName from a member's UPN suffix at
   * onboarding anyway — so the UPN domain matches what the real row would say (web analog: upnDomain
   * in utils/homeTenantScope.ts).
   */
  upn?: string;
  /**
   * The caller asked for indented (pretty-printed) tool results via the `X-MCP-Pretty: 1` request
   * header — a per-CLIENT preference for humans reading results in an interactive client. The
   * platform default is compact JSON: measured with an OpenAI-family tokenizer, indentation costs
   * 14-46 % more tokens (2-2.7 tokens per line for newline + indent + colon spacing), which the
   * wire's gzip does not remove from a model's context.
   */
  prettyJson?: boolean;
  /**
   * Fires when the client closes the HTTP request before the response is written — the transport's
   * cancellation signal (spec 2026-07-28: closing the response stream cancels the request). apiFetch
   * folds it into every backend call so an abandoned tool call stops its backend work instead of
   * running to its own deadline; the timeout-fallback retry and the telemetry read it too.
   */
  signal?: AbortSignal;
}

const callerStore = new AsyncLocalStorage<CallerContext>();

/** True for the accepted `X-MCP-Pretty` header values ("1" / "true", case-insensitive). */
export function wantsPrettyJson(headerValue: string | string[] | undefined): boolean {
  const raw = Array.isArray(headerValue) ? headerValue[0] : headerValue;
  const v = raw?.trim().toLowerCase();
  return v === '1' || v === 'true';
}

/** True when the current caller opted into pretty-printed results (see CallerContext.prettyJson). */
export function isPrettyJsonRequested(): boolean {
  return callerStore.getStore()?.prettyJson === true;
}

/**
 * Run a callback within an async context that carries the given caller info.
 * All calls to `apiFetch` and routing helpers inside the callback (and its
 * async descendants) will automatically see this context.
 */
export function runWithCaller<T>(ctx: CallerContext, fn: () => T): T {
  return callerStore.run(ctx, fn);
}

export function getCurrentToken(): string | undefined {
  return callerStore.getStore()?.token;
}

/** The current request's cancellation signal (see CallerContext.signal), or undefined without a context. */
export function getCallerSignal(): AbortSignal | undefined {
  return callerStore.getStore()?.signal;
}

/**
 * Returns true if the current request is being made by a Global Admin.
 * Defaults to false when no context is active (e.g. unit tests without
 * an explicit `runWithCaller`).
 */
export function isGlobalAdmin(): boolean {
  return callerStore.getStore()?.isGlobalAdmin === true;
}

/**
 * True when the current caller has platform-wide (cross-tenant) scope — a Global
 * Admin OR a read-only Global Reader. This is what tool routing and tool-catalog
 * gating key off, because the MCP server is entirely read-only: a Global Reader
 * has the same cross-tenant reach as a Global Admin here. Defaults to false when
 * no context is active (e.g. unit tests without an explicit `runWithCaller`).
 */
export function hasGlobalScope(): boolean {
  const store = callerStore.getStore();
  return store?.isGlobalAdmin === true || store?.isGlobalReader === true;
}

/**
 * True when the current caller may run the rule dry-runs (test_rule(mode="session") / test_rule(mode="log_pattern")): their
 * backend routes are TenantAdminOrGlobalReader, so a platform role or the Tenant Admin role in the token's
 * tenant. Everyone else would only collect a 403, so those tools are not registered for them.
 */
export function canRunRuleDryRun(): boolean {
  return hasGlobalScope() || callerStore.getStore()?.tenantRole === 'Admin';
}

/**
 * Managed tenant IDs (lowercase) for the current delegated (MSP) caller, or undefined when the caller is
 * not delegated / no context is active.
 */
export function getDelegatedTenantIds(): string[] | undefined {
  const ids = callerStore.getStore()?.delegatedTenantIds;
  return ids && ids.length > 0 ? ids : undefined;
}

/**
 * True when the current caller is a delegated (scoped-global / MSP) admin — i.e. carries a non-empty
 * managed tenant set. Distinct from `hasGlobalScope()`: a delegated caller has NO platform role, so it
 * must NOT see platform-only tools, but DOES route cross-tenant (bounded to its managed set).
 */
export function isDelegated(): boolean {
  return (callerStore.getStore()?.delegatedTenantIds?.length ?? 0) > 0;
}

/**
 * The current caller's home tenant (lowercase JWT `tid`), or undefined when no context is active / the
 * token carried no tid. Used by the delegated (MSP) routing helpers so a delegated admin who is also a
 * member of their home tenant can still read it via the tenant-scoped member path.
 */
export function getHomeTenantId(): string | undefined {
  return callerStore.getStore()?.homeTenantId;
}

/**
 * The current caller's UPN domain suffix (e.g. "contoso.com" from "alice@contoso.com"), or undefined
 * when no context is active / no UPN was captured. Display label for the synthesized home-tenant entry
 * in get_tenants(view="list") — see CallerContext.upn.
 */
/** The current caller's UPN (lowercase) as the access check recorded it, or undefined without a context. */
export function getCallerUpn(): string | undefined {
  return callerStore.getStore()?.upn;
}

export function getCallerUpnDomain(): string | undefined {
  const upn = callerStore.getStore()?.upn ?? '';
  const at = upn.indexOf('@');
  return at >= 0 ? upn.slice(at + 1) : undefined;
}

/**
 * True when the caller may address the cross-tenant `/api/global/*` paths. That is the union of platform
 * scope (GA / read-only Global Reader, who may omit tenantId for an aggregate) and delegated scope (MSP,
 * who MUST name a managed tenant via ?tenantId=). Used ONLY for path SELECTION — NOT for catalog/secret
 * gating, which stays on `hasGlobalScope()` so a delegated caller never gains a platform-only tool.
 */
export function hasCrossTenantRouting(): boolean {
  return hasGlobalScope() || isDelegated();
}

/**
 * Picks the route prefix for the current caller. A cross-tenant-routing caller (platform GA / Global
 * Reader, OR a delegated MSP admin) uses `/api/global/*`; plain tenant users use the tenant-scoped
 * variant. The same `tenantId` query param is meaningful in both worlds — on `/api/global/*` it filters
 * (and for a delegated caller the backend rescue bounds it to the managed set); on `/api/*` it's
 * informational (backend resolves from JWT).
 *
 * `effectiveTenantId` (the already-`enforceDelegatedTenant`-resolved target) carves out ONE exception: a
 * delegated (MSP) caller reading their OWN home tenant is routed to the tenant-scoped MEMBER path, because
 * their authorization there is member/operator (JWT-bound `/api/*`), NOT a delegated grant — and the
 * `/api/global/*` drill is bounded to the managed set, so it would return an EMPTY page for the home
 * tenant. Omitting the arg preserves the old behavior for every non-home / non-delegated call.
 */
export function pickGlobalOrTenantPath(globalPath: string, tenantPath: string, effectiveTenantId?: string): string {
  if (
    isDelegated() &&
    effectiveTenantId &&
    effectiveTenantId.toLowerCase() === getHomeTenantId()
  ) {
    return tenantPath;
  }
  return hasCrossTenantRouting() ? globalPath : tenantPath;
}

/**
 * Defense-in-depth tenant bound for a delegated (MSP) caller. For a delegated caller it REQUIRES a
 * tenantId that is in the managed set and returns it lowercased; missing or out-of-scope throws with an
 * actionable message. For a non-delegated caller it is a no-op (returns the input unchanged), so
 * platform GA/Reader behavior — where tenantId is optional — is untouched.
 *
 * This makes the "delegated must name a managed tenant; no aggregate" invariant explicit at the tool
 * boundary, on top of the backend middleware bound (which authorizes but cannot guess a tenantId). The ONE
 * deliberate exception is get_metrics(metric="fleet") (admin.ts), which never goes through this guard: it calls the
 * two GlobalReadOrDelegatedSubset routes (global/sessions, global/stats/sessions) whose handlers the backend
 * bounds to the caller's managed set server-side — the same bounded aggregate the delegated web dashboard uses.
 */
export function enforceDelegatedTenant(tenantId?: string): string | undefined {
  if (!isDelegated()) return tenantId;
  const allowed = getDelegatedTenantIds()!; // non-empty when isDelegated()
  // The caller's own home tenant is an ADDITIONAL valid target: a delegated admin who is also a member of
  // their home tenant reads it via the member path (see pickGlobalOrTenantPath). It is deliberately NOT in
  // the managed set (that is other tenants they administer). Accepting it here is safe even for a delegated
  // caller who is NOT a member — the backend's MemberRead denies them on the tenant path, so no leak.
  const home = getHomeTenantId();
  const t = (tenantId ?? '').toLowerCase();
  if (!t) {
    throw new Error(
      'tenantId is required: as a delegated (MSP) user you must name the tenant to query. ' +
      `Managed tenants: ${allowed.join(', ')}` +
      (home ? `; or your own home tenant: ${home}.` : '.') +
      ' Call get_tenants(view="list") to see them with display names, or get_metrics(metric="fleet") for a bounded aggregate across all of them.',
    );
  }
  if (!allowed.includes(t) && t !== home) {
    throw new Error(
      `Not authorized for tenant ${tenantId}. Your managed tenants: ${allowed.join(', ')}` +
      (home ? ` (or your own home tenant ${home}).` : '.'),
    );
  }
  return t;
}

/**
 * A query parameter of a server-emitted nextLink (`/api/...?...`), else undefined: what the first
 * page decided (a filter, the window) and a follow-up call sent with the nextLink alone reuses.
 */
export function nextLinkParam(continuation: string | undefined, name: string): string | undefined {
  if (!continuation?.startsWith('/api/')) return undefined;
  const qIndex = continuation.indexOf('?');
  if (qIndex === -1) return undefined;
  return new URLSearchParams(continuation.slice(qIndex + 1)).get(name) ?? undefined;
}

/**
 * Pagination-aware variant of enforceDelegatedTenant for tools that accept a `continuation`.
 *
 * A delegated follow-up page is issued — exactly as the tool descriptions instruct — with ONLY a
 * `continuation`: a full backend nextLink that followNextLink sends VERBATIM, already carrying
 * `?tenantId=<managed>`. Validating the (now-omitted) explicit `tenantId` arg alone would wrongly reject
 * that documented page-2 call with "tenantId is required". So derive the effective tenant from the
 * nextLink's embedded tenantId when present (it is what actually gets sent), else the explicit arg, and
 * validate THAT against the managed set — which also blocks a hand-crafted continuation pointing at an
 * unmanaged tenant (defense in depth on top of the backend bound). No-op for non-delegated callers.
 */
export function enforceDelegatedTenantForPage(tenantId?: string, continuation?: string): string | undefined {
  if (!isDelegated()) return tenantId;
  const linkTenant = nextLinkParam(continuation, 'tenantId');
  // A follow-up page whose continuation is a full backend nextLink to a TENANT-scoped (non-global) path
  // with NO embedded tenantId is inherently JWT-bound — it can only ever serve the caller's own home
  // tenant (page 1 already routed there via pickGlobalOrTenantPath). Resolve it TO the home tenant so the
  // follow-up page re-selects the same tenant path (matching page 1) without a managed-tenant check. A
  // hand-crafted continuation that DOES embed a tenantId still flows through enforceDelegatedTenant below,
  // so the defense-in-depth validation is preserved.
  if (continuation?.startsWith('/api/') && !continuation.startsWith('/api/global/') && !linkTenant) {
    return getHomeTenantId() ?? tenantId;
  }
  return enforceDelegatedTenant(linkTenant ?? tenantId);
}

/**
 * Per-tool-call context. Carries the MCP tool name and the call's correlation id through the
 * async context so apiFetch can send them as X-MCP-Tool-Name / X-Correlation-ID: every backend
 * request a tool call makes (pagination scans included) shares the call's id, which is also
 * what the MCP_TOOL_LOGGING `tool_call` line records — the row-level join between the MCP log
 * and the backend's App Insights requests.
 */
export interface ToolCallContext {
  toolName: string;
  correlationId: string;
  /** Automatic 429/503 retries apiFetch performed during this tool call (counted here, logged on the tool_call line). */
  retries: number;
  /**
   * How the call's arguments are rendered wherever they are echoed — the `tool_call` log line AND the
   * "Parameters used" block of an error result (which the log quotes). One declaration at the
   * withToolTelemetry call site covers both sinks; without it a clear-text config value masked in
   * the args summary would still reach the log through the error text.
   */
  argPolicy?: ArgPolicy;
  /** The running operation, so an overflow or timeout advice names only arguments it takes. */
  operation?: OperationCall;
  /** What the detection-improvement opt-out did to this call's reads, from the backend's response headers. */
  optOut?: OptOutSignal;
}

/**
 * The backend states on a platform-role read how many opted-out tenants it left out, or that the read
 * names an opted-out tenant (support use only). Folded over every read of one tool call.
 */
export interface OptOutSignal {
  hiddenTenants: number;
  supportOnly: boolean;
}

/** One call of an operation tool: the arguments the operation declares and the ones this call passed. */
export interface OperationCall {
  declared: ReadonlySet<string>;
  args: Readonly<Record<string, unknown>>;
  /** The operation changes nothing (readOnlyHint). */
  readOnly: boolean;
}

/**
 * How one argument is rendered wherever a call's arguments are echoed (the `tool_call` log line
 * and the "Parameters used" block of an error result, which the log quotes):
 *  - 'plain': a technical value (id, enum, bound, date, flag, version, projection, rule
 *    definition), verbatim and size-capped.
 *  - 'text': free text that steers the tool (search text, KQL, OData filter, pattern): verbatim
 *    and size-capped, with e-mail addresses and user SIDs replaced. The wording stays because
 *    the zero-hit and failed-query analysis reads it.
 *  - 'shape': names a person, a device or a place below region level, or is content someone wrote
 *    (note, comment, reason, log lines) or a secret: only its shape — a string's length, an
 *    array's count, an object's property names.
 *  - 'link': a continuation: a nextLink's path and parameter names, an opaque token as its length.
 *    A nextLink repeats the first page's arguments, the shape-only ones included.
 *  - 'drop': not rendered at all.
 */
export type ArgClass = 'plain' | 'text' | 'shape' | 'link' | 'drop';

/** The class of every argument an operation takes (operation-tool.ts refuses a gap). */
export type ArgPolicy = Readonly<Record<string, ArgClass>>;

const toolCallStore = new AsyncLocalStorage<ToolCallContext>();

export function createToolCallContext(toolName: string, correlationId: string, argPolicy?: ArgPolicy, operation?: OperationCall): ToolCallContext {
  return { toolName, correlationId, retries: 0, argPolicy, operation };
}

export function getCurrentArgPolicy(): ArgPolicy | undefined {
  return toolCallStore.getStore()?.argPolicy;
}

export function getCurrentOperation(): OperationCall | undefined {
  return toolCallStore.getStore()?.operation;
}

/** Run `fn` inside a tool-call context the caller keeps a reference to (withToolTelemetry reads `retries` afterwards). */
export function runWithToolCallContext<T>(context: ToolCallContext, fn: () => T | Promise<T>): T | Promise<T> {
  return toolCallStore.run(context, fn);
}

export function runWithToolCall<T>(toolName: string, correlationId: string, fn: () => T | Promise<T>): T | Promise<T> {
  return runWithToolCallContext(createToolCallContext(toolName, correlationId), fn);
}

export function getCurrentToolName(): string | undefined {
  return toolCallStore.getStore()?.toolName;
}

export function getCurrentCorrelationId(): string | undefined {
  return toolCallStore.getStore()?.correlationId;
}

export function getCurrentOptOut(): OptOutSignal | undefined {
  return toolCallStore.getStore()?.optOut;
}

/** Folds one answer's opt-out headers into the tool call (DetectionOptOutService sets them). */
function noteOptOut(call: ToolCallContext | undefined, res: Response): void {
  if (!call) return;
  const hidden = Number(headerOf(res, 'x-detection-optout-hidden-tenants'));
  const hiddenTenants = Number.isInteger(hidden) && hidden > 0 ? hidden : 0;
  const supportOnly = headerOf(res, 'x-detection-optout-support-only') === 'true';
  if (hiddenTenants === 0 && !supportOnly) return;
  call.optOut = {
    hiddenTenants: Math.max(call.optOut?.hiddenTenants ?? 0, hiddenTenants),
    supportOnly: (call.optOut?.supportOnly ?? false) || supportOnly,
  };
}

/**
 * The one way a request body is encoded (D-207): the generic names the generated request wire
 * type (src/generated/wire-types.generated.ts), so a renamed or retyped backend field fails tsc
 * here instead of surfacing as a 400 at runtime. A guard test refuses `body: JSON.stringify(`.
 */
export function jsonBody<TReq>(value: TReq): string {
  return JSON.stringify(value);
}

export interface ApiFetchOptions extends RequestInit {
  /**
   * Retry once on 429 (rate limit — never the MCP quota) or 503 when the server's Retry-After is at
   * most MAX_AUTO_RETRY_AFTER_SECONDS. Default: GET calls without a caller-supplied signal (a write
   * is not known to be idempotent; a caller's signal keeps counting across the wait).
   */
  retry?: boolean;
}

/** Sleeps `ms`, or rejects at once with the signal's reason when the caller cancels meanwhile. */
const delay = (ms: number, signal?: AbortSignal) => new Promise<void>((resolve, reject) => {
  if (signal?.aborted) {
    reject(signal.reason);
    return;
  }
  const onAbort = () => {
    clearTimeout(timer);
    reject(signal?.reason);
  };
  const timer = setTimeout(() => {
    signal?.removeEventListener('abort', onAbort);
    resolve();
  }, ms);
  signal?.addEventListener('abort', onAbort, { once: true });
});

/** The per-attempt signal: the call's own deadline plus, when the request has one, the caller's cancellation. */
function withCallerSignal(own: AbortSignal, caller: AbortSignal | undefined): AbortSignal {
  return caller ? AbortSignal.any([own, caller]) : own;
}

/** Seconds to wait before the one automatic retry, or null when this answer gets none. */
function autoRetryDelaySeconds(status: number, body: string, retryAfterHeader: string | null): number | null {
  if (status !== 429 && status !== 503) return null;
  let parsed: ParsedErrorBody | null = null;
  try {
    parsed = JSON.parse(body) as ParsedErrorBody;
  } catch {
    /* not JSON */
  }
  // The MCP quota window is hours or days; retrying it is pointless and the error text says so.
  if (parsed?.quotaExceeded === true) return null;
  const seconds = parseRetryAfter(retryAfterHeader) ?? bodyRetryAfter(parsed);
  return seconds !== null && seconds <= MAX_AUTO_RETRY_AFTER_SECONDS ? seconds : null;
}

function headerOf(res: Response, name: string): string | null {
  return res.headers?.get?.(name) ?? null;
}

/**
 * The one backend call: token, tool headers, timeout, the error envelope as ApiError, the body
 * parsed as T. Callers name the wire type (a guard test refuses an untyped call); an empty or
 * malformed 2xx body is an ApiError, never a silent `undefined`.
 */
async function apiFetch<T>(path: string, options: ApiFetchOptions = {}): Promise<T> {
  const token = getCurrentToken();
  if (!token) {
    throw new Error('No authentication token available. Ensure the request includes a valid Bearer token.');
  }

  const { retry, ...init } = options;
  const url = `${BASE_URL}${path}`;
  const headers: Record<string, string> = {
    'Content-Type': 'application/json',
    'Authorization': `Bearer ${token}`,
    'X-Client-Source': 'mcp',
    ...((init.headers as Record<string, string>) ?? {}),
  };

  const call = toolCallStore.getStore();
  if (call?.toolName) headers['X-MCP-Tool-Name'] = call.toolName;
  // The backend honours an inbound id matching ^[A-Za-z0-9_-]{1,128}$ (a UUID does) and echoes it.
  if (call?.correlationId) headers['X-Correlation-ID'] = call.correlationId;

  const method = (init.method ?? 'GET').toUpperCase();
  const mayRetry = retry ?? (method === 'GET' && !init.signal);

  // Every attempt runs under the call's own deadline (a retry gets a fresh one) AND the caller's
  // cancellation: when the client has closed the request, the backend work stops here instead of
  // running to its timeout — pagination scans and the retry wait included.
  const callerSignal = getCallerSignal();
  const attempt = () => fetch(url, {
    ...init,
    headers,
    signal: withCallerSignal(init.signal ?? AbortSignal.timeout(API_TIMEOUT_MS), callerSignal),
  });

  let res = await attempt();
  if (!res.ok) {
    const text = await res.text();
    const retryAfterHeader = headerOf(res, 'retry-after');
    const wait = mayRetry ? autoRetryDelaySeconds(res.status, text, retryAfterHeader) : null;
    if (wait === null) {
      throw new ApiError(res.status, text, headerOf(res, 'x-correlation-id'), retryAfterHeader);
    }
    if (call) call.retries += 1;
    await delay(wait * 1000, callerSignal);
    res = await attempt();
    if (!res.ok) {
      throw new ApiError(res.status, await res.text(), headerOf(res, 'x-correlation-id'), headerOf(res, 'retry-after'));
    }
  }

  noteOptOut(call, res);
  const body = await res.text();
  if (body.length === 0) throw new ApiError(res.status, 'Empty response body', headerOf(res, 'x-correlation-id'));
  try {
    return JSON.parse(body) as T;
  } catch {
    throw new ApiError(res.status, 'Malformed response body', headerOf(res, 'x-correlation-id'));
  }
}

function buildQuery(params: Record<string, string | number | boolean | undefined | null>): string {
  const p = new URLSearchParams();
  // append, not set: object keys are unique, and set() searches the whole list on every call —
  // quadratic for a caller-sized key set such as find_sessions(by="filters")' deviceProperties.
  for (const [k, v] of Object.entries(params)) {
    if (v != null && v !== '') p.append(k, String(v));
  }
  const s = p.toString();
  return s ? `?${s}` : '';
}

/**
 * If `continuationOrNextLink` is a full server-emitted nextLink (path starts with
 * `/api/`), returns it verbatim — every query param the backend chose to echo
 * (continuation, tenantId, days, filterTenantId, …) is preserved unchanged.
 * Otherwise rebuilds the URL from `basePath` + `extraParams` + opaque
 * `continuation` token, the legacy form.
 *
 * Why: paginated endpoints sometimes need to round-trip more than just the
 * opaque continuation across pages — e.g. GA cross-tenant `/api/sessions/{id}/events`
 * binds the resolved tenantId into the token's fingerprint, so page 2 must
 * re-send `?tenantId=` to validate. Tools that strip everything except
 * `continuation` would silently fail token validation on follow-up calls.
 *
 * Security: the path of the supplied nextLink must equal the tool's
 * <paramref name="basePath"/>. Without this, a caller could pass any
 * `/api/...` value via the `continuation` argument and bend the request
 * to a different backend endpoint — bypassing the tool's declared READ_ONLY
 * + closed-world contract. Backend RBAC still gates cross-tenant access, but
 * cross-tool path substitution is a defense-in-depth gap. Continuation-
 * tokens are HMAC-bound to their endpoint scope; this guard prevents callers
 * from bypassing them entirely by issuing a fresh, token-less request to a
 * different path.
 */
function followNextLink(
  basePath: string,
  extraParams: Record<string, string | number | boolean | undefined | null>,
  continuationOrNextLink?: string,
  overrides?: QueryOverrides,
): string {
  if (continuationOrNextLink && continuationOrNextLink.startsWith('/api/')) {
    const queryStart = continuationOrNextLink.indexOf('?');
    const pathOnly = queryStart === -1
      ? continuationOrNextLink
      : continuationOrNextLink.slice(0, queryStart);
    if (pathOnly !== basePath) {
      throw new Error(
        `Continuation nextLink path "${pathOnly}" does not match the tool's expected base path "${basePath}". ` +
        'Pass the full nextLink string from the SAME tool\'s prior response, not a synthesized or third-party path.',
      );
    }
    return withQueryOverrides(continuationOrNextLink, overrides);
  }
  return `${basePath}${buildQuery({ ...extraParams, continuation: continuationOrNextLink })}`;
}

/**
 * The argument a server nextLink carries in its path (`/api/sessions/{sessionId}/events`), so a
 * follow-up call may send the nextLink alone, the way the server instructions describe paging.
 * Undefined for an opaque token, a link of another path or a segment that is not one path step.
 */
export function nextLinkPathArg(continuation: string | undefined, prefix: string, suffix = ''): string | undefined {
  if (!continuation?.startsWith(prefix)) return undefined;
  const queryStart = continuation.indexOf('?');
  const path = queryStart === -1 ? continuation : continuation.slice(0, queryStart);
  if (!path.endsWith(suffix)) return undefined;
  const segment = path.slice(prefix.length, path.length - suffix.length);
  if (segment.length === 0 || segment.includes('/')) return undefined;
  try {
    return decodeURIComponent(segment);
  } catch {
    return undefined;
  }
}

/** Query params a caller may set on top of a server-emitted nextLink (null/undefined = leave as is). */
export type QueryOverrides = Record<string, string | number | undefined | null>;

/**
 * Sets the given query params on a server-emitted nextLink and leaves everything else —
 * the opaque continuation token, the echoed filters — as the backend emitted it.
 *
 * Why: a nextLink freezes the page-1 `pageSize`, and followNextLink sends it verbatim, so an
 * explicit smaller pageSize on a follow-up call used to be silently ignored — the "narrow the
 * query" advice after a timeout could not work. `pageSize` is not part of the continuation
 * fingerprint (the Azure cursor is a row position), so changing it between pages is safe.
 */
export function withQueryOverrides(nextLink: string, overrides?: QueryOverrides): string {
  if (!overrides) return nextLink;
  const entries = Object.entries(overrides).filter(([, v]) => v != null && v !== '');
  if (entries.length === 0) return nextLink;
  const q = nextLink.indexOf('?');
  const path = q === -1 ? nextLink : nextLink.slice(0, q);
  const params = new URLSearchParams(q === -1 ? '' : nextLink.slice(q + 1));
  for (const [k, v] of entries) params.set(k, String(v));
  return `${path}?${params.toString()}`;
}

/**
 * First-page default for every paginated tool. 50, not the backend's 200: a tool page is read
 * by a language model, and 200 rows of ~1.5 KB session summaries is ~300k characters (roughly
 * 75k tokens) on every call that never asked for bulk. Sweeps that want bulk pass pageSize
 * explicitly (up to 1000) and follow nextLink.
 */
export const DEFAULT_FIRST_PAGE_SIZE = 50;

/**
 * The page size a paginated call will actually run with: the explicit argument, else the
 * value embedded in a server-emitted nextLink, else the tools' first-page default.
 */
export function effectivePageSize(pageSize: number | undefined, continuation: string | undefined, fallback = DEFAULT_FIRST_PAGE_SIZE): number {
  if (pageSize != null) return pageSize;
  const linked = Number(nextLinkParam(continuation, 'pageSize'));
  return Number.isInteger(linked) && linked > 0 ? linked : fallback;
}

/**
 * The pageSize a paginated tool sends: the explicit argument when given; otherwise the tool's
 * first-page default — but ONLY on a first-page call. On a follow-up with a server nextLink an
 * omitted pageSize must stay omitted so the size the nextLink carries survives (a schema
 * `.default()` would silently force every follow-up page back to the default).
 */
export function pageSizeForCall(pageSize: number | undefined, continuation: string | undefined, firstPageDefault: number): number | undefined {
  if (pageSize != null) return pageSize;
  if (continuation && continuation.startsWith('/api/')) return undefined;
  return firstPageDefault;
}

/**
 * True for the rejection `fetch` produces under `AbortSignal.timeout()` (a DOMException whose
 * NAME is 'TimeoutError' while the message only says "aborted due to timeout"), plus the
 * other abort/timeout shapes seen in the wild.
 */
export function isTimeoutError(error: unknown): boolean {
  const name = error instanceof Error ? error.name : '';
  const message = error instanceof Error ? error.message : String(error);
  return (
    name === 'TimeoutError' || name === 'AbortError' ||
    message.includes('TimeoutError') || message.includes('AbortError') ||
    message.includes('timed out') || message.includes('aborted due to timeout')
  );
}

export { apiFetch, buildQuery, followNextLink };

// ── Auto-exhaust for in-memory-post-filtered endpoints ────────────────────

/** Bounds a single tool call's forward-scan so it can't run unbounded. */
export interface ScanBudget {
  /** Max backend pages to fetch in one call (including the first). */
  maxPages: number;
  /** Wall-clock ceiling across the whole scan, in milliseconds. */
  wallClockMs: number;
}

/**
 * Forward-scan budget of one tool call: a few backend pages, whatever the page size. A list
 * endpoint that filters fills each page within its own budget per call (rows and seconds), so an
 * empty page with a nextLink means that budget ran out before the first match; three such calls
 * are what one tool call adds before it hands the nextLink back with `moreToScan`. It stays far
 * inside the backend's per-caller rate limit, which a budget that grew as the page shrank (up to
 * 40 backend calls for one tool call) did not.
 */
export const DEFAULT_SCAN_BUDGET: ScanBudget = { maxPages: 3, wallClockMs: 15_000 };

/** Page fetcher seam — production hits the backend; tests inject a fake. */
export type PageFetcher = (path: string) => Promise<Record<string, unknown>>;

const defaultPageFetcher: PageFetcher = (path) => apiFetch<Record<string, unknown>>(path);

/** Item-array keys that backend list envelopes use, in detection priority order. */
const ITEM_ARRAY_KEYS = ['events', 'sessions', 'items', 'results', 'annotations'] as const;

/** Find the first array-valued envelope field — the page's item list. */
export function extractItems(page: Record<string, unknown>): unknown[] | undefined {
  for (const key of ITEM_ARRAY_KEYS) {
    const v = page[key];
    if (Array.isArray(v)) return v;
  }
  return undefined;
}

/**
 * Auto-exhausts an in-memory-post-filtered list endpoint forward until it finds
 * matches, drains, or hits a bounded budget — then returns an honest envelope.
 *
 * Why: a filtering list endpoint can answer a page with `count: 0` that still
 * carries a `nextLink`: the backend fills a page within a budget per call and
 * hands back an empty page (`partial`) when the budget runs out before the first
 * match, and the raw event walk reads a fixed number of index rows per page. A
 * caller that stops at the empty first page wrongly concludes "no results". This
 * helper scans forward while the page is empty, so the model never sees a
 * misleading empty-but-continuable page.
 *
 * Resulting states are all distinguishable:
 *   - First non-empty page → returned verbatim (its `nextLink` still means "more
 *     pages exist"); no `moreToScan`.
 *   - Empty + no `nextLink` → genuinely drained: `count: 0`, no `nextLink`.
 *   - Empty + budget exhausted while a `nextLink` remains → `count: 0`, `nextLink`
 *     kept, `moreToScan: true` + a `recallNote` so the caller resumes or concludes
 *     "truly empty".
 *
 * `scannedPages` is added when the call read more than one backend page (a page
 * read alone says nothing a reader could use). Pages map 1:1 to backend page
 * boundaries, so continuation tokens stay exact — no row is split, duplicated, or
 * skipped. An envelope without a recognised item array is passed through
 * unchanged, so non-list responses are never mangled.
 */
export async function scanUntilMatch(
  firstPath: string,
  basePath: string,
  budget: ScanBudget = DEFAULT_SCAN_BUDGET,
  fetchPage: PageFetcher = defaultPageFetcher,
  now: () => number = Date.now,
): Promise<Record<string, unknown>> {
  const deadline = now() + budget.wallClockMs;
  let path = firstPath;
  let scannedPages = 0;

  for (;;) {
    const page = await fetchPage(path);
    scannedPages++;

    const items = extractItems(page);
    const nextLink = typeof page.nextLink === 'string' ? page.nextLink : undefined;
    const marks = scannedPages > 1 ? { scannedPages } : {};

    // Matches found, or the response isn't a recognised list shape → return as-is.
    if (!items || items.length > 0) {
      return { ...page, ...marks };
    }

    // Empty page with no continuation → genuinely drained (truly empty).
    if (!nextLink) {
      return { ...page, ...marks };
    }

    // Empty but more pages remain — keep scanning unless the budget is spent.
    if (scannedPages >= budget.maxPages || now() > deadline) {
      return {
        ...page,
        scannedPages,
        moreToScan: true,
        recallNote:
          `Scanned ${scannedPages} page(s) without a match but more rows remain unscanned. ` +
          'Pass nextLink as "continuation" to keep scanning, or this filter may genuinely have ' +
          'no matches (widen the filter or confirm the value exists).',
      };
    }

    path = followNextLink(basePath, {}, nextLink);
  }
}

// ── Timeout fallback for budgeted scans ─────────────────────────────────

/** What a scan adds to the page it returns: an operation that reshapes the page carries these on. */
export interface ScanMarks {
  scannedPages?: number;
  moreToScan?: boolean;
  recallNote?: string;
  retriedWithPageSize?: number;
  retryNote?: string;
}

/** Smallest pageSize the timeout fallback will retry with. */
export const MIN_FALLBACK_PAGE_SIZE = 25;

/**
 * Runs a scan and, if the backend still does not answer within the client timeout, retries
 * ONCE with a halved pageSize on the SAME path (first page or continuation alike).
 *
 * Why: the backend now ends a page on its own scan budget, so a timeout means one unit of
 * work overshot — a smaller page ends sooner. `pageSize` is not part of the continuation
 * fingerprint, so the cursor stays valid. Before this, the second attempt was byte-identical
 * to the first and failed identically: two expensive failures and no data.
 *
 * The retry is marked on the envelope (`retriedWithPageSize` + `retryNote`) so the caller
 * knows why the page is smaller than requested; its `nextLink` continues at the reduced
 * size until the caller passes an explicit pageSize again.
 */
export async function scanWithTimeoutFallback<T extends object = Record<string, unknown>>(
  firstPath: string,
  basePath: string,
  pageSize: number,
  scan: (path: string) => Promise<Record<string, unknown>> = (p) => scanUntilMatch(p, basePath),
): Promise<T & ScanMarks> {
  try {
    return await scan(firstPath) as T & ScanMarks;
  } catch (error: unknown) {
    // A caller-cancelled fetch surfaces as the same abort shape as a timeout; never re-fetch for
    // a client that has already gone away.
    if (!isTimeoutError(error) || pageSize <= MIN_FALLBACK_PAGE_SIZE || getCallerSignal()?.aborted) throw error;
    const reduced = Math.max(MIN_FALLBACK_PAGE_SIZE, Math.floor(pageSize / 2));
    const page = await scan(withQueryOverrides(firstPath, { pageSize: reduced }));
    return {
      ...page,
      retriedWithPageSize: reduced,
      retryNote:
        `The first attempt (pageSize=${pageSize}) timed out; this page was fetched with pageSize=${reduced} ` +
        'on the same cursor. Follow nextLink as usual — pass an explicit pageSize to change it again.',
    } as T & ScanMarks;
  }
}
