/**
 * Operation tools: one MCP tool per domain, one operation per question it answers.
 *
 * The catalog is always-on model context (every turn re-sends it), so the server lists a
 * few generic tools instead of one tool per backend route. Each tool picks its operation with
 * one discriminator argument (`metric`, `view`, `mode`, …); the operation's own arguments sit
 * next to it in one flat schema. Four contracts keep that honest:
 *
 *  - Role shaping: only the operations the caller may run are registered (the domain modules
 *    keep their role guards), so the discriminator enum and the flat schema of a tenant user
 *    name nothing of the platform surface. A tool with no visible operation is not listed.
 *  - Per-operation validation: the flat wire schema only types the union of all arguments;
 *    the handler validates the chosen operation's own zod shape (bounds, defaults, required
 *    arguments) and refuses an argument that belongs to another operation, naming the
 *    operations that take it. Wire arguments therefore carry no defaults: the SDK would apply
 *    them for every operation, and an operation that does not take the argument would refuse
 *    the call.
 *  - Telemetry per operation: the tool_call line and the X-MCP-Tool-Name header carry
 *    `tool.operation`, and errors name `tool(discriminator="operation")`.
 *  - Read and write never share a tool: hosts approve per tool name and read the annotations
 *    per tool, so registration refuses a tool whose operations differ in readOnlyHint.
 *  - Every argument has a class (client.ts ArgClass) that decides how the log line and the
 *    error echo render it: the operation declares it next to its schema, the mechanics
 *    arguments every tool shares have theirs in SHARED_ARG_CLASSES, and registration refuses
 *    an argument without one.
 */
import { z } from 'zod';
import type { McpServer, ToolAnnotations } from '@modelcontextprotocol/server';
import { isCurrentCallSupportOnly, type ArgClass, type ArgPolicy } from '../client.js';
import { withToolTelemetry } from '../telemetry.js';
import { toolError } from './error-handler.js';
import { InvalidArgumentsError, OPT_OUT_REASON, SUPPORT_ONLY_READ, type ToolResult } from './shared.js';

/** What an operation returns: a toolResultText page or a soft error. */
export type OperationResult = ToolResult | ReturnType<typeof toolError>;

/** One operation of a tool, as the domain modules define it. */
export interface Operation {
  /** zod shape of the operation's own arguments (bounds, defaults, required arguments). */
  readonly input: z.ZodRawShape;
  readonly run: (args: Record<string, unknown>) => Promise<OperationResult>;
  readonly annotations: ToolAnnotations;
  /**
   * The class of every argument outside SHARED_ARG_CLASSES (see ArgClass): how the log line
   * and the error echo render it. Registration refuses an argument without one.
   */
  readonly argPolicy?: ArgPolicy;
  /**
   * What this call's arguments changed about the answer, put before the operation's notes on
   * the first page of a successful result (e.g. a `from` rounded to whole days).
   */
  readonly notesFor?: (args: Record<string, unknown>) => string | undefined;
}

/**
 * Classes of the mechanics arguments whose meaning is the same in every operation; an
 * operation's own argPolicy overrides them. Anything an operation adds is classified there.
 */
export const SHARED_ARG_CLASSES: ArgPolicy = {
  tenantId: 'plain',
  sessionId: 'plain',
  days: 'plain',
  from: 'plain',
  to: 'plain',
  pageSize: 'plain',
  continuation: 'link',
};

/**
 * The class of every argument of an operation; throws for an argument without one. A class for an
 * argument the operation does not take is no error here: some inputs depend on the caller's role
 * (arg-policy.test.ts checks the classes against every role's inputs).
 */
export function resolveArgPolicy(label: string, op: Operation): ArgPolicy {
  const declared = op.argPolicy ?? {};
  const policy: Record<string, ArgClass> = {};
  const missing: string[] = [];
  for (const arg of Object.keys(op.input)) {
    const argClass = declared[arg] ?? SHARED_ARG_CLASSES[arg];
    if (argClass) policy[arg] = argClass;
    else missing.push(arg);
  }
  if (missing.length > 0) {
    throw new Error(`${label}: argument ${missing.join(', ')} has no class; add it to argPolicy (plain | text | shape | link | drop)`);
  }
  return policy;
}

/** Types `run`'s arguments from `input`, the way McpServer.registerTool types a handler. */
export function defineOp<S extends z.ZodRawShape>(def: {
  input: S;
  run: (args: z.output<z.ZodObject<S>>) => Promise<OperationResult>;
  annotations: ToolAnnotations;
  argPolicy?: ArgPolicy;
  notesFor?: (args: z.output<z.ZodObject<S>>) => string | undefined;
}): Operation {
  return def as unknown as Operation;
}

