/**
 * The operation-tool framework (tools/operation-tool.ts) on a synthetic tool: how the flat wire
 * schema is built from the visible operations, how the handler routes, validates and refuses,
 * when the Notes block is added, and what telemetry sees. The real catalog is covered by
 * tools-catalog-order (role surface) and the per-domain tests.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { z } from 'zod';
import type { McpServer } from '@modelcontextprotocol/server';
import { OperationRegistry, defineOp, registerOperationTool, type ToolSpec } from '../tools/operation-tool.js';
import { InvalidArgumentsError, MUTATING, READ_ONLY, READ_ONLY_OPEN, toolResultText } from '../tools/shared.js';

interface Captured {
  description: string;
  inputSchema: z.ZodObject<Record<string, z.ZodType>>;
  annotations: Record<string, unknown>;
  handler: (args: Record<string, unknown>) => Promise<{ content: Array<{ type: string; text: string }>; isError?: boolean }>;
}

function capture(spec: ToolSpec, reg: OperationRegistry, register = registerOperationTool): Captured | undefined {
  let captured: Captured | undefined;
  const fake = {
    registerTool: (_name: string, def: Omit<Captured, 'handler'>, handler: (args: Record<string, unknown>, extra: unknown) => Promise<unknown>) => {
      captured = { ...def, handler: async (args) => (await handler(args, {})) as Awaited<ReturnType<Captured['handler']>> };
    },
  } as unknown as McpServer;
  register(fake, spec, reg);
  return captured;
}

const SPEC: ToolSpec = {
  name: 'demo',
  title: 'Demo',
  summary: 'Demo rows.',
  discriminator: { name: 'view', default: 'list' },
  operations: {
    list: { line: 'every row.', notes: 'Rows are sorted by id.' },
    one: { line: 'one row by id.' },
  },
};

/** Echoes the arguments the operation received, so a test sees defaults and parsing. */
function demoRegistry(options: { list?: boolean; one?: boolean; oneRun?: () => Promise<never> } = {}): OperationRegistry {
  const reg = new OperationRegistry();
  if (options.list !== false) {
    reg.add('demo', 'list', defineOp({
      annotations: READ_ONLY,
      input: {
        pageSize: z.coerce.number().int().min(1).max(100).optional().default(25).describe('Rows per page.'),
        continuation: z.string().optional(),
      },
      run: async (args) => toolResultText({ op: 'list', args }, 10_000),
    }));
  }
  if (options.one !== false) {
    reg.add('demo', 'one', defineOp({
      annotations: READ_ONLY,
      input: { id: z.string().min(1).describe('The row id.') },
      argPolicy: { id: 'plain' },
      run: options.oneRun ?? (async (args) => toolResultText({ op: 'one', args }, 10_000)),
    }));
  }
  return reg;
}

const json = (r: { content: Array<{ text: string }> }) => JSON.parse(r.content[0].text) as { op: string; args: Record<string, unknown> };

