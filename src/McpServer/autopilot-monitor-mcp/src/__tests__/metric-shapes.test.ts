/**
 * get_metrics(metric="outcomes") and get_metrics(metric="rules") shaped without loss for the question a caller
 * asks of them:
 *  - outcomes: the tenants with the most failed sessions first (then the most sessions, then the id), each with its
 *    rank by failed sessions (shared on a tie), the window once at the top with its instants, the sums of every
 *    count, and every status count that is 0 left out (the notes say a missing count is 0); tenantId,
 *    totalSessions, failed and failureRate stay on every row;
 *  - rules: the rules that fired as full rows with a shared rank, most fires first; the rules that never fired apart
 *    in silentRules without the fire count, hit rate and confidence they have at 0, most evaluations first, and their
 *    evaluation counts once when all share them. Trends only with includeTrends and only the days a rule was
 *    evaluated; topRuleByFireCount only when one rule has the most fires alone.
 *
 * Pure unit tests of the shapers plus one call each through the registered handler with a stubbed fetch.
 */
import { describe, it, expect, vi, afterEach } from 'vitest';
import { runWithCaller } from '../client.js';
import { shapeRuleStats } from '../tools/admin.js';
import { shapeOutcomes } from '../tools/sessions.js';
import type { MetricsSummaryResponse, MetricsSummaryTenantItem, RuleStatsResponse, RuleStatsRuleAggregate } from '../generated/wire-types.generated.js';
import { callTool, resultText, ROLES } from './helpers/catalog-harness.js';

const GA = { token: 'ga', isGlobalAdmin: true };
const tenant = (i: number) => `aaaaaaaa-0000-4000-8000-${String(i).padStart(12, '0')}`;

function row(i: number, counts: Partial<MetricsSummaryTenantItem>): MetricsSummaryTenantItem {
  const base = { succeeded: 0, failed: 0, inProgress: 0, pending: 0, stalled: 0, awaitingUser: 0, incomplete: 0, other: 0, ...counts };
  const total = base.succeeded + base.failed + base.inProgress + base.pending + base.stalled + base.awaitingUser + base.incomplete + base.other;
  const terminal = base.succeeded + base.failed;
  return { tenantId: tenant(i), totalSessions: total, ...base, failureRate: terminal > 0 ? Math.round((base.failed / terminal) * 1000) / 10 : 0, windowDays: 7 };
}

const OUTCOMES: MetricsSummaryResponse = {
  success: true,
  windowDays: 7,
  summary: [
    row(1, { succeeded: 10 }),
    row(2, { succeeded: 88, failed: 42, incomplete: 2 }),
    row(3, { failed: 4 }),
    row(4, { succeeded: 46, failed: 26, pending: 61, awaitingUser: 9, stalled: 1, incomplete: 23 }),
    row(5, { succeeded: 2, failed: 4, inProgress: 1, other: 1 }),
  ],
};

const REQUESTED_AT = Date.parse('2026-12-21T17:00:00.000Z');

describe('shapeOutcomes', () => {
  it('runs from the most failed sessions, then the most sessions, then the id', () => {
    const shaped = shapeOutcomes(OUTCOMES, REQUESTED_AT);
    const order = (shaped.summary as Array<{ tenantId: string }>).map((r) => r.tenantId);

    expect(order).toEqual([tenant(2), tenant(4), tenant(5), tenant(3), tenant(1)]);
    expect(shaped.tenants).toBe(5);
    expect(shaped.windowDays).toBe(7);
    expect(shaped.window).toEqual({ start: '2026-12-14T17:00:00.000Z', end: '2026-12-21T17:00:00.000Z' });
  });

  it('gives tenants with as many failed sessions the same rank', () => {
    const rows = shapeOutcomes(OUTCOMES, REQUESTED_AT).summary as Array<{ tenantId: string; rank: number }>;

    // 42, 26, 4, 4, 0 failed: the two tenants with 4 share third place, the next one is fifth.
    expect(rows.map((r) => r.rank)).toEqual([1, 2, 3, 3, 5]);
  });

  it('sums every count over the rows, with the failure rate taken from the sums', () => {
    const { totals } = shapeOutcomes(OUTCOMES, REQUESTED_AT) as { totals: Record<string, number> };

    expect(totals).toEqual({
      totalSessions: 320, failed: 76, succeeded: 146, inProgress: 1, pending: 61, stalled: 1, awaitingUser: 9,
      incomplete: 25, other: 1, failureRate: 34.2,
    });
  });

  it('leaves out the counts that are 0 and the window on each row, and keeps the rest exactly', () => {
    const rows = shapeOutcomes(OUTCOMES, REQUESTED_AT).summary as Array<Record<string, number | string>>;

    expect(rows.find((r) => r.tenantId === tenant(3))).toEqual({ rank: 3, tenantId: tenant(3), totalSessions: 4, failed: 4, failureRate: 100 });
    expect(rows.find((r) => r.tenantId === tenant(1))).toEqual({ rank: 5, tenantId: tenant(1), totalSessions: 10, succeeded: 10, failed: 0, failureRate: 0 });
    // Without loss: every wire row comes back by filling the missing counts with 0.
    const COUNTS = ['succeeded', 'failed', 'inProgress', 'pending', 'stalled', 'awaitingUser', 'incomplete', 'other'] as const;
    const back = rows.map(({ rank: _rank, ...r }): Record<string, number | string> => ({ ...Object.fromEntries(COUNTS.map((c) => [c, 0])), ...r, windowDays: 7 }));
    expect(back.sort((a, b) => String(a.tenantId).localeCompare(String(b.tenantId)))).toEqual(OUTCOMES.summary);
  });
});

