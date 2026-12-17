import { describe, expect, it } from "vitest";
import { realmJoinNotStartedText } from "../realmJoinNotStarted";

describe("realmJoinNotStartedText", () => {
  it("names the sessions from 3 on", () => {
    expect(realmJoinNotStartedText(9, 145)).toBe("RealmJoin did not start in 9 of 145 sessions with RealmJoin. Each one waited up to 60 minutes.");
    expect(realmJoinNotStartedText(3, 3)).toBe("RealmJoin did not start in 3 of 3 sessions with RealmJoin. Each one waited up to 60 minutes.");
  });

  it("stays quiet below 3, without the counts, and for counts that contradict each other", () => {
    expect(realmJoinNotStartedText(2, 145)).toBeNull();
    expect(realmJoinNotStartedText(0, 0)).toBeNull();
    expect(realmJoinNotStartedText(undefined, 145)).toBeNull();
    expect(realmJoinNotStartedText(4, undefined)).toBeNull();
    expect(realmJoinNotStartedText(5, 4)).toBeNull();
  });
});
