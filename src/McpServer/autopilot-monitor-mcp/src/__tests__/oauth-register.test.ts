/**
 * Endpoint tests for the OAuth proxy router (review finding tests-5).
 *
 * The file header of security-guards.test.ts claims /oauth/register + PKCE-S256
 * enforcement are covered, but those tests only assert constant magnitudes (F2)
 * and signState/verifyState (F4) — never the route handlers themselves. This
 * suite closes that gap by mounting createOAuthRouter() on an ephemeral Express
 * server and exercising the actual request paths.
 *
 * No external network is reached: every asserted path returns before the proxy
 * would call Entra ID (the /oauth/authorize success case yields a 302 we read
 * with redirect:'manual'; the token error case returns before fetch).
 */
import { describe, it, expect, beforeAll, afterAll, afterEach, vi } from 'vitest';
import express from 'express';
import type { Server } from 'node:http';
import type { AddressInfo } from 'node:net';

// createOAuthRouter() throws at import unless the Entra client id is present.
process.env.AUTOPILOT_ENTRA_CLIENT_ID ??= '00000000-0000-0000-0000-000000000000';
// The /oauth/* routes now carry per-source-IP throttles (read at module init).
// This suite fires far more than the production budgets from one loopback IP
// within a minute, so pin them out of the way — the limiter itself is covered
// by oauth-rate-limit.test.ts with tiny pinned budgets in its own module.
process.env.MCP_OAUTH_RATE_LIMIT_PER_MINUTE = '100000';
process.env.MCP_OAUTH_TOKEN_RATE_LIMIT_PER_MINUTE = '100000';
const oauth = await import('../oauth.js');
const { createOAuthRouter, signClientId, verifyClientId, signState, redirectUriMatches, MAX_REDIRECT_URIS_PER_CLIENT, MAX_REDIRECT_URI_LENGTH, MAX_CLIENT_NAME_LENGTH } = oauth;
const { confirmedState, openPage, pressContinue } = await import('./sign-in-page.js');

let server: Server;
let baseUrl: string;

beforeAll(async () => {
  const app = express();
  app.use(express.json());
  app.use(express.urlencoded({ extended: true }));
  app.use(createOAuthRouter());
  await new Promise<void>((resolve) => {
    server = app.listen(0, '127.0.0.1', () => resolve());
  });
  const { port } = server.address() as AddressInfo;
  baseUrl = `http://127.0.0.1:${port}`;
});

afterAll(async () => {
  await new Promise<void>((resolve) => server.close(() => resolve()));
});

