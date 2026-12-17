import type {
  PeerBenchmarkDetails,
  PeerBenchmarkGroupResult,
  PeerBenchmarkMetric,
  PeerBenchmarkNotCompared,
  PeerBenchmarkOwnSegment,
  PeerBenchmarkResponse,
} from "@/lib/generated/wire-types.generated";
import { peerBenchmarkGroupLabel } from "@/lib/enrollmentClass";
import { REALMJOIN_SEGMENT, WAITING_FOR_REALMJOIN_SEGMENT } from "@/components/timeAttributionSegments";

/**
 * Presentation logic of the peer benchmark ("How you compare" on Fleet Health, its hints in Time
 * attribution and on the session page). The backend decides every number; this module only picks
 * the words and decides which statements the numbers carry. Positions are `betterThanPct`: the share
 * of the other organizations the own value beats (a shorter time, a higher rate).
 */

/** Other organizations a figure needs before the backend sends it; stated in the footer. */
export const PEER_BENCHMARK_MIN_ORGANIZATIONS = 10;

/** Anchor of the section on Fleet Health; the hints elsewhere link to it. */
export const HOW_YOU_COMPARE_ANCHOR = "how-you-compare";

/** The remainder segment: no observed signal explains it, so it is never compared. */
const UNATTRIBUTED_SEGMENT = "unattributed";

/** A gap or lead shorter than this is not worth a sentence. */
const MEANINGFUL_SEGMENT_SECONDS = 60;

/** An OOBE-update share must exceed the typical one by this many points before it stands out. */
const MEANINGFUL_SHARE_POINTS = 10;

/** One session's segment must exceed the organization's own median by this much, absolute and relative. */
const SESSION_SEGMENT_EXCESS_SECONDS = 120;
const SESSION_SEGMENT_EXCESS_FACTOR = 1.5;

interface GroupWords {
  /** Time-attribution enrollment class the group belongs to; Cloud PCs have none. */
  cls: string | null;
  hybrid: boolean;
  /** The kind in a sentence: "Your {kind} enrollments". */
  kind: string;
  /** What fewer organizations use, for the longer-window sentence. */
  rareNoun: string;
}

const GROUP_WORDS: Record<string, GroupWords> = {
  user_driven: { cls: "user_driven", hybrid: false, kind: "user-driven", rareNoun: "user-driven enrollment" },
  user_driven_hybrid: { cls: "user_driven", hybrid: true, kind: "user-driven", rareNoun: "hybrid join" },
  whiteglove: { cls: "whiteglove", hybrid: false, kind: "pre-provisioning", rareNoun: "pre-provisioning" },
  whiteglove_hybrid: { cls: "whiteglove", hybrid: true, kind: "pre-provisioning", rareNoun: "hybrid join" },
  self_deploying: { cls: "self_deploying", hybrid: false, kind: "self-deploying", rareNoun: "self-deploying mode" },
  device_preparation: { cls: "device_preparation", hybrid: false, kind: "Device Preparation", rareNoun: "Device Preparation" },
  cloud_pc: { cls: null, hybrid: false, kind: "Cloud PC", rareNoun: "Cloud PCs" },
};

function words(group: string): GroupWords {
  return GROUP_WORDS[group] ?? { cls: null, hybrid: false, kind: group, rareNoun: group };
}

/** User-driven and pre-provisioning come in both join types, and each is compared only with its own. */
function hasJoinTypeVariants(group: string): boolean {
  const cls = words(group).cls;
  return cls === "user_driven" || cls === "whiteglove";
}

/** "hybrid user-driven" for a hybrid group, the plain kind otherwise. */
function kindPhrase(group: string): string {
  const w = words(group);
  return w.hybrid ? `hybrid ${w.kind}` : w.kind;
}

// ── Assessments ─────────────────────────────────────────────

export type PeerAssessment = "behind" | "below" | "about" | "above" | "ahead";

export const PEER_ASSESSMENT_LABELS: Record<PeerAssessment, string> = {
  behind: "Behind most",
  below: "Below typical",
  about: "About typical",
  above: "Above typical",
  ahead: "Ahead of most",
};

