import { describe, expect, it } from "vitest";
import { ApiError } from "../apiClient";
import {
  CONFIRMATION_HOURS,
  canUseEmailUpdates,
  confirmationLimitText,
  formChanged,
  formProblem,
  initialForm,
  isPlausibleEmail,
  linkFailure,
  linkSecret,
  normalizeAddress,
  statusOf,
  subscribeRequest,
  topicsLabel,
  topicsNowGoTo,
} from "../emailUpdates";
import type { EmailUpdatesStatusResponse } from "../generated/wire-types.generated";

const CONFIRMED: EmailUpdatesStatusResponse = {
  status: "confirmed",
  email: "anna@contoso.invalid",
  whatsNew: true,
  announcements: false,
  confirmedUtc: "2026-12-07T12:00:00Z",
};

describe("CONFIRMATION_HOURS", () => {
  it("is the backend's link lifetime from the shared manifest", () => {
    expect(CONFIRMATION_HOURS).toBe(48);
  });
});

describe("canUseEmailUpdates", () => {
  it("lets in a role in the own tenant and the platform roles", () => {
    expect(canUseEmailUpdates({ role: "Viewer" })).toBe(true);
    expect(canUseEmailUpdates({ isTenantAdmin: true })).toBe(true);
    expect(canUseEmailUpdates({ isGlobalAdmin: true })).toBe(true);
    expect(canUseEmailUpdates({ isGlobalReader: true })).toBe(true);
  });

  it("keeps out what the backend's MemberRead refuses", () => {
    expect(canUseEmailUpdates(null)).toBe(false);
    expect(canUseEmailUpdates({})).toBe(false);
    expect(canUseEmailUpdates({ isDelegated: true, role: null })).toBe(false);
  });
});

describe("statusOf", () => {
  it("reads the three states and treats an unknown one as none", () => {
    expect(statusOf({ ...CONFIRMED })).toBe("confirmed");
    expect(statusOf({ ...CONFIRMED, status: "pending" })).toBe("pending");
    expect(statusOf({ status: "none", whatsNew: false, announcements: false })).toBe("none");
    expect(statusOf({ ...CONFIRMED, status: "paused" })).toBe("none");
  });
});

describe("isPlausibleEmail", () => {
  it("takes a plain address with a dotted domain, outer spaces ignored", () => {
    expect(isPlausibleEmail("anna@contoso.invalid")).toBe(true);
    expect(isPlausibleEmail("  anna@contoso.invalid ")).toBe(true);
    expect(isPlausibleEmail("a@b.c")).toBe(true);
  });

  it("refuses what cannot be an address", () => {
    expect(isPlausibleEmail("")).toBe(false);
    expect(isPlausibleEmail("anna")).toBe(false);
    expect(isPlausibleEmail("anna@contoso")).toBe(false);
    expect(isPlausibleEmail("@contoso.invalid")).toBe(false);
    expect(isPlausibleEmail("anna smith@contoso.invalid")).toBe(false);
  });

  it("refuses an address longer than 254 characters", () => {
    const domain = "@contoso.invalid";
    expect(isPlausibleEmail("a".repeat(254 - domain.length) + domain)).toBe(true);
    expect(isPlausibleEmail("a".repeat(255 - domain.length) + domain)).toBe(false);
  });
});

describe("normalizeAddress", () => {
  it("trims and lowers the domain, never the local part", () => {
    expect(normalizeAddress("  Anna.Smith@Contoso.INVALID ")).toBe("Anna.Smith@contoso.invalid");
  });

  it("lowers only what follows the last @", () => {
    expect(normalizeAddress("A@B@Contoso.Invalid")).toBe("A@B@contoso.invalid");
    expect(normalizeAddress(" NoAt ")).toBe("NoAt");
  });
});

describe("formProblem", () => {
  it("names the first thing that keeps Subscribe or Save off", () => {
    expect(formProblem({ email: "anna", whatsNew: false, announcements: false })).toBe("Enter a valid e-mail address.");
    expect(formProblem({ email: "anna@contoso.invalid", whatsNew: false, announcements: false })).toBe("Choose at least one topic.");
    expect(formProblem({ email: "anna@contoso.invalid", whatsNew: false, announcements: true })).toBeNull();
  });
});

