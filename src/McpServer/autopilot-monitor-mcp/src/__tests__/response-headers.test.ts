/**
 * The headers every answer of this server carries (response-headers.ts). The app here starts the way
 * index.ts does (the baseline first, then the parsers and the OAuth router), runs on an ephemeral
 * server, and is asked what a browser or a client would ask: a document, a refusal that repeats what
 * the request brought, a body no parser reads, a path nobody answers.
 */
import { describe, it, expect, beforeAll, afterAll } from 'vitest';
import express from 'express';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import type { Server } from 'node:http';
import type { AddressInfo } from 'node:net';

process.env.AUTOPILOT_ENTRA_CLIENT_ID ??= '00000000-0000-0000-0000-000000000000';
const { createOAuthRouter } = await import('../oauth.js');
const { applyBaselineResponseHeaders } = await import('../response-headers.js');

let server: Server;
let baseUrl: string;

beforeAll(async () => {
  const app = express();
  applyBaselineResponseHeaders(app);
  app.use(express.json());
  app.use(express.urlencoded({ extended: true }));
  app.use(createOAuthRouter());
  app.get('/health', (_req, res) => { res.json({ status: 'healthy' }); });
  await new Promise<void>((resolve) => { server = app.listen(0, '127.0.0.1', () => resolve()); });
  baseUrl = `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
});

afterAll(async () => {
  await new Promise<void>((resolve) => server.close(() => resolve()));
});

const MARKUP = '<script>alert(1)</script>';
const relayedError = () => fetch(`${baseUrl}/oauth/callback?${new URLSearchParams({ error: 'access_denied', error_description: MARKUP })}`);

const ANSWERS: [what: string, status: number, ask: () => Promise<Response>][] = [
  ['a discovery document', 200, () => fetch(`${baseUrl}/.well-known/oauth-authorization-server`)],
  ['the health check', 200, () => fetch(`${baseUrl}/health`)],
  ['the error a sign-in came back with', 400, relayedError],
  ['a refused parameter value', 400, () => fetch(`${baseUrl}/oauth/authorize?${new URLSearchParams({
    client_id: 'x', redirect_uri: 'https://claude.ai/api/mcp/auth_callback', code_challenge: 'c', code_challenge_method: MARKUP,
  })}`)],
  ['a body no parser reads', 400, () => fetch(`${baseUrl}/oauth/register`, {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{',
  })],
  ['a path nobody answers', 404, () => fetch(`${baseUrl}/nothing-here`)],
];

describe('the headers every answer carries', () => {
  it.each(ANSWERS)('sends nosniff and HSTS, and no X-Powered-By, with %s', async (_what, status, ask) => {
    const res = await ask();
    expect(res.status).toBe(status);
    expect(res.headers.get('x-content-type-options')).toBe('nosniff');
    expect(res.headers.get('strict-transport-security')).toBe('max-age=31536000');
    expect(res.headers.get('x-powered-by')).toBeNull();
  });

  it('answers the error a sign-in came back with as JSON, whatever the error says', async () => {
    const res = await relayedError();
    expect(res.headers.get('content-type')).toMatch(/^application\/json\b/);
    expect(await res.json()).toEqual({ error: 'access_denied', error_description: MARKUP });
  });

  it('is the first thing index.ts mounts', () => {
    const source = readFileSync(fileURLToPath(new URL('../index.ts', import.meta.url)), 'utf8');
    const applied = source.indexOf('\napplyBaselineResponseHeaders(app);\n');
    const firstMount = source.search(/^app\.(use|get|post|all)\(/m);
    expect(applied).toBeGreaterThan(-1);
    expect(firstMount).toBeGreaterThan(applied);
  });
});
