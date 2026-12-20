/**
 * search_knowledge(source="rules"): the type filter takes every document above minScore before it cuts to topK, so
 * a type whose documents score below many documents of other types is still found; a rule or pattern id the query
 * names exactly comes first, whatever its semantic score.
 *
 * The provider is a stub that honours topK and minScore like the vector provider and scans its texts literally like
 * every provider: no model, no corpus on disk.
 */
import { describe, it, expect } from 'vitest';
import { scanLexical, type SearchProvider, type SearchResult } from '../search-provider.js';
import { extractRuleIdNeedles, MAX_RULE_ID_NEEDLES, RULE_ID_LOOKUP_MAX_WORDS } from '../tools/search.js';
import { captureTools, ROLES, resultText } from './helpers/catalog-harness.js';

const doc = (id: string, type: string, score: number, text = id): SearchResult => ({ id, text, metadata: { type, title: id }, score });

function rankedKnowledgeBase(ranked: SearchResult[]): SearchProvider {
  return {
    name: 'stub',
    semanticCapable: true,
    size: ranked.length,
    index: async () => {},
    search: async (_query, options = {}) => ranked.filter((r) => r.score >= (options.minScore ?? 0)).slice(0, options.topK ?? 5),
    lexicalMatch: (needles) => scanLexical(ranked, needles),
  };
}

type RuleHit = { id: string; score: number; matchType?: string };

async function searchRuleHits(ranked: SearchResult[], args: Record<string, unknown>): Promise<RuleHit[]> {
  const handler = captureTools({ ...ROLES.globalAdmin, knowledgeBase: rankedKnowledgeBase(ranked) }).search_knowledge.handler;
  const body = JSON.parse(resultText(await handler({ source: 'rules', ...args }))) as { results: RuleHit[] };
  return body.results;
}

async function searchRules(ranked: SearchResult[], args: Record<string, unknown>): Promise<string[]> {
  return (await searchRuleHits(ranked, args)).map((r) => r.id);
}

describe('search_knowledge(source="rules") type filter', () => {
  // Twenty gather rules outscore the one analyze rule the question is about.
  const ranked = [
    ...Array.from({ length: 20 }, (_, i) => doc(`GATHER-${i}`, 'gather-rule', 0.6)),
    doc('ANALYZE-1', 'analyze-rule', 0.4),
    doc('ANALYZE-2', 'analyze-rule', 0.2),
  ];

  it('finds the type behind many higher-scoring documents of other types', async () => {
    expect(await searchRules(ranked, { query: 'app install failed', type: 'analyze-rule', topK: 5 })).toEqual(['ANALYZE-1']);
  });

  it('keeps minScore for the filtered type', async () => {
    expect(await searchRules(ranked, { query: 'app install failed', type: 'analyze-rule', topK: 5, minScore: 0.1 })).toEqual(['ANALYZE-1', 'ANALYZE-2']);
  });

  it('cuts an unfiltered search at topK', async () => {
    expect(await searchRules(ranked, { query: 'app install failed', topK: 3 })).toEqual(['GATHER-0', 'GATHER-1', 'GATHER-2']);
  });
});