describe('wire definition', () => {
  it('lists the visible operations with the default marked', () => {
    expect(capture(SPEC, demoRegistry())!.description).toBe('Demo rows.\nview:\n- list (default): every row.\n- one: one row by id.');
  });

  it('builds one flat schema: optional discriminator, no applied defaults, defaults still listed', () => {
    const tool = capture(SPEC, demoRegistry())!;
    // The SDK parses the wire schema before the handler runs: a default applied here would reach
    // every operation, and one that does not take the argument would refuse the call.
    expect(tool.inputSchema.parse({})).toEqual({});
    const props = (z.toJSONSchema(tool.inputSchema) as { properties: Record<string, { default?: unknown; description?: string; enum?: unknown }>; required?: string[] });
    expect(props.properties.view.enum).toEqual(['list', 'one']);
    expect(props.properties.pageSize).toMatchObject({ default: 25, description: 'Rows per page.' });
    expect(props.properties.id.description).toBe('The row id.');
    expect(props.required ?? []).toEqual([]);
  });

  it('puts the operations of a scoped argument first, the shorter side of them, for the operations the caller sees', () => {
    const reg = (...ops: string[]) => {
      const registry = new OperationRegistry();
      const input = { pageSize: z.number().optional().describe('Rows per page.'), days: z.number().optional() };
      for (const op of ops) {
        const own: z.ZodRawShape = op === 'c' ? {} : op === 'b' ? { pageSize: input.pageSize } : input;
        registry.add('demo', op, defineOp({ annotations: READ_ONLY, input: own, run: async () => toolResultText({}, 100) }));
      }
      return registry;
    };
    const spec: ToolSpec = {
      ...SPEC, discriminator: { name: 'view' }, scopedArgs: ['pageSize', 'days'],
      operations: { a: { line: 'a' }, b: { line: 'b' }, c: { line: 'c' } },
    };
    const texts = (...ops: string[]) => {
      const { shape } = capture(spec, reg(...ops))!.inputSchema;
      return [shape.pageSize?.description, shape.days?.description];
    };
    expect(texts('a', 'b', 'c')).toEqual(['Not for c. Rows per page.', 'a:']);
    expect(texts('a', 'c')).toEqual(['a: Rows per page.', 'a:']);
    expect(texts('a', 'b')).toEqual(['Rows per page.', 'a:']);
    expect(texts('a')).toEqual(['Rows per page.', undefined]);
    expect(capture({ ...spec, scopedArgs: [] }, reg('a', 'b', 'c'))!.inputSchema.shape.pageSize.description).toBe('Rows per page.');
  });

  it('requires an argument only when every visible operation requires it, and the discriminator without a visible default', () => {
    const tool = capture(SPEC, demoRegistry({ list: false }))!;
    expect(tool.description).toBe('Demo rows.\nview:\n- one: one row by id.');
    const required = (z.toJSONSchema(tool.inputSchema) as { required?: string[] }).required;
    expect(required?.sort()).toEqual(['id', 'view']);
  });

  it('unions the annotations: one open-world operation makes the tool open-world', () => {
    const reg = demoRegistry();
    reg.add('demo', 'kql', defineOp({ annotations: READ_ONLY_OPEN, input: {}, run: async () => toolResultText({}, 100) }));
    const spec: ToolSpec = { ...SPEC, operations: { ...SPEC.operations, kql: { line: 'free-form query.' } } };
    expect(capture(spec, reg)!.annotations).toEqual({ readOnlyHint: true, destructiveHint: false, idempotentHint: true, openWorldHint: true });
    expect(capture(SPEC, demoRegistry())!.annotations).toEqual({ readOnlyHint: true, destructiveHint: false, idempotentHint: true, openWorldHint: false });
  });

  it('lists no tool when the caller may run none of its operations', () => {
    const fake = { registerTool: vi.fn() } as unknown as McpServer;
    expect(registerOperationTool(fake, SPEC, demoRegistry({ list: false, one: false }))).toBeUndefined();
    expect((fake as unknown as { registerTool: ReturnType<typeof vi.fn> }).registerTool).not.toHaveBeenCalled();
  });
});

describe('registration refuses an inconsistent catalog', () => {
  it('an argument declared differently by two operations needs its wire form in the spec', () => {
    const reg = demoRegistry();
    reg.add('demo', 'other', defineOp({ annotations: READ_ONLY, input: { id: z.string().max(5) }, argPolicy: { id: 'plain' }, run: async () => toolResultText({}, 100) }));
    const spec: ToolSpec = { ...SPEC, operations: { ...SPEC.operations, other: { line: 'other.' } } };
    expect(() => capture(spec, reg)).toThrow('demo: argument "id" differs between operations one, other; declare its wire form in the spec args');
    const withOverride = capture({ ...spec, args: { id: z.string().describe('Row id (other: at most 5 characters).') } }, reg)!;
    expect((z.toJSONSchema(withOverride.inputSchema) as { properties: Record<string, { description?: string }> }).properties.id.description)
      .toBe('Row id (other: at most 5 characters).');
  });

  it('an operation without text, a discriminator declared as an argument, or several operations without a discriminator', () => {
    const reg = demoRegistry();
    reg.add('demo', 'hidden', defineOp({ annotations: READ_ONLY, input: {}, run: async () => toolResultText({}, 100) }));
    expect(() => capture(SPEC, reg)).toThrow('Operation demo.hidden has no text in the tool spec');

    const clash = new OperationRegistry();
    clash.add('demo', 'list', defineOp({ annotations: READ_ONLY, input: { view: z.string() }, argPolicy: { view: 'plain' }, run: async () => toolResultText({}, 100) }));
    expect(() => capture(SPEC, clash)).toThrow('demo.list declares the discriminator "view" as an argument');

    const { discriminator: _omit, ...noDisc } = SPEC;
    expect(() => capture(noDisc, demoRegistry())).toThrow('demo has no discriminator but operations list, one');
  });

  it('a write operation in a read tool (hosts approve per tool name)', () => {
    const reg = demoRegistry();
    reg.add('demo', 'write', defineOp({ annotations: MUTATING, input: {}, run: async () => toolResultText({}, 100) }));
    const spec: ToolSpec = { ...SPEC, operations: { ...SPEC.operations, write: { line: 'writes.' } } };
    expect(() => capture(spec, reg)).toThrow('demo mixes read and write operations; a write operation belongs in a manage_* tool');

    const writesOnly = new OperationRegistry();
    writesOnly.add('demo', 'list', defineOp({ annotations: MUTATING, input: {}, run: async () => toolResultText({}, 100) }));
    writesOnly.add('demo', 'one', defineOp({ annotations: MUTATING, input: {}, run: async () => toolResultText({}, 100) }));
    expect(capture(SPEC, writesOnly)!.annotations).toEqual({ readOnlyHint: false, destructiveHint: true, idempotentHint: false, openWorldHint: false });
  });

  it('an operation registered twice', () => {
    const reg = demoRegistry();
    expect(() => reg.add('demo', 'one', defineOp({ annotations: READ_ONLY, input: {}, run: async () => toolResultText({}, 100) })))
      .toThrow('Operation demo.one registered twice');
  });
});

