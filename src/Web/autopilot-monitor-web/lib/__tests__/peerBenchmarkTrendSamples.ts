/**
 * Sample "months" of GET metrics/peer-benchmark as the backend writes them: camelCase, null fields
 * left out (a month without an own figure has no "own" and no "betterThanPct", a group without
 * first-time-right no "firstTimeRight"), whole numbers without a fraction. Durations in seconds,
 * rates and positions in percent. Fictional figures, no real organization.
 */
import type { PeerBenchmarkMonth } from "@/lib/generated/wire-types.generated";

const parse = (json: string): PeerBenchmarkMonth[] => JSON.parse(json) as PeerBenchmarkMonth[];

/** January 2027, a 30-day group: four months, the current one so far; every month carries own figures. */
export const START_MONTHS = parse(`[
    {"month":"2026-10","soFar":false,"ownSucceeded":288,"duration":{"own":2460,"typical":1680,"p25":1200,"p75":2520,"betterThanPct":25},"successRate":{"own":96.2,"typical":94.1,"p25":88.6,"p75":97.5,"betterThanPct":60},"firstTimeRight":{"own":88.1,"typical":90.2,"p25":81,"p75":95,"betterThanPct":40}},
    {"month":"2026-11","soFar":false,"ownSucceeded":301,"duration":{"own":2220,"typical":1620,"p25":1140,"p75":2460,"betterThanPct":30},"successRate":{"own":96.8,"typical":94,"p25":88.4,"p75":97.6,"betterThanPct":60},"firstTimeRight":{"own":88.7,"typical":90.1,"p25":81.2,"p75":95.1,"betterThanPct":45}},
    {"month":"2026-12","soFar":false,"ownSucceeded":296,"duration":{"own":2040,"typical":1620,"p25":1140,"p75":2460,"betterThanPct":35},"successRate":{"own":97,"typical":94,"p25":88.2,"p75":97.6,"betterThanPct":65},"firstTimeRight":{"own":89,"typical":90.1,"p25":81,"p75":95,"betterThanPct":45}},
    {"month":"2027-01","soFar":true,"ownSucceeded":140,"duration":{"own":1860,"typical":1620,"p25":1140,"p75":2400,"betterThanPct":40},"successRate":{"own":97.1,"typical":94,"p25":88.2,"p75":97.6,"betterThanPct":65},"firstTimeRight":{"own":89.3,"typical":90.1,"p25":81,"p75":95,"betterThanPct":45}}
]`);

