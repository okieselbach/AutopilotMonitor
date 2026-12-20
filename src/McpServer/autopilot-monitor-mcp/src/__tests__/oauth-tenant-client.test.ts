/**
 * Tenant-bound clients (portal registrations): a self-hosted client presents client_id
 * `amc_<registrationId>`. The registration is its allowlist entry, the flow runs at the registering
 * tenant's Entra authority, and the token endpoint discards a token for any other tenant. Its
 * authorization code and its refresh token leave the server only sealed with the registration. The
 * backend lookup and Entra are stubbed; the router runs for real on an ephemeral server.
 *
 * Two checks run for every test of this file, because a value can leave the server through a channel
 * no single assertion looks at: nothing Entra issued shows up in a log line, and an answer of the
 * token endpoint that is no success carries the OAuth error fields and nothing else.
 */
import { describe, it, expect, beforeAll, afterAll, afterEach, vi } from 'vitest';
import express from 'express';
import type { Server } from 'node:http';
import type { AddressInfo } from 'node:net';

process.env.AUTOPILOT_ENTRA_CLIENT_ID ??= '00000000-0000-0000-0000-000000000000';
process.env.MCP_OAUTH_RATE_LIMIT_PER_MINUTE = '100000';
process.env.MCP_OAUTH_TOKEN_RATE_LIMIT_PER_MINUTE = '100000';
const oauth = await import('../oauth.js');
const { createOAuthRouter, signClientId, clearTenantClientCache, tenantClientRegistrationId } = oauth;
const { API_BASE_URL } = await import('../config.js');
const { isSealedAuthorizationCode, isSealedRefreshToken } = await import('../refresh-envelope.js');
const { confirmedState, openPage, pressContinue } = await import('./sign-in-page.js');

const REG_ID = '0123456789abcdef0123456789abcdef';
const CLIENT_ID = `amc_${REG_ID}`;
const TENANT = '11111111-1111-1111-1111-111111111111';
const OTHER_TENANT = '22222222-2222-2222-2222-222222222222';
const CALLBACK = 'https://chat.contoso.example/api/mcp/autopilot-monitor/oauth/callback';
/** An authorization code as Entra hands it to the proxy's callback. */
const ENTRA_CODE = '1.AXoAqGnBexample-entra-authorization-code_with.dots';
/** One of the length Entra really issues. */
const LONG_CODE = `1.AXoAqGnBlong-${'k'.repeat(1400)}`;
/** A refresh token as Entra issues it. */
const ENTRA_REFRESH = '1.AXoAqGnBexample-entra-refresh-token_with.dots';
/** A tenant id with letters, for the one comparison where letter case matters. */
const LETTER_TENANT = 'abcdef12-3456-7890-abcd-ef1234567890';
const VERIFIER = 'v'.repeat(43);
const ENTRA_ISSUED = [ENTRA_CODE, LONG_CODE, ENTRA_REFRESH];
const JWT_LIKE = /eyJ[A-Za-z0-9_-]{8,}\.eyJ/;

let server: Server;
let baseUrl: string;
const realFetch = globalThis.fetch;

beforeAll(async () => {
  const app = express();
  app.use(express.json());
  app.use(express.urlencoded({ extended: true }));
  app.use(createOAuthRouter());
  await new Promise<void>((resolve) => { server = app.listen(0, '127.0.0.1', () => resolve()); });
  baseUrl = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
});

afterAll(async () => {
  await new Promise<void>((resolve) => server.close(() => resolve()));
});

// The server's log, recorded for the whole file. Replaced by hand and not through vi.spyOn: the tests
// restore their mocks in the middle of a flow, and the recorder has to outlive that.
const logged: string[] = [];
const realConsoleError = console.error;
beforeAll(() => {
  console.error = (...args: unknown[]) => {
    logged.push(args.map((a) => (a instanceof Error ? `${a.message} ${a.stack ?? ''}` : String(a))).join(' '));
  };
});
afterAll(() => {
  console.error = realConsoleError;
});

/** The JSON lines of one type the server wrote in the running test. */
const logLines = (type: string) =>
  logged.filter((line) => line.startsWith(`{"type":"${type}"`)).map((line) => JSON.parse(line) as Record<string, unknown>);

afterEach(() => {
  vi.restoreAllMocks();
  clearTenantClientCache();
  const lines = logged.splice(0).join('\n');
  for (const issued of ENTRA_ISSUED) expect(lines).not.toContain(issued);
  expect(lines).not.toMatch(JWT_LIKE);
});

function jwt(claims: Record<string, unknown>): string {
  const enc = (o: unknown) => Buffer.from(JSON.stringify(o)).toString('base64url');
  return `${enc({ alg: 'RS256', typ: 'JWT' })}.${enc(claims)}.sig`;
}

type Outbound = { url: string; body?: string };

/**
 * Stubs the two outbound calls the proxy makes — the backend registration lookup and the Entra token
 * endpoint — and lets requests to the local test server through.
 */
