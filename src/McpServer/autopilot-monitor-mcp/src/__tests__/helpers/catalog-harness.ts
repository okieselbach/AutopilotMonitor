/**
 * Test harness for the operation-tool catalog: registers the real catalog for one caller role on a
 * recording server and hands back every listed tool with its wire definition and its handler.
 * The handler is the real one (per-operation validation, notes, error wrapping); only the SDK's
 * wire-schema parse is skipped, so a test of argument bounds parses `inputSchema` itself or reads
 * the handler's refusal.
 */
import type { z } from 'zod';
import type { McpServer } from '@modelcontextprotocol/server';
import { registerCatalog, type CatalogContext } from '../../tools/catalog.js';
import { registerRetiredTools } from '../../tools/retired-tools.js';

export interface ToolCallResult {
  content: Array<{ type: string; text: string }>;
  isError?: boolean;
  _meta?: Record<string, unknown>;
}

export type ToolHandler = (args: Record<string, unknown>) => Promise<ToolCallResult>;

export interface CapturedTool {
  description: string;
  /** Typed with classic zod schemas, so a test can call `.safeParse` on a single argument. */
  inputSchema: z.ZodObject<Record<string, z.ZodType>>;
  annotations: Record<string, unknown>;
  handler: ToolHandler;
}

/** The caller roles the catalog distinguishes. */
export const ROLES = {
  globalAdmin: { ga: true, strictGa: true, delegated: false, ruleDryRun: true },
  globalReader: { ga: true, strictGa: false, delegated: false, ruleDryRun: true },
  tenantAdmin: { ga: false, strictGa: false, delegated: false, ruleDryRun: true },
  tenantUser: { ga: false, strictGa: false, delegated: false, ruleDryRun: false },
  delegated: { ga: false, strictGa: false, delegated: true, ruleDryRun: false },
} satisfies Record<string, CatalogContext>;

/**
 * Every tool the role lists, by name. Pass `retired: true` to also capture the retired names
 * the role may still reach (they are registered, but hidden from tools/list).
 */
export function captureTools(ctx: Partial<CatalogContext> = {}, options: { retired?: boolean } = {}): Record<string, CapturedTool> {
  const ga = ctx.ga ?? false;
  const full: CatalogContext = { strictGa: ga, delegated: false, ruleDryRun: ga, ...ctx, ga };
  const tools: Record<string, CapturedTool> = {};
  const fake = {
    registerTool: (name: string, def: { description?: string; inputSchema: z.ZodObject<Record<string, z.ZodType>>; annotations?: Record<string, unknown> }, handler: (args: Record<string, unknown>, extra: unknown) => Promise<ToolCallResult> | ToolCallResult) => {
      tools[name] = {
        description: def.description ?? '',
        inputSchema: def.inputSchema,
        annotations: def.annotations ?? {},
        handler: async (args) => handler(args, {}),
      };
    },
  } as unknown as McpServer;
  const registered = registerCatalog(fake, full);
  if (options.retired) {
    registerRetiredTools(fake, registered);
  } else {
    for (const name of Object.keys(tools)) if (!registered.some((t) => t.name === name)) delete tools[name];
  }
  return tools;
}

/** Shorthand: call one tool of a role's catalog. Throws when the role does not list the tool. */
export async function callTool(ctx: Partial<CatalogContext>, tool: string, args: Record<string, unknown>): Promise<ToolCallResult> {
  const t = captureTools(ctx)[tool];
  if (!t) throw new Error(`${tool} is not listed for this role`);
  return t.handler(args);
}

/** The text of a result's first content block. */
export function resultText(result: ToolCallResult): string {
  return result.content[0]?.text ?? '';
}