/** The chip of a tile: below typical up to 40 %, above typical from 60 %, about typical between. */
export function tileAssessment(betterThanPct: number): PeerAssessment {
  if (betterThanPct <= 40) return "below";
  if (betterThanPct >= 60) return "above";
  return "about";
}

/** The chip of a segment row: the tile levels, plus the outer quarters where most organizations are ahead or behind. */
export function segmentAssessment(betterThanPct: number): PeerAssessment {
  if (betterThanPct < 25) return "behind";
  if (betterThanPct > 75) return "ahead";
  return tileAssessment(betterThanPct);
}

/** The share as a sentence: "Faster than 36% of organizations" (durations) or "Higher than 64% of organizations" (rates). */
export function positionSentence(direction: "time" | "rate", betterThanPct: number): string {
  const better = direction === "time" ? "Faster" : "Higher";
  const worse = direction === "time" ? "Slower" : "Lower";
  if (betterThanPct <= 0) return `${worse} than every other organization`;
  if (betterThanPct >= 100) return `${better} than every other organization`;
  // Rounding must not turn a share above 0 into "0%" or one below 100 into "100%".
  const pct = Math.min(99, Math.max(1, Math.round(betterThanPct)));
  return `${better} than ${pct}% of organizations`;
}

/** The share as a table cell: "49%", with the same clamps as the sentence (0% and 100% only when exact). */
export function positionPercentText(betterThanPct: number): string {
  if (betterThanPct <= 0) return "0%";
  if (betterThanPct >= 100) return "100%";
  return `${Math.min(99, Math.max(1, Math.round(betterThanPct)))}%`;
}

// ── Formatting ──────────────────────────────────────────────

/** Seconds as minutes: whole minutes for the tiles, one decimal for segments and apps. */
export function formatPeerMinutes(seconds: number, digits: 0 | 1 = 0): string {
  const minutes = Math.max(0, seconds) / 60;
  return `${digits === 0 ? Math.round(minutes) : minutes.toFixed(1)} min`;
}

export function formatPeerPercent(value: number, digits: 0 | 1 = 1): string {
  return `${digits === 0 ? Math.round(value) : value.toFixed(1)}%`;
}

/** The middle half of the other organizations, low to high: "19–41 min" or "88–98%". */
export function middleHalfText(metric: Pick<PeerBenchmarkMetric, "p25" | "p75">, unit: "minutes" | "percent", digits: 0 | 1 = 0): string {
  const low = Math.min(metric.p25, metric.p75);
  const high = Math.max(metric.p25, metric.p75);
  if (unit === "percent") return `${Math.round(low)}–${Math.round(high)}%`;
  const fmt = (s: number) => (digits === 0 ? String(Math.round(s / 60)) : (s / 60).toFixed(1));
  return `${fmt(low)}–${fmt(high)} min`;
}

// ── Section texts ───────────────────────────────────────────

/** The organization enrolls both join types of this group's class (compared or not). */
export function hasBothJoinTypes(response: PeerBenchmarkResponse, group: string): boolean {
  if (!hasJoinTypeVariants(group)) return false;
  const cls = words(group).cls;
  const keys = [...(response.groups ?? []).map((g) => g.group), ...(response.notCompared ?? []).map((n) => n.group)];
  const variants = keys.filter((k) => words(k).cls === cls);
  return variants.some((k) => words(k).hybrid) && variants.some((k) => !words(k).hybrid);
}

/**
 * "Your Entra-joined user-driven enrollments next to those of other organizations with Entra join." —
 * the join type for the kinds that are compared within it, the kind alone otherwise. No text names
 * how many organizations take part: that count would tell how many organizations use the platform.
 */
export function introSentence(group: PeerBenchmarkGroupResult): string {
  const w = words(group.group);
  if (!hasJoinTypeVariants(group.group)) return `Your ${w.kind} enrollments next to those of other organizations.`;
  return w.hybrid
    ? `Your hybrid-joined ${w.kind} enrollments next to those of other organizations with hybrid join.`
    : `Your Entra-joined ${w.kind} enrollments next to those of other organizations with Entra join.`;
}

/** For the hybrid variant of a class the organization also enrolls Entra-joined: the comparison stays within hybrid join. */
export function joinTypeNote(group: PeerBenchmarkGroupResult, bothJoinTypes: boolean): string | null {
  return bothJoinTypes && words(group.group).hybrid ? "Hybrid join is compared only with hybrid join." : null;
}

