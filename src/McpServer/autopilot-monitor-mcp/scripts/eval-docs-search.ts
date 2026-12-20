/**
 * Offline retrieval evaluation for search_knowledge(source="docs").
 *
 * Exists because a single anecdote is not evidence: a change that fixes one query says nothing about how many it
 * breaks. This script replays the handler's ranking over the published docs with the shipped building blocks
 * (extractDistinctiveTerms, rankKeywordHits, mergeKeywordHits, WEAK_SEMANTIC_SCORE), varies one decision per
 * strategy, and compares each strategy with the one before the keyword weight, call by call.
 *
 * It proves itself before it compares: the shipped strategy has to give the real handler's answer for every
 * call. A handler change the script does not mirror fails that check instead of skewing the numbers.
 *
 * Query classes, deliberately different in character:
 *
 *   known-item  Every chunk's own heading as the query, expecting any chunk with that heading back. Easy by
 *               construction: a REGRESSION detector for things the corpus plainly names.
 *   literal     Rare identifiers (few chunks, >=6 chars) as one-word queries, expecting the chunks that contain
 *               them. The class the keyword fallback exists for ("WOW6432Node").
 *   handwritten Questions a person would ask, with the page they should reach. Not derived from the corpus.
 *   off-topic   Questions the docs do not answer. Every keyword hit there is noise presented as an answer.
 *
 * Settings: topK 3/5/10 x minScore 0.25/0.4/0.6, over the whole corpus and inside the expected page's section;
 * literal at the default minScore; off-topic also inside every section at topK 5.
 *
 * Usage: npx tsx scripts/eval-docs-search.ts [docsDir]
 * docsDir defaults to an autopilotmonitor-docs clone next to this repository.
 */

import { fileURLToPath } from 'node:url';
import { docSections, loadDocsCorpus } from '../src/docs-corpus.js';
import { VectorSearchProvider } from '../src/vector-search-provider.js';
import {
  extractDistinctiveTerms,
  extractErrorCodeNeedles,
  KEYWORD_MIN_SHARE,
  mergeKeywordHits,
  rankKeywordHits,
  WEAK_SEMANTIC_SCORE,
} from '../src/tools/search.js';
import type { SearchDocument, SearchResult } from '../src/search-provider.js';
import { captureTools, ROLES, resultText } from '../src/__tests__/helpers/catalog-harness.js';

const DOCS_DIR =
  process.argv[2] ?? fileURLToPath(new URL('../../../../../autopilotmonitor-docs', import.meta.url));
const DEFAULT_MIN_SCORE = 0.25;
/** Semantic candidates kept per query: the largest over-fetch of a call (topK 10 in a section, x4). */
const SEMANTIC_CANDIDATES = 40;

type Klass = 'known-item' | 'literal' | 'handwritten' | 'off-topic';

interface EvalQuery {
  klass: Klass;
  query: string;
  /** Any of these ids counts as correct; empty for off-topic. */
  expected: Set<string>;
}

interface Call {
  q: EvalQuery;
  topK: number;
  minScore: number;
  section?: string;
}

// ── Query set ────────────────────────────────────────────────

