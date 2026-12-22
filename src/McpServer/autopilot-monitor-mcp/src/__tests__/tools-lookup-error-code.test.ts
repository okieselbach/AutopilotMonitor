/**
 * search_knowledge(source="error_code"): listed for every role, result shape, structured miss;
 * plus the source="rules" literal fallback returning the catalog entry (type "error-code") and
 * get_session(view="summary")'s errorCode/errorText on key events. No backend call anywhere.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import type { z } from 'zod';
import { runWithCaller } from '../client.js';
import { lookupErrorCode } from '../error-code-catalog.js';
import { keyEventErrorCode } from '../session-key-events.js';
import { scanLexical } from '../search-provider.js';
import type { SearchProvider, SearchDocument } from '../search-provider.js';
import type { CatalogContext } from '../tools/catalog.js';
import { captureTools, ROLES, resultText, type ToolCallResult } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };

/** The sources the role's search_knowledge lists. */
function sources(role: CatalogContext): string[] {
  return (captureTools(role).search_knowledge.inputSchema.shape.source as z.ZodEnum).options.map(String);
}

/** One error-code lookup as a tenant user (the catalog is the same for every role). */
function lookup(query: string): Promise<ToolCallResult> {
  return captureTools(ROLES.tenantUser).search_knowledge.handler({ source: 'error_code', query });
}

function json(r: ToolCallResult): Record<string, unknown> {
  return JSON.parse(resultText(r) || '{}') as Record<string, unknown>;
}

afterEach(() => vi.unstubAllGlobals());

describe('search_knowledge(source="error_code")', () => {
  it('is listed for GA, Global Reader, tenant user and delegated callers', () => {
    expect(sources(ROLES.globalAdmin)).toContain('error_code');
    expect(sources(ROLES.globalReader)).toContain('error_code');
    expect(sources(ROLES.tenantUser)).toContain('error_code');
    expect(sources(ROLES.delegated)).toContain('error_code');
  });

  it('returns the documented shape for a hit', async () => {
    const body = json(await lookup('-2016214937'));
    expect(body).toMatchObject({
      found: true,
      input: '-2016214937',
      key: '0x87d30067',
      normalizedHex: '0x87d30067',
      decimal: -2016214937,
      symbol: 'UnzipError',
      category: 'intune-win32',
      confidence: 'medium',
    });
    expect(String(body.description)).toContain('Unzip');
    expect(String(body.source)).toMatch(/^ime:/);
  });

  it('reports the HRESULT_FROM_WIN32 derivation and the enforcement-state form', async () => {
    expect(json(await lookup('0x80070643'))).toMatchObject({ found: true, key: '1603', derivedFromWin32: 1603 });
    const state = json(await lookup('NotAttemptedDependencyWithFailure'));
    expect(state).toMatchObject({ found: true, enforcementState: { value: '6001', name: 'NotAttemptedDependencyWithFailure' } });
  });

  it('explains an app failure type of the agent as found (no zero hit)', async () => {
    const r = json(await lookup('esp_apps_timeout'));
    expect(r).toMatchObject({ found: true, appFailureType: { name: 'esp_apps_timeout' } });
  });

  it('answers a structured miss rather than an error', async () => {
    const r = await lookup('0xDEADBEEF');
    expect(r.isError).toBeFalsy();
    expect(json(r)).toMatchObject({ found: false, input: '0xDEADBEEF', normalizedHex: '0xdeadbeef' });
  });
});