function rule(id: string, fires: number, evaluations: number, trend: RuleStatsRuleAggregate['trend'] = []): RuleStatsRuleAggregate {
  return {
    ruleId: id, ruleType: 'analyze', ruleTitle: `Title of ${id}`, category: 'apps', severity: 'warning',
    fireCount: fires, evaluationCount: evaluations, sessionsEvaluated: evaluations,
    hitRate: evaluations > 0 ? Math.round((fires / evaluations) * 1000) / 10 : 0, avgConfidenceScore: fires > 0 ? 90 : 0, trend,
  };
}

const day = (date: string, fireCount: number, evaluationCount: number) => ({ date, fireCount, evaluationCount });

const RULES: RuleStatsResponse = {
  rules: [
    rule('ANALYZE-B-002', 2, 10, [day('2026-12-13', 0, 0), day('2026-12-14', 2, 6), day('2026-12-15', 0, 4)]),
    rule('ANALYZE-A-001', 2, 10),
    rule('ANALYZE-C-003', 1, 10),
    rule('ANALYZE-Z-009', 0, 10, [day('2026-12-13', 0, 0), day('2026-12-14', 0, 10)]),
    rule('ANALYZE-D-004', 0, 3),
    rule('ANALYZE-E-005', 0, 10),
  ],
  regressions: [],
  summary: {
    totalEvaluations: 53, totalFires: 5, overallHitRate: 9.4, topRuleByFireCount: 'ANALYZE-B-002', uniqueRules: 6,
    period: { start: '2026-12-13', end: '2026-12-20' },
  },
};

