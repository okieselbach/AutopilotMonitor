/**
 * Router-level tests for Client ID Metadata Documents on the OAuth proxy:
 * /oauth/authorize and /oauth/callback accept an https URL as client_id,
 * resolve the document (I/O injected via the cimd test seam), and enforce the
 * same redirect_uri binding + host allowlist as dynamic registration. The
 * dynamic-registration path is re-asserted to still work next to it.
 */
import { describe, it, expect, beforeAll, afterAll, beforeEach, vi } from 'vitest';
import express from 'express';
import type { Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { setClientMetadataDepsForTests } from '../cimd.js';

process.env.AUTOPILOT_ENTRA_CLIENT_ID ??= '00000000-0000-0000-0000-000000000000';
process.env.MCP_OAUTH_RATE_LIMIT_PER_MINUTE = '100000';
process.env.MCP_OAUTH_TOKEN_RATE_LIMIT_PER_MINUTE = '100000';
const oauth = await import('../oauth.js');
const { createOAuthRouter, signClientId } = oauth;
const { confirmedState, openPage, pressContinue } = await import('./sign-in-page.js');

const CLIENT_ID = 'https://app.example.test/oauth/client.json';
const CHALLENGE = 'E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM';

let server: Server;
let baseUrl: string;
const fetchImpl = vi.fn<typeof fetch>();

function doc(redirectUris: string[], clientId = CLIENT_ID): Response {
  return new Response(JSON.stringify({ client_id: clientId, client_name: 'Example', redirect_uris: redirectUris }), {
    status: 200,
    headers: { 'content-type': 'application/json' },
  });
}

beforeAll(async () => {
  const app = express();
  app.use(express.json());
  app.use(express.urlencoded({ extended: true }));
  app.use(createOAuthRouter());
  await new Promise<void>((resolve) => {
    server = app.listen(0, '127.0.0.1', () => resolve());
  });
  baseUrl = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
});

afterAll(async () => {
  setClientMetadataDepsForTests();
  await new Promise<void>((resolve) => server.close(() => resolve()));
});

beforeEach(() => {
  fetchImpl.mockReset();
  setClientMetadataDepsForTests({ fetchImpl });
});

/** A sign-in that names this server as its resource, as every client but a tenant registration must. */
function authorizeUrl(params: Record<string, string>): string {
  const q = new URLSearchParams({ response_type: 'code', code_challenge: CHALLENGE, code_challenge_method: 'S256', resource: `${baseUrl}/mcp`, ...params });
  return `${baseUrl}/oauth/authorize?${q}`;
}
const authorize = (params: Record<string, string>) => fetch(authorizeUrl(params), { redirect: 'manual' });

describe('RFC 8414 metadata', () => {
  it('advertises client_id_metadata_document_supported next to the (fallback) registration_endpoint', async () => {
    const json = (await (await fetch(`${baseUrl}/.well-known/oauth-authorization-server`)).json()) as Record<string, unknown>;
    expect(json.client_id_metadata_document_supported).toBe(true);
    expect(json.registration_endpoint).toBe(`${baseUrl}/oauth/register`);
  });

  it('lists the one protected resource it issues tokens for, the resource its protected resource metadata names', async () => {
    const json = (await (await fetch(`${baseUrl}/.well-known/oauth-authorization-server`)).json()) as Record<string, unknown>;
    const resource = (await (await fetch(`${baseUrl}/.well-known/oauth-protected-resource/mcp`)).json()) as Record<string, unknown>;
    expect(json.protected_resources).toEqual([`${baseUrl}/mcp`]);
    expect(json.protected_resources).toEqual([resource.resource]);
  });
});

describe('/oauth/authorize with a metadata-document client_id', () => {
  it('fetches the document and goes on over the page to Entra when the redirect_uri is listed and allow-listed', async () => {
    fetchImpl.mockResolvedValue(doc(['http://127.0.0.1:3000/callback']));
    const page = await openPage(authorizeUrl({ client_id: CLIENT_ID, redirect_uri: 'http://127.0.0.1:49152/callback', state: 'xyz' }));
    expect(page.status).toBe(200);
    const res = await pressContinue(baseUrl, page.ticket, page.cookie);
    expect(res.status).toBe(303);
    const location = new URL(res.headers.get('location') ?? '');
    expect(location.pathname).toMatch(/\/oauth2\/v2\.0\/authorize$/);
    expect(location.searchParams.get('code_challenge')).toBe(CHALLENGE);
    expect(fetchImpl).toHaveBeenCalledTimes(1);
    expect(String(fetchImpl.mock.calls[0][0])).toBe(CLIENT_ID);
  });

  it('rejects a redirect_uri the document does not list (invalid_request)', async () => {
    fetchImpl.mockResolvedValue(doc(['http://127.0.0.1:3000/callback']));
    const res = await authorize({ client_id: CLIENT_ID, redirect_uri: 'http://127.0.0.1:3000/other' });
    expect(res.status).toBe(400);
    expect(((await res.json()) as { error: string }).error).toBe('invalid_request');
  });

  it('keeps the host allowlist in force even when the document lists the URI (open-redirect containment)', async () => {
    fetchImpl.mockResolvedValue(doc(['https://evil.example.test/callback']));
    const res = await authorize({ client_id: CLIENT_ID, redirect_uri: 'https://evil.example.test/callback' });
    expect(res.status).toBe(400);
    expect(((await res.json()) as { error: string }).error).toBe('invalid_request');
    // Refused by the allowlist BEFORE the document is even fetched.
    expect(fetchImpl).not.toHaveBeenCalled();
  });

  it('refuses a sign-in for another server before the document is fetched, and names the document as the client', async () => {
    const spy = vi.spyOn(console, 'error').mockImplementation(() => {});
    try {
      const res = await authorize({ client_id: CLIENT_ID, redirect_uri: 'http://127.0.0.1:3000/callback', resource: 'https://mcp.rogue.example.test/mcp' });
      expect(res.status).toBe(400);
      expect(((await res.json()) as { error: string }).error).toBe('invalid_target');
      expect(fetchImpl).not.toHaveBeenCalled();
      const line = spy.mock.calls.map((call) => String(call[0])).find((l) => l.startsWith('{"type":"oauth_resource_refused"'));
      expect(JSON.parse(line ?? '{}')).toEqual({
        type: 'oauth_resource_refused', stage: 'authorize', resourceHost: 'mcp.rogue.example.test', client: CLIENT_ID, reason: 'foreign',
      });
    } finally {
      spy.mockRestore();
    }
  });

  it('writes the sign-in line of a document client with the name its document gives', async () => {
    fetchImpl.mockResolvedValue(doc(['http://127.0.0.1:3000/callback']));
    const spy = vi.spyOn(console, 'error').mockImplementation(() => {});
    try {
      const res = await authorize({ client_id: CLIENT_ID, redirect_uri: 'http://127.0.0.1:3000/callback', resource: `${baseUrl}/mcp` });
      expect(res.status).toBe(200);
      const line = spy.mock.calls.map((call) => String(call[0])).find((l) => l.startsWith('{"type":"oauth_sign_in"'));
      expect(JSON.parse(line ?? '{}')).toEqual({
        type: 'oauth_sign_in', stage: 'authorize', clientType: 'cimd', client: 'Example', target: 'loopback', host: '127.0.0.1', path: '/callback', resource: 'own', page: 'shown',
      });
    } finally {
      spy.mockRestore();
    }
  });

  it('answers invalid_client when the document is unreachable or its client_id mismatches', async () => {
    fetchImpl.mockResolvedValueOnce(new Response('nope', { status: 503 }));
    let res = await authorize({ client_id: CLIENT_ID, redirect_uri: 'http://127.0.0.1:3000/callback' });
    expect(res.status).toBe(400);
    expect(((await res.json()) as { error: string }).error).toBe('invalid_client');

    setClientMetadataDepsForTests({ fetchImpl }); // clears the negative cache
    fetchImpl.mockResolvedValueOnce(doc(['http://127.0.0.1:3000/callback'], 'https://app.example.test/oauth/OTHER.json'));
    res = await authorize({ client_id: CLIENT_ID, redirect_uri: 'http://127.0.0.1:3000/callback' });
    expect(res.status).toBe(400);
    expect(((await res.json()) as { error: string }).error).toBe('invalid_client');
  });

  it('answers invalid_client_metadata for a malformed document', async () => {
    fetchImpl.mockResolvedValue(new Response('{"client_id":"' + CLIENT_ID + '"}', { status: 200, headers: { 'content-type': 'application/json' } }));
    const res = await authorize({ client_id: CLIENT_ID, redirect_uri: 'http://127.0.0.1:3000/callback' });
    expect(res.status).toBe(400);
    expect(((await res.json()) as { error: string }).error).toBe('invalid_client_metadata');
  });

  it('refuses a client_id whose host resolves privately (SSRF gate on the production fetch path)', async () => {
    const resolve = vi.fn(async () => ['10.0.0.8']);
    setClientMetadataDepsForTests({ resolve });
    const res = await authorize({ client_id: CLIENT_ID, redirect_uri: 'http://127.0.0.1:3000/callback' });
    expect(res.status).toBe(400);
    expect(((await res.json()) as { error: string }).error).toBe('invalid_client');
    expect(resolve).toHaveBeenCalledTimes(1);
    expect(resolve).toHaveBeenCalledWith('app.example.test');
  });

  it('still accepts a dynamically registered (HMAC) client_id next to CIMD', async () => {
    const res = await authorize({ client_id: signClientId(['http://127.0.0.1:3000/callback'], 'dcr'), redirect_uri: 'http://127.0.0.1:3000/callback' });
    expect(res.status).toBe(200);
    expect(fetchImpl).not.toHaveBeenCalled();
  });
});

describe('/oauth/callback with a metadata-document client_id in the signed state', () => {
  it('re-checks the document (cache) and forwards code + iss to the registered redirect_uri', async () => {
    fetchImpl.mockResolvedValue(doc(['http://127.0.0.1:3000/callback']));
    const { state, cookie } = confirmedState(oauth, { originalState: 'orig', redirectUri: 'http://127.0.0.1:3000/callback', clientId: CLIENT_ID });
    const res = await fetch(`${baseUrl}/oauth/callback?code=abc&state=${encodeURIComponent(state)}`, { redirect: 'manual', headers: { Cookie: cookie } });
    expect(res.status).toBe(302);
    const location = new URL(res.headers.get('location') ?? '');
    expect(location.origin + location.pathname).toBe('http://127.0.0.1:3000/callback');
    expect(location.searchParams.get('code')).toBe('abc');
    expect(location.searchParams.get('state')).toBe('orig');
    expect(location.searchParams.get('iss')).toBe(baseUrl);
  });

  it('fails closed when the document no longer lists the redirect_uri', async () => {
    fetchImpl.mockResolvedValue(doc(['http://127.0.0.1:3000/elsewhere']));
    const { state, cookie } = confirmedState(oauth, { redirectUri: 'http://127.0.0.1:3000/callback', clientId: CLIENT_ID });
    const res = await fetch(`${baseUrl}/oauth/callback?code=abc&state=${encodeURIComponent(state)}`, { redirect: 'manual', headers: { Cookie: cookie } });
    expect(res.status).toBe(400);
    expect(((await res.json()) as { error: string }).error).toBe('invalid_request');
  });
});
