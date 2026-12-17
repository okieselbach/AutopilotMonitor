import { describe, expect, it } from "vitest";
import type {
  PeerBenchmarkDetails,
  PeerBenchmarkGroupResult,
  PeerBenchmarkMetric,
  PeerBenchmarkNotCompared,
  PeerBenchmarkResponse,
} from "@/lib/generated/wire-types.generated";
import { SHARED_MANIFEST } from "@/lib/generated/shared-manifests.generated";
import { PEER_BENCHMARK_GROUP_LABELS, peerBenchmarkGroupLabel } from "../enrollmentClass";
import {
  appRows,
  emptyState,
  footerText,
  formatPeerMinutes,
  hasBothJoinTypes,
  introSentence,
  joinTypeNote,
  middleHalfText,
  notComparedLine,
  organizationsText,
  positionPercentText,
  positionSentence,
  realmJoinNote,
  sectionSubtitle,
  segmentAssessment,
  segmentRows,
  sessionComparedSeconds,
  sessionDurationClause,
  sessionSegmentStandout,
  shareOfOwnFaster,
  smallGroupNote,
  standouts,
  tileAssessment,
  timeAttributionPeerHint,
  typicalOrganizationText,
  viewOnlyNote,
} from "../peerBenchmark";

const metric = (own: number, typical: number, betterThanPct: number, p25 = typical * 0.7, p75 = typical * 1.3): PeerBenchmarkMetric => ({
  own, typical, p25, p75, betterThanPct,
});

const group = (over: Partial<PeerBenchmarkGroupResult> = {}): PeerBenchmarkGroupResult => ({
  group: "user_driven",
  windowDays: 30,
  minEnrollments: 20,
  ownSucceeded: 312,
  ownFailed: 9,
  smallGroup: false,
  duration: metric(34 * 60, 27 * 60, 36),
  successRate: metric(97.1, 94, 64),
  firstTimeRight: metric(89, 90, 47),
  ownDurationPercentiles: Array.from({ length: 19 }, (_, i) => (i + 1) * 120),
  ownSegments: [],
  ...over,
});

const notCompared = (groupKey: string, reason: string, ownSucceeded = 0, windowDays = 60, minEnrollments = 10): PeerBenchmarkNotCompared => ({
  group: groupKey, reason, windowDays, minEnrollments, ownSucceeded,
});

const response = (over: Partial<PeerBenchmarkResponse> = {}): PeerBenchmarkResponse => ({
  success: true,
  detailsIncluded: true,
  groups: [group()],
  notCompared: [],
  virtualMachineEnrollments: 0,
  viewOnly: false,
  ...over,
});

const details = (over: Partial<PeerBenchmarkDetails> = {}): PeerBenchmarkDetails => ({
  segments: [
    { segmentKey: "device_prep", duration: metric(114, 114, 49) },
    { segmentKey: "esp_apps", duration: metric(1110, 420, 18) },
    { segmentKey: "user_esp", duration: metric(174, 252, 61) },
    { segmentKey: "unattributed", duration: metric(600, 60, 2) },
  ],
  apps: [],
  ...over,
});

describe("group labels", () => {
  it("name every group of the C# vocabulary and nothing else", () => {
    expect(Object.keys(PEER_BENCHMARK_GROUP_LABELS).sort()).toEqual([...SHARED_MANIFEST.peerBenchmarkGroups].sort());
  });

  it("put the join type into the name and fall back to the key", () => {
    expect(peerBenchmarkGroupLabel("user_driven_hybrid")).toBe("User-driven · Hybrid");
    expect(peerBenchmarkGroupLabel("new_kind")).toBe("new_kind");
  });
});