/** The hint for a comparison group the backend flags as small, naming the group it compares with; null otherwise. */
export function smallGroupNote(group: PeerBenchmarkGroupResult): string | null {
  if (!group.smallGroup) return null;
  return `Few organizations with ${kindPhrase(group.group)} enrollments to compare with so far. The typical value can still shift as more join.`;
}

/**
 * For a view-only organization, said at its numbers: its own figures follow other rules than its
 * peers' and count in no other comparison. Null otherwise.
 */
export function viewOnlyNote(response: PeerBenchmarkResponse, group: PeerBenchmarkGroupResult): string | null {
  if (!response.viewOnly) return null;
  return `Your figures include virtual machines and cover the last ${group.windowDays} days. They count in no other organization's comparison.`;
}

/**
 * The section's subtitle with the comparison window. A view-only organization's window is its own
 * rule, not its peers', so its subtitle names none.
 */
export function sectionSubtitle(windowDays: number, viewOnly: boolean): string {
  return viewOnly ? "with other organizations" : `with other organizations · last ${windowDays} days`;
}

/**
 * What the other organizations needed to be compared: "had at least 20 user-driven enrollments in
 * the last 30 days". A view-only organization's response carries only its own window and minimum
 * while its peers keep theirs, so for it the sentence names neither.
 */
function peersHadText(entry: { group: string; windowDays: number; minEnrollments: number }, viewOnly: boolean): string {
  const kind = kindPhrase(entry.group);
  return viewOnly
    ? `had enough ${kind} enrollments`
    : `had at least ${entry.minEnrollments} ${kind} enrollments in the last ${entry.windowDays} days`;
}

/** The rules under the numbers. A view-only organization's longer window is its own rule, not a rare kind. */
export function footerText(group: PeerBenchmarkGroupResult, viewOnly = false): string {
  const w = words(group.group);
  const sentences = [`Compared with other organizations that ${peersHadText(group, viewOnly)}.`];
  if (group.windowDays > 30 && !viewOnly) {
    sentences.push(`Fewer organizations use ${w.rareNoun}, so its comparison covers a longer period.`);
  }
  sentences.push(
    "Each organization counts once, so large fleets don't set the typical value.",
    `A figure appears only when at least ${PEER_BENCHMARK_MIN_ORGANIZATIONS} organizations contribute, and no organization is named.`,
    "Updated daily.",
  );
  return sentences.join(" ");
}

/** "A", "A and B", "A, B and C". */
export function joinNames(names: string[]): string {
  if (names.length <= 1) return names.join("");
  return `${names.slice(0, -1).join(", ")} and ${names[names.length - 1]}`;
}

function appearsAfterClause(entry: PeerBenchmarkNotCompared): string {
  return `${peerBenchmarkGroupLabel(entry.group)} appears after ${entry.minEnrollments} enrollments in ${entry.windowDays} days; so far you have ${entry.ownSucceeded}.`;
}

/**
 * The quiet line under the comparison: kinds without enough organizations, kinds where the
 * organization itself is below the minimum, and the virtual machines that no group includes.
 * `exclude` leaves out the entry the empty state already explains.
 */
export function notComparedLine(response: PeerBenchmarkResponse, exclude?: PeerBenchmarkNotCompared): string | null {
  const entries = (response.notCompared ?? []).filter((n) => n !== exclude);
  const tooFewOrganizations = entries.filter((n) => n.reason === "too_few_organizations");
  const tooFewOwn = entries.filter((n) => n.reason === "too_few_own");
  const parts: string[] = [];
  if (tooFewOrganizations.length > 0) {
    const names = joinNames(tooFewOrganizations.map((n) => peerBenchmarkGroupLabel(n.group)));
    const pronoun = tooFewOrganizations.length === 1 ? "it" : "them";
    parts.push(`Not compared yet: ${names}, because too few organizations enroll ${pronoun} so far.`);
  }
  tooFewOwn.forEach((entry, i) => {
    const clause = appearsAfterClause(entry);
    parts.push(parts.length === 0 && i === 0 ? `Not compared yet: ${clause}` : clause);
  });
  if ((response.virtualMachineEnrollments ?? 0) > 0) parts.push("Virtual machines are left out.");
  return parts.length > 0 ? parts.join(" ") : null;
}

