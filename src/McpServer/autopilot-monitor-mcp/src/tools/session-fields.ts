/**
 * The fields= projection of the session lists: the keys a row can keep, the lean default every
 * find_sessions search and the fleet list answer without fields=, and the marker a lean page
 * carries, so a left-out column is announced, never silent.
 */
import { nextLinkParam } from '../client.js';
import { InvalidArgumentsError } from './shared.js';

/**
 * Characters one session row takes, measured 2026-12-20 on production pages and rounded up past the
 * largest page average seen: full rows 1,766-1,823 (SessionsIndex rows of format="raw" 1,788), lean
 * by="event" rows 509, lean by="cve" rows 706, full by="cve" rows 1,804 (the full row plus this CVE).
 * A request without fields= has its pageSize lowered by these before the call (capPageSize), so its
 * page fits the response cap on the first try.
 */
export const SESSION_ROW_CHARS = { full: 1_900, lean: 600, leanCve: 800, fullCve: 2_100 } as const;

/**
 * The row estimate of the projection a request path carries: the full rows without fields=, the
 * lean default by its key list, none for a projection the caller named (its rows are as small as the
 * caller made them).
 */
export function rowCharsOf(path: string, full: number, lean?: { keys: readonly string[]; chars: number }): number | undefined {
  const fields = nextLinkParam(path, 'fields');
  if (!fields) return full;
  // A few columns a search bounded ride along with the lean rows (leanFieldsFor) without outgrowing their estimate.
  const keys = fields.split(',').filter((key) => lean?.keys.includes(key) || !BOUNDED_COLUMNS.has(key));
  return lean !== undefined && keys.join(',') === lean.keys.join(',') ? lean.chars : undefined;
}

/**
 * Keys a session row can be projected to, in the order of the backend's SessionFieldProjection,
 * shared by by="filters", by="event" and by="cve" (a test compares the two lists).
 */
export const SESSION_FIELD_KEYS = [
  'sessionId', 'tenantId', 'status', 'serialNumber', 'manufacturer', 'model', 'deviceName', 'osBuild', 'osName',
  'startedAt', 'completedAt', 'durationSeconds', 'currentPhase', 'failureReason', 'eventCount', 'enrollmentType',
  'isPreProvisioned', 'isUserDriven', 'isHybridJoin', 'isSelfDeployingProfile', 'isCloudPc', 'agentVersion',
  'imeAgentVersion', 'geoCountry', 'geoAsn', 'geoAsOrg', 'rebootCount', 'avgApiLatencyMs', 'apiRequestCount',
  'connectionType', 'deviceEndpoint', 'endpointFallbackReason', 'autopilotGroupTag', 'autopilotPurchaseOrderId',
  'autopilotDisplayName', 'autopilotDeviceId', 'autopilotUserAssigned',
] as const;

/** The by="cve" row key that carries this CVE on that session (the backend's SearchSessionsByCveFunction.CveKey). */
export const CVE_ROW_KEY = 'cve';

/** fields="all": the full rows, no projection. */
export const ALL_FIELDS = 'all';

/**
 * Lean default of every session list (by="event" and by="cve" since 2026-12-20, by="filters" and the fleet
 * list since 2026-12-22): who, what, when, why it failed, which agent and where; about a quarter of the
 * ~1.8 KB a full session row takes.
 */
export const LEAN_SESSION_FIELDS: readonly string[] = [
  'sessionId', 'tenantId', 'status', 'failureReason', 'deviceName', 'serialNumber', 'manufacturer', 'model',
  'startedAt', 'completedAt', 'durationSeconds', 'enrollmentType', 'agentVersion', 'geoCountry',
];

/** The by="filters" arguments that bound a column by a range or a prefix, and the column they bound. */
const BOUNDED_BY: Readonly<Record<string, string>> = {
  osBuild: 'osBuild', imeAgentVersionPrefix: 'imeAgentVersion', rebootCountMin: 'rebootCount', rebootCountMax: 'rebootCount',
};
const BOUNDED_COLUMNS: ReadonlySet<string> = new Set(Object.values(BOUNDED_BY));