describe("assessments", () => {
  it("tile chips: below up to 40, above from 60", () => {
    expect(tileAssessment(40)).toBe("below");
    expect(tileAssessment(40.5)).toBe("about");
    expect(tileAssessment(59.9)).toBe("about");
    expect(tileAssessment(60)).toBe("above");
  });

  it("segment chips add the outer quarters", () => {
    expect(segmentAssessment(24.9)).toBe("behind");
    expect(segmentAssessment(25)).toBe("below");
    expect(segmentAssessment(75)).toBe("above");
    expect(segmentAssessment(75.1)).toBe("ahead");
  });

  it("position sentences never round a share into 0% or 100%", () => {
    expect(positionSentence("time", 36)).toBe("Faster than 36% of organizations");
    expect(positionSentence("rate", 64.4)).toBe("Higher than 64% of organizations");
    expect(positionSentence("time", 0.3)).toBe("Faster than 1% of organizations");
    expect(positionSentence("time", 99.8)).toBe("Faster than 99% of organizations");
    expect(positionSentence("time", 0)).toBe("Slower than every other organization");
    expect(positionSentence("rate", 100)).toBe("Higher than every other organization");
  });

  it("table cells use the same clamps", () => {
    expect(positionPercentText(49.4)).toBe("49%");
    expect(positionPercentText(0.3)).toBe("1%");
    expect(positionPercentText(99.8)).toBe("99%");
    expect(positionPercentText(0)).toBe("0%");
    expect(positionPercentText(100)).toBe("100%");
  });
});

describe("formatting", () => {
  it("minutes: whole for tiles, one decimal for segments", () => {
    expect(formatPeerMinutes(34 * 60 + 10)).toBe("34 min");
    expect(formatPeerMinutes(1110, 1)).toBe("18.5 min");
  });

  it("middle half runs low to high", () => {
    expect(middleHalfText(metric(0, 0, 50, 41 * 60, 19 * 60), "minutes")).toBe("19–41 min");
    expect(middleHalfText(metric(0, 94, 50, 88.2, 97.6), "percent")).toBe("88–98%");
    expect(middleHalfText(metric(0, 0, 50, 90, 144), "minutes", 1)).toBe("1.5–2.4 min");
  });
});