describe("initialForm", () => {
  it("opens with the stored topics and address", () => {
    expect(initialForm(CONFIRMED, "other@contoso.invalid")).toEqual({
      email: "anna@contoso.invalid",
      whatsNew: true,
      announcements: false,
    });
  });

  it("offers both topics and the sign-in name when nothing is stored", () => {
    const none: EmailUpdatesStatusResponse = { status: "none", whatsNew: false, announcements: false };
    expect(initialForm(none, "anna@contoso.invalid")).toEqual({ email: "anna@contoso.invalid", whatsNew: true, announcements: true });
    expect(initialForm(null, "anna@contoso.invalid").email).toBe("anna@contoso.invalid");
  });

  it("leaves the address empty when the sign-in name is no address", () => {
    expect(initialForm(null, "anna").email).toBe("");
    expect(initialForm(null, null).email).toBe("");
  });
});

describe("formChanged", () => {
  it("is off for the stored values, also when typed with other spaces or domain case", () => {
    expect(formChanged({ email: "anna@contoso.invalid", whatsNew: true, announcements: false }, CONFIRMED)).toBe(false);
    expect(formChanged({ email: " anna@CONTOSO.invalid ", whatsNew: true, announcements: false }, CONFIRMED)).toBe(false);
  });

  it("is on for other topics or another address", () => {
    expect(formChanged({ email: "anna@contoso.invalid", whatsNew: true, announcements: true }, CONFIRMED)).toBe(true);
    expect(formChanged({ email: "anna@contoso.invalid", whatsNew: false, announcements: false }, CONFIRMED)).toBe(true);
    expect(formChanged({ email: "Anna@contoso.invalid", whatsNew: true, announcements: false }, CONFIRMED)).toBe(true);
  });
});

describe("subscribeRequest", () => {
  it("sends the trimmed address, the topics and whether a new link is wanted", () => {
    expect(subscribeRequest({ email: " anna@contoso.invalid ", whatsNew: false, announcements: true }, true)).toEqual({
      email: "anna@contoso.invalid",
      whatsNew: false,
      announcements: true,
      resend: true,
    });
    expect(subscribeRequest({ email: "anna@contoso.invalid", whatsNew: true, announcements: true }, false).resend).toBe(false);
  });
});

describe("topicsLabel and topicsNowGoTo", () => {
  it("name both topics or the one chosen", () => {
    expect(topicsLabel({ whatsNew: true, announcements: true })).toBe("both");
    expect(topicsLabel({ whatsNew: true, announcements: false })).toBe("whatsNew");
    expect(topicsLabel({ whatsNew: false, announcements: true })).toBe("announcements");
    expect(topicsNowGoTo(true, true)).toBe("What's new and Service announcements now go to");
    expect(topicsNowGoTo(true, false)).toBe("What's new now goes to");
    expect(topicsNowGoTo(false, true)).toBe("Service announcements now go to");
  });
});

describe("confirmationLimitText", () => {
  it("carries the backend's sentence for the confirmation-mail limit only", () => {
    const sentence = "You've asked for three confirmation e-mails in the last 24 hours. You can ask for another in about 3 hours.";
    expect(confirmationLimitText(new ApiError(429, sentence, "EmailUpdatesConfirmationLimit"))).toBe(sentence);
    expect(confirmationLimitText(new ApiError(429, "Too many requests.", "RateLimited"))).toBeNull();
    expect(confirmationLimitText(new ApiError(429, "", "EmailUpdatesConfirmationLimit"))).toBeNull();
    expect(confirmationLimitText(new Error(sentence))).toBeNull();
  });
});

describe("linkFailure", () => {
  it("reads a refused link as final", () => {
    expect(linkFailure(new ApiError(404, "gone", "EmailUpdatesLinkUnusable"))).toBe("unusable");
  });

  it("reads too many requests as busy and everything else as failed", () => {
    expect(linkFailure(new ApiError(429, "slow down", "RateLimited"))).toBe("busy");
    expect(linkFailure(new ApiError(404, "no route"))).toBe("failed");
    expect(linkFailure(new ApiError(502, "mail provider down", "UpstreamError"))).toBe("failed");
    expect(linkFailure(new TypeError("Failed to fetch"))).toBe("failed");
  });
});

describe("linkSecret", () => {
  it("reads the code or the token from the fragment, decoded", () => {
    expect(linkSecret("#c=abc123", "c")).toBe("abc123");
    expect(linkSecret("#t=a%2Bb%2Fc", "t")).toBe("a+b/c");
    expect(linkSecret("c=abc123", "c")).toBe("abc123");
  });

  it("is null without the link's own key", () => {
    expect(linkSecret("", "c")).toBeNull();
    expect(linkSecret("#", "c")).toBeNull();
    expect(linkSecret("#c=", "c")).toBeNull();
    expect(linkSecret("#t=abc123", "c")).toBeNull();
  });
});