async function register(body: unknown) {
  const res = await fetch(`${baseUrl}/oauth/register`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
  const json = await res.json().catch(() => ({}));
  return { status: res.status, json: json as Record<string, unknown> };
}

/** The JSON log lines of one type the server writes while `run` executes (the server runs in this process). */
async function loggedLines(type: string, run: () => Promise<unknown>): Promise<Record<string, string>[]> {
  const spy = vi.spyOn(console, 'error').mockImplementation(() => {});
  try {
    await run();
    return spy.mock.calls
      .map((call) => String(call[0]))
      .filter((line) => line.startsWith(`{"type":"${type}"`))
      .map((line) => JSON.parse(line) as Record<string, string>);
  } finally {
    spy.mockRestore();
  }
}

const CURSOR_WEB = 'https://www.cursor.com/agents/mcp/oauth/callback';
const CHALLENGE = 'E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM';
/** Characters RFC 6749 §5.2 allows in an error_description. */
const ERROR_DESCRIPTION_CHARS = /^[\x20-\x21\x23-\x5B\x5D-\x7E]+$/;

describe('/.well-known/oauth-protected-resource — RFC 9728 resource identifier', () => {
  it('serves the path-specific location with resource = <base>/mcp', async () => {
    const res = await fetch(`${baseUrl}/.well-known/oauth-protected-resource/mcp`);
    expect(res.status).toBe(200);
    const json = (await res.json()) as Record<string, unknown>;
    // resource MUST equal the MCP endpoint URL the client connects to, or strict
    // clients (VS Code) reject the metadata and never start the auth flow.
    expect(json.resource).toBe(`${baseUrl}/mcp`);
    expect(json.authorization_servers).toEqual([baseUrl]);
  });

  it('serves the bare location with the same resource value (lenient-client fallback)', async () => {
    const res = await fetch(`${baseUrl}/.well-known/oauth-protected-resource`);
    expect(res.status).toBe(200);
    expect(((await res.json()) as Record<string, unknown>).resource).toBe(`${baseUrl}/mcp`);
  });
});

describe('/.well-known/oauth-authorization-server — RFC 8414 metadata', () => {
  it('advertises RFC 9207 iss support with issuer matching the callback iss value', async () => {
    const res = await fetch(`${baseUrl}/.well-known/oauth-authorization-server`);
    expect(res.status).toBe(200);
    const json = (await res.json()) as Record<string, unknown>;
    // The /oauth/callback redirect stamps iss=<public base URL>; clients
    // validate that against this issuer, so the two must agree.
    expect(json.issuer).toBe(baseUrl);
    expect(json.authorization_response_iss_parameter_supported).toBe(true);
  });

  it('advertises public clients only, so clients never pick a secret-based token auth method', async () => {
    const res = await fetch(`${baseUrl}/.well-known/oauth-authorization-server`);
    const json = (await res.json()) as Record<string, unknown>;
    expect(json.token_endpoint_auth_methods_supported).toEqual(['none']);
  });
});

describe('/oauth/register — dynamic client registration (RFC 7591)', () => {
  it('registers a client with a loopback redirect_uri and returns a client_id', async () => {
    const { status, json } = await register({
      client_name: 'Claude Code',
      redirect_uris: ['http://localhost:54321/callback'],
    });
    expect(status).toBe(201);
    expect(typeof json.client_id).toBe('string');
    expect(json.redirect_uris).toEqual(['http://localhost:54321/callback']);
    // RFC 7591 default for a public client.
    expect(json.token_endpoint_auth_method).toBe('none');
  });

  it('answers a requested secret-based auth method with none and issues no secret', async () => {
    // A self-hosted client following the RFC 8414 default registers with client_secret_basic;
    // echoing it back made the client demand a secret at the token endpoint.
    const { status, json } = await register({
      client_name: 'Self-hosted client',
      redirect_uris: ['http://localhost:3080/api/mcp/example/oauth/callback'],
      token_endpoint_auth_method: 'client_secret_basic',
    });
    expect(status).toBe(201);
    expect(json.token_endpoint_auth_method).toBe('none');
    expect(json.client_secret).toBeUndefined();
  });

  it('registers a VS Code client (loopback + vscode.dev redirect) — GitHub Copilot DCR', async () => {
    const { status, json } = await register({
      client_name: 'Visual Studio Code',
      redirect_uris: ['http://127.0.0.1:33418', 'https://vscode.dev/redirect'],
    });
    expect(status).toBe(201);
    expect(json.redirect_uris).toEqual(['http://127.0.0.1:33418', 'https://vscode.dev/redirect']);
  });

  it('registers a VS Code Insiders client (insiders.vscode.dev redirect)', async () => {
    const { status } = await register({
      client_name: 'Visual Studio Code - Insiders',
      redirect_uris: ['http://127.0.0.1:33418', 'https://insiders.vscode.dev/redirect'],
    });
    expect(status).toBe(201);
  });

  it('rejects a hostile redirect_uri host (allowlist defense-in-depth)', async () => {
    let result: Awaited<ReturnType<typeof register>> | undefined;
    const lines = await loggedLines('oauth_redirect_refused', async () => {
      result = await register({
        client_name: 'evil',
        redirect_uris: ['https://attacker.tld/cb?state=secret'],
      });
    });
    expect(result?.status).toBe(400);
    expect(result?.json.error).toBe('invalid_redirect_uri');
    // The line names the refused target (host and path) and the client, so the operator can judge
    // the request of an AI client nobody listed yet — and never the query.
    expect(lines).toEqual([
      { type: 'oauth_redirect_refused', stage: 'register', host: 'attacker.tld', path: '/cb', client: 'evil', reason: 'host' },
    ]);
  });

  it('writes one refusal line per refused address', async () => {
    const lines = await loggedLines('oauth_redirect_refused', () => register({
      client_name: 'two',
      redirect_uris: ['https://one.example.com/cb', 'http://localhost:1234/cb', 'https://vscode.dev/redirect?quality=stable'],
    }));
    expect(lines.map((l) => `${l.host} ${l.reason}`)).toEqual(['one.example.com host', 'vscode.dev query']);
  });

  it('tells the user of an unknown AI client who to ask, in characters RFC 6749 allows', async () => {
    const { json } = await register({ client_name: 'New assistant', redirect_uris: ['https://assistant.example.com/oauth/callback'] });
    const text = String(json.error_description);
    expect(text).toBe(
      'This AI client cannot sign in to Autopilot Monitor yet (callback host: assistant.example.com). ' +
      'Tell us at https://github.com/okieselbach/AutopilotMonitor/issues/new?template=ai-client.yml ' +
      'or with Send feedback in the portal. ' +
      'Details: https://docs.autopilotmonitor.com/integrations/ai-integration-mcp#supported-ai-clients',
    );
    expect(text).toMatch(ERROR_DESCRIPTION_CHARS);
  });

  it('names the callback host only when it is plainly a host name', async () => {
    // A valid https host can carry characters no host name has. Such a host reaches neither the
    // text nor the log line; the refusal itself is still counted.
    let result: Awaited<ReturnType<typeof register>> | undefined;
    const lines = await loggedLines('oauth_redirect_refused', async () => {
      result = await register({ client_name: 'x', redirect_uris: ["https://ex'ample.test/cb"] });
    });
    const text = String(result?.json.error_description);
    expect(text).toContain('This AI client cannot sign in to Autopilot Monitor yet. Tell us at');
    expect(text).not.toContain('callback host');
    expect(text).toMatch(ERROR_DESCRIPTION_CHARS);
    expect(lines.map((l) => [l.host, l.path, l.reason])).toEqual([['', '', 'host']]);
  });

  it('keeps the path of a refusal line to plain characters', async () => {
    const lines = await loggedLines('oauth_redirect_refused', () =>
      register({ client_name: 'x', redirect_uris: ["https://assistant.example.com/cb/it's;here|now"] }));
    expect(lines.map((l) => `${l.host}${l.path}`)).toEqual(['assistant.example.com/cb/it_s_here_now']);
  });

  it('answers a listed callback in the wrong shape with the reason, not with the invitation', async () => {
    const cases: [string, RegExp][] = [
      ['https://vscode.dev/redirect?quality=stable', /accepted only without a query/],
      ['https://vscode.dev:8443/redirect', /accepted only without a port/],
    ];
    for (const [uri, expected] of cases) {
      const { status, json } = await register({ client_name: 'x', redirect_uris: [uri] });
      expect(status).toBe(400);
      expect(String(json.error_description)).toMatch(expected);
      expect(String(json.error_description)).not.toContain('cannot sign in');
      expect(String(json.error_description)).toMatch(ERROR_DESCRIPTION_CHARS);
    }
  });

  it('invites a client that redirects to a URL scheme of its own, without naming a host', async () => {
    const { status, json } = await register({ client_name: 'x', redirect_uris: ['cursor://anysphere.cursor-mcp/oauth/callback'] });
    expect(status).toBe(400);
    expect(String(json.error_description)).toContain('This AI client cannot sign in to Autopilot Monitor yet. Tell us at');
    expect(String(json.error_description)).not.toContain('callback host');
  });

  it('takes a client_name that is no string as unknown, never as a server error', async () => {
    for (const client_name of [{ toString: 1 }, ['a'], 5, null, '']) {
      const registered = await register({ client_name, redirect_uris: ['http://localhost:8787/callback'] });
      expect(registered.status, JSON.stringify(client_name)).toBe(201);
      expect(registered.json.client_name).toBe('unknown');
      expect(verifyClientId(String(registered.json.client_id))?.name).toBe('unknown');
      const refused = await register({ client_name, redirect_uris: ['https://assistant.example.com/cb'] });
      expect(refused.status, JSON.stringify(client_name)).toBe(400);
    }
  });

  it('answers a malformed address with what is wrong with it, not with the invitation', async () => {
    for (const uri of ['http://localhost:1234/cb#', 'https://user@claude.ai/api/mcp/auth_callback', 'nonsense']) {
      const { status, json } = await register({ client_name: 'x', redirect_uris: [uri] });
      expect(status).toBe(400);
      expect(String(json.error_description)).toMatch(/absolute http\(s\) URL without userinfo and without a fragment/);
      expect(String(json.error_description)).toMatch(ERROR_DESCRIPTION_CHARS);
    }
  });

  it('rejects more than MAX_REDIRECT_URIS_PER_CLIENT redirect_uris', async () => {
    const uris = Array.from({ length: MAX_REDIRECT_URIS_PER_CLIENT + 1 }, (_, i) => `http://localhost:${1000 + i}/cb`);
    const { status, json } = await register({ client_name: 'greedy', redirect_uris: uris });
    expect(status).toBe(400);
    expect(json.error).toBe('invalid_redirect_uri');
  });

  it('rejects an oversized redirect_uri', async () => {
    const huge = `http://localhost:1/${'a'.repeat(MAX_REDIRECT_URI_LENGTH + 1)}`;
    const { status, json } = await register({ client_name: 'x', redirect_uris: [huge] });
    expect(status).toBe(400);
    expect(json.error).toBe('invalid_redirect_uri');
  });

  it('rejects an over-long client_name', async () => {
    const { status, json } = await register({
      client_name: 'n'.repeat(MAX_CLIENT_NAME_LENGTH + 1),
      redirect_uris: ['http://localhost:1/cb'],
    });
    expect(status).toBe(400);
    expect(json.error).toBe('invalid_client_metadata');
  });

  it('returns a stateless signed client_id that verifies back to its redirect_uris', async () => {
    const uris = ['http://127.0.0.1:33418/', 'https://vscode.dev/redirect'];
    const { json } = await register({ client_name: 'Visual Studio Code', redirect_uris: uris });
    const clientId = json.client_id as string;
    // Format is `base64url(payload).hmac` — not an opaque UUID.
    expect(clientId).toContain('.');
    const verified = verifyClientId(clientId);
    expect(verified).not.toBeNull();
    expect(verified?.redirectUris).toEqual(uris);
    expect(verified?.typ).toBe('client');
  });
});

describe('signClientId / verifyClientId — stateless client registry', () => {
  it('round-trips redirect_uris through a signed token', () => {
    const token = signClientId(['http://127.0.0.1:1/cb'], 'x');
    expect(verifyClientId(token)?.redirectUris).toEqual(['http://127.0.0.1:1/cb']);
  });

  it('rejects a tampered payload (signature no longer matches)', () => {
    const token = signClientId(['http://127.0.0.1:1/cb'], 'x');
    const [, sig] = token.split('.');
    const forgedBody = Buffer.from(
      JSON.stringify({ typ: 'client', redirectUris: ['http://127.0.0.1:6666/'], name: 'evil', iat: 0 }),
      'utf-8',
    ).toString('base64url');
    expect(verifyClientId(`${forgedBody}.${sig}`)).toBeNull();
  });

  it('rejects a random / opaque client_id (no valid signature)', () => {
    expect(verifyClientId('00000000-dead-beef-0000-000000000000')).toBeNull();
    expect(verifyClientId('not.a.token')).toBeNull();
    expect(verifyClientId('')).toBeNull();
  });
});

describe('redirectUriMatches — RFC 8252 redirect binding', () => {
  it('matches across a trailing-slash difference', () => {
    expect(redirectUriMatches(['http://127.0.0.1:33418'], 'http://127.0.0.1:33418/')).toBe(true);
    expect(redirectUriMatches(['http://127.0.0.1:33418/'], 'http://127.0.0.1:33418')).toBe(true);
  });

  it('matches any loopback port (localhost and 127.0.0.1)', () => {
    expect(redirectUriMatches(['http://127.0.0.1:33418/'], 'http://127.0.0.1:51999/')).toBe(true);
    expect(redirectUriMatches(['http://localhost:1/cb'], 'http://localhost:65000/cb')).toBe(true);
  });

  it('still requires the path to match for loopback', () => {
    expect(redirectUriMatches(['http://127.0.0.1:1/cb'], 'http://127.0.0.1:2/other')).toBe(false);
  });

  it('does NOT ignore the port for non-loopback hosts', () => {
    expect(redirectUriMatches(['https://vscode.dev/redirect'], 'https://vscode.dev/redirect')).toBe(true);
    expect(redirectUriMatches(['https://vscode.dev:443/redirect'], 'https://vscode.dev:8443/redirect')).toBe(false);
  });

  it('returns false for an unparseable requested uri', () => {
    expect(redirectUriMatches(['http://127.0.0.1:1/cb'], 'not a url')).toBe(false);
  });

  it('never matches a requested uri with a fragment, an empty one included', () => {
    // Canonicalization drops the fragment; the callback would append its parameters behind it.
    expect(redirectUriMatches(['https://chat.contoso.example/cb'], 'https://chat.contoso.example/cb#')).toBe(false);
    expect(redirectUriMatches(['https://chat.contoso.example/cb'], 'https://chat.contoso.example/cb#x')).toBe(false);
    expect(redirectUriMatches(['https://chat.contoso.example/cb'], 'https://chat.contoso.example/cb')).toBe(true);
  });
});

describe('/oauth/authorize — PKCE S256 enforcement', () => {
  const authorizeUrl = (query: Record<string, string>) =>
    `${baseUrl}/oauth/authorize?${new URLSearchParams({ resource: `${baseUrl}/mcp`, ...query })}`;
  const authorize = (query: Record<string, string>) => fetch(authorizeUrl(query), { redirect: 'manual' });
  const authorizePage = (query: Record<string, string>) => openPage(authorizeUrl(query));

  it('rejects a request with no code_challenge (PKCE mandatory)', async () => {
    const res = await authorize({ redirect_uri: 'http://localhost:1/cb' });
    expect(res.status).toBe(400);
    const json = (await res.json()) as Record<string, unknown>;
    expect(json.error).toBe('invalid_request');
    expect(String(json.error_description)).toMatch(/code_challenge is required/);
  });

  it('rejects a downgrade to code_challenge_method=plain', async () => {
    const res = await authorize({
      redirect_uri: 'http://localhost:1/cb',
      code_challenge: 'abc123',
      code_challenge_method: 'plain',
    });
    expect(res.status).toBe(400);
    const json = (await res.json()) as Record<string, unknown>;
    expect(String(json.error_description)).toMatch(/must be S256/);
  });

  it('rejects a missing redirect_uri', async () => {
    const res = await authorize({ code_challenge: 'abc123' });
    expect(res.status).toBe(400);
  });

  it('rejects a forged / unsigned client_id with invalid_client (fail closed)', async () => {
    // A signed client_id is verifiable on any replica, so an unverifiable one
    // is genuinely bogus — fail closed rather than fall back to a weaker gate.
    const res = await authorize({
      client_id: '00000000-dead-beef-0000-000000000000',
      redirect_uri: 'http://127.0.0.1:33418/',
      code_challenge: 'E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM',
      code_challenge_method: 'S256',
    });
    expect(res.status).toBe(400);
    expect(((await res.json()) as Record<string, unknown>).error).toBe('invalid_client');
  });

  it('rejects a valid client_id whose registered list omits the redirect_uri (path differs)', async () => {
    // Port is loopback-agnostic, but the PATH must still match — a different
    // path is a genuine mismatch and must be refused.
    const clientId = signClientId(['http://127.0.0.1:33418/cb'], 'vscode');
    const res = await authorize({
      client_id: clientId,
      redirect_uri: 'http://127.0.0.1:9999/evil',
      code_challenge: 'E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM',
      code_challenge_method: 'S256',
    });
    expect(res.status).toBe(400);
    expect(((await res.json()) as Record<string, unknown>).error).toBe('invalid_request');
  });

  it('takes a valid S256 request (signed client_id, matching redirect_uri) over the page to Entra', async () => {
    const clientId = signClientId(['http://localhost:54321/cb'], 'cc');
    const page = await authorizePage({
      client_id: clientId,
      redirect_uri: 'http://localhost:54321/cb',
      code_challenge: 'E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM',
      code_challenge_method: 'S256',
      state: 'client-state',
    });
    expect(page.status).toBe(200);
    const res = await pressContinue(baseUrl, page.ticket, page.cookie);
    expect(res.status).toBe(303);
    const location = res.headers.get('location') ?? '';
    expect(location).toContain('login.microsoftonline.com');
    expect(location).toContain('code_challenge_method=S256');
    // The client's challenge is forwarded unchanged.
    expect(location).toContain('E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM');
    // Force the account picker so a wrong default-browser SSO session can't be
    // silently reused.
    expect(location).toContain('prompt=select_account');
  });

  it('accepts a trailing-slash variant of the registered loopback redirect (VS Code repro)', async () => {
    // VS Code registers the loopback URI without a trailing slash but authorizes
    // with the normalized form — must match, or the flow stalls at "Waiting for
    // initialize". (Reproduced live against the deployed server.)
    const clientId = signClientId(['http://127.0.0.1:33418', 'https://vscode.dev/redirect'], 'Visual Studio Code');
    const page = await authorizePage({
      client_id: clientId,
      redirect_uri: 'http://127.0.0.1:33418/',
      code_challenge: 'E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM',
      code_challenge_method: 'S256',
    });
    expect(page.status).toBe(200);
    expect(page.ticket).not.toBe('');
  });

  it('accepts a different ephemeral loopback port (RFC 8252 §7.3)', async () => {
    const clientId = signClientId(['http://127.0.0.1:33418/'], 'cli');
    const page = await authorizePage({
      client_id: clientId,
      redirect_uri: 'http://127.0.0.1:51999/', // fresh port, not the registered one
      code_challenge: 'E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM',
      code_challenge_method: 'S256',
    });
    expect(page.status).toBe(200);
    expect(page.cancel).toMatch(/^http:\/\/127\.0\.0\.1:51999\/\?/);
  });

  it('rejects a request with no client_id (client_id is mandatory)', async () => {
    const res = await authorize({
      redirect_uri: 'http://127.0.0.1:33418/',
      code_challenge: 'E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM',
      code_challenge_method: 'S256',
    });
    expect(res.status).toBe(400);
    const json = (await res.json()) as Record<string, unknown>;
    expect(json.error).toBe('invalid_request');
    expect(String(json.error_description)).toMatch(/client_id is required/);
  });
});

describe('/oauth/register — Cursor / Grok Build web callback', () => {
  it('registers the web callback on its own', async () => {
    const { status, json } = await register({ client_name: 'Cursor', redirect_uris: [CURSOR_WEB], token_endpoint_auth_method: 'none' });
    expect(status).toBe(201);
    expect(json.redirect_uris).toEqual([CURSOR_WEB]);
  });

  it('refuses the web callback next to a loopback address — the desktop app stays on loopback', async () => {
    let result: Awaited<ReturnType<typeof register>> | undefined;
    const lines = await loggedLines('oauth_redirect_refused', async () => {
      result = await register({ client_name: 'Cursor', redirect_uris: ['http://localhost:8787/callback', CURSOR_WEB] });
    });
    expect(result?.status).toBe(400);
    expect(result?.json.error).toBe('invalid_redirect_uri');
    expect(String(result?.json.error_description)).toMatch(/only as the single redirect_uri of a registration/);
    // `mixed` is no unknown AI client: the reader that looks for new clients takes reason `host` only.
    expect(lines).toEqual([
      { type: 'oauth_redirect_refused', stage: 'register', host: 'www.cursor.com', path: '/agents/mcp/oauth/callback', client: 'Cursor', reason: 'mixed' },
    ]);
    // The loopback address alone is then registered as it always was.
    expect((await register({ client_name: 'Cursor', redirect_uris: ['http://localhost:8787/callback'] })).status).toBe(201);
  });

  it('refuses the web callback next to another list entry', async () => {
    const { status } = await register({ client_name: 'x', redirect_uris: [CURSOR_WEB, 'https://vscode.dev/redirect'] });
    expect(status).toBe(400);
  });

  it('refuses the web callback listed twice: it is accepted as the single redirect_uri only', async () => {
    const { status, json } = await register({ client_name: 'x', redirect_uris: [CURSOR_WEB, `${CURSOR_WEB}/`] });
    expect(status).toBe(400);
    expect(String(json.error_description)).toMatch(/only as the single redirect_uri of a registration/);
  });

  it('leaves the other list entries registrable next to loopback (VS Code)', async () => {
    const { status } = await register({ client_name: 'Visual Studio Code', redirect_uris: ['http://127.0.0.1:33418', 'https://vscode.dev/redirect'] });
    expect(status).toBe(201);
  });

  it('refuses the bot callback of the same host as an unknown address', async () => {
    const lines = await loggedLines('oauth_redirect_refused', () =>
      register({ client_name: 'Cursor', redirect_uris: ['https://www.cursor.com/bot/mcp/oauth/callback'] }));
    expect(lines.map((l) => `${l.host}${l.path} ${l.reason}`)).toEqual(['www.cursor.com/bot/mcp/oauth/callback host']);
  });
});

describe('/oauth/authorize — resource (RFC 8707)', () => {
  const LOOPBACK = 'http://localhost:54321/cb';

  /** GET /oauth/authorize; `resource` may repeat. */
  async function authorize(redirectUri: string, resource: string[], clientName = 'client') {
    const q = new URLSearchParams({
      client_id: signClientId([redirectUri], clientName),
      redirect_uri: redirectUri,
      code_challenge: CHALLENGE,
      code_challenge_method: 'S256',
      state: 's',
    });
    for (const value of resource) q.append('resource', value);
    const page = await openPage(`${baseUrl}/oauth/authorize?${q}`);
    // Admitted is the confirmation page, for a loopback address and for one on the web.
    const json = page.status === 200 ? {} : (JSON.parse(page.html) as Record<string, unknown>);
    return { ...page, location: page.headers.get('location'), json };
  }

  it('admits a sign-in that names this server, compared by origin', async () => {
    for (const resource of [[`${baseUrl}/mcp`], [baseUrl], [`${baseUrl}/`], [`${baseUrl}/mcp`, baseUrl]]) {
      const res = await authorize(LOOPBACK, resource);
      expect(res.status).toBe(200);
      const entra = new URL((await pressContinue(baseUrl, res.ticket, res.cookie)).headers.get('location')!);
      expect(entra.host).toBe('login.microsoftonline.com');
      // The parameter is checked here and never forwarded: Entra's v2 endpoint takes scopes.
      expect(entra.searchParams.has('resource')).toBe(false);
    }
  });

  it('refuses a sign-in for another server with invalid_target, without a redirect', async () => {
    let res: Awaited<ReturnType<typeof authorize>> | undefined;
    const lines = await loggedLines('oauth_resource_refused', async () => {
      res = await authorize(LOOPBACK, ['https://mcp.rogue.example/mcp'], 'Honest client');
    });
    expect(res?.status).toBe(400);
    expect(res?.location).toBeNull();
    expect(res?.json.error).toBe('invalid_target');
    expect(String(res?.json.error_description)).toMatch(ERROR_DESCRIPTION_CHARS);
    expect(lines).toEqual([
      { type: 'oauth_resource_refused', stage: 'authorize', resourceHost: 'mcp.rogue.example', client: 'Honest client', reason: 'foreign' },
    ]);
  });

  it('refuses when one of several values names another server, wherever it stands', async () => {
    for (const resource of [[`${baseUrl}/mcp`, 'https://mcp.rogue.example/mcp'], ['https://mcp.rogue.example/mcp', `${baseUrl}/mcp`]]) {
      const res = await authorize(LOOPBACK, resource);
      expect(res.status).toBe(400);
      expect(res.json.error).toBe('invalid_target');
    }
  });

  it('names the address it expects in the refusal', async () => {
    const res = await authorize(LOOPBACK, ['https://mcp.rogue.example/mcp']);
    expect(String(res.json.error_description)).toContain(`issues tokens for ${baseUrl}/mcp only`);
  });

  it('reads the value strictly: what another parser could take for another host is foreign', async () => {
    const own = new URL(baseUrl);
    const values = [
      `${baseUrl}\\@mcp.rogue.example/mcp`, // a backslash is a slash here and userinfo elsewhere
      `http://user@${own.host}/mcp`, // userinfo
      `${baseUrl}/mcp#fragment`, // RFC 8707 §2: no fragment
      ` ${baseUrl}/mcp`, // leading space
      `${baseUrl}/mc\tp`, // a tab the URL parser would drop
      `blob:${baseUrl}/5f0b`, // carries this origin and is no server
    ];
    for (const resource of values) {
      const res = await authorize(LOOPBACK, [resource]);
      expect(res.status, JSON.stringify(resource)).toBe(400);
      expect(res.json.error).toBe('invalid_target');
    }
  });

  it('admits its own address whatever the case of the scheme', async () => {
    const res = await authorize(LOOPBACK, [`${baseUrl.replace('http://', 'HTTP://')}/mcp`]);
    expect(res.status).toBe(200);
  });

  it('refuses the same host under another scheme or port, and a value that is no URL', async () => {
    const own = new URL(baseUrl);
    for (const resource of [`https://${own.host}/mcp`, `http://${own.hostname}:1/mcp`, 'mcp', 'urn:example:mcp']) {
      const res = await authorize(LOOPBACK, [resource]);
      expect(res.status, resource).toBe(400);
      expect(res.json.error).toBe('invalid_target');
    }
  });

  it('refuses a sign-in without resource over loopback and every vendor callback, before the page and Entra', async () => {
    // The vendors' documented callbacks, as their clients send them.
    const vendorCallbacks = [
      'https://claude.ai/api/mcp/auth_callback',
      'https://claude.com/api/mcp/auth_callback',
      'https://chatgpt.com/connector_platform_oauth_redirect',
      'https://vscode.dev/redirect',
      'https://insiders.vscode.dev/redirect',
      CURSOR_WEB,
    ];
    for (const redirectUri of [LOOPBACK, ...vendorCallbacks]) {
      for (const resource of [[], ['']]) {
        let missing: Awaited<ReturnType<typeof authorize>> | undefined;
        const lines = await loggedLines('oauth_resource_refused', async () => {
          missing = await authorize(redirectUri, resource, 'Some client');
        });
        expect(missing?.status, redirectUri).toBe(400);
        expect(missing?.location).toBeNull();
        expect(missing?.json.error).toBe('invalid_target');
        expect(String(missing?.json.error_description)).toMatch(/resource is required for this client/);
        expect(lines).toEqual([
          { type: 'oauth_resource_refused', stage: 'authorize', resourceHost: '', client: 'Some client', reason: 'missing' },
        ]);
      }
      // The same sign-in naming this server goes on to the page.
      expect((await authorize(redirectUri, [`${baseUrl}/mcp`])).status, redirectUri).toBe(200);
    }
  });

  it('refuses a sign-in without resource over an address the operator added', async () => {
    vi.resetModules();
    vi.stubEnv('MCP_ALLOWED_REDIRECT_HOSTS', 'assistant.operator.example/oauth/callback');
    const operator = await import('../oauth.js');
    const app = express();
    app.use(operator.createOAuthRouter());
    const listening = app.listen(0, '127.0.0.1');
    await new Promise<void>((resolve) => listening.once('listening', resolve));
    try {
      const own = `http://127.0.0.1:${(listening.address() as AddressInfo).port}`;
      const callback = 'https://assistant.operator.example/oauth/callback';
      const ask = (resource: string[]) => {
        const q = new URLSearchParams({
          client_id: operator.signClientId([callback], 'Operator client'), redirect_uri: callback, code_challenge: CHALLENGE, code_challenge_method: 'S256',
        });
        for (const value of resource) q.append('resource', value);
        return fetch(`${own}/oauth/authorize?${q}`, { redirect: 'manual' });
      };
      const missing = await ask([]);
      expect(missing.status).toBe(400);
      expect(((await missing.json()) as Record<string, unknown>).error).toBe('invalid_target');
      expect((await ask([`${own}/mcp`])).status).toBe(200);
    } finally {
      await new Promise<void>((resolve) => listening.close(() => resolve()));
      vi.unstubAllEnvs();
    }
  });
});

describe('/oauth/authorize — redirect list refusal and sign-in line', () => {
  function authorizeUrl(clientId: string, redirectUri: string, extra: Record<string, string> = {}) {
    const q = new URLSearchParams({
      client_id: clientId, redirect_uri: redirectUri, code_challenge: CHALLENGE, code_challenge_method: 'S256', resource: `${baseUrl}/mcp`, ...extra,
    });
    return `${baseUrl}/oauth/authorize?${q}`;
  }

  it('refuses an address on no list with the invitation and one refusal line', async () => {
    // A signed client id cannot carry such an address (registration refuses it), so the line can only
    // name what the id says about the client: nothing is fetched or resolved for a refused address.
    const uri = 'https://assistant.example.com/oauth/callback';
    let res: Response | undefined;
    const lines = await loggedLines('oauth_redirect_refused', async () => {
      res = await fetch(authorizeUrl(signClientId([uri], 'New assistant'), `${uri}?session=secret`), { redirect: 'manual' });
    });
    expect(res?.status).toBe(400);
    const json = (await res!.json()) as Record<string, unknown>;
    expect(json.error).toBe('invalid_request');
    expect(String(json.error_description)).toContain('(callback host: assistant.example.com)');
    expect(lines).toEqual([
      { type: 'oauth_redirect_refused', stage: 'authorize', host: 'assistant.example.com', path: '/oauth/callback', client: 'New assistant', reason: 'host' },
    ]);
  });

  it.each(['client_id', 'redirect_uri', 'state', 'code_challenge', 'code_challenge_method'])(
    'refuses a repeated %s instead of guessing which value counts',
    async (name) => {
      const clientId = signClientId(['http://localhost:54321/cb'], 'cc');
      const url = new URL(authorizeUrl(clientId, 'http://localhost:54321/cb', { state: 's' }));
      // The second value is the first one again: nothing but the repetition is wrong with the request.
      url.searchParams.append(name, url.searchParams.get(name)!);
      const res = await fetch(url, { redirect: 'manual' });
      expect(res.status).toBe(400);
      const json = (await res.json()) as Record<string, unknown>;
      expect(json.error).toBe('invalid_request');
      expect(String(json.error_description)).toContain(`${name} must be sent once`);
    },
  );

  it('writes one sign-in line for a loopback client: who, where to, and the resource state', async () => {
    const clientId = signClientId(['http://localhost:54321/cb'], 'Claude Code');
    const lines = await loggedLines('oauth_sign_in', () =>
      fetch(authorizeUrl(clientId, 'http://localhost:54321/cb'), { redirect: 'manual' }));
    expect(lines).toEqual([
      { type: 'oauth_sign_in', stage: 'authorize', clientType: 'dcr', client: 'Claude Code', target: 'loopback', host: 'localhost', path: '/cb', resource: 'own', page: 'shown' },
    ]);
  });

  it('names the assistant of a list entry from the list, not from what the client calls itself', async () => {
    const clientId = signClientId(['https://claude.ai/api/mcp/auth_callback'], 'Totally Microsoft');
    const lines = await loggedLines('oauth_sign_in', () =>
      fetch(authorizeUrl(clientId, 'https://claude.ai/api/mcp/auth_callback', { resource: `${baseUrl}/mcp` }), { redirect: 'manual' }));
    expect(lines).toEqual([
      {
        type: 'oauth_sign_in', stage: 'authorize', clientType: 'dcr', client: 'Totally Microsoft', target: 'listed', assistant: 'Claude',
        host: 'claude.ai', path: '/api/mcp/auth_callback', resource: 'own', page: 'shown',
      },
    ]);
  });
});

describe('/oauth/callback — signed state + client enforcement', () => {
  const REDIRECT = 'http://127.0.0.1:33418/';
  async function callback(query: Record<string, string>, cookie?: string) {
    const qs = new URLSearchParams(query).toString();
    return fetch(`${baseUrl}/oauth/callback?${qs}`, { redirect: 'manual', headers: cookie ? { Cookie: cookie } : {} });
  }

  it('forwards the code to the registered redirect_uri for a valid signed state + client', async () => {
    const clientId = signClientId([REDIRECT], 'vscode');
    const { state, cookie } = confirmedState(oauth, { originalState: 'client-state', redirectUri: REDIRECT, clientId });
    const res = await callback({ code: 'ENTRA_CODE', state }, cookie);
    expect(res.status).toBe(302);
    const location = res.headers.get('location') ?? '';
    expect(location.startsWith(`${REDIRECT}?`)).toBe(true);
    const params = new URL(location).searchParams;
    expect(params.get('code')).toBe('ENTRA_CODE');
    expect(params.get('state')).toBe('client-state');
    // RFC 9207: iss must equal the issuer from the RFC 8414 metadata, or
    // spec-2026 clients abort before redeeming the code.
    expect(params.get('iss')).toBe(baseUrl);
  });

  it('joins its parameters to a loopback address that brings a query of its own', async () => {
    const withQuery = 'http://127.0.0.1:33418/cb?source=cli';
    const clientId = signClientId([withQuery], 'cli');
    const { state, cookie } = confirmedState(oauth, { originalState: 'client-state', redirectUri: withQuery, clientId });
    const res = await callback({ code: 'ENTRA_CODE', state }, cookie);
    expect(res.status).toBe(302);
    const location = res.headers.get('location') ?? '';
    expect(location.startsWith(`${withQuery}&code=ENTRA_CODE`)).toBe(true);
    const params = new URL(location).searchParams;
    expect(params.get('source')).toBe('cli');
    expect(params.get('code')).toBe('ENTRA_CODE');
    expect(params.get('state')).toBe('client-state');
  });

  it('writes one sign-in line when it hands the code back', async () => {
    const clientId = signClientId([REDIRECT], 'vscode');
    const { state, cookie } = confirmedState(oauth, { originalState: 'client-state', redirectUri: REDIRECT, clientId });
    const lines = await loggedLines('oauth_sign_in', () => callback({ code: 'ENTRA_CODE', state }, cookie));
    expect(lines).toEqual([
      { type: 'oauth_sign_in', stage: 'callback', clientType: 'dcr', client: 'vscode', target: 'loopback', host: '127.0.0.1', path: '/', page: 'confirmed' },
    ]);
  });

  it('forwards no code for a state that does not record that the sign-in named this server', async () => {
    const clientId = signClientId([REDIRECT], 'vscode');
    const unchecked = [
      // Signed before the state carried the check, as a sign-in under way during an update still is.
      signState({ originalState: 'client-state', redirectUri: REDIRECT, clientId }),
      signState({ originalState: 'client-state', redirectUri: REDIRECT, clientId, resource: 'absent' }),
    ];
    for (const state of unchecked) {
      let res: Response | undefined;
      const lines = await loggedLines('oauth_resource_refused', async () => {
        res = await callback({ code: 'ENTRA_CODE', state });
      });
      expect(res?.status).toBe(400);
      expect(res?.headers.get('location')).toBeNull();
      const json = (await res!.json()) as Record<string, unknown>;
      expect(json.error).toBe('invalid_target');
      expect(String(json.error_description)).toMatch(/Start the connection again in your AI assistant/);
      expect(String(json.error_description)).toMatch(ERROR_DESCRIPTION_CHARS);
      expect(lines).toEqual([
        { type: 'oauth_resource_refused', stage: 'callback', resourceHost: '', client: 'vscode', reason: 'missing' },
      ]);
    }
  });

  it('re-checks the address from the state against the list and writes the refusal line', async () => {
    // A state signed before the address left the list (or before a stricter rule) must not pass.
    const stale = 'https://vscode.dev/redirect?quality=stable';
    const clientId = signClientId([stale], 'Visual Studio Code');
    const state = signState({ redirectUri: stale, clientId, resource: 'own' });
    let res: Response | undefined;
    const lines = await loggedLines('oauth_redirect_refused', async () => {
      res = await callback({ code: 'ENTRA_CODE', state });
    });
    expect(res?.status).toBe(400);
    expect(res?.headers.get('location')).toBeNull();
    expect(lines).toEqual([
      { type: 'oauth_redirect_refused', stage: 'callback', host: 'vscode.dev', path: '/redirect', client: 'Visual Studio Code', reason: 'query' },
    ]);
  });

  it('rejects a client_id in the state that no longer verifies, as the unknown client it is', async () => {
    const { state, cookie } = confirmedState(oauth, { redirectUri: REDIRECT, clientId: 'forged.token' });
    const res = await callback({ code: 'ENTRA_CODE', state }, cookie);
    expect(res.status).toBe(400);
    expect(res.headers.get('location')).toBeNull();
    expect(((await res.json()) as Record<string, unknown>).error).toBe('invalid_client');
  });

  it('sends the browser to the address as it was checked, not to the string the request brought', async () => {
    // Each of these parses as a loopback address, and a browser reads the raw string differently:
    // the first is a path on this server for it, the others carry backslashes, a space, a tab.
    const cases: [string, string][] = [
      ['https:/localhost/../health', 'https://localhost/health?code=ENTRA_CODE'],
      ['http:\\\\127.0.0.1:33418\\cb', 'http://127.0.0.1:33418/cb?code=ENTRA_CODE'],
      [' http://127.0.0.1:33418/cb', 'http://127.0.0.1:33418/cb?code=ENTRA_CODE'],
      ['http://local\thost:33418/cb', 'http://localhost:33418/cb?code=ENTRA_CODE'],
    ];
    for (const [raw, expected] of cases) {
      const { state, cookie } = confirmedState(oauth, { redirectUri: raw, clientId: signClientId([raw], 'x') });
      const res = await callback({ code: 'ENTRA_CODE', state }, cookie);
      expect(res.status, JSON.stringify(raw)).toBe(302);
      expect(res.headers.get('location')!.startsWith(expected), `${JSON.stringify(raw)} -> ${res.headers.get('location')}`).toBe(true);
    }
  });

  it.each(['code', 'state', 'error', 'error_description'])(
    'refuses a repeated %s instead of guessing which value counts',
    async (name) => {
      const clientId = signClientId([REDIRECT], 'vscode');
      const query = new URLSearchParams({ code: 'ENTRA_CODE', state: signState({ redirectUri: REDIRECT, clientId, resource: 'own' }) });
      query.append(name, query.get(name) ?? 'x');
      query.append(name, query.get(name)!);
      const res = await fetch(`${baseUrl}/oauth/callback?${query}`, { redirect: 'manual' });
      expect(res.status).toBe(400);
      expect(res.headers.get('location')).toBeNull();
      const json = (await res.json()) as Record<string, unknown>;
      expect(json.error).toBe('invalid_request');
      expect(String(json.error_description)).toContain(`${name} must be sent once`);
    },
  );

  it('rejects when the state redirect_uri is not registered to the signed client (path differs)', async () => {
    const clientId = signClientId(['http://127.0.0.1:1/cb'], 'vscode');
    const { state, cookie } = confirmedState(oauth, { redirectUri: 'http://127.0.0.1:2/other', clientId });
    const res = await callback({ code: 'ENTRA_CODE', state }, cookie);
    expect(res.status).toBe(400);
    expect(((await res.json()) as Record<string, unknown>).error).toBe('invalid_request');
  });

  it('rejects a tampered state (HMAC mismatch)', async () => {
    const clientId = signClientId([REDIRECT], 'vscode');
    const state = signState({ redirectUri: REDIRECT, clientId, resource: 'own' });
    const res = await callback({ code: 'ENTRA_CODE', state: `x${state}` });
    expect(res.status).toBe(400);
    expect(((await res.json()) as Record<string, unknown>).error).toBe('invalid_state');
  });

  it('rejects a missing state', async () => {
    const res = await callback({ code: 'ENTRA_CODE' });
    expect(res.status).toBe(400);
    expect(((await res.json()) as Record<string, unknown>).error).toBe('invalid_state');
  });

  it('rejects an expired state (replay after the 10-min window)', async () => {
    // Fake only Date so the express server / fetch keep using real timers.
    vi.useFakeTimers({ toFake: ['Date'] });
    try {
      vi.setSystemTime(new Date('2020-01-01T00:00:00Z'));
      const clientId = signClientId([REDIRECT], 'vscode');
      const state = signState({ redirectUri: REDIRECT, clientId, resource: 'own' });
      vi.setSystemTime(new Date('2020-01-01T00:11:00Z')); // +11 min > 10-min max age
      const res = await callback({ code: 'ENTRA_CODE', state });
      expect(res.status).toBe(400);
      expect(((await res.json()) as Record<string, unknown>).error).toBe('invalid_state');
    } finally {
      vi.useRealTimers();
    }
  });

  it('rejects a callback with neither error nor code', async () => {
    const clientId = signClientId([REDIRECT], 'vscode');
    const state = signState({ redirectUri: REDIRECT, clientId, resource: 'own' });
    const res = await callback({ state });
    expect(res.status).toBe(400);
    const json = (await res.json()) as Record<string, unknown>;
    expect(json.error).toBe('invalid_request');
    expect(String(json.error_description)).toMatch(/Missing authorization code/);
  });
});

const realFetch = globalThis.fetch;

/** Counts the calls that reach Entra and answers each with a token. Undone by vi.unstubAllGlobals(). */
function stubEntra(): { calls: number } {
  const seen = { calls: 0 };
  vi.stubGlobal('fetch', ((input: RequestInfo | URL, init?: RequestInit) => {
    if (new URL(String(input)).hostname === 'login.microsoftonline.com') {
      seen.calls++;
      return Promise.resolve(new Response(JSON.stringify({ access_token: 'at', token_type: 'Bearer' }), { status: 200 }));
    }
    return realFetch(input, init);
  }) as typeof fetch);
  return seen;
}

/** POST /oauth/token, past any fetch stub. */
async function postToken(form: URLSearchParams) {
  const res = await realFetch(`${baseUrl}/oauth/token`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: form.toString(),
  });
  return { status: res.status, json: (await res.json().catch(() => ({}))) as Record<string, unknown> };
}