export type PeerEmptyState =
  | { kind: "too_few_own"; entry: PeerBenchmarkNotCompared; text: string }
  | { kind: "too_few_organizations"; entry: PeerBenchmarkNotCompared; title: string; text: string }
  | { kind: "virtual_machines_only"; text: string };

function largest(entries: PeerBenchmarkNotCompared[]): PeerBenchmarkNotCompared | undefined {
  return [...entries].sort((a, b) => b.ownSucceeded - a.ownSucceeded)[0];
}

/**
 * What the section says when no group is compared, or null when there is nothing to say at all
 * (no enrollment in any window): then the section stays away.
 */
export function emptyState(response: PeerBenchmarkResponse): PeerEmptyState | null {
  if ((response.groups ?? []).length > 0) return null;
  const notCompared = response.notCompared ?? [];
  const own = largest(notCompared.filter((n) => n.reason === "too_few_own"));
  if (own) {
    return {
      kind: "too_few_own",
      entry: own,
      text: `Your comparison appears after ${own.minEnrollments} ${kindPhrase(own.group)} enrollments in ${own.windowDays} days. So far you have ${own.ownSucceeded}.`,
    };
  }
  const orgs = largest(notCompared.filter((n) => n.reason === "too_few_organizations"));
  if (orgs) {
    const w = words(orgs.group);
    const floor = `Fewer than ${PEER_BENCHMARK_MIN_ORGANIZATIONS}`;
    const had = peersHadText(orgs, response.viewOnly);
    return w.hybrid
      ? {
          kind: "too_few_organizations",
          entry: orgs,
          title: "Not enough organizations with hybrid join to compare yet",
          text: `Your ${w.kind} enrollments use hybrid join. Hybrid join adds steps that Entra join doesn't have, so we compare them only with other organizations that use hybrid join. ${floor} such organizations ${had}.`,
        }
      : {
          kind: "too_few_organizations",
          entry: orgs,
          title: "Not enough organizations to compare yet",
          text: `${floor} organizations ${had}. The comparison appears here by itself once there are enough.`,
        };
  }
  if ((response.virtualMachineEnrollments ?? 0) > 0) {
    return { kind: "virtual_machines_only", text: "Your enrollments of the last 60 days ran on virtual machines, which are left out of the comparison." };
  }
  return null;
}

// ── What stands out (Pro) ───────────────────────────────────

export type PeerStandout =
  | { kind: "gap"; segmentKey: string; own: number; typical: number; blockingApps?: { own: number; typical: number } }
  | { kind: "blocking_apps"; own: number; typical: number }
  | { kind: "os_update"; own: number; typical: number }
  | { kind: "strength"; segmentKey: string; own: number; typical: number };

function comparableSegments(details: PeerBenchmarkDetails) {
  return (details.segments ?? []).filter((s) => s.segmentKey !== UNATTRIBUTED_SEGMENT);
}

/** Blocking apps per enrollment, rounded as shown, when the organization waits on more of them than a typical one. */
function blockingAppsGap(details: PeerBenchmarkDetails): { own: number; typical: number; betterThanPct: number } | null {
  const m = details.blockingAppsPerEnrollment;
  if (!m) return null;
  const own = Math.round(m.own);
  const typical = Math.round(m.typical);
  return own > typical ? { own, typical, betterThanPct: m.betterThanPct } : null;
}

/** Whose typical value a segment is set against: RealmJoin is compared only among organizations that use it. */
export function typicalOrganizationText(segmentKey: string): string {
  return segmentKey === REALMJOIN_SEGMENT ? "a typical organization that uses RealmJoin" : "a typical organization";
}

/** Among whom a segment's position counts, after the segment's name: "shorter than at most organizations that use it". */
export function organizationsText(segmentKey: string): string {
  return segmentKey === REALMJOIN_SEGMENT ? "organizations that use it" : "organizations";
}

/** Below typical, as the tile chip says it. */
const behindTypical = (betterThanPct: number) => tileAssessment(betterThanPct) === "below";

