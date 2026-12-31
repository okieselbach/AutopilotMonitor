/**
 * OAuth 2.0 proxy for the remote MCP server.
 *
 * Instead of requiring localhost redirect URIs, the MCP server acts as an
 * OAuth authorization server proxy to Entra ID. Claude Code talks to our
 * endpoints, which redirect to/from Entra ID.
 *
 * Flow:
 *   1. Claude Code → POST /mcp → 401 (with WWW-Authenticate header)
 *   2. Claude Code → GET /.well-known/oauth-protected-resource → discovers auth server (RFC 9728)
 *   3. Claude Code → GET /.well-known/oauth-authorization-server → discovers endpoints (RFC 8414)
 *   4. Client identity — one of (MCP spec 2026-07-28 priority):
 *        a. Client ID Metadata Document: client_id IS an https URL; we fetch and
 *           validate the document on demand (cimd.ts) — no registration call
 *        b. POST /oauth/register → dynamic client registration (RFC 7591, deprecated
 *           in the 2026-07-28 revision, kept as the fallback for older clients)
 *   5. Claude Code → GET /oauth/authorize → this server's confirmation page in the browser;
 *      Continue → POST /oauth/authorize/confirm → 303 to Entra ID /authorize
 *   6. User authenticates at Entra ID
 *   7. Entra ID → GET /oauth/callback → 302 back to Claude Code with code
 *   8. Claude Code → POST /oauth/token → proxied to Entra ID /token
 *   9. Claude Code → POST /mcp (with Bearer token) → MCP session established
 */
import { Router } from 'express';
import crypto from 'node:crypto';
import { oauthRateLimit, oauthTokenRateLimit } from './access-guard.js';
import { extractTokenClaims } from './auth.js';
import { AI_CLIENT_DOCS_URL, AI_CLIENT_REQUEST_URL, API_BASE_URL, ENTRA_LOGIN_BASE_URL, getPublicBaseUrl } from './config.js';
import type { McpClientRegistrationLookupResponse } from './generated/wire-types.generated.js';
import { ClientMetadataError, isClientIdMetadataUrl, resolveClientMetadata } from './cimd.js';
import { CONFIRM_PATH, CONFIRMATION_PAGE_HEADERS, renderConfirmationPage } from './confirmation-page.js';
import { MAX_CLIENT_NAME_LENGTH, MAX_REDIRECT_URIS_PER_CLIENT, MAX_REDIRECT_URI_LENGTH } from './oauth-limits.js';
import {
  isSealedAuthorizationCode,
  isSealedRefreshToken,
  openAuthorizationCode,
  openRefreshToken,
  sealAuthorizationCode,
  sealRefreshToken,
} from './refresh-envelope.js';

export { MAX_CLIENT_NAME_LENGTH, MAX_REDIRECT_URIS_PER_CLIENT, MAX_REDIRECT_URI_LENGTH };

const CLIENT_ID: string = (() => {
  const v = process.env.AUTOPILOT_ENTRA_CLIENT_ID;
  if (!v) {
    throw new Error(
      'AUTOPILOT_ENTRA_CLIENT_ID environment variable is required. ' +
      'Set it to the Entra ID app registration client_id.',
    );
  }
  return v;
})();
const CLIENT_SECRET = process.env.AUTOPILOT_ENTRA_CLIENT_SECRET ?? '';
// Intentionally optional: a public-client app registration (PKCE only) needs no
// secret. But if the Entra app is configured as a confidential client, a missing
// secret fails EVERY token exchange (AADSTS7000218) — surface that at boot
// instead of leaving it to be discovered one failed login at a time.
if (!CLIENT_SECRET && process.env.NODE_ENV === 'production') {
  console.error(
    '[oauth] AUTOPILOT_ENTRA_CLIENT_SECRET is not set — token exchange runs as a ' +
    'PUBLIC client (PKCE only). Correct only if the Entra app registration allows ' +
    'public client flows; a confidential-client registration will reject every ' +
    'token exchange with AADSTS7000218.',
  );
}

/**
 * Validates the Entra authority URL at boot. The authority receives the client
 * secret and every authorization code, so a plain-http or unparseable value is
 * a misconfiguration we refuse to run with (fail-fast, matching the
 * AUTOPILOT_API_URL / MCP_PUBLIC_URL guards in config.ts). Deliberately NOT
 * pinned to login.microsoftonline.com — sovereign clouds (.us, .cn) are
 * legitimate authorities. Trailing slashes are stripped so the
 * `${AUTHORITY}/oauth2/v2.0/...` joins below cannot produce double slashes.
 */
export function validateAuthority(raw: string): string {
  let parsed: URL;
  try {
    parsed = new URL(raw);
  } catch {
    throw new Error(`AUTOPILOT_ENTRA_AUTHORITY is not a valid URL: ${sanitizeForLog(raw)}`);
  }
  if (parsed.protocol !== 'https:') {
    throw new Error(
      `AUTOPILOT_ENTRA_AUTHORITY must be an https:// URL (got ${sanitizeForLog(raw)}) — ` +
      'the authority receives the client secret and all authorization codes.',
    );
  }
  return raw.replace(/\/+$/, '');
}

const AUTHORITY = validateAuthority(
  process.env.AUTOPILOT_ENTRA_AUTHORITY ?? `${ENTRA_LOGIN_BASE_URL}/organizations`,
);
const SCOPES = `api://${CLIENT_ID}/access_as_user openid profile offline_access`;

/**
 * Outbound budget for the Entra token exchange. Undici's defaults allow ~300 s
 * of headers/body time — a hung Entra endpoint would pin sockets and Express
 * handlers for 5 minutes each. 15 s is generous for a token endpoint (normally
 * well under 1 s) while keeping a stall bounded. Same pattern as client.ts
 * (API_TIMEOUT_MS) and access-guard.ts.
 */
const ENTRA_TOKEN_TIMEOUT_MS = 15_000;

// Dynamic client registration (RFC 7591) is STATELESS: instead of a
// server-side Map, the issued client_id is itself an HMAC-signed token that
// encodes the client's registered redirect_uris (see signClientId below).
//
// Why: the Container App is stateless with scale-to-zero and may run multiple
// replicas. An in-memory registry was wiped on every cold start and never
// shared across replicas, so a client_id minted by /oauth/register read as
// "unknown" at /oauth/authorize once the container slept or a sibling replica
// served the request — surfacing as "invalid_client". A self-describing signed
// client_id needs no shared storage: any replica holding the same signing key
// can verify it and recover the registered redirect_uris. This also removes
// the unbounded-memory concern that the old hard size cap guarded against.

// ---- State signing (HMAC) -------------------------------------------------
//
// /oauth/authorize stores its proxy state in the OAuth `state` parameter that
// transits the user-agent. Without integrity protection a tampered state can
// inject a chosen redirectUri / clientId pair into /oauth/callback. The
// downstream redirect_uri allowlist + per-client registry already block
// hostile destinations, but signing the state is a cheap belt-and-suspenders
// that also catches replay (via iat/exp) and detects accidental client bugs.
//
// ACCEPTED RESIDUAL RISK — no one-time-use guarantee: within the 10-minute
// window the same signed state verifies more than once. True single-use would
// need a shared nonce store (Redis/Table), reintroducing exactly the shared
// state this design removed for scale-to-zero multi-replica operation. The
// impact is bounded independently: /oauth/callback requires an authorization
// code, Entra codes are single-use and bound to the original flow's PKCE
// challenge, the redirectUri is re-validated against allowlist + client
// binding on every callback, and the client validates its own originalState
// exactly once. Decision reviewed 2026-08-15.
//
// HMAC key: OAuthStateSigningKey from the environment so every replica AND every
// cold start agree on the signature. The signed client_id (below) is derived from
// this key and is meant to outlive the process — with a per-boot random key a
// scale-to-zero restart would invalidate every minted client_id (invalid_client)
// and every in-flight state. So production refuses to boot without the key; the
// per-instance random fallback exists for local development and tests only.
// Format and naming match the backend's PaginationTokenSigningKey: PascalCase env
// var, base64-encoded random bytes, ≥32 bytes after decode. Generate on PowerShell:
//   [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
export function loadSigningKey(raw: string | undefined, nodeEnv: string | undefined): Buffer {
  if (!raw) {
    if (nodeEnv === 'production') {
      throw new Error(
        'OAuthStateSigningKey is not set. Production requires it: signed client_ids and OAuth state must ' +
        'survive restarts and replicas. Generate one with PowerShell: ' +
        '[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))',
      );
    }
    return crypto.randomBytes(32);
  }
  // Buffer.from(s, 'base64') silently drops invalid chars — the only useful
  // signal is the resulting byte length. Anything below 32 bytes is either a
  // malformed input or a too-weak key; either way we want to fail loud at
  // boot rather than ship a degraded-security configuration.
  const decoded = Buffer.from(raw, 'base64');
  if (decoded.length < 32) {
    throw new Error(
      `OAuthStateSigningKey must be a base64-encoded value yielding ≥32 bytes after decode (got ${decoded.length}). ` +
      'Generate one with PowerShell: ' +
      '[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)) ' +
      "or Node: node -e \"console.log(require('crypto').randomBytes(32).toString('base64'))\"",
    );
  }
  return decoded;
}

const OAUTH_STATE_SIGNING_KEY: Buffer = loadSigningKey(process.env.OAuthStateSigningKey, process.env.NODE_ENV);
const STATE_MAX_AGE_SECONDS = 600;

/**
 * `base64url(json).hmac`: the shape of every signed value this proxy hands out and takes back — the
 * proxy state, the client id of a dynamic registration, the value a confirmation page posts. Each is
 * signed with a key of its own, so none is taken for another.
 */
function signPayload(key: Buffer, payload: object): string {
  const body = Buffer.from(JSON.stringify(payload), 'utf-8').toString('base64url');
  const sig = crypto.createHmac('sha256', key).update(body).digest('base64url');
  return `${body}.${sig}`;
}

/** The payload of a value signed with `key`, or null: another shape, another signature, no JSON object. */
function openSigned(key: Buffer, value: string): Record<string, unknown> | null {
  const parts = value.split('.');
  if (parts.length !== 2) return null;
  const [body, sig] = parts;

  const expected = crypto.createHmac('sha256', key).update(body).digest('base64url');
  // Constant-time compare; lengths must match before timingSafeEqual.
  const sigBuf = Buffer.from(sig, 'utf-8');
  const expBuf = Buffer.from(expected, 'utf-8');
  if (sigBuf.length !== expBuf.length) return null;
  if (!crypto.timingSafeEqual(sigBuf, expBuf)) return null;

  try {
    const parsed: unknown = JSON.parse(Buffer.from(body, 'base64url').toString('utf-8'));
    return typeof parsed === 'object' && parsed !== null ? (parsed as Record<string, unknown>) : null;
  } catch {
    return null;
  }
}

interface ProxyStatePayload {
  originalState?: string;
  redirectUri: string;
  clientId: string;
  /**
   * The hash of the cookie the callback must find. Only the confirmation step sets it, so a state
   * without it is one no user confirmed, and the callback refuses it (see newBrowserBinding).
   */
  browser?: string;
  /**
   * What the sign-in named as `resource`, as /oauth/authorize checked it. The callback forwards a code
   * only for `own`, or for a tenant registration (see checkResource); a state without it is refused.
   */
  resource?: 'own' | 'absent';
  iat: number; // unix seconds
}