function stubOutbound(opts: {
  lookup: 'found' | 'missing' | 'error';
  /** The tenant of the registration, as the backend names it. */
  tenantId?: string;
  /** The callback of the registration, where a test needs another one. */
  redirectUri?: string;
  /** The tenant Entra's token is for. */
  tokenTid?: string;
  /** The access token itself, where a test needs one that names no tenant. */
  accessToken?: string;
  /** Entra refuses the exchange with this answer. */
  entraError?: { status: number; body: Record<string, unknown> };
}) {
  const outbound: Outbound[] = [];
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input: string | URL | Request, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
    if (url.startsWith(baseUrl)) return realFetch(input, init);
    outbound.push({ url, body: typeof init?.body === 'string' ? init.body : undefined });
    if (url.startsWith(`${API_BASE_URL}/api/auth/mcp/client-registrations/`)) {
      if (opts.lookup === 'error') return new Response('boom', { status: 500 });
      if (opts.lookup === 'missing') return new Response(JSON.stringify({ error: 'not found', code: 'NotFound' }), { status: 404 });
      return new Response(JSON.stringify({ registrationId: REG_ID, tenantId: opts.tenantId ?? TENANT, redirectUri: opts.redirectUri ?? CALLBACK, name: 'Team chat' }), { status: 200 });
    }
    if (url.includes('/oauth2/v2.0/token')) {
      if (opts.entraError) {
        return new Response(JSON.stringify(opts.entraError.body), { status: opts.entraError.status, headers: { 'Content-Type': 'application/json' } });
      }
      return new Response(JSON.stringify({
        token_type: 'Bearer', expires_in: 3600, refresh_token: ENTRA_REFRESH,
        access_token: opts.accessToken ?? jwt({ tid: opts.tokenTid ?? opts.tenantId ?? TENANT, aud: 'api://x', upn: 'alice@contoso.example' }),
      }), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }
    throw new Error(`unexpected outbound call ${url}`);
  });
  return outbound;
}

function authorizeUrl(clientId: string, redirectUri: string): string {
  const q = new URLSearchParams({
    response_type: 'code', client_id: clientId, redirect_uri: redirectUri, state: 's1',
    code_challenge: 'x'.repeat(43), code_challenge_method: 'S256',
  });
  return `${baseUrl}/oauth/authorize?${q}`;
}

type TokenAnswer = { status: number; json: Record<string, unknown>; text: string };

/**
 * A refusal says why and nothing else. Whatever the server held at that moment stays inside: Entra's
 * code, a refresh token, a token of another organization, the fields of Entra's own error answer.
 */
function expectBareRefusal(text: string, json: Record<string, unknown>) {
  expect(Object.keys(json).filter((key) => !['error', 'error_description', 'error_codes'].includes(key))).toEqual([]);
  for (const issued of ENTRA_ISSUED) expect(text).not.toContain(issued);
  expect(text).not.toMatch(JWT_LIKE);
}

/** A token request with the body as written; every answer that is no success is checked as a refusal. */
async function tokenRaw(
  body: string,
  contentType = 'application/x-www-form-urlencoded',
  headers: Record<string, string> = {},
): Promise<TokenAnswer> {
  const res = await fetch(`${baseUrl}/oauth/token`, { method: 'POST', headers: { 'Content-Type': contentType, ...headers }, body });
  const text = await res.text();
  let json: Record<string, unknown> = {};
  try {
    json = JSON.parse(text) as Record<string, unknown>;
  } catch {
    // An error page is no JSON; the status says what happened.
  }
  if (res.status !== 200) expectBareRefusal(text, json);
  return { status: res.status, json, text };
}

const token = (form: Record<string, string>, headers: Record<string, string> = {}) =>
  tokenRaw(new URLSearchParams(form).toString(), 'application/x-www-form-urlencoded', headers);

/**
 * The proxy's answer to Entra's redirect, for a sign-in of the registration unless `state` says
 * otherwise, in the browser that passed the confirmation page. Like Microsoft 365 Copilot, the
 * registration's client names no resource.
 */
async function callback(
  query: string,
  state: { originalState?: string; redirectUri?: string; clientId?: string; resource?: 'own' | 'absent' } = {},
) {
  const confirmed = confirmedState(oauth, { originalState: 's1', redirectUri: CALLBACK, clientId: CLIENT_ID, resource: 'absent', ...state });
  const res = await fetch(`${baseUrl}/oauth/callback?${query}&state=${encodeURIComponent(confirmed.state)}`, {
    redirect: 'manual',
    headers: { Cookie: confirmed.cookie },
  });
  const location = res.headers.get('location');
  return { status: res.status, text: await res.text(), location, target: location ? new URL(location) : null };
}

