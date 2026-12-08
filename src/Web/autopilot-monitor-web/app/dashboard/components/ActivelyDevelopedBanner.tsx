"use client";

import { DOCS_URL } from "@/lib/config";
import { trackEvent } from "@/lib/appInsights";
import { useWhatsNew } from "@/hooks/useWhatsNew";
import { openFeedbackDialog } from "@/lib/feedbackDialogStore";
import { createSessionDismissStore } from "@/lib/sessionDismissStore";
import { DOCS_PATHS } from "@/lib/docsPaths";

// Hidden across reloads in this tab (service-desk monitor use case), back in every new tab.
const { useDismissed, dismiss } = createSessionDismissStore("devBannerDismissed");

const linkClassName =
  "underline font-medium hover:text-green-600 dark:hover:text-blue-200";

export function ActivelyDevelopedBanner() {
  const dismissed = useDismissed();
  const whatsNew = useWhatsNew();
  if (dismissed) return null;

  const trackLink = (link: string) => trackEvent("dev_banner_link_clicked", { link });

  return (
    // Hidden on a phone: seven lines there push the session list a screen down. Feedback and What's new
    // stay in the navbar's overflow menu.
    <div className="mb-4 bg-blue-50 border border-blue-300 rounded-lg px-4 py-3 hidden sm:flex items-start gap-3 dark:bg-blue-950/30 dark:border-blue-700/50">
      <svg className="w-4 h-4 text-blue-500 mt-0.5 shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24">
        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M7 8h10M7 12h4m1 8l-4-4H5a2 2 0 01-2-2V6a2 2 0 012-2h14a2 2 0 012 2v8a2 2 0 01-2 2h-3l-4 4z" />
      </svg>
      <p className="text-sm text-blue-800 dark:text-blue-300">
        <span className="font-semibold">Actively developed.</span>{" "}
        Autopilot Monitor recognizes a wide range of deployment scenarios and improves
        continuously — your reports directly shape it.{" "}
        If something looks off, check{" "}
        <button
          type="button"
          className={linkClassName}
          onClick={() => { trackLink("whats_new"); whatsNew.open("banner", "platform"); }}
        >
          What&apos;s new
        </button>{" "}
        or{" "}
        <a
          href={`${DOCS_URL}${DOCS_PATHS.serviceAnnouncements}`}
          target="_blank"
          rel="noopener noreferrer"
          className={linkClassName}
          onClick={() => trackLink("service_announcements")}
        >
          Service Announcements
        </a>
        .{" "}
        Feedback or bug report?{" "}
        <button
          type="button"
          className={linkClassName}
          onClick={() => { trackLink("send_feedback"); openFeedbackDialog("banner"); }}
        >
          Send it right here
        </button>
        , open a{" "}
        <a
          href="https://github.com/okieselbach/AutopilotMonitor/issues"
          target="_blank"
          rel="noopener noreferrer"
          className={linkClassName}
          onClick={() => trackLink("github_issues")}
        >
          GitHub issue
        </a>
        {" "}or message me on{" "}
        <a
          href="https://www.linkedin.com/in/oliver-kieselbach/"
          target="_blank"
          rel="noopener noreferrer"
          className={linkClassName}
          onClick={() => trackLink("linkedin")}
        >
          LinkedIn
        </a>
        .
      </p>
      <button
        type="button"
        onClick={() => {
          trackEvent("dev_banner_dismissed");
          dismiss();
        }}
        aria-label="Hide for this browser tab"
        title="Hide for this browser tab"
        className="ml-auto shrink-0 -mr-1 -mt-1 p-1 rounded text-blue-300 hover:text-blue-600 hover:bg-blue-100 transition-colors dark:text-blue-700 dark:hover:text-blue-300 dark:hover:bg-blue-900/40"
      >
        <svg className="w-3.5 h-3.5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
          <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M6 18L18 6M6 6l12 12" />
        </svg>
      </button>
    </div>
  );
}
