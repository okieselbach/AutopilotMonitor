"use client";

import { useEffect, useRef, useState } from "react";
import { usePathname } from "next/navigation";
import { useAuth } from "@/contexts/AuthContext";
import { recheckApiNow, useApiReachability } from "@/lib/apiReachability";
import { trackEvent } from "@/lib/appInsights";
import { API_BASE_URL } from "@/lib/config";
import { hasOwnShell } from "@/lib/ownShellPages";
import { ApiUnreachableNotice } from "./ApiUnreachableNotice";

/** The host the build calls, so the notice names the address the network has to allow. */
function apiHost(): string {
  try {
    return new URL(API_BASE_URL).host;
  } catch {
    return API_BASE_URL;
  }
}

/**
 * Root-layout host of the notice for an unreachable API address, above the content of every portal page:
 * shown to a signed-in user while this browser does not reach the address (lib/apiReachability.ts).
 * Pages with their own shell (push receiver, e-mail links) stay without it.
 */
export function ApiUnreachableNoticeHost() {
  const { user } = useAuth();
  const { status, source, deviceHostAnswered } = useApiReachability();
  const pathname = usePathname();
  const [retrying, setRetrying] = useState(false);
  const unreachable = status === "unreachable";
  // Waits for the user object: the telemetry context takes its tenant from it (AppInsightsInit, mounted
  // before this host in the layout, so its effect runs first), and the event below would lack it earlier.
  const visible = unreachable && user !== null && !hasOwnShell(pathname);

  useEffect(() => {
    if (!visible) return;
    const properties: Record<string, string | boolean> = { source: source ?? "api_call" };
    // Absent when this build has no second host to compare with.
    if (deviceHostAnswered !== null) properties.deviceHostAnswered = deviceHostAnswered;
    trackEvent("api_unreachable_notice_shown", properties);
  }, [visible, source, deviceHostAnswered]);

  // The address answers again by itself (the network was opened, or the outage ended). A tab whose sign-in
  // call failed meanwhile never showed its page: it starts over, like after "Try again". A tab that was
  // working before keeps its page; the notice just leaves.
  const accessUnconfirmed = user?.accessUnconfirmed === true;
  const wasUnreachable = useRef(false);
  useEffect(() => {
    if (unreachable) {
      wasUnreachable.current = true;
      return;
    }
    if (status !== "reachable" || !wasUnreachable.current) return;
    wasUnreachable.current = false;
    if (accessUnconfirmed) window.location.reload();
  }, [unreachable, status, accessUnconfirmed]);

  if (!visible) return null;

  // Width and padding of the common page container (max-w-7xl), on the body background.
  return (
    <div className="max-w-7xl mx-auto px-4 pt-4 sm:px-6 lg:px-8">
      <ApiUnreachableNotice
        host={apiHost()}
        retrying={retrying}
        onRetry={() => {
          trackEvent("api_unreachable_notice_clicked", { action: "retry" });
          setRetrying(true);
          void recheckApiNow().then((reachable) => {
            // A full load: every page starts over with a confirmed sign-in.
            if (reachable) window.location.reload();
            else setRetrying(false);
          });
        }}
        onDocsClick={() => trackEvent("api_unreachable_notice_clicked", { action: "docs" })}
      />
    </div>
  );
}