const HANDWRITTEN: Array<[string, string]> = [
  ['how do I deploy the agent with Intune', 'troubleshooting/faq.md'],
  ['where is my data stored', 'troubleshooting/faq.md'],
  ['which role is allowed to delete a session', 'portal-guide/dashboard-and-sessions.md'],
  ['how do I set up Teams notifications', 'reference/settings.md'],
  ['what firewall URLs do I need to allow', 'reference/network-endpoints.md'],
  ['is Autopilot Monitor free', 'troubleshooting/faq.md'],
  ['how long is my data retained before deletion', 'trust/security-faq.md'],
  ['what is a gather rule and when does it run', 'rules/gather-rules.md'],
  ['what can helpdesk staff see in the progress portal', 'portal-guide/progress-portal.md'],
  ['can an MSP access my tenant', 'trust/security-faq.md'],
  ['Office Click-to-Run install never finished', 'rules/analyze-rules/built-in-rules.md'],
  ['proxy configuration blocking app downloads', 'rules/analyze-rules/built-in-rules.md'],
  ['what do I need before I can start using Autopilot Monitor', 'getting-started/requirements-and-access.md'],
  ['can I monitor Cloud PC provisioning with Windows 365', 'getting-started/windows-365-cloud-pcs.md'],
  ['why do cloud PCs need a separate validation setting', 'getting-started/windows-365-cloud-pcs.md'],
  ['monitoring devices enrolled with Autopilot device preparation instead of classic Autopilot', 'getting-started/autopilot-device-preparation.md'],
  ['should I deploy the agent as an MSI line-of-business app for device preparation', 'getting-started/autopilot-device-preparation.md'],
  ['what does it mean when a session times out, is that a failure', 'concepts/sessions-and-statuses.md'],
  ['how does the monitor decide that an enrollment is complete', 'concepts/sessions-and-statuses.md'],
  ['how can an MSP get access to several customer tenants', 'concepts/roles-and-permissions.md'],
  ['assign portal roles through Entra app roles', 'concepts/roles-and-permissions.md'],
  ['how is the agent binary signed and can I verify where it was built', 'concepts/agent-lifecycle-and-security.md'],
  ['what happens if a device sends too many events', 'concepts/protective-limits.md'],
  ['difference between median and average enrollment duration in the dashboard', 'concepts/averages-medians-and-percentiles.md'],
  ['what does the 90th percentile mean in the duration numbers', 'concepts/averages-medians-and-percentiles.md'],
  ["can helpdesk staff without a role follow a device's enrollment progress", 'portal-guide/progress-portal.md'],
  ['send a link that opens one device directly in the progress view', 'portal-guide/progress-portal.md'],
  ['map of enrollment durations by location', 'portal-guide/geographic-performance.md'],
  ['set a target for the enrollment success rate and duration', 'portal-guide/sla-compliance.md'],
  ['which installed apps have known CVEs', 'portal-guide/software-inventory-and-vulnerabilities.md'],
  ['where can I see who changed a setting in the portal', 'portal-guide/audit-log-and-system-health.md'],
  ['send enrollment failure alerts to a Slack channel', 'integrations/notifications.md'],
  ['generic webhook payload for failed enrollments', 'integrations/notifications.md'],
  ['get a notification on my phone when a device finishes enrolling', 'integrations/push-notifications.md'],
  ['replay a recorded enrollment with the agent for testing', 'reference/agent-command-line.md'],
  ['what is a bootstrap token and how do I revoke one', 'reference/bootstrap-script-and-tokens.md'],
  ['grant additional Graph API permissions with the provided script', 'reference/optional-graph-permissions.md'],
  ['how long is enrollment data kept and how are backups handled', 'trust/data-control-and-retention.md'],
  ['is the enrollment data protected against quantum computers', 'trust/post-quantum-cryptography.md'],
  ['no sessions show up in the portal after deploying the agent', 'troubleshooting/common-problems.md'],
  ['events stop arriving while an app is installing', 'troubleshooting/common-problems.md'],
  ['after signing in I only see the progress portal and nothing else', 'troubleshooting/progress-portal-only.md'],
  ['migrate to the new app registration, what changes for us', 'troubleshooting/app-registration-migration.md'],
  ['dashboard says enrollment monitoring is interrupted, how do I restore access', 'troubleshooting/enrollment-monitoring-interrupted.md'],
  ['notice about a missing permission for device validation', 'troubleshooting/device-validation-permission-missing.md'],
  ['hybrid joined devices start monitoring very late or not at all', 'troubleshooting/hybrid-join-late-device-registration.md'],
  ['how big can the diagnostics package get', 'troubleshooting/diagnostics-and-log-collection.md'],
  ['where does the agent write its own log file', 'troubleshooting/diagnostics-and-log-collection.md'],
  ['collect a registry value from the device during enrollment', 'rules/gather-rules.md'],
  ['how are Intune Management Extension log lines matched', 'rules/ime-log-patterns.md'],
  ['submit my own rule to the community', 'rules/contribute-a-rule.md'],
  ['alert when a provisioning package that is not on my allow-list is applied', 'rules/analyze-rules/template-rules.md'],
];

