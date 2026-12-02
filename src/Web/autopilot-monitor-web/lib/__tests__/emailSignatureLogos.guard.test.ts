import { describe, it, expect } from "vitest";
import { readdirSync, readFileSync } from "node:fs";
import { join } from "node:path";
import robots from "../../app/robots";
import sitemap from "../../app/sitemap";

/**
 * Product logos for email signatures, served at
 * /assets/png/logos/<product>-logo-email-rgb.png on the public host.
 *
 * Sent emails reference these URLs forever, so the path and the naming
 * scheme are a contract: never move or rename a file, only add new ones.
 * They are not website content and must stay out of search results:
 * the SWA route sends X-Robots-Tag noindex, and robots.txt must NOT
 * disallow the path, or crawlers would never fetch the file and see it.
 */

const WEB_ROOT = join(__dirname, "..", "..");
const LOGO_ROUTE_PREFIX = "/assets/png/logos/";
const LOGO_DIR = join(WEB_ROOT, "public", "assets", "png", "logos");
const PNG_SIGNATURE = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);

interface SwaRoute {
  route: string;
  headers?: Record<string, string>;
}

const swaRoutes = (
  JSON.parse(readFileSync(join(WEB_ROOT, "staticwebapp.config.json"), "utf-8")) as { routes: SwaRoute[] }
).routes;

describe("email signature logos", () => {
  it("are PNGs named <product>-logo-email-rgb.png", () => {
    const files = readdirSync(LOGO_DIR);
    expect(files).toContain("autopilotmonitor-logo-email-rgb.png");
    for (const file of files) {
      expect(file).toMatch(/^[a-z0-9]+-logo-email-rgb\.png$/);
      expect(readFileSync(join(LOGO_DIR, file)).subarray(0, 8).equals(PNG_SIGNATURE), `${file} is not a PNG`).toBe(true);
    }
  });

  it("are served with X-Robots-Tag noindex", () => {
    const route = swaRoutes.find((r) => r.route === `${LOGO_ROUTE_PREFIX}*`);
    expect(route?.headers?.["X-Robots-Tag"]).toContain("noindex");
    // SWA matches routes in array order: no earlier wildcard may shadow the logo route
    // (the maintenance-mode "/*" is the one intended exception).
    const shadowing = swaRoutes
      .slice(0, swaRoutes.indexOf(route!))
      .filter((r) => r.route !== "/*" && r.route.endsWith("/*") && LOGO_ROUTE_PREFIX.startsWith(r.route.slice(0, -1)));
    expect(shadowing).toEqual([]);
  });

  it("stay out of the sitemap, robots.txt and llms.txt", () => {
    expect(sitemap().filter((entry) => entry.url.includes("/assets/"))).toEqual([]);
    for (const rule of [robots().rules].flat()) {
      // A disallow would hide the noindex header from crawlers.
      const disallow = [rule.disallow ?? []].flat();
      expect(disallow.filter((path) => LOGO_ROUTE_PREFIX.startsWith(path))).toEqual([]);
    }
    expect(readFileSync(join(WEB_ROOT, "public", "llms.txt"), "utf-8")).not.toContain("/assets/");
  });
});