describe("section texts", () => {
  it("intro names the join type of the kinds compared within it, also when the organization uses only one", () => {
    expect(introSentence(group())).toBe("Your Entra-joined user-driven enrollments next to those of other organizations with Entra join.");
    expect(introSentence(group({ group: "user_driven_hybrid" }))).toBe(
      "Your hybrid-joined user-driven enrollments next to those of other organizations with hybrid join.",
    );
    expect(introSentence(group({ group: "whiteglove" }))).toBe(
      "Your Entra-joined pre-provisioning enrollments next to those of other organizations with Entra join.",
    );
    expect(introSentence(group({ group: "whiteglove_hybrid" }))).toBe(
      "Your hybrid-joined pre-provisioning enrollments next to those of other organizations with hybrid join.",
    );
    expect(introSentence(group({ group: "self_deploying" }))).toBe("Your self-deploying enrollments next to those of other organizations.");
    expect(introSentence(group({ group: "device_preparation" }))).toBe("Your Device Preparation enrollments next to those of other organizations.");
    expect(introSentence(group({ group: "cloud_pc" }))).toBe("Your Cloud PC enrollments next to those of other organizations.");
  });

  it("the hybrid variant says it is compared only with hybrid join, when the organization has both", () => {
    const hybrid = group({ group: "user_driven_hybrid" });
    expect(joinTypeNote(hybrid, true)).toBe("Hybrid join is compared only with hybrid join.");
    expect(joinTypeNote(hybrid, false)).toBeNull();
    expect(joinTypeNote(group(), true)).toBeNull();
  });

  it("both join types count a variant that is not compared", () => {
    const r = response({ notCompared: [notCompared("user_driven_hybrid", "too_few_organizations", 14)] });
    expect(hasBothJoinTypes(r, "user_driven")).toBe(true);
    expect(hasBothJoinTypes(r, "self_deploying")).toBe(false);
    expect(hasBothJoinTypes(response(), "user_driven")).toBe(false);
  });

  it("a group the backend flags as small gets the shift note, naming the group it is compared with", () => {
    expect(smallGroupNote(group({ smallGroup: true }))).toBe(
      "Few organizations with user-driven enrollments to compare with so far. The typical value can still shift as more join.",
    );
    expect(smallGroupNote(group({ group: "user_driven_hybrid", smallGroup: true }))).toBe(
      "Few organizations with hybrid user-driven enrollments to compare with so far. The typical value can still shift as more join.",
    );
    expect(smallGroupNote(group({ group: "self_deploying", smallGroup: true }))).toBe(
      "Few organizations with self-deploying enrollments to compare with so far. The typical value can still shift as more join.",
    );
    expect(smallGroupNote(group())).toBeNull();
    // An answer from a backend that does not send the flag yet shows no note.
    expect(smallGroupNote(Object.assign(group(), { smallGroup: undefined as unknown as boolean }))).toBeNull();
  });

  it("no section text names how many organizations take part", () => {
    const texts = Object.keys(PEER_BENCHMARK_GROUP_LABELS).flatMap((key) => {
      const g = group({ group: key, smallGroup: true, windowDays: 60, minEnrollments: 10 });
      return [introSentence(g), smallGroupNote(g) ?? "", footerText(g), footerText(g, true)];
    });
    for (const text of texts) {
      // The only number next to "organizations" is the rule's floor.
      expect(text.replace("at least 10 organizations contribute", "")).not.toMatch(/\d+\s+(other\s+)?organizations/);
    }
  });

  it("footer names the rule and explains the longer window", () => {
    expect(footerText(group())).toBe(
      "Compared with other organizations that had at least 20 user-driven enrollments in the last 30 days. " +
        "Each organization counts once, so large fleets don't set the typical value. " +
        "A figure appears only when at least 10 organizations contribute, and no organization is named. Updated daily.",
    );
    const hybrid = footerText(group({ group: "user_driven_hybrid", windowDays: 60, minEnrollments: 10 }));
    expect(hybrid).toContain("Compared with other organizations that had at least 10 hybrid user-driven enrollments in the last 60 days.");
    expect(hybrid).toContain("Fewer organizations use hybrid join, so its comparison covers a longer period.");
    const selfDeploying = footerText(group({ group: "self_deploying", windowDays: 60, minEnrollments: 10 }));
    expect(selfDeploying).toContain("Fewer organizations use self-deploying mode, so its comparison covers a longer period.");
  });

  it("a view-only organization reads what its figures cover at the numbers, and no rare kind in the footer", () => {
    const own = group({ windowDays: 60, minEnrollments: 10 });
    expect(viewOnlyNote(response({ viewOnly: true }), own)).toBe(
      "Your figures include virtual machines and cover the last 60 days. They count in no other organization's comparison.",
    );
    expect(viewOnlyNote(response(), own)).toBeNull();
    // An answer from a backend that does not send the flag yet shows no note.
    expect(viewOnlyNote(Object.assign(response(), { viewOnly: undefined as unknown as boolean }), own)).toBeNull();
    expect(footerText(own, true)).toBe(
      "Compared with other organizations that had enough user-driven enrollments. " +
        "Each organization counts once, so large fleets don't set the typical value. " +
        "A figure appears only when at least 10 organizations contribute, and no organization is named. Updated daily.",
    );
  });

  it("a view-only organization's own window and minimum describe none of its peers", () => {
    // The response carries the organization's own rules; its peers keep theirs.
    const own = group({ group: "user_driven_hybrid", windowDays: 60, minEnrollments: 10 });
    expect(sectionSubtitle(own.windowDays, true)).toBe("with other organizations");
    expect(sectionSubtitle(own.windowDays, false)).toBe("with other organizations · last 60 days");
    expect(footerText(own, true)).toContain("Compared with other organizations that had enough hybrid user-driven enrollments.");

    const viewOnly = (entries: PeerBenchmarkNotCompared[]) => response({ groups: [], notCompared: entries, viewOnly: true });
    expect(emptyState(viewOnly([notCompared("device_preparation", "too_few_organizations", 12)]))?.text).toBe(
      "Fewer than 10 organizations had enough Device Preparation enrollments. The comparison appears here by itself once there are enough.",
    );
    const hybrid = emptyState(viewOnly([notCompared("user_driven_hybrid", "too_few_organizations", 30)]))?.text ?? "";
    expect(hybrid).toContain("Fewer than 10 such organizations had enough hybrid user-driven enrollments.");
    for (const text of [footerText(own, true), hybrid]) {
      expect(text).not.toContain("60 days");
      expect(text).not.toContain("at least 10 hybrid");
    }

    // Its own requirement keeps its numbers: they are its own rules.
    const ownMinimum = notCompared("self_deploying", "too_few_own", 2);
    expect(emptyState(viewOnly([ownMinimum]))?.text).toBe("Your comparison appears after 10 self-deploying enrollments in 60 days. So far you have 2.");
    expect(notComparedLine(response({ notCompared: [ownMinimum], viewOnly: true }))).toBe(
      "Not compared yet: Self-deploying appears after 10 enrollments in 60 days; so far you have 2.",
    );
  });

  it("not-compared line lists kinds, own minimums and virtual machines", () => {
    const r = response({
      notCompared: [
        notCompared("cloud_pc", "too_few_organizations", 3),
        notCompared("device_preparation", "too_few_organizations", 5),
        notCompared("self_deploying", "too_few_own", 4),
      ],
      virtualMachineEnrollments: 7,
    });
    expect(notComparedLine(r)).toBe(
      "Not compared yet: Cloud PC and Device Preparation, because too few organizations enroll them so far. " +
        "Self-deploying appears after 10 enrollments in 60 days; so far you have 4. Virtual machines are left out.",
    );
    expect(notComparedLine(response({ notCompared: [notCompared("self_deploying", "too_few_own", 4)] }))).toBe(
      "Not compared yet: Self-deploying appears after 10 enrollments in 60 days; so far you have 4.",
    );
    expect(notComparedLine(response({ notCompared: [notCompared("cloud_pc", "too_few_organizations")] }))).toBe(
      "Not compared yet: Cloud PC, because too few organizations enroll it so far.",
    );
    expect(notComparedLine(response())).toBeNull();
  });

  it("empty states: own minimum first, then too few organizations, then virtual machines only", () => {
    const own = notCompared("user_driven", "too_few_own", 8, 30, 20);
    const s1 = emptyState(response({ groups: [], notCompared: [notCompared("cloud_pc", "too_few_organizations", 9), own] }));
    expect(s1).toEqual({ kind: "too_few_own", entry: own, text: "Your comparison appears after 20 user-driven enrollments in 30 days. So far you have 8." });

    const s2 = emptyState(response({ groups: [], notCompared: [notCompared("device_preparation", "too_few_organizations", 12)] }));
    expect(s2?.kind).toBe("too_few_organizations");
    expect(s2 && "title" in s2 ? s2.title : "").toBe("Not enough organizations to compare yet");
    expect(s2?.text).toBe("Fewer than 10 organizations had at least 10 Device Preparation enrollments in the last 60 days. The comparison appears here by itself once there are enough.");

    const s3 = emptyState(response({ groups: [], notCompared: [notCompared("user_driven_hybrid", "too_few_organizations", 30)] }));
    expect(s3 && "title" in s3 ? s3.title : "").toBe("Not enough organizations with hybrid join to compare yet");
    expect(s3?.text).toContain("Fewer than 10 such organizations had at least 10 hybrid user-driven enrollments in the last 60 days.");

    expect(emptyState(response({ groups: [], virtualMachineEnrollments: 4 }))?.kind).toBe("virtual_machines_only");
    expect(emptyState(response({ groups: [] }))).toBeNull();
    expect(emptyState(response())).toBeNull();
  });
});

