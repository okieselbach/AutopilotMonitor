import { beforeEach, describe, expect, it, vi } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { GetGlobalAdminsResponse, GlobalAdminRow } from "@/lib/generated/wire-types.generated";

const mocks = vi.hoisted(() => ({
  upn: "me@operator.example",
  canMutate: true,
  data: null as GetGlobalAdminsResponse | null,
  error: null as string | null,
}));

// The section reads its signed-in user, its write gate and GET auth/global-admins through these hooks;
// a static render runs no effect, so nothing is fetched.
vi.mock("@/contexts/AuthContext", () => ({
  useAuth: () => ({ user: { upn: mocks.upn }, getAccessToken: async () => "token" }),
}));
vi.mock("@/hooks/useCanMutatePlatform", () => ({ useCanMutatePlatform: () => mocks.canMutate }));
vi.mock("@/hooks/useAuthenticatedFetch", () => ({
  useAuthenticatedFetch: () => ({
    data: mocks.data,
    loading: false,
    error: mocks.error,
    execute: async () => null,
    clearError: () => {},
    setData: () => {},
  }),
}));

import { SectionGlobalUsers } from "../SectionGlobalUsers";

function row(upn: string, role: string, overrides: Partial<GlobalAdminRow> = {}): GlobalAdminRow {
  return { upn, role, isEnabled: true, addedDate: "2026-12-01T10:00:00Z", addedBy: "me@operator.example", ...overrides };
}

const render = () => renderToStaticMarkup(createElement(SectionGlobalUsers));

/** The markup of the list row that names `upn`. */
function rowOf(html: string, upn: string): string {
  const rows = html.split("<li").slice(1).map((r) => r.split("</li>")[0]);
  const hit = rows.find((r) => r.includes(`title="${upn}"`));
  if (!hit) throw new Error(`no row for ${upn}`);
  return hit;
}

describe("SectionGlobalUsers", () => {
  beforeEach(() => {
    mocks.upn = "me@operator.example";
    mocks.canMutate = true;
    mocks.data = {
      admins: [
        row("ME@operator.example", "GlobalAdmin"),
        row("reader@partner.example", "GlobalReader"),
        row("other@operator.example", "GlobalAdmin"),
      ],
    };
    mocks.error = null;
  });

  it("shows the own entry with You and without any control, every other entry with both", () => {
    const html = render();
    const own = rowOf(html, "ME@operator.example");
    expect(own).toContain(">You</span>");
    expect(own).toContain(">Global Admin</span>");
    expect(own).not.toContain("<select");
    expect(own).not.toContain("<button");

    const reader = rowOf(html, "reader@partner.example");
    expect(reader).not.toContain(">You<");
    expect(reader).toContain('aria-label="Platform role of reader@partner.example"');
    expect(reader).toContain('aria-label="Remove reader@partner.example"');
  });

  it("offers exactly the roles of the backend vocabulary, with the stored role selected", () => {
    const reader = rowOf(render(), "reader@partner.example");
    const options = [...reader.matchAll(/<option value="([^"]+)"( selected="")?>([^<]+)<\/option>/g)];
    expect(options.map((o) => o[1])).toEqual(["GlobalAdmin", "GlobalReader"]);
    expect(options.map((o) => o[3])).toEqual(["Global Admin", "Global Reader"]);
    expect(options.find((o) => o[2])?.[1]).toBe("GlobalReader");
  });

  it("preselects Global Reader in the add form", () => {
    const html = render();
    const form = html.split("Add a person")[1].split("</select>")[0];
    expect(form).toMatch(/<option value="GlobalReader" selected="">Global Reader<\/option>/);
  });

  it("lists Global Admins before Global Readers", () => {
    const html = render();
    expect(html.indexOf('title="other@operator.example"')).toBeLessThan(html.indexOf('title="reader@partner.example"'));
  });

  it("is read-only where the backend refuses writes: no add form, no select, no remove", () => {
    mocks.canMutate = false;
    const html = render();
    expect(html).not.toContain("Add a person");
    expect(html).not.toContain("<select");
    expect(html).not.toContain("aria-label=\"Remove");
    expect(rowOf(html, "reader@partner.example")).toContain(">Global Reader</span>");
  });

  it("marks a disabled entry and keeps an unknown role out of the select", () => {
    mocks.data = {
      admins: [row("off@operator.example", "GlobalReader", { isEnabled: false }), row("odd@operator.example", "Custom")],
    };
    const html = render();
    expect(rowOf(html, "off@operator.example")).toContain(">Disabled</span>");
    const odd = rowOf(html, "odd@operator.example");
    expect(odd).not.toContain("<select");
    expect(odd).toContain(">Custom</span>");
    expect(odd).toContain('aria-label="Remove odd@operator.example"');
  });

  it("shows a spinner until the list arrives and the load error once it fails", () => {
    mocks.data = null;
    expect(render()).toContain("Loading platform roles");
    mocks.error = "Forbidden";
    const html = render();
    expect(html).not.toContain("Loading platform roles");
    expect(html).toContain(">Forbidden</span>");
  });
});
