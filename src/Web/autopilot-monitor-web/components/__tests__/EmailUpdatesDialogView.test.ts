import { describe, expect, it } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { EmailUpdatesDialogView, type EmailUpdatesDialogViewProps } from "../EmailUpdatesDialogView";
import type { EmailUpdatesStatusResponse } from "@/lib/generated/wire-types.generated";

const noop = () => {};
const ADDRESS = "anna@contoso.invalid";
const LIMIT =
  "You've asked for three confirmation e-mails in the last 24 hours. You can ask for another in about 3 hours; the last link we sent still works.";

const NONE: EmailUpdatesStatusResponse = { status: "none", whatsNew: false, announcements: false };
const PENDING: EmailUpdatesStatusResponse = { status: "pending", email: ADDRESS, whatsNew: true, announcements: true };
const CONFIRMED: EmailUpdatesStatusResponse = {
  status: "confirmed",
  email: ADDRESS,
  whatsNew: true,
  announcements: false,
  confirmedUtc: "2026-12-07T12:00:00Z",
};

function render(overrides: Partial<EmailUpdatesDialogViewProps>): string {
  const props: EmailUpdatesDialogViewProps = {
    status: NONE,
    loadError: null,
    form: { email: ADDRESS, whatsNew: true, announcements: true },
    readOnly: false,
    busy: null,
    error: null,
    unsubscribedFrom: null,
    resent: false,
    onFormChange: noop,
    onAction: noop,
    onClose: noop,
    ...overrides,
  };
  return renderToStaticMarkup(createElement(EmailUpdatesDialogView, props));
}

