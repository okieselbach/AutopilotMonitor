"use client";

import { useId, useRef, useState } from "react";
import Link from "next/link";
import { sitePageUrl } from "@/lib/config";
import { useDismissOnOutside } from "@/hooks/useDismissOnOutside";
import { ProBadge } from "./peerBenchmarkVisuals";

const INCLUDED: { title: string; detail: string }[] = [
  { title: "Over the months", detail: "your figures month by month next to the typical organization, up to 12 months" },
  { title: "Where your time differs", detail: "each enrollment segment next to the typical organization" },
  { title: "What stands out", detail: "for example blocking apps or Windows updates during OOBE" },
  { title: "Apps", detail: "install times next to other organizations" },
];

/**
 * The one quiet line a Community tenant sees in place of the Pro details; what Pro adds opens in a
 * small flyout. `showUpgrade` only in the caller's own tenant: the plan page belongs to it.
 */
export default function PeerBenchmarkProHint({ showUpgrade }: { showUpgrade: boolean }) {
  const [open, setOpen] = useState(false);
  const ref = useRef<HTMLDivElement>(null);
  const flyoutId = useId();
  useDismissOnOutside(open, ref, () => setOpen(false));

  return (
    <div ref={ref} className="relative mt-4 flex items-center gap-2 text-[13px] text-gray-500">
      <ProBadge />
      {/* Text and button wrap as one paragraph beside the badge, as on the Pro lines. */}
      <span>
        Pro also shows where your minutes go and how they develop.{" "}
        <button
          type="button"
          aria-expanded={open}
          aria-controls={flyoutId}
          onClick={() => setOpen(v => !v)}
          className="ml-1 inline-flex items-center gap-1 font-medium text-purple-700 hover:text-purple-900 hover:underline"
        >
          What&apos;s included
          <svg className={`h-3.5 w-3.5 transition-transform ${open ? "rotate-180" : ""}`} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={2} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M19 9l-7 7-7-7" />
          </svg>
        </button>
      </span>
      {open && (
        <div
          id={flyoutId}
          role="dialog"
          aria-label="Included with Pro"
          className="absolute left-0 top-full z-20 mt-2 w-[min(360px,calc(100vw-4rem))] rounded-lg border border-gray-200 bg-white p-4 text-left shadow-lg"
        >
          <div className="text-sm font-semibold text-gray-900">Included with Pro</div>
          <ul className="mt-2.5 flex flex-col gap-2.5 text-[13px] text-gray-600">
            {INCLUDED.map(item => (
              <li key={item.title} className="flex gap-2.5">
                <svg className="mt-0.5 h-4 w-4 flex-none text-purple-600" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={2} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
                  <path d="M5 13l4 4L19 7" />
                </svg>
                <span>
                  <strong className="font-semibold text-gray-900">{item.title}</strong>
                  <br />
                  {item.detail}
                </span>
              </li>
            ))}
          </ul>
          <div className="mt-3.5 flex flex-wrap items-center gap-4 border-t border-gray-100 pt-3 text-[13px]">
            {showUpgrade && (
              <Link href="/settings/tenant/plan" className="font-medium text-purple-700 hover:underline">
                Upgrade plan
              </Link>
            )}
            <a
              href={sitePageUrl("/plans")}
              target="_blank"
              rel="noopener noreferrer"
              className="font-medium text-gray-500 hover:text-gray-700 hover:underline"
            >
              Compare plans
            </a>
          </div>
        </div>
      )}
    </div>
  );
}
