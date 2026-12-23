/**
 * Catalog budget: what an MCP host receives per role (instructions + tools/list) is always-on
 * context for the model. Hosts without tool deferral (claude.ai connectors) inject the whole
 * catalog on every turn, so its size is a per-turn cost; Claude Code additionally truncates
 * every `instructions` string and every tool description silently at 2048 characters.
 *
 * These tests are a ratchet over the REAL wire catalog (served by the production factory over
 * loopback HTTP, exactly as mcp-http.test.ts does): lower a ceiling after a diet, never raise
 * one without a measured reason. `scripts/audit-catalog.ts` prints the per-tool breakdown.
 */
import { describe, it, expect, beforeAll, afterAll } from 'vitest';
import express from 'express';
import type { Server } from 'node:http';
import { Client, StreamableHTTPClientTransport } from '@modelcontextprotocol/client';
import { createMcpRequestHandler } from '../mcp-http.js';
import { buildInstructions, createServerForCaller, type ServerDeps } from '../mcp-server-factory.js';
import { runWithCaller } from '../client.js';
import type { SearchProvider } from '../search-provider.js';

/** Stand-in for the indexed corpora — registration only checks `size`, so every tool joins. */
const stub = (size = 3): SearchProvider => ({ name: 'stub', semanticCapable: true, size, index: async () => {}, search: async () => [] });
const DEPS: ServerDeps = {
  serverVersion: '0.0.0-test',
  knowledgeBase: stub(),
  eventTypeIndex: stub(),
  docs: { vector: stub(), sections: ['concepts', 'trust'] },
};

/** Claude Code cuts each instructions string and each tool description here, silently. */
const HOST_TEXT_CAP_CHARS = 2048;

interface Role {
  label: string;
  isGlobalAdmin: boolean;
  isGlobalReader: boolean;
  delegatedTenantIds?: string[];
  /** Member role in the token's tenant; "Admin" adds the rule dry-runs (client.ts canRunRuleDryRun). */
  tenantRole?: string;
  /** Ratchet: serialized `tools` array of tools/list, in characters (post-diet baseline 2026-09-22 + ~3 %). */
  maxCatalogChars: number;
}
const ROLES: Role[] = [
  // Lowered 2026-12-19 by the consolidation into operation tools (Global Admin 61 → 15 tools, tenant user 28 → 8):
  // one description per domain with one line per operation, reading guidance moved into the first result page
  // (measured 43,534, 31,445, 22,685, 21,774 and 23,654 chars; before 102,904, 83,220, 55,580, 52,348 and 56,713).
  // Global Admin raised 2026-12-19 by 164 chars for get_session(view="export"): one operation line and one enum value.
  // Raised 2026-12-19 for both window forms on every operation with a window: one days/from/to text per tool, and
  // days on query_events (raw) and query_logs (164 to 173 chars per role). Global Admin another 380 chars: the
  // telemetry stores and tables moved from every telemetry result's notes (509 → 133 chars as rendered) into the
  // store and query descriptions, where they help before the first call.
  // Raised 2026-12-20 by 216 chars per role for get_metrics(metric="time") enrollmentClass and includeDaily (the
  // platform-wide call was over the response cap on every call) and "timeline: required on the first page"; the
  // platform roles another 232 chars for get_metrics(metric="ime_patterns") imeAgentVersion and patternId (same reason).
  // Lowered 2026-12-20 by 47 chars per role (platform roles 59): every list pages with its nextLink alone, so the
  // by=location hint to re-send the filters left find_sessions (and the software scope its schema default).
  // Global Admin lowered 2026-12-20 by another 10 chars: manage_session(action="annotate") keeps an omitted field, and
  // the verdict text no longer restates the rule its operation line carries.
  // Platform roles raised 2026-12-20 by 23 chars: get_metrics(metric="tenant_activity", view="ranking") pages (a 210-tenant
  // ranking was 51 KB in one answer and went to a file), and the pageSize text names its default and maximum.
  // Raised 2026-12-20 by 308 chars per role: find_sessions(by="event"|"cve"|"location") take fields too (lean rows
  // by default; a by="event" page of 183 full rows measured 271,642 chars), so the one fields description names cve,
  // the location keys, "all" and which searches answer lean rows.
  // Lowered 2026-12-21 by 12 chars per role: query_events(mode="timeline") no longer claims "in sequence" (pages
  // follow the device time; its notes say how to read them).
  // Platform roles raised 2026-12-21 by 205 chars: get_tenants(view="list") filters by detectionImprovementOptOut, so
  // the tenants that platform scope leaves out of session, event and device lists are one call away instead of a
  // scan of every tenant. Every role lowered by 3 chars: vulnerabilities count affected sessions, not devices.
  // Raised 2026-12-22 by 84 chars per role: query_logs(source="audit") leaves out the sessions the retention deleted
  // on its own and takes includeDeletions (1,128 of the 1,283 rows of six days were such deletions, a first page held
  // nothing else); the fields text lost its list of the searches that answer lean rows, since all of them do.
  // Lowered 2026-12-22 (Global Admin by 274, the member roles by 68, delegated by 82, Global Reader by 1): texts that named values no
  // one writes or filters that never matched are corrected and shorter; every argument of one metric names it, and
  // days names the metrics without a window (9 of 56 refused arguments of five days were days on such a metric).
  // Raised 2026-12-22 by 401 (Global Admin) and 409 chars: find_sessions(by="app") and get_session(view="vulnerabilities").
  // 30 and 4 reads of the raw tables in 30 days answered these questions for the Global Admin; no other role could ask them.
  // Raised 2026-12-23 (Global Admin 562, Global Reader 409, the member roles 163, delegated 148 chars): the arguments many
  // operations share (pageSize, tenantId, severity) start with the operations that take them; a refused one costs a call.
  { label: 'global-admin', isGlobalAdmin: true, isGlobalReader: false, maxCatalogChars: 45_918 },
  { label: 'global-reader', isGlobalAdmin: false, isGlobalReader: true, maxCatalogChars: 33_423 },
  { label: 'tenant-admin', isGlobalAdmin: false, isGlobalReader: false, tenantRole: 'Admin', maxCatalogChars: 23_908 },
  { label: 'tenant-user', isGlobalAdmin: false, isGlobalReader: false, maxCatalogChars: 22_997 },
  { label: 'delegated', isGlobalAdmin: false, isGlobalReader: false, delegatedTenantIds: ['11111111-1111-4111-8111-111111111111'], maxCatalogChars: 24_848 },
];