describe('search_knowledge(source="error_code"), a code the catalog lacks', () => {
  const withRules = (rules: SearchDocument[]) => captureTools({
    ...ROLES.tenantUser,
    knowledgeBase: {
      name: 'stub', semanticCapable: true, size: rules.length, index: async () => {}, search: async () => [],
      lexicalMatch: (needles) => scanLexical(rules, needles),
    },
  }).search_knowledge.handler;

  it('names the event type whose description explains it, in every spelling of the code', async () => {
    // The code Windows writes when the user skips the Hello setup; no Microsoft page lists it.
    for (const query of ['0x801C044F', '801c044f', '-2145647537', '2149319759']) {
      const body = json(await lookup(query));
      expect(body, query).toMatchObject({ found: false, normalizedHex: '0x801c044f', note: 'Not in the catalog, but named here:' });
      const types = body.eventTypes as Array<{ eventType: string; description: string }>;
      expect(types.map((t) => t.eventType), query).toEqual(['hello_skipped']);
      expect(types[0].description).toMatch(/skipped Windows Hello/);
      expect(body).not.toHaveProperty('rules');
    }
  });

  it('names the rules and IME patterns that carry it as hex or as signed decimal', async () => {
    const doc = (id: string, text: string, metadata: Record<string, unknown>): SearchDocument => ({ id, text, metadata: metadata as SearchDocument['metadata'] });
    const handler = withRules([
      doc('ANALYZE-X-001', 'Fails with 0x8ABCDEF1.', { type: 'analyze-rule', title: 'By hex' }),
      doc('IME-X', 'error code -1967333647 logged', { type: 'ime-log-pattern', description: 'By decimal' }),
      doc('ANALYZE-X-002', 'Another code, 0x8ABCDEF2.', { type: 'analyze-rule', title: 'Other' }),
    ]);

    const body = json(await handler({ source: 'error_code', query: '0x8ABCDEF1' }));

    expect(body.rules).toEqual([{ id: 'ANALYZE-X-001', title: 'By hex' }, { id: 'IME-X', title: 'By decimal' }]);
    expect(body).not.toHaveProperty('eventTypes');
  });

  it('stays a plain miss when nothing names it, and leaves a catalogued code alone', async () => {
    const handler = withRules([{ id: 'ANALYZE-X-001', text: 'names 0x87D30067', metadata: { type: 'analyze-rule', title: 'x' } }]);
    expect(json(await handler({ source: 'error_code', query: '0xDEADBEEF' })))
      .toEqual({ found: false, input: '0xDEADBEEF', normalizedHex: '0xdeadbeef', note: 'Unknown code — not in the catalog.' });
    expect(json(await handler({ source: 'error_code', query: '0x87D30067' }))).not.toHaveProperty('rules');
  });
});

describe('search_knowledge(source="rules") error-code fallback', () => {
  /** A stub knowledge base whose semantic search finds nothing and whose lexical scan sees one rule. */
  function stubKnowledgeBase(rules: SearchDocument[]): SearchProvider {
    return {
      name: 'stub',
      semanticCapable: true,
      size: rules.length,
      index: async () => {},
      search: async () => [],
      lexicalMatch: (needles) => scanLexical(rules, needles),
    };
  }

  const rule: SearchDocument = {
    id: 'ANALYZE-APP-999',
    text: 'Detects installs failing with 0x87D30067 (unzip error).',
    metadata: { type: 'analyze-rule', title: 'Unzip failures' },
  };

  it('merges the catalog entry next to the rules that name the code', async () => {
    const handler = captureTools({ ...ROLES.globalAdmin, knowledgeBase: stubKnowledgeBase([rule]) }).search_knowledge.handler;
    const body = json(await runWithCaller(GA, () => handler({ source: 'rules', query: 'what is 0x87D30067' })));
    const results = body.results as Array<Record<string, unknown>>;
    const ids = results.map((r) => r.id);
    expect(ids).toContain('ANALYZE-APP-999');
    expect(ids).toContain('error-code:0x87d30067');
    const catalogHit = results.find((r) => r.id === 'error-code:0x87d30067')!;
    expect(catalogHit.type).toBe('error-code');
    expect(catalogHit.matchType).toBe('error-code');
    expect(String(catalogHit.title)).toBe('0x87D30067 UnzipError');
    expect((catalogHit.metadata as Record<string, unknown>).category).toBe('intune-win32');
    expect(body.errorCodeFallback).toMatchObject({ codes: ['87d30067'], matchedCount: 2 });
  });

  it('honours the error-code type filter', async () => {
    const handler = captureTools({ ...ROLES.globalAdmin, knowledgeBase: stubKnowledgeBase([rule]) }).search_knowledge.handler;
    const body = json(await runWithCaller(GA, () => handler({ source: 'rules', query: '0x87D30067', type: 'error-code' })));
    const results = body.results as Array<Record<string, unknown>>;
    expect(results).toHaveLength(1);
    expect(results[0].id).toBe('error-code:0x87d30067');
  });
});

