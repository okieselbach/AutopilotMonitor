"use client";

import { useSyncExternalStore } from "react";
import { DOCS_URL } from "@/lib/config";
import { trackEvent } from "@/lib/appInsights";
import { useWhatsNew } from "@/hooks/useWhatsNew";
import { openFeedbackDialog } from "@/lib/feedbackDialogStore";

// Session-scoped dismissal: sessionStorage is per-tab, so the banner stays hidden
// across reloads in this tab (service-desk monitor use case) but reappears in every
// new tab — deliberately never a permanent opt-out. Module-level store in the
// themeStore shape: a same-tab sessionStorage write fires no "storage" event, and
// useSyncExternalStore keeps the statically prerendered markup hydration-safe.
const DismissKey = "devBannerDismissed";
const listeners = new Set<() => void>();

const getSnapshot = (): boolean => sessionStorage.getItem(DismissKey) === "1";
const getServerSnapshot = (): boolean => false;

function subscribe(onStoreChange: () => void): () => void {
  listeners.add(onStoreChange);
  return () => listeners.delete(onStoreChange);
}

function dismiss(): void {
  sessionStorage.setItem(DismissKey, "1");
  for (const listener of [...listeners]) listener();
}

// The note is supporting content: links read by weight, only the main ask carries color.
const linkClassName = "text-gray-700 hover:text-gray-900 hover:underline";
const askClassName = "text-green-700 hover:text-green-800 hover:underline dark:text-green-400";

export function ActivelyDevelopedBanner() {
  const dismissed = useSyncExternalStore(subscribe, getSnapshot, getServerSnapshot);
  const whatsNew = useWhatsNew();
  if (dismissed) return null;

  const trackLink = (link: string) => trackEvent("dev_banner_link_clicked", { link });

  return (
    // Hidden on a phone: there it would push the session list down. Feedback and What's new
    // stay in the navbar's overflow menu.
    <div className="mb-4 hidden sm:flex flex-wrap items-center gap-x-4 gap-y-1 text-sm text-gray-600">
      <span>
        <span className="font-semibold text-gray-900">Actively developed.</span>{" "}
        Your reports directly shape it.
      </span>
      <span className="flex flex-wrap items-center gap-x-4 gap-y-1 font-medium">
        <button
          type="button"
          className={linkClassName}
          onClick={() => { trackLink("whats_new"); whatsNew.open("banner", "platform"); }}
        >
          What&apos;s new
        </button>
        <a
          href={`${DOCS_URL}/troubleshooting/service-announcements`}
          target="_blank"
          rel="noopener noreferrer"
          className={linkClassName}
          onClick={() => trackLink("service_announcements")}
        >
          Service Announcements
        </a>
        <button
          type="button"
          className={askClassName}
          onClick={() => { trackLink("send_feedback"); openFeedbackDialog("banner"); }}
        >
          Send feedback
        </button>
        <a
          href="https://github.com/okieselbach/AutopilotMonitor/issues"
          target="_blank"
          rel="noopener noreferrer"
          className={linkClassName}
          onClick={() => trackLink("github_issues")}
        >
          GitHub issue
        </a>
        <a
          href="https://www.linkedin.com/in/oliver-kieselbach/"
          target="_blank"
          rel="noopener noreferrer"
          className={linkClassName}
          onClick={() => trackLink("linkedin")}
        >
          LinkedIn
        </a>
      </span>
      <button
        type="button"
        onClick={() => {
          trackEvent("dev_banner_dismissed");
          dismiss();
        }}
        aria-label="Hide for this browser tab"
        title="Hide for this browser tab"
        className="ml-auto shrink-0 p-1 rounded text-gray-400 hover:text-gray-600 hover:bg-gray-200 transition-colors"
      >
        <svg className="w-3.5 h-3.5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
          <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M6 18L18 6M6 6l12 12" />
        </svg>
      </button>
    </div>
  );
}