/**
 * Shared-mechanics arguments should read the same everywhere (shared.ts helpers); each distinct
 * wording is one more contract the model has to reconcile. Ratchet on the variant count in the
 * Global Admin catalog. Since the operation tools (2026-12-19) an argument has one wire description
 * per tool, so the count is at most the number of tools that take it. The operations a scoped argument starts with
 * (ToolSpec.scopedArgs) differ by tool on purpose and do not count.
 */
const MAX_ARG_DESCRIPTION_VARIANTS: Record<string, number> = { tenantId: 6, pageSize: 6, continuation: 2, days: 5 };

/**
 * Domains a description may name. Anything else that looks like a domain is treated as a
 * customer identifier (hard rule: no real customer domains, tenant names or tenant IDs in code).
 */
const ALLOWED_DOMAINS = new Set(['autopilotmonitor.com', 'docs.autopilotmonitor.com', 'contoso.com', 'json-schema.org']);
const DOMAIN_RE = /\b(?:[a-z0-9-]+\.)+(?:com|de|net|org|io)\b/gi;
const GUID_RE = /\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b/gi;

type Tool = { name: string; description?: string; inputSchema: { properties?: Record<string, { description?: string }> } };
interface Snapshot { instructions: string; tools: Tool[] }

let httpServer: Server;
let url: URL;
let role: Role = ROLES[0];
const snapshots = new Map<string, Snapshot>();

beforeAll(async () => {
  const app = express();
  app.use('/mcp', express.json({ limit: '256kb' }));
  const handler = createMcpRequestHandler(() => createServerForCaller(DEPS), { onerror: () => {} });
  app.post('/mcp', (req, res) =>
    runWithCaller(
      {
        token: 'test-token',
        isGlobalAdmin: role.isGlobalAdmin,
        isGlobalReader: role.isGlobalReader,
        upn: 'caller@contoso.com',
        ...(role.delegatedTenantIds ? { delegatedTenantIds: role.delegatedTenantIds } : {}),
        ...(role.tenantRole ? { tenantRole: role.tenantRole } : {}),
      },
      () => handler(req, res),
    ),
  );
  await new Promise<void>((resolve) => { httpServer = app.listen(0, '127.0.0.1', () => resolve()); });
  const addr = httpServer.address();
  if (typeof addr !== 'object' || addr === null) throw new Error('no address');
  url = new URL(`http://127.0.0.1:${addr.port}/mcp`);

  for (role of ROLES) {
    const client = new Client({ name: 'budget-test', version: '0.0.0' }, { versionNegotiation: { mode: 'legacy' } });
    await client.connect(new StreamableHTTPClientTransport(url));
    try {
      snapshots.set(role.label, { instructions: client.getInstructions() ?? '', tools: (await client.listTools()).tools as Tool[] });
    } finally {
      await client.close();
    }
  }
});

afterAll(async () => {
  await new Promise<void>((resolve) => httpServer.close(() => resolve()));
});

const snap = (label: string): Snapshot => {
  const s = snapshots.get(label);
  if (!s) throw new Error(`no snapshot for ${label}`);
  return s;
};

