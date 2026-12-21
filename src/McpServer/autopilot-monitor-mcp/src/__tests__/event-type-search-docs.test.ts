/**
 * The event-type index embeds each type's name and, as a second vector of the same document, the name with the
 * type's sentence. These tests keep the sentences usable as index text and the name vector free of them: a sentence
 * appended to the name diluted the near-literal match of a short question with its type.
 */
import { describe, it, expect } from 'vitest';
import { EVENT_TYPE_DESCRIPTIONS } from '../event-type-descriptions.js';
import { buildEventTypeSearchDocs } from '../resource-catalog.js';
import { VectorSearchProvider } from '../vector-search-provider.js';

describe('event-type search sentences', () => {
  it('stay one short sentence that names no event type or code identifier', () => {
    for (const [type, sentence] of Object.entries(EVENT_TYPE_DESCRIPTIONS)) {
      expect(sentence.length, `${type}: at most 200 characters`).toBeLessThanOrEqual(200);
      expect(sentence, `${type}: one sentence, capitalized, ending in a period`).toMatch(/^[A-Z][^\n]*\.$/);
      expect(sentence.match(/\b[a-z0-9]+(?:_[a-z0-9]+)+\b/g) ?? [], `${type}: no snake_case name in the sentence`).toEqual([]);
    }
  });

  it('reach the index as a second vector, never inside the name', () => {
    for (const d of buildEventTypeSearchDocs()) {
      const sentence = EVENT_TYPE_DESCRIPTIONS[d.id];
      expect(d.text, d.id).not.toContain(sentence);
      expect(d.alternates, d.id).toEqual([`${d.text}: ${sentence}`]);
    }
  });

  it('let a question that never says the type name reach the type', async () => {
    const wanted = new Set(['agent_metrics_snapshot', 'performance_snapshot', 'hardware_spec']);
    const index = new VectorSearchProvider();
    await index.index(buildEventTypeSearchDocs().filter((d) => wanted.has(d.id)));
    const [top] = await index.search('CPU and memory of the monitoring agent itself', { topK: 1, minScore: 0 });
    expect(top.id).toBe('agent_metrics_snapshot');
    // The sentence, not the name, carried the match.
    expect(top.primaryScore!).toBeLessThan(top.score);
  });
});
