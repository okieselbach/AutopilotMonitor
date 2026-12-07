import { describe, it, expect } from "vitest";
import { summarizeTlsInspection } from "../useTlsInspectionNotice";
import type { TlsInspectionResponse } from "@/lib/generated/wire-types.generated";

const body = (recentDeviceCount: number, deviceCount = recentDeviceCount): TlsInspectionResponse => ({
  success: true,
  issuers: [],
  deviceCount,
  recentDeviceCount,
  recentWindowDays: 7,
  totalRawReports: deviceCount,
  dataQualityNotice: "unverified",
});

describe("summarizeTlsInspection", () => {
  it("shows the notice while a device reported within the window", () => {
    expect(summarizeTlsInspection(body(3))).toEqual({ devices: 3, windowDays: 7 });
  });

  it("hides it once the reports are older than the window, even while the list still has them", () => {
    expect(summarizeTlsInspection(body(0, 4))).toBeNull();
  });
});