/**
 * The lean keys of one by="filters" search. An exact filter names its value, so the row need not repeat it; a
 * search for "5 reboots or more" still has to say how many it was, so a bounded column joins the lean ones.
 */
export function leanFieldsFor(filters: Readonly<Record<string, unknown>>): readonly string[] {
  const bounded = Object.entries(BOUNDED_BY).filter(([arg]) => filters[arg] !== undefined).map(([, column]) => column);
  return [...LEAN_SESSION_FIELDS, ...new Set(bounded)];
}

/** by="cve" keeps this CVE on each device in its lean rows. */
export const LEAN_CVE_FIELDS: readonly string[] = [...LEAN_SESSION_FIELDS, CVE_ROW_KEY];
export const LEAN_CVE_NOTE = ' These rows carry cve (this CVE on that device); a fields= of your own keeps it only when it names cve.';

/**
 * Keys of the backend's lean location row (by="location" without fields; a test compares them
 * with the wire type). Its keys beyond SESSION_FIELD_KEYS are what fields= takes there on top.
 */
export const LEAN_LOCATION_ROW_KEYS: readonly string[] = [
  'sessionId', 'tenantId', 'serialNumber', 'deviceName', 'manufacturer', 'model', 'startedAt', 'completedAt', 'status',
  'failureReason', 'durationSeconds', 'enrollmentType', 'geoCountry', 'geoCity', 'isCloudPc', 'totalAppCount',
  'hasDoTelemetry', 'doPercentPeerCaching',
];
export const LOCATION_ROW_KEYS = LEAN_LOCATION_ROW_KEYS.filter((key) => !(SESSION_FIELD_KEYS as readonly string[]).includes(key));

const ANNOTATED: Record<string, string> = {
  geoAsOrg: 'geoAsOrg (network operator)',
  apiRequestCount: 'apiRequestCount (weight avgApiLatencyMs by it)',
};

/** The one description every find_sessions operation declares for fields (the wire shows it once). */
export const SESSION_FIELDS_DESCRIPTION =
  `Comma-separated projection keys: ${SESSION_FIELD_KEYS.map((key) => ANNOTATED[key] ?? key).join(', ')}. ` +
  'A key newer than the recording agent is null. by=cve adds cve (software, CVSS, KEV, EPSS, priority, risk of the CVE ' +
  `on that device), by=location ${LOCATION_ROW_KEYS.join(', ')}. "all" = full rows. Default: lean rows that name ` +
  'what they omit. format=raw: PascalCase column names.';

/**
 * fields= checked against the keys an operation can project: every key known (case-insensitive,
 * returned in canonical spelling and order), or "all" alone. An unknown key is refused instead of
 * missing silently from every row.
 */
export function parseSessionFields(
  raw: string | undefined,
  routeKeys: readonly string[] = [],
): readonly string[] | typeof ALL_FIELDS | undefined {
  if (raw === undefined) return undefined;
  const items = raw.split(',').map((item) => item.trim()).filter((item) => item.length > 0);
  if (items.length === 1 && items[0].toLowerCase() === ALL_FIELDS) return ALL_FIELDS;
  const known: readonly string[] = [...SESSION_FIELD_KEYS, ...routeKeys];
  const wanted = new Set(items.map((item) => item.toLowerCase()));
  const unknown = items.filter((item) => !known.some((key) => key.toLowerCase() === item.toLowerCase()));
  if (items.length === 0 || unknown.length > 0) {
    throw new InvalidArgumentsError(
      `fields: ${items.length === 0 ? 'no key given' : `unknown key ${unknown.map((key) => `"${key}"`).join(', ')}`}. ` +
      `Keys: ${known.join(', ')}; or "all" for the full rows.`);
  }
  return known.filter((key) => wanted.has(key.toLowerCase()));
}

