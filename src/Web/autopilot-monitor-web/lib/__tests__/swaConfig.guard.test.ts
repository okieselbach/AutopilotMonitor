import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { join } from "node:path";
import { BLOB_URL_PROD, DOCS_URL, ENTRA_LOGIN_URL, GRAPH_URL, LEGACY_DEVICE_HOST_URL_PROD, PORTAL_API_URL_PROD } from "../config";

/**
 * Guards staticwebapp.config.json — since the static export it carries the
 * production redirects, the legacy path rewrites, and ALL security headers.
 * The hardcodedUrls guard only scans .ts/.tsx, so the JSON needs its own
 * consistency test:
 *  (a) every absolute own/Microsoft host in it comes from the lib/config.ts
 *      registry (no drift when a host migrates),
 *  (b) the CSP never ships 'unsafe-eval' (dev-only concession),
 *  (c) route order: /docs specifics before the /docs/* catch-all, and each
 *      exact detail rewrite before its family wildcard (SWA matches
 *      in array order — a wrong order silently shadows routes).
 */

interface SwaRoute {
  route: string;
  redirect?: string;
  rewrite?: string;
  serve?: string;
  statusCode?: number;
  headers?: Record<string, string>;
}

interface SwaConfig {
  routes: SwaRoute[];
  globalHeaders: Record<string, string>;
  responseOverrides?: Record<string, { rewrite: string }>;
}

const CONFIG_PATH = join(__dirname, "..", "..", "staticwebapp.config.json");
const config = JSON.parse(readFileSync(CONFIG_PATH, "utf-8")) as SwaConfig;

// Fixed third-party hosts that legitimately appear in the CSP but have no
// registry entry (they are not "our" hosts and never migrate with us).
const ALLOWED_THIRD_PARTY_HOSTS = [
  "*.tile.openstreetmap.org",
  "*.service.signalr.net",
  "*.in.applicationinsights.azure.com",
];

const REGISTRY_HOSTS = [DOCS_URL, PORTAL_API_URL_PROD, LEGACY_DEVICE_HOST_URL_PROD, BLOB_URL_PROD, ENTRA_LOGIN_URL, GRAPH_URL].map(
  (u) => new URL(u).host,
);