const OFF_TOPIC = [
  'kubernetes helm chart deployment of the backend', 'how do I bake sourdough bread',
  'terraform module to deploy the backend infrastructure', 'configure postgres database connection string',
  'does the agent support macOS devices managed by Jamf', 'how do I reset the BIOS password on a Dell laptop',
  'connect the portal to a ServiceNow incident queue', 'docker compose file for a local test setup',
  'which SAP transaction shows the purchase order', 'set up single sign-on with Okta for the portal',
  'migrate mailboxes from Exchange on-premises', 'grafana dashboard for prometheus metrics of the agent',
  'renew an expired SSL certificate on an IIS web server', 'configure a DHCP scope with reservations on Windows Server',
  'printer queue stuck, documents not printing over the network', 'Outlook keeps prompting for the password after a mailbox move',
  'restore a deleted SharePoint Online site collection', 'train a machine learning model with Azure Machine Learning studio',
  'PowerShell script to rename computers in Active Directory from a CSV file', 'how much does a Microsoft 365 E5 license cost per user',
  'set up a site-to-site VPN between Azure and the office firewall', 'configure WSUS to approve updates automatically',
  'backup the backend database to AWS S3 buckets', 'translate the portal user interface into Japanese',
  'export enrollment sessions to splunk', 'schedule a meeting room booking in Teams',
  'configure Android Enterprise work profile enrollment in Intune', 'iPhone enrollment with Apple Business Manager automated device enrollment',
  'Chromebook enrollment in the Google Admin console', 'deploy Office macros through group policy',
  'set up a Raspberry Pi as a kiosk display', 'promote a Windows Server 2022 machine to a domain controller',
  'in-place upgrade from Windows 10 to Windows 11 with a task sequence', 'fix blue screen DRIVER_IRQL_NOT_LESS_OR_EQUAL at startup',
  'write a KQL query for Microsoft Sentinel sign-in anomalies', 'configure SCCM task sequence for operating system deployment',
  'create a Power BI report from an Excel workbook', 'set up Azure Virtual Desktop host pools with FSLogix profiles',
  'license plate recognition camera setup for a parking garage',
];

function buildQueries(docs: SearchDocument[]): EvalQuery[] {
  const queries: EvalQuery[] = [];

  const byHeading = new Map<string, Set<string>>();
  for (const d of docs) {
    const h = d.metadata.heading as string | null;
    if (!h) continue;
    const leaf = h.split('›').pop()!.trim();
    if (leaf.length < 8) continue;
    if (!byHeading.has(leaf)) byHeading.set(leaf, new Set());
    byHeading.get(leaf)!.add(d.id);
  }
  for (const [heading, ids] of byHeading) queries.push({ klass: 'known-item', query: heading, expected: ids });

  const occurrences = new Map<string, Set<string>>();
  for (const d of docs) {
    for (const t of new Set(d.text.toLowerCase().match(/[a-z][a-z0-9_-]{5,}/g) ?? [])) {
      if (!occurrences.has(t)) occurrences.set(t, new Set());
      occurrences.get(t)!.add(d.id);
    }
  }
  for (const [token, ids] of occurrences) {
    if (ids.size > 3) continue; // not rare enough to be a literal probe
    // Every chunk literally containing it, not just the tokenized hits.
    const containing = new Set(docs.filter((d) => d.text.toLowerCase().includes(token)).map((d) => d.id));
    queries.push({ klass: 'literal', query: token, expected: containing });
  }

  for (const [query, path] of HANDWRITTEN) {
    const expected = new Set(docs.filter((d) => d.metadata.path === path).map((d) => d.id));
    if (expected.size === 0) throw new Error(`handwritten question points at a page the corpus lacks: ${path}`);
    queries.push({ klass: 'handwritten', query, expected });
  }
  for (const query of OFF_TOPIC) queries.push({ klass: 'off-topic', query, expected: new Set() });
  return queries;
}