describe('handler', () => {
  const tool = () => capture(SPEC, demoRegistry())!;
  const PREFIX = 'MCP error -32602: Input validation error: Invalid arguments for tool';

  it('runs the default operation when the discriminator is omitted, with its own defaults applied', async () => {
    const result = await tool().handler({});
    expect(json(result)).toEqual({ op: 'list', args: { pageSize: 25 } });
  });

  it('refuses an argument of another operation and names the operations that take it', async () => {
    const result = await tool().handler({ view: 'list', id: 'x' });
    expect(result.isError).toBe(true);
    expect(result.content[0].text).toBe(`${PREFIX} demo(view="list"): not an argument of this operation: id (used by view="one").`);
  });

  it('validates the chosen operation: bounds and required arguments', async () => {
    const big = await tool().handler({ view: 'list', pageSize: 500 });
    const boundsStart = `${PREFIX} demo(view="list"): pageSize: `;
    expect(big.content[0].text.slice(0, boundsStart.length)).toBe(boundsStart);
    const missing = await tool().handler({ view: 'one' });
    expect(missing.isError).toBe(true);
    expect(missing.content[0].text).toContain('demo(view="one"): id: ');
  });

  it('re-checks the operation against the caller (an operation outside the enum never runs)', async () => {
    const result = await tool().handler({ view: 'secret' });
    expect(result.content[0].text).toBe(`${PREFIX} demo: view must be one of "list", "one".`);
  });

  it('drops undefined arguments instead of refusing them', async () => {
    expect(json(await tool().handler({ view: 'one', id: 'r1', pageSize: undefined }))).toEqual({ op: 'one', args: { id: 'r1' } });
  });

  it('adds the Notes block to the first page only, never to a continuation page or an error', async () => {
    const first = await tool().handler({});
    expect(first.content).toHaveLength(2);
    expect(json(first).op).toBe('list');
    expect(first.content[1].text).toBe('Notes: Rows are sorted by id.');
    const next = await tool().handler({ continuation: '/api/demo?continuation=abc' });
    expect(next.content).toHaveLength(1);
    const refused = await tool().handler({ pageSize: 0 });
    expect(refused.content).toHaveLength(1);
    // An operation without notes adds nothing.
    expect((await tool().handler({ view: 'one', id: 'r1' })).content).toHaveLength(1);
  });

  it('answers a thrown InvalidArgumentsError like a schema refusal, any other error as a soft tool error', async () => {
    const refusing = capture(SPEC, demoRegistry({ oneRun: async () => { throw new InvalidArgumentsError('id and filter exclude each other.'); } }))!;
    expect((await refusing.handler({ view: 'one', id: 'x' })).content[0].text)
      .toBe(`${PREFIX} demo(view="one"): id and filter exclude each other.`);

    const failing = capture(SPEC, demoRegistry({ oneRun: async () => { throw new Error('boom'); } }))!;
    const result = await failing.handler({ view: 'one', id: 'x' });
    expect(result.isError).toBe(true);
    expect(result.content[0].text).toContain('**Error in demo(view="one")**');
  });
});