/** The text a reader sees: tags out, entities decoded, whitespace collapsed. */
function text(html: string): string {
  return html
    .replace(/<[^>]+>/g, " ")
    .replace(/&#x27;/g, "'")
    .replace(/&quot;/g, '"')
    .replace(/&amp;/g, "&")
    .replace(/\s+/g, " ")
    .replace(/ ([.,;])/g, "$1")
    .trim();
}

/** Every button as its label and opening tag. */
function buttons(html: string): { label: string; tag: string }[] {
  return [...html.matchAll(/(<button\b[^>]*>)([\s\S]*?)<\/button>/g)].map(([, tag, inner]) => ({ label: text(inner), tag }));
}

function button(html: string, label: string): string {
  const found = buttons(html).find(b => b.label === label);
  if (!found) throw new Error(`no button "${label}" in ${buttons(html).map(b => b.label).join(", ")}`);
  return found.tag;
}

const isDisabled = (tag: string) => /\sdisabled=""/.test(tag);

describe("EmailUpdatesDialogView", () => {
  it("shows a spinner while the first read runs", () => {
    const html = render({ status: null });
    expect(html).toContain('role="status" aria-label="Loading"');
    expect(buttons(html)).toEqual([]);
  });

  it("shows a failed read with Close only, also under view as", () => {
    const html = render({ status: null, loadError: "Your e-mail updates could not be loaded.", readOnly: true });
    expect(text(html)).toContain("Your e-mail updates could not be loaded.");
    expect(buttons(html).map(b => b.label)).toEqual(["Close"]);
    expect(text(html)).not.toContain("View as is read-only.");
  });

  it("offers both topics and the address to a person without a subscription", () => {
    const html = render({});
    expect(text(html)).toContain("Get What's new and Service announcements by e-mail.");
    expect(html.match(/<input type="checkbox"[^>]*checked=""/g)).toHaveLength(2);
    expect(html).toContain(`value="${ADDRESS}"`);
    expect(text(html)).toContain("We send a confirmation link to this address first.");
    expect(html).toMatch(/href="[^"]*\/privacy\/?"/);
    expect(buttons(html).map(b => b.label)).toEqual(["Cancel", "Subscribe"]);
    expect(isDisabled(button(html, "Subscribe"))).toBe(false);
  });

  it("keeps Subscribe off and says why", () => {
    const noAddress = button(render({ form: { email: "", whatsNew: true, announcements: true } }), "Subscribe");
    expect(isDisabled(noAddress)).toBe(true);
    expect(noAddress).toContain('title="Enter a valid e-mail address."');

    const noTopic = button(render({ form: { email: ADDRESS, whatsNew: false, announcements: false } }), "Subscribe");
    expect(isDisabled(noTopic)).toBe(true);
    expect(noTopic).toContain('title="Choose at least one topic."');
  });

  it("spins on the button that runs and holds every other control", () => {
    const html = render({ busy: "subscribe" });
    expect(button(html, "Subscribe")).toBeDefined();
    expect(html).toMatch(/<button[^>]*>\s*<div class="animate-spin[^"]*"[^>]*><\/div>Subscribe<\/button>/);
    expect(isDisabled(button(html, "Cancel"))).toBe(true);
    expect(html.match(/<input[^>]*disabled=""/g)).toHaveLength(3);
  });

  it("names the address that was unsubscribed", () => {
    expect(text(render({ unsubscribedFrom: ADDRESS }))).toContain(`Unsubscribed. No more update e-mails go to ${ADDRESS}.`);
  });

  it("tells a pending person to check the inbox and how long the link works", () => {
    const html = render({ status: PENDING });
    expect(text(html)).toContain(
      `Check your inbox We sent a confirmation link to ${ADDRESS}. Updates start once you confirm. The link works for 48 hours.`,
    );
    expect(text(html)).toContain("Didn't get it? Check your junk folder, or send it again.");
    expect(buttons(html).map(b => b.label)).toEqual(["send it again", "Cancel request", "Close"]);
  });

  it("says the link before stopped working after a resend", () => {
    const html = render({ status: PENDING, resent: true });
    expect(text(html)).toContain("We sent a new link. The one before no longer works.");
    expect(buttons(html).map(b => b.label)).toEqual(["Cancel request", "Close"]);
  });

  it("drops send it again after the confirmation-mail limit and keeps it after any other failure", () => {
    const limited = render({ status: PENDING, error: { text: LIMIT, limit: true } });
    expect(limited).toContain('role="alert"');
    expect(text(limited)).toContain(LIMIT);
    expect(buttons(limited).map(b => b.label)).toEqual(["Cancel request", "Close"]);

    const failed = render({ status: PENDING, error: { text: "The confirmation e-mail could not be sent.", limit: false } });
    expect(text(failed)).toContain("The confirmation e-mail could not be sent.");
    expect(buttons(failed).map(b => b.label)).toEqual(["send it again", "Cancel request", "Close"]);
  });

  it("shows since when a subscription runs and keeps Save off until something changes", () => {
    const stored = { email: ADDRESS, whatsNew: true, announcements: false };
    const html = render({ status: CONFIRMED, form: stored });
    expect(text(html)).toContain("Subscribed since Dec 7, 2026.");
    expect(text(html)).toContain("A new address pauses updates until you confirm it.");
    expect(buttons(html).map(b => b.label)).toEqual(["Unsubscribe", "Close", "Save"]);
    expect(isDisabled(button(html, "Save"))).toBe(true);
    expect(button(html, "Save")).not.toContain("title=");

    expect(isDisabled(button(render({ status: CONFIRMED, form: { ...stored, email: " anna@CONTOSO.invalid" } }), "Save"))).toBe(true);
    expect(isDisabled(button(render({ status: CONFIRMED, form: { ...stored, announcements: true } }), "Save"))).toBe(false);

    const invalid = button(render({ status: CONFIRMED, form: { ...stored, email: "anna@" } }), "Save");
    expect(isDisabled(invalid)).toBe(true);
    expect(invalid).toContain('title="Enter a valid e-mail address."');
  });

  it("says Subscribed. when the confirmation time is missing", () => {
    const html = render({ status: { ...CONFIRMED, confirmedUtc: undefined } });
    expect(text(html)).toContain("Subscribed.");
    expect(text(html)).not.toContain("since");
  });

  it("under view as shows the status but no control that writes", () => {
    for (const status of [NONE, PENDING, CONFIRMED]) {
      const html = render({ status, readOnly: true });
      expect(buttons(html).map(b => b.label)).toEqual(["Close"]);
      expect(text(html)).toContain("View as is read-only.");
      expect(html.match(/<input(?![^>]*disabled="")[^>]*>/g)).toBeNull();
    }
  });

  it("reads an unknown status as no subscription", () => {
    const html = render({ status: { ...CONFIRMED, status: "paused" } });
    expect(buttons(html).map(b => b.label)).toEqual(["Cancel", "Subscribe"]);
  });
});
