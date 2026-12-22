/**
 * Handler tests for test_rule (tools/rules.ts): request shape of the dry-run POSTs,
 * interpolation of the returned trace, and mode="validate"'s local (no-backend) behaviour.
 */
import { describe, it, expect, beforeEach } from 'vitest';
import { vi } from 'vitest';
import type { z } from 'zod';
import type { CatalogContext } from '../tools/catalog.js';
import { captureTools, ROLES, resultText, type ToolHandler } from './helpers/catalog-harness.js';

const { apiFetchMock } = vi.hoisted(() => ({ apiFetchMock: vi.fn() }));
vi.mock('../client.js', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../client.js')>();
  return { ...actual, apiFetch: apiFetchMock };
});

/** The handler tests below act as a Tenant Admin, who gets all three modes. */
function testRule(role: CatalogContext = ROLES.tenantAdmin): ToolHandler {
  return captureTools(role).test_rule.handler;
}

/** The modes the role's test_rule lists. */
function modes(role: CatalogContext): string[] {
  return (captureTools(role).test_rule.inputSchema.shape.mode as z.ZodEnum).options.map(String).sort();
}

const SESSION = 'b2c3d4e5-f6a7-8901-bcde-f12345678901';

const ANALYZE_DRAFT = {
  ruleId: 'ANALYZE-APP-101',
  title: 'Repeated install failures',
  severity: 'high',
  category: 'apps',
  conditions: [
    { signal: 'app_failure', source: 'event_type', eventType: 'app_install_failed', operator: 'exists', value: '', required: true },
  ],
  explanation: 'App {{appName}} failed with {{errorCode}}.',
  remediation: [{ title: 'Check {{appName}}', steps: ['Inspect error {{errorCode}}'] }],
};

beforeEach(() => {
  apiFetchMock.mockReset();
});

describe('test_rule(mode="session")', () => {
  it('POSTs sessionId + rule to the dryrun endpoint and interpolates the response', async () => {
    apiFetchMock.mockResolvedValue({
      success: true,
      sessionId: SESSION,
      result: {
        verdict: 'fired',
        finalConfidence: 65,
        matchedConditions: {
          app_failure: { eventType: 'app_install_failed', appName: 'Contoso App', errorCode: '0x80070005' },
        },
      },
    });

    const res = await testRule()({ mode: 'session', sessionId: SESSION, rule: ANALYZE_DRAFT });

    expect(apiFetchMock).toHaveBeenCalledTimes(1);
    const [path, init] = apiFetchMock.mock.calls[0] as [string, RequestInit];
    expect(path).toBe('/api/rules/analyze/dryrun');
    expect(init.method).toBe('POST');
    const body = JSON.parse(String(init.body));
    expect(body.sessionId).toBe(SESSION);
    expect(body.rule.ruleId).toBe('ANALYZE-APP-101');

    expect(res.isError).toBeFalsy();
    const payload = JSON.parse(resultText(res));
    expect(payload.result.verdict).toBe('fired');
    expect(payload.interpolatedExplanation).toBe('App Contoso App failed with 0x80070005.');
    expect(payload.interpolatedRemediation[0].title).toBe('Check Contoso App');
    expect(payload.interpolatedRemediation[0].steps[0]).toBe('Inspect error 0x80070005');
    expect(payload).not.toHaveProperty('placeholdersNotFilled');
  });

  it('names the placeholders a fired rule leaves in its text', async () => {
    apiFetchMock.mockResolvedValue({
      success: true, sessionId: SESSION,
      result: { verdict: 'fired', matchedConditions: { app_failure: { eventType: 'app_install_failed', appName: 'Contoso App' } } },
    });

    const payload = JSON.parse(resultText(await testRule()({ mode: 'session', sessionId: SESSION, rule: ANALYZE_DRAFT })));

    expect(payload.interpolatedExplanation).toBe('App Contoso App failed with {{errorCode}}.');
    expect(payload.placeholdersNotFilled).toEqual(['{{errorCode}}']);
  });

  it('leaves tokens untouched when the dry-run produced no evidence', async () => {
    apiFetchMock.mockResolvedValue({
      success: true,
      sessionId: SESSION,
      result: { verdict: 'required_condition_not_met', matchedConditions: {} },
    });

    const res = await testRule()({ mode: 'session', sessionId: SESSION, rule: ANALYZE_DRAFT });
    const payload = JSON.parse(resultText(res));
    expect(payload.interpolatedExplanation).toBe('App {{appName}} failed with {{errorCode}}.');
    expect(payload).not.toHaveProperty('placeholdersNotFilled');
  });

  it('surfaces backend errors via toolError (no throw)', async () => {
    apiFetchMock.mockRejectedValue(new Error('boom'));
    const res = await testRule()({ mode: 'session', sessionId: SESSION, rule: ANALYZE_DRAFT });
    expect(res.isError).toBe(true);
  });

  it('waits out a full gate once and hands a stop through with its reason and note', async () => {
    apiFetchMock.mockResolvedValue({
      success: true,
      sessionId: SESSION,
      result: {
        verdict: 'stopped',
        stopReason: 'regex_timeout',
        stopNote: "conditions[0] ('app_failure'): a regex hit the 2 s match timeout on this session's data",
      },
    });

    const res = await testRule()({ mode: 'session', sessionId: SESSION, rule: ANALYZE_DRAFT });

    // The dry-run has no side effects, so apiFetch may retry the POST once on 429 (Retry-After ≤ 10 s).
    const [, init] = apiFetchMock.mock.calls[0] as [string, { retry?: boolean }];
    expect(init.retry).toBe(true);
    const payload = JSON.parse(resultText(res));
    expect(payload.result.verdict).toBe('stopped');
    expect(payload.result.stopReason).toBe('regex_timeout');
    expect(payload.result.stopNote).toContain('conditions[0]');
  });
});