describe('telemetry', () => {
  afterEach(() => {
    vi.unstubAllEnvs();
    vi.restoreAllMocks();
    vi.resetModules();
  });

  /** Fresh modules with tool logging on; the error class must come from the same module graph. */
  async function withLogging() {
    vi.resetModules();
    vi.stubEnv('MCP_TOOL_LOGGING', 'true');
    const op = await import('../tools/operation-tool.js');
    const shared = await import('../tools/shared.js');
    const lines: Array<Record<string, unknown>> = [];
    vi.spyOn(console, 'error').mockImplementation((line: unknown) => {
      try {
        const parsed = JSON.parse(String(line)) as Record<string, unknown>;
        if (parsed.type === 'tool_call') lines.push(parsed);
      } catch {
        // Not a structured line.
      }
    });
    return { op, shared, lines };
  }

  it('logs one tool_call line named tool.operation, an error included', async () => {
    const { op, shared, lines } = await withLogging();
    const reg = new op.OperationRegistry();
    reg.add('demo', 'list', op.defineOp({ annotations: shared.READ_ONLY, input: {}, run: async () => shared.toolResultText({ ok: true }, 100) }));
    reg.add('demo', 'one', op.defineOp({ annotations: shared.READ_ONLY, input: {}, run: async () => { throw new Error('boom'); } }));
    const tool = capture(SPEC, reg, op.registerOperationTool)!;
    await tool.handler({});
    await tool.handler({ view: 'one' });
    expect(lines.map((l) => [l.tool, l.isError])).toEqual([['demo.list', false], ['demo.one', true]]);
  });

  it('writes no tool_call line for refused arguments: the transport logs them as tool_call_rejected', async () => {
    const { op, shared, lines } = await withLogging();
    const reg = new op.OperationRegistry();
    reg.add('demo', 'list', op.defineOp({
      annotations: shared.READ_ONLY,
      input: { pageSize: z.number().max(10).optional() },
      run: async () => { throw new shared.InvalidArgumentsError('refused inside the operation.'); },
    }));
    const tool = capture(SPEC, reg, op.registerOperationTool)!;
    expect((await tool.handler({ pageSize: 50 })).isError).toBe(true);
    const inRun = await tool.handler({});
    expect(inRun.content[0].text).toBe('MCP error -32602: Input validation error: Invalid arguments for tool demo(view="list"): refused inside the operation.');
    expect(lines).toEqual([]);
  });
});

describe('argument classes', () => {
  it('refuses an operation whose argument has no class, naming both', () => {
    const reg = new OperationRegistry();
    reg.add('demo', 'list', defineOp({ annotations: READ_ONLY, input: { serialNumber: z.string().optional() }, run: async () => toolResultText({}, 100) }));
    expect(() => capture(SPEC, reg)).toThrow('demo(view="list"): argument serialNumber has no class');
  });

  it('takes the shared mechanics arguments from SHARED_ARG_CLASSES', () => {
    // The list operation declares only pageSize and continuation, and no argPolicy.
    expect(capture(SPEC, demoRegistry({ one: false }))).toBeDefined();
  });

  it('echoes every argument by its class when the operation fails', async () => {
    const reg = new OperationRegistry();
    reg.add('demo', 'list', defineOp({
      annotations: READ_ONLY,
      input: { serialNumber: z.string().optional(), query: z.string().optional(), continuation: z.string().optional() },
      argPolicy: { serialNumber: 'shape', query: 'text' },
      run: async () => { throw new Error('boom'); },
    }));
    const result = await capture(SPEC, reg)!.handler({
      serialNumber: 'SN-0042-XYZ',
      query: 'errors for alice@contoso.example',
      continuation: '/api/demo?serialNumber=SN-0042-XYZ&pageSize=50',
    });
    const text = result.content[0].text;
    expect(text).toContain('serialNumber: [string:11]');
    expect(text).toContain('query: errors for [redacted]@contoso.example');
    expect(text).toContain('continuation: /api/demo?serialNumber,pageSize');
    expect(text).not.toContain('SN-0042');
    expect(text).not.toContain('alice');
  });
});
