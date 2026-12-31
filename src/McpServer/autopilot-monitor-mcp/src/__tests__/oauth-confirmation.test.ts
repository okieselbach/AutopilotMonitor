/**
 * The confirmation page of the OAuth proxy and the browser check that follows it (D-466, D-561).
 *
 * Every sign-in gets this server's own page before Entra, and is then held to the browser that saw the
 * page: a cookie set with the page, a signed value in its form, the hash of the cookie in the proxy
 * state, and the cookie again at the callback. The backend lookup of a tenant registration is stubbed;
 * the router runs for real on an ephemeral server, and the requests are those a browser would send.
 */
import { describe, it, expect, beforeAll, afterAll, afterEach, vi } from 'vitest';
import crypto from 'node:crypto';
import express from 'express';
import type { Server } from 'node:http';
import type { AddressInfo } from 'node:net';

process.env.AUTOPILOT_ENTRA_CLIENT_ID ??= '00000000-0000-0000-0000-000000000000';
process.env.MCP_OAUTH_RATE_LIMIT_PER_MINUTE = '100000';
process.env.MCP_OAUTH_TOKEN_RATE_LIMIT_PER_MINUTE = '100000';
const oauth = await import('../oauth.js');
const { createOAuthRouter, signClientId, signState, verifyState, clearTenantClientCache } = oauth;
const { API_BASE_URL } = await import('../config.js');
const { isSealedAuthorizationCode } = await import('../refresh-envelope.js');
const { confirmedState, openPage, pressContinue } = await import('./sign-in-page.js');

const CLAUDE = 'https://claude.ai/api/mcp/auth_callback';
const LOOPBACK = 'http://127.0.0.1:53682/callback';
const REG_ID = '0123456789abcdef0123456789abcdef';
const TENANT_CLIENT = `amc_${REG_ID}`;
const TENANT = '11111111-1111-1111-1111-111111111111';
const REGISTERED = 'https://chat.contoso.example/api/mcp/oauth/callback';
const CHALLENGE = 'E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM';
const ENTRA_CODE = '1.AXoAqGnBexample-entra-authorization-code';
const ENTRA_AUTHORIZE = 'https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize';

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

// The server's log, recorded for the whole file and emptied after every test.
const logged: string[] = [];
const realConsoleError = console.error;
beforeAll(() => {
  console.error = (...args: unknown[]) => { logged.push(args.map(String).join(' ')); };
});
afterAll(() => {
  console.error = realConsoleError;
});

/** The JSON lines of one type the server wrote in the running test. */
const logLines = (type: string) =>
  logged.filter((line) => line.startsWith(`{"type":"${type}"`)).map((line) => JSON.parse(line) as Record<string, unknown>);

afterEach(() => {
  vi.restoreAllMocks();
  vi.useRealTimers();
  clearTenantClientCache();
  logged.length = 0;
});

/** Answers the backend lookup of the tenant registration and lets requests to the test server through. */
function stubRegistration(registration: { name?: string | null; redirectUri?: string } | null = {}): string[] {
  const lookups: string[] = [];
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input: string | URL | Request, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
    if (url.startsWith(baseUrl)) return realFetch(input, init);
    if (!url.startsWith(`${API_BASE_URL}/api/auth/mcp/client-registrations/`)) throw new Error(`unexpected outbound call ${url}`);
    lookups.push(url);
    if (registration === null) return new Response(JSON.stringify({ error: 'not found' }), { status: 404 });
    return new Response(JSON.stringify({
      registrationId: REG_ID, tenantId: TENANT, redirectUri: registration.redirectUri ?? REGISTERED, name: registration.name === undefined ? 'Team chat' : registration.name,
    }), { status: 200 });
  });
  return lookups;
}

/** A sign-in that names this server as its resource, as every client but a tenant registration must. */
function authorizeUrl(clientId: string, redirectUri: string, extra: Record<string, string> = { state: 'client state' }): string {
  const q = new URLSearchParams({
    client_id: clientId, redirect_uri: redirectUri, code_challenge: CHALLENGE, code_challenge_method: 'S256', resource: `${baseUrl}/mcp`, ...extra,
  });
  return `${baseUrl}/oauth/authorize?${q}`;
}

/** The page of a sign-in over the listed Claude callback, by a client that calls itself `name`. */
const claudePage = (name = 'Some client', extra?: Record<string, string>) =>
  openPage(authorizeUrl(signClientId([CLAUDE], name), CLAUDE, extra));

