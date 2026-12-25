import { randomUUID } from 'node:crypto';
import { ProtocolErrorCode } from '@modelcontextprotocol/server';
import {
  createToolCallContext, runWithToolCallContext, hasGlobalScope, isDelegated, getCallerUpn, getCallerSignal,
  type ArgClass, type ArgPolicy, type OperationCall,
} from './client.js';
import { InvalidArgumentsError, OVERFLOW_META_KEY } from './tools/shared.js';

export const toolLoggingEnabled = process.env.MCP_TOOL_LOGGING === 'true';

/**
 * The structured start line, one per process and always on: readiness as a trend, queryable next to the
 * tool_call lines (`| where Log_s startswith '{"type":"boot"'`), plus the per-account message budget the
 * access guard enforces — the GA usage page reads that value back instead of retyping it.
 */
export function bootLine(
  fields: { readyMs: number; version: string; commit: string; docsCommit: string; rateLimitPerMinute: number },
  now: Date = new Date(),
): string {
  return JSON.stringify({ type: 'boot', ...fields, timestamp: now.toISOString() });
}

// Caps keep a single log line small no matter what the model sends (test_rule(mode="validate")
// takes whole rule JSON objects; queries are free text).
const ARG_VALUE_CAP = 200;
const ARGS_TOTAL_CAP = 1500;
const QUERY_CAP = 300;
const ERROR_MESSAGE_CAP = 300;

function cap(s: string, max: number): string {
  return s.length > max ? s.slice(0, max) + `…(+${s.length - max})` : s;
}

/**
 * Per-argument echo policy (see client.ts ArgClass): every operation declares a class for each
 * argument it takes next to its schema, and operation-tool.ts refuses a gap at registration. It
 * travels in the tool-call context, so the SAME policy governs the `tool_call` log line and the
 * "Parameters used" block toolError appends to an error result. For
 * manage_tenant_config(action="update").fields this keeps the useful signal (which fields a
 * Global Admin changes) while the clear-text values (webhook URLs, SAS URLs, custom headers)
 * never reach the container log stream — the backend keeps them in the backup snapshot and the
 * audit log, both GA-gated.
 */
export type { ArgPolicy };

/**
 * An e-mail address: the local part goes, the domain stays (the agent redacts account names the same way).
 * A run of local-part characters matches whether or not a domain follows it, so a run without one is consumed as it
 * stands. With the "@" required, every character of the run would start a scan of its own: quadratic in a text the
 * caller sizes, on the one thread that serves every tenant.
 */
