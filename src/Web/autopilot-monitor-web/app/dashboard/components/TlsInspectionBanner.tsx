"use client";

import { useEffect } from "react";
import Link from "next/link";
import { DEVICE_API_URL_PROD, DOCS_URL } from "@/lib/config";
import { DOCS_PATHS } from "@/lib/docsPaths";
import { trackEvent } from "@/lib/appInsights";
import { tlsInspectionUrl } from "@/lib/routes";

const DEVICE_HOST = new URL(DEVICE_API_URL_PROD).host;

interface TlsInspectionBannerProps {
  /** Devices that reported TLS inspection within the window; above zero. */
  devices: number;
  /** Length of that window in days, as the backend counts it. */
  windowDays: number;
  /**
   * Tenant admins and Global Admins only: the device list sits on the admin-only Autopilot
   * Validation page, and a delegated admin's link would target their own tenant.
   */
  canOpenSettings: boolean;
}

/**
 * Devices of this tenant reported that TLS inspection intercepted their connection
 * (GET audit/tls-inspection, `recentDeviceCount`). Not dismissable: it goes away a window after the
 * last report. Shows our own text and a count only, never the self-reported issuer: anyone who knows
 * the tenant id can send a distress report.
 */
export function TlsInspectionBanner({ devices, windowDays, canOpenSettings }: TlsInspectionBannerProps) {
  useEffect(() => {
    trackEvent("tls_inspection_banner_shown", { devices });
  }, [devices]);

  const one = devices === 1;
  const text =
    `At least ${devices} ${one ? "device" : "devices"} reported in the last ${windowDays} days that TLS inspection ` +
    `intercepted ${one ? "its" : "their"} connection to Autopilot Monitor. ` +
    `Exclude ${DEVICE_HOST} from TLS inspection.`;

  return (
    <div className="mb-6 bg-amber-50 border border-amber-300 rounded-lg px-4 py-3 flex flex-col sm:flex-row sm:items-center sm:justify-between gap-3 dark:bg-amber-950/30 dark:border-amber-700/50">
      <div className="flex items-start gap-3">
        <svg className="w-4 h-4 text-amber-500 mt-0.5 shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24">
          <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 9v2m0 4h.01M10.29 3.86L1.82 18a2 2 0 001.71 3h16.94a2 2 0 001.71-3L13.71 3.86a2 2 0 00-3.42 0z" />
        </svg>
        <p className="text-sm text-amber-800 dark:text-amber-300">
          <span className="font-semibold">TLS inspection is blocking device monitoring.</span>
          {" "}
          {text}
          {" "}
          <a
            href={`${DOCS_URL}${DOCS_PATHS.tlsInspection}`}
            target="_blank"
            rel="noopener noreferrer"
            className="underline font-medium text-amber-900 hover:text-amber-700 dark:text-amber-200 dark:hover:text-amber-100"
            onClick={() => trackEvent("tls_inspection_banner_clicked", { link: "docs" })}
          >
            How to fix it
          </a>
        </p>
      </div>
      {canOpenSettings && (
        <Link
          href={tlsInspectionUrl()}
          className="shrink-0 inline-flex items-center gap-2 bg-amber-600 text-white font-medium text-sm px-3 py-1.5 rounded-lg hover:bg-amber-700 transition-colors"
          onClick={() => trackEvent("tls_inspection_banner_clicked", { link: "settings" })}
        >
          Show devices
        </Link>
      )}
    </div>
  );
}