export function signState(payload: Omit<ProxyStatePayload, 'iat'>): string {
  return signPayload(OAUTH_STATE_SIGNING_KEY, { ...payload, iat: Math.floor(Date.now() / 1000) });
}

export function verifyState(state: string, nowSeconds: number = Math.floor(Date.now() / 1000)): ProxyStatePayload | null {
  const parsed = openSigned(OAUTH_STATE_SIGNING_KEY, state) as Partial<ProxyStatePayload> | null;
  if (!parsed) return null;
  if (typeof parsed.iat !== 'number' || nowSeconds - parsed.iat > STATE_MAX_AGE_SECONDS) return null;
  // Every sign-in names its client: /oauth/authorize requires one, and the callback checks the address against it.
  if (typeof parsed.redirectUri !== 'string' || typeof parsed.clientId !== 'string') return null;

  return parsed as ProxyStatePayload;
}

/**
 * Makes a caller-controlled value safe for single-line text logs: strips
 * control characters (CR/LF would let a hostile client_name or redirect_uri
 * forge additional log lines) and caps the length. Everything user-supplied
 * that reaches console.error in this module must pass through here.
 */
export function sanitizeForLog(value: unknown, maxLength = 200): string {
  // Never String() an object: one whose toString is not callable throws, and a log call must not
  // turn a refusal into a server error.
  const s = typeof value === 'string'
    ? value
    : value === null || value === undefined
      ? ''
      : typeof value === 'number' || typeof value === 'boolean' || typeof value === 'bigint'
        ? String(value)
        : `[${typeof value}]`;
  // eslint-disable-next-line no-control-regex
  const cleaned = s.replace(/[\x00-\x1f\x7f]/g, '');
  return cleaned.length > maxLength ? `${cleaned.slice(0, maxLength)}...` : cleaned;
}

/** A host name or an address literal as `URL.hostname` spells it, and nothing else. */
const PLAIN_HOST = /^(?:[a-z0-9._-]{1,253}|\[[0-9a-f:.]{2,45}\])$/;

/**
 * Host and path of a URL for a log line or a refusal text; the query (state, codes) is never logged.
 * Both fields travel on: into the operator's health check, into a notification, into the text a
 * refused user reads. So the host is named only when it is plainly a host (a scheme this server does
 * not know leaves almost any character in it), and the path keeps to characters no reader treats
 * specially.
 */
function hostAndPath(uri: unknown): { host: string; path: string } {
  if (typeof uri === 'string') {
    try {
      const parsed = new URL(uri);
      const host = parsed.hostname.toLowerCase();
      if (PLAIN_HOST.test(host)) {
        return { host, path: sanitizeForLog(parsed.pathname.replace(/[^A-Za-z0-9/._~%-]/g, '_'), 200) };
      }
    } catch {
      // Not a URL: there is nothing to name.
    }
  }
  return { host: '', path: '' };
}

/**
 * One JSON line on stderr with `type` as its first key. The container log is read by line start
 * (`startswith`): by the operator's health check and, for the lines named in
 * tests/fixtures/mcp-log-lines, by the backend. Callers cap whatever a request brought.
 */
function logOAuthLine(type: string, fields: Record<string, string>): void {
  console.error(JSON.stringify({ type, ...fields }));
}

/** OAuth error codes (RFC 6749 §5.2, OIDC Core §3.1.2.6) a client acts on; anything else is relayed as invalid_request. */
const OAUTH_ERROR_CODES = new Set([
  'invalid_request', 'invalid_client', 'invalid_grant', 'unauthorized_client', 'unsupported_grant_type',
  'invalid_scope', 'access_denied', 'server_error', 'temporarily_unavailable',
  'interaction_required', 'login_required', 'consent_required',
]);
const TOKEN_ERROR_DESCRIPTION_CAP = 300;

/**
 * The token endpoint's error body as the proxy relays it. Entra's own body is a fingerprinting
 * surface for an unauthenticated caller — `trace_id`, `correlation_id`, `timestamp`, `error_uri`,
 * a `claims` challenge, and an `error_description` that repeats the trace ids in prose — so only
 * what a client acts on passes: the OAuth `error` code, the human message (cut before the
 * "Trace ID:" tail Entra appends, size-capped) and the numeric AADSTS `error_codes`. The server
 * log line keeps the correlation id for a Microsoft support case.
 */
export function sanitizeTokenErrorBody(data: unknown): Record<string, unknown> {
  const err = (typeof data === 'object' && data !== null ? data : {}) as Record<string, unknown>;
  const error = typeof err.error === 'string' && OAUTH_ERROR_CODES.has(err.error) ? err.error : 'invalid_request';
  const out: Record<string, unknown> = { error };
  if (typeof err.error_description === 'string' && err.error_description) {
    const description = err.error_description.split(/\s*Trace ID:/i)[0].trim();
    out.error_description = description.length > TOKEN_ERROR_DESCRIPTION_CAP
      ? `${description.slice(0, TOKEN_ERROR_DESCRIPTION_CAP)}...`
      : description;
  }
  if (Array.isArray(err.error_codes)) {
    out.error_codes = err.error_codes.filter((c): c is number => typeof c === 'number').slice(0, 10);
  }
  return out;
}

// ---- Client-id signing (HMAC) ---------------------------------------------
//
// The dynamic-registration client_id is a self-describing signed token rather
// than a lookup key into server-side storage. It carries the client's
// registered redirect_uris so /oauth/authorize and /oauth/callback can enforce
// the exact-match check without any shared registry — making the whole OAuth
// proxy stateless and multi-replica safe.
//
// The signing key is DERIVED from OAuthStateSigningKey via a labelled HMAC so
// it is domain-separated from the proxy-state key: a `state` token can never be
// replayed as a `client_id` (or vice versa) even though both use the same root
// secret. Deriving means one secret to manage; the `typ` discriminator inside
// each payload is a second, independent guard against cross-use.
const OAUTH_CLIENT_ID_KEY: Buffer = crypto
  .createHmac('sha256', OAUTH_STATE_SIGNING_KEY)
  .update('autopilot-mcp/oauth-client-id/v1')
  .digest();

// Key of the sealed refresh tokens handed to tenant-bound clients (refresh-envelope.ts): derived and
// domain-separated the same way, 32 bytes for A256GCM. Rotating the root secret ends every sealed token.
const OAUTH_REFRESH_ENVELOPE_KEY: Buffer = crypto
  .createHmac('sha256', OAUTH_STATE_SIGNING_KEY)
  .update('autopilot-mcp/oauth-refresh-envelope/v1')
  .digest();

// Key of the sealed authorization codes of tenant-bound sign-ins. Its own label: a sealed code does
// not open as a refresh token, nor the other way round.
const OAUTH_CODE_ENVELOPE_KEY: Buffer = crypto
  .createHmac('sha256', OAUTH_STATE_SIGNING_KEY)
  .update('autopilot-mcp/oauth-code-envelope/v1')
  .digest();

// Key of the value a confirmation page posts back (signConfirmation). Its own label again: that value
// is no proxy state, and a proxy state is none of it.
const OAUTH_CONFIRMATION_KEY: Buffer = crypto
  .createHmac('sha256', OAUTH_STATE_SIGNING_KEY)
  .update('autopilot-mcp/oauth-confirmation/v1')
  .digest();

interface ClientIdPayload {
  typ: 'client';
  redirectUris: string[];
  name: string;
  iat: number; // unix seconds — issued-at, for observability; not expired
}

/**
 * Mints a stateless client_id: `base64url(json).hmac`. Survives restarts and is
 * verifiable on any replica holding the same root secret. A public-client
 * client_id is not a credential (token_endpoint_auth_method=none) — it only
 * asserts which already-host-allowlisted redirect_uris were registered — so it
 * carries no expiry, matching RFC 7591's client_secret_expires_at=0 semantics.
 */
export function signClientId(redirectUris: string[], name: string): string {
  const payload: ClientIdPayload = {
    typ: 'client',
    redirectUris,
    name,
    iat: Math.floor(Date.now() / 1000),
  };
  return signPayload(OAUTH_CLIENT_ID_KEY, payload);
}

/** Verifies a signed client_id and returns its payload, or null if forged/malformed. */
export function verifyClientId(clientId: string | undefined | null): ClientIdPayload | null {
  if (!clientId) return null;
  const parsed = openSigned(OAUTH_CLIENT_ID_KEY, clientId) as Partial<ClientIdPayload> | null;
  if (!parsed || parsed.typ !== 'client' || !Array.isArray(parsed.redirectUris)) return null;
  return parsed as ClientIdPayload;
}

/** A vendor callback on the redirect list, and the rules a sign-in over it must meet. */
interface ListedRedirect {
  /** `host/path` of the vendor's documented OAuth callback. */
  pattern: string;
  /** The assistant as this server names it. A name a client sends about itself never stands in for it. */
  label: string;
  /**
   * A dynamic registration may carry this address only on its own. A desktop app that registers it
   * next to its loopback address is refused and signs in over loopback.
   */
  standalone?: boolean;
}

/**
 * Strict allowlist of redirect_uri templates. Defense-in-depth on top of the
 * per-client redirect_uri match: even if an attacker calls the unauthenticated
 * /oauth/register endpoint to register a client with a hostile redirect_uri,
 * the URI must still pass this filter.
 *
 * Loopback (localhost / 127.0.0.1 / [::1]) is always allowed for native CLI
 * flows (RFC 8252 §7.3). `localhost` is deliberately kept alongside the IP
 * literals — Claude Code and Gemini CLI both register `http://localhost:...`
 * callbacks, so an IP-literal-only rule would break real clients.
 *
 * Hosted-AI-client entries are configurable via the MCP_ALLOWED_REDIRECT_HOSTS
 * env var (comma-separated). When unset, the baseline below allows exactly the
 * documented callback URIs of widely-deployed AI vendors — full host+path, not
 * whole domains. Scoping to the vendor's dedicated OAuth callback path keeps an
 * open redirect elsewhere on the same domain (or a compromised sibling
 * subdomain) from being usable to exfiltrate authorization codes; PKCE does not
 * help in that scenario because the attacker runs the whole flow with their own
 * verifier.
 *
 * Entry syntax: `host` (any path — operator escape hatch), `host/path`
 * (exact path, trailing-slash tolerant), and `*.host` / `*.host/path` for
 * subdomain wildcards. The dot-anchored suffix check keeps `evilclaude.ai`
 * from slipping past `*.claude.ai`.
 *
 * What may stand on the list (D-466). A vendor's callback is shared by everything
 * that vendor hosts, so an entry is safe only when all of this holds:
 *   1. The code is redeemed at the token endpoint this server's own metadata
 *      names. Nobody on the vendor's side — the developer of an agent, the author
 *      of a connector — can enter another endpoint.
 *   2. The client names this server as `resource` (RFC 8707). /oauth/authorize
 *      refuses a sign-in without it over every entry (see checkResource), so a
 *      client that leaves it out cannot use its entry at all.
 *   3. Someone asked for the client.
 * A vendor that fails the first point connects through a tenant registration
 * instead (the `amc_` client ids below), which confines the sign-in to the
 * registering organization. Microsoft 365 Copilot is such a vendor: whoever
 * builds a Copilot agent enters the token endpoint, so its shared callback is
 * deliberately not listed.
 */
