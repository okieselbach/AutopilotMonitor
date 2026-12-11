"use client";

import { useEffect } from "react";
import { usePathname } from "next/navigation";
import { useSignalR } from "@/contexts/SignalRContext";
import { useApiReachability } from "@/lib/apiReachability";
import { trackEvent } from "@/lib/appInsights";
import { hasOwnShell } from "@/lib/ownShellPages";
import { createSessionDismissStore } from "@/lib/sessionDismissStore";
import { LiveUpdatesNotice } from "./LiveUpdatesNotice";

// Hidden across reloads in this tab, back in every new tab: the cause sits in the network and stays until
// someone changes it there.
const { useDismissed, dismiss } = createSessionDismissStore("liveUpdatesNoticeDismissed");

/**
 * Root-layout host of the live-updates notice, above the content of every portal page: shown once this tab's
 * live connection gave up its first start, until a start succeeds or the notice is hidden for the tab.
 * Pages with their own shell (push receiver, e-mail links) stay without it. So does a tab that does not
 * reach the API address: the live connection starts with an API call, and the notice above this one
 * (ApiUnreachableNoticeHost) names that cause.
 */
export function LiveUpdatesNoticeHost() {
  const { startFailed, retrying, retry } = useSignalR();
  const pathname = usePathname();
  const dismissed = useDismissed();
  const apiUnreachable = useApiReachability().status === "unreachable";
  const visible = startFailed && !dismissed && !apiUnreachable && !hasOwnShell(pathname);

  useEffect(() => {
    if (visible) trackEvent("live_updates_notice_shown");
  }, [visible]);

  if (!visible) return null;

  // Width and padding of the common page container (max-w-7xl), on the body background.
  return (
    <div className="max-w-7xl mx-auto px-4 pt-4 sm:px-6 lg:px-8">
      <LiveUpdatesNotice
        retrying={retrying}
        onRetry={() => {
          trackEvent("live_updates_notice_clicked", { action: "retry", source: "notice" });
          retry();
        }}
        onDocsClick={() => trackEvent("live_updates_notice_clicked", { action: "docs", source: "notice" })}
        onDismiss={() => {
          trackEvent("live_updates_notice_dismissed");
          dismiss();
        }}
      />
    </div>
  );
}
