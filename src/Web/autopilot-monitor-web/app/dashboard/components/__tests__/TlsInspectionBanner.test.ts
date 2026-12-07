import { describe, it, expect } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { TlsInspectionBanner } from "../TlsInspectionBanner";
import { DOCS_URL } from "@/lib/config";

const render = (devices: number, canOpenSettings: boolean) =>
  renderToStaticMarkup(createElement(TlsInspectionBanner, { devices, windowDays: 7, canOpenSettings }));

describe("TlsInspectionBanner", () => {
  it("says how many devices reported it and what to exclude", () => {
    const html = render(3, true);
    expect(html).toContain("TLS inspection is blocking device monitoring.");
    expect(html).toContain(
      "At least 3 devices reported in the last 7 days that TLS inspection intercepted their connection to Autopilot Monitor. " +
        "Exclude the Autopilot Monitor API host from TLS inspection.",
    );
  });

  it("speaks of one device in the singular", () => {
    const html = render(1, true);
    expect(html).toContain("At least 1 device reported in the last 7 days that TLS inspection intercepted its connection");
    expect(html).not.toContain("devices reported");
  });

  it("offers the device list only to who can open the page", () => {
    expect(render(2, true)).toContain('href="/settings/tenant/autopilot#tls-inspection"');
    expect(render(2, true)).toContain("Show devices");
    expect(render(2, false)).not.toContain("/settings/tenant/autopilot");
    expect(render(2, false)).not.toContain("Show devices");
  });

  it("links the article for every viewer, names no issuer and cannot be dismissed", () => {
    for (const canOpenSettings of [true, false]) {
      const html = render(2, canOpenSettings);
      expect(html).toContain(`href="${DOCS_URL}/troubleshooting-and-support/tls-inspection-blocks-devices"`);
      expect(html).toContain("How to fix it");
      expect(html).not.toMatch(/CN=|issuer/i);
      expect(html).not.toContain("aria-label");
    }
  });
});