function buildCalls(queries: EvalQuery[], docs: SearchDocument[]): Call[] {
  const sectionOf = new Map(docs.map((d) => [d.id, String(d.metadata.section)] as const));
  const calls: Call[] = [];
  for (const q of queries) {
    if (q.klass === 'literal') {
      for (const topK of [3, 5, 10]) calls.push({ q, topK, minScore: DEFAULT_MIN_SCORE });
      continue;
    }
    for (const topK of [3, 5, 10]) for (const minScore of [DEFAULT_MIN_SCORE, 0.4, 0.6]) {
      calls.push({ q, topK, minScore });
      if (q.klass !== 'off-topic') calls.push({ q, topK, minScore, section: sectionOf.get([...q.expected][0]) });
    }
    if (q.klass === 'off-topic') for (const section of docSections(docs)) calls.push({ q, topK: 5, minScore: DEFAULT_MIN_SCORE, section });
  }
  return calls;
}

// ── The handler's ranking, one decision varied per strategy ──

interface Candidates {
  semantic: SearchResult[]; // best SEMANTIC_CANDIDATES, sorted desc, no minScore
  needleHits: SearchResult[];
  terms: string[];
  literal: SearchResult[]; // the ANY-term scan, as the handler gets it
}

interface Strategy {
  name: string;
  /** The share a keyword hit needs, for a search of the whole corpus (no section) or inside one section. */
  minShare: (section: string | undefined) => number;
  /** Below this top score the semantic head counts as weak; null: never. */
  weak: number | null;
  /** Re-orders the counted keyword hits; the shipped order is rankKeywordHits' own. */
  reorder?: (hits: SearchResult[], terms: string[], literal: SearchResult[], corpusSize: number) => SearchResult[];
  /** Holds keyword hits to minScore too, their score being the share of terms. */
  keywordMinScore?: boolean;
}

interface Hit {
  id: string;
  keyword: boolean;
}

function answer(c: Candidates, call: Call, s: Strategy, corpusSize: number): Hit[] {
  const { topK, minScore, section } = call;
  const fetchK = section ? topK * 4 : topK;
  let results = c.semantic.filter((r) => r.score >= minScore).slice(0, fetchK);
  if (c.needleHits.length > 0) {
    const byId = new Map(results.map((r) => [r.id, r] as const));
    for (const hit of c.needleHits) {
      const existing = byId.get(hit.id);
      if (!existing || hit.score > existing.score) byId.set(hit.id, hit);
    }
    results = [...byId.values()].sort((a, b) => b.score - a.score);
  }
  if (section) results = results.filter((r) => r.metadata.section === section);
  results = results.slice(0, topK);

  const added = new Set<string>();
  const weak = s.weak !== null && (results[0]?.score ?? 0) < s.weak;
  if ((results.length < topK || weak) && c.terms.length > 0) {
    const seen = new Set(results.map((r) => r.id));
    const counted = rankKeywordHits(c.literal, c.terms, corpusSize, s.minShare(section));
    const fresh = (s.reorder ? s.reorder(counted, c.terms, c.literal, corpusSize) : counted)
      .filter((hit) => !seen.has(hit.id) && (!section || hit.metadata.section === section))
      .filter((hit) => !s.keywordMinScore || hit.score >= minScore);
    const merged = mergeKeywordHits(results, fresh, topK, weak);
    results = merged.results;
    for (const id of merged.added) added.add(id);
  }
  return results.map((r) => ({ id: r.id, keyword: added.has(r.id) }));
}

/** Orders keyword hits by the weight they hold (the term weights of rankKeywordHits), heaviest first. */
function byWeight(hits: SearchResult[], terms: string[], literal: SearchResult[], corpusSize: number): SearchResult[] {
  const n = Math.max(corpusSize, literal.length);
  const weights = terms.map((t) => Math.log((n + 1) / (literal.filter((h) => h.text.toLowerCase().includes(t)).length + 1)) + 1);
  const held = (hit: SearchResult) => terms.reduce((sum, t, i) => sum + (hit.text.toLowerCase().includes(t) ? weights[i] : 0), 0);
  return [...hits].sort((a, b) => held(b) - held(a));
}

