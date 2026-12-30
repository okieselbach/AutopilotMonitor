"use client";

import { Fragment, useCallback, useEffect, useState } from "react";
import { api } from "@/lib/api";
import { fetchJson } from "@/lib/apiClient";
import { DEVICE_API_URL_PROD, DOCS_URL, LEGACY_DEVICE_HOST_URL_PROD } from "@/lib/config";
import { DOCS_PATHS } from "@/lib/docsPaths";
import { formatShortDateTime } from "@/lib/formatting";
import { TLS_INSPECTION_ANCHOR } from "@/lib/routes";
import { useCopy } from "@/hooks/useCopy";
import type { TlsInspectionDeviceItem, TlsInspectionResponse } from "@/lib/generated/wire-types.generated";

interface TlsInspectionInsightsProps {
  getAccessToken: () => Promise<string | null>;
}

/** The host devices report to, by name: the exclusion has to name exactly this host. */
const DEVICE_HOST = new URL(DEVICE_API_URL_PROD).host;

/**
 * The legacy device host, which agents installed before the move to the device host still use. It is
 * outside the product domain, so a wildcard rule for that domain does not cover it.
 */
const LEGACY_DEVICE_HOST = new URL(LEGACY_DEVICE_HOST_URL_PROD).host;

const SUBTITLE =
  "A proxy or security client inspected the TLS connection of these devices. The device certificate cannot pass through TLS inspection, so their monitoring stopped.";

/** The agent route of the newest report, as the step the agent was at. */
function stepLabel(operation: string): string {
  switch (operation) {
    case "agent/register-session":
    case "agent/config":
      return "Agent start";
    case "agent/telemetry":
      return "Upload";
    default:
      return "–";
  }
}

/** The agent's ESP phase tokens (EspPhaseSnapshot). "none", "unavailable" and unknown tokens show a dash. */
const SETUP_PHASES = new Map<string, string>([
  ["device_preparation", "Device preparation"],
  ["device_preparation_failed", "Device preparation failed"],
  ["device_preparation_done", "Device preparation complete"],
  ["device_setup", "Device setup"],
  ["device_setup_failed", "Device setup failed"],
  ["device_setup_done", "Device setup complete"],
  ["account_setup", "Account setup"],
  ["account_setup_failed", "Account setup failed"],
  ["esp_done", "Setup complete"],
]);

function setupPhaseLabel(phase: string | undefined): string {
  return (phase && SETUP_PHASES.get(phase)) || "–";
}

function plural(count: number, noun: string): string {
  return `${count} ${noun}${count === 1 ? "" : "s"}`;
}

/**
 * Devices whose connection to Autopilot Monitor went through TLS inspection, grouped by the issuer
 * of the server certificate they saw (GET audit/tls-inspection). The fix is an exclusion of the device
 * hosts in the inspecting product; reports then stop and age out with the distress retention.
 *
 * Like the TPM panel it renders nothing while loading, on error and when no device is affected.
 * It arrives after its fetch, so the browser cannot jump to #tls-inspection on its own: the panel
 * scrolls itself into view when the URL names it.
 */
export default function TlsInspectionInsights({ getAccessToken }: TlsInspectionInsightsProps) {
  const [data, setData] = useState<TlsInspectionResponse | null>(null);

  const fetchData = useCallback(async () => {
    try {
      setData(await fetchJson<TlsInspectionResponse>(api.distress.tlsInspection(), getAccessToken));
    } catch {
      // Silent degrade — the panel is a secondary insight; the section stays usable without it.
    }
  }, [getAccessToken]);

  useEffect(() => {
    const run = async () => {
      await fetchData();
    };
    void run();
  }, [fetchData]);

  const visible = !!data && data.issuers.length > 0;
  useEffect(() => {
    if (visible && window.location.hash === `#${TLS_INSPECTION_ANCHOR}`) {
      document.getElementById(TLS_INSPECTION_ANCHOR)?.scrollIntoView({ behavior: "smooth", block: "start" });
    }
  }, [visible]);

  if (!data || !visible) {
    return null;
  }

  return <TlsInspectionPanel data={data} />;
}

