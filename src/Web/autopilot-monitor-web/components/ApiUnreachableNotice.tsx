import { DOCS_URL } from "@/lib/config";
import { DOCS_PATHS } from "@/lib/docsPaths";

interface ApiUnreachableNoticeProps {
  /** The API host this build calls, as the firewall or proxy rule has to name it. */
  host: string;
  /** A check is running: the button waits instead of firing again. */
  retrying: boolean;
  onRetry: () => void;
  onDocsClick: () => void;
}

/**
 * This browser does not reach the API address (lib/apiReachability.ts): almost always a network that
 * allows only listed hosts. Without the API nothing in the portal works, so the notice cannot be hidden;
 * it leaves on its own once the address answers. Presentational only; ApiUnreachableNoticeHost decides
 * when it shows and sends the events.
 */
export function ApiUnreachableNotice({ host, retrying, onRetry, onDocsClick }: ApiUnreachableNoticeProps) {
  return (
    <div
      role="alert"
      className="bg-red-50 border border-red-200 rounded-lg px-4 py-3 flex flex-col sm:flex-row sm:items-center sm:justify-between gap-3 dark:bg-red-900/20 dark:border-red-800"
    >
      <div className="flex items-start gap-3">
        <svg className="w-4 h-4 text-red-500 mt-0.5 shrink-0" fill="none" stroke="currentColor" viewBox="0 0 24 24" aria-hidden="true">
          <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M12 9v2m0 4h.01M10.29 3.86L1.82 18a2 2 0 001.71 3h16.94a2 2 0 001.71-3L13.71 3.86a2 2 0 00-3.42 0z" />
        </svg>
        <p className="text-sm text-red-700 dark:text-red-300">
          <span className="font-semibold">The portal can&apos;t reach {host}.</span>{" "}
          Your network may be blocking this address. Allow it in your firewall or proxy, then try again.{" "}
          <a
            href={`${DOCS_URL}${DOCS_PATHS.apiUnreachable}`}
            target="_blank"
            rel="noopener noreferrer"
            className="whitespace-nowrap underline font-medium text-red-800 hover:text-red-600 dark:text-red-200 dark:hover:text-red-100"
            onClick={onDocsClick}
          >
            How to fix it
          </a>
        </p>
      </div>
      <button
        type="button"
        onClick={onRetry}
        disabled={retrying}
        className="shrink-0 self-start sm:self-auto inline-flex items-center gap-2 bg-red-600 text-white font-medium text-sm px-3 py-1.5 rounded-lg hover:bg-red-700 transition-colors disabled:opacity-60 disabled:cursor-wait"
      >
        {retrying ? "Trying again…" : "Try again"}
      </button>
    </div>
  );
}
