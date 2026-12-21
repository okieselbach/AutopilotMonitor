/**
 * Unit tests for the MCP access guard — the security-critical request gate
 * (review findings H1 / tests-1 / tests-2).
 *
 * accessGuard decides 401 / 403 / 429 and the next()-allow path; checkAccess
 * (exercised through it) is the fail-closed backend check. The code is correct
 * today — these tests exist purely to catch a regression that would open the
 * server: e.g. inverting `!result.allowed`, moving next() into the fail branch,
 * or dropping the fail-closed default on a backend error. With scale-to-zero,
 * "backend unreachable" is a routine condition, not an edge case.
 *
 * No live backend or real token is needed: fetch is stubbed and JWTs are
 * hand-built (the proxy does not verify signatures — the backend does).
 */
import { readFileSync } from 'node:fs';
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import type { Request, Response, NextFunction } from 'express';

/** The refusal line start the backend's usage overview matches (tests/fixtures/mcp-log-lines). */
function refusalLinePrefix(): string {
  const contract = JSON.parse(
    readFileSync(new URL('../../../../../tests/fixtures/mcp-log-lines/fields.json', import.meta.url), 'utf8'),
  ) as { prefixes: { mcp_refusal: string } };
  return contract.prefixes.mcp_refusal;
}

// RATE_LIMIT_PER_MINUTE is read from the environment at module import. Set a low cap so
// the 429 path is cheap to drive, BEFORE the dynamic import resolves.
process.env.MCP_RATE_LIMIT_PER_MINUTE = '2';

const { accessGuard } = await import('../access-guard.js');
// Same ESM singleton the guard uses internally — so the context set by
// runWithCaller inside next() is observable here.
const { isGlobalAdmin, hasGlobalScope, getCurrentToken, isDelegated, getDelegatedTenantIds, canRunRuleDryRun } =
  await import('../client.js');

/** Build an unsigned JWT-shaped token carrying the given claims. */
function makeToken(claims: Record<string, unknown>): string {
  const header = Buffer.from(JSON.stringify({ alg: 'none', typ: 'JWT' })).toString('base64url');
  const payload = Buffer.from(JSON.stringify(claims)).toString('base64url');
  return `${header}.${payload}.sig`;
}

const futureExp = () => Math.floor(Date.now() / 1000) + 3600;

/** A valid (well-formed, unexpired) token for the given upn. */
function validToken(upn: string): string {
  return makeToken({ upn, exp: futureExp() });
}

function mockReq(authHeader?: string): Request {
  return {
    headers: { host: 'mcp.example.com', ...(authHeader ? { authorization: authHeader } : {}) },
    protocol: 'https',
  } as unknown as Request;
}

interface CapturedRes {
  res: Response;
  statusCode: number | null;
  body: unknown;
  headers: Record<string, string>;
}

function mockRes(): CapturedRes {
  const captured: CapturedRes = { res: null as unknown as Response, statusCode: null, body: undefined, headers: {} };
  const res: Partial<Response> = {
    setHeader(name: string, value: string | number | readonly string[]) {
      captured.headers[name] = String(value);
      return this as Response;
    },
    status(code: number) {
      captured.statusCode = code;
      return this as Response;
    },
    json(payload: unknown) {
      captured.body = payload;
      return this as Response;
    },
    // The guard subscribes to 'close' for the cancellation signal; nothing here ever emits it.
    on() {
      return this as Response;
    },
  };
  captured.res = res as Response;
  return captured;
}

interface GuardOutcome {
  nextCalled: boolean;
  /** caller context captured INSIDE next() (only meaningful when nextCalled) */
  ctx?: { token: string | undefined; ga: boolean; scope?: boolean; delegated?: boolean; managed?: string[]; dryRun?: boolean };
  status: number | null;
  body: unknown;
  headers: Record<string, string>;
}

/**
 * Drives accessGuard and resolves once it either sends a response (res.json)
 * or calls next(). The guard's work is async (checkAccess), so we await.
 */
