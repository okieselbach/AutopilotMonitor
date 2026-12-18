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
  // Raised 2026-12-02 by +2,914 (GA) and +1,053 (Reader): get_maintenance_tasks (platform scope) and run_maintenance
  // (real GA only, its task enum is the generated catalog of 27 names) — the maintenance catalog of D-460 (measured
  // 97,767 and 81,053 chars). Before: +1,761 each on 2026-11-06 for get_tenant_activity.
  // Raised 2026-12-07 by +15 (GA only): run_maintenance's generated enum gained its 28th task, emailUpdates
  // (measured 97,781 chars).
  // Raised 2026-12-13 by +282 (GA, Reader and tenant-admin): search_sessions and query_raw_sessions gained the
  // deviceEndpoint filter, search_sessions the projection keys deviceEndpoint and endpointFallbackReason — the
  // address a device reported to is read through MCP only (measured 98,068, 81,340 and 53,675 chars).
  // Raised 2026-12-15 by +334 (GA and Reader) and +330 (tenant-admin): get_geographic_metrics names cloudPcLocations,
  // get_geographic_sessions gained the cloudPc filter and search_sessions the projection keys geoAsn and geoAsOrg —
  // Cloud PCs are listed apart from the physical devices, and the network operator is read through MCP
  // (measured 98,402, 81,674 and 54,005 chars).
  // Raised 2026-12-17 by +1,110 (GA), +1,094 (Reader), +1,082 (tenant-admin, tenant-user) and +1,153 (delegated):
  // get_peer_benchmark for every role, the organization next to the other organizations of its comparison groups,
  // and +16 (GA only) for peerBenchmark in run_maintenance's generated task enum (measured 99,512, 82,768, 55,087,
  // 51,896 and 56,261 chars).
  // Raised 2026-12-17 by +92 (GA, Reader and tenant-admin): get_peer_benchmark says the number of compared
  // organizations is never reported and explains smallGroup (measured 99,604, 82,860 and 55,179 chars).
  // Raised 2026-12-17 by +243 (GA, Reader, tenant-admin and tenant-user): get_time_attribution names the two
  // RealmJoin segments, the realmJoin outcome and the fleet's RealmJoin counts (measured 99,847, 83,103, 55,422
  // and 52,231 chars).
  // Raised 2026-12-17 by +117 (every role): get_peer_benchmark explains viewOnly, an organization whose own figures
  // include its virtual machines and count in no other organization's comparison (measured 99,964, 83,220, 55,539,
  // 52,348 and 56,713 chars).
  // Raised 2026-12-17 by +41 (GA and tenant-admin; the other roles stayed under their ceilings): get_peer_benchmark
  // says its durations leave out the wait for RealmJoin to begin (measured 100,005 and 55,580 chars).
  // Raised 2026-12-18 by +2,899 (GA only): session_data, the copy of a session into a tenant for demos (13 arguments,
  // a dry run and a token call; measured 102,904 chars).
  { label: 'global-admin', isGlobalAdmin: true, isGlobalReader: false, maxCatalogChars: 102_908 },
  { label: 'global-reader', isGlobalAdmin: false, isGlobalReader: true, maxCatalogChars: 83_276 },
  // Raised 2026-11-04 by +400: search_sessions gained the groupTag filter and five Autopilot
  // projection keys (measured 53,318 chars; the other roles stayed under their ceilings).
  { label: 'tenant-admin', isGlobalAdmin: false, isGlobalReader: false, tenantRole: 'Admin', maxCatalogChars: 55_587 },
  // Lowered 2026-10-11: Operators/Viewers and delegated callers without the home Admin role no longer
  // list the two rule dry-runs (measured 49,385 and 53,645 chars).
  { label: 'tenant-user', isGlobalAdmin: false, isGlobalReader: false, maxCatalogChars: 52_442 },
  { label: 'delegated', isGlobalAdmin: false, isGlobalReader: false, delegatedTenantIds: ['11111111-1111-4111-8111-111111111111'], maxCatalogChars: 56_770 },
];

/**
 * Shared-mechanics arguments should read the same everywhere (shared.ts helpers); each distinct
 * wording is one more contract the model has to reconcile. Ratchet on the variant count in the
 * Global Admin catalog (2026-09-22 post-diet baseline; pre-diet: tenantId 28, pageSize 14, continuation 10).
 * days 10 since 2026-11-05: get_api_usage's window is bounded by the 90 days the request telemetry keeps.
 * tenantId 14 since 2026-12-17: get_peer_benchmark reads one tenant and defaults to the caller's own; it has no
 * cross-tenant view.
 */
const MAX_ARG_DESCRIPTION_VARIANTS: Record<string, number> = { tenantId: 14, pageSize: 8, continuation: 3, days: 10 };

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
        if (d) variants.add(d);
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