/** Entra's redirect to the callback, as the browser holding `cookie` follows it. */
async function callback(state: string, cookie?: string, code = ENTRA_CODE) {
  const query = new URLSearchParams({ code, state });
  const res = await fetch(`${baseUrl}/oauth/callback?${query}`, { redirect: 'manual', headers: cookie ? { Cookie: cookie } : {} });
  return { status: res.status, location: res.headers.get('location'), setCookie: res.headers.getSetCookie(), text: await res.text() };
}

/** Continue, pressed: the Entra address the browser is sent to, and the proxy state inside it. */
async function confirmed(page: { ticket: string; cookie: string }) {
  const res = await pressContinue(baseUrl, page.ticket, page.cookie);
  expect(res.status).toBe(303);
  const entra = new URL(res.headers.get('location')!);
  return { res, entra, state: entra.searchParams.get('state')! };
}

const refusal = (text: string) => JSON.parse(text) as { error: string; error_description: string };
/** Characters RFC 6749 §5.2 allows in an error_description. */
const ERROR_DESCRIPTION_CHARS = /^[\x20-\x21\x23-\x5B\x5D-\x7E]+$/;

describe('the confirmation page', () => {
  it('answers a sign-in over a listed address with the page instead of sending it to Entra', async () => {
    const page = await claudePage('Totally Microsoft');

    expect(page.status).toBe(200);
    expect(page.headers.get('content-type')).toMatch(/^text\/html; charset=utf-8/);
    expect(page.headers.get('location')).toBeNull();
    expect(page.html).toContain('<title>Connect Claude to Autopilot Monitor</title>');
    expect(page.html).toContain('<h1>Connect Claude to Autopilot Monitor?</h1>');
    expect(page.html).toContain('<div><dt>Assistant</dt><dd>Claude</dd></div>');
    // The address the user added in the assistant: what tells this sign-in apart from one a foreign server started.
    expect(page.html).toContain(`<div><dt>MCP server</dt><dd>${new URL(baseUrl).host}/<wbr>mcp</dd></div>`);
    expect(page.html).toContain('<dd>claude.ai/<wbr>api/<wbr>mcp/<wbr>auth_callback</dd>');
    expect(page.html).toContain(
      '<p class="warn">Only continue if you just started this connection yourself in Claude. Choose Cancel if someone ' +
        'sent you a link to this page, or if the server you added in Claude has a different address.</p>',
    );
    expect(page.html).toContain('<form method="post" action="/oauth/authorize/confirm">');
    expect(page.html).toContain('<button type="submit">Continue to sign-in</button>');
    // The assistant's name is the list entry's. What the client calls itself is not on the page.
    expect(page.html).not.toContain('Totally Microsoft');
    expect(page.html).not.toContain('Registered by your organization');
  });

  it('names a tenant registration by its name, says who registered it, and encodes the name', async () => {
    stubRegistration({ name: '<img src=x onerror=alert(1)> & "Co" \'s' });
    const page = await openPage(authorizeUrl(TENANT_CLIENT, REGISTERED));

    expect(page.status).toBe(200);
    const encoded = '&#60;img src=x onerror=alert(1)&#62; &#38; &#34;Co&#34; &#39;s';
    expect(page.html).toContain(`<h1>Connect &ldquo;${encoded}&rdquo; to Autopilot Monitor?</h1>`);
    expect(page.html).toContain(`<div><dt>Client</dt><dd>${encoded}<span class="note">Registered by your organization</span></dd></div>`);
    expect(page.html).toContain('<dd>chat.contoso.example/<wbr>api/<wbr>mcp/<wbr>oauth/<wbr>callback</dd>');
    expect(page.html).toContain(`<div><dt>MCP server</dt><dd>${new URL(baseUrl).host}/<wbr>mcp</dd></div>`);
    // Its user added no server: the admin who registered the client set it up for this one.
    expect(page.html).toContain(
      '<p class="warn">Only continue if you just started this connection yourself in that client. If someone sent you ' +
        'a link to this page, choose Cancel.</p>',
    );
    expect(page.html).not.toContain('<img');
    expect(page.html).not.toContain('<dt>Assistant</dt>');
  });

  it('shows a registration name without the characters that rearrange a line, and capped', async () => {
    // A right-to-left override, a zero-width space, a line break and a tab inside the name.
    stubRegistration({ name: `Co\u202Epilot\u200B\n\t  chat ${'x'.repeat(100)}` });
    const page = await openPage(authorizeUrl(TENANT_CLIENT, REGISTERED));

    const shown = `Copilot chat ${'x'.repeat(67)}...`;
    expect(shown).toHaveLength(83);
    expect(page.html).toContain(`<dd>${shown}<span class="note">`);
    expect(page.html).not.toMatch(/[\u202E\u200B]/);
  });

  it.each([
    ['nothing but such characters', '\u202E\u200B \u2066'],
    ['empty', ''],
    ['missing', null],
  ])('gives a registration whose name is %s the one name the page has for it', async (_what, name) => {
    stubRegistration({ name });
    const page = await openPage(authorizeUrl(TENANT_CLIENT, REGISTERED));
    expect(page.html).toContain('<h1>Connect &ldquo;Unnamed client&rdquo; to Autopilot Monitor?</h1>');
    expect(page.html).toContain('<dd>Unnamed client<span class="note">');
  });

  it('loads nothing, runs nothing, is never framed, and admits its one style sheet by hash', async () => {
    const page = await claudePage();

    const style = /<style>([\s\S]*?)<\/style>/.exec(page.html)![1];
    const hash = crypto.createHash('sha256').update(style).digest('base64');
    // No form-action: a browser counts the whole redirect chain of the sign-in against it, and that
    // chain leaves this server. A list of targets would block the post without a word.
    expect(page.headers.get('content-security-policy')).toBe(
      `default-src 'none'; style-src 'sha256-${hash}'; frame-ancestors 'none'; base-uri 'none'`,
    );
    expect(page.headers.get('x-frame-options')).toBe('DENY');
    expect(page.headers.get('x-content-type-options')).toBe('nosniff');
    expect(page.headers.get('referrer-policy')).toBe('no-referrer');
    expect(page.headers.get('cache-control')).toBe('no-store');
    // Clients open the sign-in in a popup and watch it; an opener policy would cut that.
    expect(page.headers.get('cross-origin-opener-policy')).toBeNull();
    expect(page.html).not.toMatch(/<script|<link|<img|<iframe|style="|\son[a-z]+=/i);
    expect(page.html.match(/<style>/g)).toHaveLength(1);
  });

  it('sets a cookie no other site can plant or read, for a page left open and the sign-in after it', async () => {
    const page = await claudePage();
    const [name, value] = page.cookie.split('=');

    expect(name).toMatch(/^__Host-amc-signin-[A-Za-z0-9_-]{12}$/);
    expect(value).toMatch(/^[A-Za-z0-9_-]{22}$/);
    expect(page.cookieAttributes).toEqual(expect.arrayContaining(['path=/', 'secure', 'httponly', 'samesite=lax']));
    // Ten minutes until Continue and ten more at Entra: a cookie that ended with the first wait
    // would refuse everyone who took their time on the page.
    expect(page.cookieAttributes).toContain('max-age=1200');
    // `__Host-` allows no Domain attribute; with one the browser drops the cookie.
    expect(page.cookieAttributes.filter((a) => a.startsWith('domain'))).toEqual([]);
    // The page and its form carry the hash of the value, never the value.
    expect(page.html).not.toContain(value);
    expect(Buffer.from(page.ticket.split('.')[0], 'base64url').toString('utf-8')).not.toContain(value);
  });

  it('gives every page a cookie of its own, so two sign-ins in one browser both finish', async () => {
    const first = await claudePage();
    const second = await claudePage();
    expect(first.cookie.split('=')[0]).not.toBe(second.cookie.split('=')[0]);

    // One browser holds both cookies and presses Continue on the older page last.
    const browser = `${first.cookie}; ${second.cookie}`;
    const b = await confirmed({ ticket: second.ticket, cookie: browser });
    const a = await confirmed({ ticket: first.ticket, cookie: browser });
    expect((await callback(a.state, browser)).status).toBe(302);
    expect((await callback(b.state, browser)).status).toBe(302);
  });

  it('leads Cancel back to the checked address with the OAuth refusal', async () => {
    const page = await claudePage();
    expect(page.cancel).toBe(`${CLAUDE}?error=access_denied&state=client+state&iss=${encodeURIComponent(baseUrl)}`);

    const withoutState = await claudePage('Some client', {});
    expect(withoutState.cancel).toBe(`${CLAUDE}?error=access_denied&iss=${encodeURIComponent(baseUrl)}`);
  });

  it('ends the Cancel address of a registration in the fragment its redirect has, and joins a query the address brings', async () => {
    const withQuery = 'https://chat.contoso.example/oauth/callback?instance=a';
    stubRegistration({ redirectUri: withQuery });
    const page = await openPage(authorizeUrl(TENANT_CLIENT, withQuery));
    expect(page.cancel).toBe(`${withQuery}&error=access_denied&state=client+state&iss=${encodeURIComponent(baseUrl)}#_`);
  });

  it('refuses a registration whose address it could not name, instead of showing a page without one', async () => {
    // A host with a quote parses as a URL, and no reader of a page or a log line should meet it.
    const odd = "https://chat.conto'so.example/cb";
    expect(new URL(odd).hostname).toBe("chat.conto'so.example");
    stubRegistration({ redirectUri: odd });
    const page = await openPage(authorizeUrl(TENANT_CLIENT, odd));

    expect(page.status).toBe(400);
    expect(refusal(page.html).error).toBe('invalid_request');
    expect(page.cookie).toBe('');
    expect(logLines('oauth_sign_in')).toEqual([]);
  });
});

describe('a sign-in of an app on the user\'s computer', () => {
  const appPage = (redirectUri = LOOPBACK, name = 'Totally Trusted App') =>
    openPage(authorizeUrl(signClientId([redirectUri], name), redirectUri));

  it('gets the page too: an app without a name, the server, this computer, and how to change the browser', async () => {
    const page = await appPage();

    expect(page.status).toBe(200);
    expect(page.headers.get('location')).toBeNull();
    expect(page.html).toContain('<title>Connect an app on this computer to Autopilot Monitor</title>');
    expect(page.html).toContain('<h1>Connect an app on this computer to Autopilot Monitor?</h1>');
    expect(page.html).toContain(
      '<p class="lead">The app will be able to use Autopilot Monitor on your behalf. It gets the access of the account you sign in with next.</p>',
    );
    expect(page.html).toContain(`<div><dt>MCP server</dt><dd>${new URL(baseUrl).host}/<wbr>mcp</dd></div>`);
    expect(page.html).toContain(
      '<div><dt>Sign-in result goes to</dt><dd>This computer<span class="note">127.0.0.1:53682/<wbr>callback</span></dd></div>',
    );
    expect(page.html).toContain(
      '<p class="warn">Only continue if you just connected this MCP server yourself, for example in Claude Code or VS Code. ' +
        'Choose Cancel if you were connecting a different server: it could get your access to Autopilot Monitor.</p>',
    );
    expect(page.html).toContain(
      '<p class="foot">Wrong browser or profile? Copy the address of this page and open it there before you continue.</p>',
    );
    // Whoever started the sign-in chose the name of the client. It is not on the page.
    expect(page.html).not.toContain('Totally Trusted App');
    expect(page.html).not.toMatch(/<dt>(?:Assistant|Client|App)<\/dt>/);
  });

  it.each([
    ['http://localhost:8787/callback', 'localhost:8787/<wbr>callback'],
    ['http://127.0.0.1:33418', '127.0.0.1:33418/<wbr>'],
    ['http://[::1]:5000/cb', '[::1]:5000/<wbr>cb'],
    ['http://localhost/cb?source=cli', 'localhost/<wbr>cb'],
    ['http://local\thost:33418/<cb>', 'localhost:33418/<wbr>%3Ccb%3E'],
  ])('names the address %s with its port, as parsed and without its query', async (redirectUri, shown) => {
    expect((await appPage(redirectUri)).html).toContain(`<dd>This computer<span class="note">${shown}</span></dd>`);
  });

  it('keeps the advice to copy the address off the pages that warn of a link somebody sent', async () => {
    stubRegistration();
    for (const page of [await claudePage(), await openPage(authorizeUrl(TENANT_CLIENT, REGISTERED))]) {
      expect(page.html).toContain('sent you');
      expect(page.html).not.toContain('Wrong browser or profile');
    }
  });

  it('leads Cancel to the app with the OAuth refusal, and nothing after it', async () => {
    expect((await appPage()).cancel).toBe(`${LOOPBACK}?error=access_denied&state=client+state&iss=${encodeURIComponent(baseUrl)}`);
  });

  it('runs from the page over Entra to the app in the browser that confirmed, one line per step', async () => {
    const page = await appPage();
    const { entra, state } = await confirmed(page);
    expect(`${entra.origin}${entra.pathname}`).toBe(ENTRA_AUTHORIZE);

    const back = await callback(state, page.cookie);
    expect(back.status).toBe(302);
    expect(back.location).toBe(`${LOOPBACK}?code=${encodeURIComponent(ENTRA_CODE)}&state=client+state&iss=${encodeURIComponent(baseUrl)}`);
    expect(logLines('oauth_sign_in').map((line) => [line.stage, line.target, line.page])).toEqual([
      ['authorize', 'loopback', 'shown'],
      ['confirm', 'loopback', 'confirmed'],
      ['callback', 'loopback', 'confirmed'],
    ]);
  });

  it('hands no code to the app when somebody else fetched and confirmed the sign-in', async () => {
    // A foreign MCP server asks for the sign-in itself. The answer is a page, not a way to Entra.
    const page = await appPage();
    expect(page.html).not.toContain('login.microsoftonline.com');
    // It can press Continue itself, take the Entra address apart and send the user's browser there
    // without the account picker. The user has seen nothing, and the callback finds no cookie.
    const { entra, state } = await confirmed(page);
    entra.searchParams.delete('prompt');

    const usersOwnPage = await appPage();
    for (const cookie of [undefined, usersOwnPage.cookie]) {
      const back = await callback(state, cookie);
      expect(back.status).toBe(400);
      expect(back.location).toBeNull();
      expect(back.text).not.toContain(ENTRA_CODE);
      expect(refusal(back.text).error).toBe('access_denied');
    }
    expect(logLines('oauth_confirm_refused')).toEqual([1, 2].map(() => (
      { type: 'oauth_confirm_refused', stage: 'callback', host: '127.0.0.1', path: '/callback', client: 'Totally Trusted App', reason: 'cookie' }
    )));
  });

  it('can move to another browser with the address of the page, until Continue', async () => {
    const address = authorizeUrl(signClientId([LOOPBACK], 'Some client'), LOOPBACK);
    const wrong = await openPage(address);
    const right = await openPage(address);

    const { state } = await confirmed(right);
    // The Entra address no longer moves: the first browser holds a cookie of its own page only.
    expect((await callback(state, wrong.cookie)).status).toBe(400);
    expect((await callback(state, right.cookie)).status).toBe(302);
  });

  it('shows the name of a tenant registration that returns to this computer, and seals its code', async () => {
    const redirectUri = 'http://localhost:3080/api/mcp/oauth/callback';
    stubRegistration({ redirectUri });
    const page = await openPage(authorizeUrl(TENANT_CLIENT, redirectUri));
    expect(page.html).toContain('<h1>Connect &ldquo;Team chat&rdquo; to Autopilot Monitor?</h1>');
    expect(page.html).toContain('<div><dt>Client</dt><dd>Team chat<span class="note">Registered by your organization</span></dd></div>');
    expect(page.html).toContain('<dd>This computer<span class="note">localhost:3080/<wbr>api/<wbr>mcp/<wbr>oauth/<wbr>callback</span></dd>');
    expect(page.html).not.toContain('Wrong browser or profile');
    expect(page.cancel.endsWith('#_')).toBe(true);

    const { entra, state } = await confirmed(page);
    expect(entra.pathname).toBe(`/${TENANT}/oauth2/v2.0/authorize`);
    expect((await callback(state)).status).toBe(400);
    const back = await callback(state, page.cookie);
    expect(back.status).toBe(302);
    expect(isSealedAuthorizationCode(new URL(back.location!).searchParams.get('code')!)).toBe(true);
  });
});

describe('POST /oauth/authorize/confirm', () => {
  it('sends the browser that got the page on to Entra, and the callback hands the code to the listed address', async () => {
    const clientId = signClientId([CLAUDE], 'Some client');
    const page = await openPage(authorizeUrl(clientId, CLAUDE));
    const { res, entra, state } = await confirmed(page);

    expect(res.headers.get('cache-control')).toBe('no-store');
    expect(`${entra.origin}${entra.pathname}`).toBe(ENTRA_AUTHORIZE);
    expect(Object.fromEntries(entra.searchParams)).toMatchObject({
      client_id: process.env.AUTOPILOT_ENTRA_CLIENT_ID,
      response_type: 'code',
      redirect_uri: `${baseUrl}/oauth/callback`,
      code_challenge: CHALLENGE,
      code_challenge_method: 'S256',
      prompt: 'select_account',
    });
    const [, cookieValue] = page.cookie.split('=');
    expect(verifyState(state)).toMatchObject({
      redirectUri: CLAUDE, clientId, originalState: 'client state',
      browser: crypto.createHash('sha256').update(cookieValue).digest('base64url'),
    });

    const back = await callback(state, page.cookie);
    expect(back.status).toBe(302);
    expect(back.location).toBe(`${CLAUDE}?code=${encodeURIComponent(ENTRA_CODE)}&state=client+state&iss=${encodeURIComponent(baseUrl)}`);
  });

  it('runs the same way for a tenant registration: its tenant\'s authority, the code sealed, one lookup', async () => {
    const lookups = stubRegistration();
    const page = await openPage(authorizeUrl(TENANT_CLIENT, REGISTERED));
    const { entra, state } = await confirmed(page);

    expect(entra.pathname).toBe(`/${TENANT}/oauth2/v2.0/authorize`);
    const back = await callback(state, page.cookie);
    expect(back.status).toBe(302);
    const target = new URL(back.location!);
    expect(`${target.origin}${target.pathname}`).toBe(REGISTERED);
    expect(isSealedAuthorizationCode(target.searchParams.get('code')!)).toBe(true);
    expect(back.location!.endsWith('#_')).toBe(true);
    // Continue asks the backend nothing: the page carried what authorize established.
    expect(lookups).toHaveLength(1);
  });

  it('writes one line per step of a confirmed sign-in, each saying how far it got', async () => {
    const page = await openPage(authorizeUrl(signClientId([CLAUDE], 'Some client'), CLAUDE, { resource: `${baseUrl}/mcp` }));
    const { state } = await confirmed(page);
    await callback(state, page.cookie);

    const line = {
      type: 'oauth_sign_in', clientType: 'dcr', client: 'Some client', target: 'listed', assistant: 'Claude',
      host: 'claude.ai', path: '/api/mcp/auth_callback',
    };
    expect(logLines('oauth_sign_in')).toEqual([
      { ...line, stage: 'authorize', resource: 'own', page: 'shown' },
      { ...line, stage: 'confirm', resource: 'own', page: 'confirmed' },
      { ...line, stage: 'callback', page: 'confirmed' },
    ]);
    expect(logLines('oauth_confirm_refused')).toEqual([]);
  });

  it('refuses the form from a browser without the page\'s cookie, and says so in one line', async () => {
    const page = await claudePage('Some client');
    const other = await claudePage();
    const [name] = page.cookie.split('=');
    const cookies = [undefined, other.cookie, `${name}=${other.cookie.split('=')[1]}`, `${name}=`, `${name}`, `x${page.cookie}`];

    for (const cookie of cookies) {
      const res = await pressContinue(baseUrl, page.ticket, cookie);
      expect(res.status, String(cookie)).toBe(400);
      expect(res.headers.get('location')).toBeNull();
      const body = refusal(await res.text());
      expect(body.error).toBe('access_denied');
      expect(body.error_description).toMatch(ERROR_DESCRIPTION_CHARS);
      expect(body.error_description).toContain('Start the connection again in your AI assistant');
    }
    expect(logLines('oauth_confirm_refused')).toEqual(cookies.map(() => (
      { type: 'oauth_confirm_refused', stage: 'confirm', host: 'claude.ai', path: '/api/mcp/auth_callback', client: 'Some client', reason: 'cookie' }
    )));
    // No sign-in line of the confirm step, and nothing that could be taken to Entra.
    expect(logLines('oauth_sign_in').filter((l) => l.stage === 'confirm')).toEqual([]);
  });

  it('finds the page\'s cookie among others, however the header spaces them', async () => {
    const page = await claudePage();
    for (const header of [`a=b; ${page.cookie}; c=d`, `a=b;${page.cookie}`, `  ${page.cookie}  `]) {
      expect((await pressContinue(baseUrl, page.ticket, header)).status, header).toBe(303);
    }
  });

  it('refuses a value this server did not sign: changed, cut, empty, missing, or sent twice', async () => {
    const page = await claudePage();
    const [body, signature] = page.ticket.split('.');
    const grown = Buffer.from(JSON.stringify({
      ...(JSON.parse(Buffer.from(body, 'base64url').toString('utf-8')) as object), redirectUri: 'https://attacker.example/cb',
    })).toString('base64url');
    const forms = [
      `t=${grown}.${signature}`,
      `t=${body}.${signature.slice(0, -1)}${signature.endsWith('A') ? 'B' : 'A'}`,
      `t=${body}`,
      `t=${body}.${signature}.x`,
      't=',
      '',
      `t=${page.ticket}&t=${page.ticket}`,
    ];
    for (const form of forms) {
      const res = await fetch(`${baseUrl}/oauth/authorize/confirm`, {
        method: 'POST', redirect: 'manual',
        headers: { 'Content-Type': 'application/x-www-form-urlencoded', Cookie: page.cookie },
        body: form,
      });
      expect(res.status, form.slice(0, 40)).toBe(400);
      const answer = refusal(await res.text());
      expect(answer.error).toBe('invalid_request');
      expect(answer.error_description).toMatch(/^This confirmation could not be read\./);
      expect(answer.error_description).toMatch(ERROR_DESCRIPTION_CHARS);
    }
    // Nothing in such a form is believed, so the line names no client and no address.
    expect(logLines('oauth_confirm_refused')).toEqual(forms.map(() => (
      { type: 'oauth_confirm_refused', stage: 'confirm', host: '', path: '', client: 'unknown', reason: 'ticket' }
    )));
  });

  it('refuses a form without a body it can read', async () => {
    const res = await fetch(`${baseUrl}/oauth/authorize/confirm`, { method: 'POST', redirect: 'manual' });
    expect(res.status).toBe(400);
    expect(refusal(await res.text()).error).toBe('invalid_request');
  });

  it('takes a page for ten minutes and no longer, and names the client of one left open', async () => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(new Date('2026-12-04T10:00:00Z'));
    const page = await claudePage('Some client');

    vi.setSystemTime(new Date('2026-12-04T10:10:00Z'));
    expect((await pressContinue(baseUrl, page.ticket, page.cookie)).status).toBe(303);

    vi.setSystemTime(new Date('2026-12-04T10:10:01Z'));
    const late = await pressContinue(baseUrl, page.ticket, page.cookie);
    expect(late.status).toBe(400);
    const body = refusal(await late.text());
    expect(body.error).toBe('invalid_request');
    expect(body.error_description).toMatch(/^This confirmation page has expired\./);
    expect(body.error_description).toMatch(ERROR_DESCRIPTION_CHARS);
    expect(logLines('oauth_confirm_refused')).toEqual([
      { type: 'oauth_confirm_refused', stage: 'confirm', host: 'claude.ai', path: '/api/mcp/auth_callback', client: 'Some client', reason: 'expired' },
    ]);
  });

  it('takes no proxy state for the value of a form, and no form value for a proxy state', async () => {
    const page = await claudePage();
    const bound = confirmedState(oauth, { redirectUri: CLAUDE, clientId: signClientId([CLAUDE], 'x') });

    const asForm = await pressContinue(baseUrl, bound.state, bound.cookie);
    expect(asForm.status).toBe(400);
    expect(refusal(await asForm.text()).error_description).toMatch(/could not be read/);

    expect(verifyState(page.ticket)).toBeNull();
    const asState = await callback(page.ticket, page.cookie);
    expect(asState.status).toBe(400);
    expect(refusal(asState.text).error).toBe('invalid_state');
  });

  it('answers only a form post', async () => {
    const page = await claudePage();
    const res = await fetch(`${baseUrl}/oauth/authorize/confirm?t=${encodeURIComponent(page.ticket)}`, { redirect: 'manual', headers: { Cookie: page.cookie } });
    expect(res.status).toBe(404);
  });
});

