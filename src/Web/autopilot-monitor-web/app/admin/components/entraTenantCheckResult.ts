/**
 * What the Maintenance section shows for the answer of a tenant check against Microsoft Entra (D-453), kept out
 * of the component so it is unit tested.
 */
import type { CheckEntraTenantsResponse } from "@/lib/generated/wire-types.generated";

function duration(ms: number): string {
  return ms < 1000 ? "under a second" : `${Math.round(ms / 1000)} s`;
}

/** The notice for a check, one statement per line; lines for nothing that happened are left out. */
export function entraTenantCheckNotice(result: CheckEntraTenantsResponse): string {
  const lines = [
    `Checked ${result.checked} tenant(s) in Microsoft Entra in ${duration(result.durationMs)}: ` +
      `${result.found} found, ${result.notFound} not found (${result.newlyNotFound} new).`,
  ];
  if (result.foundAgain > 0) lines.push(`${result.foundAgain} tenant(s) answered again; their mark is cleared.`);
  if (result.failed > 0) lines.push(`${result.failed} tenant(s) without answer or not written; they are unchanged.`);
  if (result.unchecked > 0) lines.push(`${result.unchecked} tenant(s) not reached in time; run the check again.`);
  if (result.notFound > 0)
    lines.push(`Tenant Management shows the ${result.notFound} not found under the Region filter "Not in Entra".`);
  return lines.join("\n");
}