describe("what stands out", () => {
  it("names the largest gap only when most organizations are faster there, with blocking apps on Apps (ESP)", () => {
    const items = standouts(details({ blockingAppsPerEnrollment: metric(11, 6, 12), osUpdateSharePct: metric(38, 7, 9) }));
    expect(items).toEqual([
      { kind: "gap", segmentKey: "esp_apps", own: 1110, typical: 420, blockingApps: { own: 11, typical: 6 } },
      { kind: "os_update", own: 38, typical: 7 },
      { kind: "strength", segmentKey: "user_esp", own: 174, typical: 252 },
    ]);
  });

  it("never calls the remainder segment a gap and states nothing the numbers do not carry", () => {
    const d = details({
      segments: [
        { segmentKey: "esp_apps", duration: metric(900, 500, 45) },
        { segmentKey: "identity_hello", duration: metric(60, 100, 58) },
        { segmentKey: "unattributed", duration: metric(3000, 100, 1) },
      ],
      blockingAppsPerEnrollment: metric(7, 6, 45),
      osUpdateSharePct: metric(12, 7, 20),
    });
    expect(standouts(d)).toEqual([]);
  });

  it("a strength needs an above-typical share and a full minute saved", () => {
    const d = details({ segments: [{ segmentKey: "user_esp", duration: metric(174, 252, 60) }] });
    expect(standouts(d)).toEqual([{ kind: "strength", segmentKey: "user_esp", own: 174, typical: 252 }]);
    const tooSmall = details({ segments: [{ segmentKey: "user_esp", duration: metric(200, 252, 90) }] });
    expect(standouts(tooSmall)).toEqual([]);
  });

  it("the largest gap is the one with the most minutes, not the lowest share", () => {
    const d = details({
      segments: [
        { segmentKey: "device_prep", duration: metric(400, 200, 5) },
        { segmentKey: "esp_apps", duration: metric(1800, 900, 20) },
      ],
    });
    expect(standouts(d)[0]).toMatchObject({ kind: "gap", segmentKey: "esp_apps" });
  });

  it("a blocking-apps gap stands alone when Apps (ESP) is not the largest gap", () => {
    const d = details({ segments: [], blockingAppsPerEnrollment: metric(9, 4, 10) });
    expect(standouts(d)).toEqual([{ kind: "blocking_apps", own: 9, typical: 4 }]);
  });

  it("segment rows skip the remainder and zero-on-both-sides rows; apps sort worst first", () => {
    const d = details({
      segments: [
        { segmentKey: "os_update", duration: metric(0, 1, 50) },
        { segmentKey: "esp_apps", duration: metric(1110, 420, 18) },
        { segmentKey: "unattributed", duration: metric(60, 60, 50) },
      ],
      apps: [
        { appName: "Company Portal", installDuration: metric(42, 42, 50) },
        { appName: "Microsoft 365 Apps", installDuration: metric(588, 366, 21) },
      ],
    });
    expect(segmentRows(d).map((s) => s.segmentKey)).toEqual(["esp_apps"]);
    expect(appRows(d).map((a) => a.appName)).toEqual(["Microsoft 365 Apps", "Company Portal"]);
  });
});