const DEFAULT_REDIRECT_LIST: readonly ListedRedirect[] = [
  // Anthropic — Claude web / Desktop / mobile connector callback (both the
  // claude.ai and claude.com front doors). Claude Code uses RFC 8252 loopback,
  // which the loopback rule below already covers.
  { pattern: 'claude.ai/api/mcp/auth_callback', label: 'Claude' },
  { pattern: 'claude.com/api/mcp/auth_callback', label: 'Claude' },
  // OpenAI — ChatGPT connector-platform callback.
  { pattern: 'chatgpt.com/connector_platform_oauth_redirect', label: 'ChatGPT' },
  // Microsoft / VS Code (GitHub Copilot, Continue, etc.) — Stable and Insiders
  // web redirect endpoints. The loopback URI VS Code also registers
  // (http://127.0.0.1:<port>) is accepted by the loopback rule below.
  { pattern: 'vscode.dev/redirect', label: 'Visual Studio Code' },
  { pattern: 'insiders.vscode.dev/redirect', label: 'Visual Studio Code' },
  // Cursor / Grok Build — the callback of its web app and its cloud agents. The
  // desktop app signs in over loopback. The vendor's bot callback is another
  // path and is not listed.
  { pattern: 'www.cursor.com/agents/mcp/oauth/callback', label: 'Cursor / Grok Build', standalone: true },
  // Google Gemini has no documented hosted-web MCP callback; Gemini CLI uses
  // loopback redirects, which are always allowed. No entry needed.
];

export interface AllowedRedirectEntry {
  host: string; // lowercase, no leading `*.`
  wildcard: boolean; // true → match any subdomain of host (dot-anchored)
  path: string | null; // null → any path; else exact pathname (case-sensitive, trailing-slash tolerant)
  /** Set on the built-in entries. An entry of the env override carries them only when it repeats a built-in address. */
  label?: string;
  standalone?: boolean;
}

/** One pattern of the list: `host`, `host/path`, `*.host` or `*.host/path`. Null when it names no host. */
function parseRedirectPattern(pattern: string): AllowedRedirectEntry | null {
  const wildcard = pattern.startsWith('*.');
  const rest = wildcard ? pattern.slice(2) : pattern;
  const slash = rest.indexOf('/');
  // Only the host is case-insensitive. The path is compared exactly, so it stays as written.
  const host = (slash >= 0 ? rest.slice(0, slash) : rest).toLowerCase();
  return host ? { host, wildcard, path: slash >= 0 ? rest.slice(slash) : null } : null;
}

const BUILT_IN_REDIRECTS: readonly AllowedRedirectEntry[] = DEFAULT_REDIRECT_LIST.flatMap(({ pattern, ...properties }) => {
  const entry = parseRedirectPattern(pattern);
  return entry ? [{ ...entry, ...properties }] : [];
});

export function parseAllowedHosts(envValue: string | undefined): { entries: AllowedRedirectEntry[] } {
  if (!envValue) return { entries: [...BUILT_IN_REDIRECTS] };
  // The override replaces the list. An entry that repeats a built-in address stays that entry, with
  // its name and its rules: listing the defaults again next to a new host must not strip them.
  const sameAddress = (a: AllowedRedirectEntry, b: AllowedRedirectEntry) =>
    a.host === b.host && a.wildcard === b.wildcard &&
    (a.path === null || b.path === null ? a.path === b.path : pathMatchesTemplate(a.path, b.path));
  const entries = envValue.split(',').flatMap((raw) => {
    const entry = parseRedirectPattern(raw.trim());
    return entry ? [BUILT_IN_REDIRECTS.find((builtIn) => sameAddress(builtIn, entry)) ?? entry] : [];
  });
  return { entries };
}

const ALLOWED_HOSTS = parseAllowedHosts(process.env.MCP_ALLOWED_REDIRECT_HOSTS);

if (process.env.MCP_ALLOWED_REDIRECT_HOSTS) {
  console.error(
    `[oauth] MCP_ALLOWED_REDIRECT_HOSTS set — using ${ALLOWED_HOSTS.entries.length} ` +
    'allowlist entrie(s) (loopback always allowed)',
  );
}

/** Exact pathname compare, tolerant of a single trailing slash on either side. */
function pathMatchesTemplate(templatePath: string, pathname: string): boolean {
  const norm = (p: string) => (p.length > 1 && p.endsWith('/') ? p.slice(0, -1) : p);
  return norm(templatePath) === norm(pathname);
}

/** RFC 8252 §7.3 loopback hosts, as `URL.hostname` spells them. */
function isLoopbackHost(host: string): boolean {
  return host === 'localhost' || host === '127.0.0.1' || host === '[::1]' || host === '::1';
}

/**
 * Why a redirect_uri is refused. `host` means the address is on no list — the reason that stands for
 * "an AI client this server does not know yet"; the others are a known address in a shape it never has.
 */
export type RedirectRefusalReason = 'invalid' | 'fragment' | 'scheme' | 'host' | 'query' | 'port';

export type RedirectMatch =
  | { ok: true; loopback: true }
  | { ok: true; loopback: false; entry: AllowedRedirectEntry }
  | { ok: false; reason: RedirectRefusalReason };

/**
 * Matches a redirect_uri against loopback and the redirect list. Takes the list as a parameter so
 * tests exercise the ENV-override path without reloading the module (ENV is captured at import time).
 */
export function matchRedirectUri(
  uri: unknown,
  allowed: { entries: AllowedRedirectEntry[] } = ALLOWED_HOSTS,
): RedirectMatch {
  if (typeof uri !== 'string' || uri === '') return { ok: false, reason: 'invalid' };
  // RFC 6749 §3.1.2 forbids a fragment, and a fragment can smuggle state past
  // server-side parsers. Tested on the raw string: URL parsing hides an empty
  // one (`…/cb#`), and the callback appends its parameters to this very string.
  // Applies to loopback URIs too.
  if (uri.includes('#')) return { ok: false, reason: 'fragment' };
  let parsed: URL;
  try {
    parsed = new URL(uri);
  } catch {
    return { ok: false, reason: 'invalid' };
  }
  // Userinfo has no legitimate place in a redirect_uri and is a classic
  // confusion primitive — `https://claude.ai@evil.tld/` reads as claude.ai to a
  // human. Applies to loopback URIs too.
  if (parsed.username !== '' || parsed.password !== '') return { ok: false, reason: 'invalid' };
  // Reject anything other than http/https. Blocks file:, javascript:, data:, etc.
  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') return { ok: false, reason: 'scheme' };

  const host = parsed.hostname.toLowerCase();

  // Loopback (any port, http or https, with or without a query) — RFC 8252 §7.3
  // native-app pattern. Cannot be disabled via env; CLI/desktop AI clients depend on it.
  if (isLoopbackHost(host)) return { ok: true, loopback: true };

  // Configured hosted AI clients must use HTTPS — no point allow-listing a
  // production AI vendor over plain HTTP, and refusing this blocks downgrade
  // tricks where an attacker gets the user to follow `http://claude.ai/...`.
  if (parsed.protocol !== 'https:') return { ok: false, reason: 'scheme' };

  // Host must match (exact, or dot-anchored subdomain for wildcards) AND the
  // pathname must match the entry's path template when one is set. `new URL()`
  // has already collapsed dot-segments, so `/cb/../evil` cannot masquerade as
  // a template path.
  for (const entry of allowed.entries) {
    const hostMatches = entry.wildcard
      ? host.endsWith(`.${entry.host}`)
      : host === entry.host;
    if (!hostMatches) continue;
    if (entry.path !== null && !pathMatchesTemplate(entry.path, parsed.pathname)) continue;
    // A vendor's callback takes its parameters from this server and listens on
    // the default port. An address that brings its own query — a bare `?`
    // included, hence the raw string — or names a port is not that callback.
    if (uri.includes('?')) return { ok: false, reason: 'query' };
    if (parsed.port !== '') return { ok: false, reason: 'port' };
    return { ok: true, loopback: false, entry };
  }
  return { ok: false, reason: 'host' };
}

/**
 * Canonical form of a redirect_uri for the per-client binding check. A naive
 * exact-string compare rejects two legitimate native-client behaviours:
 *
 *   1. Trailing-slash / serialization differences. A client registers
 *      `http://127.0.0.1:33418` but sends `http://127.0.0.1:33418/` at
 *      /authorize (URL parsing normalizes the empty path to "/"). Same endpoint.
 *      This is exactly what stalls VS Code / GitHub Copilot: it registers the
 *      loopback URI without a slash, then authorizes with the normalized form,
 *      so a string `includes()` returns false and the flow dies at /authorize.
 *   2. Ephemeral loopback ports. A native app binds a fresh loopback port per
 *      run, so the registered port rarely equals the port used later. RFC 8252
 *      §7.3 requires the AS to allow ANY port for loopback redirect URIs.
 *
 * So: parse + re-serialize (fixes #1), and drop the port for loopback hosts
 * (fixes #2). The host allowlist already permits any loopback port, so dropping
 * it here grants no reach beyond that existing gate. Returns null for an
 * unparseable URI so it can never accidentally compare-equal.
 */
function canonicalizeRedirectUri(uri: string): string | null {
  let u: URL;
  try {
    u = new URL(uri);
  } catch {
    return null;
  }
  // Userinfo is no part of the canonical form, so an address that carries it would compare equal
  // to the registered one and then be sent out with it. It never matches.
  if (u.username !== '' || u.password !== '') return null;
  const host = u.hostname.toLowerCase();
  const portPart = isLoopbackHost(host) || !u.port ? '' : `:${u.port}`;
  return `${u.protocol}//${host}${portPart}${u.pathname}${u.search}`;
}

/**
 * True when `requested` matches one of the client's `registered` redirect_uris
 * under canonicalization (trailing-slash tolerant, loopback-port agnostic). A
 * requested address with a fragment or with userinfo never matches:
 * canonicalization drops both, the address sent to the browser would not — and
 * this is the only redirect check a tenant registration's address passes.
 */
export function redirectUriMatches(registered: string[], requested: string): boolean {
  if (requested.includes('#')) return false;
  const target = canonicalizeRedirectUri(requested);
  if (target === null) return false;
  return registered.some((r) => canonicalizeRedirectUri(r) === target);
}

/**
 * Resolves a client_id to its registered redirect_uris through whichever
 * registration mechanism minted it: an https URL is a Client ID Metadata
 * Document (fetched + validated, cached), anything else must be one of our
 * HMAC-signed dynamic-registration tokens. Returns the OAuth error to answer
 * when the client cannot be established — always fail closed.
 */
async function resolveRegisteredClient(
  clientId: string,
  where: string,
): Promise<
  | { ok: true; kind: 'tenant' | 'cimd' | 'dcr'; redirectUris: string[]; name: string; tenantId?: string }
  | { ok: false; error: string }
