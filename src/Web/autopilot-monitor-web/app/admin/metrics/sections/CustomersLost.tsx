"use client";

import { useMemo, useState } from "react";
import dynamic from "next/dynamic";
import Link from "next/link";
import { chartColors } from "@/components/charts/chartTheme";
import type { OffboardedTenantItem, TenantConfiguration } from "@/lib/generated/wire-types.generated";
import { formatDayKey } from "../lib/format";
import { customerLoss, OFFBOARDINGS_RECORDED_FROM, type LossMonth } from "./customerLossLogic";
import { SelectedColumnHeader } from "./listParts";

// Loaded on demand like the charts of SectionCustomers: SectionClient imports every metrics section statically.
const AppBarChart = dynamic(() => import("@/components/charts/AppBarChart"), {
  ssr: false,
  loading: () => <div className="flex h-56 items-center justify-center text-sm text-gray-400">Loading chart…</div>,
});

const MONTH_TICK: Intl.DateTimeFormatOptions = { month: "short", year: "2-digit" };
const MONTH_TITLE: Intl.DateTimeFormatOptions = { month: "long", year: "numeric" };

/** Offboarded tenants by month over all time; the page's window only moves the "in the last … days" figure. */
export function CustomersLost({
  offboardings,
  error,
  tenants,
  windowStartKey,
  days,
  nowMs,
}: {
  offboardings: OffboardedTenantItem[] | null;
  error: string | null;
  tenants: TenantConfiguration[];
  windowStartKey: string;
  days: number;
  nowMs: number;
}) {
  const [selectedKey, setSelectedKey] = useState<string | null>(null);
  const loss = useMemo(
    () => (offboardings ? customerLoss(offboardings, tenants, windowStartKey, nowMs) : null),
    [offboardings, tenants, windowStartKey, nowMs],
  );
  const selectedMonth = loss?.months.find((m) => m.key === selectedKey && m.count > 0) ?? null;

  const toggleMonth = (row: Record<string, unknown>) => {
    const key = row.key;
    if (typeof key !== "string" || !row.count) return;
    setSelectedKey((current) => (current === key ? null : key));
  };

  return (
    <div className="bg-white shadow rounded-lg p-6">
      <div className="flex flex-wrap items-baseline justify-between gap-x-3 gap-y-1">
        <h3 className="text-sm font-medium text-gray-500">Customers lost</h3>
        <span className="text-xs text-gray-500">Offboarded tenants · all time</span>
      </div>
      {error && <p className="mt-3 text-sm text-red-700">{error}</p>}
      {loss && (
        <>
          <div className="mt-1 flex flex-wrap items-baseline gap-x-2">
            <span className="text-3xl font-semibold text-gray-900 tabular-nums">{loss.total.toLocaleString()}</span>
            <span className="text-sm text-gray-500">
              {`since ${formatDayKey(OFFBOARDINGS_RECORDED_FROM, MONTH_TITLE)} · ${loss.windowCount.toLocaleString()} ${days === 1 ? "today" : `in the last ${days} days`}`}
            </span>
          </div>
          <div className="mt-4">
            <AppBarChart
              data={loss.months.map(({ key, count, enrolled }) => ({ key, count, enrolled }))}
              categoryKey="key"
              valueKey="count"
              height={220}
              barColor={(row) => (selectedMonth == null || row.key === selectedMonth.key ? chartColors.danger : chartColors.muted)}
              formatCategory={(key) => formatDayKey(key, MONTH_TICK)}
              renderTooltip={(row) => <MonthTooltip row={row} />}
              onCategoryClick={toggleMonth}
              integerTicks
            />
          </div>
          {selectedMonth && <LostInMonth month={selectedMonth} onClose={() => setSelectedKey(null)} />}
          <dl className="mt-4 grid grid-cols-1 gap-4 border-t border-gray-100 pt-4 sm:grid-cols-3">
            <LossFigure
              label="Never enrolled a device"
              value={loss.neverEnrolled.toLocaleString()}
              hint={`of ${loss.total.toLocaleString()} lost`}
            />
            <LossFigure
              label="Share of all customers"
              value={`${loss.sharePercent.toLocaleString(undefined, { maximumFractionDigits: 1 })}%`}
              hint={`${loss.total.toLocaleString()} of ${loss.everSignedUp.toLocaleString()} ever signed up`}
            />
            <LossFigure
              label="Came back"
              value={loss.cameBack.toLocaleString()}
              hint="offboarded, then signed up again; not counted as lost"
            />
          </dl>
          <p className="mt-4 text-xs text-gray-500">
            Counts offboarded tenants only. Customers who just stop enrolling are listed as dormant under{" "}
            <Link href="/admin/metrics/tenant-activity" className="text-green-700 hover:underline">
              Tenant Activity
            </Link>
            .
          </p>
        </>
      )}
    </div>
  );
}

function MonthTooltip({ row }: { row: Record<string, unknown> }) {
  return (
    <div className="space-y-1">
      <p className="font-medium">{formatDayKey(String(row.key), MONTH_TITLE)}</p>
      <p className="flex justify-between gap-4">
        <span>Customers lost</span>
        <span className="font-semibold tabular-nums">{String(row.count)}</span>
      </p>
      <p className="flex justify-between gap-4">
        <span>Had enrolled devices</span>
        <span className="font-semibold tabular-nums">{String(row.enrolled)}</span>
      </p>
    </div>
  );
}

function LostInMonth({ month, onClose }: { month: LossMonth<OffboardedTenantItem>; onClose: () => void }) {
  return (
    <div className="mt-4 border-t border-gray-100 pt-4">
      <SelectedColumnHeader
        title={formatDayKey(month.key, MONTH_TITLE)}
        summary={month.count === 1 ? "1 customer lost" : `${month.count} customers lost`}
        onClose={onClose}
      />
      <ul className="divide-y divide-gray-100">
        {month.lost.map((tenant) => (
          <li key={tenant.tenantId} className="flex items-center gap-3 py-1.5 text-sm">
            <span className="w-16 shrink-0 text-xs text-gray-500 tabular-nums">{formatDayKey(tenant.offboardedAt.slice(0, 10))}</span>
            <span title={tenant.tenantId} className="min-w-0 truncate text-gray-900">
              {tenant.domainName || tenant.tenantId}
            </span>
            <span
              title="Sessions stored when the tenant was offboarded"
              className="ml-auto shrink-0 text-xs text-gray-500 tabular-nums"
            >
              {storedSessions(tenant)}
            </span>
          </li>
        ))}
      </ul>
    </div>
  );
}

function storedSessions({ enrolled, sessions }: OffboardedTenantItem): string {
  if (!enrolled) return "never enrolled";
  if (sessions === 0) return "no sessions left";
  return sessions === 1 ? "1 session" : `${sessions.toLocaleString()} sessions`;
}

function LossFigure({ label, value, hint }: { label: string; value: string; hint: string }) {
  return (
    <div>
      <dt className="text-xs text-gray-500">{label}</dt>
      <dd className="mt-0.5 text-xl font-semibold text-gray-900 tabular-nums">{value}</dd>
      <dd className="text-xs text-gray-500">{hint}</dd>
    </div>
  );
}