describe('the token error the IME logs as a decimal', () => {
  it('is explained under both spellings', () => {
    for (const code of ['0xCAA10001', '3399548929']) {
      expect(lookupErrorCode(code), code).toMatchObject({ found: true, key: '0xcaa10001', category: 'entra-join' });
    }
  });
});

describe('keyEventErrorCode (get_session(view="summary"))', () => {
  it('prefers the backend-enriched sibling and joins symbol with meaning', () => {
    expect(keyEventErrorCode({
      exitCode: '1603',
      exitCodeInfo: { description: 'A fatal error occurred during installation', symbol: 'ERROR_INSTALL_FAILURE', category: 'msi' },
    })).toEqual({ errorCode: '1603', errorText: 'ERROR_INSTALL_FAILURE — A fatal error occurred during installation' });
  });

  it('falls back to the local catalog when the sibling is absent', () => {
    expect(keyEventErrorCode({ errorCode: '0x87d1041c' })).toEqual({
      errorCode: '0x87d1041c',
      errorText: 'Application not detected after installation completed successfully',
    });
  });

  it('keeps the agent-stamped WU symbol when the catalog has none, and drops the sentinel', () => {
    expect(keyEventErrorCode({ hresult: '0x8888DEAD', hresultSymbol: 'WU_E_UNKNOWN' })).toEqual({ errorCode: '0x8888DEAD' });
    expect(keyEventErrorCode({ hresult: '0x87d1041c', hresultSymbol: 'CUSTOM' }).errorText).toMatch(/^CUSTOM — /);
  });

  it('emits nothing for events without a code (or a zero code)', () => {
    expect(keyEventErrorCode(undefined)).toEqual({});
    expect(keyEventErrorCode({ message: 'x' })).toEqual({});
    expect(keyEventErrorCode({ exitCode: '0' })).toEqual({});
    expect(keyEventErrorCode({ exitCode: 0 })).toEqual({});
  });

  it('surfaces an unknown code without text', () => {
    expect(keyEventErrorCode({ errorCode: '0xDEADBEEF' })).toEqual({ errorCode: '0xDEADBEEF' });
  });

  it('never explains gather-rule codes by default — they live in the vendor\'s own numbering (HPiA, DCU, …)', () => {
    // exitCode 1603 is a well-known MSI code, but from a gather rule it means whatever the parsed
    // log says; neither the local catalog nor a stale backend sibling may attach text.
    expect(keyEventErrorCode({ exitCode: '1603' }, 'GatherRuleExecutor')).toEqual({ errorCode: '1603' });
    expect(keyEventErrorCode({
      exitCode: '1603',
      exitCodeInfo: { description: 'A fatal error occurred during installation', symbol: 'ERROR_INSTALL_FAILURE' },
    }, 'gatherruleexecutor')).toEqual({ errorCode: '1603' });
    expect(keyEventErrorCode({ exitCode: '1603', enrichErrorCodes: false }, 'GatherRuleExecutor')).toEqual({ errorCode: '1603' });
    expect(keyEventErrorCode({ exitCode: '1603' }, 'ImeLogMonitor').errorText).toMatch(/^ERROR_INSTALL_FAILURE — /);
  });

  it('explains gather-rule codes when the rule opted in (agent-stamped enrichErrorCodes marker)', () => {
    expect(keyEventErrorCode({ exitCode: '1603', enrichErrorCodes: true }, 'GatherRuleExecutor').errorText)
      .toMatch(/^ERROR_INSTALL_FAILURE — /);
    // Marker as a string after a DataJson roundtrip.
    expect(keyEventErrorCode({ exitCode: '1603', enrichErrorCodes: 'true' }, 'GatherRuleExecutor').errorText)
      .toMatch(/^ERROR_INSTALL_FAILURE — /);
  });
});