const EMAIL_ADDRESS = /[A-Za-z0-9._%+'-]+(?:@((?:[A-Za-z0-9-]+\.)+[A-Za-z]{2,}))?/g;
/** A user or domain SID (S-1-5-21-…, Entra S-1-12-1-…): the authority stays, the sub-authorities go. */
const USER_SID = /\b(S-1-(?:5-21|12-1))(?:-\d+){2,}/gi;

/** Free text with e-mail addresses and user SIDs replaced; every other word stays. Linear in the length of the text. */
export function scrubFreeText(text: string): string {
  return text
    .replace(EMAIL_ADDRESS, (run, domain: string | undefined) => (domain === undefined ? run : `[redacted]@${domain}`))
    .replace(USER_SID, '$1-[redacted]');
}

function renderShape(value: unknown): string {
  if (typeof value === 'string') return `[string:${value.length}]`;
  if (Array.isArray(value)) return `[array:${value.length}]`;
  if (typeof value === 'object' && value !== null) return scrubFreeText(Object.keys(value).join(','));
  return `[${typeof value}]`;
}

/** A continuation without the values its link repeats: path and parameter names of a nextLink. */
function renderLink(value: unknown): string {
  if (typeof value !== 'string') return renderShape(value);
  // An opaque token encodes the backend cursor, whose row keys can name a person.
  if (!value.startsWith('/api/')) return renderShape(value);
  const query = value.indexOf('?');
  if (query === -1) return value;
  const names = new Set(new URLSearchParams(value.slice(query + 1)).keys());
  return `${value.slice(0, query)}?${[...names].join(',')}`;
}

function renderArg(value: unknown, argClass: ArgClass): string {
  switch (argClass) {
    case 'plain': return typeof value === 'string' ? value : JSON.stringify(value) ?? '';
    case 'text': return scrubFreeText(typeof value === 'string' ? value : JSON.stringify(value) ?? '');
    case 'link': return renderLink(value);
    default: return renderShape(value);
  }
}

/**
 * Compact, size-bounded view of the tool arguments for the log line. Values are
 * individually capped and the whole summary is bounded, so a pathological arg
 * object can never bloat a log line. Null/undefined entries are dropped. An
 * argument without a class shows only its shape.
 */
export function summarizeArgs(
  args: Record<string, unknown>,
  policy?: ArgPolicy,
): Record<string, string> | undefined {
  const out: Record<string, string> = {};
  let total = 0;
  for (const [key, value] of Object.entries(args)) {
    if (value === null || value === undefined) continue;
    const argClass = policy?.[key] ?? 'shape';
    if (argClass === 'drop') continue;
    const rendered = cap(renderArg(value, argClass), ARG_VALUE_CAP);
    total += key.length + rendered.length;
    if (total > ARGS_TOTAL_CAP) {
      out['…'] = 'args summary truncated';
      break;
    }
    out[key] = rendered;
  }
  return Object.keys(out).length > 0 ? out : undefined;
}

/** Caller scope for usage analysis — which audience a tool struggle belongs to. */
export function callerScope(): 'ga' | 'delegated' | 'tenant' {
  if (hasGlobalScope()) return 'ga';
  if (isDelegated()) return 'delegated';
  return 'tenant';
}

interface ToolResultShape {
  isError?: boolean;
  content?: Array<{ type?: string; text?: string }>;
  _meta?: Record<string, unknown>;
}

/**
 * Wraps an MCP tool handler to:
 * 1. Always: propagate the tool name via AsyncLocalStorage so apiFetch sends
 *    the X-MCP-Tool-Name header to the backend (tracked in App Insights).
 * 2. Optionally (MCP_TOOL_LOGGING=true): emit one structured JSON line per call
 *    to stderr, queryable via Container App Logs in Azure Monitor. Beyond
 *    duration, the line carries the quality signals backend telemetry cannot
 *    see: soft errors (handlers never throw — toolError RETURNS `isError:
 *    true`), result size vs. the tool's inline-size cap (overCap = the host
 *    will truncate), a size-bounded argument summary, and the caller scope.
 *    This is also the ONLY telemetry for tools that never call the backend
 *    (search_knowledge(source="docs"), search_knowledge ranking, test_rule(mode="validate"), get_resource).
 */
export async function withToolTelemetry<T>(
  toolName: string,
  args: Record<string, unknown>,
  fn: () => T | Promise<T>,
  argPolicy?: ArgPolicy,
  operation?: OperationCall,
): Promise<T> {
  // One correlation id per tool call — sent on every backend request the call makes and written
  // into the tool_call line below, so an MCP log line and the backend request rows join on it.
  const correlationId = randomUUID();
  const context = createToolCallContext(toolName, correlationId, argPolicy, operation);
  if (!toolLoggingEnabled) {
    return runWithToolCallContext(context, fn) as Promise<T>;
  }

  const start = Date.now();
  let threw = false;
  let rejected = false;
  let thrownMessage: string | undefined;
  let result: T | undefined;
  try {
    result = await runWithToolCallContext(context, fn);
    return result;
  } catch (err) {
    threw = true;
    // Refused arguments: the caller answers them as -32602 and the transport sniffer logs that
    // as tool_call_rejected. A tool_call line as well would count one refusal as a failed call.
    rejected = err instanceof InvalidArgumentsError;
    thrownMessage = err instanceof Error ? err.message : String(err);
    throw err;
  } finally {
    if (!rejected) {
      try {
        const r = result as ToolResultShape | undefined;
        // A page the server refused to send (toolResultText overflow) is logged at the size it
        // WOULD have had, so the size distribution keeps naming the offending calls.
        const overflow = r?._meta?.[OVERFLOW_META_KEY] as { responseChars?: number } | undefined;
        const resultChars = overflow?.responseChars
          ?? (r?.content?.reduce((sum, c) => sum + (c.text?.length ?? 0), 0) ?? 0);
        const capValue = Number(r?._meta?.['anthropic/maxResultSizeChars']);
        // The client closed the request before the result was written: the call was abandoned,
        // not failed — it must not count towards the tool's error rate.
        const cancelled = getCallerSignal()?.aborted === true;
        const isError = !cancelled && (threw || r?.isError === true);
        // What actually failed — without this every error drilldown ends at
        // guessing from args. Soft errors carry the toolError text (its first
        // lines name the error class: HTTP status / timeout / auth / not found).
        // Scrubbed like free text: a backend message can quote what the call looked up.
        const errorMessage = !isError
          ? undefined
          : cap(scrubFreeText(thrownMessage ?? r?.content?.find((c) => c.type === 'text')?.text ?? ''), ERROR_MESSAGE_CAP);
        console.error(JSON.stringify({
          type: 'tool_call',
          tool: toolName,
          correlationId,
          durationMs: Date.now() - start,
          isError,
          errorMessage,
          cancelled: cancelled ? true : undefined,
          resultChars,
          // Result exceeds the tool's size cap: the server answered with an overflow error
          // instead of the page (marker), or the advisory hint was exceeded and the host
          // truncates. A tool that is frequently overCap needs tighter defaults or projections.
          overCap: overflow !== undefined || (Number.isFinite(capValue) && capValue > 0 ? resultChars > capValue : false),
          // Automatic 429/503 retries apiFetch made for this call (absent when none): a tool that
          // retries often is hitting a rate limit its defaults should avoid.
          retries: context.retries > 0 ? context.retries : undefined,
          scope: callerScope(),
          args: summarizeArgs(args, argPolicy),
          timestamp: new Date().toISOString(),
        }));
      } catch {
        // Telemetry must never break a tool response.
      }
    }
  }
}

/**
 * Zero-hit search log — the "does content/a tool for this exist at all?" signal.
 * Reviewing these queries periodically is the most direct way to find unmet
 * demand (missing docs, missing knowledge-base rules, missing tools).
 */
export function logSearchZeroHit(tool: string, query: string, detail?: Record<string, unknown>): void {
  if (!toolLoggingEnabled) return;
  try {
    console.error(JSON.stringify({
      type: 'search_zero_hit',
      tool,
      query: cap(scrubFreeText(query), QUERY_CAP),
      ...detail,
      timestamp: new Date().toISOString(),
    }));
  } catch {
    // Telemetry must never break a tool response.
  }
}

/**
 * JSON-RPC-level tool-call rejection (Zod arg validation, unknown tool). These
 * never reach a tool handler — the SDK rejects them before dispatch — so
 * without this log the strongest "the schema/description confuses the model"
 * signal is invisible everywhere.
 */
export function logToolCallRejection(toolName: string, errorCode: number, message: string): void {
  if (!toolLoggingEnabled) return;
  try {
    console.error(JSON.stringify({
      type: 'tool_call_rejected',
      tool: toolName,
      errorCode,
      message: cap(message, 500),
      // Who was refused: without scope + upn a "tool not found" from a caller probing a
      // GA-only tool is indistinguishable from a typo (the security line in ga-tool-probe.ts
      // is the unconditional counterpart; this one is the usage-analysis view).
      scope: callerScope(),
      upn: getCallerUpn(),
      timestamp: new Date().toISOString(),
    }));
  } catch {
    // Telemetry must never break a tool response.
  }
}

// Error envelopes are tiny; anything larger is a successful tool result and is
// skipped instead of buffered.
const SNIFF_BUFFER_CAP = 10_000;

interface SniffableResponse {
  write: (...args: never[]) => boolean;
  end: (...args: never[]) => unknown;
}

/**
 * The SDK's own argument refusals (wire-schema validation, the input element limit), wrapped
 * into an isError result WITHOUT the `MCP error <code>: ` prefix that SDK 1.x put on McpError
 * messages. A handler's soft error never starts with these texts.
 */
const SDK_ARGUMENT_REFUSAL = /^(?:Input validation error: |Invalid arguments for tool )/;

/**
 * Observe the JSON-RPC response of a tools/call POST for a rejection and log
 * it via logToolCallRejection. Three shapes count as a rejection: a JSON-RPC
 * error envelope (unknown or disabled tool); a CallToolResult with isError:true
 * whose text starts with `MCP error <code>: ` (our own refusals: an operation's
 * argument check and a retired tool name); and an isError result whose text is
 * one of the SDK's argument refusals (SDK_ARGUMENT_REFUSAL), which is how the
 * SDK answers an argument its wire schema rejects, a wrong operation name
 * included. The SDK bridges the web-standard Response to the Node
 * res through Hono's getRequestListener, which depending on the body type
 * either calls res.end(string | Uint8Array) directly or pipes a ReadableStream
 * through res.write chunks followed by a bare res.end() — so BOTH must be
 * captured. Buffering stops at SNIFF_BUFFER_CAP (real rejections are a few
 * hundred bytes). Never throws into the response path.
 */
export function attachToolCallRejectionSniffer(toolName: string, res: SniffableResponse): void {
  if (!toolLoggingEnabled) return;

  let captured = '';
  let overflowed = false;
  const capture = (chunk: unknown): void => {
    if (overflowed || chunk == null) return;
    let text: string | undefined;
    if (typeof chunk === 'string') text = chunk;
    // Covers Node Buffers too (Buffer extends Uint8Array).
    else if (chunk instanceof Uint8Array) text = Buffer.from(chunk.buffer, chunk.byteOffset, chunk.byteLength).toString('utf8');
    if (text === undefined) return;
    captured += text;
    if (captured.length > SNIFF_BUFFER_CAP) {
      overflowed = true;
      captured = '';
    }
  };

  const originalWrite = res.write.bind(res);
  const originalEnd = res.end.bind(res);
  res.write = ((chunk: unknown, ...rest: unknown[]) => {
    try {
      capture(chunk);
    } catch {
      // Sniffing must never break the response.
    }
    return originalWrite(chunk as never, ...(rest as never[]));
  }) as typeof res.write;
  res.end = ((chunk?: unknown, ...rest: unknown[]) => {
    try {
      capture(chunk);
      if (!overflowed && (captured.includes('"error"') || captured.includes('"isError"'))) {
        const parsed = JSON.parse(captured) as {
          error?: { code?: number; message?: unknown };
          result?: { isError?: boolean; content?: Array<{ type?: string; text?: string }> };
        };
        if (parsed?.error?.code !== undefined) {
          // Protocol-level JSON-RPC error envelope (e.g. malformed request).
          logToolCallRejection(toolName, parsed.error.code, String(parsed.error.message ?? ''));
        } else if (parsed?.result?.isError === true) {
          // A refusal comes back as a CallToolResult, not as a JSON-RPC error envelope.
          // Handler-produced soft errors (toolError) carry neither shape, so they are
          // not double-logged here (withToolTelemetry already records them).
          const text = parsed.result.content?.find((c) => c.type === 'text')?.text ?? '';
          const match = /^MCP error (-?\d+): /.exec(text);
          if (match) {
            logToolCallRejection(toolName, Number(match[1]), text.slice(match[0].length));
          } else if (SDK_ARGUMENT_REFUSAL.test(text)) {
            logToolCallRejection(toolName, ProtocolErrorCode.InvalidParams, text);
          }
        }
      }
    } catch {
      // Sniffing must never break the response.
    }
    return originalEnd(chunk as never, ...(rest as never[]));
  }) as typeof res.end;
}