/** The panel for a non-empty response — rendering only, no fetching. */
export function TlsInspectionPanel({ data }: { data: TlsInspectionResponse }) {
  const { copied, copy } = useCopy();
  // One issuer is the common case: its devices show right away. Several start folded.
  const [open, setOpen] = useState<ReadonlySet<string>>(
    () => new Set(data.issuers.length === 1 ? [data.issuers[0].issuer] : []),
  );
  const toggle = (issuer: string) =>
    setOpen((prev) => {
      const next = new Set(prev);
      if (!next.delete(issuer)) next.add(issuer);
      return next;
    });

  return (
    <div id={TLS_INSPECTION_ANCHOR} className="bg-white rounded-lg shadow mt-6 scroll-mt-24">
      <div className="p-6 border-b border-gray-200 bg-gradient-to-r from-amber-50 to-orange-50">
        <div className="flex items-center justify-between gap-3">
          <div className="flex items-center space-x-2">
            <svg className="w-6 h-6 text-amber-600 shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24">
              <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 15v2m-6 4h12a2 2 0 002-2v-6a2 2 0 00-2-2H6a2 2 0 00-2 2v6a2 2 0 002 2zm10-10V7a4 4 0 00-8 0v4h8z" />
            </svg>
            <div>
              <h3 className="text-lg font-semibold text-gray-900">
                Devices Blocked by TLS Inspection
                <span className="ml-2 text-xs font-normal text-gray-500">Last 14 days</span>
              </h3>
              <p className="text-sm text-gray-500 mt-0.5">{SUBTITLE}</p>
            </div>
          </div>
          <span className="shrink-0 inline-flex items-center px-2 py-0.5 rounded text-xs font-medium bg-amber-100 text-amber-800">
            Unverified
          </span>
        </div>
      </div>

      <div className="px-6 pt-4">
        <div className="bg-amber-50 border border-amber-200 rounded-lg p-3 space-y-2 text-xs text-amber-800">
          <p>
            Exclude this host from TLS inspection (SSL bypass) in your proxy or security client, including device
            traffic before sign-in:
          </p>
          <HostToExclude host={DEVICE_HOST} copied={copied} copy={copy} />
          <p>
            Devices that received the agent on or before 14 December 2026 still use the legacy host. Exclude it too
            while you hand over such devices; a rule for{" "}
            <code className="font-mono">*.autopilotmonitor.com</code>
            {" "}does not cover it:
          </p>
          <HostToExclude host={LEGACY_DEVICE_HOST} copied={copied} copy={copy} />
          <p>
            New reports stop once the exclusion works. Values are reported by devices before authentication and are
            unverified.{" "}
            <a
              href={`${DOCS_URL}${DOCS_PATHS.tlsInspection}`}
              target="_blank"
              rel="noopener noreferrer"
              className="font-medium text-green-700 hover:text-green-800 hover:underline"
            >
              How to fix it
            </a>
          </p>
        </div>
      </div>

      <div className="p-6">
        {/* relative: the scroller is the containing block of the sr-only header, so it cannot widen the page. */}
        <div className="relative overflow-x-auto">
          <table className="min-w-full text-sm">
            <thead>
              <tr className="text-left text-xs text-gray-500 uppercase tracking-wider border-b border-gray-200">
                <th className="pb-2 pr-4">Certificate Issuer</th>
                <th className="pb-2 pr-4 text-right">Devices</th>
                <th className="pb-2 pr-4 text-right">Reports</th>
                <th className="pb-2 pr-4">First Seen</th>
                <th className="pb-2 pr-4">Last Seen</th>
                <th className="pb-2">
                  <span className="sr-only">Device list</span>
                </th>
              </tr>
            </thead>
            <tbody className="divide-y divide-gray-100">
              {data.issuers.map((item) => {
                const expanded = open.has(item.issuer);
                return (
                  <Fragment key={item.issuer}>
                    <tr>
                      <td className="py-3 pr-4">
                        <div className="font-semibold text-gray-900">{item.issuerName}</div>
                        {item.issuer.trim() !== item.issuerName && (
                          <div className="text-xs text-gray-500 break-all">{item.issuer}</div>
                        )}
                      </td>
                      <td className="py-3 pr-4 text-right font-mono text-gray-900">{item.deviceCount}</td>
                      <td className="py-3 pr-4 text-right font-mono text-gray-900">{item.reportCount}</td>
                      <td className="py-3 pr-4 text-gray-500 whitespace-nowrap">{formatShortDateTime(item.firstSeen)}</td>
                      <td className="py-3 pr-4 text-gray-500 whitespace-nowrap">{formatShortDateTime(item.lastSeen)}</td>
                      <td className="py-3 text-right whitespace-nowrap">
                        <button
                          type="button"
                          aria-expanded={expanded}
                          onClick={() => toggle(item.issuer)}
                          className="text-sm text-green-700 hover:text-green-800"
                        >
                          {expanded ? "Hide devices" : "Show devices"}
                        </button>
                      </td>
                    </tr>
                    {expanded && (
                      <tr>
                        <td colSpan={6} className="pb-4">
                          <DeviceTable devices={item.devices} />
                        </td>
                      </tr>
                    )}
                  </Fragment>
                );
              })}
            </tbody>
          </table>
        </div>
        <p className="text-xs text-gray-400 mt-3">
          {`${plural(data.totalRawReports, "report")} from ${plural(data.deviceCount, "device")}. Reports are rate-limited, so more devices can be affected.`}
        </p>
      </div>
    </div>
  );
}