function runGuard(req: Request): Promise<GuardOutcome> {
  return new Promise<GuardOutcome>((resolve, reject) => {
    const cap = mockRes();
    let settled = false;
    const done = (o: GuardOutcome) => {
      if (settled) return;
      settled = true;
      resolve(o);
    };
    // Capture the response when json() is called.
    const origJson = cap.res.json.bind(cap.res);
    cap.res.json = ((payload: unknown) => {
      const r = origJson(payload);
      done({ nextCalled: false, status: cap.statusCode, body: cap.body, headers: cap.headers });
      return r;
    }) as Response['json'];

    const next: NextFunction = () => {
      // Read the per-request caller context from inside the async scope.
      done({
        nextCalled: true,
        ctx: {
          token: getCurrentToken(),
          ga: isGlobalAdmin(),
          scope: hasGlobalScope(),
          delegated: isDelegated(),
          managed: getDelegatedTenantIds(),
          dryRun: canRunRuleDryRun(),
        },
        status: cap.statusCode,
        body: cap.body,
        headers: cap.headers,
      });
    };

    try {
      accessGuard(req, cap.res, next);
    } catch (err) {
      reject(err);
    }
    // Safety net so a hung guard fails the test rather than the runner timing out.
    setTimeout(() => done({ nextCalled: false, status: cap.statusCode, body: cap.body, headers: cap.headers }), 2_000);
  });
}

/** Stub global fetch to return a backend access-check response. */
function stubBackend(opts: { status?: number; body?: unknown; rawText?: string; reject?: boolean }) {
  const fn = vi.fn(async () => {
    if (opts.reject) throw new Error('network down');
    const text = opts.rawText !== undefined ? opts.rawText : JSON.stringify(opts.body ?? {});
    return { status: opts.status ?? 200, text: async () => text } as unknown as Response;
  });
  vi.stubGlobal('fetch', fn);
  return fn;
}