describe("staticwebapp.config.json guard", () => {
  it("every absolute host is registry-backed or an allowed third party", () => {
    const raw = readFileSync(CONFIG_PATH, "utf-8");
    const hosts = [...raw.matchAll(/(?:https?|wss):\/\/([^/\s'";]+)/g)].map((m) => m[1]);
    const violations = hosts.filter(
      (h) => !REGISTRY_HOSTS.includes(h) && !ALLOWED_THIRD_PARTY_HOSTS.includes(h),
    );
    expect(violations, `Unregistered host(s) in staticwebapp.config.json: ${violations.join(", ")}`).toEqual([]);
  });

  it("CSP lets the browser call both API hosts", () => {
    // The portal calls the portal API. The device API host stays: the service worker of a phone paired
    // before the portal API got its own host keeps calling the origin it stored at pairing.
    const connect = config.globalHeaders["Content-Security-Policy"]
      .split(";")
      .map((d) => d.trim())
      .find((d) => d.startsWith("connect-src "));
    const sources = connect?.split(/\s+/) ?? [];
    expect(sources).toContain("https://api.autopilotmonitor.com");
    expect(sources).toContain("https://autopilotmonitor-api-eu.azurewebsites.net");
  });

  it("CSP has no unsafe-eval", () => {
    expect(config.globalHeaders["Content-Security-Policy"]).not.toContain("unsafe-eval");
  });

  it("ships all five security headers", () => {
    for (const h of [
      "X-Content-Type-Options",
      "Permissions-Policy",
      "X-Frame-Options",
      "Referrer-Policy",
      "Content-Security-Policy",
    ]) {
      expect(config.globalHeaders[h], `missing header ${h}`).toBeTruthy();
    }
  });

  it("docs specifics come before the /docs/* catch-all", () => {
    const routes = config.routes.map((r) => r.route);
    const catchAll = routes.indexOf("/docs/*");
    expect(catchAll).toBeGreaterThan(-1);
    for (const r of routes.filter((x) => x.startsWith("/docs/") && x !== "/docs/*")) {
      expect(routes.indexOf(r), `${r} must precede /docs/*`).toBeLessThan(catchAll);
    }
  });

  it("exact list/detail rewrites precede their family wildcard", () => {
    const routes = config.routes.map((r) => r.route);
    // The base LIST routes must be exact entries BEFORE the wildcard: SWA's
    // trailingSlash:auto normalizes /apps to /apps/, which the /apps/* wildcard
    // matches — without the exact entry the list page serves the DETAIL html
    // (production incident 2026-07-29: /apps rendered the app-detail view).
    // The exported RSC payloads (<route>/index.txt) equally need exact
    // self-rewrites before the wildcard: client navigation fetches them, and a
    // wildcard-rewritten HTML response makes the Next router fall back to a
    // HARD page load (production incident 2026-07-29: sidebar state reset on
    // every /admin/backups navigation).
    const pairs: Array<[string, string]> = [
      ["/sessions/index.txt", "/sessions/*"],
      ["/diagnosis/index.txt", "/diagnosis/*"],
      ["/apps/index.txt", "/apps/*"],
      ["/apps/detail/index.txt", "/apps/*"],
      ["/admin/backups/index.txt", "/admin/backups/*"],
      ["/admin/backups/detail/index.txt", "/admin/backups/*"],
      ["/admin/customs-archive/index.txt", "/admin/customs-archive/*"],
      ["/admin/customs-archive/detail/index.txt", "/admin/customs-archive/*"],
      ["/sessions", "/sessions/*"],
      ["/diagnosis", "/diagnosis/*"],
      ["/apps", "/apps/*"],
      ["/apps/detail", "/apps/*"],
      ["/admin/backups", "/admin/backups/*"],
      ["/admin/backups/detail", "/admin/backups/*"],
      ["/admin/customs-archive", "/admin/customs-archive/*"],
      ["/admin/customs-archive/detail", "/admin/customs-archive/*"],
    ];
    for (const [exact, wildcard] of pairs) {
      expect(routes.indexOf(exact), `${exact} missing`).toBeGreaterThan(-1);
      expect(routes.indexOf(wildcard), `${wildcard} missing`).toBeGreaterThan(-1);
      expect(
        routes.indexOf(exact),
        `${exact} must precede ${wildcard}`,
      ).toBeLessThan(routes.indexOf(wildcard));
    }
  });

  it("caches content-hashed build assets immutably and revalidates everything else", () => {
    // SWA's platform default for un-configured paths is `public, must-revalidate, max-age=30`
    // (measured 2026-09-23): without this route every reload revalidated all 18 hashed chunks,
    // fonts and stylesheets (one 304 round trip each) before the first script could run.
    // Next's /_next/static names are content hashes, so a year-long immutable cache is safe;
    // ChunkReloadRecovery already assumes those assets never change under a name.
    const byRoute = Object.fromEntries(config.routes.map((r) => [r.route, r]));
    expect(byRoute["/_next/static/*"]?.headers?.["Cache-Control"]).toBe(
      "public, max-age=31536000, immutable",
    );
    // Landing images are NOT hashed: a bounded lifetime, never immutable.
    expect(byRoute["/landing/*"]?.headers?.["Cache-Control"]).toBe("public, max-age=86400");
    // The version stamp is polled to detect deploys and must never be cached.
    expect(byRoute["/version.json"]?.headers?.["Cache-Control"]).toBe("no-store");
    // HTML routes stay on the platform default (revalidated) — no route may cache them long.
    for (const r of config.routes) {
      const cc = r.headers?.["Cache-Control"];
      if (!cc || !cc.includes("immutable")) continue;
      expect(r.route, `${r.route} must be a hashed asset path to be immutable`).toMatch(/^\/_next\/static\//);
    }
  });

  it("serves the push receiver's worker, core module and manifest revalidated (K26)", () => {
    // A cached service worker would keep an old handler contract alive for up to a day
    // (the browser's SW update check honours Cache-Control up to 24 h); the manifest is read
    // at install time. `no-cache` revalidates every fetch — never `immutable`, never `no-store`
    // (the worker must still be installable offline from the HTTP cache).
    const byRoute = Object.fromEntries(config.routes.map((r) => [r.route, r]));
    for (const route of ["/push/sw.js", "/push/sw-core.js", "/push/manifest.webmanifest"]) {
      expect(byRoute[route]?.headers?.["Cache-Control"], `${route} must be no-cache`).toBe("no-cache");
    }
  });

  it("CSP names worker-src and manifest-src explicitly for the push receiver (K26)", () => {
    const csp = config.globalHeaders["Content-Security-Policy"];
    const directives = csp.split(";").map((d) => d.trim());
    expect(directives).toContain("worker-src 'self'");
    expect(directives).toContain("manifest-src 'self'");
  });

  it("has a 404 responseOverride to the exported 404 page", () => {
    expect(config.responseOverrides?.["404"]?.rewrite).toBe("/404.html");
  });

  it("legacy path wildcards rewrite to the pages LegacyPathRedirect corrects", () => {
    const byRoute = Object.fromEntries(config.routes.map((r) => [r.route, r]));
    expect(byRoute["/sessions/*"]?.rewrite).toBe("/sessions/index.html");
    expect(byRoute["/diagnosis/*"]?.rewrite).toBe("/diagnosis/index.html");
    expect(byRoute["/apps/*"]?.rewrite).toBe("/apps/detail/index.html");
    expect(byRoute["/admin/backups/*"]?.rewrite).toBe("/admin/backups/detail/index.html");
    expect(byRoute["/admin/customs-archive/*"]?.rewrite).toBe("/admin/customs-archive/detail/index.html");
  });
});
