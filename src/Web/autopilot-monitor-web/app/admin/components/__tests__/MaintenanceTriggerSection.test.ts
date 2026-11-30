import { describe, it, expect } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { MaintenanceTriggerSection } from "../MaintenanceTriggerSection";

const render = () =>
  renderToStaticMarkup(createElement(MaintenanceTriggerSection, {
    getAccessToken: async () => null,
    setError: () => {},
    setSuccessMessage: () => {},
  }));

describe("MaintenanceTriggerSection", () => {
  it("offers the Entra tenant check next to the version cache reload, both on the same card", () => {
    const html = render();
    expect(html).toContain("Refresh Latest Agent / Bootstrap Version Cache");
    expect(html).toContain("Reload Now");
    expect(html).toContain("Check Tenants in Microsoft Entra");
    expect(html).toContain("Check Now");
    // Says what the mark does and does not do, and where to find the tenants.
    expect(html).toContain("(AADSTS90002)");
    expect(html).toContain("nothing is restricted");
    expect(html).toContain("Region filter &quot;Not in Entra&quot;");
  });
});