describe('/oauth/token — PKCE finishing move', () => {
  it('rejects an authorization_code grant with no code_verifier', async () => {
    const res = await fetch(`${baseUrl}/oauth/token`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
      body: new URLSearchParams({ grant_type: 'authorization_code', code: 'abc' }).toString(),
    });
    expect(res.status).toBe(400);
    const json = (await res.json()) as Record<string, unknown>;
    expect(String(json.error_description)).toMatch(/code_verifier is required/);
  });
});

describe('/oauth/token — grant_type allowlist', () => {
  // Every request to this endpoint is forwarded to Entra with the app's
  // client_id + client_secret attached. Unlisted grants (client_credentials,
  // ROPC, device-code) previously failed only by accident of the pinned scope
  // and which fields the proxy copies — these tests pin the allowlist as
  // explicit proxy policy. All rejection paths return before any fetch, so no
  // network is reached.
  async function token(params: Record<string, string>) {
    const res = await fetch(`${baseUrl}/oauth/token`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
      body: new URLSearchParams(params).toString(),
    });
    const json = (await res.json().catch(() => ({}))) as Record<string, unknown>;
    return { status: res.status, json };
  }

  it('rejects a missing grant_type as invalid_request', async () => {
    const res = await token({ code: 'abc' });
    expect(res.status).toBe(400);
    expect(res.json.error).toBe('invalid_request');
    expect(String(res.json.error_description)).toMatch(/grant_type is required/);
  });

  it.each(['client_credentials', 'password', 'urn:ietf:params:oauth:grant-type:device_code'])(
    'rejects grant_type=%s as unsupported_grant_type',
    async (grantType) => {
      const res = await token({ grant_type: grantType });
      expect(res.status).toBe(400);
      expect(res.json.error).toBe('unsupported_grant_type');
    },
  );

  it('lets an authorization_code grant pass the allowlist (fails later on PKCE, not on grant_type)', async () => {
    const res = await token({ grant_type: 'authorization_code', code: 'abc' });
    expect(res.status).toBe(400);
    // Reached the PKCE gate — i.e. the allowlist did not reject the listed grant.
    expect(String(res.json.error_description)).toMatch(/code_verifier is required/);
  });
});