/** The key of the only operation of a tool without a discriminator. */
export const SOLE_OPERATION = '';

/** Collects the operations the caller may run, per tool. */
export class OperationRegistry {
  private readonly tools = new Map<string, Map<string, Operation>>();

  add(tool: string, operation: string, def: Operation): void {
    let ops = this.tools.get(tool);
    if (!ops) {
      ops = new Map();
      this.tools.set(tool, ops);
    }
    if (ops.has(operation)) throw new Error(`Operation ${tool}.${operation} registered twice`);
    ops.set(operation, def);
  }

  /** The sole operation of a tool without a discriminator. */
  addSole(tool: string, def: Operation): void {
    this.add(tool, SOLE_OPERATION, def);
  }

  operations(tool: string): ReadonlyMap<string, Operation> {
    return this.tools.get(tool) ?? new Map();
  }

  toolNames(): string[] {
    return [...this.tools.keys()];
  }
}

/** Model-facing text of one operation. */
export interface OperationText {
  /** One routing line in the tool description: which question the operation answers. */
  line: string;
  /**
   * How to read the result. Sent as a second text block with the first page of a successful
   * result (not with continuation pages), so it costs context only when the operation runs.
   */
  notes?: string;
}

export interface ToolSpec {
  name: string;
  title: string;
  /** Opening of the description; the operation lines follow it. */
  summary: string;
  /** Discriminator argument; absent for a tool with a single operation. */
  discriminator?: {
    name: string;
    /** Operation run when the argument is omitted. */
    default?: string;
  };
  /** Text per operation, in listing order; a single-operation tool uses SOLE_OPERATION. */
  operations: Record<string, OperationText>;
  /**
   * Wire definitions of arguments that several operations share with different bounds or
   * descriptions. Every other argument is taken from the one operation that declares it, or
   * from the identical declaration all its operations share.
   */
  args?: Record<string, z.ZodType>;
  /**
   * Arguments whose name does not tell which operations take them (pageSize, severity). Their wire
   * description starts with those operations, read from the ones the caller may run; nothing is
   * added where all of them take the argument.
   */
  scopedArgs?: readonly string[];
}

/** The registered shape of one tool, for tests and the catalog audit. */
export interface RegisteredOperationTool {
  name: string;
  operations: string[];
  handler: (args: Record<string, unknown>) => Promise<OperationResult>;
}

const DEFAULT_KEY = 'default';

function isRequired(schema: z.ZodType): boolean {
  return !schema.safeParse(undefined).success;
}

/** Peel optional/default layers, keeping the outermost description and the default value. */
function peel(schema: z.ZodType): { inner: z.ZodType; description?: string; defaultValue?: unknown } {
  let s: z.ZodType = schema;
  let description = schema.description;
  let defaultValue: unknown;
  for (;;) {
    if (s instanceof z.ZodDefault) {
      defaultValue = (s.def as { defaultValue: unknown }).defaultValue;
      s = s.unwrap() as z.ZodType;
    } else if (s instanceof z.ZodOptional) {
      s = s.unwrap() as z.ZodType;
    } else {
      break;
    }
    description ??= s.description;
  }
  return { inner: s, description, defaultValue };
}

/** Wire type of an argument: no default applied (see the module comment), but still listed. */
function wireType(schema: z.ZodType, required: boolean): z.ZodType {
  const { inner, description, defaultValue } = peel(schema);
  const base = required ? inner : inner.optional();
  const meta: Record<string, unknown> = {};
  if (description !== undefined) meta.description = description;
  if (defaultValue !== undefined) meta.default = defaultValue;
  return Object.keys(meta).length > 0 ? base.meta(meta) : base;
}

function fingerprint(schema: z.ZodType): string {
  const { inner, description, defaultValue } = peel(schema);
  return JSON.stringify([z.toJSONSchema(inner, { io: 'input', unrepresentable: 'any' }), description ?? null, defaultValue ?? null]);
}

function unionAnnotations(ops: Operation[]): ToolAnnotations {
  return {
    readOnlyHint: ops.every((o) => o.annotations.readOnlyHint === true),
    destructiveHint: ops.some((o) => o.annotations.destructiveHint === true),
    idempotentHint: ops.every((o) => o.annotations.idempotentHint === true),
    openWorldHint: ops.some((o) => o.annotations.openWorldHint === true),
  };
}

