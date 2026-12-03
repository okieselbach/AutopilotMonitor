import { describe, expect, it, vi } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";

// The tenant list loads through the shared (cached) hook; its fetch is covered there.
vi.mock("@/hooks/useTenantList", () => ({
  useTenantList: () => [
    { tenantId: "11111111-1111-1111-1111-111111111111", domainName: "contoso.example" },
    { tenantId: "22222222-2222-2222-2222-222222222222", domainName: "" },
  ],
}));

import { HomeTenantSelect } from "../HomeTenantSelect";

const render = (servicePrincipal?: boolean) =>
  renderToStaticMarkup(
    createElement(HomeTenantSelect, {
      value: "",
      onChange: () => {},
      servicePrincipal,
      className: "flex-1 px-3 py-2 focus:ring-sky-500",
    }),
  );

describe("HomeTenantSelect", () => {
  it("asks a person's form for the tenant they sign in from", () => {
    const html = render();
    expect(html).toContain('aria-label="Home tenant of the person"');
    expect(html).toContain('<option value="" selected="">Home tenant they sign in from…</option>');
  });

  it("asks a service principal's form for the tenant it lives in", () => {
    const html = render(true);
    expect(html).toContain('aria-label="Tenant the service principal lives in"');
    expect(html).toContain(">Tenant the service principal lives in…</option>");
  });

  it("lists every tenant by domain, by id when it has none", () => {
    const html = render();
    expect(html).toContain('<option value="11111111-1111-1111-1111-111111111111">contoso.example</option>');
    expect(html).toContain(
      '<option value="22222222-2222-2222-2222-222222222222">22222222-2222-2222-2222-222222222222</option>',
    );
  });

  it("keeps the amber border of the extra question and adds the host form's size and focus ring", () => {
    const html = render();
    expect(html).toContain("border-amber-300");
    expect(html).toContain("flex-1 px-3 py-2 focus:ring-sky-500");
  });
});
