import { describe, it, expect } from "vitest";
import type { CheckEntraTenantsResponse } from "@/lib/generated/wire-types.generated";
import { entraTenantCheckNotice } from "../entraTenantCheckResult";

function answer(overrides: Partial<CheckEntraTenantsResponse> = {}): CheckEntraTenantsResponse {
  return {
    checked: 542,
    found: 542,
    notFound: 0,
    newlyNotFound: 0,
    foundAgain: 0,
    failed: 0,
    unchecked: 0,
    durationMs: 6_412,
    checkedAt: "2026-11-30T15:30:00.0000000Z",
    ...overrides,
  };
}

describe("entraTenantCheckNotice", () => {
  it("is one line when Entra knows every tenant", () => {
    expect(entraTenantCheckNotice(answer())).toBe(
      "Checked 542 tenant(s) in Microsoft Entra in 6 s: 542 found, 0 not found (0 new).",
    );
  });

  it("points to the filter when Entra does not know a tenant", () => {
    expect(entraTenantCheckNotice(answer({ found: 523, notFound: 19, newlyNotFound: 18 }))).toBe(
      "Checked 542 tenant(s) in Microsoft Entra in 6 s: 523 found, 19 not found (18 new).\n" +
        "Tenant Management shows the 19 not found under the Region filter \"Not in Entra\".",
    );
  });

  it("adds a line for every tenant that answered again, failed or was not reached", () => {
    const text = entraTenantCheckNotice(answer({ checked: 500, found: 497, foundAgain: 1, failed: 3, unchecked: 42, durationMs: 400 }));
    expect(text.split("\n")).toEqual([
      "Checked 500 tenant(s) in Microsoft Entra in under a second: 497 found, 0 not found (0 new).",
      "1 tenant(s) answered again; their mark is cleared.",
      "3 tenant(s) without answer or not written; they are unchanged.",
      "42 tenant(s) not reached in time; run the check again.",
    ]);
  });
});