describe('/oauth/callback — the browser that confirmed', () => {
  it('ends a confirmed sign-in in every browser but the one that confirmed it', async () => {
    const page = await claudePage('Some client');
    const other = await claudePage();
    const { state } = await confirmed(page);
    const [name] = page.cookie.split('=');

    // The Entra link, or the callback address itself, opened elsewhere: no cookie, another sign-in's, a guessed one.
    const cookies = [undefined, other.cookie, `${name}=${other.cookie.split('=')[1]}`];
    for (const cookie of cookies) {
      const back = await callback(state, cookie);
      expect(back.status, String(cookie)).toBe(400);
      expect(back.location).toBeNull();
      expect(back.text).not.toContain(ENTRA_CODE);
      const body = refusal(back.text);
      expect(body.error).toBe('access_denied');
      expect(body.error_description).toMatch(ERROR_DESCRIPTION_CHARS);
      expect(body.error_description).toContain('finish it in the same browser');
    }
    expect(logLines('oauth_confirm_refused')).toEqual(cookies.map(() => (
      { type: 'oauth_confirm_refused', stage: 'callback', host: 'claude.ai', path: '/api/mcp/auth_callback', client: 'Some client', reason: 'cookie' }
    )));
    expect(logLines('oauth_sign_in').filter((l) => l.stage === 'callback')).toEqual([]);

    // The browser that confirmed still finishes.
    expect((await callback(state, page.cookie)).status).toBe(302);
  });

  it('takes no cookie whose name only looks like its own, which a sibling host could set', async () => {
    const page = await claudePage();
    const { state } = await confirmed(page);
    // A browser gives `__Host-` protection to a name that begins with it, byte for byte. A no-break space
    // before it (byte A0, which trim() drops) makes it a cookie any host of the domain may set.
    for (const planted of [`\u00a0${page.cookie}`, `a=b; \u00a0${page.cookie}`, `a=b;  \u00a0 ${page.cookie}`, page.cookie.replace('=', '\u00a0=')]) {
      expect((await pressContinue(baseUrl, page.ticket, planted)).status, JSON.stringify(planted)).toBe(400);
      const back = await callback(state, planted);
      expect(back.status, JSON.stringify(planted)).toBe(400);
      expect(back.location).toBeNull();
    }
    expect((await callback(state, page.cookie)).status).toBe(302);
  });

  it('refuses a proxy state that no confirmation step signed, wherever its result goes', async () => {
    stubRegistration();
    const unconfirmed = [
      { redirectUri: CLAUDE, clientId: signClientId([CLAUDE], 'Some client'), client: 'Some client', host: 'claude.ai', path: '/api/mcp/auth_callback' },
      { redirectUri: REGISTERED, clientId: TENANT_CLIENT, client: TENANT_CLIENT, host: 'chat.contoso.example', path: '/api/mcp/oauth/callback' },
      { redirectUri: LOOPBACK, clientId: signClientId([LOOPBACK], 'Some app'), client: 'Some app', host: '127.0.0.1', path: '/callback' },
    ];
    for (const { redirectUri, clientId } of unconfirmed) {
      // Signed by this server, as a sign-in under way during its update still is; a cookie does not help it.
      const back = await callback(signState({ redirectUri, clientId, resource: 'own' }), (await claudePage()).cookie);
      expect(back.status).toBe(400);
      expect(back.location).toBeNull();
      expect(refusal(back.text).error).toBe('access_denied');
    }
    expect(logLines('oauth_confirm_refused')).toEqual(unconfirmed.map(({ client, host, path }) => (
      { type: 'oauth_confirm_refused', stage: 'callback', host, path, client, reason: 'unbound' }
    )));
  });

  it('forwards no code of a confirmed sign-in whose state does not record that it named this server', async () => {
    // Confirmed before this server was updated: the cookie is right, the record of the check is missing.
    const bound = confirmedState(oauth, { redirectUri: CLAUDE, clientId: signClientId([CLAUDE], 'Some client'), resource: undefined });
    const back = await callback(bound.state, bound.cookie);
    expect(back.status).toBe(400);
    expect(back.location).toBeNull();
    expect(refusal(back.text).error).toBe('invalid_target');
    expect(back.setCookie).toEqual([]);
    expect(logLines('oauth_resource_refused')).toEqual([
      { type: 'oauth_resource_refused', stage: 'callback', resourceHost: '', client: 'Some client', reason: 'missing' },
    ]);
  });

  it('checks the browser before it looks anything up', async () => {
    const lookups = stubRegistration();
    const bound = confirmedState(oauth, { redirectUri: REGISTERED, clientId: TENANT_CLIENT });

    expect((await callback(bound.state)).status).toBe(400);
    expect(lookups).toEqual([]);
    expect((await callback(bound.state, bound.cookie)).status).toBe(302);
    expect(lookups).toHaveLength(1);
  });

  it('takes the cookie back when it hands the code on, so the state opens nothing in a browser that obeys', async () => {
    const page = await claudePage();
    const { state } = await confirmed(page);
    const [name] = page.cookie.split('=');

    const back = await callback(state, page.cookie);
    expect(back.status).toBe(302);
    expect(back.setCookie).toHaveLength(1);
    const [cleared, ...attributes] = back.setCookie[0].split(/;\s*/);
    expect(cleared).toBe(`${name}=`);
    // A `__Host-` cookie is replaced only by one that meets the same rules.
    expect(attributes.map((a) => a.toLowerCase())).toEqual(expect.arrayContaining(['path=/', 'secure', 'httponly', 'samesite=lax', 'expires=thu, 01 jan 1970 00:00:00 gmt']));

    expect((await callback(state)).status).toBe(400);
  });

  it('keeps the cookie of a sign-in it refuses', async () => {
    stubRegistration(null);
    const bound = confirmedState(oauth, { redirectUri: REGISTERED, clientId: TENANT_CLIENT });
    const back = await callback(bound.state, bound.cookie);
    expect(back.status).toBe(400);
    expect(refusal(back.text).error).toBe('invalid_client');
    expect(back.setCookie).toEqual([]);
  });

  it('refuses a proxy state that names no client', async () => {
    const withoutClient = signState({ redirectUri: LOOPBACK } as Parameters<typeof signState>[0]);
    expect(verifyState(withoutClient)).toBeNull();
    const back = await callback(withoutClient);
    expect(back.status).toBe(400);
    expect(refusal(back.text).error).toBe('invalid_state');
  });
});