/** `metric="apps"` style label of one operation. */
export function operationLabel(spec: ToolSpec, op: string): string {
  return spec.discriminator ? `${spec.name}(${spec.discriminator.name}="${op}")` : spec.name;
}

function formatIssues(error: z.ZodError): string {
  return error.issues
    .map((i) => (i.path.length > 0 ? `${i.path.join('.')}: ${i.message}` : i.message))
    .join('; ');
}

/**
 * The SDK's own wording for refused arguments: the transport-level rejection sniffer counts
 * these as `tool_call_rejected` (a confused model), not as a failed tool.
 */
function invalidArguments(label: string, message: string): OperationResult {
  return {
    content: [{ type: 'text', text: `MCP error -32602: Input validation error: Invalid arguments for tool ${label}: ${message}` }],
    isError: true,
    _meta: {},
  };
}

/**
 * Marks every page of a read that names an opted-out tenant; a result that already carries the notice
 * (get_session) gets no second one. That a platform-wide list leaves such tenants out is said once, in the
 * server instructions: a line about it under every answer would be noise.
 */
function withSupportOnly(result: OperationResult): OperationResult {
  if (result.isError || !isCurrentCallSupportOnly()) return result;
  if (result.content.some((c) => c.type === 'text' && c.text.includes(OPT_OUT_REASON))) return result;
  return { ...result, content: [...result.content, { type: 'text' as const, text: SUPPORT_ONLY_READ }] } as OperationResult;
}

function withNotes(result: OperationResult, notes: string | undefined, continued: boolean): OperationResult {
  if (!notes || continued || result.isError) return result;
  return { ...result, content: [...result.content, { type: 'text' as const, text: `Notes: ${notes}` }] } as OperationResult;
}

function describeTool(spec: ToolSpec, visible: string[]): string {
  if (!spec.discriminator) return spec.summary;
  const lines = visible.map((op) => {
    const mark = op === spec.discriminator!.default ? ' (default)' : '';
    return `- ${op}${mark}: ${spec.operations[op].line}`;
  });
  return `${spec.summary}\n${spec.discriminator.name}:\n${lines.join('\n')}`;
}

/** Puts the operations that take an argument before its description, or those that do not where they are fewer. */
function withScope(schema: z.ZodType, takenBy: string[], visible: string[]): z.ZodType {
  const others = visible.filter((op) => !takenBy.includes(op));
  if (others.length === 0) return schema;
  const scope = others.length < takenBy.length ? `Not for ${others.join(', ')}.` : `${takenBy.join(', ')}:`;
  return schema.meta({ ...schema.meta(), description: `${scope} ${schema.description ?? ''}`.trim() });
}

/** Build the wire shape of a tool from its visible operations. */
function wireShape(spec: ToolSpec, visible: Array<[string, Operation]>): z.ZodRawShape {
  const shape: Record<string, z.ZodType> = {};
  if (spec.discriminator) {
    const keys = visible.map(([k]) => k) as [string, ...string[]];
    const hasDefault = spec.discriminator.default !== undefined && keys.includes(spec.discriminator.default);
    const e = z.enum(keys);
    shape[spec.discriminator.name] = hasDefault ? e.optional() : e;
  }
  const declarers = new Map<string, Array<[string, z.ZodType]>>();
  for (const [opKey, op] of visible) {
    for (const [arg, schema] of Object.entries(op.input)) {
      if (spec.discriminator && arg === spec.discriminator.name) {
        throw new Error(`${spec.name}.${opKey} declares the discriminator "${arg}" as an argument`);
      }
      const list = declarers.get(arg) ?? [];
      list.push([opKey, schema as z.ZodType]);
      declarers.set(arg, list);
    }
  }
  for (const [arg, list] of declarers) {
    const requiredEverywhere = list.length === visible.length && list.every(([, s]) => isRequired(s));
    const scoped = (schema: z.ZodType): z.ZodType => (spec.scopedArgs?.includes(arg)
      ? withScope(schema, list.map(([k]) => k), visible.map(([k]) => k))
      : schema);
    const override = spec.args?.[arg];
    if (override) {
      shape[arg] = scoped(wireType(override, requiredEverywhere));
      continue;
    }
    const prints = new Set(list.map(([, s]) => fingerprint(s)));
    if (prints.size > 1) {
      throw new Error(
        `${spec.name}: argument "${arg}" differs between operations ${list.map(([k]) => k).join(', ')}; ` +
        'declare its wire form in the spec args',
      );
    }
    shape[arg] = scoped(wireType(list[0][1], requiredEverywhere));
  }
  return shape;
}