describe('test_rule(mode="log_pattern")', () => {
  it('waits out a full gate once: the pattern test is pure compute', async () => {
    apiFetchMock.mockResolvedValue({ success: true, format: 'text', result: { matchCount: 1, parseFailureCount: 0, timeoutCount: 0, lines: [], notes: [] } });

    await testRule()({ mode: 'log_pattern', pattern: 'a', sampleLines: ['a'], format: 'text' });

    const [path, init] = apiFetchMock.mock.calls[0] as [string, { method?: string; retry?: boolean }];
    expect(path).toBe('/api/rules/gather/test-pattern');
    expect(init.method).toBe('POST');
    expect(init.retry).toBe(true);
  });
});

describe('registration by role', () => {
  it('a Tenant Admin (or platform role) gets mode="validate" plus both dry-runs', () => {
    expect(modes(ROLES.tenantAdmin)).toEqual(['log_pattern', 'session', 'validate']);
    expect(modes(ROLES.globalReader)).toEqual(['log_pattern', 'session', 'validate']);
  });

  it('an Operator or Viewer gets mode="validate" only, and its next step hands the draft to a Tenant Admin', async () => {
    expect(modes(ROLES.tenantUser)).toEqual(['validate']);

    const res = await testRule(ROLES.tenantUser)({ mode: 'validate', rule: ANALYZE_DRAFT });
    const payload = JSON.parse(resultText(res));
    expect(payload.valid).toBe(true);
    expect(payload.nextStep).toContain('Tenant Admin');
    expect(payload.nextStep).not.toContain('Dry-run it now');

    // A dry-run mode the role does not list is refused before any backend call.
    const refused = await testRule(ROLES.tenantUser)({ mode: 'session', sessionId: SESSION, rule: ANALYZE_DRAFT });
    expect(refused.isError).toBe(true);
    expect(resultText(refused)).toContain('mode must be one of "validate"');
    expect(apiFetchMock).not.toHaveBeenCalled();
  });
});

describe('test_rule(mode="validate")', () => {
  it('is fully MCP-local (never calls the backend) and reports findings', async () => {
    const res = await testRule()({ mode: 'validate', rule: { ...ANALYZE_DRAFT, confidenceThreshold: 99, baseConfidence: 50 } });

    expect(apiFetchMock).not.toHaveBeenCalled();
    const payload = JSON.parse(resultText(res));
    expect(payload.ruleType).toBe('analyze');
    expect(payload.valid).toBe(false);
    expect(payload.errorCount).toBeGreaterThan(0);
    expect(payload.findings.some((f: { message: string }) => f.message.includes('never fire'))).toBe(true);
  });

  it('valid analyze draft points to test_rule(mode="session") as the next step', async () => {
    const res = await testRule()({ mode: 'validate', rule: ANALYZE_DRAFT });
    const payload = JSON.parse(resultText(res));
    expect(payload.valid).toBe(true);
    expect(payload.nextStep).toContain('test_rule(mode="session"');
  });

  it('valid logparser draft points to test_rule(mode="log_pattern") as the next step', async () => {
    const res = await testRule()({
      mode: 'validate',
      rule: {
        ruleId: 'GATHER-APPS-101',
        title: 'CustomApp installer errors',
        collectorType: 'logparser',
        target: 'C:\\Windows\\Logs\\CustomApp\\install*.log',
        parameters: { pattern: '(?<level>ERROR|FATAL)', format: 'text' },
        trigger: 'startup',
        outputEventType: 'gather_customapp_errors',
      },
    });
    const payload = JSON.parse(resultText(res));
    expect(payload.valid).toBe(true);
    expect(payload.nextStep).toContain('test_rule(mode="log_pattern"');
  });
});

describe('test_rule(mode="log_pattern")', () => {
  it('POSTs pattern + sampleLines + format to the test-pattern endpoint', async () => {
    apiFetchMock.mockResolvedValue({
      success: true,
      format: 'text',
      result: { matchCount: 1, parseFailureCount: 0, timeoutCount: 0, lines: [], notes: [] },
    });

    const res = await testRule()({
      mode: 'log_pattern',
      pattern: '(?<level>ERROR)',
      sampleLines: ['ERROR one', 'INFO two'],
      format: 'text',
    });

    expect(apiFetchMock).toHaveBeenCalledTimes(1);
    const [path, init] = apiFetchMock.mock.calls[0] as [string, RequestInit];
    expect(path).toBe('/api/rules/gather/test-pattern');
    expect(init.method).toBe('POST');
    const body = JSON.parse(String(init.body));
    expect(body.pattern).toBe('(?<level>ERROR)');
    expect(body.sampleLines).toEqual(['ERROR one', 'INFO two']);
    expect(body.format).toBe('text');

    expect(res.isError).toBeFalsy();
    const payload = JSON.parse(resultText(res));
    expect(payload.result.matchCount).toBe(1);
  });

  it('omits format when not given (backend defaults to cmtrace like the agent)', async () => {
    apiFetchMock.mockResolvedValue({ success: true, format: 'cmtrace', result: {} });
    await testRule()({ mode: 'log_pattern', pattern: 'x', sampleLines: ['line'] });
    const body = JSON.parse(String((apiFetchMock.mock.calls[0] as [string, RequestInit])[1].body));
    expect(body.format).toBeUndefined();
  });

  it('surfaces backend errors via toolError (no throw)', async () => {
    apiFetchMock.mockRejectedValue(new Error('boom'));
    const res = await testRule()({ mode: 'log_pattern', pattern: 'x', sampleLines: ['line'] });
    expect(res.isError).toBe(true);
  });
});
