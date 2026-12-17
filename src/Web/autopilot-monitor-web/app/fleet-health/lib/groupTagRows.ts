/**
 * Rows of the collapsed "Health by Group Tag" card. Pure, so vitest pins it without rendering.
 */
export const COLLAPSED_GROUP_TAG_ROWS = 3;

/** Collapsing that hides a single row only adds a button where the row would fit. */
const MIN_ROWS_COLLAPSED_AWAY = 2;

/**
 * The first {@link COLLAPSED_GROUP_TAG_ROWS} rows in payload order (most enrollments first) plus
 * every tag the view filter hides, so its Show button needs no expand first. Returns `rows` itself
 * when collapsing would hide fewer than {@link MIN_ROWS_COLLAPSED_AWAY} rows: callers offer the
 * toggle only when the result is shorter.
 */
export function collapsedGroupTagRows<T extends { readonly excluded?: boolean }>(rows: readonly T[]): readonly T[] {
  const collapsed = rows.filter((row, i) => i < COLLAPSED_GROUP_TAG_ROWS || row.excluded === true);
  return rows.length - collapsed.length >= MIN_ROWS_COLLAPSED_AWAY ? collapsed : rows;
}
