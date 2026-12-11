import { describe, it, expect } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { ApiUnreachableNotice } from "../ApiUnreachableNotice";

const noop = () => {};
const render = (retrying: boolean, host = "api.example.test") =>
  renderToStaticMarkup(createElement(ApiUnreachableNotice, { host, retrying, onRetry: noop, onDocsClick: noop }));

describe("ApiUnreachableNotice", () => {
  it("names the address to allow and what to do", () => {
    const html = render(false);
    expect(html).toContain('<span class="font-semibold">The portal can&#x27;t reach api.example.test.</span>');
    expect(html).toContain(
      "Your network may be blocking this address. Allow it in your firewall or proxy, then try again.",
    );
  });

  it("names whatever host the build calls", () => {
    expect(render(false, "localhost:3000")).toContain("The portal can&#x27;t reach localhost:3000.");
  });

  it("links the section of the endpoint list that explains the fix", () => {
    const html = render(false);
    // Spelled out: the customer docs publish exactly this page and heading anchor.
    expect(html).toContain(
      'href="https://docs.autopilotmonitor.com/reference/network-endpoints#the-portal-cant-reach-the-api"',
    );
    expect(html).toContain('target="_blank"');
    expect(html).toContain("How to fix it");
  });

  it("offers Try again, and waits while a check runs", () => {
    const idle = render(false);
    expect(idle).toContain(">Try again</button>");
    expect(idle).not.toContain(' disabled=""');

    const busy = render(true);
    expect(busy).toContain(">Trying again…</button>");
    expect(busy).toContain(' disabled=""');
  });

  it("is an alert in red that cannot be hidden", () => {
    const html = render(false);
    expect(html).toContain('role="alert"');
    expect(html).toContain("bg-red-50 border border-red-200");
    expect(html).toContain("bg-red-600");
    // Without the API nothing in the portal works: one button, and it is the retry.
    expect(html.match(/<button/g)).toHaveLength(1);
    expect(html).not.toContain("Hide");
  });
});
