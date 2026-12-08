import { describe, it, expect } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { LiveUpdatesNotice } from "../LiveUpdatesNotice";
import { DOCS_URL } from "@/lib/config";

const noop = () => {};
const render = (retrying: boolean) =>
  renderToStaticMarkup(createElement(LiveUpdatesNotice, { retrying, onRetry: noop, onDocsClick: noop, onDismiss: noop }));

describe("LiveUpdatesNotice", () => {
  it("says what is blocked and links the article", () => {
    const html = render(false);
    expect(html).toContain("Live updates can&#x27;t reach this browser.");
    expect(html).toContain(
      "Your network blocks the connection to the live-update service, so new data appears with a delay.",
    );
    expect(html).toContain(`href="${DOCS_URL}/troubleshooting-and-support/live-updates-dont-arrive"`);
    expect(html).toContain("How to fix it");
    expect(html).toContain('role="status"');
  });

  it("offers Try again, and waits while a retry runs", () => {
    const idle = render(false);
    expect(idle).toContain(">Try again</button>");
    expect(idle).not.toContain(' disabled=""');

    const busy = render(true);
    expect(busy).toContain(">Trying again…</button>");
    expect(busy).toContain(' disabled=""');
  });

  it("hides for the tab, in the amber of the neighbouring notices", () => {
    const html = render(false);
    expect(html).toContain('aria-label="Hide for this browser tab"');
    expect(html).toContain("bg-amber-50 border border-amber-300");
    expect(html).toContain("bg-amber-600");
  });
});