let upnCounterSeed = 0;
/** Unique upn per test → isolates the module-level access cache + rate buckets. */
function uniqueUpn(): string {
  upnCounterSeed += 1;
  return `user${upnCounterSeed}@contoso.com`;
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('accessGuard — 401 (authentication failures)', () => {
  beforeEach(() => stubBackend({ body: { allowed: true } }));

  it('rejects a request with no Authorization header', async () => {
    const out = await runGuard(mockReq());
    expect(out.nextCalled).toBe(false);
    expect(out.status).toBe(401);
    expect(out.headers['WWW-Authenticate']).toContain('oauth-protected-resource');
  });

  it('rejects a non-Bearer Authorization header', async () => {
    const out = await runGuard(mockReq('Basic dXNlcjpwYXNz'));
    expect(out.status).toBe(401);
  });

  it('rejects a token missing the required upn claim', async () => {
    const out = await runGuard(mockReq(`Bearer ${makeToken({ exp: futureExp() })}`));
    expect(out.status).toBe(401);
    expect(out.headers['WWW-Authenticate']).toContain('error="invalid_token"');
  });

  it('rejects a malformed (non-decodable) token', async () => {
    const out = await runGuard(mockReq('Bearer not-a-jwt'));
    expect(out.status).toBe(401);
  });

  it('rejects an expired token before ever calling the backend', async () => {
    const fetchFn = stubBackend({ body: { allowed: true } });
    const expired = makeToken({ upn: 'alice@contoso.com', exp: Math.floor(Date.now() / 1000) - 100 });
    const out = await runGuard(mockReq(`Bearer ${expired}`));
    expect(out.status).toBe(401);
    expect(out.headers['WWW-Authenticate']).toContain('error="invalid_token"');
    expect(fetchFn).not.toHaveBeenCalled();
  });
});

describe('accessGuard — 403 (authorization + fail-closed)', () => {
  it('denies when the backend reports allowed:false and surfaces the reason', async () => {
    stubBackend({ body: { allowed: false, reason: 'not on the MCP whitelist' } });
    const out = await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    expect(out.nextCalled).toBe(false);
    expect(out.status).toBe(403);
    expect((out.body as { reason: string }).reason).toBe('not on the MCP whitelist');
  });

  it('gives a genuine whitelist denial an actionable message naming the user', async () => {
    const upn = uniqueUpn();
    // The backend's reason carries cause AND remedy; the guard surfaces it verbatim.
    const reason = 'User not enabled for MCP usage (account is not on the MCP whitelist — ask the MCP server administrator to whitelist your account)';
    stubBackend({ body: { allowed: false, reason } });
    const out = await runGuard(mockReq(`Bearer ${validToken(upn)}`));
    expect(out.status).toBe(403);
    const body = out.body as { error: string; message: string };
    expect(body.error).toBe('User not enabled for MCP usage');
    // The message must name the account and point at the fix (get whitelisted).
    expect(body.message).toContain(upn);
    expect(body.message).toContain(reason);
    expect(body.message).toMatch(/whitelist/i);
  });

  it('surfaces an organization-level MCP switch-off without whitelist advice', async () => {
    // Tenant closed for MCP by the operator: the recorded reason is the whole story — telling the
    // user to "get whitelisted" would send them chasing a fix that cannot help.
    const upn = uniqueUpn();
    stubBackend({ body: { allowed: false, reason: 'No AI access by customer request' } });
    const out = await runGuard(mockReq(`Bearer ${validToken(upn)}`));
    expect(out.status).toBe(403);
    const body = out.body as { error: string; reason: string; message: string };
    expect(body.reason).toBe('No AI access by customer request');
    expect(body.message).toContain('No AI access by customer request');
    expect(body.message).not.toMatch(/whitelist/i);
  });

  it('surfaces the suspension text when the policy middleware answers with the error envelope', async () => {
    // A suspended home tenant is stopped by the suspension gate BEFORE the auth/mcp handler runs, so
    // the body is the generic ApiErrorResponse (error + code), not the handler's verdict shape.
    const upn = uniqueUpn();
    stubBackend({
      status: 403,
      body: { error: 'Your tenant has been suspended. Please contact support for more information.', code: 'TenantSuspended', correlationId: 'c-1' },
    });
    const out = await runGuard(mockReq(`Bearer ${validToken(upn)}`));
    expect(out.status).toBe(403);
    const body = out.body as { error: string; reason: string; message: string };
    expect(body.reason).toBe('Your tenant has been suspended. Please contact support for more information.');
    expect(body.message).toContain('has been suspended');
    expect(body.reason).not.toBe('denied');
  });

  it('logs the deny branch the backend names, from the cache too', async () => {
    const logSpy = vi.spyOn(console, 'error').mockImplementation(() => {});
    const fetchFn = stubBackend({ body: { allowed: false, reason: 'no role', denialCode: 'no-tenant-role' } });
    const token = validToken(uniqueUpn());
    await runGuard(mockReq(`Bearer ${token}`));
    await runGuard(mockReq(`Bearer ${token}`));
    expect(fetchFn).toHaveBeenCalledTimes(1);
    const lines = logSpy.mock.calls.map((c) => String(c[0])).filter((l) => l.startsWith('[mcp-auth] 403 not-whitelisted'));
    expect(lines).toHaveLength(2);
    for (const line of lines) expect(line).toMatch(/, denial=no-tenant-role\)$/);
  });

  it('logs the envelope code when a gate answered before the handler, and unknown without a usable code', async () => {
    const logSpy = vi.spyOn(console, 'error').mockImplementation(() => {});
    stubBackend({ status: 403, body: { error: 'Your tenant has been suspended.', code: 'TenantSuspended', correlationId: 'c-1' } });
    await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    stubBackend({ body: { allowed: false, reason: 'denied', denialCode: 'no tenant role)\nforged' } });
    await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    stubBackend({ body: { allowed: false, reason: 'denied' } });
    await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    const denials = logSpy.mock.calls
      .map((c) => String(c[0]))
      .filter((l) => l.startsWith('[mcp-auth] 403 not-whitelisted'))
      .map((l) => /denial=([^)]*)\)$/.exec(l)?.[1]);
    expect(denials).toEqual(['TenantSuspended', 'unknown', 'unknown']);
  });

  it('does NOT label an infrastructure failure as a whitelist problem', async () => {
    // A cold/unreachable backend must not tell the user they are "not enabled".
    stubBackend({ reject: true });
    const out = await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    expect(out.status).toBe(403);
    const body = out.body as { error: string; message?: string };
    expect(body.error).not.toBe('User not enabled for MCP usage');
    expect(body.message).toBeUndefined();
  });

  it('fail-closed: denies when the backend fetch throws (tests-2)', async () => {
    // scale-to-zero ⇒ a cold/unreachable backend is routine. checkAccess must
    // resolve allowed:false, never allowed:true.
    stubBackend({ reject: true });
    const out = await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    expect(out.nextCalled).toBe(false);
    expect(out.status).toBe(403);
    expect((out.body as { reason: string }).reason).toMatch(/unavailable/i);
  });

  it('fail-closed: denies when the backend returns an empty body (tests-2)', async () => {
    stubBackend({ status: 502, rawText: '' });
    const out = await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    expect(out.nextCalled).toBe(false);
    expect(out.status).toBe(403);
    expect((out.body as { reason: string }).reason).toMatch(/empty body/i);
  });

  it('fail-closed: treats allowed values other than boolean true as denied', async () => {
    // `allowed: "true"` (string) or `allowed: 1` must NOT be coerced to allow.
    stubBackend({ body: { allowed: 'true' } });
    const out = await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    expect(out.status).toBe(403);
  });
});