describe('shapeRuleStats', () => {
  it('lists the rules that fired, most fires first, apart from the silent ones, most evaluations first', () => {
    const shaped = shapeRuleStats(RULES, false);

    expect((shaped.rules as RuleStatsRuleAggregate[]).map((r) => r.ruleId)).toEqual(['ANALYZE-A-001', 'ANALYZE-B-002', 'ANALYZE-C-003']);
    expect((shaped.silentRules as Array<{ ruleId: string }>).map((r) => r.ruleId)).toEqual(['ANALYZE-E-005', 'ANALYZE-Z-009', 'ANALYZE-D-004']);
    expect(shaped.counts).toEqual({ fired: 3, silent: 3 });
    expect(shaped.regressions).toEqual([]);
  });

  it('gives rules with as many fires the same rank and names no top rule on a tie', () => {
    const shaped = shapeRuleStats(RULES, false);

    expect((shaped.rules as Array<{ rank: number }>).map((r) => r.rank)).toEqual([1, 1, 3]);
    const { topRuleByFireCount: _top, ...rest } = RULES.summary;
    expect(shaped.summary).toEqual(rest);
  });

  it('names the top rule when one rule has the most fires alone', () => {
    const leader: RuleStatsResponse = { ...RULES, rules: [rule('ANALYZE-B-002', 3, 10), ...RULES.rules.slice(1)] };

    const shaped = shapeRuleStats(leader, false);

    expect(shaped.summary).toEqual(RULES.summary);
    expect((shaped.rules as Array<{ rank: number }>).map((r) => r.rank)).toEqual([1, 2, 3]);
  });

  it('keeps a silent rule without the figures it has at 0, and a fired rule whole with its rank', () => {
    const shaped = shapeRuleStats(RULES, false);
    const { trend: _trend, ...fired } = rule('ANALYZE-C-003', 1, 10);

    expect((shaped.silentRules as unknown[])[2]).toEqual({
      ruleId: 'ANALYZE-D-004', ruleType: 'analyze', ruleTitle: 'Title of ANALYZE-D-004', category: 'apps', severity: 'warning',
      evaluationCount: 3, sessionsEvaluated: 3,
    });
    expect((shaped.rules as unknown[])[2]).toEqual({ rank: 3, ...fired });
    expect(shaped).not.toHaveProperty('silentRulesEvaluated');
  });

  it('states the evaluation counts once when every silent rule shares them', () => {
    const alike: RuleStatsResponse = { ...RULES, rules: RULES.rules.filter((r) => r.ruleId !== 'ANALYZE-D-004') };

    const shaped = shapeRuleStats(alike, false);

    expect(shaped.silentRulesEvaluated).toEqual({ evaluationCount: 10, sessionsEvaluated: 10 });
    expect(shaped.silentRules).toEqual([
      { ruleId: 'ANALYZE-E-005', ruleType: 'analyze', ruleTitle: 'Title of ANALYZE-E-005', category: 'apps', severity: 'warning' },
      { ruleId: 'ANALYZE-Z-009', ruleType: 'analyze', ruleTitle: 'Title of ANALYZE-Z-009', category: 'apps', severity: 'warning' },
    ]);
  });

  it('leaves the trend rows out with a note, and with includeTrends keeps only the days a rule was evaluated', () => {
    const without = shapeRuleStats(RULES, false);
    expect((without.rules as Array<Record<string, unknown>>).every((r) => !('trend' in r))).toBe(true);
    expect(without.trendsNote).toBe('Per-rule daily trend rows omitted. Re-call with includeTrends=true (plus a narrow from/to window) to include them.');

    const withTrends = shapeRuleStats(RULES, true);
    expect(withTrends).not.toHaveProperty('trendsNote');
    expect((withTrends.rules as RuleStatsRuleAggregate[]).find((r) => r.ruleId === 'ANALYZE-B-002')?.trend)
      .toEqual([day('2026-12-14', 2, 6), day('2026-12-15', 0, 4)]);
    expect((withTrends.silentRules as Array<{ ruleId: string; trend: unknown }>).find((r) => r.ruleId === 'ANALYZE-Z-009')?.trend)
      .toEqual([{ date: '2026-12-14', evaluationCount: 10 }]);
  });

  it('names no top rule when no rule fired', () => {
    const quiet: RuleStatsResponse = { ...RULES, rules: [rule('ANALYZE-Z-009', 0, 10)], summary: { ...RULES.summary, totalFires: 0, topRuleByFireCount: 'ANALYZE-Z-009' } };

    const shaped = shapeRuleStats(quiet, false);

    expect(shaped.summary).not.toHaveProperty('topRuleByFireCount');
    expect(shaped.rules).toEqual([]);
  });
});

describe('the registered operations', () => {
  afterEach(() => vi.unstubAllGlobals());

  function stub(body: unknown) {
    vi.stubGlobal('fetch', vi.fn(async () =>
      ({ ok: true, status: 200, headers: new Headers(), json: async () => body, text: async () => JSON.stringify(body) }) as unknown as Response));
  }

  it('get_metrics(metric="outcomes") answers shaped, with the notes on the formula and the window', async () => {
    stub(OUTCOMES);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'get_metrics', { metric: 'outcomes', days: 7 }));

    expect(result.isError).toBeFalsy();
    const body = JSON.parse(resultText(result)) as { summary: Array<{ tenantId: string }> };
    expect(body.summary[0].tenantId).toBe(tenant(2));
    const notes = result.content.map((c) => ('text' in c ? c.text : '')).join('\n');
    expect(notes).toContain('failureRate = failed / (succeeded + failed)');
    expect(notes).toContain('a status count missing from a row is 0');
  });

  it('get_metrics(metric="rules") answers shaped, with silentRules explained in the notes', async () => {
    stub(RULES);
    const result = await runWithCaller(GA, () => callTool(ROLES.globalAdmin, 'get_metrics', { metric: 'rules', days: 7 }));

    expect(result.isError).toBeFalsy();
    const body = JSON.parse(resultText(result)) as { silentRules: unknown[] };
    expect(body.silentRules).toHaveLength(3);
    const notes = result.content.map((c) => ('text' in c ? c.text : '')).join('\n');
    expect(notes).toContain('silentRules were evaluated but never fired');
    expect(notes).toContain('A rule counts on the UTC day its analysis ran');
  });
});