/**
 * Register one operation tool for the caller. Returns undefined when the caller may run none
 * of its operations (the tool is then not listed at all).
 */
export function registerOperationTool(server: McpServer, spec: ToolSpec, registry: OperationRegistry): RegisteredOperationTool | undefined {
  const available = registry.operations(spec.name);
  for (const op of available.keys()) {
    if (!(op in spec.operations)) throw new Error(`Operation ${spec.name}.${op || DEFAULT_KEY} has no text in the tool spec`);
  }
  const visible = Object.keys(spec.operations)
    .filter((op) => available.has(op))
    .map((op) => [op, available.get(op)!] as [string, Operation]);
  if (visible.length === 0) return undefined;
  if (new Set(visible.map(([, o]) => o.annotations.readOnlyHint === true)).size > 1) {
    // Hosts approve per tool name: a write in a read tool would take the reads' auto-approval
    // away, and approving the tool for its reads would approve the write as well.
    throw new Error(`${spec.name} mixes read and write operations; a write operation belongs in a manage_* tool`);
  }
  if (!spec.discriminator && (visible.length !== 1 || visible[0][0] !== SOLE_OPERATION)) {
    throw new Error(`${spec.name} has no discriminator but operations ${visible.map(([k]) => k).join(', ')}`);
  }
  const visibleKeys = visible.map(([k]) => k);
  const opsByKey = new Map(visible);
  const argPolicies = new Map(visible.map(([k, o]) => [k, resolveArgPolicy(operationLabel(spec, k), o)]));
  const declaredArgs = new Map(visible.map(([k, o]) => [k, new Set(Object.keys(o.input)) as ReadonlySet<string>]));
  const discName = spec.discriminator?.name;

  const handler = async (rawArgs: Record<string, unknown>): Promise<OperationResult> => {
    const rest: Record<string, unknown> = { ...rawArgs };
    let opKey = SOLE_OPERATION;
    if (discName) {
      opKey = (rest[discName] as string | undefined) ?? spec.discriminator!.default ?? '';
      delete rest[discName];
    }
    const label = operationLabel(spec, opKey);
    const op = opsByKey.get(opKey);
    if (!op) {
      // The wire enum already refuses this; the handler re-checks so a role change between
      // tools/list and tools/call can never reach an operation the caller may not run.
      return invalidArguments(spec.name, `${discName} must be one of ${visibleKeys.map((k) => `"${k}"`).join(', ')}.`);
    }
    const args = Object.fromEntries(Object.entries(rest).filter(([, v]) => v !== undefined));
    const foreign = Object.keys(args).filter((k) => !(k in op.input));
    if (foreign.length > 0) {
      const where = foreign.map((k) => {
        const users = visibleKeys.filter((o) => k in opsByKey.get(o)!.input);
        return users.length > 0 ? `${k} (used by ${discName}=${users.map((u) => `"${u}"`).join(', ')})` : k;
      });
      return invalidArguments(label, `not an argument of this operation: ${where.join('; ')}.`);
    }
    const parsed = z.object(op.input).safeParse(args);
    if (!parsed.success) return invalidArguments(label, formatIssues(parsed.error));
    const telemetryName = discName ? `${spec.name}.${opKey}` : spec.name;
    try {
      return await withToolTelemetry(telemetryName, args, async () => {
        try {
          const result = await op.run(parsed.data as Record<string, unknown>);
          const notes = [op.notesFor?.(parsed.data as Record<string, unknown>), spec.operations[opKey].notes].filter(Boolean).join(' ');
          return withNotes(withSupportOnly(result), notes || undefined, typeof args.continuation === 'string');
        } catch (error: unknown) {
          // An argument refusal leaves the telemetry wrapper as a throw, so it writes no
          // tool_call line; every other failure becomes a soft error inside it.
          if (error instanceof InvalidArgumentsError) throw error;
          return toolError(label, args, error);
        }
      }, argPolicies.get(opKey), { declared: declaredArgs.get(opKey)!, args, readOnly: op.annotations.readOnlyHint === true });
    } catch (error: unknown) {
      if (error instanceof InvalidArgumentsError) return invalidArguments(label, error.message);
      throw error;
    }
  };

  server.registerTool(
    spec.name,
    {
      title: spec.title,
      description: describeTool(spec, visibleKeys),
      inputSchema: z.object(wireShape(spec, visible)),
      annotations: unionAnnotations(visible.map(([, o]) => o)),
    },
    (args: Record<string, unknown>) => handler(args),
  );
  return { name: spec.name, operations: visibleKeys, handler };
}