describe("RealmJoin in the comparison", () => {
  const withRealmJoin = details({
    segments: [
      { segmentKey: "user_esp", duration: metric(126, 120, 50) },
      { segmentKey: "realmjoin", duration: metric(2334, 1884, 30) },
    ],
  });

  it("explains a RealmJoin row and names the own wait without counting organizations", () => {
    expect(realmJoinNote(withRealmJoin, [{ segmentKey: "waiting_for_realmjoin", medianSeconds: 246 }])).toBe(
      "RealmJoin is compared only among organizations that use it. " +
        "Waiting for RealmJoin (yours: 4.1 min) is not compared and does not count toward your median enrollment time.",
    );
    expect(realmJoinNote(withRealmJoin, [])).toBe(
      "RealmJoin is compared only among organizations that use it. " +
        "Waiting for RealmJoin is not compared and does not count toward your median enrollment time.",
    );
  });

  it("a RealmJoin gap is set against a typical organization that uses RealmJoin", () => {
    expect(standouts(withRealmJoin)[0]).toMatchObject({ kind: "gap", segmentKey: "realmjoin" });
    expect(typicalOrganizationText("realmjoin")).toBe("a typical organization that uses RealmJoin");
    expect(typicalOrganizationText("esp_apps")).toBe("a typical organization");
  });

  it("a RealmJoin position counts among the organizations that use it", () => {
    expect(organizationsText("realmjoin")).toBe("organizations that use it");
    expect(organizationsText("esp_apps")).toBe("organizations");
  });

  it("a session's minutes leave its own wait for RealmJoin out, as the comparison does", () => {
    const session = new Map([["user_esp", 300], ["waiting_for_realmjoin", 600], ["realmjoin", 1200]]);
    expect(sessionComparedSeconds(4080, session)).toEqual({ seconds: 3480, realmJoinWaitLeftOut: true });
    expect(sessionComparedSeconds(4080, new Map([["user_esp", 300]]))).toEqual({ seconds: 4080, realmJoinWaitLeftOut: false });
  });

  it("names only the wait without a RealmJoin row, and nothing without RealmJoin", () => {
    expect(realmJoinNote(details(), [{ segmentKey: "waiting_for_realmjoin", medianSeconds: 246 }])).toBe(
      "Waiting for RealmJoin (yours: 4.1 min) is not compared and does not count toward your median enrollment time.",
    );
    expect(realmJoinNote(details(), [{ segmentKey: "waiting_for_realmjoin", medianSeconds: 0 }])).toBeNull();
    expect(realmJoinNote(details(), [{ segmentKey: "user_esp", medianSeconds: 120 }])).toBeNull();
  });
});

