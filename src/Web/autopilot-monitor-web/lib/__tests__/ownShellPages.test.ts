import { describe, expect, it } from "vitest";
import { hasOwnShell } from "../ownShellPages";

describe("hasOwnShell", () => {
  it("covers the push receiver and the pages behind the e-mail updates links", () => {
    expect(hasOwnShell("/push")).toBe(true);
    expect(hasOwnShell("/push/pair/")).toBe(true);
    expect(hasOwnShell("/updates")).toBe(true);
    expect(hasOwnShell("/updates/confirm/")).toBe(true);
    expect(hasOwnShell("/updates/unsubscribe/")).toBe(true);
  });

  it("leaves every portal page with its chrome", () => {
    expect(hasOwnShell(null)).toBe(false);
    expect(hasOwnShell("/")).toBe(false);
    expect(hasOwnShell("/dashboard")).toBe(false);
    expect(hasOwnShell("/updatesx")).toBe(false);
    expect(hasOwnShell("/settings/updates")).toBe(false);
  });
});
