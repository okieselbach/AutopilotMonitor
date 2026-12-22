/**
 * find_sessions(by="event") reads the EventTypeIndex, and the backend fills a page past index rows
 * of deleted sessions within a budget per call. A page that spends the budget before the first
 * session is empty and still carries a nextLink (`partial`), so the operation must go through the
 * same auto-exhausting scan as find_sessions(by="filters") instead of a single fetch. The scan seam
 * is the observable here.
 */
import { describe, it, expect, beforeEach, vi } from 'vitest';

const { scanMock } = vi.hoisted(() => ({ scanMock: vi.fn() }));

vi.mock('../client.js', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../client.js')>();
  return { ...actual, scanWithTimeoutFallback: scanMock };
});

import { captureTools, ROLES, resultText, type ToolHandler } from './helpers/catalog-harness.js';

function sessionsByEvent(): ToolHandler {
  const { find_sessions } = captureTools(ROLES.globalAdmin);
  return (args) => find_sessions.handler({ by: 'event', ...args });
}

const PAGE = { count: 1, sessions: [{ sessionId: 's1', tenantId: 't1' }], scannedPages: 3 };

describe('find_sessions(by="event") — auto-exhausts empty-but-continuable pages', () => {
  beforeEach(() => {
    scanMock.mockReset();
    scanMock.mockResolvedValue(PAGE);
  });

  it('reaches the backend through the scanning fetch, not a single apiFetch', async () => {
    const result = await sessionsByEvent()({ eventType: 'app_install_failed' });

    expect(result.isError).toBeFalsy();
    expect(scanMock).toHaveBeenCalledTimes(1);
    // Global vs tenant route follows the request's routing context, not the registration flag.
    const [path, basePath] = scanMock.mock.calls[0] as [string, string];
    expect(basePath).toMatch(/^\/api\/(global\/)?search\/sessions-by-event$/);
    expect(path.startsWith(`${basePath}?`)).toBe(true);
    expect(path).toContain('eventType=app_install_failed');
    expect(resultText(result)).toContain('"scannedPages":3');
  });

  it('keeps the nextLink cursor when continuing', async () => {
    const next = '/api/search/sessions-by-event?eventType=app_install_failed&pageSize=50&continuation=c1';
    await sessionsByEvent()({ eventType: 'app_install_failed', tenantId: 'aaaaaaaa-0000-4000-8000-00000000000a', continuation: next });

    const [path] = scanMock.mock.calls[0] as [string, string];
    expect(path).toContain('continuation=c1');
    expect(path).toContain('eventType=app_install_failed');
  });
});
