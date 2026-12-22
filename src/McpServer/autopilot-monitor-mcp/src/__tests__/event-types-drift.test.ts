/**
 * Drift guard: the MCP event-type catalog (resource-catalog.ts) MUST stay in sync
 * with the canonical C# source `Constants.EventTypes`. The agent-side guard test
 * (EventTypeConstantGuardTests) keeps Constants complete; this test keeps the MCP
 * catalog equal to it, so the catalog never advertises a phantom type nor omits a
 * real one (which would silently degrade event-TYPE-driven cross-session search).
 *
 * It reads Constants.cs directly — no codegen, no runtime coupling. Same-repo only;
 * skipped gracefully if the C# source can't be located (e.g. an isolated package).
 */
import { describe, it, expect } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { existsSync, readFileSync } from 'node:fs';
import { EVENT_TYPES_CATALOG, INTERNAL_EVENT_TYPES, ALL_EVENT_TYPES } from '../resource-catalog.js';
import { EXCLUDED_EVENT_TYPES, INFO_OUTCOME_EVENT_TYPES, KEY_EVENT_TYPES, PHASE_EVENT_TYPES } from '../session-key-events.js';
import { COVERAGE_EVENT_TYPES } from '../session-coverage.js';
import { EVENT_TYPE_DESCRIPTIONS } from '../event-type-descriptions.js';

/** Walk up from this test file to the repo root (marked by AutopilotMonitor.sln). */
function findConstantsCs(): string | null {
  let dir = dirname(fileURLToPath(import.meta.url));
  for (let i = 0; i < 12; i++) {
    if (existsSync(join(dir, 'AutopilotMonitor.sln'))) {
      const p = join(dir, 'src', 'Shared', 'AutopilotMonitor.Shared', 'Constants.cs');
      return existsSync(p) ? p : null;
    }
    const parent = dirname(dir);
    if (parent === dir) break;
    dir = parent;
  }
  return null;
}

/** Extract every event-type string value declared inside `class EventTypes`. */
function canonicalEventTypes(source: string): Set<string> {
  const start = source.indexOf('class EventTypes');
  expect(start, 'class EventTypes not found in Constants.cs').toBeGreaterThan(-1);
  // The EventTypes body ends at the next `class ` declaration (EventSources).
  const after = source.indexOf('class ', start + 'class EventTypes'.length);
  const body = source.slice(start, after === -1 ? undefined : after);
  const values = new Set<string>();
  for (const m of body.matchAll(/=\s*"([a-z][a-z0-9_]+)"/g)) values.add(m[1]);
  return values;
}

describe('event-type catalog drift vs C# Constants.EventTypes', () => {
  const constantsPath = findConstantsCs();
  const itOrSkip = constantsPath ? it : it.skip;

  itOrSkip('catalog + internal exactly equals the canonical C# event types', () => {
    const canonical = canonicalEventTypes(readFileSync(constantsPath!, 'utf8'));
    // Plausibility floor: if the C# extraction heuristic ever silently breaks
    // (class layout change, regex miss) `canonical` could collapse to a tiny/
    // empty set and the equality below would pass vacuously or compare against
    // noise. The catalog has dozens of types, so anything under 40 means the
    // parse — not the catalog — is wrong. Fail loudly here instead.
    expect(
      canonical.size,
      'Parsed too few event types from Constants.cs — the extraction heuristic is likely broken, not the catalog',
    ).toBeGreaterThan(40);
    const ours = new Set(ALL_EVENT_TYPES);

    const missingInTs = [...canonical].filter((t) => !ours.has(t)).sort();
    const phantomInTs = [...ours].filter((t) => !canonical.has(t)).sort();

    expect(
      missingInTs,
      'Event types defined in Constants.EventTypes but ABSENT from the MCP catalog ' +
        '(add them to a group in resource-catalog.ts — search/catalog recall is degraded without them):',
    ).toEqual([]);
    expect(
      phantomInTs,
      'Event types in the MCP catalog with NO matching Constants.EventTypes const ' +
        '(remove them or add the const — the model is told these are valid when they are not):',
    ).toEqual([]);
  });

  itOrSkip('every canonical event type has exactly one search sentence, and every sentence a type', () => {
    const canonical = canonicalEventTypes(readFileSync(constantsPath!, 'utf8'));
    const described = new Set(Object.keys(EVENT_TYPE_DESCRIPTIONS));
    expect(
      [...canonical].filter((t) => !described.has(t)).sort(),
      'Event types without a sentence in event-type-descriptions.ts (write one from the code that emits the type — ' +
        'without it the search finds the type only by its name):',
    ).toEqual([]);
    expect(
      [...described].filter((t) => !canonical.has(t)).sort(),
      'Sentences for event types that Constants.EventTypes does not define (remove them):',
    ).toEqual([]);
  });

  it('public catalog excludes internal/TEMP types', () => {
    const flat = Object.values(EVENT_TYPES_CATALOG).flat();
    for (const internal of INTERNAL_EVENT_TYPES) {
      expect(flat, `${internal} is internal — keep it out of the public catalog`).not.toContain(internal);
    }
  });

  it('no event type appears in more than one catalog group', () => {
    const flat = Object.values(EVENT_TYPES_CATALOG).flat();
    const dupes = flat.filter((t, i) => flat.indexOf(t) !== i);
    expect(dupes, 'duplicate event types across catalog groups').toEqual([]);
  });
});

describe('get_session(view="summary") event-type sets ⊆ canonical catalog', () => {
  // These hand-curated sets in sessions.ts drive timeline filtering/ranking.
  // A phantom member (a string with no matching event type) silently degrades
  // get_session(view="summary") — collector noise leaks in, or a real event never
  // key-ranks. They bypass the C#-drift test above (which only checks the
  // public catalog), so guard them directly against ALL_EVENT_TYPES.
  const known = new Set(ALL_EVENT_TYPES);
  const cases: Array<[string, ReadonlySet<string>]> = [
    ['EXCLUDED_EVENT_TYPES', EXCLUDED_EVENT_TYPES],
    ['KEY_EVENT_TYPES', KEY_EVENT_TYPES],
    ['PHASE_EVENT_TYPES', PHASE_EVENT_TYPES],
    ['INFO_OUTCOME_EVENT_TYPES', INFO_OUTCOME_EVENT_TYPES],
    ['COVERAGE_EVENT_TYPES', COVERAGE_EVENT_TYPES],
  ];
  for (const [name, set] of cases) {
    it(`${name} contains only real event types`, () => {
      const phantom = [...set].filter((t) => !known.has(t)).sort();
      expect(
        phantom,
        `${name} (sessions.ts) lists event types absent from the catalog — ` +
          'fix the typo or add the const; these never match real events:',
      ).toEqual([]);
    });
  }
});
