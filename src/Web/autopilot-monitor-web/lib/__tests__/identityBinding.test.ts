import { describe, expect, it } from "vitest";
import { grantNote, rebindObjectId } from "../identityBinding";

const CONTOSO = "aaaaaaaa-1111-1111-1111-111111111111";
const NO_DOMAIN = "bbbbbbbb-2222-2222-2222-222222222222";
const ELSEWHERE = "cccccccc-3333-3333-3333-333333333333";

const tenants = [
  { tenantId: CONTOSO, domainName: "contoso.example" },
  { tenantId: NO_DOMAIN, domainName: "" },
];

describe("grantNote", () => {
  it("names an onboarded tenant by its domain and adds the id", () => {
    expect(grantNote("ada@contoso.example is now Global Reader.", CONTOSO, tenants)).toEqual({
      text: `ada@contoso.example is now Global Reader. Bound to contoso.example (${CONTOSO}).`,
      timeout: undefined,
    });
  });

  it("finds the tenant whatever the case of the id", () => {
    const note = grantNote("Done.", CONTOSO.toUpperCase(), tenants);
    expect(note.text).toBe(`Done. Bound to contoso.example (${CONTOSO.toUpperCase()}).`);
    expect(note.timeout).toBeUndefined();
  });

  it("names an onboarded tenant without a domain by its id alone", () => {
    expect(grantNote("Done.", NO_DOMAIN, tenants)).toEqual({
      text: `Done. Bound to tenant ${NO_DOMAIN}.`,
      timeout: undefined,
    });
  });

  it("marks a tenant missing from the loaded list as not onboarded and keeps the line on screen", () => {
    expect(grantNote("Done.", ELSEWHERE, tenants)).toEqual({
      text: `Done. Bound to tenant ${ELSEWHERE} (not onboarded).`,
      timeout: null,
    });
  });

  it("claims nothing about a tenant while the list is empty, and still keeps the line on screen", () => {
    expect(grantNote("Done.", CONTOSO, [])).toEqual({
      text: `Done. Bound to tenant ${CONTOSO}.`,
      timeout: null,
    });
  });

  it("says only what was done when the answer names no tenant", () => {
    expect(grantNote("Done.", "", tenants)).toEqual({ text: "Done.", timeout: undefined });
  });
});

describe("rebindObjectId", () => {
  const OID = "dddddddd-4444-4444-4444-444444444444";
  const binding = { tenantId: CONTOSO, objectId: OID };

  it("holds the stored object id while the tenant in the form is the binding's own", () => {
    expect(rebindObjectId(binding, CONTOSO, null)).toBe(OID);
    expect(rebindObjectId(binding, ` ${CONTOSO.toUpperCase()} `, null)).toBe(OID);
  });

  it("holds nothing once the tenant in the form is another one", () => {
    expect(rebindObjectId(binding, ELSEWHERE, null)).toBe("");
    // Half-typed: no longer the binding's tenant either.
    expect(rebindObjectId(binding, CONTOSO.slice(0, -1), null)).toBe("");
  });

  it("keeps what the operator typed, whatever the tenant", () => {
    const typed = "eeeeeeee-5555-5555-5555-555555555555";
    expect(rebindObjectId(binding, ELSEWHERE, typed)).toBe(typed);
    expect(rebindObjectId(binding, CONTOSO, typed)).toBe(typed);
    // An emptied field stays empty: that is how the operator asks for a new pin.
    expect(rebindObjectId(binding, CONTOSO, "")).toBe("");
  });

  it("has nothing to hold for a binding that is not pinned yet", () => {
    expect(rebindObjectId({ tenantId: CONTOSO, objectId: "" }, CONTOSO, null)).toBe("");
  });
});