const TWO_WORDS = () => 0;
const SHIPPED_SHARE = (section: string | undefined) => (section ? 0 : KEYWORD_MIN_SHARE);
const BEFORE: Strategy = { name: 'two words (before)', minShare: TWO_WORDS, weak: WEAK_SEMANTIC_SCORE };
const SHIPPED: Strategy = { name: 'shipped', minShare: SHIPPED_SHARE, weak: WEAK_SEMANTIC_SCORE };
const STRATEGIES: Strategy[] = [
  SHIPPED,
  { name: 'share in sections too', minShare: () => KEYWORD_MIN_SHARE, weak: WEAK_SEMANTIC_SCORE },
  { name: 'share 0.4', minShare: (section) => (section ? 0 : 0.4), weak: WEAK_SEMANTIC_SCORE },
  { name: 'share 0.6', minShare: (section) => (section ? 0 : 0.6), weak: WEAK_SEMANTIC_SCORE },
  { name: 'shipped, ordered by weight', minShare: SHIPPED_SHARE, weak: WEAK_SEMANTIC_SCORE, reorder: byWeight },
  { name: 'shipped, minScore on keyword hits', minShare: SHIPPED_SHARE, weak: WEAK_SEMANTIC_SCORE, keywordMinScore: true },
  { name: 'shipped, weak<0.30', minShare: SHIPPED_SHARE, weak: 0.30 },
  { name: 'shipped, weak<0.40', minShare: SHIPPED_SHARE, weak: 0.40 },
  { name: 'shipped, no weak head', minShare: SHIPPED_SHARE, weak: null },
];

// ── Scoring ──────────────────────────────────────────────────

interface Delta {
  calls: number;
  changed: number;
  pagesLost: number;
  pagesFound: number;
  chunksLost: number;
  chunksGained: number;
  firstDown: number;
  firstUp: number;
  noiseBefore: number; // keyword hits off the expected page
  noiseAfter: number;
  noisyBefore: number; // answers holding such a hit
  noisyAfter: number;
}

function compare(before: Hit[], after: Hit[], expected: Set<string>, d: Delta): void {
  d.calls++;
  if (before.map((h) => `${h.id}:${h.keyword}`).join() !== after.map((h) => `${h.id}:${h.keyword}`).join()) d.changed++;
  const noiseBefore = before.filter((h) => h.keyword && !expected.has(h.id)).length;
  const noiseAfter = after.filter((h) => h.keyword && !expected.has(h.id)).length;
  d.noiseBefore += noiseBefore;
  d.noiseAfter += noiseAfter;
  if (noiseBefore > 0) d.noisyBefore++;
  if (noiseAfter > 0) d.noisyAfter++;
  if (expected.size === 0) return;
  const rb = new Set(before.filter((h) => expected.has(h.id)).map((h) => h.id));
  const ra = new Set(after.filter((h) => expected.has(h.id)).map((h) => h.id));
  if (rb.size > 0 && ra.size === 0) d.pagesLost++;
  if (ra.size > 0 && rb.size === 0) d.pagesFound++;
  d.chunksLost += [...rb].filter((id) => !ra.has(id)).length;
  d.chunksGained += [...ra].filter((id) => !rb.has(id)).length;
  if (rb.size > 0 && ra.size > 0) {
    const pb = before.findIndex((h) => expected.has(h.id));
    const pa = after.findIndex((h) => expected.has(h.id));
    if (pa > pb) d.firstDown++;
    if (pa < pb) d.firstUp++;
  }
}

const emptyDelta = (): Delta => ({
  calls: 0, changed: 0, pagesLost: 0, pagesFound: 0, chunksLost: 0, chunksGained: 0, firstDown: 0, firstUp: 0,
  noiseBefore: 0, noiseAfter: 0, noisyBefore: 0, noisyAfter: 0,
});

function line(label: string, d: Delta, offTopic: boolean): string {
  const head = `  ${label.padEnd(30)} ${String(d.changed).padStart(5)}/${String(d.calls).padEnd(6)}`;
  if (offTopic) return `${head} answers with keyword hits ${d.noisyBefore} -> ${d.noisyAfter}, keyword hits ${d.noiseBefore} -> ${d.noiseAfter}`;
  return `${head} pages -${d.pagesLost}/+${d.pagesFound}  chunks -${d.chunksLost}/+${d.chunksGained}  ` +
    `first hit down ${d.firstDown}/up ${d.firstUp}  keyword hits off the page ${d.noiseBefore} -> ${d.noiseAfter}`;
}

