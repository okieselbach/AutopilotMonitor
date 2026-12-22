/**
 * Display names of the Intune scripts a session ran. The events carry only the policy id; the backend resolves it
 * through the tenant's optional Graph permission and keeps the name for a week. Without the permission, or when the
 * lookup fails or takes too long, a script keeps its id: a name is an extra, never a reason for a read to fail.
 */
import { apiFetch, jsonBody } from './client.js';
import type { EnrollmentEvent, GetScriptDisplayNamesResponse, ScriptDisplayNamesRequest } from './generated/wire-types.generated.js';

const SCRIPT_EVENT_TYPES = new Set(['script_started', 'script_completed', 'script_failed']);
/** The backend's cap on refs per request (MaxRefsPerRequest). */
const MAX_REFS = 200;
/** Above the backend's own budget of 5 s for a lookup that has to ask Graph. */
const LOOKUP_TIMEOUT_MS = 7_000;

const isScriptEvent = (event: Partial<EnrollmentEvent>): boolean => SCRIPT_EVENT_TYPES.has(String(event.eventType ?? ''));

/**
 * For a read of script events whose projection leaves out what names a script: a row without a name must not look like a
 * script without one.
 */
export function scriptNameNote(events: ReadonlyArray<Partial<EnrollmentEvent>>, tenantId: string | undefined): { scriptNameNote?: string } {
  const nameable = (event: Partial<EnrollmentEvent>) => {
    const data = (event.data ?? {}) as Record<string, unknown>;
    return scriptRefOf(event) !== undefined && (data.scriptType ?? data.script_type) !== undefined;
  };
  const missing = [
    ...(events.some((e) => isScriptEvent(e) && !nameable(e)) ? ['data.policyId and data.scriptType in fields'] : []),
    ...(tenantId || !events.some(isScriptEvent) ? [] : ['tenantId']),
  ];
  return missing.length > 0 ? { scriptNameNote: `scriptName needs ${missing.join(' and ')}.` } : {};
}

/** "Platform:{id}" or "Remediation:{id}", the key the backend answers with; undefined for any other event. */
export function scriptRefOf(event: Partial<EnrollmentEvent>): string | undefined {
  if (!isScriptEvent(event)) return undefined;
  const data = (event.data ?? {}) as Record<string, unknown>;
  const id = data.policyId ?? data.policy_id;
  if (typeof id !== 'string' || id === '') return undefined;
  const kind = String(data.scriptType ?? data.script_type ?? 'platform').toLowerCase() === 'remediation' ? 'Remediation' : 'Platform';
  return `${kind}:${id}`;
}

/** The names of the scripts these events name, by ref; empty when none is known. */
export async function scriptNamesOf(events: ReadonlyArray<Partial<EnrollmentEvent>>, tenantId: string | undefined): Promise<Map<string, string>> {
  const refs = [...new Set(events.map(scriptRefOf).filter((ref) => ref !== undefined))];
  if (refs.length === 0 || !tenantId) return new Map();
  const requests = Array.from({ length: Math.ceil(refs.length / MAX_REFS) }, (_, i) => refs.slice(i * MAX_REFS, (i + 1) * MAX_REFS));
  return new Map((await Promise.all(requests.map((part) => lookupNames(part, tenantId)))).flat());
}

async function lookupNames(refs: string[], tenantId: string): Promise<Array<[string, string]>> {
  try {
    const data = await apiFetch<GetScriptDisplayNamesResponse>(`/api/tenants/${encodeURIComponent(tenantId)}/scripts/display-names`, {
      method: 'POST',
      body: jsonBody<ScriptDisplayNamesRequest>({ refs }),
      signal: AbortSignal.timeout(LOOKUP_TIMEOUT_MS),
    });
    return Object.entries(data.refs ?? {}).filter((entry): entry is [string, string] => typeof entry[1] === 'string' && entry[1] !== '');
  } catch {
    return [];
  }
}

/** `{ scriptName }` for a script event whose name is known, ready to spread into the row. */
export function scriptNameField(event: Partial<EnrollmentEvent>, names: ReadonlyMap<string, string>): { scriptName?: string } {
  const ref = scriptRefOf(event);
  const scriptName = ref === undefined ? undefined : names.get(ref);
  return scriptName === undefined ? {} : { scriptName };
}