/**
 * The statements the numbers carry, in reading order. The largest gap is the segment with the most
 * extra minutes, named only when it is below typical; the strength is the segment with the most
 * minutes saved, named only when it is above typical, so "most organizations" holds.
 */
export function standouts(details: PeerBenchmarkDetails): PeerStandout[] {
  const segments = comparableSegments(details);
  const items: PeerStandout[] = [];

  const behind = segments
    .filter((s) => s.duration.own - s.duration.typical >= MEANINGFUL_SEGMENT_SECONDS)
    .sort((a, b) => (b.duration.own - b.duration.typical) - (a.duration.own - a.duration.typical))[0];
  const blocking = blockingAppsGap(details);
  let blockingTold = false;
  if (behind && behindTypical(behind.duration.betterThanPct)) {
    const withApps = behind.segmentKey === "esp_apps" && blocking ? { own: blocking.own, typical: blocking.typical } : undefined;
    blockingTold = !!withApps;
    items.push({ kind: "gap", segmentKey: behind.segmentKey, own: behind.duration.own, typical: behind.duration.typical, blockingApps: withApps });
  }
  if (blocking && !blockingTold && behindTypical(blocking.betterThanPct)) {
    items.push({ kind: "blocking_apps", own: blocking.own, typical: blocking.typical });
  }

  const os = details.osUpdateSharePct;
  if (os && behindTypical(os.betterThanPct) && os.own - os.typical >= MEANINGFUL_SHARE_POINTS) {
    items.push({ kind: "os_update", own: os.own, typical: os.typical });
  }

  const ahead = segments
    .filter((s) => s.duration.typical - s.duration.own >= MEANINGFUL_SEGMENT_SECONDS)
    .sort((a, b) => (b.duration.typical - b.duration.own) - (a.duration.typical - a.duration.own))[0];
  if (ahead && tileAssessment(ahead.duration.betterThanPct) === "above") {
    items.push({ kind: "strength", segmentKey: ahead.segmentKey, own: ahead.duration.own, typical: ahead.duration.typical });
  }
  return items;
}

/** Segment rows worth a table line: not the remainder, and not zero on both sides. */
export function segmentRows(details: PeerBenchmarkDetails) {
  return comparableSegments(details).filter((s) => s.duration.own >= 3 || s.duration.typical >= 3);
}

/**
 * The note under the segment rows when RealmJoin is among them or the organization waited for it:
 * RealmJoin is compared only among organizations that use it, and the wait is not compared at all.
 */
export function realmJoinNote(details: PeerBenchmarkDetails, ownSegments: PeerBenchmarkOwnSegment[]): string | null {
  const compared = segmentRows(details).some((s) => s.segmentKey === REALMJOIN_SEGMENT);
  const ownWait = (ownSegments ?? []).find((s) => s.segmentKey === WAITING_FOR_REALMJOIN_SEGMENT)?.medianSeconds ?? 0;
  if (!compared && ownWait <= 0) return null;
  const waiting = ownWait > 0 ? `Waiting for RealmJoin (yours: ${formatPeerMinutes(ownWait, 1)})` : "Waiting for RealmJoin";
  const wait = `${waiting} is not compared and does not count toward your median enrollment time.`;
  return compared ? `RealmJoin is compared only among organizations that use it. ${wait}` : wait;
}

/** Apps, the ones most organizations install faster first. */
export function appRows(details: PeerBenchmarkDetails) {
  return [...(details.apps ?? [])].sort((a, b) => a.installDuration.betterThanPct - b.installDuration.betterThanPct);
}

// ── Hints in other places ───────────────────────────────────

export type TimeAttributionPeerHint =
  | { kind: "gap"; segmentKey: string; own: number; typical: number; longerThanPct: number }
  | { kind: "typical" }
  | { kind: "none_behind" };

/**
 * The comparison line under one Time attribution class (Pro). That panel mixes both join types of
 * a class, so an organization with both gets no line there: the comparison keeps them apart.
 */
