import { describe, expect, it } from "vitest";
import { PEER_BENCHMARK_CHOICES, peerBenchmarkParticipation } from "../peerBenchmarkParticipation";

describe("peerBenchmarkParticipation", () => {
  it("reads the choice from the two flags; the exclusion wins when both are set", () => {
    expect(peerBenchmarkParticipation({})).toBe("takes_part");
    expect(peerBenchmarkParticipation({ peerBenchmarkExcluded: false, peerBenchmarkViewOnly: false })).toBe("takes_part");
    expect(peerBenchmarkParticipation({ peerBenchmarkViewOnly: true })).toBe("view_only");
    expect(peerBenchmarkParticipation({ peerBenchmarkExcluded: true })).toBe("excluded");
    expect(peerBenchmarkParticipation({ peerBenchmarkExcluded: true, peerBenchmarkViewOnly: true })).toBe("excluded");
  });

  it("saves each choice as the flags that read back as it, never both set", () => {
    expect(PEER_BENCHMARK_CHOICES.map((c) => c.value)).toEqual(["takes_part", "view_only", "excluded"]);
    for (const choice of PEER_BENCHMARK_CHOICES) {
      expect(peerBenchmarkParticipation(choice.flags)).toBe(choice.value);
      expect(choice.flags.peerBenchmarkExcluded && choice.flags.peerBenchmarkViewOnly).toBe(false);
    }
  });
});