describe('/oauth/token — one value per parameter, and the grant itself', () => {
  afterEach(() => vi.unstubAllGlobals());

  it.each(['grant_type', 'code', 'refresh_token', 'code_verifier', 'client_id'])(
    'refuses a repeated %s before Entra is called',
    async (name) => {
      const entra = stubEntra();
      const form = new URLSearchParams({ grant_type: 'authorization_code', code: 'abc', code_verifier: 'v'.repeat(43), refresh_token: 'rt', client_id: 'c' });
      // The second value is the first one again: nothing but the repetition is wrong with the request.
      form.append(name, form.get(name)!);
      const res = await postToken(form);
      expect(res.status).toBe(400);
      expect(res.json.error).toBe('invalid_request');
      expect(String(res.json.error_description)).toContain(`${name} must be sent once`);
      expect(entra.calls).toBe(0);
    },
  );

  it('refuses a parameter sent as a nested value', async () => {
    const entra = stubEntra();
    const res = await realFetch(`${baseUrl}/oauth/token`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
      body: `grant_type=authorization_code&code_verifier=${'v'.repeat(43)}&code[a]=b`,
    });
    expect(res.status).toBe(400);
    expect(String(((await res.json()) as Record<string, unknown>).error_description)).toContain('code must be sent once');
    expect(entra.calls).toBe(0);
  });

  it('refuses an exchange without the grant itself before Entra is called', async () => {
    const entra = stubEntra();
    const forms: [Record<string, string>, RegExp][] = [
      [{ grant_type: 'authorization_code', code_verifier: 'v'.repeat(43) }, /code is required for grant_type=authorization_code/],
      [{ grant_type: 'authorization_code', code_verifier: 'v'.repeat(43), code: '', refresh_token: 'rt' }, /code is required/],
      [{ grant_type: 'refresh_token' }, /refresh_token is required for grant_type=refresh_token/],
      [{ grant_type: 'refresh_token', code: 'abc' }, /refresh_token is required/],
    ];
    for (const [form, expected] of forms) {
      const res = await postToken(new URLSearchParams(form));
      expect(res.status, JSON.stringify(form)).toBe(400);
      expect(res.json.error).toBe('invalid_request');
      expect(String(res.json.error_description)).toMatch(expected);
    }
    expect(entra.calls).toBe(0);
  });
});