export function timeAttributionPeerHint(enrollmentClass: string, response: PeerBenchmarkResponse | null): TimeAttributionPeerHint | null {
  if (!response) return null;
  const keys = [...(response.groups ?? []).map((g) => g.group), ...(response.notCompared ?? []).map((n) => n.group)];
  if (keys.filter((k) => words(k).cls === enrollmentClass).length !== 1) return null;
  const group = (response.groups ?? []).find((g) => words(g.group).cls === enrollmentClass);
  const segments = group?.details ? comparableSegments(group.details) : [];
  if (segments.length === 0) return null;

  const behind = segments
    .filter((s) => s.duration.own - s.duration.typical >= MEANINGFUL_SEGMENT_SECONDS)
    .sort((a, b) => (b.duration.own - b.duration.typical) - (a.duration.own - a.duration.typical))[0];
  if (behind && behindTypical(behind.duration.betterThanPct)) {
    return {
      kind: "gap",
      segmentKey: behind.segmentKey,
      own: behind.duration.own,
      typical: behind.duration.typical,
      longerThanPct: Math.min(99, Math.max(1, Math.round(100 - behind.duration.betterThanPct))),
    };
  }
  return segments.every((s) => s.duration.betterThanPct >= 25 && s.duration.betterThanPct <= 75)
    ? { kind: "typical" }
    : { kind: "none_behind" };
}

/**
 * The share (0–100) of the organization's own enrollments that were faster than `seconds`, read
 * off the 19 own percentiles (5 %, 10 %, … 95 %) and clamped to that range. Null without them.
 */
export function shareOfOwnFaster(ownDurationPercentiles: number[], seconds: number): number | null {
  const p = ownDurationPercentiles ?? [];
  if (p.length !== 19) return null;
  if (seconds <= p[0]) return 5;
  if (seconds >= p[18]) return 95;
  for (let i = 0; i < 18; i++) {
    if (seconds < p[i + 1]) {
      const span = p[i + 1] - p[i];
      return 5 * (i + 1) + (span > 0 ? (5 * (seconds - p[i])) / span : 0);
    }
  }
  return 95;
}

/**
 * A session's minutes as the comparison counts them: the wait for RealmJoin is never compared, so
 * the duration and the own percentiles leave it out, and the session's own wait comes off too.
 * `segmentSeconds` sums the session's time attribution per segment.
 */
export function sessionComparedSeconds(
  wallClockSeconds: number,
  segmentSeconds: ReadonlyMap<string, number>,
): { seconds: number; realmJoinWaitLeftOut: boolean } {
  const wait = segmentSeconds.get(WAITING_FOR_REALMJOIN_SEGMENT) ?? 0;
  return { seconds: Math.max(0, wallClockSeconds - wait), realmJoinWaitLeftOut: wait > 0 };
}

/** "is slower than 88% of your user-driven enrollments in the last 30 days" (or faster). */
export function sessionDurationClause(group: PeerBenchmarkGroupResult, sessionSeconds: number): string | null {
  const share = shareOfOwnFaster(group.ownDurationPercentiles, sessionSeconds);
  if (share == null) return null;
  const where = `of your ${kindPhrase(group.group)} enrollments in the last ${group.windowDays} days`;
  return share >= 50
    ? `is slower than ${Math.round(share)}% ${where}`
    : `is faster than ${Math.round(100 - share)}% ${where}`;
}

/** The segment where this enrollment took clearly longer than the organization usually needs, or null. */
export function sessionSegmentStandout(
  sessionSegmentSeconds: ReadonlyMap<string, number>,
  ownSegments: PeerBenchmarkOwnSegment[],
): { segmentKey: string; sessionSeconds: number; ownMedianSeconds: number } | null {
  let best: { segmentKey: string; sessionSeconds: number; ownMedianSeconds: number } | null = null;
  for (const own of ownSegments ?? []) {
    if (own.segmentKey === UNATTRIBUTED_SEGMENT) continue;
    const seconds = sessionSegmentSeconds.get(own.segmentKey) ?? 0;
    const excess = seconds - own.medianSeconds;
    if (excess < SESSION_SEGMENT_EXCESS_SECONDS || seconds < own.medianSeconds * SESSION_SEGMENT_EXCESS_FACTOR) continue;
    if (!best || excess > best.sessionSeconds - best.ownMedianSeconds) {
      best = { segmentKey: own.segmentKey, sessionSeconds: seconds, ownMedianSeconds: own.medianSeconds };
    }
  }
  return best;
}