describe('accessGuard — allow path', () => {
  it('calls next() exactly once and scopes the caller context (token + GA flag)', async () => {
    const upn = uniqueUpn();
    stubBackend({ body: { allowed: true, accessGrant: 'whitelisted', isGlobalAdmin: true } });
    const token = validToken(upn);
    const out = await runGuard(mockReq(`Bearer ${token}`));

    expect(out.nextCalled).toBe(true);
    expect(out.status).toBeNull(); // no response sent on the allow path
    expect(out.ctx).toEqual({ token, ga: true, scope: true, delegated: false, managed: undefined, dryRun: true });
  });

  it('threads tenantRole=Admin into the context: the rule dry-runs are offered without platform scope', async () => {
    stubBackend({ body: { allowed: true, accessGrant: 'AllMembers', tenantRole: 'Admin' } });
    const out = await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    expect(out.nextCalled).toBe(true);
    expect(out.ctx?.scope).toBe(false);
    expect(out.ctx?.dryRun).toBe(true);
  });

  it('withholds the rule dry-runs from an Operator, a Viewer and a backend that sends no role', async () => {
    for (const body of [
      { allowed: true, accessGrant: 'AllMembers', tenantRole: 'Operator' },
      { allowed: true, accessGrant: 'AllMembers', tenantRole: 'Viewer' },
      { allowed: true, accessGrant: 'AllMembers' },
    ]) {
      stubBackend({ body });
      const out = await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
      expect(out.nextCalled).toBe(true);
      expect(out.ctx?.dryRun, JSON.stringify(body)).toBe(false);
    }
  });

  it('propagates isGlobalAdmin:false through the caller context', async () => {
    stubBackend({ body: { allowed: true, isGlobalAdmin: false } });
    const out = await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    expect(out.nextCalled).toBe(true);
    expect(out.ctx?.ga).toBe(false);
    expect(out.ctx?.scope).toBe(false);
  });

  it('maps globalRole=GlobalReader to global scope WITHOUT global-admin (write) status', async () => {
    stubBackend({ body: { allowed: true, accessGrant: 'GlobalReader', globalRole: 'GlobalReader' } });
    const out = await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    expect(out.nextCalled).toBe(true);
    expect(out.ctx?.ga).toBe(false);   // not a Global Admin
    expect(out.ctx?.scope).toBe(true); // but has cross-tenant read scope
  });

  it('maps globalRole=GlobalAdmin to both global scope and global-admin status', async () => {
    stubBackend({ body: { allowed: true, accessGrant: 'GlobalAdmin', globalRole: 'GlobalAdmin' } });
    const out = await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    expect(out.nextCalled).toBe(true);
    expect(out.ctx?.ga).toBe(true);
    expect(out.ctx?.scope).toBe(true);
  });
});

