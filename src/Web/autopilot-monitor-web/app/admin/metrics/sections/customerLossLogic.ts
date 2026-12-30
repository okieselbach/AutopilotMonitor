/**
 * Offboarded tenants for the "Customers lost" card of the Customers section. Pure — the section passes the offboarding
 * trail, the tenant rows and the clock of its last fetch.
 *
 * Offboarding deletes a tenant's configuration row, so a tenant that has a signup row again, inserted after its latest
 * offboarding, came back and is not lost. A tenant counts once, with its latest offboarding.
 */
import { parseUtcMs } from "@/lib/osUpdateLive";
import { isSignupRow, type SignupRow } from "./customerGrowthLogic";

/** First day of the offboarding trail (yyyy-MM-dd): earlier offboardings left no record. */
export const OFFBOARDINGS_RECORDED_FROM = "2026-05-18";

/** The fields of an offboarding the series reads. */
export interface OffboardingRow {
  tenantId: string;
  offboardedAt: string;
  enrolled: boolean;
}

export interface CurrentTenantRow extends SignupRow {
  tenantId: string;
}

export interface LossMonth<T> {
  /** First day of the UTC month (yyyy-MM-dd). */
  key: string;
  count: number;
  /** How many of them had ever enrolled a device. */
  enrolled: number;
  /** Oldest first. */
  lost: T[];
}

export interface CustomerLoss<T> {
  /** One entry per UTC month from the start of the trail through the current one, empty months included. */
  months: LossMonth<T>[];
  total: number;
  /** Lost on or after the window's first day. */
  windowCount: number;
  neverEnrolled: number;
  /** Tenants that signed up again after their latest offboarding. */
  cameBack: number;
  /** Current customers plus the lost ones. */
  everSignedUp: number;
  /** Lost customers in percent of everSignedUp; 0 while there is no customer at all. */
  sharePercent: number;
}

/** First day of every UTC month between two yyyy-MM-dd days, both months included. */
function monthKeys(fromDay: string, toDay: string): string[] {
  const keys: string[] = [];
  const cursor = new Date(`${fromDay.slice(0, 7)}-01T00:00:00Z`);
  for (;;) {
    const key = cursor.toISOString().slice(0, 10);
    if (key > toDay) return keys;
    keys.push(key);
    cursor.setUTCMonth(cursor.getUTCMonth() + 1);
  }
}

export function customerLoss<T extends OffboardingRow>(
  offboardings: readonly T[],
  tenants: readonly CurrentTenantRow[],
  windowStartKey: string,
  nowMs: number,
): CustomerLoss<T> {
  const signedUp = tenants.filter(isSignupRow);
  const signupMs = new Map(signedUp.map((t) => [t.tenantId.toLowerCase(), parseUtcMs(t.onboardedAt)]));

  const latest = new Map<string, { row: T; atMs: number }>();
  for (const row of offboardings) {
    const atMs = parseUtcMs(row.offboardedAt);
    if (atMs == null) continue;
    const id = row.tenantId.toLowerCase();
    const known = latest.get(id);
    if (!known || atMs > known.atMs) latest.set(id, { row, atMs });
  }

  const lost: { row: T; dayKey: string; atMs: number }[] = [];
  let cameBack = 0;
  for (const [id, { row, atMs }] of latest) {
    const againMs = signupMs.get(id);
    if (againMs != null && againMs > atMs) cameBack++;
    else lost.push({ row, atMs, dayKey: new Date(atMs).toISOString().slice(0, 10) });
  }
  lost.sort((a, b) => a.atMs - b.atMs);

  const todayKey = new Date(nowMs).toISOString().slice(0, 10);
  // A browser clock behind the server must not drop an offboarding made moments ago.
  const lastDay = lost.length > 0 && lost[lost.length - 1].dayKey > todayKey ? lost[lost.length - 1].dayKey : todayKey;
  const firstDay = lost.length > 0 && lost[0].dayKey < OFFBOARDINGS_RECORDED_FROM ? lost[0].dayKey : OFFBOARDINGS_RECORDED_FROM;
  const months = monthKeys(firstDay, lastDay).map((key) => {
    const rows = lost.filter((l) => l.dayKey.slice(0, 7) === key.slice(0, 7)).map((l) => l.row);
    return { key, count: rows.length, enrolled: rows.filter((r) => r.enrolled).length, lost: rows };
  });

  // A tenant whose offboarding is recorded while its old row is still there is lost, not a current customer.
  const lostIds = new Set(lost.map((l) => l.row.tenantId.toLowerCase()));
  const current = signedUp.filter((t) => !lostIds.has(t.tenantId.toLowerCase())).length;
  const everSignedUp = current + lost.length;
  return {
    months,
    total: lost.length,
    windowCount: lost.filter((l) => l.dayKey >= windowStartKey).length,
    neverEnrolled: lost.filter((l) => !l.row.enrolled).length,
    cameBack,
    everSignedUp,
    sharePercent: everSignedUp === 0 ? 0 : (lost.length * 100) / everSignedUp,
  };
}
