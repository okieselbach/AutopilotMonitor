import { beforeEach, describe, expect, it, vi } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";

vi.mock("@/lib/appInsights", () => ({ trackEvent: vi.fn() }));

import { trackEvent } from "@/lib/appInsights";
import { ApiError } from "@/lib/apiClient";
import type { EmailUpdatesConfirmResponse, EmailUpdatesUnsubscribeResponse } from "@/lib/generated/wire-types.generated";
import ConfirmEmailUpdatesPage from "../confirm/page";
import { ConfirmCard, UnsubscribeCard, followLink, type LinkAction } from "../linkPages";
import UnsubscribeEmailUpdatesPage from "../unsubscribe/page";

const noop = () => {};
const ADDRESS = "anna@contoso.invalid";

function action<T>(overrides: Partial<LinkAction<T>>): LinkAction<T> {
  return { secret: "abc123", working: false, outcome: null, run: noop, ...overrides };
}

/** The text a reader sees: tags out, entities decoded, whitespace collapsed. */
function text(html: string): string {
  return html
    .replace(/<[^>]+>/g, " ")
    .replace(/&#x27;/g, "'")
    .replace(/&amp;/g, "&")
    .replace(/\s+/g, " ")
    .replace(/ ([.,])/g, "$1")
    .trim();
}

const confirm = (overrides: Partial<LinkAction<EmailUpdatesConfirmResponse>>) =>
  renderToStaticMarkup(createElement(ConfirmCard, action(overrides)));
const unsubscribe = (overrides: Partial<LinkAction<EmailUpdatesUnsubscribeResponse>>) =>
  renderToStaticMarkup(createElement(UnsubscribeCard, action(overrides)));

describe("the link pages in the static HTML", () => {
  it("render nothing before the fragment is read, so no state flashes before hydration", () => {
    expect(renderToStaticMarkup(createElement(ConfirmEmailUpdatesPage))).toBe("");
    expect(renderToStaticMarkup(createElement(UnsubscribeEmailUpdatesPage))).toBe("");
  });
});

describe("ConfirmCard", () => {
  it("asks for the click and says what happens without one", () => {
    const html = confirm({});
    expect(text(html)).toContain("Confirm your e-mail updates");
    expect(text(html)).toContain("Confirm to get Autopilot Monitor updates at the address that received this link.");
    expect(text(html)).toContain(
      "Didn't ask for this? Just close this page. Without confirmation nothing is sent, and the request is deleted after 48 hours.",
    );
    expect(html).toMatch(/<button type="button" class="[^"]*">Confirm subscription<\/button>/);
    expect(html).not.toContain('role="alert"');
  });

  it("holds the button while the call runs", () => {
    expect(confirm({ working: true })).toMatch(/<button type="button" disabled="" class="[^"]*">Confirm subscription<\/button>/);
  });

  it("names the topics and the address once confirmed", () => {
    const html = confirm({ outcome: { done: { email: ADDRESS, whatsNew: true, announcements: false } } });
    expect(text(html)).toContain(`You're subscribed What's new now goes to ${ADDRESS}.`);
    expect(text(html)).toContain("To change topics, open Help (?) → E-mail updates in the portal.");
    expect(html).not.toContain("<button");
  });

  it("explains a used, expired or missing link and where to get a new one", () => {
    for (const html of [confirm({ secret: null }), confirm({ outcome: { failure: "unusable" } })]) {
      expect(text(html)).toContain("This link can't be used anymore");
      expect(text(html)).toContain("Confirmation links work once and for 48 hours. If you already confirmed, you're all set.");
      expect(text(html)).toContain("Otherwise, request a new link in the portal under Help (?) → E-mail updates.");
      expect(html).not.toContain("<button");
    }
  });

  it("keeps the button after a failure that can be tried again", () => {
    const busy = confirm({ outcome: { failure: "busy" } });
    expect(text(busy)).toContain("Too many requests. Try again in a minute.");
    expect(busy).toContain(">Confirm subscription</button>");

    const failed = confirm({ outcome: { failure: "failed" } });
    expect(text(failed)).toContain("That didn't go through. Check the connection and try again.");
    expect(failed).toContain(">Confirm subscription</button>");
  });
});

describe("UnsubscribeCard", () => {
  it("asks for the click", () => {
    const html = unsubscribe({});
    expect(text(html)).toContain(
      "Unsubscribe from e-mail updates You'll stop getting Autopilot Monitor updates at the address that received this e-mail.",
    );
    expect(html).toMatch(/<button type="button" class="[^"]*">Unsubscribe<\/button>/);
  });

  it("names the address that gets no more mails", () => {
    const html = unsubscribe({ outcome: { done: { email: ADDRESS } } });
    expect(text(html)).toContain(`You're unsubscribed No more update e-mails go to ${ADDRESS}.`);
    expect(text(html)).toContain("Changed your mind? Subscribe again in the portal under Help (?) → E-mail updates.");
  });

  it("explains a link whose subscription has ended", () => {
    for (const html of [unsubscribe({ secret: null }), unsubscribe({ outcome: { failure: "unusable" } })]) {
      expect(text(html)).toContain("This link is no longer active The subscription it belonged to has already ended.");
      expect(text(html)).toContain(
        "Still getting update e-mails? Use the unsubscribe link in the latest one, or open Help (?) → E-mail updates in the portal.",
      );
      expect(html).not.toContain("<button");
    }
  });

  it("keeps the button after a failure that can be tried again", () => {
    expect(text(unsubscribe({ outcome: { failure: "busy" } }))).toContain("Too many requests. Try again in a minute.");
    expect(unsubscribe({ outcome: { failure: "failed" } })).toContain(">Unsubscribe</button>");
  });
});

describe("followLink", () => {
  beforeEach(() => vi.mocked(trackEvent).mockClear());

  it("returns the answer and records the outcome", async () => {
    await expect(followLink("unsubscribe", () => Promise.resolve({ email: ADDRESS }))).resolves.toEqual({ done: { email: ADDRESS } });
    expect(trackEvent).toHaveBeenCalledWith("email_updates_link_used", { page: "unsubscribe", outcome: "done" });
  });

  it("names the failure and records it", async () => {
    const cases: [unknown, string][] = [
      [new ApiError(404, "gone", "EmailUpdatesLinkUnusable"), "unusable"],
      [new ApiError(429, "slow down", "RateLimited"), "busy"],
      [new TypeError("Failed to fetch"), "failed"],
    ];
    for (const [err, failure] of cases) {
      await expect(followLink("confirm", () => Promise.reject(err))).resolves.toEqual({ failure });
      expect(trackEvent).toHaveBeenLastCalledWith("email_updates_link_used", { page: "confirm", outcome: failure });
    }
  });
});