describe('accessGuard — delegated (MSP) scope', () => {
  it('threads delegatedTenantIds (lowercased) into the caller context, without platform scope', async () => {
    stubBackend({
      body: {
        allowed: true,
        accessGrant: 'DelegatedAdmin',
        delegatedTenantIds: ['AAAA-1111', 'bbbb-2222'],
        delegatedRole: 'DelegatedReader',
      },
    });
    const out = await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));

    expect(out.nextCalled).toBe(true);
    expect(out.ctx?.ga).toBe(false);
    expect(out.ctx?.scope).toBe(false);    // delegated is NOT platform scope
    expect(out.ctx?.delegated).toBe(true);
    expect(out.ctx?.managed).toEqual(['aaaa-1111', 'bbbb-2222']);
  });

  it('keeps the delegated scope on the cached (second) request — one backend call', async () => {
    const token = validToken(uniqueUpn());
    const fetchFn = stubBackend({
      body: { allowed: true, accessGrant: 'DelegatedAdmin', delegatedTenantIds: ['cccc-3333'] },
    });

    const first = await runGuard(mockReq(`Bearer ${token}`));
    const second = await runGuard(mockReq(`Bearer ${token}`));

    expect(fetchFn).toHaveBeenCalledTimes(1);          // served from cache
    expect(first.ctx?.managed).toEqual(['cccc-3333']);
    expect(second.ctx?.managed).toEqual(['cccc-3333']); // scope survived caching
    expect(second.ctx?.delegated).toBe(true);
  });

  it('treats an empty delegatedTenantIds array as non-delegated', async () => {
    stubBackend({ body: { allowed: true, delegatedTenantIds: [] } });
    const out = await runGuard(mockReq(`Bearer ${validToken(uniqueUpn())}`));
    expect(out.ctx?.delegated).toBe(false);
    expect(out.ctx?.managed).toBeUndefined();
  });
});

describe('accessGuard — the backend throttles or fails the access check', () => {
  // The backend's per-minute budget of an account counts its tool calls too, so the access check itself can be
  // the request that gets the 429. That is throttling, not a verdict.
  const backend429 = {
    status: 429,
    body: { error: 'Rate limit exceeded: 150 requests per minute', code: 'RateLimited', correlationId: 'c-9', retryAfterSeconds: 23 },
  };

  it('answers a backend 429 as a rate limit with its retry time, never as "not enabled"', async () => {
    const logSpy = vi.spyOn(console, 'error').mockImplementation(() => {});
    const upn = uniqueUpn();
    stubBackend(backend429);

    const out = await runGuard(mockReq(`Bearer ${validToken(upn)}`));

    expect(out.nextCalled).toBe(false);
    expect(out.status).toBe(429);
    expect(out.headers['Retry-After']).toBe('23');
    const body = out.body as { error: string; retryAfterSeconds: number; message: string };
    expect(body.error).toBe('Rate limit exceeded');
    expect(body.retryAfterSeconds).toBe(23);
    expect(body.message).toContain('~23s');
    // Its own kind: the usage overview counts the backend's THROTTLED line for it, not this server's refusal line.
    const lines = logSpy.mock.calls.map((c) => String(c[0])).filter((l) => l.startsWith('[mcp-auth] 429'));
    expect(lines).toEqual([`[mcp-auth] 429 kind=backend key=${upn} method=?`]);
    expect(lines[0].startsWith(refusalLinePrefix())).toBe(false);
  });

  it('does not cache a backend 429: the next request asks the backend again', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => {});
    const token = validToken(uniqueUpn());
    stubBackend(backend429);
    await runGuard(mockReq(`Bearer ${token}`));

    const fetchFn = stubBackend({ body: { allowed: true } });
    const out = await runGuard(mockReq(`Bearer ${token}`));

    expect(fetchFn).toHaveBeenCalledTimes(1);
    expect(out.nextCalled).toBe(true);
  });

  it('answers a backend failure (5xx) as an unavailable check, uncached', async () => {
    vi.spyOn(console, 'error').mockImplementation(() => {});
    const token = validToken(uniqueUpn());
    stubBackend({ status: 500, body: { error: 'Internal server error', code: 'InternalError', correlationId: 'c-5' } });
    const failed = await runGuard(mockReq(`Bearer ${token}`));

    const fetchFn = stubBackend({ body: { allowed: true } });
    const out = await runGuard(mockReq(`Bearer ${token}`));

    expect(failed.status).toBe(403);
    expect((failed.body as { error: string }).error).toBe('MCP access check unavailable');
    expect(fetchFn).toHaveBeenCalledTimes(1);
    expect(out.nextCalled).toBe(true);
  });
});

