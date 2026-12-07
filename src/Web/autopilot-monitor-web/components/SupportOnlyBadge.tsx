/**
 * Marks a view of a tenant that withdrew detection-improvement analysis (DPA purpose 4): a platform
 * role may open its sessions for that tenant's support case only. The reason sits in a hover tooltip
 * and, for screen readers, in the badge text itself.
 */
export function SupportOnlyBadge() {
  return (
    <span className="group relative inline-flex shrink-0 items-center gap-1.5 rounded-full border border-amber-200 bg-amber-100 px-2.5 py-1 text-xs font-semibold text-amber-800">
      <svg className="h-3.5 w-3.5" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
        <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M13 16h-1v-4h-1m1-4h.01M21 12a9 9 0 11-18 0 9 9 0 0118 0z" />
      </svg>
      Support only
      <span className="sr-only">: this tenant withdrew detection-improvement analysis.</span>
      <span
        aria-hidden="true"
        className="pointer-events-none absolute left-0 top-full z-50 mt-2 w-72 rounded bg-gray-900 px-3 py-2 text-xs font-normal leading-snug text-white opacity-0 transition-opacity group-hover:opacity-100"
      >
        This tenant withdrew detection-improvement analysis. Use its sessions for this support case only.
      </span>
    </span>
  );
}
