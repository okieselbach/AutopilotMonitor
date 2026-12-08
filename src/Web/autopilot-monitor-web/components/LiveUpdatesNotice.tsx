import { DOCS_URL } from "@/lib/config";
import { DOCS_PATHS } from "@/lib/docsPaths";

interface LiveUpdatesNoticeProps {
  /** A fresh round of start attempts is running: the button waits instead of firing again. */
  retrying: boolean;
  onRetry: () => void;
  onDocsClick: () => void;
  onDismiss: () => void;
}

/**
 * The live connection of this tab gave up its first start (SignalRContext `startFailed`): almost always a network
 * that blocks the live-update service host or cuts off its fallback transports. Presentational only;
 * LiveUpdatesNoticeHost decides when it shows and sends the events.
 */
export function LiveUpdatesNotice({ retrying, onRetry, onDocsClick, onDismiss }: LiveUpdatesNoticeProps) {
  return (
    <div
      role="status"
      className="bg-amber-50 border border-amber-300 rounded-lg px-4 py-3 flex flex-col sm:flex-row sm:items-center sm:justify-between gap-3 dark:bg-amber-950/30 dark:border-amber-700/50"
    >
      <div className="flex items-start gap-3">
        <svg className="w-4 h-4 text-amber-500 mt-0.5 shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
          <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 9v2m0 4h.01M10.29 3.86L1.82 18a2 2 0 001.71 3h16.94a2 2 0 001.71-3L13.71 3.86a2 2 0 00-3.42 0z" />
        </svg>
        <p className="text-sm text-amber-800 dark:text-amber-300">
          <span className="font-semibold">Live updates can&apos;t reach this browser.</span>{" "}
          Your network blocks the connection to the live-update service, so new data appears with a delay.{" "}
          <a
            href={`${DOCS_URL}${DOCS_PATHS.liveUpdates}`}
            target="_blank"
            rel="noopener noreferrer"
            className="whitespace-nowrap underline font-medium text-amber-900 hover:text-amber-700 dark:text-amber-200 dark:hover:text-amber-100"
            onClick={onDocsClick}
          >
            How to fix it
          </a>
        </p>
      </div>
      <div className="flex items-center gap-2 shrink-0">
        <button
          type="button"
          onClick={onRetry}
          disabled={retrying}
          className="inline-flex items-center gap-2 bg-amber-600 text-white font-medium text-sm px-3 py-1.5 rounded-lg hover:bg-amber-700 transition-colors disabled:opacity-60 disabled:cursor-wait"
        >
          {retrying ? "Trying again…" : "Try again"}
        </button>
        <button
          type="button"
          onClick={onDismiss}
          aria-label="Hide for this browser tab"
          title="Hide for this browser tab"
          className="p-1 rounded text-amber-400 hover:text-amber-700 hover:bg-amber-100 transition-colors dark:text-amber-700 dark:hover:text-amber-300 dark:hover:bg-amber-900/40"
        >
          <svg className="w-3.5 h-3.5" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
            <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M6 18L18 6M6 6l12 12" />
          </svg>
        </button>
      </div>
    </div>
  );
}