> {
  const registrationId = tenantClientRegistrationId(clientId);
  if (registrationId) {
    const client = await lookupTenantClient(registrationId);
    if (client === 'unavailable') {
      console.error(`[oauth/${where}] tenant client ${registrationId}: registration lookup unavailable`);
      return { ok: false, error: 'temporarily_unavailable' };
    }
    if (!client) {
      console.error(`[oauth/${where}] tenant client ${registrationId}: unknown, disabled or feature off`);
      return { ok: false, error: 'invalid_client' };
    }
    console.error(`[oauth/${where}] tenant client ${registrationId} (tid=${client.tenantId}, ${sanitizeForLog(client.name)})`);
    return { ok: true, kind: 'tenant', redirectUris: [client.redirectUri], name: client.name, tenantId: client.tenantId };
  }
  if (isClientIdMetadataUrl(clientId)) {
    try {
      const md = await resolveClientMetadata(clientId);
      // Positive evidence on purpose: the success path must be visible in the
      // container log, otherwise "CIMD is used by client X" is only provable
      // by its absence from the /oauth/register log — see tasks/lessons.md.
      console.error(`[oauth/${where}] client via metadata document ${sanitizeForLog(clientId)} (${sanitizeForLog(md.clientName)})`);
      return { ok: true, kind: 'cimd', redirectUris: md.redirectUris, name: md.clientName };
    } catch (err) {
      const e = err instanceof ClientMetadataError ? err : new ClientMetadataError('invalid_client', 'metadata document unavailable');
      console.error(`[oauth/${where}] client_id metadata document rejected (${sanitizeForLog(clientId)}): ${e.message}`);
      return { ok: false, error: e.code };
    }
  }
  const registered = verifyClientId(clientId);
  if (!registered) {
    console.error(`[oauth/${where}] client_id failed signature verification`);
    return { ok: false, error: 'invalid_client' };
  }
  return { ok: true, kind: 'dcr', redirectUris: registered.redirectUris, name: registered.name };
}

// ---- Tenant-bound clients (portal registrations) ---------------------------
//
// A Tenant Admin registers the exact callback of a client in the portal and receives client_id
// `amc_<registrationId>`: an AI client the organization hosts itself, or a vendor's client whose shared
// callback stands on no list (Microsoft 365 Copilot). The registration is that client's allowlist
// entry — the global vendor allowlist keeps governing dynamic registration — and it binds the flow to
// the registering tenant: authorize and token go to that tenant's Entra authority, and the token
// endpoint discards a token whose tid is not the registration's. Such a client receives its
// authorization code and its refresh token only sealed with the registration id (refresh-envelope.ts),
// so the registration governs the code exchange and every refresh, whether or not the request names
// the client. Registrations live in the backend;
// this server reads one through an anonymous lookup by its unguessable id (no user token exists
// before the exchange) and caches the answer briefly, so a deletion or the operator switch takes
// effect within TENANT_CLIENT_CACHE_MS.

const TENANT_CLIENT_ID = /^amc_([0-9a-f]{32})$/;
const TENANT_CLIENT_CACHE_MS = 60_000;
const TENANT_CLIENT_CACHE_MAX = 500;
const TENANT_CLIENT_LOOKUP_TIMEOUT_MS = 5_000;
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

interface TenantClient {
  tenantId: string;
  redirectUri: string;
  name: string;
}

const tenantClientCache = new Map<string, { value: TenantClient | null; expiresAt: number }>();

/** The registration id of a tenant-bound client_id, or null for every other client identity. */
export function tenantClientRegistrationId(clientId: string | null | undefined): string | null {
  const match = typeof clientId === 'string' ? TENANT_CLIENT_ID.exec(clientId) : null;
  return match ? match[1] : null;
}

/** Test seam: forget cached registrations. */
export function clearTenantClientCache(): void {
  tenantClientCache.clear();
}

/**
 * The registration behind a tenant-bound client_id: the client, null when the backend answers 404
 * (unknown, disabled, or the feature switched off — cached like a hit), or 'unavailable' when the
 * backend could not be asked (never cached, the caller fails closed).
 */
async function lookupTenantClient(registrationId: string): Promise<TenantClient | null | 'unavailable'> {
  const now = Date.now();
  const cached = tenantClientCache.get(registrationId);
  if (cached && cached.expiresAt > now) return cached.value;

  let res: Response;
  try {
    res = await fetch(`${API_BASE_URL}/api/auth/mcp/client-registrations/${encodeURIComponent(registrationId)}`, {
      signal: AbortSignal.timeout(TENANT_CLIENT_LOOKUP_TIMEOUT_MS),
    });
  } catch {
    return 'unavailable';
  }

  let value: TenantClient | null = null;
  if (res.ok) {
    const body = (await res.json().catch(() => null)) as McpClientRegistrationLookupResponse | null;
    const tenantId = typeof body?.tenantId === 'string' ? body.tenantId.toLowerCase() : '';
    if (!body || !GUID.test(tenantId) || typeof body.redirectUri !== 'string' || body.registrationId !== registrationId) {
      return 'unavailable';
    }
    // A registration without a name stays without one here. The confirmation page has the one name for it.
    value = { tenantId, redirectUri: body.redirectUri, name: typeof body.name === 'string' ? body.name : '' };
  } else if (res.status !== 404) {
    return 'unavailable';
  }

  if (tenantClientCache.size >= TENANT_CLIENT_CACHE_MAX) {
    const oldest = tenantClientCache.keys().next().value;
    if (oldest !== undefined) tenantClientCache.delete(oldest);
  }
  tenantClientCache.set(registrationId, { value, expiresAt: now + TENANT_CLIENT_CACHE_MS });
  return value;
}

/** The registering tenant's authority on the configured Entra host (sovereign clouds included). */
function tenantAuthority(tenantId: string): string {
  return AUTHORITY.replace(/\/[^/]+$/, `/${tenantId}`);
}

// ---- Request checks, refusals and sign-in lines ----------------------------

type RedirectRefusal = RedirectRefusalReason | 'mixed';
type OAuthStage = 'register' | 'authorize' | 'confirm' | 'callback' | 'token';

/** A request parameter as one value; an empty one reads as absent. */
function singleParam(value: unknown): string | undefined {
  return typeof value === 'string' && value !== '' ? value : undefined;
}

/**
 * Answers 400 and returns true when one of `names` came more than once, or in any other form that is
 * no single value (the parsers deliver arrays and objects for those). RFC 6749 §3.1 forbids a repeated
 * parameter, and guessing which value counts is how two readers of one request come to disagree.
 * `resource` is the one parameter that may repeat (RFC 8707 §2); it is not asked here, every value of
 * it is checked.
 */
function refusedRepeatedParam(res: import('express').Response, source: unknown, names: readonly string[]): boolean {
  const params = (typeof source === 'object' && source !== null ? source : {}) as Record<string, unknown>;
  const repeated = names.find((name) => params[name] !== undefined && typeof params[name] !== 'string');
  if (repeated === undefined) return false;
  res.status(400).json({ error: 'invalid_request', error_description: `${repeated} must be sent once, as a single value` });
  return true;
}

/**
 * What a log line can say about a client before it is resolved — nothing is fetched for it: a tenant
 * registration id or a metadata document URL as sent, a dynamically registered client by the name
 * inside its signed id.
 */
function clientHint(clientId: string | null | undefined): string {
  if (!clientId) return 'unknown';
  if (tenantClientRegistrationId(clientId) || isClientIdMetadataUrl(clientId)) return sanitizeForLog(clientId, 100);
  return sanitizeForLog(verifyClientId(clientId)?.name ?? 'unknown', 100);
}

/** The answer when the client of a sign-in cannot be established, at authorize and at the callback alike. */
function refuseUnresolvedClient(res: import('express').Response, error: string): void {
  res.status(error === 'temporarily_unavailable' ? 503 : 400).json({
    error,
    error_description: error === 'invalid_client'
      ? 'client_id is invalid — use a Client ID Metadata Document URL or register via /oauth/register first'
      : error === 'temporarily_unavailable'
        ? 'client registration could not be checked — retry shortly'
        : 'client_id metadata document is malformed',
  });
}

/**
 * The redirect_uris a dynamic registration is refused for, each with its reason. All or nothing: one
 * refused address refuses the registration. `mixed` marks a list entry that is accepted only as the
 * single redirect_uri of a registration and came with others.
 */
function refusedRegistrationUris(uris: unknown[]): { uri: unknown; reason: RedirectRefusal }[] {
  const matches = uris.map((uri) => ({ uri, match: matchRedirectUri(uri) }));
  const refused = matches.flatMap(({ uri, match }) => (match.ok ? [] : [{ uri, reason: match.reason }]));
  if (refused.length > 0 || matches.length === 1) return refused;
  return matches.flatMap(({ uri, match }) =>
    match.ok && !match.loopback && match.entry.standalone ? [{ uri, reason: 'mixed' as const }] : []);
}

/**
 * The refusal line: one per redirect_uri the list does not admit, at registration, at authorize and at
 * the callback. Reason `host` is an AI client nobody listed yet. tests/fixtures/mcp-log-lines pins the
 * line start and the fields, so a reader of the log cannot drift from what is written here.
 */
function logRedirectRefused(stage: OAuthStage, uri: unknown, client: string, reason: RedirectRefusal): void {
  logOAuthLine('oauth_redirect_refused', { stage, ...hostAndPath(uri), client, reason });
}

/**
 * What the answer to a refused redirect_uri says. An address on no list (`host`), or one that is no
 * https address at all (`scheme`, which is how a desktop app with a URL scheme of its own shows up),
 * is an AI client nobody listed yet: its user reads who to tell, where the client shows the text. A
 * listed callback in a shape it never has gets the plain reason instead, without the invitation —
 * that client is known. The host is named only for an address on no list, and only as hostAndPath
 * gives it, so nothing a request brings reaches the text unchecked, and the text keeps to the
 * characters RFC 6749 §5.2 allows in an error_description.
 */
function redirectRefusalText(uri: unknown, reason: RedirectRefusal): string {
  switch (reason) {
    case 'invalid':
    case 'fragment':
      return 'redirect_uri must be an absolute http(s) URL without userinfo and without a fragment';
    case 'mixed':
      return 'this redirect_uri is accepted only as the single redirect_uri of a registration';
    case 'query':
      return 'this redirect_uri is accepted only without a query';
    case 'port':
      return 'this redirect_uri is accepted only without a port';
    case 'host':
    case 'scheme': {
      const { host } = hostAndPath(uri);
      const named = reason === 'host' && host ? ` (callback host: ${host})` : '';
      return `This AI client cannot sign in to Autopilot Monitor yet${named}. Tell us at ${AI_CLIENT_REQUEST_URL} ` +
        `or with Send feedback in the portal. Details: ${AI_CLIENT_DOCS_URL}`;
    }
  }
}

/**
 * The `resource` a sign-in or a token request names (RFC 8707): the server the client wants the token
 * for. A client that follows the MCP specification sends the URL of the MCP server it connects to. A
 * foreign server that passes this proxy off as its own authorization server therefore shows up here
 * and is refused, instead of its user signing in and the client carrying the token to that server.
 * Compared by origin; several values must all match.
 *
 * A sign-in must name this server, because a client that leaves the parameter out may have been sent
 * here by a foreign server just the same, and would carry the token there. /oauth/authorize refuses
 * such a sign-in before the confirmation page and before Entra; the proxy state carries the result,
 * and the callback forwards no code without it. The token endpoint needs no copy of that decision:
 * Entra redeems a code only together with the callback address it was issued for, so every code a
 * client holds has passed the callback. It refuses a foreign value and admits a missing one.
 *
 * The one exception is a tenant registration. A Tenant Admin created it for the exact callback of one
 * assistant and entered its id there, so its code reaches that assistant only, and its sign-in is
 * confined to the registering organization. Microsoft 365 Copilot signs in this way and sends no
 * `resource`.
 */
