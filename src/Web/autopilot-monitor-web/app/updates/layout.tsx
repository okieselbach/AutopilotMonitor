import type { Metadata } from "next";
import { BrandMark } from "@/components/BrandMark";
import { IMPRINT_URL, SITE_URL, sitePageUrl } from "@/lib/config";

/**
 * The pages behind the links in the e-mail updates mails (plan email-updates-subscription): on the portal host and
 * usable without a sign-in, also on a phone that Conditional Access keeps out of the portal. The portal chrome
 * stands down for this prefix (lib/ownShellPages.ts), so this layout brings the sail, the wordmark and the legal
 * links. The code or the token travels in the fragment and reaches the API only on a click, so a mail scanner
 * that fetches the link changes nothing.
 */
export const metadata: Metadata = {
  title: "E-mail updates",
  robots: { index: false, follow: false },
};

export default function EmailUpdatesLinkLayout({ children }: { children: React.ReactNode }) {
  return (
    <div className="min-h-screen bg-gray-50">
      <header className="bg-white border-b border-gray-200">
        <div className="max-w-md mx-auto px-4 h-12 flex items-center">
          <a href={SITE_URL} className="flex items-center gap-2 min-w-0">
            <BrandMark className="w-5 h-5 shrink-0" />
            <span className="text-sm font-semibold text-gray-900 truncate">Autopilot Monitor</span>
          </a>
        </div>
      </header>
      <main className="max-w-md mx-auto px-4 py-4 text-gray-900">
        {children}
        <p className="mt-4 text-center text-xs text-gray-500">
          <a href={sitePageUrl("/privacy")} className="hover:underline">
            Privacy Policy
          </a>
          {" · "}
          <a href={IMPRINT_URL} target="_blank" rel="noopener noreferrer" className="hover:underline">
            Imprint
          </a>
        </p>
      </main>
    </div>
  );
}
