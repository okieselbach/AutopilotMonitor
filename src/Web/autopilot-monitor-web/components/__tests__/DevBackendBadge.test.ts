import { afterEach, describe, expect, it, vi } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { DevBackendBadge } from "../DevBackendBadge";

function render(nodeEnv: string, backend?: string) {
  vi.stubEnv("NODE_ENV", nodeEnv);
  if (backend !== undefined) vi.stubEnv("NEXT_PUBLIC_DEV_BACKEND", backend);
  return renderToStaticMarkup(createElement(DevBackendBadge));
}

describe("DevBackendBadge", () => {
  afterEach(() => {
    vi.unstubAllEnvs();
  });

  it("names the local Azurite backend under next dev", () => {
    expect(render("development", "local")).toContain("Local backend · Azurite");
  });

  it("warns about the production API under next dev", () => {
    const html = render("development", "production");
    expect(html).toContain("Production API");
    expect(html).toContain("bg-amber-100");
  });

  it("renders nothing in a production build, whatever the variable says", () => {
    expect(render("production", "local")).toBe("");
    expect(render("production", "production")).toBe("");
  });

  it("renders nothing when the web was started without the mode switch", () => {
    vi.stubEnv("NEXT_PUBLIC_DEV_BACKEND", "");
    expect(render("development")).toBe("");
  });
});
