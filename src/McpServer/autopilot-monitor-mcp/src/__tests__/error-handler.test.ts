import { describe, it, expect } from 'vitest';
import { toolError } from '../tools/error-handler.js';
import { ApiError, createToolCallContext, runWithToolCallContext } from '../client.js';

describe('toolError', () => {
  it('names the correlation id from the response header on an unstructured 404 (no body id)', () => {
    const err = new ApiError(404, 'not found', 'hdr-cid-1');
    const text = toolError('get_session', { sessionId: 'x' }, err).content[0].text;
    expect(text).toContain('Not found in get_session');
    expect(text).toContain('**Correlation ID**: hdr-cid-1');
  });

  it('prefers the header id over the body id and reads the envelope `code`', () => {
    const err = new ApiError(403, JSON.stringify({ error: 'Access denied.', code: 'CrossTenantAccessDenied', correlationId: 'body-cid' }), 'hdr-cid');
    const text = toolError('find_sessions(by="filters")', {}, err).content[0].text;
    expect(text).toContain('Access denied.');
    expect(text).toContain('**Correlation ID**: hdr-cid');
    expect(text).not.toContain('body-cid');
    expect(text).toContain('**Error code**: CrossTenantAccessDenied');
  });

  it('names the correlation id and the envelope code on a sanitized 5xx', () => {
    const err = new ApiError(500, JSON.stringify({ error: 'QueryTable failed.', code: 'InternalError', correlationId: 'cid-500', hint: 'internal' }), null);
    const text = toolError('query_table', {}, err).content[0].text;
    expect(text).toContain('**Correlation ID**: cid-500');
    expect(text).toContain('**Error code**: InternalError');
    expect(text).not.toContain('QueryTable failed.');
    expect(text).not.toContain('internal');
  });

  it('renders the envelope quota body (error + correlationId) and the upstream code of a KQL rejection', () => {
    const quota = new ApiError(429, JSON.stringify({
      error: "MCP daily request quota exceeded for plan 'community'. Resets at 2026-09-06T00:00:00Z.",
      code: 'QuotaExceeded', correlationId: 'cid-q', quotaExceeded: true, plan: 'community', scope: 'daily', level: 'user', limit: 200, used: 200, resetUtc: '2026-09-06T00:00:00Z',
    }));
    const quotaText = toolError('find_sessions(by="filters")', {}, quota).content[0].text;
    expect(quotaText).toContain("quota exceeded for plan 'community'");
    expect(quotaText).toContain('**Correlation ID**: cid-q');

    const kql = new ApiError(400, JSON.stringify({
      error: "Query could not be parsed at 'takee'", code: 'BadRequest', correlationId: 'cid-k',
      upstreamCode: 'SyntaxError', statusCode: 400, source: 'web', hint: 'Fix the KQL.', upstream: '{"error":{"code":"BadArgumentError"}}',
    }));
    const kqlText = toolError('query_logs(source="telemetry")', { query: 'x' }, kql).content[0].text;
    expect(kqlText).toContain('**Error code**: BadRequest');
    expect(kqlText).toContain('**Upstream code**: SyntaxError');
    expect(kqlText).toContain('BadArgumentError');
  });

  it('detects a real AbortSignal.timeout DOMException (name TimeoutError, non-matching message)', () => {
    // This is exactly what fetch rejects with under AbortSignal.timeout(): the
    // message does NOT contain "TimeoutError", only the name does — so a
    // message-only match would miss it.
    const reason = new DOMException('The operation was aborted due to timeout', 'TimeoutError');
    const res = toolError('get_session', {}, reason);
    expect(res.isError).toBe(true);
    expect(res.content[0].text).toContain('Timeout in get_session');
    expect(res.content[0].text).toContain('narrowing the query');
  });

  it('detects an AbortError DOMException', () => {
    const reason = new DOMException('The operation was aborted', 'AbortError');
    const res = toolError('query_table', {}, reason);
    expect(res.content[0].text).toContain('Timeout in query_table');
  });

  it('does NOT leak exceptionType (CLR type) from a structured 4xx body', () => {
    const err = new ApiError(400, JSON.stringify({
      error: 'Bad request',
      exceptionType: 'System.ArgumentException',
      correlationId: 'abc-123',
      errorCode: 'E42',
    }));
    const res = toolError('find_sessions(by="filters")', {}, err);
    const text = res.content[0].text;
    expect(text).toContain('Bad request');
    expect(text).toContain('abc-123');
    expect(text).toContain('E42');
    expect(text).not.toContain('System.ArgumentException');
    expect(text).not.toContain('Exception type');
  });

  it('renders the upstream store error of a rejected KQL query in full (parity with az)', () => {
    const upstream = JSON.stringify({ error: { message: 'The request had some invalid properties', code: 'BadArgumentError', innererror: { code: 'SyntaxError', message: "Query could not be parsed at 'takee'" } } });
    const err = new ApiError(400, JSON.stringify({
      error: "Query could not be parsed at 'takee'",
      errorCode: 'SyntaxError',
      statusCode: 400,
      source: 'web',
      hint: 'The KQL query has a syntax error.',
      upstream,
    }));
    const text = toolError('query_logs(source="telemetry")', { query: 'pageViews | takee 1' }, err).content[0].text;
    expect(text).toContain("Query could not be parsed at 'takee'");
    expect(text).toContain('SyntaxError');
    expect(text).toContain('**Upstream response**');
    expect(text).toContain('BadArgumentError');
  });

  it('keeps sanitizing a 5xx even when it carries an upstream body', () => {
    const err = new ApiError(502, JSON.stringify({ error: 'store down', errorCode: 'InternalError', upstream: '{"secret":"x"}' }));
    const text = toolError('query_logs(source="telemetry")', {}, err).content[0].text;
    expect(text).toContain('InternalError');
    expect(text).not.toContain('Upstream response');
    expect(text).not.toContain('secret');
  });

  it('gives a friendly 401 message for an unstructured auth failure', () => {
    const err = new ApiError(401, 'Unauthorized');
    const res = toolError('get_metrics', {}, err);
    expect(res.content[0].text).toContain('Authentication required in get_metrics');
    expect(res.content[0].text).toContain('Re-authenticate');
  });

  it('sanitizes 5xx to a generic message but keeps operational handles', () => {
    const err = new ApiError(500, JSON.stringify({
      error: 'boom',
      exceptionType: 'System.NullReferenceException',
      correlationId: 'cid-9',
      errorCode: 'E500',
    }));
    const res = toolError('get_session', {}, err);
    const text = res.content[0].text;
    expect(text).not.toContain('System.NullReferenceException');
    expect(text).not.toContain('boom');
    expect(text).toContain('cid-9');
    expect(text).toContain('E500');
  });

  it('renders the backend MCP quota 429 body instead of "undefined"', () => {
    // McpQuotaExceededResponse carries no `error` key — before this branch the structured-4xx path
    // printed "Error in …: undefined" and the model retried into the same wall.
    const err = new ApiError(429, JSON.stringify({
      quotaExceeded: true,
      plan: 'community',
      scope: 'daily',
      level: 'user',
      limit: 100,
      used: 100,
      resetUtc: '2026-09-03T00:00:00Z',
      message: "MCP daily request quota exceeded for plan 'community'. Resets at 2026-09-03T00:00:00Z.",
    }));
    const res = toolError('find_sessions(by="filters")', {}, err);
    const text = res.content[0].text;
    expect(text).toContain('Quota exceeded in find_sessions(by="filters")');
    expect(text).toContain("quota exceeded for plan 'community'");
    expect(text).toContain('100 of 100 requests used');
    expect(text).toContain('2026-09-03T00:00:00Z');
    expect(text).toContain('larger usage plan');
    expect(text).not.toContain('undefined');
  });

  it('names the organization when the tenant-wide quota is exhausted', () => {
    const err = new ApiError(429, JSON.stringify({
      quotaExceeded: true,
      plan: 'power',
      scope: 'monthly',
      level: 'tenant',
      limit: 60000,
      used: 60000,
      resetUtc: '2026-10-01T00:00:00Z',
      message: "MCP monthly request quota of your organization exceeded (tenant plan 'pro', shared by all its members). Resets at 2026-10-01T00:00:00Z.",
    }));
    const res = toolError('get_session', {}, err);
    const text = res.content[0].text;
    expect(text).toContain('of your organization exceeded');
    expect(text).toContain('tenant level');
    expect(text).toContain('shared by every member of the tenant');
    expect(text).not.toContain('larger usage plan');
  });

  it("ignores a stray targetTenantId on a tenant-level 429 — the block is always the caller's OWN organization", () => {
    // "The budget follows the delegating tenant": every request, a delegated (MSP) read into a managed
    // tenant included, is charged to the caller's home tenant, and the wire body no longer carries
    // targetTenantId. A body that still does (an older backend) must not turn the hint into a
    // managed-tenant one, and the stray id must not surface anywhere in the text.
    const err = new ApiError(429, JSON.stringify({
      quotaExceeded: true,
      plan: 'pro',
      scope: 'daily',
      level: 'tenant',
      limit: 300,
      used: 300,
      resetUtc: '2026-09-03T00:00:00Z',
      message: "MCP daily request quota of your organization exceeded (tenant plan 'pro', shared by all its members). Resets at 2026-09-03T00:00:00Z.",
      targetTenantId: '7aa20c11-0002-4b7c-a1d2-52f3aaaa0002',
    }));
    const res = toolError('find_sessions(by="filters")', {}, err);
    const text = res.content[0].text;
    expect(text).toContain('of your organization exceeded');
    expect(text).toContain('300 of 300 requests used');
    expect(text).toContain('tenant level');
    expect(text).toContain('**Resets at**: 2026-09-03T00:00:00Z');
    expect(text).toContain('shared by every member of the tenant');
    expect(text).not.toContain('7aa20c11-0002-4b7c-a1d2-52f3aaaa0002');
    expect(text).not.toContain('managed tenant');
    expect(text).not.toContain('larger usage plan');
  });
});

describe('toolError: timeout advice inside an operation', () => {
  const timeout = new DOMException('The operation was aborted due to timeout', 'TimeoutError');
  const adviceIn = async (declared: string[], args: Record<string, unknown>) =>
    (await runWithToolCallContext(
      createToolCallContext('demo', 'cid', undefined, { declared: new Set(declared), args, readOnly: true }),
      () => toolError('demo', args, timeout),
    )).content[0].text;

  it('names the arguments that narrow the operation', async () => {
    expect(await adviceIn(['tenantId'], {})).toContain('**Suggestion**: Narrow the query: tenantId (one tenant).');
  });

  it('asks for a later retry when no argument narrows the operation', async () => {
    expect(await adviceIn(['view'], { view: 'list' })).toContain('**Suggestion**: Retry in a minute; no argument narrows this operation.');
  });

  it('names only a smaller page when nothing else narrows a paged operation', async () => {
    expect(await adviceIn(['pageSize'], {})).toContain('**Suggestion**: Retry with a smaller pageSize.');
  });
});
