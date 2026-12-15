import { DocsLink } from "@/components/DocsLink";
import { DOCS_PATHS } from "@/lib/docsPaths";

/**
 * Whom the benchmark line is computed over, as the page names it. Cloud PCs never count, so on a
 * page that lists them "your own fleet" would claim more than the line covers.
 */
export function benchmarkPopulation(hasCloudPcs: boolean): string {
  return hasCloudPcs ? "your own physical devices" : "your own fleet";
}

/**
 * What the duration columns of the Location Performance table are computed over. Mirrors the
 * backend aggregation (succeeded sessions per location; the benchmark line is the reader's own
 * fleet) so a reader never has to guess whether "vs Global" is avg, median or P95 based, or
 * whether "global" means other customers.
 */
export const LOCATION_TABLE_NOTE = {
  duration: "Avg Duration and P95 = enrollment duration of the succeeded sessions at the location in the selected range",
  vsGlobal: (hasCloudPcs: boolean) =>
    `vs Global = Avg Duration against the benchmark line above (${benchmarkPopulation(hasCloudPcs)}, same range; positive = slower)`,
} as const;

export function LocationTableNote({ hasCloudPcs }: { hasCloudPcs: boolean }) {
  return (
    <div className="flex flex-wrap items-center gap-x-3 gap-y-1 border-t border-gray-200 px-4 py-2.5 text-xs text-gray-500">
      <span>{LOCATION_TABLE_NOTE.duration}</span>
      <span className="text-gray-300" aria-hidden="true">
        ·
      </span>
      <span>{LOCATION_TABLE_NOTE.vsGlobal(hasCloudPcs)}</span>
      <DocsLink path={DOCS_PATHS.geographicPerformanceNumbers} label="How the numbers are calculated" />
      <DocsLink path={DOCS_PATHS.statistics} label="Averages, medians & percentiles" />
    </div>
  );
}