/** The `code` a redirect delivers, wherever in the address it ended up. */
const deliveredCode = (location: string) => decodeURIComponent(/[?&]code=([^&#]*)/.exec(location)?.[1] ?? '');

/** The code as the registered callback receives it after a sign-in. */
async function sealedCode(code: string = ENTRA_CODE): Promise<string> {
  stubOutbound({ lookup: 'found' });
  const r = await callback(`code=${code}`);
  vi.restoreAllMocks();
  clearTenantClientCache();
  expect(r.status).toBe(302);
  return r.target!.searchParams.get('code')!;
}

/** A refresh token as a tenant client receives it from its code exchange. */
async function sealedToken(): Promise<string> {
  stubOutbound({ lookup: 'found' });
  const r = await token({ grant_type: 'authorization_code', code: 'c1', code_verifier: VERIFIER, client_id: CLIENT_ID, redirect_uri: CALLBACK });
  vi.restoreAllMocks();
  clearTenantClientCache();
  expect(r.status).toBe(200);
  return r.json.refresh_token as string;
}

const entraRefreshToken = (outbound: Outbound[]) =>
  new URLSearchParams(outbound.find((o) => o.url.includes('/oauth2/v2.0/token'))!.body).get('refresh_token');

const exchange = (code: string, extra: Record<string, string> = {}) =>
  token({ grant_type: 'authorization_code', code, code_verifier: VERIFIER, redirect_uri: CALLBACK, ...extra });
const entraCall = (outbound: Outbound[]) => outbound.find((o) => o.url.includes('/oauth2/v2.0/token'));
/** The token request of a registration's code: without client_id, and naming the registration. */
const namedOrNot: Record<string, string>[] = [{}, { client_id: CLIENT_ID }];

describe('tenant client ids', () => {
  it('recognises only amc_ plus 32 lowercase hex', () => {
    expect(tenantClientRegistrationId(CLIENT_ID)).toBe(REG_ID);
    expect(tenantClientRegistrationId(`amc_${REG_ID.toUpperCase()}`)).toBeNull();
    expect(tenantClientRegistrationId(`amc_${REG_ID}0`)).toBeNull();
    expect(tenantClientRegistrationId('eyJhbGciOi.sig')).toBeNull();
    expect(tenantClientRegistrationId(undefined)).toBeNull();
  });
});

describe('/oauth/authorize with a tenant client', () => {
  it('admits the registered callback although its host is on no allowlist, at the tenant authority', async () => {
    const outbound = stubOutbound({ lookup: 'found' });
    const page = await openPage(authorizeUrl(CLIENT_ID, CALLBACK));
    expect(page.status).toBe(200);
    const res = await pressContinue(baseUrl, page.ticket, page.cookie);

    expect(res.status).toBe(303);
    const location = new URL(res.headers.get('location')!);
    expect(location.pathname).toBe(`/${TENANT}/oauth2/v2.0/authorize`);
    expect(location.pathname).not.toContain('organizations');
    expect(outbound.filter((o) => o.url.includes('/client-registrations/'))).toHaveLength(1);
  });

  it('refuses any other callback for the same client', async () => {
    stubOutbound({ lookup: 'found' });
    const res = await fetch(authorizeUrl(CLIENT_ID, 'https://chat.contoso.example/elsewhere'), { redirect: 'manual' });
    expect(res.status).toBe(400);
  });

  it('refuses the registered callback with userinfo added, at authorize and from a state', async () => {
    stubOutbound({ lookup: 'found' });
    const withUserinfo = CALLBACK.replace('https://', 'https://user:pw@');
    const res = await fetch(authorizeUrl(CLIENT_ID, withUserinfo), { redirect: 'manual' });
    expect(res.status).toBe(400);

    // From a state, in the browser that confirmed: what refuses it is the address, nothing else.
    const back = await callback('code=c1', { redirectUri: withUserinfo });
    expect(back.status).toBe(400);
    expect(back.location).toBeNull();
    expect(back.text).toContain('redirect_uri does not match any URI registered for this client_id');
  });

  it('takes a registration of a listed callback for the registration it is: no rule of the list entry, no assistant name', async () => {
    // The Cursor / Grok Build web callback requires `resource` as a list entry. Registered by a tenant it
    // is that tenant's own entry: the sign-in is confined to the tenant, and the list's rule does not apply.
    const listed = 'https://www.cursor.com/agents/mcp/oauth/callback';
    stubOutbound({ lookup: 'found', redirectUri: listed });
    const page = await openPage(authorizeUrl(CLIENT_ID, listed));

    expect(page.status).toBe(200);
    // The page names the registration and who registered it, never the assistant of the list entry.
    expect(page.html).toContain('Registered by your organization');
    expect(page.html).not.toContain('Cursor / Grok Build');
    const res = await pressContinue(baseUrl, page.ticket, page.cookie);
    expect(new URL(res.headers.get('location')!).pathname).toBe(`/${TENANT}/oauth2/v2.0/authorize`);
    const line = {
      type: 'oauth_sign_in', clientType: 'tenant', client: 'Team chat', target: 'registered',
      host: 'www.cursor.com', path: '/agents/mcp/oauth/callback', resource: 'absent',
    };
    expect(logLines('oauth_sign_in')).toEqual([
      { ...line, stage: 'authorize', page: 'shown' },
      { ...line, stage: 'confirm', page: 'confirmed' },
    ]);
  });

  it('names the registration in the line of a sign-in refused for its resource', async () => {
    stubOutbound({ lookup: 'found' });
    const res = await fetch(`${authorizeUrl(CLIENT_ID, CALLBACK)}&resource=${encodeURIComponent('https://mcp.rogue.example/mcp')}`, { redirect: 'manual' });

    expect(res.status).toBe(400);
    expect(logLines('oauth_resource_refused')).toEqual([
      { type: 'oauth_resource_refused', stage: 'authorize', resourceHost: 'mcp.rogue.example', client: CLIENT_ID, reason: 'foreign' },
    ]);
  });

  it('refuses an unknown or disabled registration', async () => {
    stubOutbound({ lookup: 'missing' });
    const res = await fetch(authorizeUrl(CLIENT_ID, CALLBACK), { redirect: 'manual' });
    expect(res.status).toBe(400);
    expect(((await res.json()) as Record<string, unknown>).error).toBe('invalid_client');
  });

  it('fails closed with 503 when the registration cannot be checked', async () => {
    stubOutbound({ lookup: 'error' });
    const res = await fetch(authorizeUrl(CLIENT_ID, CALLBACK), { redirect: 'manual' });
    expect(res.status).toBe(503);
  });

  it('caches the lookup, so a flow costs one backend call', async () => {
    const outbound = stubOutbound({ lookup: 'found' });
    await fetch(authorizeUrl(CLIENT_ID, CALLBACK), { redirect: 'manual' });
    await fetch(authorizeUrl(CLIENT_ID, CALLBACK), { redirect: 'manual' });
    expect(outbound.filter((o) => o.url.includes('/client-registrations/'))).toHaveLength(1);
  });

  it('keeps the vendor allowlist for dynamically registered clients', async () => {
    stubOutbound({ lookup: 'found' });
    const reg = await fetch(`${baseUrl}/oauth/register`, {
      method: 'POST', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ client_name: 'x', redirect_uris: [CALLBACK] }),
    });
    expect(reg.status).toBe(400);
  });
});

describe('/oauth/callback with a tenant client', () => {
  it('returns the code to the registered callback only sealed, never as Entra issued it', async () => {
    stubOutbound({ lookup: 'found' });
    const r = await callback(`code=${ENTRA_CODE}`);

    expect(r.status).toBe(302);
    expect(`${r.target!.origin}${r.target!.pathname}`).toBe(CALLBACK);
    expect(r.target!.searchParams.get('state')).toBe('s1');
    expect(isSealedAuthorizationCode(r.target!.searchParams.get('code')!)).toBe(true);
    expect(`${r.location} ${r.text}`).not.toContain(ENTRA_CODE);
  });

  // The code is sealed because of the registration in the state and of nothing else about the sign-in:
  // not of a state the client sent, not of how the callback address is spelled, not of how the code came.
  it('seals the code of a sign-in that carried no state of its own', async () => {
    stubOutbound({ lookup: 'found' });
    const r = await callback(`code=${ENTRA_CODE}`, { originalState: undefined });

    expect(r.status).toBe(302);
    expect(r.target!.searchParams.has('state')).toBe(false);
    expect(isSealedAuthorizationCode(r.target!.searchParams.get('code')!)).toBe(true);
    expect(`${r.location} ${r.text}`).not.toContain(ENTRA_CODE);
  });

  // A browser that follows a redirect keeps the fragment of the address it came from unless the new
  // address has one. The server never sees that fragment, and Entra puts the code there when the link
  // the user followed asked for it. So the redirect to a callback a tenant chose brings its own.
  it('ends the redirect to a registered callback in a fragment of its own, so the browser carries none along', async () => {
    const withQuery = 'https://chat.contoso.example/oauth/callback?instance=a';
    for (const redirectUri of [CALLBACK, withQuery]) {
      stubOutbound({ lookup: 'found', redirectUri });
      const r = await callback(`code=${ENTRA_CODE}`, { redirectUri });

      expect(r.status).toBe(302);
      expect(r.location!.endsWith('#_')).toBe(true);
      expect(r.location!.split('#')).toHaveLength(2);
      // What the callback reads stays in the query.
      expect(isSealedAuthorizationCode(r.target!.searchParams.get('code')!)).toBe(true);
      expect(r.target!.searchParams.get('state')).toBe('s1');
      expect(r.target!.searchParams.get('iss')).toBe(baseUrl);
      vi.restoreAllMocks();
      clearTenantClientCache();
    }
  });

  it('seals the code for every spelling of the registered callback it accepts', async () => {
    const spellings = [
      CALLBACK.replace('chat.contoso.example', 'CHAT.Contoso.Example'),
      CALLBACK.replace('chat.contoso.example', 'chat.contoso.example:443'),
      `${CALLBACK}/`,
      `${CALLBACK}#`,
      `${CALLBACK}#section`,
    ];
    const accepted: string[] = [];
    for (const redirectUri of spellings) {
      stubOutbound({ lookup: 'found' });
      const r = await callback(`code=${ENTRA_CODE}`, { redirectUri });

      expect(`${r.location} ${r.text}`).not.toContain(ENTRA_CODE);
      if (r.status === 302) {
        accepted.push(redirectUri);
        expect(isSealedAuthorizationCode(deliveredCode(r.location!))).toBe(true);
      } else {
        expect(r.status).toBe(400);
      }
      vi.restoreAllMocks();
      clearTenantClientCache();
    }
    // Host case and the default port are the same address, so these two are accepted for certain.
    expect(accepted).toEqual(expect.arrayContaining(spellings.slice(0, 2)));
  });

  it('hands a code that came twice to nobody', async () => {
    stubOutbound({ lookup: 'found' });
    const r = await callback(`code=${ENTRA_CODE}&code=${LONG_CODE}`);

    for (const issued of ENTRA_ISSUED) expect(`${r.location} ${r.text}`).not.toContain(issued);
    if (r.status !== 302) {
      expect(r.status).toBe(400);
      return;
    }
    // Whatever went to the callback instead opens to nothing.
    vi.restoreAllMocks();
    clearTenantClientCache();
    const outbound = stubOutbound({ lookup: 'found' });
    const answer = await exchange(deliveredCode(r.location!));
    expect(answer.status).toBe(400);
    expect(entraCall(outbound)).toBeUndefined();
  });

  it('stops the flow when the registration was deleted after authorize — as an ended registration, not as an unknown AI client', async () => {
    stubOutbound({ lookup: 'missing' });
    const r = await callback(`code=${ENTRA_CODE}`);

    expect(r.status).toBe(400);
    expect((JSON.parse(r.text) as Record<string, unknown>).error).toBe('invalid_client');
    expect(r.location).toBeNull();
    expect(r.text).not.toContain(ENTRA_CODE);
    // The callback is the customer's own host; a refusal line would report it as an AI client nobody listed.
    expect(logLines('oauth_redirect_refused')).toEqual([]);
  });

  it('answers 503 when the registration cannot be checked at the callback, again without a refusal line', async () => {
    stubOutbound({ lookup: 'error' });
    const r = await callback(`code=${ENTRA_CODE}`);

    expect(r.status).toBe(503);
    expect((JSON.parse(r.text) as Record<string, unknown>).error).toBe('temporarily_unavailable');
    expect(r.location).toBeNull();
    expect(r.text).not.toContain(ENTRA_CODE);
    expect(logLines('oauth_redirect_refused')).toEqual([]);
  });

  it('tells a callback it refuses nothing of the code', async () => {
    stubOutbound({ lookup: 'found' });
    const r = await callback(`code=${ENTRA_CODE}`, { redirectUri: 'https://chat.contoso.example/elsewhere' });
    expect(r.status).toBe(400);
    expect(r.location).toBeNull();
    expect(r.text).not.toContain(ENTRA_CODE);
  });

  it('leaves the code of every other client as Entra issued it, and its address without a fragment', async () => {
    for (const redirectUri of ['http://127.0.0.1:53682/callback', 'https://claude.ai/api/mcp/auth_callback']) {
      stubOutbound({ lookup: 'found' });
      const r = await callback(`code=${ENTRA_CODE}`, { redirectUri, clientId: signClientId([redirectUri], 'x'), resource: 'own' });
      expect(r.status).toBe(302);
      expect(r.target!.searchParams.get('code')).toBe(ENTRA_CODE);
      // A vendor's callback and a local one are no address a caller chose; they stay as they were.
      expect(r.location).not.toContain('#');
      vi.restoreAllMocks();
    }
  });
});

describe('/oauth/token with a tenant client', () => {
  it('exchanges at the tenant authority and returns a token of that tenant', async () => {
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await token({ grant_type: 'authorization_code', code: 'c1', code_verifier: 'v'.repeat(43), client_id: CLIENT_ID, redirect_uri: CALLBACK });

    expect(r.status).toBe(200);
    expect(typeof r.json.access_token).toBe('string');
    const entra = outbound.find((o) => o.url.includes('/oauth2/v2.0/token'))!;
    expect(new URL(entra.url).pathname).toBe(`/${TENANT}/oauth2/v2.0/token`);
  });

  it('discards a token of another tenant', async () => {
    stubOutbound({ lookup: 'found', tokenTid: OTHER_TENANT });
    const r = await token({ grant_type: 'refresh_token', refresh_token: ENTRA_REFRESH, client_id: CLIENT_ID });

    expect(r.status).toBe(400);
    expect(r.json.error).toBe('invalid_grant');
    expect(r.json.access_token).toBeUndefined();
    expect(r.json.refresh_token).toBeUndefined();
  });

  it('refuses a deleted registration before calling Entra', async () => {
    const outbound = stubOutbound({ lookup: 'missing' });
    const r = await token({ grant_type: 'refresh_token', refresh_token: ENTRA_REFRESH, client_id: CLIENT_ID });

    expect(r.status).toBe(400);
    expect(r.json.error).toBe('invalid_client');
    expect(outbound.some((o) => o.url.includes('/oauth2/v2.0/token'))).toBe(false);
  });

  it('leaves other clients on the organizations authority', async () => {
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await token({ grant_type: 'refresh_token', refresh_token: ENTRA_REFRESH, client_id: 'some-dcr-client' });

    expect(r.status).toBe(200);
    const entra = outbound.find((o) => o.url.includes('/oauth2/v2.0/token'))!;
    expect(new URL(entra.url).pathname).toBe('/organizations/oauth2/v2.0/token');
    expect(outbound.some((o) => o.url.includes('/client-registrations/'))).toBe(false);
    expect(r.json.refresh_token).toBe(ENTRA_REFRESH);
  });
});

describe('sealed authorization codes of a tenant client', () => {
  it('redeems a sealed code without client_id at the registration tenant, with the code Entra issued', async () => {
    const sealed = await sealedCode();
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await exchange(sealed);

    expect(r.status).toBe(200);
    const entra = entraCall(outbound)!;
    expect(new URL(entra.url).pathname).toBe(`/${TENANT}/oauth2/v2.0/token`);
    expect(new URLSearchParams(entra.body).get('code')).toBe(ENTRA_CODE);
    expect(isSealedRefreshToken(r.json.refresh_token as string)).toBe(true);
  });

  it('accepts the sealed code together with its own client_id', async () => {
    const sealed = await sealedCode();
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await exchange(sealed, { client_id: CLIENT_ID });

    expect(r.status).toBe(200);
    const entra = entraCall(outbound)!;
    expect(new URL(entra.url).pathname).toBe(`/${TENANT}/oauth2/v2.0/token`);
    expect(new URLSearchParams(entra.body).get('code')).toBe(ENTRA_CODE);
  });

  // A sign-in that reaches a registered callback need not have run at the registration's tenant: the
  // callback only sees a state of this server and a code. Whatever the token request names, the code
  // is redeemed through the registration, so an account of another organization yields no token.
  it('hands out no token of another organization, with or without client_id', async () => {
    const sealed = await sealedCode();
    for (const extra of namedOrNot) {
      const outbound = stubOutbound({ lookup: 'found', tokenTid: OTHER_TENANT });
      const r = await exchange(sealed, extra);

      expect(r.status).toBe(400);
      expect(r.json.error).toBe('invalid_grant');
      expect(r.json.access_token).toBeUndefined();
      expect(r.json.refresh_token).toBeUndefined();
      expect(new URL(entraCall(outbound)!.url).pathname).toBe(`/${TENANT}/oauth2/v2.0/token`);
      vi.restoreAllMocks();
      clearTenantClientCache();
    }
  });

  it('refuses a sealed code presented by another client before any outbound call', async () => {
    const sealed = await sealedCode();
    for (const clientId of [`amc_${'f'.repeat(32)}`, 'some-dcr-client', 'https://client.contoso.example/oauth/client-metadata.json']) {
      const outbound = stubOutbound({ lookup: 'found' });
      const r = await exchange(sealed, { client_id: clientId });
      expect(r.status).toBe(400);
      expect(r.json.error).toBe('invalid_grant');
      expect(outbound).toHaveLength(0);
      vi.restoreAllMocks();
    }
  });

  it('refuses a sealed code whose client_id comes twice, before any outbound call', async () => {
    const sealed = await sealedCode();
    const outbound = stubOutbound({ lookup: 'found' });
    const body = new URLSearchParams({ grant_type: 'authorization_code', code: sealed, code_verifier: VERIFIER, redirect_uri: CALLBACK });
    body.append('client_id', CLIENT_ID);
    body.append('client_id', CLIENT_ID);
    const r = await tokenRaw(body.toString());

    expect(r.status).toBe(400);
    expect(outbound).toHaveLength(0);
  });

  it('carries a code of the length Entra really issues', async () => {
    const sealed = await sealedCode(LONG_CODE);
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await exchange(sealed);

    expect(r.status).toBe(200);
    expect(new URLSearchParams(entraCall(outbound)!.body).get('code')).toBe(LONG_CODE);
  });

  it('hands out nothing when the token does not say which organization it is for', async () => {
    const sealed = await sealedCode();
    for (const accessToken of [jwt({ aud: 'api://x', upn: 'alice@contoso.example' }), 'an-opaque-access-token', '']) {
      const outbound = stubOutbound({ lookup: 'found', accessToken });
      const r = await exchange(sealed);
      expect(r.status).toBe(400);
      expect(r.json.error).toBe('invalid_grant');
      expect(entraCall(outbound)).toBeDefined();
      vi.restoreAllMocks();
      clearTenantClientCache();
    }
  });

  it('reads the tenant of a token whatever its letter case', async () => {
    const sealed = await sealedCode();
    stubOutbound({ lookup: 'found', tenantId: LETTER_TENANT, tokenTid: LETTER_TENANT.toUpperCase() });
    expect((await exchange(sealed)).status).toBe(200);
  });

  it('relays a refusal of Entra only in its sanitized form', async () => {
    const sealed = await sealedCode();
    stubOutbound({
      lookup: 'found',
      entraError: {
        status: 400,
        body: {
          error: 'invalid_grant',
          error_description: 'AADSTS70008: The provided authorization code has expired. Trace ID: 11111111-aaaa Correlation ID: 22222222-bbbb Timestamp: 2026-12-04 10:00:00Z',
          error_codes: [70008], timestamp: '2026-12-04 10:00:00Z', trace_id: '11111111-aaaa', correlation_id: '22222222-bbbb',
          error_uri: 'https://login.microsoftonline.com/error?code=70008',
        },
      },
    });
    const r = await exchange(sealed);

    expect(r.status).toBe(400);
    expect(r.json).toEqual({ error: 'invalid_grant', error_description: 'AADSTS70008: The provided authorization code has expired.', error_codes: [70008] });
  });

  it('refuses a tampered sealed code before any outbound call', async () => {
    const parts = (await sealedCode()).split('.');
    parts[3] = (parts[3][0] === 'A' ? 'B' : 'A') + parts[3].slice(1);
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await exchange(parts.join('.'));

    expect(r.status).toBe(400);
    expect(r.json.error).toBe('invalid_grant');
    expect(outbound).toHaveLength(0);
  });

  it('ends a sealed code once the registration is deleted, with or without client_id', async () => {
    const sealed = await sealedCode();
    for (const extra of namedOrNot) {
      const outbound = stubOutbound({ lookup: 'missing' });
      const r = await exchange(sealed, extra);
      expect(r.status).toBe(400);
      expect(r.json.error).toBe('invalid_client');
      expect(entraCall(outbound)).toBeUndefined();
      vi.restoreAllMocks();
      clearTenantClientCache();
    }
  });

  it('fails closed with 503 when the registration of a sealed code cannot be checked', async () => {
    const sealed = await sealedCode();
    const outbound = stubOutbound({ lookup: 'error' });
    const r = await exchange(sealed);

    expect(r.status).toBe(503);
    expect(entraCall(outbound)).toBeUndefined();
  });

  it('opens neither envelope as the other: the wrong one reaches Entra unopened and bound to no registration', async () => {
    const sealed = await sealedCode();
    stubOutbound({ lookup: 'found' });
    const sealedRefresh = (await exchange(sealed)).json.refresh_token as string;
    vi.restoreAllMocks();
    clearTenantClientCache();

    let outbound = stubOutbound({ lookup: 'found' });
    await token({ grant_type: 'refresh_token', refresh_token: sealed });
    expect(new URLSearchParams(entraCall(outbound)!.body).get('refresh_token')).toBe(sealed);
    vi.restoreAllMocks();

    outbound = stubOutbound({ lookup: 'found' });
    await exchange(sealedRefresh);
    expect(new URLSearchParams(entraCall(outbound)!.body).get('code')).toBe(sealedRefresh);
  });

  it('still binds a raw code that names the tenant client through its client_id', async () => {
    const outbound = stubOutbound({ lookup: 'found', tokenTid: OTHER_TENANT });
    const r = await exchange(ENTRA_CODE, { client_id: CLIENT_ID });

    expect(r.status).toBe(400);
    expect(r.json.error).toBe('invalid_grant');
    const entra = entraCall(outbound)!;
    expect(new URL(entra.url).pathname).toBe(`/${TENANT}/oauth2/v2.0/token`);
    expect(new URLSearchParams(entra.body).get('code')).toBe(ENTRA_CODE);
  });
});

describe('sealed refresh tokens of a tenant client', () => {
  it('hands out the refresh token only sealed, never the Entra token', async () => {
    const sealed = await sealedToken();
    expect(sealed).not.toBe(ENTRA_REFRESH);
    expect(isSealedRefreshToken(sealed)).toBe(true);
  });

  it('redeems a sealed token without client_id at the registration tenant and seals the next one', async () => {
    const sealed = await sealedToken();
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await token({ grant_type: 'refresh_token', refresh_token: sealed });

    expect(r.status).toBe(200);
    const entra = outbound.find((o) => o.url.includes('/oauth2/v2.0/token'))!;
    expect(new URL(entra.url).pathname).toBe(`/${TENANT}/oauth2/v2.0/token`);
    expect(entraRefreshToken(outbound)).toBe(ENTRA_REFRESH);
    expect(isSealedRefreshToken(r.json.refresh_token as string)).toBe(true);
  });

  it('accepts the sealed token together with its own client_id', async () => {
    const sealed = await sealedToken();
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await token({ grant_type: 'refresh_token', refresh_token: sealed, client_id: CLIENT_ID });

    expect(r.status).toBe(200);
    expect(entraRefreshToken(outbound)).toBe(ENTRA_REFRESH);
  });

  it('ends a sealed token once the registration is deleted, with or without client_id', async () => {
    const sealed = await sealedToken();
    const forms: Record<string, string>[] = [
      { grant_type: 'refresh_token', refresh_token: sealed },
      { grant_type: 'refresh_token', refresh_token: sealed, client_id: CLIENT_ID },
    ];
    for (const form of forms) {
      const outbound = stubOutbound({ lookup: 'missing' });
      const r = await token(form);
      expect(r.status).toBe(400);
      expect(r.json.error).toBe('invalid_client');
      expect(outbound.some((o) => o.url.includes('/oauth2/v2.0/token'))).toBe(false);
      vi.restoreAllMocks();
      clearTenantClientCache();
    }
  });

  it('refuses a sealed token presented by another client before any outbound call', async () => {
    const sealed = await sealedToken();
    for (const clientId of [`amc_${'f'.repeat(32)}`, 'some-dcr-client', 'https://client.contoso.example/oauth/client-metadata.json']) {
      const outbound = stubOutbound({ lookup: 'found' });
      const r = await token({ grant_type: 'refresh_token', refresh_token: sealed, client_id: clientId });
      expect(r.status).toBe(400);
      expect(r.json.error).toBe('invalid_grant');
      expect(outbound).toHaveLength(0);
      vi.restoreAllMocks();
    }
  });

  it('refuses a tampered sealed token before any outbound call', async () => {
    const parts = (await sealedToken()).split('.');
    parts[3] = (parts[3][0] === 'A' ? 'B' : 'A') + parts[3].slice(1);
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await token({ grant_type: 'refresh_token', refresh_token: parts.join('.') });

    expect(r.status).toBe(400);
    expect(r.json.error).toBe('invalid_grant');
    expect(outbound).toHaveLength(0);
  });

  it('seals the next token when a tenant client still holds a raw one', async () => {
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await token({ grant_type: 'refresh_token', refresh_token: ENTRA_REFRESH, client_id: CLIENT_ID });

    expect(r.status).toBe(200);
    expect(entraRefreshToken(outbound)).toBe(ENTRA_REFRESH);
    expect(isSealedRefreshToken(r.json.refresh_token as string)).toBe(true);
  });
});

describe('/oauth/token — the client a request speaks for', () => {
  const basic = (user: string, password = 'placeholder') => `Basic ${Buffer.from(`${user}:${password}`).toString('base64')}`;
  const entraPath = (outbound: Outbound[]) => new URL(outbound.find((o) => o.url.includes('/oauth2/v2.0/token'))!.url).pathname;
  const CODE_GRANT = { grant_type: 'authorization_code', code: 'c1', code_verifier: VERIFIER, redirect_uri: CALLBACK };

  it('answers a request without a readable body with 400, not a server error', async () => {
    const requests: RequestInit[] = [
      { method: 'POST' },
      { method: 'POST', headers: { 'Content-Type': 'text/plain' }, body: 'grant_type=authorization_code' },
    ];
    for (const init of requests) {
      const res = await fetch(`${baseUrl}/oauth/token`, init);
      expect(res.status).toBe(400);
      expect(((await res.json()) as Record<string, unknown>).error).toBe('invalid_request');
      expect(res.headers.get('cache-control')).toBe('no-store');
    }
  });

  it('keeps the tenant authority and the sealing for a registered client that authenticates with Basic', async () => {
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await token(CODE_GRANT, { Authorization: basic(CLIENT_ID) });

    expect(r.status).toBe(200);
    expect(entraPath(outbound)).toBe(`/${TENANT}/oauth2/v2.0/token`);
    expect(isSealedRefreshToken(r.json.refresh_token as string)).toBe(true);
    // The header's password is a placeholder the client had to enter somewhere; it never reaches Entra.
    expect(outbound.find((o) => o.url.includes('/oauth2/v2.0/token'))!.body).not.toContain('placeholder');
  });

  it('keeps the tenant check for a registered client that authenticates with Basic', async () => {
    stubOutbound({ lookup: 'found', tokenTid: OTHER_TENANT });
    const r = await token(CODE_GRANT, { Authorization: basic(CLIENT_ID) });

    expect(r.status).toBe(400);
    expect(r.json.error).toBe('invalid_grant');
    expect(r.json.access_token).toBeUndefined();
  });

  it('refuses the sealed token of one registration under the Basic id of another', async () => {
    const sealed = await sealedToken();
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await token({ grant_type: 'refresh_token', refresh_token: sealed }, { Authorization: basic(`amc_${'f'.repeat(32)}`) });

    expect(r.status).toBe(400);
    expect(r.json.error).toBe('invalid_grant');
    expect(outbound).toHaveLength(0);
  });

  it('accepts the sealed token under the Basic id of its own registration', async () => {
    const sealed = await sealedToken();
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await token({ grant_type: 'refresh_token', refresh_token: sealed }, { Authorization: basic(CLIENT_ID) });

    expect(r.status).toBe(200);
    expect(entraRefreshToken(outbound)).toBe(ENTRA_REFRESH);
  });

  it('lets the form field win over the header', async () => {
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await token({ grant_type: 'refresh_token', refresh_token: ENTRA_REFRESH, client_id: 'some-dcr-client' }, { Authorization: basic(CLIENT_ID) });

    expect(r.status).toBe(200);
    expect(entraPath(outbound)).toBe('/organizations/oauth2/v2.0/token');
    expect(outbound.some((o) => o.url.includes('/client-registrations/'))).toBe(false);
    expect(r.json.refresh_token).toBe(ENTRA_REFRESH);
  });

  it('reads the Basic scheme in any case and the id form-encoded, as RFC 6749 §2.3.1 sends it', async () => {
    const headers = [
      `basic ${Buffer.from(`${CLIENT_ID}:x`).toString('base64')}`,
      `Basic ${Buffer.from(`${CLIENT_ID.replace(/_/g, '%5F')}:x`).toString('base64')}`,
    ];
    for (const header of headers) {
      const outbound = stubOutbound({ lookup: 'found' });
      const r = await token(CODE_GRANT, { Authorization: header });
      expect(r.status, header).toBe(200);
      expect(entraPath(outbound)).toBe(`/${TENANT}/oauth2/v2.0/token`);
      vi.restoreAllMocks();
      clearTenantClientCache();
    }
  });

  it('accepts a sealed token next to a Basic header that names no registration: the envelope decides', async () => {
    const sealed = await sealedToken();
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await token({ grant_type: 'refresh_token', refresh_token: sealed }, { Authorization: basic('some-dcr-client', 'secret') });

    expect(r.status).toBe(200);
    expect(entraPath(outbound)).toBe(`/${TENANT}/oauth2/v2.0/token`);
    expect(entraRefreshToken(outbound)).toBe(ENTRA_REFRESH);
  });

  it('ignores a Basic header that names no registration, as it always did', async () => {
    const outbound = stubOutbound({ lookup: 'found' });
    const r = await token({ grant_type: 'refresh_token', refresh_token: ENTRA_REFRESH }, { Authorization: basic('some-dcr-client', 'secret') });

    expect(r.status).toBe(200);
    expect(entraPath(outbound)).toBe('/organizations/oauth2/v2.0/token');
    expect(r.json.refresh_token).toBe(ENTRA_REFRESH);
  });

  it('reads a header without a colon and survives one that is broken', async () => {
    // No colon: the whole value is the id.
    let outbound = stubOutbound({ lookup: 'found' });
    let r = await token(CODE_GRANT, { Authorization: `Basic ${Buffer.from(CLIENT_ID).toString('base64')}` });
    expect(r.status).toBe(200);
    expect(entraPath(outbound)).toBe(`/${TENANT}/oauth2/v2.0/token`);
    vi.restoreAllMocks();
    clearTenantClientCache();

    // Not Base64, a broken percent escape, another scheme: each reads as "no client named".
    for (const header of ['Basic %%%', `Basic ${Buffer.from('%E0%A4%A:x').toString('base64')}`, 'Basic', `Bearer ${CLIENT_ID}`]) {
      outbound = stubOutbound({ lookup: 'found' });
      r = await token({ grant_type: 'refresh_token', refresh_token: ENTRA_REFRESH }, { Authorization: header });
      expect(r.status, header).toBe(200);
      expect(entraPath(outbound)).toBe('/organizations/oauth2/v2.0/token');
      vi.restoreAllMocks();
    }
  });
});

// The registration comes from the envelope. So nothing else a token request says or leaves out may
// decide where the code is redeemed, whether the tenant of the token is checked, or how the refresh
// token is handed out.
describe('a sealed code is bound however the token request is written', () => {
  const shapes: [string, (sealed: string) => Promise<TokenAnswer>][] = [
    ['without redirect_uri', (code) => token({ grant_type: 'authorization_code', code, code_verifier: VERIFIER })],
    ['with a scope of its own', (code) => exchange(code, { scope: 'openid offline_access https://graph.microsoft.com/.default' })],
    ['as a JSON body', (code) => tokenRaw(JSON.stringify({ grant_type: 'authorization_code', code, code_verifier: VERIFIER }), 'application/json')],
    ['with parameters nobody defined', (code) => exchange(code, { tenant: OTHER_TENANT, authority: 'organizations', tid: OTHER_TENANT })],
  ];

  for (const [shape, send] of shapes) {
    it(`${shape}: the registration's authority, no token of another organization, the refresh token sealed`, async () => {
      const sealed = await sealedCode();

      let outbound = stubOutbound({ lookup: 'found', tokenTid: OTHER_TENANT });
      const refused = await send(sealed);
      expect(refused.status).toBe(400);
      expect(refused.json.error).toBe('invalid_grant');
      expect(new URL(entraCall(outbound)!.url).pathname).toBe(`/${TENANT}/oauth2/v2.0/token`);
      vi.restoreAllMocks();
      clearTenantClientCache();

      outbound = stubOutbound({ lookup: 'found' });
      const answer = await send(sealed);
      expect(answer.status).toBe(200);
      const entra = entraCall(outbound)!;
      expect(new URL(entra.url).pathname).toBe(`/${TENANT}/oauth2/v2.0/token`);
      expect(new URLSearchParams(entra.body).get('code')).toBe(ENTRA_CODE);
      // The scope is the server's own, never the caller's.
      expect(new URLSearchParams(entra.body).get('scope')).not.toContain('graph.microsoft.com');
      expect(isSealedRefreshToken(answer.json.refresh_token as string)).toBe(true);
    });
  }

  it('opens only the parameter its grant reads', async () => {
    const sealed = await sealedCode();
    stubOutbound({ lookup: 'found' });
    const sealedRefresh = (await exchange(sealed)).json.refresh_token as string;
    vi.restoreAllMocks();
    clearTenantClientCache();

    // A refresh with a raw token: a sealed code riding along is not opened and binds nothing.
    let outbound = stubOutbound({ lookup: 'found' });
    await token({ grant_type: 'refresh_token', refresh_token: 'a-raw-refresh-token', code: sealed });
    expect(new URL(entraCall(outbound)!.url).pathname).toBe('/organizations/oauth2/v2.0/token');
    expect(entraCall(outbound)!.body).not.toContain(ENTRA_CODE);
    vi.restoreAllMocks();

    // A code exchange with a raw code: a sealed refresh token riding along is not opened either.
    outbound = stubOutbound({ lookup: 'found' });
    await exchange('a-raw-code', { refresh_token: sealedRefresh });
    expect(new URL(entraCall(outbound)!.url).pathname).toBe('/organizations/oauth2/v2.0/token');
    expect(entraCall(outbound)!.body).not.toContain(ENTRA_REFRESH);
  });

  it('answers a missing or repeated grant value without failing', async () => {
    stubOutbound({ lookup: 'found' });
    const bodies = [
      `grant_type=authorization_code&code_verifier=${VERIFIER}`,
      `grant_type=authorization_code&code_verifier=${VERIFIER}&code=a&code=b`,
      'grant_type=refresh_token',
      'grant_type=refresh_token&refresh_token=a&refresh_token=b',
    ];
    for (const body of bodies) expect((await tokenRaw(body)).status).toBeLessThan(500);
  });
});