describe('catalog size ratchet (per role)', () => {
  for (const r of ROLES) {
    it(`${r.label}: tools/list stays under ${r.maxCatalogChars} chars`, () => {
      const chars = JSON.stringify(snap(r.label).tools).length;
      expect(chars, `${r.label} catalog grew to ${chars} chars — shrink a description or lower nothing without a measured reason`)
        .toBeLessThanOrEqual(r.maxCatalogChars);
    });
  }
});

describe('schema overhead', () => {
  it('no inputSchema carries the $schema draft URL (stripped after registration)', () => {
    for (const r of ROLES) {
      const carrying = snap(r.label).tools.filter((t) => '$schema' in (t.inputSchema as Record<string, unknown>)).map((t) => t.name);
      expect(carrying, r.label).toEqual([]);
    }
  });
});

describe('shared-mechanics arguments have few wording variants', () => {
  for (const [arg, max] of Object.entries(MAX_ARG_DESCRIPTION_VARIANTS)) {
    it(`${arg}: at most ${max} distinct descriptions in the Global Admin catalog`, () => {
      const variants = new Set<string>();
      for (const t of snap('global-admin').tools) {
        const d = t.inputSchema.properties?.[arg]?.description;
        if (d) variants.add(d.replace(/^(?:Not for [\w, ]+\.|[\w, ]+:) (?=[A-Z])/, ''));
      }
      expect([...variants].length, [...variants].join('\n---\n')).toBeLessThanOrEqual(max);
    });
  }
});

describe('no customer identifiers in any catalog text', () => {
  for (const r of ROLES) {
    it(`${r.label}: descriptions, argument descriptions and instructions name no foreign domain or GUID`, () => {
      const { instructions, tools } = snap(r.label);
      const texts: Array<[string, string]> = [['instructions', instructions]];
      for (const t of tools) {
        texts.push([t.name, t.description ?? '']);
        for (const [arg, p] of Object.entries(t.inputSchema.properties ?? {})) texts.push([`${t.name}.${arg}`, p.description ?? '']);
      }
      const offenders: string[] = [];
      for (const [where, text] of texts) {
        for (const m of text.match(DOMAIN_RE) ?? []) if (!ALLOWED_DOMAINS.has(m.toLowerCase())) offenders.push(`${where}: ${m}`);
        // The delegated instructions legitimately echo the caller's own managed tenant IDs.
        if (where !== 'instructions') for (const m of text.match(GUID_RE) ?? []) offenders.push(`${where}: ${m}`);
      }
      expect(offenders).toEqual([]);
    });
  }
});

describe('host truncation cap (2048 chars, silent)', () => {
  // Texts known to exceed the cap. Empty since the 2026-09-22 diet; an entry here means a text
  // loses guidance in Claude Code today, so add one only with the shortening scheduled.
  const KNOWN_OVER_CAP = new Set<string>([]);

  it('the delegated instructions keep room for a realistic managed-tenant list', () => {
    const five = Array.from({ length: 5 }, (_, i) => `${String(i).repeat(8)}-0000-4000-8000-000000000000`);
    const text = buildInstructions(DEPS, false, false, true, five, 'aaaaaaaa-0000-4000-8000-000000000000');
    expect(text.length).toBeLessThanOrEqual(HOST_TEXT_CAP_CHARS);
    // The scope line (the only role-specific guidance) sits before anything the cap could cut.
    expect(text.indexOf('Scope:')).toBeLessThan(200);
  });

  it('every instructions string and tool description fits, except the known over-cap texts', () => {
    const over: string[] = [];
    for (const r of ROLES) {
      const { instructions, tools } = snap(r.label);
      if (instructions.length > HOST_TEXT_CAP_CHARS) over.push(`instructions:${r.label}`);
      for (const t of tools) if ((t.description ?? '').length > HOST_TEXT_CAP_CHARS) over.push(t.name);
    }
    const unexpected = [...new Set(over)].filter((n) => !KNOWN_OVER_CAP.has(n));
    expect(unexpected, 'new text above the host cap — it will be truncated silently in Claude Code').toEqual([]);
  });

  it('the known over-cap list carries no stale entry', () => {
    const over = new Set<string>();
    for (const r of ROLES) {
      const { instructions, tools } = snap(r.label);
      if (instructions.length > HOST_TEXT_CAP_CHARS) over.add(`instructions:${r.label}`);
      for (const t of tools) if ((t.description ?? '').length > HOST_TEXT_CAP_CHARS) over.add(t.name);
    }
    const stale = [...KNOWN_OVER_CAP].filter((n) => !over.has(n));
    expect(stale, 'text is under the cap now — drop it from KNOWN_OVER_CAP').toEqual([]);
  });
});