describe('accessGuard — 429 (rate limit) and caching', () => {
  it('429s once the per-minute budget is exhausted (cap=2)', async () => {
    const upn = uniqueUpn();
    const token = validToken(upn);
    stubBackend({ body: { allowed: true } });
    const logSpy = vi.spyOn(console, 'error').mockImplementation(() => {});

    const first = await runGuard(mockReq(`Bearer ${token}`));
    const second = await runGuard(mockReq(`Bearer ${token}`));
    const third = await runGuard(mockReq(`Bearer ${token}`));

    expect(first.nextCalled).toBe(true);
    expect(second.nextCalled).toBe(true);
    expect(third.nextCalled).toBe(false);
    expect(third.status).toBe(429);
    expect((third.body as { retryAfterSeconds: number }).retryAfterSeconds).toBe(60);
    // The GA usage overview counts these refusals by the line start and the key (tests/fixtures/mcp-log-lines).
    const refusal = logSpy.mock.calls.map((call) => String(call[0])).find((line) => line.startsWith('[mcp-auth] 429'));
    expect(refusal?.startsWith(`${refusalLinePrefix()}key=${upn} `)).toBe(true);
  });

  it('serves the cached access decision (one backend call across repeat requests)', async () => {
    const token = validToken(uniqueUpn());
    const fetchFn = stubBackend({ body: { allowed: true } });

    await runGuard(mockReq(`Bearer ${token}`));
    await runGuard(mockReq(`Bearer ${token}`));

    // Second request hits the 60s UPN+tokenHash cache — no second backend call.
    expect(fetchFn).toHaveBeenCalledTimes(1);
  });

  it('does not let a forged token reuse a legitimate token cache entry', async () => {
    // Same upn, two different token strings ⇒ distinct cache keys ⇒ two backend
    // calls. This is the F1 guarantee, observed end-to-end through the guard.
    const upn = uniqueUpn();
    const fetchFn = stubBackend({ body: { allowed: true } });

    await runGuard(mockReq(`Bearer ${makeToken({ upn, exp: futureExp(), jti: 'legit' })}`));
    await runGuard(mockReq(`Bearer ${makeToken({ upn, exp: futureExp(), jti: 'forged' })}`));

    expect(fetchFn).toHaveBeenCalledTimes(2);
  });
});

describe('accessGuard — application principals (app-only tokens)', () => {
  // A service principal calls with a client-credentials token it obtained from Entra directly: no upn,
  // idtyp=app, the client id in appid (v1) / azp (v2). The guard keys it as app:<client-id> and lets the
  // backend decide membership — exactly like a person's UPN.
  let appSeed = 0;
  const uniqueAppId = () => `0000000${++appSeed}-0000-4000-8000-000000000000`.slice(-36);
  const appToken = (appId: string, claim: 'appid' | 'azp' = 'appid') =>
    makeToken({ idtyp: 'app', [claim]: appId, oid: 'sp-object-id', tid: 'tenant-1', roles: ['access_as_application'], exp: futureExp() });

  it('admits an app-only token the backend allows and keys the caller on app:<client-id>', async () => {
    const appId = uniqueAppId();
    const fetchFn = stubBackend({ body: { allowed: true, accessGrant: 'AllMembers', upn: `app:${appId}` } });

    const out = await runGuard(mockReq(`Bearer ${appToken(appId, 'azp')}`));

    expect(out.nextCalled).toBe(true);
    expect(fetchFn).toHaveBeenCalledTimes(1);
    expect(out.ctx?.ga).toBe(false);
  });

  it('rejects an app-only token without idtyp (a token without any principal)', async () => {
    const fetchFn = stubBackend({ body: { allowed: true } });
    const out = await runGuard(mockReq(`Bearer ${makeToken({ appid: uniqueAppId(), oid: 'x', exp: futureExp() })}`));
    expect(out.status).toBe(401);
    expect(fetchFn).not.toHaveBeenCalled();
  });

  it('names the service principal and the Members fix in a denial', async () => {
    const appId = uniqueAppId();
    const reason = 'Service principal not enabled for MCP usage (the application is not a member of its tenant — ask a Tenant Admin to add it under Members as a service principal)';
    stubBackend({ body: { allowed: false, reason } });

    const out = await runGuard(mockReq(`Bearer ${appToken(appId)}`));

    expect(out.status).toBe(403);
    const body = out.body as { error: string; message: string };
    expect(body.error).toBe('Service principal not enabled for MCP usage');
    expect(body.message).toContain(appId);
    expect(body.message).toContain(reason);
    expect(body.message).toMatch(/Members/);
    expect(body.message).not.toMatch(/whitelist/i);
  });
});
