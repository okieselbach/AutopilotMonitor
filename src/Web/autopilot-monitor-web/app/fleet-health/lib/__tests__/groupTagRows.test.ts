import { describe, expect, it } from "vitest";
import type { FleetGroupTagHealth } from "@/lib/generated/wire-types.generated";
import { collapsedGroupTagRows } from "../groupTagRows";

/** Rows as the payload sends them: sorted by enrollments, most first. */
function rows(count: number, excludedIndexes: number[] = []): FleetGroupTagHealth[] {
  return Array.from({ length: count }, (_, i) => ({
    groupTag: `TAG${i}`,
    label: `TAG${i}`,
    total: count - i,
    succeeded: count - i,
    failed: 0,
    excluded: excludedIndexes.includes(i),
  }));
}

const labels = (list: readonly FleetGroupTagHealth[]) => list.map((r) => r.label);

describe("collapsedGroupTagRows", () => {
  it("keeps the first three rows once collapsing hides at least two", () => {
    expect(labels(collapsedGroupTagRows(rows(5)))).toEqual(["TAG0", "TAG1", "TAG2"]);
    expect(labels(collapsedGroupTagRows(rows(12)))).toEqual(["TAG0", "TAG1", "TAG2"]);
  });

  it("does not collapse when only one row would go", () => {
    const four = rows(4);
    expect(collapsedGroupTagRows(four)).toBe(four);
    expect(collapsedGroupTagRows(rows(2))).toHaveLength(2);
  });

  it("keeps hidden tags below the top three, in payload order", () => {
    expect(labels(collapsedGroupTagRows(rows(12, [7, 4])))).toEqual(["TAG0", "TAG1", "TAG2", "TAG4", "TAG7"]);
  });

  it("does not add a hidden tag that already is in the top three", () => {
    expect(labels(collapsedGroupTagRows(rows(6, [1])))).toEqual(["TAG0", "TAG1", "TAG2"]);
  });

  it("counts only the rows collapsing really hides", () => {
    // Five rows, two of them hidden below the top three: nothing would go.
    expect(collapsedGroupTagRows(rows(5, [3, 4]))).toHaveLength(5);
    // Five rows, one hidden: one row would go.
    expect(collapsedGroupTagRows(rows(5, [3]))).toHaveLength(5);
    // Six rows, one hidden: two rows go.
    expect(labels(collapsedGroupTagRows(rows(6, [4])))).toEqual(["TAG0", "TAG1", "TAG2", "TAG4"]);
  });
});
