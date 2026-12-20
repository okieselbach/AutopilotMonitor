/**
 * search_knowledge(source="rules") type filter: the filter takes every document above minScore before it cuts
 * to topK, so a type whose documents score below many documents of other types is still found.
 *
 * The provider is a stub that honours topK and minScore like the vector provider: no model, no corpus on disk.
 */
import { describe, it, expect } from 'vitest';
import type { SearchProvider, SearchResult } from '../search-provider.js';
import { captureTools, ROLES, resultText } from './helpers/catalog-harness.js';

const doc = (id: string, type: string, score: number): SearchResult => ({ id, text: id, metadata: { type, title: id }, score });

function rankedKnowledgeBase(ranked: SearchResult[]): SearchProvider {
  return {
    name: 'stub',
    semanticCapable: true,
    size: ranked.length,
    index: async () => {},
    search: async (_query, options = {}) => ranked.filter((r) => r.score >= (options.minScore ?? 0)).slice(0, options.topK ?? 5),
  };
}

async function searchRules(ranked: SearchResult[], args: Record<string, unknown>): Promise<string[]> {
  const handler = captureTools({ ...ROLES.globalAdmin, knowledgeBase: rankedKnowledgeBase(ranked) }).search_knowledge.handler;
  const body = JSON.parse(resultText(await handler({ source: 'rules', ...args }))) as { results: Array<{ id: string }> };
  return body.results.map((r) => r.id);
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