describe('search_knowledge(source="rules") exact id', () => {
  // The semantic ranking puts the asked rule last and below the default minScore, the way an id query does.
  const ranked = [
    doc('ANALYZE-SEC-007', 'analyze-rule', 0.42, '[ANALYZE-SEC-007] Scan incomplete. Unlike ANALYZE-DEV-007 it fires on a cap.'),
    doc('ANALYZE-DEV-014', 'analyze-rule', 0.4, '[ANALYZE-DEV-014] Quality update not offered'),
    doc('GATHER-DEVICE-001', 'gather-rule', 0.3, '[GATHER-DEVICE-001] Device facts'),
    doc('ANALYZE-DEV-007', 'analyze-rule', 0.13, '[ANALYZE-DEV-007] Hardware below the minimum'),
  ];

  it('puts the document the query names first, scored 1 and marked as an id hit', async () => {
    const hits = await searchRuleHits(ranked, { query: 'ANALYZE-DEV-007' });
    expect(hits[0]).toEqual({ id: 'ANALYZE-DEV-007', score: 1, matchType: 'id', type: 'analyze-rule', title: 'ANALYZE-DEV-007', content: expect.any(String), metadata: {} });
    // A document that only mentions the id in its text is no id hit.
    expect(hits.filter((h) => h.matchType === 'id').map((h) => h.id)).toEqual(['ANALYZE-DEV-007']);
  });

  it('matches the id in any case and inside a sentence', async () => {
    expect((await searchRules(ranked, { query: 'what does analyze-dev-007 mean and how do I fix it' }))[0]).toBe('ANALYZE-DEV-007');
  });

  it('keeps the semantic ranking when no token is an id of the corpus', async () => {
    const semantic = ['ANALYZE-SEC-007', 'ANALYZE-DEV-014', 'GATHER-DEVICE-001'];
    expect(await searchRules(ranked, { query: 'device hardware too old' })).toEqual(semantic);
    expect(await searchRules(ranked, { query: 'Wi-Fi drops during pre-provisioning' })).toEqual(semantic);
    expect(await searchRules(ranked, { query: 'ANALYZE-DEV-00' })).toEqual(semantic);
    expect((await searchRuleHits(ranked, { query: 'ANALYZE-APP-999' })).every((h) => h.matchType === undefined)).toBe(true);
  });

  it('keeps the semantic order for a long query that mentions an id in passing', async () => {
    const description = 'Scan incomplete: the device had more provisioning packages than the agent captures per source, so unlike ANALYZE-DEV-007 it fires on a cap';
    expect(await searchRules(ranked, { query: description })).toEqual(['ANALYZE-SEC-007', 'ANALYZE-DEV-014', 'GATHER-DEVICE-001']);
  });

  it('keeps the type filter for an id hit', async () => {
    expect(await searchRules(ranked, { query: 'ANALYZE-DEV-007', type: 'gather-rule' })).toEqual(['GATHER-DEVICE-001']);
  });

  it('puts the named id ahead of an error-code hit', async () => {
    const withCode = [...ranked, doc('ANALYZE-APP-001', 'analyze-rule', 0.2, '[ANALYZE-APP-001] App not detected (0x87D1041C)')];
    const hits = await searchRuleHits(withCode, { query: 'ANALYZE-DEV-007 or 0x87D1041C' });
    expect(hits.slice(0, 2).map((h) => [h.id, h.matchType])).toEqual([['ANALYZE-DEV-007', 'id'], ['ANALYZE-APP-001', 'error-code']]);
  });
});

describe('extractRuleIdNeedles', () => {
  it('takes hyphen-joined tokens that start with a letter, uppercased', () => {
    expect(extractRuleIdNeedles('is ime-detection-result or ANALYZE-DEV-007 behind 0x87D1041C?')).toEqual(['IME-DETECTION-RESULT', 'ANALYZE-DEV-007']);
    expect(extractRuleIdNeedles('device hardware too old')).toEqual([]);
  });

  it(`looks for ids only in a query of up to ${RULE_ID_LOOKUP_MAX_WORDS} words`, () => {
    const words = (n: number) => ['ANALYZE-DEV-007', ...Array.from({ length: n - 1 }, () => 'word')].join(' ');
    expect(extractRuleIdNeedles(words(RULE_ID_LOOKUP_MAX_WORDS))).toEqual(['ANALYZE-DEV-007']);
    expect(extractRuleIdNeedles(words(RULE_ID_LOOKUP_MAX_WORDS + 1))).toEqual([]);
  });

  it(`takes at most ${MAX_RULE_ID_NEEDLES} ids`, () => {
    const query = Array.from({ length: MAX_RULE_ID_NEEDLES + 3 }, (_, i) => `ANALYZE-APP-${i}`).join(' ');
    expect(extractRuleIdNeedles(query)).toHaveLength(MAX_RULE_ID_NEEDLES);
  });
});
