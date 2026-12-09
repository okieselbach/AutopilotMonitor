import {
  ApplicationInsights,
  DistributedTracingModes,
  type ICfgSyncConfig,
} from "@microsoft/applicationinsights-web";
import { onCLS, onFCP, onINP, onLCP, onTTFB, type Metric } from "web-vitals";
import { API_BASE_URL, PORTAL_URL, SITE_URL } from "@/lib/config";
import { contextProperties, type TelemetryContext } from "./appInsights";
import { readEntryAttribution, stampEntryAttribution } from "./entryAttribution";
import { isOnPublicHost } from "./hostRouting";
import { browserLoadVisibility, stampLoadVisibility } from "./loadVisibility";
import { normalizeRoute, toWebVitalTelemetry } from "./webVitals";
import { buildOwnOriginNonApiPatterns, scrubDependencyUrls, scrubPageViewUrls, shouldDropDependency } from "./webTelemetryExclusions";

/**
 * The App Insights SDK and the Web Vitals reporter. Reached only through the dynamic import in
 * lib/appInsights.ts, so the SDK (~72 KB) is its own chunk: requested with the main bundle on the
 * portal host, only once the page is idle on the public host (lib/appInsightsTiming.ts).
 */

/** The CfgSync plugin's `identifier` (CfgSyncPlugin.ts) — the key of its extensionConfig entry. */
const CFG_SYNC_PLUGIN_IDENTIFIER = "AppInsightsCfgSyncPlugin";

/**
 * The plugin otherwise fetches https://js.monitor.azure.com/scripts/b/ai.config.1.cfg.json on every
 * page load; that remote config only tunes the throttling of the SDK's own deprecation notices, so
 * blocking it costs nothing and saves a request on the critical path. Everything else keeps the
 * SDK's built-in defaults. With it the ingestion endpoint is the SDK's only host: the CSP and the
 * customer endpoint list name no other, so dropping this setting yields a blocked request, not a new host.
 */
const cfgSyncConfig: ICfgSyncConfig = { blkCdnCfg: true };

/**
 * Host of the backend API for the SDK's cross-origin correlation: the portal → API calls are
 * cross-origin, and without an explicit allow-list the SDK attaches no W3C `traceparent` to
 * them, so the portal's dependency rows and the backend's request rows never share an
 * operation_Id. Only the API host — never the identity or blob hosts.
 */
function apiHost(): string | null {
  try {
    return new URL(API_BASE_URL).host;
  } catch {
    return null;
  }
}

export function createAppInsights(connectionString: string, context: TelemetryContext): ApplicationInsights {
  const hiddenBeforeLoad = browserLoadVisibility();
  const host = apiHost();
  const dependencyExclusions = buildOwnOriginNonApiPatterns([window.location.origin, SITE_URL, PORTAL_URL]);
  const appInsights = new ApplicationInsights({
    config: {
      connectionString,
      disableCookiesUsage: true,
      enableAutoRouteTracking: true,
      disableFetchTracking: false,
      disablePageUnloadEvents: ["unload"],
      // Distributed tracing to the backend: W3C traceparent on API calls (backend side:
      // RequestTelemetryMiddleware reads Activity.Current), scoped to the API host so the
      // preflight-triggering headers never reach login.microsoftonline.com or blob storage.
      enableCorsCorrelation: host !== null,
      correlationHeaderDomains: host ? [host] : undefined,
      distributedTracingMode: DistributedTracingModes.W3C,
      extensionConfig: { [CFG_SYNC_PLUGIN_IDENTIFIER]: cfgSyncConfig },
      // Own-origin fetches that are not API calls (route payloads, static JSON, the router's HEAD
      // self-requests) are noise in `dependencies` and are not recorded; see webTelemetryExclusions.
      // This catches string fetches; URL-object fetches are dropped by the initializer below.
      excludeRequestFromAutoTrackingPatterns: dependencyExclusions,
    },
  });

  appInsights.addTelemetryInitializer((envelope) => {
    envelope.data = Object.assign(envelope.data ?? {}, contextProperties(context));
  });
  // Page views and page-load timings copy location.href including the fragment; the push
  // receiver's pairing code travels there (/push/pair/#p=<code>), so the fragment is cut off, and
  // credential query values (the delegation invitation's ?token=) are redacted, before the item
  // leaves the browser. Returning nothing keeps the item.
  appInsights.addTelemetryInitializer((envelope) => {
    scrubPageViewUrls(envelope);
  });
  // The page-load timing row says whether the tab was hidden during the load: a background or
  // restored tab reaches `load` late without anyone waiting, and the page-load alert skips it.
  appInsights.addTelemetryInitializer((envelope) => {
    stampLoadVisibility(envelope, hiddenBeforeLoad);
  });
  // Public host: page views and custom events carry the channel this page load came in through.
  const entry = isOnPublicHost() ? readEntryAttribution() : null;
  if (entry) {
    appInsights.addTelemetryInitializer((envelope) => {
      stampEntryAttribution(envelope, entry);
    });
  }

  appInsights.loadAppInsights();
  // Returning false drops the item (D-277); undefined keeps it, after its credential query values
  // (?token=, ?t=) are redacted the way the backend redacts its request rows.
  appInsights.addDependencyInitializer((details) => {
    if (shouldDropDependency(details.item, dependencyExclusions)) return false;
    scrubDependencyUrls(details.item);
    return undefined;
  });
  // The page view of the document itself, on both hosts. The SDK tracks page views only for
  // history changes made after it is loaded (enableAutoRouteTracking), and Next.js writes the
  // initial replaceState in an insertion effect, before any effect can load the SDK — so without
  // this call a full load that navigates nowhere (deep link, reload, the public pages) left no
  // pageViews row and no browserTimings row (measured 2026-09-23: 101 of 2250 anonymous sessions
  // had a page view). The SDK completes the row once performance.timing is ready, so an init
  // after the load event still yields the timings.
  appInsights.trackPageView();
  reportWebVitals(appInsights);
  return appInsights;
}

/**
 * Core Web Vitals as App Insights metrics: one row per metric and page load, reported by
 * web-vitals once the value is final (a bfcache restore counts as a new visit and reports
 * again). Registered after the SDK is up — on the public host that is after idle, which is fine:
 * web-vitals observes with `buffered: true`, so paint, LCP, layout-shift and event entries from
 * before the registration are still delivered, and TTFB reads the navigation entry.
 */
function reportWebVitals(appInsights: ApplicationInsights): void {
  // The metrics describe the document's own navigation, not the SPA route the user may have
  // reached by the time a late metric (LCP on first input, CLS/INP on hide) becomes final.
  const navigation = performance.getEntriesByType("navigation")[0];
  const route = normalizeRoute(navigation?.name || window.location.pathname);

  const report = (metric: Metric) => {
    const telemetry = toWebVitalTelemetry(metric, route);
    appInsights.trackMetric({ name: telemetry.name, average: telemetry.value }, telemetry.properties);
    // CLS, INP and a late LCP become final on the same visibilitychange/pagehide the SDK flushes
    // on (its housekeeping listeners → onunloadFlush → beacon), but that flush only ships what is
    // queued when its listener runs. Flushing here makes the row survive a tab close regardless
    // of listener order.
    if (document.visibilityState === "hidden") appInsights.onunloadFlush();
  };

  onTTFB(report);
  onFCP(report);
  onLCP(report);
  onCLS(report);
  onINP(report);
}