/** The keys a page keeps: what the call asked for, else the lean default on a first page. */
export function projectionFor(
  requested: ReturnType<typeof parseSessionFields>,
  continuation: string | undefined,
  leanDefault: readonly string[],
): { fields: string | undefined; leanDefaultApplied: boolean } {
  if (requested === ALL_FIELDS) return { fields: undefined, leanDefaultApplied: false };
  if (requested !== undefined) return { fields: requested.join(','), leanDefaultApplied: false };
  return continuation ? { fields: undefined, leanDefaultApplied: false } : { fields: leanDefault.join(','), leanDefaultApplied: true };
}

/**
 * The path with its projection replaced: fields= and the location route's full-row switch as given,
 * dropped when absent. A follow-up that names its own fields replaces what its nextLink carries.
 */
export function withProjection(path: string, projection: { fields?: string; full?: string }): string {
  const q = path.indexOf('?');
  const params = new URLSearchParams(q === -1 ? '' : path.slice(q + 1));
  params.delete('fields');
  params.delete('full');
  for (const [key, value] of Object.entries(projection)) if (value !== undefined) params.set(key, value);
  const rest = params.toString();
  const base = q === -1 ? path : path.slice(0, q);
  return rest ? `${base}?${rest}` : base;
}

/** fields="all" on a follow-up page: the full rows, without the projection the nextLink carries. */
export function withoutProjection(path: string): string {
  return withProjection(path, {});
}

/**
 * by="location" projects in the tool (the route answers lean rows, or every column with full=1).
 * fields rides in the nextLink; a key beyond the lean row asks for the full rows.
 */
export function locationProjection(requested: ReturnType<typeof parseSessionFields>): { fields?: string; full?: string } {
  if (requested === undefined) return {};
  if (requested === ALL_FIELDS) return { fields: ALL_FIELDS, full: '1' };
  return { fields: requested.join(','), full: requested.every((key) => LEAN_LOCATION_ROW_KEYS.includes(key)) ? undefined : '1' };
}

export const LOCATION_NOTE = ' fields="all" also brings the Delivery Optimization byte counters.';

/** The way back to a left-out column where the operation itself takes fields=. */
const REREAD_WITH_FIELDS =
  'Re-run with fields= naming the keys you need (e.g. "sessionId,deviceName,status,connectionType,osBuild"), or ' +
  'fields="all" for the full rows, which also carry columns no key names (osEdition, failureSource, lastEventAt, …) and ' +
  'leave out a column without a value; a nextLink keeps the projection.';

/** The way back from get_metrics(metric="fleet"), which takes no fields=. */
export const FLEET_WAY_BACK = 'find_sessions(by="filters") lists the same sessions with the columns its fields= names.';

/**
 * In-band marker merged into a lean first page: which session keys the rows leave out and the call
 * that brings them back. Later pages keep the projection through their nextLink without repeating it.
 */
export function leanRowsOmission(
  shown: readonly string[], routeNote = '', wayBack = REREAD_WITH_FIELDS,
): { omittedFields: string[]; omittedNote: string } {
  const omittedFields = SESSION_FIELD_KEYS.filter((key) => !shown.includes(key));
  return {
    omittedFields,
    omittedNote:
      `Lean rows: the ${omittedFields.length} keys in omittedFields are left out. ${wayBack}${routeNote} ` +
      'One session in full: get_session(view="record").',
  };
}

/** A full session row without its empty columns: eight of its 57 hold an empty string, which says as much as no key. */
export function withoutEmptyColumns(row: object): Record<string, unknown> {
  return Object.fromEntries(Object.entries(row).filter(([, value]) => value !== ''));
}

/** A session page as answered: full rows (a request without a projection) lose their empty columns. */
export function trimFullRows<T extends object>(page: T, path: string): T {
  const { sessions } = page as { sessions?: unknown };
  if (nextLinkParam(path, 'fields') || !Array.isArray(sessions)) return page;
  return { ...page, sessions: sessions.map((row: object) => withoutEmptyColumns(row)) };
}

/** A row kept to `keys` in their order; a key the row lacks is null, as in the backend projection. */
export function projectRow(row: Record<string, unknown>, keys: readonly string[]): Record<string, unknown> {
  return Object.fromEntries(keys.map((key) => [key, row[key] ?? null]));
}