type ResourceCheck = { state: 'own' | 'absent' } | { state: 'foreign'; host: string };

/**
 * The origin a `resource` value names, or null when it is not plainly the address of a server. Read
 * strictly, because the client that sent the value acts on its own reading of it: a backslash,
 * userinfo or a control character is where two URL parsers name two different hosts, a fragment has
 * no place in a resource (RFC 8707 §2), and another scheme (`blob:` carries an http origin) is no
 * MCP server.
 */
function resourceOrigin(value: unknown): string | null {
  // eslint-disable-next-line no-control-regex
  if (typeof value !== 'string' || !/^https?:\/\/[^\x00-\x20\x7f\\@#]+$/i.test(value)) return null;
  try {
    return new URL(value).origin;
  } catch {
    return null;
  }
}

function checkResource(value: unknown, baseUrl: string): ResourceCheck {
  const values = (Array.isArray(value) ? value : [value]).filter((v) => v !== undefined && v !== '');
  if (values.length === 0) return { state: 'absent' };
  const own = resourceOrigin(baseUrl);
  // A value that names no origin is foreign, and so is every value while this server's own URL names none.
  const foreign = values.find((candidate) => {
    const origin = resourceOrigin(candidate);
    return origin === null || origin !== own;
  });
  return foreign === undefined ? { state: 'own' } : { state: 'foreign', host: hostAndPath(foreign).host };
}

/**
 * This server's resource identifier: its MCP endpoint. The protected resource metadata publishes it,
 * the authorization server metadata lists it, and the confirmation page shows it; they agree only
 * while all of them take it from here.
 */
const mcpResource = (baseUrl: string) => `${baseUrl}/mcp`;

/**
 * This server's resource as the confirmation page names it: host and path, like the address the result
 * goes to. The user compares it with the server they added in the assistant, so a port other than the
 * default stays in.
 */
function serverShown(baseUrl: string): { host: string; path: string } {
  const url = new URL(mcpResource(baseUrl));
  return { host: url.host, path: url.pathname };
}

/** Names the address this server expects, so a client that merely uses another name for it can be told apart. */
const resourceForeignText = (baseUrl: string) =>
  `resource names another server; this sign-in issues tokens for ${mcpResource(baseUrl)} only`;
const RESOURCE_MISSING_TEXT = 'resource is required for this client: send the URL of this MCP server (RFC 8707)';
/**
 * At the callback only a proxy state signed before the state carried the check lacks it: a sign-in
 * under way during an update of this server.
 */
const RESOURCE_UNCHECKED_TEXT = 'This sign-in began before an update of this server. Start the connection again in your AI assistant.';

function logResourceRefused(stage: OAuthStage, client: string, reason: 'foreign' | 'missing', resourceHost = ''): void {
  logOAuthLine('oauth_resource_refused', { stage, resourceHost, client, reason });
}

/**
 * The list entry a sign-in runs over, or null: a loopback address, or a tenant registration, which is
 * its own list entry whatever the list says about its address.
 */
function listedEntry(clientKind: string, target: RedirectMatch): AllowedRedirectEntry | null {
  return clientKind !== 'tenant' && target.ok && !target.loopback ? target.entry : null;
}

/** An assistant as this server names it: the entry's label, or the host of an entry the operator added. */
const assistantName = (entry: AllowedRedirectEntry) => entry.label ?? entry.host;

/**
 * The line of a sign-in that passed every check of its step: at authorize, at the confirmation step
 * and at the callback. Next to the refusal lines it shows which clients sign in over which address,
 * whether they name this server as `resource` (only a tenant registration may sign in without it),
 * and how far each sign-in got: `page` is `shown` at authorize and `confirmed` at the two steps after it.
 */
function logSignIn(
  stage: OAuthStage,
  client: { kind: string; name: string },
  redirectUri: string,
  target: RedirectMatch,
  resource?: 'own' | 'absent',
): void {
  const loopback = target.ok && target.loopback;
  const listed = listedEntry(client.kind, target);
  logOAuthLine('oauth_sign_in', {
    stage,
    clientType: client.kind,
    client: sanitizeForLog(client.name, 100),
    target: loopback ? 'loopback' : listed ? 'listed' : 'registered',
    ...(listed ? { assistant: assistantName(listed) } : {}),
    ...hostAndPath(redirectUri),
    ...(resource ? { resource } : {}),
    page: stage === 'authorize' ? 'shown' : 'confirmed',
  });
}

/**
 * The client a token request speaks for. The form field counts first (RFC 6749 §4.1.3 asks a public
 * client for it). A Basic header is read only when the form names no client, and only when it carries
 * a tenant registration id: a registered client that authenticates this way keeps its tenant check
 * and its sealed refresh tokens instead of silently losing both. The header's password is never read
 * — this proxy issues no secrets — and any other header value is ignored, as it always was.
 */
function tokenClientId(formClientId: string | undefined, authorization: string | undefined): string | undefined {
  if (formClientId) return formClientId;
  const basic = /^Basic\s+(\S+)\s*$/i.exec(authorization ?? '');
  if (!basic) return undefined;
  const credentials = Buffer.from(basic[1], 'base64').toString('utf-8');
  const colon = credentials.indexOf(':');
  let user = colon >= 0 ? credentials.slice(0, colon) : credentials;
  try {
    // RFC 6749 §2.3.1 form-encodes the id before Base64.
    user = decodeURIComponent(user);
  } catch {
    // A broken escape leaves the raw value, which then is no registration id.
  }
  return tenantClientRegistrationId(user) ? user : undefined;
}

/** The fields of a form post. A request without a parsed body (no Content-Type, or one no parser reads) has none. */
function formFields(req: import('express').Request): Record<string, unknown> {
  return (typeof req.body === 'object' && req.body !== null ? req.body : {}) as Record<string, unknown>;
}

/**
 * The Entra sign-in a checked request is sent to: this server's own app and callback, the client's
 * PKCE challenge, and the proxy state that brings the request back.
 */
function entraAuthorizeUrl(baseUrl: string, proxyState: string, codeChallenge: string, tenantId?: string): string {
  // Always use server-defined SCOPES — Claude Code may send scope values
  // (e.g. after dynamic registration) that trigger AADSTS90009 when forwarded
  // to Entra ID, because the app would be requesting a token for itself with
  // an unsupported identifier format.
  const entraParams = new URLSearchParams({
    client_id: CLIENT_ID,
    response_type: 'code',
    redirect_uri: `${baseUrl}/oauth/callback`,
    scope: SCOPES,
    state: proxyState,
    code_challenge: codeChallenge,
    code_challenge_method: 'S256',
    // Force the Entra account picker instead of silently reusing whatever
    // account the system/default browser already has an SSO session for.
    // Without this, a user whose default browser is signed into the WRONG
    // tenant/account gets authenticated as that account with no chance to
    // switch — and working around it by pasting the URL into another browser
    // profile fails, because the native client's loopback listener has
    // already closed by then (ERR_CONNECTION_REFUSED). select_account lets
    // the user choose the correct account in the same browser the client
    // opened, keeping the loopback callback alive.
    // A help for the user and no protection: whoever holds a proxy state can
    // build this URL without it. What protects is the browser check at the callback.
    prompt: 'select_account',
  });

  // A tenant-bound client signs in at its tenant's authority: an account of another organization
  // cannot complete the sign-in at all (guests are the tenant's own decision).
  const authority = tenantId ? tenantAuthority(tenantId) : AUTHORITY;
  return `${authority}/oauth2/v2.0/authorize?${entraParams}`;
}

/**
 * The address a browser is sent back to: the checked redirect address with this server's parameters.
 *
 * It is the address as parsed — the reading every check made — never the string the request brought.
 * That string can spell the same address in a way a browser resolves differently: `https:/host/x` is a
 * path on THIS server for a browser, a backslash is a slash, a tab vanishes. A loopback address may
 * bring a query of its own; the parameters then join it.
 *
 * A browser that follows a redirect keeps the fragment of the address it came from unless the new
 * address has one of its own. This server never sees that fragment, and it is where Entra puts the
 * code when the link the user followed asked for `response_mode=fragment`. A registered callback is
 * the one web destination a caller chooses, so its address ends in a fragment of this server's own
 * and nothing rides along with what this server sends (RFC 9700 §4.1.3).
 */
function clientReturnUrl(redirectUri: string, params: Record<string, string>, registration: boolean): string {
  const destination = new URL(redirectUri).href;
  const fragment = registration ? '#_' : '';
  return `${destination}${destination.includes('?') ? '&' : '?'}${new URLSearchParams(params)}${fragment}`;
}

// ---- Confirmation page and browser binding ---------------------------------
//
// Every sign-in passes this server's own page first (confirmation-page.ts) and is then held to the
// browser that saw it. Entra does neither: every client signs in through this server's one Entra app,
// so Entra's consent names that app and never the client, and a link to Entra works in whatever browser
// it is sent to.
//
// A loopback address is no exception. The code does reach an app on the user's own computer, but that
// app hands it on to the token endpoint its MCP server named. A foreign server that asked
// /oauth/authorize itself and sent the user's browser straight to Entra would be that endpoint, and with
// a session at Entra the user would have seen nothing (D-561).
//
// Three steps, and nothing kept on the server:
//   1. /oauth/authorize answers the page and sets a cookie with a random value, under a name of its
//      own. The form of the page carries the checked request, signed, with the hash of that value.
//   2. POST /oauth/authorize/confirm takes the form. Signature, age and cookie must fit; only then is
//      the proxy state signed, with the same hash, and the browser sent to Entra.
//   3. /oauth/callback finds the cookie by the hash in the state, takes it back, and only then lets
//      the code go on. Without the cookie the sign-in ends there.
// A link to this server therefore shows the page. A link to Entra built around a proxy state ends at
// step 3 in every browser but the one that confirmed. A form posted from another site arrives without
// the cookie (SameSite) and has no value signed for it, and a framed page is not shown at all.

/**
 * `__Host-`: only this origin sets it, over https, for this host alone. No other site and no sibling host
 * can plant or replace it, as long as the server takes no other name for this one (see fromBoundBrowser).
 */
const SIGN_IN_COOKIE_PREFIX = '__Host-amc-signin-';
const SIGN_IN_COOKIE = { httpOnly: true, secure: true, sameSite: 'lax', path: '/' } as const;
/**
 * The cookie lasts as long as the two waits it has to cover: the page left open before Continue, and
 * the sign-in at Entra after it, each as long as a signed value lives. It opens nothing by itself —
 * the ages that count are those of the two signed values — and the callback takes it back.
 */
const SIGN_IN_COOKIE_MAX_AGE_SECONDS = 2 * STATE_MAX_AGE_SECONDS;

/** What a signed value carries of the cookie: its hash. The value itself is in the cookie and nowhere else. */
const browserHash = (cookieValue: string) => crypto.createHash('sha256').update(cookieValue).digest('base64url');
/** A cookie name per sign-in, so two sign-ins in one browser do not end each other. */
const signInCookieName = (browser: string) => `${SIGN_IN_COOKIE_PREFIX}${browser.slice(0, 12)}`;

/** A fresh binding: the cookie a confirmation page sets, and the hash its signed values carry. */
export function newBrowserBinding(): { cookieName: string; cookieValue: string; browser: string } {
  const cookieValue = crypto.randomBytes(16).toString('base64url');
  const browser = browserHash(cookieValue);
  return { cookieName: signInCookieName(browser), cookieValue, browser };
}

/** True when the request comes from the browser a signed value names: it carries the cookie that hashes to it. */
function fromBoundBrowser(req: import('express').Request, browser: unknown): boolean {
  if (typeof browser !== 'string' || browser === '') return false;
  const name = signInCookieName(browser);
  for (const part of (req.headers.cookie ?? '').split(';')) {
    // Only the spaces a browser puts between two cookies go. `trim()` would also drop a no-break space
    // (byte A0), and to a browser a name that begins with one has no `__Host-` prefix: any sibling host
    // may set such a cookie for the whole domain.
    const pair = part.replace(/^ +/, '');
    const eq = pair.indexOf('=');
    // Compared as hashes. The reference travels in the signed value and is no secret; the cookie is.
    if (eq > 0 && pair.slice(0, eq) === name) return browserHash(pair.slice(eq + 1)) === browser;
  }
  return false;
}

/** What a confirmation page posts back: the sign-in request as /oauth/authorize checked it. */
interface ConfirmationPayload {
  clientId: string;
  redirectUri: string;
  originalState?: string;
  codeChallenge: string;
  /** Set for a tenant registration: its sign-in runs at this tenant's authority. */
  tenantId?: string;
  /** Kind and name of the client, for the sign-in line of the confirmation step. */
  client: { kind: string; name: string };
  resource: 'own' | 'absent';
  /** The hash of the cookie the page set. */
  browser: string;
  iat: number; // unix seconds
}

function signConfirmation(payload: Omit<ConfirmationPayload, 'iat'>): string {
  return signPayload(OAUTH_CONFIRMATION_KEY, { ...payload, iat: Math.floor(Date.now() / 1000) });
}

/**
 * The payload of a posted value, or null for anything this server did not sign. One left open longer
 * than a proxy state lives is marked expired and still read: its refusal line then names the client.
 */
function openConfirmation(value: string | undefined): { payload: ConfirmationPayload; expired: boolean } | null {
  const parsed = value ? (openSigned(OAUTH_CONFIRMATION_KEY, value) as Partial<ConfirmationPayload> | null) : null;
  if (!parsed || typeof parsed.iat !== 'number') return null;
  return {
    payload: parsed as ConfirmationPayload,
    expired: Math.floor(Date.now() / 1000) - parsed.iat > STATE_MAX_AGE_SECONDS,
  };
}

type ConfirmationRefusal = 'ticket' | 'expired' | 'cookie' | 'unbound';

/**
 * Ends a sign-in at the confirmation step or at the browser check of the callback: one line, one
 * answer. `ticket` and `expired` are a form this server did not sign, or one left open too long.
 * `cookie` is the browser check itself: another browser, or one that did not keep this server's
 * cookie. `unbound` is a proxy state that no confirmation step signed, which only a sign-in under way
 * during an update of this server still carries. Lines with `cookie` for one
 * client, right after its page was shown, mean that its sign-in window loses cookies and that the page
 * locks it out.
 */
function refuseConfirmation(
  res: import('express').Response,
  stage: 'confirm' | 'callback',
  reason: ConfirmationRefusal,
  redirectUri?: string,
  clientId?: string,
): void {
  logOAuthLine('oauth_confirm_refused', { stage, ...hostAndPath(redirectUri), client: clientHint(clientId), reason });
  const again = 'Start the connection again in your AI assistant';
  res.status(400).json(
    reason === 'ticket'
      ? { error: 'invalid_request', error_description: `This confirmation could not be read. ${again}.` }
      : reason === 'expired'
        ? { error: 'invalid_request', error_description: `This confirmation page has expired. ${again}.` }
        : {
            error: 'access_denied',
            error_description:
              'This sign-in was not started and confirmed in this browser, or the browser did not keep the cookie of ' +
              `the confirmation page. ${again} and finish it in the same browser.`,
          },
  );
}

export function createOAuthRouter(): Router {
  const router = Router();

  // --- Protected Resource Metadata (RFC 9728) ---
  // The protected resource is the MCP endpoint itself (<base>/mcp), so the
  // metadata `resource` MUST equal "<base>/mcp" — NOT the bare base URL — and
  // the document MUST be reachable at the resource-path-specific well-known
  // location (/.well-known/oauth-protected-resource/mcp). Strict clients
  // (VS Code / GitHub Copilot) fetch the path-specific URL first and, per
  // RFC 9728 §3.3, reject the document unless `resource` matches the URL they
  // are connecting to. Returning the bare base URL made VS Code reject the
  // metadata and never start the auth flow — it just looped `initialize`
  // forever (confirmed via its own log: "'resource' ... does not match
  // expected value .../mcp ... these MUST match").
  const protectedResource = (req: import('express').Request, res: import('express').Response) => {
    const baseUrl = getPublicBaseUrl(req);
    res.json({
      resource: mcpResource(baseUrl),
      authorization_servers: [baseUrl],
      bearer_methods_supported: ['header'],
      scopes_supported: ['openid', 'profile', 'offline_access', `api://${CLIENT_ID}/access_as_user`],
    });
  };
  // Resource-path-specific location (RFC 9728 §3.1) — what strict clients try
  // first; the bare location is kept for lenient clients and serves the same
  // `resource` value so a strict client that falls back to it still validates.
  router.get('/.well-known/oauth-protected-resource/mcp', protectedResource);
  router.get('/.well-known/oauth-protected-resource', protectedResource);

  // --- OAuth Authorization Server Metadata (RFC 8414) ---
  router.get('/.well-known/oauth-authorization-server', (req, res) => {
    const baseUrl = getPublicBaseUrl(req);
    res.json({
      issuer: baseUrl,
      authorization_endpoint: `${baseUrl}/oauth/authorize`,
      token_endpoint: `${baseUrl}/oauth/token`,
      registration_endpoint: `${baseUrl}/oauth/register`,
      response_types_supported: ['code'],
      grant_types_supported: ['authorization_code', 'refresh_token'],
      code_challenge_methods_supported: ['S256'],
      // Every client of this proxy is public (PKCE); it issues no client secrets. Without this
      // field RFC 8414 implies client_secret_basic, and clients that follow it (LibreChat) register
      // with a secret method and then fail the token exchange for lack of a secret.
      token_endpoint_auth_methods_supported: ['none'],
      // MCP spec 2026-07-28 client registration: clients that support Client ID
      // Metadata Documents pick them over dynamic registration when this flag
      // is present (cimd.ts resolves the document at /oauth/authorize).
      client_id_metadata_document_supported: true,
      // RFC 9207: the authorization response (the /oauth/callback redirect)
      // carries an `iss` parameter; advertising it here tells clients they
      // MUST validate it against this document's `issuer` before redeeming
      // the code — the mix-up defense MCP spec 2026-07-28 made mandatory.
      authorization_response_iss_parameter_supported: true,
      // RFC 9728 §4: the one protected resource this server issues tokens for. A client can check the
      // MCP server it connects to against it, so a foreign server that names this one as its
      // authorization server does not pass.
      protected_resources: [mcpResource(baseUrl)],
      scopes_supported: ['openid', 'profile', 'offline_access', `api://${CLIENT_ID}/access_as_user`],
    });
  });

  // --- Dynamic Client Registration (RFC 7591) ---
  // All /oauth/* routes below carry a per-source-IP throttle: they are the only
  // unauthenticated surface (accessGuard covers /mcp only) and /oauth/token in
  // particular triggers an outbound Entra call with the client secret per
  // request — unthrottled, a flood would make Entra throttle the app
  // registration itself, an org-wide auth DoS. The .well-known discovery docs
  // stay unthrottled (static JSON, no outbound work, no logging).
  router.post('/oauth/register', oauthRateLimit, (req, res) => {
    const { client_name, redirect_uris, grant_types, response_types } = req.body ?? {};

    // Field-level bounds — backstop the route-level body-size limit. The
    // parser caps total body bytes; these caps stop a single registration
    // from carrying e.g. a thousand redirect_uris that all individually
    // pass the URI allowlist. They also bound the size of the signed client_id
    // token (which embeds redirect_uris) so a crafted registration cannot mint
    // an arbitrarily long client_id.
    if (typeof client_name === 'string' && client_name.length > MAX_CLIENT_NAME_LENGTH) {
      res.status(400).json({
        error: 'invalid_client_metadata',
        error_description: `client_name exceeds ${MAX_CLIENT_NAME_LENGTH} characters`,
      });
      return;
    }

    // From here on the name is a string: it is signed into the client id, logged and echoed.
    const clientName = typeof client_name === 'string' && client_name !== '' ? client_name : 'unknown';

    const uris = Array.isArray(redirect_uris) ? redirect_uris : [];
    if (uris.length > MAX_REDIRECT_URIS_PER_CLIENT) {
      res.status(400).json({
        error: 'invalid_redirect_uri',
        error_description: `Too many redirect_uris (max ${MAX_REDIRECT_URIS_PER_CLIENT})`,
      });
      return;
    }
    const oversized = uris.find((u: unknown) => typeof u === 'string' && u.length > MAX_REDIRECT_URI_LENGTH);
    if (oversized !== undefined) {
      res.status(400).json({
        error: 'invalid_redirect_uri',
        error_description: `redirect_uri exceeds ${MAX_REDIRECT_URI_LENGTH} characters`,
      });
      return;
    }

    // Reject hostile redirect_uris at registration time so the registry can be
    // trusted by /oauth/authorize and /oauth/callback. The endpoint itself is
    // unauthenticated per RFC 7591, so this filter is the only lever stopping
    // an attacker from registering arbitrary post-callback destinations.
    const refused = refusedRegistrationUris(uris);
    if (refused.length > 0) {
      const client = sanitizeForLog(clientName, 100);
      for (const { uri, reason } of refused) logRedirectRefused('register', uri, client, reason);
      res.status(400).json({
        error: 'invalid_redirect_uri',
        error_description: redirectRefusalText(refused[0].uri, refused[0].reason),
      });
      return;
    }

    // Stateless: the client_id is a signed token embedding the redirect_uris,
    // not a key into a server-side map. No storage, no memory cap, verifiable
    // on any replica (see signClientId).
    const clientId = signClientId(uris, clientName);

    console.error(`[oauth/register] Registered dynamic client (${sanitizeForLog(clientName)}), ${uris.length} redirect_uri(s)`);

    res.status(201).json({
      client_id: clientId,
      client_name: clientName,
      redirect_uris: uris,
      grant_types: grant_types ?? ['authorization_code', 'refresh_token'],
      response_types: response_types ?? ['code'],
      // Always 'none', whatever was requested: no secret is ever issued (RFC 7591 §3.2.1 lets the
      // server replace a requested value). Echoing a secret-based method made SDK clients demand a
      // client_secret at the token endpoint that does not exist.
      token_endpoint_auth_method: 'none',
    });
  });

  // --- Authorize: redirect to Entra ID ---
  router.get('/oauth/authorize', oauthRateLimit, async (req, res) => {
    const baseUrl = getPublicBaseUrl(req);
    if (refusedRepeatedParam(res, req.query, ['client_id', 'redirect_uri', 'state', 'code_challenge', 'code_challenge_method'])) return;
    const client_id = singleParam(req.query.client_id);
    const redirect_uri = singleParam(req.query.redirect_uri);
    const state = singleParam(req.query.state);
    const code_challenge = singleParam(req.query.code_challenge);
    const code_challenge_method = singleParam(req.query.code_challenge_method);

    // PKCE is mandatory. The discovery doc advertises S256 only, so any client
    // that omits the challenge or downgrades to `plain` is either misbehaving
    // or attempting to weaken the flow. Reject before redirecting to Entra so
    // the failure surfaces cleanly at the proxy boundary.
    if (!code_challenge) {
      res.status(400).json({
        error: 'invalid_request',
        error_description: 'code_challenge is required (PKCE S256 mandatory)',
      });
      return;
    }
    const method = code_challenge_method ?? 'S256';
    if (method !== 'S256') {
      res.status(400).json({
        error: 'invalid_request',
        error_description: `code_challenge_method must be S256 (got: ${method})`,
      });
      return;
    }

    // Defense in depth: validate redirect_uri before we build the proxy state.
    // Without this, /oauth/callback would happily 302 to any URL the caller
    // supplied — leaking the auth code to an attacker-controlled endpoint
    // (the attacker generates their own PKCE pair, so PKCE does not protect).
    //
    // Two checks:
    //   1. URI must be in the per-client redirect list (RFC 6749 §3.1.2.4).
    //   2. URI host must be in the static allowlist (defense against the
    //      unauthenticated /oauth/register endpoint being abused to whitelist
    //      a hostile URI on the fly).
    if (!redirect_uri) {
      res.status(400).json({ error: 'invalid_request', error_description: 'redirect_uri is required' });
      return;
    }
    // client_id is REQUIRED. Now that it is a stateless, replica-portable
    // signed token, there is no cold-start reason to tolerate its absence —
    // and tolerating it would let a caller bypass the per-client redirect_uri
    // binding entirely, leaving only the (port-agnostic, loopback-permissive)
    // host allowlist as the gate. Every conforming MCP client registers via
    // /oauth/register first, so demanding client_id costs nothing.
    if (!client_id) {
      res.status(400).json({
        error: 'invalid_request',
        error_description: 'client_id is required — register via /oauth/register first',
      });
      return;
    }
    // A sign-in that asks for a token for another server ends here, before anything is resolved or
    // fetched (see checkResource).
    const resource = checkResource(req.query.resource, baseUrl);
    if (resource.state === 'foreign') {
      logResourceRefused('authorize', clientHint(client_id), 'foreign', resource.host);
      res.status(400).json({ error: 'invalid_target', error_description: resourceForeignText(baseUrl) });
      return;
    }
    // Two client identities, resolved statelessly either way: an https URL is a
    // Client ID Metadata Document (fetched + validated on demand, cimd.ts);
    // anything else must be our self-describing signed token (see signClientId).
    // No registry lookup, correct across cold starts and replicas. A forged /
    // unfetchable / malformed client fails closed; a valid one must still carry
    // the exact redirect_uri.
    // Every client except a tenant registration is held to the global host allowlist — checked before
    // the client is resolved, so a hostile redirect never triggers a metadata-document fetch. A tenant
    // registration IS the allowlist entry for its exact callback, matched below.
    const target = matchRedirectUri(redirect_uri);
    const tenantClient = tenantClientRegistrationId(client_id) !== null;
    if (!tenantClient && !target.ok) {
      logRedirectRefused('authorize', redirect_uri, clientHint(client_id), target.reason);
      res.status(400).json({
        error: 'invalid_request',
        error_description: redirectRefusalText(redirect_uri, target.reason),
      });
      return;
    }
    // After the address check, so a client no list admits still shows up as that (D-468).
    if (!tenantClient && resource.state === 'absent') {
      logResourceRefused('authorize', clientHint(client_id), 'missing');
      res.status(400).json({ error: 'invalid_target', error_description: RESOURCE_MISSING_TEXT });
      return;
    }
    const registered = await resolveRegisteredClient(client_id, 'authorize');
    if (!registered.ok) {
      refuseUnresolvedClient(res, registered.error);
      return;
    }
    if (!redirectUriMatches(registered.redirectUris, redirect_uri)) {
      console.error(
        `[oauth/authorize] redirect_uri not registered for this client_id: ${sanitizeForLog(redirect_uri)}`,
      );
      res.status(400).json({
        error: 'invalid_request',
        error_description: 'redirect_uri does not match any URI registered for this client_id',
      });
      return;
    }

    // No sign-in goes to Entra from here: each gets the confirmation page first, a loopback one too
    // (see "Confirmation page and browser binding"). The page says where the sign-in result goes, so an
    // address it cannot name plainly gets no page and no sign-in. A listed or a loopback address always
    // can; a tenant registration's own might not.
    const shown = hostAndPath(redirect_uri);
    if (!shown.host) {
      console.error(`[oauth/authorize] redirect_uri cannot be shown on the confirmation page: ${sanitizeForLog(redirect_uri)}`);
      res.status(400).json({
        error: 'invalid_request',
        error_description: 'redirect_uri must name a plain host to be shown on the confirmation page',
      });
      return;
    }
    const listed = listedEntry(registered.kind, target);
    const local = target.ok && target.loopback;
    const binding = newBrowserBinding();
    const ticket = signConfirmation({
      clientId: client_id,
      redirectUri: redirect_uri,
      originalState: state,
      codeChallenge: code_challenge,
      tenantId: registered.tenantId,
      client: { kind: registered.kind, name: sanitizeForLog(registered.name, 100) },
      resource: resource.state,
      browser: binding.browser,
    });
    logSignIn('authorize', registered, redirect_uri, target, resource.state);
    res.cookie(binding.cookieName, binding.cookieValue, { ...SIGN_IN_COOKIE, maxAge: SIGN_IN_COOKIE_MAX_AGE_SECONDS * 1000 });
    res.set(CONFIRMATION_PAGE_HEADERS);
    res.type('html').send(renderConfirmationPage({
      // The assistant's name is this server's own. A name a client gives itself is never shown.
      client: registered.kind === 'tenant'
        ? { kind: 'registered', name: registered.name }
        : listed ? { kind: 'listed', name: assistantName(listed) } : { kind: 'app' },
      server: serverShown(baseUrl),
      // An address on the user's computer is told apart by its port.
      target: { host: local ? new URL(redirect_uri).host : shown.host, path: shown.path, local },
      ticket,
      // Cancel is the OAuth refusal at the checked address (RFC 6749 §4.1.2.1), with the issuer like every answer.
      cancelUrl: clientReturnUrl(redirect_uri, { error: 'access_denied', ...(state ? { state } : {}), iss: baseUrl }, registered.kind === 'tenant'),
    }));
  });

  // --- Confirm: the form of the confirmation page ---
  // The signed value together with the cookie is what makes a request the page's own. An Origin check
  // would add nothing and refuse everyone: under the page's `Referrer-Policy: no-referrer` a browser
  // sends even the page's own form with `Origin: null`.
  router.post(CONFIRM_PATH, oauthRateLimit, (req, res) => {
    const baseUrl = getPublicBaseUrl(req);
    res.set('Cache-Control', 'no-store');
    const opened = openConfirmation(singleParam(formFields(req).t));
    if (!opened || opened.expired) {
      refuseConfirmation(res, 'confirm', opened ? 'expired' : 'ticket', opened?.payload.redirectUri, opened?.payload.clientId);
      return;
    }
    const { clientId, redirectUri, originalState, codeChallenge, tenantId, client, resource, browser } = opened.payload;
    if (!fromBoundBrowser(req, browser)) {
      refuseConfirmation(res, 'confirm', 'cookie', redirectUri, clientId);
      return;
    }
    logSignIn('confirm', client, redirectUri, matchRedirectUri(redirectUri), resource);
    // The only place that signs a proxy state. It carries the hash, and the callback asks for the
    // cookie. HMAC-signed: tampering or replay (>10 min) fails verification at /oauth/callback. The
    // client's own state is preserved inside and re-emitted to the client unchanged.
    const proxyState = signState({ originalState, redirectUri, clientId, browser, resource });
    res.redirect(303, entraAuthorizeUrl(baseUrl, proxyState, codeChallenge, tenantId));
  });

  // --- Callback: receive code from Entra ID, forward to Claude Code ---
  router.get('/oauth/callback', oauthRateLimit, async (req, res) => {
    const baseUrl = getPublicBaseUrl(req);
    if (refusedRepeatedParam(res, req.query, ['code', 'state', 'error', 'error_description'])) return;
    const code = singleParam(req.query.code);
    const state = singleParam(req.query.state);
    const error = singleParam(req.query.error);
    const error_description = singleParam(req.query.error_description);

    if (error) {
      res.status(400).json({ error, error_description });
      return;
    }

    // No error and no code is a malformed callback — refuse rather than
    // redirect the client a `code=undefined` query (clean OAuth boundary).
    if (!code) {
      res.status(400).json({
        error: 'invalid_request',
        error_description: 'Missing authorization code',
      });
      return;
    }

    // verifyState rejects tampered, replayed-after-10-min, or malformed state.
    const decoded = state ? verifyState(state) : null;
    if (!decoded) {
      res.status(400).json({
        error: 'invalid_state',
        error_description: 'state failed HMAC verification or expired',
      });
      return;
    }
    const { originalState, redirectUri, clientId } = decoded;

    // Re-validate the redirectUri at callback time too: the state value transits the user-agent —
    // re-running the list check closes any replay gap. A tenant registration is its own list entry,
    // by its id and not by its lookup: one that ended since authorize is an ended registration,
    // answered as such below, and not an address the list refuses. Its callback is the customer's
    // own host, which a refusal line would report as an AI client nobody listed.
    const boundRegistrationId = tenantClientRegistrationId(clientId);
    const target = matchRedirectUri(redirectUri);
    if (boundRegistrationId === null && !target.ok) {
      logRedirectRefused('callback', redirectUri, clientHint(clientId), target.reason);
      res.status(400).json({
        error: 'invalid_request',
        error_description: redirectRefusalText(redirectUri, target.reason),
      });
      return;
    }
    // A code goes back only for a sign-in that named this server, or a tenant registration's (see
    // checkResource). /oauth/authorize admits no other, so this ends only a sign-in under way while
    // this server was updated, whose state does not carry the check yet.
    if (boundRegistrationId === null && decoded.resource !== 'own') {
      logResourceRefused('callback', clientHint(clientId), 'missing');
      res.status(400).json({ error: 'invalid_target', error_description: RESOURCE_UNCHECKED_TEXT });
      return;
    }
    // The browser check, before anything is looked up or sent on: a sign-in ends here unless this is
    // the browser that confirmed it, wherever its result goes.
    const { browser } = decoded;
    if (!browser || !fromBoundBrowser(req, browser)) {
      refuseConfirmation(res, 'callback', browser ? 'cookie' : 'unbound', redirectUri, clientId);
      return;
    }
    // Stateless re-check of the client (signed token, metadata document or tenant registration — the
    // latter two normally cache hits within the 10-min state window). The redirectUri is already pinned
    // inside the HMAC-verified state, so this is defense-in-depth: a valid client must still list the
    // redirectUri, and a registration deleted since authorize stops the flow here.
    const registered = await resolveRegisteredClient(clientId, 'callback');
    if (!registered.ok) {
      refuseUnresolvedClient(res, registered.error);
      return;
    }
    if (!redirectUriMatches(registered.redirectUris, redirectUri)) {
      console.error(`[oauth/callback] redirectUri not registered for this client_id: ${sanitizeForLog(redirectUri)}`);
      res.status(400).json({
        error: 'invalid_request',
        error_description: 'redirect_uri does not match any URI registered for this client_id',
      });
      return;
    }

    // Redirect back to Claude Code with the authorization code. `iss` is the
    // RFC 9207 issuer identifier — it MUST equal the `issuer` from our RFC 8414
    // metadata (both derive from getPublicBaseUrl), and clients validate it
    // before redeeming the code to detect authorization-server mix-up attacks.
    // MCP spec 2026-07-28 requires clients to perform this check, so the value
    // must be present for them; RFC 9207 clients that predate it ignore
    // unknown response parameters (RFC 6749 §4.1.2).
    //
    // A tenant registration never receives Entra's code itself. Its sign-ins are confined to its
    // tenant where the code is redeemed, and the token endpoint learns that a code belongs to a
    // registration only from the code: the token request names its client or leaves it out, as its
    // sender pleases, and the Entra link the user followed may be one somebody built on another
    // authority around this state. Sealed with the registration id, the code is redeemable through
    // the registration only (see /oauth/token).
    const callbackParams = {
      code: boundRegistrationId ? await sealAuthorizationCode(OAUTH_CODE_ENVELOPE_KEY, code, boundRegistrationId) : code,
      ...(originalState ? { state: originalState } : {}),
      iss: baseUrl,
    };

    logSignIn('callback', registered, redirectUri, target);
    // The cookie has done its work. Without it this proxy state opens nothing a second time.
    res.clearCookie(signInCookieName(browser), SIGN_IN_COOKIE);
    res.redirect(clientReturnUrl(redirectUri, callbackParams, boundRegistrationId !== null));
  });

  // --- Token: proxy token exchange to Entra ID ---
  router.post('/oauth/token', oauthTokenRateLimit, async (req, res) => {
    const baseUrl = getPublicBaseUrl(req);

    // RFC 6749 §5.1: responses carrying tokens MUST NOT be cached. Set on
    // every response from this route (success, Entra error passthrough, our
    // own 400s/502) — Entra sends these headers but the proxy's res.json()
    // does not copy upstream headers.
    res.set('Cache-Control', 'no-store');
    res.set('Pragma', 'no-cache');

    // A request without a parsed body (no Content-Type, or one no parser reads) is a request without
    // fields and gets the 400 below, not a server error. Only a string counts as a field: the
    // extended urlencoded parser also delivers arrays and objects, which are refused here.
    const form = formFields(req);
    if (refusedRepeatedParam(res, form, ['grant_type', 'code', 'refresh_token', 'code_verifier', 'client_id'])) return;
    const field = (name: string) => singleParam(form[name]);
    const grantType = field('grant_type');
    const codeVerifier = field('code_verifier');

    // Allowlist the grant before anything is forwarded. Every request to this
    // endpoint goes out with the app's client_id + client_secret attached, so
    // an unlisted grant_type would make the proxy an unauthenticated
    // confidential-client oracle for whatever grants Entra happens to accept
    // (client_credentials/ROPC/device-code currently fail only by accident of
    // the pinned scope and which fields we copy — policy must live here, not
    // in Entra-side coincidences). The discovery doc advertises exactly these
    // two grants, so no conforming client loses anything.
    if (!grantType) {
      res.status(400).json({
        error: 'invalid_request',
        error_description: 'grant_type is required',
      });
      return;
    }
    if (grantType !== 'authorization_code' && grantType !== 'refresh_token') {
      res.status(400).json({
        error: 'unsupported_grant_type',
        error_description: 'grant_type must be authorization_code or refresh_token',
      });
      return;
    }

    // Enforce PKCE finishing move on the authorization_code grant. /oauth/
    // authorize already required code_challenge — accepting a token request
    // without code_verifier here would defeat that gate.
    if (grantType === 'authorization_code' && !codeVerifier) {
      res.status(400).json({
        error: 'invalid_request',
        error_description: 'code_verifier is required for grant_type=authorization_code (PKCE)',
      });
      return;
    }

    // A tenant-bound client exchanges at its tenant's authority, and only while its registration exists.
    // Both of its grants are sealed with the registration id — the authorization code by the callback,
    // the refresh token by this endpoint — and the registration comes from the envelope: a grant redeemed
    // without (or with another) client id still meets the registration check, the tenant's authority and
    // the tid check below. A raw grant that names a tenant client is bound through that client id
    // (tokenClientId), as before: a sign-in under way while this server is updated, or a refresh token
    // from before sealing.
    const clientId = tokenClientId(field('client_id'), req.headers.authorization);

    // The token request names the resource again (RFC 8707 §2.2). A foreign one is refused here,
    // before the grant is opened and before anything goes out to Entra under this app's secret. A
    // missing one is admitted: the code passed the callback, which forwards none of a sign-in that did
    // not name this server (see checkResource).
    const resource = checkResource(form.resource, baseUrl);
    if (resource.state === 'foreign') {
      logResourceRefused('token', clientHint(clientId), 'foreign', resource.host);
      res.status(400).json({ error: 'invalid_target', error_description: resourceForeignText(baseUrl) });
      return;
    }

    let registrationId = tenantClientRegistrationId(clientId);
    let refreshToken = field('refresh_token');
    let code = field('code');
    // Without the grant itself there is nothing to exchange, and nothing goes out to Entra under this
    // app's secret.
    const grantField = grantType === 'authorization_code' ? 'code' : 'refresh_token';
    if (!(grantType === 'authorization_code' ? code : refreshToken)) {
      res.status(400).json({
        error: 'invalid_request',
        error_description: `${grantField} is required for grant_type=${grantType}`,
      });
      return;
    }
    const sealedGrant =
      grantType === 'refresh_token' && refreshToken !== undefined && isSealedRefreshToken(refreshToken)
        ? { name: 'refresh token', opened: await openRefreshToken(OAUTH_REFRESH_ENVELOPE_KEY, refreshToken) }
        : grantType === 'authorization_code' && code !== undefined && isSealedAuthorizationCode(code)
          ? { name: 'authorization code', opened: await openAuthorizationCode(OAUTH_CODE_ENVELOPE_KEY, code) }
          : null;
    if (sealedGrant) {
      const { name, opened } = sealedGrant;
      if (!opened) {
        console.error(`[oauth/token] sealed ${name} rejected: cannot be opened`);
        res.status(400).json({ error: 'invalid_grant', error_description: `${name} is invalid` });
        return;
      }
      if (clientId && registrationId !== opened.registrationId) {
        console.error(`[oauth/token] sealed ${name} of tenant client ${opened.registrationId} presented by another client_id`);
        res.status(400).json({ error: 'invalid_grant', error_description: `${name} was issued to another client` });
        return;
      }
      registrationId = opened.registrationId;
      if ('code' in opened) code = opened.code;
      else refreshToken = opened.refreshToken;
    }
    let boundTenantId: string | null = null;
    if (registrationId) {
      const client = await lookupTenantClient(registrationId);
      if (client === 'unavailable') {
        res.status(503).json({ error: 'temporarily_unavailable', error_description: 'client registration could not be checked — retry shortly' });
        return;
      }
      if (!client) {
        console.error(`[oauth/token] tenant client ${registrationId}: unknown, disabled or feature off`);
        res.status(400).json({ error: 'invalid_client', error_description: 'client registration is unknown or disabled' });
        return;
      }
      boundTenantId = client.tenantId;
    }
    const authority = boundTenantId ? tenantAuthority(boundTenantId) : AUTHORITY;

    // Build form body for Entra ID token endpoint
    const body = new URLSearchParams();

    body.set('client_id', CLIENT_ID);
    if (CLIENT_SECRET) body.set('client_secret', CLIENT_SECRET);
    body.set('redirect_uri', `${baseUrl}/oauth/callback`);

    body.set('grant_type', grantType);
    if (code) body.set('code', code);
    if (refreshToken) body.set('refresh_token', refreshToken);
    if (codeVerifier) body.set('code_verifier', codeVerifier);
    // Always use server-defined SCOPES (see authorize endpoint comment)
    body.set('scope', SCOPES);

    try {
      const tokenResponse = await fetch(`${authority}/oauth2/v2.0/token`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
        body: body.toString(),
        // Bounded outbound budget — covers headers AND body consumption below.
        // Without it, undici's ~300 s defaults let a hung Entra endpoint pin a
        // socket and an Express handler for 5 minutes per request.
        signal: AbortSignal.timeout(ENTRA_TOKEN_TIMEOUT_MS),
      });

      const data = await tokenResponse.json();
      if (tokenResponse.status !== 200) {
        // Log only stable identifiers — never the full body. error_description
        // can carry user/tenant details, and a full dump would also capture any
        // token material Entra chooses to include in edge-case errors. The
        // correlation_id is what Microsoft support needs to trace the request.
        const err = (typeof data === 'object' && data !== null ? data : {}) as Record<string, unknown>;
        const codes = Array.isArray(err.error_codes) ? err.error_codes.join(',') : err.error_codes;
        console.error(
          `[oauth/token] Entra error: status=${tokenResponse.status} ` +
          `error=${sanitizeForLog(err.error)} error_codes=${sanitizeForLog(codes)} ` +
          `correlation_id=${sanitizeForLog(err.correlation_id)}`,
        );
      }
      if (tokenResponse.status === 200 && boundTenantId) {
        // The authority already confines the sign-in; this is the second half of the binding. The token
        // comes straight from Entra over TLS, so its claims can be read without a signature check here.
        const accessToken = typeof data?.access_token === 'string' ? data.access_token : '';
        const tid = extractTokenClaims(accessToken)?.tid?.toLowerCase();
        if (tid !== boundTenantId) {
          console.error(`[oauth/token] tenant client ${registrationId}: token tid=${sanitizeForLog(tid ?? '(none)')} is not the registration's tenant — discarded`);
          res.status(400).json({ error: 'invalid_grant', error_description: 'the token was issued for another organization than this client registration' });
          return;
        }
        // Never hand a tenant-bound client the raw Entra refresh token. A raw token it still holds from
        // before sealing existed is accepted above and comes back sealed, so clients migrate on refresh.
        if (typeof data.refresh_token === 'string' && registrationId) {
          data.refresh_token = await sealRefreshToken(OAUTH_REFRESH_ENVELOPE_KEY, data.refresh_token, registrationId);
        }
      }
      res.status(tokenResponse.status).json(tokenResponse.status === 200 ? data : sanitizeTokenErrorBody(data));
    } catch (err) {
      // AbortSignal.timeout() rejects with a DOMException named 'TimeoutError'
      // (see error-handler.ts) — report that as 504 so a stalled identity
      // provider is distinguishable from a hard exchange failure (502).
      if (err instanceof Error && err.name === 'TimeoutError') {
        console.error(`[oauth/token] Entra token endpoint timed out after ${ENTRA_TOKEN_TIMEOUT_MS}ms`);
        res.status(504).json({
          error: 'token_exchange_timeout',
          error_description: 'Identity provider did not respond in time',
        });
        return;
      }
      console.error('[oauth] Token exchange failed:', err);
      res.status(502).json({ error: 'token_exchange_failed', error_description: 'Failed to exchange token with identity provider' });
    }
  });

  return router;
}