/** October 2027 with a 365-day retention: a full year. */
export const FULL_YEAR_MONTHS = parse(`[
    {"month":"2026-11","soFar":false,"ownSucceeded":300,"duration":{"own":2220,"typical":1620,"p25":1140,"p75":2460,"betterThanPct":30},"successRate":{"own":93.1,"typical":94,"p25":88,"p75":97.5,"betterThanPct":30},"firstTimeRight":{"own":90,"typical":90,"p25":81,"p75":95,"betterThanPct":45}},
    {"month":"2026-12","soFar":false,"ownSucceeded":301,"duration":{"own":2040,"typical":1620,"p25":1140,"p75":2460,"betterThanPct":35},"successRate":{"own":93.6,"typical":94,"p25":88,"p75":97.5,"betterThanPct":35},"firstTimeRight":{"own":90.3,"typical":90,"p25":81,"p75":95,"betterThanPct":46}},
    {"month":"2027-01","soFar":false,"ownSucceeded":302,"duration":{"own":1860,"typical":1620,"p25":1140,"p75":2400,"betterThanPct":40},"successRate":{"own":94.2,"typical":94,"p25":88,"p75":97.5,"betterThanPct":40},"firstTimeRight":{"own":90.6,"typical":90,"p25":81,"p75":95,"betterThanPct":47}},
    {"month":"2027-02","soFar":false,"ownSucceeded":303,"duration":{"own":1800,"typical":1560,"p25":1080,"p75":2340,"betterThanPct":40},"successRate":{"own":94.9,"typical":94,"p25":88,"p75":97.5,"betterThanPct":45},"firstTimeRight":{"own":90.9,"typical":90,"p25":81,"p75":95,"betterThanPct":48}},
    {"month":"2027-03","soFar":false,"ownSucceeded":304,"duration":{"own":1680,"typical":1560,"p25":1080,"p75":2340,"betterThanPct":45},"successRate":{"own":95.3,"typical":94,"p25":88,"p75":97.5,"betterThanPct":50},"firstTimeRight":{"own":91.2,"typical":90,"p25":81,"p75":95,"betterThanPct":49}},
    {"month":"2027-04","soFar":false,"ownSucceeded":305,"duration":{"own":1560,"typical":1560,"p25":1080,"p75":2280,"betterThanPct":50},"successRate":{"own":95.8,"typical":94,"p25":88,"p75":97.5,"betterThanPct":55},"firstTimeRight":{"own":91.5,"typical":90,"p25":81,"p75":95,"betterThanPct":50}},
    {"month":"2027-05","soFar":false,"ownSucceeded":306,"duration":{"own":1500,"typical":1560,"p25":1080,"p75":2280,"betterThanPct":55},"successRate":{"own":96.1,"typical":94,"p25":88,"p75":97.5,"betterThanPct":55},"firstTimeRight":{"own":91.8,"typical":90,"p25":81,"p75":95,"betterThanPct":51}},
    {"month":"2027-06","soFar":false,"ownSucceeded":307,"duration":{"own":1500,"typical":1500,"p25":1020,"p75":2220,"betterThanPct":55},"successRate":{"own":96.4,"typical":94,"p25":88,"p75":97.5,"betterThanPct":60},"firstTimeRight":{"own":92.1,"typical":90,"p25":81,"p75":95,"betterThanPct":52}},
    {"month":"2027-07","soFar":false,"ownSucceeded":308,"duration":{"own":1440,"typical":1500,"p25":1020,"p75":2220,"betterThanPct":60},"successRate":{"own":96.9,"typical":94,"p25":88,"p75":97.5,"betterThanPct":60},"firstTimeRight":{"own":92.4,"typical":90,"p25":81,"p75":95,"betterThanPct":53}},
    {"month":"2027-08","soFar":false,"ownSucceeded":309,"duration":{"own":1380,"typical":1500,"p25":1020,"p75":2160,"betterThanPct":60},"successRate":{"own":97,"typical":94,"p25":88,"p75":97.5,"betterThanPct":65},"firstTimeRight":{"own":92.7,"typical":90,"p25":81,"p75":95,"betterThanPct":54}},
    {"month":"2027-09","soFar":false,"ownSucceeded":310,"duration":{"own":1380,"typical":1500,"p25":1020,"p75":2160,"betterThanPct":60},"successRate":{"own":97.2,"typical":94,"p25":88,"p75":97.5,"betterThanPct":65},"firstTimeRight":{"own":93,"typical":90,"p25":81,"p75":95,"betterThanPct":55}},
    {"month":"2027-10","soFar":true,"ownSucceeded":311,"duration":{"own":1320,"typical":1500,"p25":1020,"p75":2160,"betterThanPct":65},"successRate":{"own":97.4,"typical":94,"p25":88,"p75":97.5,"betterThanPct":65},"firstTimeRight":{"own":93.3,"typical":90,"p25":81,"p75":95,"betterThanPct":56}}
]`);

/**
 * June 2027 with a 90-day retention: own figures from April on, no first-time-right. Computed on
 * 2027-06-30, so the retention keeps data from 2027-04-01 on and March, which ended then, has none.
 */
export const RETENTION_MONTHS = parse(`[
    {"month":"2026-10","soFar":false,"duration":{"typical":1680,"p25":1200,"p75":2520},"successRate":{"typical":94,"p25":88,"p75":97.5}},
    {"month":"2026-11","soFar":false,"duration":{"typical":1620,"p25":1140,"p75":2460},"successRate":{"typical":94,"p25":88,"p75":97.5}},
    {"month":"2026-12","soFar":false,"duration":{"typical":1620,"p25":1140,"p75":2460},"successRate":{"typical":94,"p25":88,"p75":97.5}},
    {"month":"2027-01","soFar":false,"duration":{"typical":1620,"p25":1140,"p75":2400},"successRate":{"typical":94,"p25":88,"p75":97.5}},
    {"month":"2027-02","soFar":false,"duration":{"typical":1560,"p25":1080,"p75":2340},"successRate":{"typical":94,"p25":88,"p75":97.5}},
    {"month":"2027-03","soFar":false,"duration":{"typical":1560,"p25":1080,"p75":2340},"successRate":{"typical":94,"p25":88,"p75":97.5}},
    {"month":"2027-04","soFar":false,"ownSucceeded":66,"duration":{"own":1560,"typical":1560,"p25":1080,"p75":2280,"betterThanPct":45},"successRate":{"own":95.6,"typical":94,"p25":88,"p75":97.5,"betterThanPct":55}},
    {"month":"2027-05","soFar":false,"ownSucceeded":67,"duration":{"own":1500,"typical":1560,"p25":1080,"p75":2280,"betterThanPct":50},"successRate":{"own":95.7,"typical":94,"p25":88,"p75":97.5,"betterThanPct":55}},
    {"month":"2027-06","soFar":true,"ownSucceeded":68,"duration":{"own":1500,"typical":1500,"p25":1020,"p75":2220,"betterThanPct":50},"successRate":{"own":95.8,"typical":94,"p25":88,"p75":97.5,"betterThanPct":55}}
]`);
export const RETENTION_COMPUTED_AT = "2027-06-30T03:12:00Z";