describe("hints in other places", () => {
  it("Time attribution: the gap, all typical, or nothing behind", () => {
    const r = response({ groups: [group({ details: details() })] });
    expect(timeAttributionPeerHint("user_driven", r)).toEqual({ kind: "gap", segmentKey: "esp_apps", own: 1110, typical: 420, longerThanPct: 82 });

    const typical = response({ groups: [group({ details: details({ segments: [{ segmentKey: "esp_apps", duration: metric(400, 420, 52) }] }) })] });
    expect(timeAttributionPeerHint("user_driven", typical)).toEqual({ kind: "typical" });

    const ahead = response({ groups: [group({ details: details({ segments: [{ segmentKey: "esp_apps", duration: metric(100, 420, 90) }] }) })] });
    expect(timeAttributionPeerHint("user_driven", ahead)).toEqual({ kind: "none_behind" });

    const slightlyBehind = response({ groups: [group({ details: details({ segments: [{ segmentKey: "esp_apps", duration: metric(520, 420, 45) }] }) })] });
    expect(timeAttributionPeerHint("user_driven", slightlyBehind)).toEqual({ kind: "typical" });
  });

  it("Time attribution: no line for a class with both join types, without details, or without a compared group", () => {
    const both = response({
      groups: [group({ details: details() })],
      notCompared: [notCompared("user_driven_hybrid", "too_few_organizations", 12)],
    });
    expect(timeAttributionPeerHint("user_driven", both)).toBeNull();
    expect(timeAttributionPeerHint("user_driven", response())).toBeNull();
    expect(timeAttributionPeerHint("whiteglove", response({ groups: [group({ details: details() })] }))).toBeNull();
    expect(timeAttributionPeerHint("user_driven", null)).toBeNull();
  });

  it("places one enrollment among the organization's own enrollments", () => {
    const p = Array.from({ length: 19 }, (_, i) => (i + 1) * 100); // 5 % → 100 s … 95 % → 1900 s
    expect(shareOfOwnFaster(p, 50)).toBe(5);
    expect(shareOfOwnFaster(p, 5000)).toBe(95);
    expect(shareOfOwnFaster(p, 1000)).toBe(50);
    expect(shareOfOwnFaster(p, 1050)).toBeCloseTo(52.5);
    expect(shareOfOwnFaster([1, 2, 3], 2)).toBeNull();

    const g = group({ ownDurationPercentiles: p, windowDays: 30 });
    expect(sessionDurationClause(g, 1800)).toBe("is slower than 90% of your user-driven enrollments in the last 30 days");
    expect(sessionDurationClause(g, 300)).toBe("is faster than 85% of your user-driven enrollments in the last 30 days");
  });

  it("names a session segment only when it clearly exceeds the organization's own median", () => {
    const own = [
      { segmentKey: "esp_apps", medianSeconds: 1110 },
      { segmentKey: "device_prep", medianSeconds: 60 },
      { segmentKey: "unattributed", medianSeconds: 10 },
    ];
    const session = new Map([["esp_apps", 2160], ["device_prep", 150], ["unattributed", 900]]);
    expect(sessionSegmentStandout(session, own)).toEqual({ segmentKey: "esp_apps", sessionSeconds: 2160, ownMedianSeconds: 1110 });
    expect(sessionSegmentStandout(new Map([["esp_apps", 1300]]), own)).toBeNull();
  });
});
