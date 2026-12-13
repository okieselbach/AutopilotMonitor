import { describe, it, expect } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { TlsInspectionPanel } from "../TlsInspectionInsights";
import { DOCS_URL } from "@/lib/config";
import type { TlsInspectionIssuerItem, TlsInspectionResponse } from "@/lib/generated/wire-types.generated";

const inspection: TlsInspectionIssuerItem = {
  issuer: "CN=Example Inspection CA, O=Example Security Ltd, C=US",
  issuerName: "Example Inspection CA",
  deviceCount: 2,
  reportCount: 3,
  firstSeen: "2026-12-01T08:00:00Z",
  lastSeen: "2026-12-06T09:30:00Z",
  devices: [
    {
      serialNumber: "SN-UPLOAD",
      manufacturer: "Example Manufacturer",
      model: "Example Model 1",
      reportCount: 2,
      firstSeen: "2026-12-05T08:00:00Z",
      lastSeen: "2026-12-06T09:30:00Z",
      operation: "agent/telemetry",
      espPhase: "account_setup",
    },
    {
      // A report from an agent that predates the ESP phase.
      serialNumber: "SN-START",
      manufacturer: "Example Manufacturer",
      model: "Example Model 2",
      reportCount: 1,
      firstSeen: "2026-12-01T08:00:00Z",
      lastSeen: "2026-12-01T08:00:00Z",
      operation: "agent/register-session",
    },
  ],
};

const otherIssuer: TlsInspectionIssuerItem = {
  ...inspection,
  issuer: "Example Gateway",
  issuerName: "Example Gateway",
  deviceCount: 1,
  reportCount: 1,
  devices: [inspection.devices[1]],
};

const response = (issuers: TlsInspectionIssuerItem[], deviceCount: number, totalRawReports: number): TlsInspectionResponse => ({
  success: true,
  issuers,
  deviceCount,
  recentDeviceCount: deviceCount,
  recentWindowDays: 7,
  totalRawReports,
  dataQualityNotice: "unverified",
});

const render = (data: TlsInspectionResponse) => renderToStaticMarkup(createElement(TlsInspectionPanel, { data }));

describe("TlsInspectionPanel", () => {
  it("names both device hosts to exclude, in the order the wildcard sentence relies on", () => {
    const html = render(response([inspection], 2, 3));
    // The two hosts a device certificate travels to, spelled out. The portal API has its own host,
    // which no device certificate reaches: it is not offered.
    const deviceHost = html.indexOf(">agent.autopilotmonitor.com</code>");
    const previousHost = html.indexOf(">autopilotmonitor-api-eu.azurewebsites.net</code>");
    expect(deviceHost).toBeGreaterThan(-1);
    expect(previousHost).toBeGreaterThan(deviceHost);
    expect(html.match(/>Copy<\/button>/g)?.length).toBe(2);
    expect(html).toContain('aria-label="Copy agent.autopilotmonitor.com"');
    expect(html).toContain('aria-label="Copy autopilotmonitor-api-eu.azurewebsites.net"');
    expect(html).toContain("Exclude these hosts from TLS inspection");
    expect(html).toContain("including device traffic before sign-in");
    expect(html).toContain("A rule for <code class=\"font-mono\">*.autopilotmonitor.com</code> covers only the first.");
    expect(html).toContain(`href="${DOCS_URL}/troubleshooting-and-support/tls-inspection-blocks-devices"`);
  });

  it("carries the anchor the notice and the bell link to", () => {
    expect(render(response([inspection], 2, 3))).toMatch(/<div id="tls-inspection" class="[^"]*scroll-mt-24/);
  });

  it("shows the issuer name with its full name, and the devices of a single issuer right away", () => {
    const html = render(response([inspection], 2, 3));
    expect(html).toContain(">Example Inspection CA</div>");
    expect(html).toContain(">CN=Example Inspection CA, O=Example Security Ltd, C=US</div>");
    expect(html).toContain("Hide devices");
    expect(html).toContain("SN-UPLOAD");
    expect(html).toContain(">Upload</td>");
    expect(html).toContain(">Account setup</td>");
    expect(html).toContain(">Agent start</td>");
    // No phase from an older agent: a dash.
    expect(html).toMatch(/>Agent start<\/td><td[^>]*>–<\/td>/);
    expect(html).not.toMatch(/Connected/);
  });

  it("folds the devices of several issuers and shows a bare name once", () => {
    const html = render(response([inspection, otherIssuer], 2, 4));
    expect(html.match(/Show devices/g)?.length).toBe(2);
    expect(html).not.toContain("Serial Number");
    expect(html.match(/Example Gateway/g)?.length).toBe(1);
  });

  it("counts reports and devices, and says the counts are lower bounds", () => {
    expect(render(response([inspection], 2, 3))).toContain(
      "3 reports from 2 devices. Reports are rate-limited, so more devices can be affected.",
    );
    expect(render(response([otherIssuer], 1, 1))).toContain("1 report from 1 device.");
  });
});
