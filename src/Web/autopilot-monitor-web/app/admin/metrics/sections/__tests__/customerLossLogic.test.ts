import { describe, expect, it } from "vitest";
import { customerLoss, OFFBOARDINGS_RECORDED_FROM } from "../customerLossLogic";

const NOW = Date.parse("2026-08-20T10:00:00Z");
const WINDOW_START = "2026-07-22";

const offboarding = (tenantId: string, offboardedAt: string, enrolled = false) => ({ tenantId, offboardedAt, enrolled });
const tenant = (tenantId: string, onboardedAt: string | null, domainName: string | null = "contoso.example") => ({
  tenantId,
  onboardedAt,
  domainName,
});

describe("customerLoss", () => {
  it("lists every month since the trail began, empty ones included", () => {
    const loss = customerLoss([], [], WINDOW_START, NOW);
    expect(loss.months.map((m) => m.key)).toEqual(["2026-05-01", "2026-06-01", "2026-07-01", "2026-08-01"]);
    expect(OFFBOARDINGS_RECORDED_FROM.slice(0, 7)).toBe("2026-05");
    expect(loss).toMatchObject({ total: 0, windowCount: 0, neverEnrolled: 0, cameBack: 0, everSignedUp: 0, sharePercent: 0 });
  });

  it("puts each lost tenant into its UTC month, oldest first", () => {
    const loss = customerLoss(
      [
        offboarding("c", "2026-08-01T00:00:00Z", true),
        offboarding("b", "2026-06-30T23:59:59Z", true),
        offboarding("a", "2026-06-02T08:00:00Z"),
      ],
      [],
      WINDOW_START,
      NOW,
    );
    expect(loss.months.map((m) => [m.key, m.count, m.enrolled])).toEqual([
      ["2026-05-01", 0, 0],
      ["2026-06-01", 2, 1],
      ["2026-07-01", 0, 0],
      ["2026-08-01", 1, 1],
    ]);
    expect(loss.months[1].lost.map((r) => r.tenantId)).toEqual(["a", "b"]);
    expect(loss.neverEnrolled).toBe(1);
  });

  it("counts a tenant that signed up again as back, not as lost", () => {
    const loss = customerLoss(
      [offboarding("AAAA", "2026-06-02T08:00:00Z"), offboarding("b", "2026-06-03T08:00:00Z")],
      [tenant("aaaa", "2026-06-05T08:00:00Z"), tenant("c", "2026-03-01T08:00:00Z")],
      WINDOW_START,
      NOW,
    );
    expect(loss).toMatchObject({ total: 1, cameBack: 1, everSignedUp: 3 });
    expect(loss.sharePercent).toBeCloseTo(100 / 3);
  });

  it("does not take a row without a domain for a return", () => {
    const loss = customerLoss(
      [offboarding("a", "2026-06-02T08:00:00Z")],
      [tenant("a", "2026-06-05T08:00:00Z", null)],
      WINDOW_START,
      NOW,
    );
    expect(loss).toMatchObject({ total: 1, cameBack: 0, everSignedUp: 1 });
  });

  it("counts a tenant once, by its latest offboarding", () => {
    const loss = customerLoss(
      [offboarding("a", "2026-08-10T08:00:00Z", true), offboarding("a", "2026-06-02T08:00:00Z")],
      [],
      WINDOW_START,
      NOW,
    );
    expect(loss).toMatchObject({ total: 1, windowCount: 1, neverEnrolled: 0 });
    expect(loss.months.map((m) => m.count)).toEqual([0, 0, 0, 1]);
  });

  it("counts a tenant whose old row is still there as lost, and only once", () => {
    const loss = customerLoss(
      [offboarding("a", "2026-08-10T08:00:00Z")],
      [tenant("a", "2026-04-01T08:00:00Z")],
      WINDOW_START,
      NOW,
    );
    expect(loss).toMatchObject({ total: 1, cameBack: 0, everSignedUp: 1, sharePercent: 100 });
  });

  it("starts the window count at the window's first day", () => {
    const loss = customerLoss(
      [offboarding("a", "2026-07-21T23:59:59Z"), offboarding("b", "2026-07-22T00:00:00Z")],
      [],
      WINDOW_START,
      NOW,
    );
    expect(loss).toMatchObject({ total: 2, windowCount: 1 });
  });

  it("keeps an offboarding from next month when the browser clock is behind", () => {
    const loss = customerLoss([offboarding("a", "2026-09-01T00:00:05Z")], [], WINDOW_START, Date.parse("2026-08-31T23:59:58Z"));
    expect(loss.months.at(-1)).toMatchObject({ key: "2026-09-01", count: 1 });
  });

  it("skips an offboarding without a readable time", () => {
    expect(customerLoss([offboarding("a", "")], [], WINDOW_START, NOW).total).toBe(0);
  });
});
