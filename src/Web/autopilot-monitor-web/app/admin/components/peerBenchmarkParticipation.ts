import type { TenantConfiguration } from "@/lib/generated/wire-types.generated";

/** How a tenant takes part in the peer benchmark: two stored flags, one choice in the tenant editor. */
export type PeerBenchmarkParticipation = "takes_part" | "view_only" | "excluded";

type ParticipationFlags = Pick<TenantConfiguration, "peerBenchmarkExcluded" | "peerBenchmarkViewOnly">;

/** The choice the flags make. The exclusion wins when both are set, as in the backend. */
export function peerBenchmarkParticipation(flags: Partial<ParticipationFlags>): PeerBenchmarkParticipation {
  if (flags.peerBenchmarkExcluded) return "excluded";
  return flags.peerBenchmarkViewOnly ? "view_only" : "takes_part";
}

/** The editor's three choices, each with the flags it saves; a choice never leaves both flags set. */
export const PEER_BENCHMARK_CHOICES: readonly {
  value: PeerBenchmarkParticipation;
  label: string;
  description: string;
  flags: ParticipationFlags;
}[] = [
  {
    value: "takes_part",
    label: "Takes part",
    description: "Sees its comparison and counts in other organizations' figures.",
    flags: { peerBenchmarkExcluded: false, peerBenchmarkViewOnly: false },
  },
  {
    value: "view_only",
    label: "View only",
    description: "Sees its comparison, with its virtual machines and over 60 days, and counts in no other organization's figures.",
    flags: { peerBenchmarkExcluded: false, peerBenchmarkViewOnly: true },
  },
  {
    value: "excluded",
    label: "Excluded",
    description: "Sees no comparison and counts in no other organization's figures.",
    flags: { peerBenchmarkExcluded: true, peerBenchmarkViewOnly: false },
  },
];