interface HostToExcludeProps {
  host: string;
  copied: string | null;
  copy: (value: string, key: string) => Promise<void>;
}

/** A host to exclude with its copy button; the buttons of one panel share one copy state, keyed by host. */
function HostToExclude({ host, copied, copy }: HostToExcludeProps) {
  return (
    <div className="flex flex-wrap items-center gap-2">
      <code className="text-sm bg-white text-gray-900 border border-amber-200 rounded px-2 py-0.5">{host}</code>
      <button
        type="button"
        onClick={() => void copy(host, host)}
        // Two buttons with the same text: the name tells them apart for a screen reader.
        aria-label={`${copied === host ? "Copied" : "Copy"} ${host}`}
        className="text-xs text-green-700 hover:text-green-800"
      >
        {copied === host ? "Copied" : "Copy"}
      </button>
    </div>
  );
}

function DeviceTable({ devices }: { devices: TlsInspectionDeviceItem[] }) {
  return (
    <div className="overflow-x-auto rounded-lg border border-gray-200">
      <table className="min-w-full text-sm">
        <thead>
          <tr className="text-left text-xs text-gray-500 uppercase tracking-wider border-b border-gray-200 bg-gray-50">
            <th className="py-2 px-3">Serial Number</th>
            <th className="py-2 px-3">Model</th>
            <th className="py-2 px-3 text-right">Reports</th>
            <th className="py-2 px-3">Last Seen</th>
            <th className="py-2 px-3">Step</th>
            <th className="py-2 px-3">Setup Phase</th>
          </tr>
        </thead>
        <tbody className="divide-y divide-gray-100">
          {devices.map((device, idx) => (
            <tr key={`${device.serialNumber}|${idx}`}>
              <td className="py-2 px-3 font-mono text-gray-900">{device.serialNumber || "–"}</td>
              <td className="py-2 px-3 text-gray-700">{device.model || "–"}</td>
              <td className="py-2 px-3 text-right font-mono text-gray-900">{device.reportCount}</td>
              <td className="py-2 px-3 text-gray-500 whitespace-nowrap">{formatShortDateTime(device.lastSeen)}</td>
              <td className="py-2 px-3 text-gray-700 whitespace-nowrap">{stepLabel(device.operation)}</td>
              <td className="py-2 px-3 text-gray-700 whitespace-nowrap">{setupPhaseLabel(device.espPhase)}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
