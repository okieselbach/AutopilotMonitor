"use client";

import { useSidebar } from "@/contexts/SidebarContext";
import type { CollapseState } from "@/hooks/useSidebarState";

/** What the next click does, per current state; the cycle itself lives in hooks/useSidebarState. */
const NEXT_ACTION: Record<CollapseState, string> = {
  full: "Show icons only",
  icons: "Hide sidebar",
  hidden: "Show sidebar",
};

/**
 * Desktop sidebar switch in the navbar. It keeps one place through all three states, so cycling
 * needs no pointer travel; the glyph shows the current state (wide column, narrow column, none).
 * Phones open the drawer with the edge handle in GlobalSidebar instead.
 */
export function SidebarToggle() {
  const { collapseState, cycleCollapseState } = useSidebar();
  const label = NEXT_ACTION[collapseState];
  return (
    <button
      type="button"
      onClick={cycleCollapseState}
      className="hidden md:flex h-9 w-9 shrink-0 items-center justify-center rounded-md border border-gray-300 text-gray-600 hover:bg-gray-100 hover:text-gray-900 transition-colors"
      title={label}
      aria-label={label}
    >
      <svg className="h-5 w-5" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.75} aria-hidden="true">
        {collapseState === "full" && (
          <path d="M4 6.5C4 5.7 4.7 5 5.5 5h4v14h-4c-.8 0-1.5-.7-1.5-1.5z" fill="currentColor" stroke="none" opacity={0.35} />
        )}
        {collapseState === "icons" && (
          <path d="M4 6.5C4 5.7 4.7 5 5.5 5H7v14H5.5c-.8 0-1.5-.7-1.5-1.5z" fill="currentColor" stroke="none" opacity={0.35} />
        )}
        <rect x="3" y="4" width="18" height="16" rx="2.5" />
        <path
          d={collapseState === "icons" ? "M7 4v16" : "M9.5 4v16"}
          strokeDasharray={collapseState === "hidden" ? "2 2.5" : undefined}
        />
      </svg>
    </button>
  );
}
