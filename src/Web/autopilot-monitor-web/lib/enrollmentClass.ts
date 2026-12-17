import type { SHARED_MANIFEST } from "@/lib/generated/shared-manifests.generated";

/**
 * Display names of the fleet enrollment classes (backend `TimeAttributionCalculator.GetEnrollmentClass`:
 * pre-provisioning → device preparation → self-deploying → user-driven).
 */
export const ENROLLMENT_CLASS_LABELS = {
  user_driven: "User-driven",
  whiteglove: "Pre-provisioning (WhiteGlove)",
  self_deploying: "Self-deploying",
  device_preparation: "Device Preparation (v2)",
} as const;

/** The display name of an enrollment class key; an unknown key shows as itself. */
export function enrollmentClassLabel(enrollmentClass: string): string {
  return (ENROLLMENT_CLASS_LABELS as Record<string, string>)[enrollmentClass] ?? enrollmentClass;
}

/** A comparison group of the peer benchmark (C# PeerBenchmarkGroups). */
export type PeerBenchmarkGroupKey = (typeof SHARED_MANIFEST.peerBenchmarkGroups)[number];

/**
 * Display names of the peer benchmark groups: the enrollment class, with the join type in the
 * name where a class has both (the default, Entra join, carries no tag).
 */
export const PEER_BENCHMARK_GROUP_LABELS: Record<PeerBenchmarkGroupKey, string> = {
  user_driven: "User-driven",
  user_driven_hybrid: "User-driven · Hybrid",
  whiteglove: "Pre-provisioning",
  whiteglove_hybrid: "Pre-provisioning · Hybrid",
  self_deploying: "Self-deploying",
  device_preparation: "Device Preparation",
  cloud_pc: "Cloud PC",
};

/** The display name of a peer benchmark group key; an unknown key shows as itself. */
export function peerBenchmarkGroupLabel(group: string): string {
  return (PEER_BENCHMARK_GROUP_LABELS as Record<string, string>)[group] ?? group;
}
