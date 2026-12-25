/**
 * Every argument of every operation, in every role's catalog, has a class that decides how the
 * tool_call log line and the error echo render it (client.ts ArgClass). Registration refuses a
 * gap for the caller at hand; this test walks every caller shape, so an argument only one role
 * sees cannot slip through. It also refuses a class for an argument no operation takes (a stale
 * or misspelled entry) and pins the arguments that name a person, a device or a place to a
 * class that logs their shape only, and free text to the class that scrubs it.
 *
 * Every argument also has a size bound (shared.ts boundedText and its siblings): a value the size of the request body
 * is refused before the operation, its log line or an error text sees it.
 */
import { describe, it, expect } from 'vitest';
import { z } from 'zod';
import { collectOperations, type CatalogContext } from '../tools/catalog.js';
import { resolveArgPolicy, type Operation } from '../tools/operation-tool.js';
import type { SearchProvider } from '../search-provider.js';

const stub: SearchProvider = { name: 'stub', semanticCapable: true, size: 3, index: async () => {}, search: async () => [] };

/** Every caller shape the catalog distinguishes (a delegated caller has no platform scope). */
function contexts(): CatalogContext[] {
  const out: CatalogContext[] = [];
  for (const ga of [true, false]) {
    for (const strictGa of ga ? [true, false] : [false]) {
      for (const delegated of ga ? [false] : [true, false]) {
        for (const ruleDryRun of [true, false]) {
          out.push({ ga, strictGa, delegated, ruleDryRun, knowledgeBase: stub, eventTypeIndex: stub, docs: { vector: stub, sections: ['concepts'] } });
        }
      }
    }
  }
  return out;
}

/** Every registration of every operation across the caller shapes, by `tool.operation`. */
function everyOperation(): Map<string, Operation[]> {
  const all = new Map<string, Operation[]>();
  for (const ctx of contexts()) {
    const reg = collectOperations(ctx);
    for (const tool of reg.toolNames()) {
      for (const [op, def] of reg.operations(tool)) {
        const key = op ? `${tool}.${op}` : tool;
        all.set(key, [...(all.get(key) ?? []), def]);
      }
    }
  }
  return all;
}

/** Arguments that name a person, a device or a place below region level, or carry what someone wrote. */
const SHAPE_ONLY = [
  'serialNumber', 'deviceName', 'deviceProperties', 'city', 'locationKey', 'performedBy', 'entityId', 'userId',
  'note', 'reviewComment', 'reason', 'sampleLines', 'replacements', 'namePool', 'geo',
];

/** Free text that steers a tool: its wording stays for the zero-hit analysis, e-mail addresses and SIDs go. */
const FREE_TEXT = ['query', 'keywords', 'filter', 'pattern'];

/** The parts of an argument's JSON schema that say where a caller can put more than expected. */
interface ArgShape {
  type?: string;
  enum?: unknown[];
  anyOf?: ArgShape[];
  items?: ArgShape;
  properties?: Record<string, ArgShape>;
}

const OVERSIZED = 100_000;
const LONG = 'x'.repeat(OVERSIZED);
/** Plain text, digits behind an open-ended id pattern, and a date with a comment, which Date.parse skips. */
const LONG_TEXTS = [LONG, `CVE-2024-${'1'.repeat(OVERSIZED)}`, `2024-01-15 (${LONG})`];

/** An ordinary value of the shape. */
function ordinary(shape: ArgShape): unknown {
  if (shape.anyOf) return ordinary(shape.anyOf[0]);
  if (shape.enum) return shape.enum[0];
  if (shape.type === 'array') return [ordinary(shape.items ?? {})];
  if (shape.type === 'object') return Object.fromEntries(Object.entries(shape.properties ?? {}).map(([k, s]) => [k, ordinary(s)]));
  return shape.type === 'number' || shape.type === 'integer' ? 1 : 'x';
}

/** Values of the shape that are ordinary but for one place, which is far too large. */
function oversized(shape: ArgShape): unknown[] {
  if (shape.anyOf) return shape.anyOf.flatMap(oversized);
  if (shape.type === 'array') {
    const items = shape.items ?? {};
    return [Array.from({ length: OVERSIZED }, () => ordinary(items)), ...oversized(items).map((item) => [item])];
  }
  if (shape.type === 'object' && shape.properties) {
    return Object.entries(shape.properties).flatMap(([key, property]) =>
      oversized(property).map((value) => ({ ...(ordinary(shape) as object), [key]: value })));
  }
  if (shape.type === 'object') {
    return [{ [LONG]: 'x' }, { x: LONG }, Object.fromEntries(Array.from({ length: OVERSIZED / 5 }, (_, i) => [`k${i}`, 'x']))];
  }
  return LONG_TEXTS;
}

describe('argument classes across every caller shape', () => {
  const operations = everyOperation();
  const registrations = [...operations].flatMap(([key, defs]) => defs.map((def) => [key, def] as const));
  const taken = new Set(registrations.flatMap(([, def]) => Object.keys(def.input)));

  it('reads the whole catalog', () => {
    expect(operations.size).toBeGreaterThanOrEqual(60);
  });

  it('classifies every argument of every operation', () => {
    const gaps = new Set<string>();
    for (const [key, def] of registrations) {
      try {
        resolveArgPolicy(key, def);
      } catch (error: unknown) {
        gaps.add((error as Error).message);
      }
    }
    expect([...gaps]).toEqual([]);
  });

  it('classifies no argument that the operation takes in no caller shape', () => {
    const stale: string[] = [];
    for (const [key, defs] of operations) {
      const inputs = new Set(defs.flatMap((def) => Object.keys(def.input)));
      const classified = new Set(defs.flatMap((def) => Object.keys(def.argPolicy ?? {})));
      for (const arg of classified) if (!inputs.has(arg)) stale.push(`${key}.${arg}`);
    }
    expect(stale).toEqual([]);
  });

  it('logs no identifying argument by value, and keeps config values out', () => {
    const leaks = new Set<string>();
    for (const [key, def] of registrations) {
      const policy = resolveArgPolicy(key, def);
      const guarded = key === 'manage_tenant_config.update' ? [...SHAPE_ONLY, 'fields'] : SHAPE_ONLY;
      for (const arg of guarded) {
        if (policy[arg] === 'plain' || policy[arg] === 'text' || policy[arg] === 'link') leaks.add(`${key}.${arg}=${policy[arg]}`);
      }
    }
    expect([...leaks]).toEqual([]);
  });

  it('scrubs every free-text argument', () => {
    const wrong = new Set<string>();
    for (const [key, def] of registrations) {
      const policy = resolveArgPolicy(key, def);
      for (const arg of FREE_TEXT) if (arg in policy && policy[arg] !== 'text') wrong.add(`${key}.${arg}=${policy[arg]}`);
    }
    expect([...wrong]).toEqual([]);
  });

  it('bounds every argument of every operation', () => {
    const unbounded = new Set<string>();
    for (const [key, def] of registrations) {
      for (const [arg, schema] of Object.entries(def.input) as Array<[string, z.ZodType]>) {
        const shape = z.toJSONSchema(schema, { io: 'input', unrepresentable: 'any' }) as ArgShape;
        if (oversized(shape).some((value) => schema.safeParse(value).success)) unbounded.add(`${key}.${arg}`);
      }
    }
    expect([...unbounded], 'use boundedText, boundedList or boundedObject (shared.ts)').toEqual([]);
  });

  it('guards only arguments the catalog has (a renamed one has to move here too)', () => {
    expect([...SHAPE_ONLY, ...FREE_TEXT].filter((arg) => !taken.has(arg))).toEqual([]);
  });
});
