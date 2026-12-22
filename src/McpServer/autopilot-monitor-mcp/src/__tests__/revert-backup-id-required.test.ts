/**
 * manage_tenant_config(action="revert") takes an explicit backupId — no "latest" default. Every
 * revert snapshots the current state first, so a retried revert without an id would restore the
 * snapshot the previous revert had just created and undo it. With a fixed id the same call is a
 * no-op twice.
 *
 * The wire schema cannot carry the requirement (action="update" shares the flat schema and takes no
 * backupId), so the operation's own validation in the handler is what refuses the call.
 */
import { describe, it, expect, beforeEach, vi } from 'vitest';
import { z } from 'zod';

const { apiFetchMock } = vi.hoisted(() => ({ apiFetchMock: vi.fn() }));

vi.mock('../client.js', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../client.js')>()),
  apiFetch: apiFetchMock,
}));

import { captureTools, resultText, ROLES } from './helpers/catalog-harness.js';

const TENANT = 'a1b2c3d4-e5f6-7890-abcd-ef1234567890';

const revert = (args: Record<string, unknown>) =>
  captureTools(ROLES.globalAdmin).manage_tenant_config.handler({ action: 'revert', tenantId: TENANT, reason: 'undo', ...args });

describe('manage_tenant_config(action="revert") — backupId is required', () => {
  beforeEach(() => apiFetchMock.mockReset());

  it('refuses a revert without backupId or with an empty one before any request; runs a named snapshot', async () => {
    for (const args of [{}, { backupId: '' }]) {
      const refused = await revert(args);
      expect(refused.isError).toBe(true);
      expect(resultText(refused)).toMatch(
        /^MCP error -32602: Input validation error: Invalid arguments for tool manage_tenant_config\(action="revert"\): backupId: /);
    }
    expect(apiFetchMock).not.toHaveBeenCalled();

    apiFetchMock.mockResolvedValueOnce({ success: true });
    const named = await revert({ backupId: '20260910T000000Z_abcd1234' });
    expect(named.isError).toBeFalsy();
    expect(apiFetchMock).toHaveBeenCalledTimes(1);
  });

  it('tells the model the id is required and no longer advertises a latest default', () => {
    const { description, inputSchema } = captureTools(ROLES.globalAdmin).manage_tenant_config;
    expect(description).toContain('backupId required');
    expect(description).not.toContain('latest by default');
    expect(z.globalRegistry.get(inputSchema.shape.backupId)?.description).toMatch(/^REQUIRED for revert: /);
  });
});
