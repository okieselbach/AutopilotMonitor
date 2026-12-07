import { describe, expect, it } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { OptOutScopeChip, type OptedOutTenant } from "../OptOutScopeChip";

const A: OptedOutTenant = { tenantId: "00000000-0000-4000-8000-00000000000A", domainName: "tenant-a.example" };
const B: OptedOutTenant = { tenantId: "00000000-0000-4000-8000-00000000000B", domainName: "tenant-b.example" };

const render = (optedOutTenants: OptedOutTenant[], appliedTenantId = "") =>
  renderToStaticMarkup(createElement(OptOutScopeChip, { optedOutTenants, appliedTenantId, onShowTenant: () => {} }));

describe("OptOutScopeChip", () => {
  it("renders nothing while no tenant has withdrawn", () => {
    expect(render([])).toBe("");
    expect(render([], A.tenantId)).toBe("");
  });

  it("shows a closed chip with the count in the all-tenants view", () => {
    const html = render([A]);
    expect(html).toContain("1 tenant hidden");
    expect(html).toContain('aria-expanded="false"');
    expect(html).not.toContain("Show sessions");
    expect(html).not.toContain("Support only");
    expect(render([A, B])).toContain("2 tenants hidden");
  });

  it("swaps the chip for the support-only badge once a withdrawn tenant is applied", () => {
    const html = render([A, B], `  ${B.tenantId.toLowerCase()} `);
    expect(html).toContain("Support only");
    expect(html).not.toContain("hidden</button>");
  });

  it("renders nothing for an applied tenant that has not withdrawn", () => {
    expect(render([A], "00000000-0000-4000-8000-0000000000FF")).toBe("");
  });
});
