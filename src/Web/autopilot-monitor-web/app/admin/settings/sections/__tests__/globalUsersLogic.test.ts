import { describe, expect, it } from "vitest";
import type { GlobalAdminRow } from "@/lib/generated/wire-types.generated";
import { SHARED_MANIFEST } from "@/lib/generated/shared-manifests.generated";
import {
  DEFAULT_GLOBAL_ROLE,
  GLOBAL_ROLES,
  addedText,
  globalRoleLabel,
  isGlobalRole,
  removeQuestion,
  roleChangeQuestion,
  sortGlobalUsers,
} from "../globalUsersLogic";

function row(upn: string, overrides: Partial<GlobalAdminRow> = {}): GlobalAdminRow {
  return {
    upn,
    isEnabled: true,
    addedDate: "2026-12-01T10:00:00Z",
    addedBy: "first.admin@operator.example",
    role: "GlobalReader",
    ...overrides,
  };
}

describe("global users logic", () => {
  it("takes its roles from the backend vocabulary and defaults to the least privilege", () => {
    expect(GLOBAL_ROLES).toEqual(SHARED_MANIFEST.globalRoles);
    expect(DEFAULT_GLOBAL_ROLE).toBe("GlobalReader");
    expect(isGlobalRole("GlobalAdmin")).toBe(true);
    expect(isGlobalRole("globaladmin")).toBe(false);
    expect(globalRoleLabel("GlobalReader")).toBe("Global Reader");
    expect(globalRoleLabel("Unknown")).toBe("Unknown");
  });

  it("sorts Global Admins first, then Global Readers, then unknown roles, alphabetically within each", () => {
    const sorted = sortGlobalUsers([
      row("zoe@operator.example"),
      row("odd@operator.example", { role: "Unknown" }),
      row("bob@operator.example", { role: "GlobalAdmin" }),
      row("amy@operator.example"),
      row("al@operator.example", { role: "GlobalAdmin" }),
    ]);
    expect(sorted.map((r) => r.upn)).toEqual([
      "al@operator.example",
      "bob@operator.example",
      "amy@operator.example",
      "zoe@operator.example",
      "odd@operator.example",
    ]);
  });

  it("leaves out what a row written by hand lacks", () => {
    const date = new Date("2026-12-01T10:00:00Z").toLocaleDateString();
    expect(addedText(row("a@operator.example"))).toBe(`Added ${date} by first.admin@operator.example`);
    expect(addedText(row("a@operator.example", { addedBy: "" }))).toBe(`Added ${date}`);
    // DateTime.MinValue, serialized without a zone: the row never carried an AddedDate.
    expect(addedText(row("a@operator.example", { addedDate: "0001-01-01T00:00:00" }))).toBe("Added by first.admin@operator.example");
    expect(addedText(row("a@operator.example", { addedDate: "0001-01-01T00:00:00", addedBy: " " }))).toBeNull();
  });

  it("asks before a change with what the new role can do", () => {
    expect(roleChangeQuestion("jane@operator.example", "GlobalAdmin")).toContain("Make jane@operator.example a Global Admin?");
    expect(roleChangeQuestion("jane@operator.example", "GlobalAdmin")).toContain("change every tenant");
    expect(roleChangeQuestion("jane@operator.example", "GlobalReader")).toContain("can no longer change anything");
    expect(removeQuestion(row("jane@operator.example", { role: "GlobalAdmin" }))).toContain("Remove jane@operator.example as Global Admin?");
  });
});