async function main() {
  const docs = await loadDocsCorpus(DOCS_DIR);
  const index = new VectorSearchProvider();
  await index.index(docs);
  console.error(`corpus: ${docs.length} chunks, ${index.vectorCount} vectors`);

  const queries = buildQueries(docs);
  const calls = buildCalls(queries, docs);
  const counts = queries.reduce<Record<string, number>>((a, q) => ({ ...a, [q.klass]: (a[q.klass] ?? 0) + 1 }), {});
  console.error(`queries: ${queries.length} (${Object.entries(counts).map(([k, v]) => `${k}=${v}`).join(', ')}), calls: ${calls.length}`);

  // One inference pass; strategies are pure functions over these candidates.
  const candidates = new Map<string, Candidates>();
  for (const q of queries) {
    if (candidates.has(q.query)) continue;
    const terms = extractDistinctiveTerms(q.query);
    const needles = extractErrorCodeNeedles(q.query);
    candidates.set(q.query, {
      semantic: await index.search(q.query, { topK: SEMANTIC_CANDIDATES, minScore: -1 }),
      needleHits: needles.length > 0 ? index.lexicalMatch(needles) : [],
      terms,
      literal: terms.length > 0 ? index.lexicalMatch(terms) : [],
    });
  }

  // Self-check: the shipped strategy is the handler.
  const handler = captureTools({ ...ROLES.globalAdmin, docs: { vector: index, sections: docSections(docs) } }).search_knowledge.handler;
  let mismatches = 0;
  for (const call of calls) {
    const args = { source: 'docs', query: call.q.query, topK: call.topK, minScore: call.minScore, ...(call.section ? { section: call.section } : {}) };
    const body = JSON.parse(resultText(await handler(args))) as { results: Array<{ id: string; matchType?: string }> };
    const real = body.results.map((r) => `${r.id}:${r.matchType === 'keyword'}`).join();
    const mine = answer(candidates.get(call.q.query)!, call, SHIPPED, index.size).map((h) => `${h.id}:${h.keyword}`).join();
    if (real !== mine && ++mismatches <= 3) console.error(`  MISMATCH ${JSON.stringify(args)}\n    handler ${real}\n    script  ${mine}`);
  }
  if (mismatches > 0) throw new Error(`the shipped strategy differs from the handler in ${mismatches} of ${calls.length} calls: mirror the handler change here first`);
  console.error(`self-check: the shipped strategy gives the handler's answer in all ${calls.length} calls\n`);

  const base = calls.map((call) => answer(candidates.get(call.q.query)!, call, BEFORE, index.size));
  console.log(`Each strategy against "${BEFORE.name}": changed/calls, then per labelled call the expected page lost/found, its chunks`);
  console.log('lost/gained, the first relevant hit moving, and keyword hits off the expected page.');
  for (const s of STRATEGIES) {
    console.log(`\n${s.name}`);
    const groups = new Map<string, Delta>();
    const byMinScore = new Map<string, Delta>();
    calls.forEach((call, i) => {
      const after = answer(candidates.get(call.q.query)!, call, s, index.size);
      const group = `${call.q.klass}, ${call.section ? 'section' : 'whole corpus'}`;
      if (!groups.has(group)) groups.set(group, emptyDelta());
      compare(base[i], after, call.q.expected, groups.get(group)!);
      if (call.q.klass !== 'off-topic' && !call.section) {
        const key = `labelled, whole, minScore ${call.minScore}`;
        if (!byMinScore.has(key)) byMinScore.set(key, emptyDelta());
        compare(base[i], after, call.q.expected, byMinScore.get(key)!);
      }
    });
    for (const [group, d] of [...groups].sort()) console.log(line(group, d, group.startsWith('off-topic')));
    for (const [key, d] of [...byMinScore].sort()) console.log(line(key, d, false));
  }
}

await main();
