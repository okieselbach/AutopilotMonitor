import { describe, expect, it } from "vitest";
import { readPendingDeletions, writePendingDeletions } from "../pendingDeletionStore";

const SESSION_A = "22222222-2222-2222-2222-222222222222";
const SESSION_B = "33333333-3333-3333-3333-333333333333";
const TENANT = "11111111-1111-1111-1111-111111111111";
const OTHER_TENANT = "44444444-4444-4444-4444-444444444444";

/** A tab's storage with the three calls the store uses. */
function fakeStorage() {
  const items = new Map<string, string>();
  return {
    items,
    getItem: (key: string) => items.get(key) ?? null,
    setItem: (key: string, value: string) => void items.set(key, value),
    removeItem: (key: string) => void items.delete(key),
  };
}

/** The one value the store wrote; fails when it used no key or more than one. */
function storedValue(storage: ReturnType<typeof fakeStorage>): string {
  expect(storage.items.size).toBe(1);
  return Array.from(storage.items.values())[0];
}

/** A storage that holds `raw` under whatever key the store asks for. */
const holding = (raw: string) => ({ getItem: () => raw, setItem: () => {}, removeItem: () => {} });

describe("pending deletions of a tab", () => {
  it("come back as they were written", () => {
    const storage = fakeStorage();
    const entries = [
      { sessionId: SESSION_A, tenantId: TENANT },
      { sessionId: SESSION_B, tenantId: OTHER_TENANT },
    ];
    writePendingDeletions(entries, storage);
    expect(readPendingDeletions(storage)).toEqual(entries);
  });

  it("store the two ids of an entry and nothing else", () => {
    const storage = fakeStorage();
    writePendingDeletions([{ sessionId: SESSION_A, tenantId: TENANT, deviceName: "PC-1" } as never], storage);
    expect(JSON.parse(storedValue(storage))).toEqual([{ sessionId: SESSION_A, tenantId: TENANT }]);
  });

  it("leave nothing behind once the last one is gone", () => {
    const storage = fakeStorage();
    writePendingDeletions([{ sessionId: SESSION_A, tenantId: TENANT }], storage);
    writePendingDeletions([], storage);
    expect(storage.items.size).toBe(0);
    expect(readPendingDeletions(storage)).toEqual([]);
  });

  it.each([
    ["no JSON", "{not json"],
    ["an object instead of a list", JSON.stringify({ sessionId: SESSION_A, tenantId: TENANT })],
    ["a text", JSON.stringify("pending")],
    ["null", "null"],
  ])("count %s as nothing stored", (_name, raw) => {
    expect(readPendingDeletions(holding(raw))).toEqual([]);
  });

  it("drop what is no pair of ids and keep the rest", () => {
    const raw = JSON.stringify([
      null,
      "text",
      { sessionId: SESSION_A },
      { tenantId: TENANT },
      { sessionId: 7, tenantId: TENANT },
      { sessionId: SESSION_A, tenantId: 7 },
      { sessionId: "../admin", tenantId: TENANT },
      { sessionId: SESSION_A, tenantId: "?tenantId=x" },
      { sessionId: SESSION_B, tenantId: TENANT },
    ]);
    expect(readPendingDeletions(holding(raw))).toEqual([{ sessionId: SESSION_B, tenantId: TENANT }]);
  });

  it("keep one entry per session, the first one", () => {
    const raw = JSON.stringify([
      { sessionId: SESSION_A, tenantId: TENANT },
      { sessionId: SESSION_A, tenantId: OTHER_TENANT },
    ]);
    expect(readPendingDeletions(holding(raw))).toEqual([{ sessionId: SESSION_A, tenantId: TENANT }]);
  });

  it("survive a storage that refuses to be read or written", () => {
    const refusing = {
      getItem: () => { throw new Error("blocked"); },
      setItem: () => { throw new Error("full"); },
      removeItem: () => { throw new Error("blocked"); },
    };
    expect(readPendingDeletions(refusing)).toEqual([]);
    expect(() => writePendingDeletions([{ sessionId: SESSION_A, tenantId: TENANT }], refusing)).not.toThrow();
    expect(() => writePendingDeletions([], refusing)).not.toThrow();
  });

  it("are empty where there is no tab storage at all (prerender)", () => {
    // The test runs without a window, as the prerender does.
    expect(typeof window).toBe("undefined");
    expect(readPendingDeletions()).toEqual([]);
    expect(() => writePendingDeletions([{ sessionId: SESSION_A, tenantId: TENANT }])).not.toThrow();
    expect(readPendingDeletions(null)).toEqual([]);
    expect(() => writePendingDeletions([{ sessionId: SESSION_A, tenantId: TENANT }], null)).not.toThrow();
  });
});
