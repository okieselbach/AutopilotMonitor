/**
 * Pure helpers for partitioning + paginating the mixed feedback list returned by
 * GET /api/feedback/all (General, In-App and Offboarding rows in one array).
 *
 * Extracted so vitest can pin the discriminator behaviour without booting React;
 * the FeedbackSection component just plumbs results through.
 */

export interface FeedbackEntryLike {
  type: "General" | "InApp" | "Offboarding" | string;
  upn: string;
  tenantId: string;
  rating: number | null;
  comment: string | null;
  dismissed: boolean;
  submitted: boolean;
  interactedAt: string | null;
  historyRowKey: string | null;
  domainName: string | null;
  feedbackId?: string | null;
  contactEmail?: string | null;
  handledAt?: string | null;
}

export type FeedbackTab = "General" | "InApp" | "Offboarding";

/**
 * Splits the mixed list into the three tab partitions. Unknown discriminator values
 * (future-proofing — server might add another kind) are dropped so they don't end up
 * misrendered in one of the existing tabs.
 */
export function partitionFeedback<T extends { type?: string | null }>(entries: readonly T[]): {
  general: T[];
  inApp: T[];
  offboarding: T[];
} {
  const general: T[] = [];
  const inApp: T[] = [];
  const offboarding: T[] = [];
  for (const e of entries) {
    if (e.type === "General") general.push(e);
    else if (e.type === "InApp") inApp.push(e);
    else if (e.type === "Offboarding") offboarding.push(e);
    // else: silently drop — future-proof against unknown kinds.
  }
  return { general, inApp, offboarding };
}

/**
 * Where a deep-linked entry sits: its tab and its page in that tab's unfiltered list (the order the
 * caller passes, newest first on the page). Null when no entry of a known kind carries the id.
 */
export function locateFeedback<T extends { type?: string | null; feedbackId?: string | null }>(
  entries: readonly T[],
  feedbackId: string,
  perPage: number,
): { tab: FeedbackTab; page: number } | null {
  const { general, inApp, offboarding } = partitionFeedback(entries);
  const tabs: [FeedbackTab, T[]][] = [["General", general], ["InApp", inApp], ["Offboarding", offboarding]];
  for (const [tab, list] of tabs) {
    const index = list.findIndex(e => e.feedbackId === feedbackId);
    if (index >= 0) return { tab, page: perPage > 0 ? Math.floor(index / perPage) : 0 };
  }
  return null;
}

/**
 * Computes the slice + total-page metadata for the active tab. Returns 0 totalPages
 * when the page list is empty so the pagination UI hides itself. A page past the end
 * (the list shrank under a filter, e.g. the last open entry on a page was marked Done)
 * is clamped to the last page; `page` is the page actually shown.
 */
export function paginate<T>(entries: readonly T[], page: number, perPage: number): {
  items: T[];
  totalPages: number;
  page: number;
} {
  if (perPage <= 0) return { items: [], totalPages: 0, page: 0 };
  const totalPages = Math.ceil(entries.length / perPage);
  const shown = Math.max(0, Math.min(page, totalPages - 1));
  const start = shown * perPage;
  return {
    items: entries.slice(start, start + perPage),
    totalPages,
    page: shown,
  };
}

/**
 * Whether an operator can act on the entry: somebody wrote something (help-menu feedback, a farewell
 * comment, a rating with a comment) and the entry has an id to address it by. Dismissals and ratings
 * without text have nothing to answer.
 */
export function isActionable(entry: { comment?: string | null; feedbackId?: string | null }): boolean {
  return !!entry.feedbackId && !!entry.comment?.trim();
}

/** An actionable entry nobody has marked Done yet. */
export function isOpen(entry: { comment?: string | null; feedbackId?: string | null; handledAt?: string | null }): boolean {
  return isActionable(entry) && !entry.handledAt;
}

/**
 * Computes the average rating across submitted In-App entries. Returns "—" when no
 * ratings exist (matches the legacy UI string).
 */
export function avgRating<T extends { submitted?: boolean; rating?: number | null }>(
  inAppEntries: readonly T[],
): string {
  const submitted = inAppEntries.filter(e => e.submitted && typeof e.rating === "number");
  if (submitted.length === 0) return "—";
  const sum = submitted.reduce((acc, e) => acc + (e.rating ?? 0), 0);
  return (sum / submitted.length).toFixed(1);
}