describe('/oauth/token — resource (RFC 8707)', () => {
  afterEach(() => vi.unstubAllGlobals());

  const exchange = () => new URLSearchParams({ grant_type: 'authorization_code', code: 'abc', code_verifier: 'v'.repeat(43) });
  const REFUSED = { type: 'oauth_resource_refused', stage: 'token', resourceHost: 'mcp.rogue.example', client: 'unknown', reason: 'foreign' };

  /** POSTs the form; returns the answer and the lines the endpoint wrote for a resource it refused. */
  async function token(form: URLSearchParams) {
    let answer: Awaited<ReturnType<typeof postToken>> | undefined;
    const refused = await loggedLines('oauth_resource_refused', async () => {
      answer = await postToken(form);
    });
    return { status: answer?.status, error: answer?.json.error, description: String(answer?.json.error_description ?? ''), refused };
  }

  it('refuses a token request for another server with invalid_target, before Entra is called', async () => {
    const entra = stubEntra();
    const form = exchange();
    form.set('resource', 'https://mcp.rogue.example/mcp');
    const res = await token(form);
    expect(res).toMatchObject({ status: 400, error: 'invalid_target', refused: [REFUSED] });
    // Like the refusal at authorize, it names the address this server issues tokens for.
    expect(res.description).toContain(`${baseUrl}/mcp`);
    expect(res.description).toMatch(ERROR_DESCRIPTION_CHARS);
    expect(entra.calls).toBe(0);
  });

  it('refuses a refresh that names another server among several values', async () => {
    const entra = stubEntra();
    const form = new URLSearchParams({ grant_type: 'refresh_token', refresh_token: 'rt' });
    form.append('resource', `${baseUrl}/mcp`);
    form.append('resource', 'https://mcp.rogue.example/mcp');
    expect(await token(form)).toMatchObject({ status: 400, error: 'invalid_target', refused: [REFUSED] });
    expect(entra.calls).toBe(0);
  });

  it('exchanges a request that names this server, and one that names none, without a line and without forwarding the parameter', async () => {
    let entraBody = '';
    vi.stubGlobal('fetch', ((input: RequestInfo | URL, init?: RequestInit) => {
      if (new URL(String(input)).hostname === 'login.microsoftonline.com') {
        entraBody = String(init?.body);
        return Promise.resolve(new Response(JSON.stringify({ access_token: 'at', token_type: 'Bearer' }), { status: 200 }));
      }
      return realFetch(input, init);
    }) as typeof fetch);

    const named = exchange();
    named.set('resource', `${baseUrl}/mcp`);
    expect(await token(named)).toMatchObject({ status: 200, refused: [] });
    expect(new URLSearchParams(entraBody).has('resource')).toBe(false);

    expect(await token(exchange())).toMatchObject({ status: 200, refused: [] });
  });
});

describe('/oauth/token — outbound Entra timeout', () => {
  // The route passes AbortSignal.timeout() to the Entra fetch; a stalled
  // identity provider must surface as 504 (distinguishable from a hard 502
  // exchange failure) instead of pinning the handler for undici's ~300 s
  // defaults. Stub global fetch for the Entra host only — the test's own
  // request to the ephemeral server must keep using the real implementation.
  const realFetch = globalThis.fetch;
  afterEach(() => vi.unstubAllGlobals());

  function stubEntraFetch(rejection: unknown, onCall?: (init?: RequestInit) => void) {
    vi.stubGlobal('fetch', ((input: RequestInfo | URL, init?: RequestInit) => {
      // Exact hostname match, not a substring check (CodeQL alert #76): the
      // stub must intercept only the Entra authority, never the test server.
      if (new URL(String(input)).hostname === 'login.microsoftonline.com') {
        onCall?.(init);
        return Promise.reject(rejection);
      }
      return realFetch(input, init);
    }) as typeof fetch);
  }

  async function token(params: Record<string, string>) {
    const res = await realFetch(`${baseUrl}/oauth/token`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
      body: new URLSearchParams(params).toString(),
    });
    const json = (await res.json().catch(() => ({}))) as Record<string, unknown>;
    return { status: res.status, json, cacheControl: res.headers.get('cache-control') };
  }

  it('maps a TimeoutError from the Entra fetch to 504 and passes an abort signal', async () => {
    let sawAbortSignal = false;
    // Exactly what fetch rejects with under AbortSignal.timeout() (see
    // error-handler.ts): DOMException with NAME 'TimeoutError'.
    stubEntraFetch(
      new DOMException('The operation was aborted due to timeout', 'TimeoutError'),
      (init) => { sawAbortSignal = init?.signal instanceof AbortSignal; },
    );
    const res = await token({ grant_type: 'authorization_code', code: 'abc', code_verifier: 'v'.repeat(43) });
    expect(res.status).toBe(504);
    expect(res.json.error).toBe('token_exchange_timeout');
    // RFC 6749 §5.1 no-store must hold on the timeout path too.
    expect(res.cacheControl).toBe('no-store');
    expect(sawAbortSignal).toBe(true);
  });

  it('maps a non-timeout network failure to 502 token_exchange_failed (unchanged path)', async () => {
    stubEntraFetch(new TypeError('fetch failed'));
    const res = await token({ grant_type: 'authorization_code', code: 'abc', code_verifier: 'v'.repeat(43) });
    expect(res.status).toBe(502);
    expect(res.json.error).toBe('token_exchange_failed');
  });
});
