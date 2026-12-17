/** RealmJoin installs after everything else is done (a key of the backend `TimeAttributionSegments`). */
export const REALMJOIN_SEGMENT = "realmjoin";

/** Everything else is done and RealmJoin has not begun (a key of the backend `TimeAttributionSegments`). */
export const WAITING_FOR_REALMJOIN_SEGMENT = "waiting_for_realmjoin";

/** Time-attribution segments in display order, with label and bar colour (session lane and fleet panel). */
export const TIME_ATTRIBUTION_SEGMENTS: { key: string; label: string; color: string }[] = [
  { key: "device_prep", label: "Device preparation", color: "bg-slate-400" },
  { key: "esp_apps", label: "Apps (ESP)", color: "bg-blue-500" },
  { key: "os_update", label: "Windows Update", color: "bg-cyan-500" },
  { key: "awaiting_sign_in", label: "Waiting for sign-in", color: "bg-sky-200" },
  { key: "identity_hello", label: "Identity & Hello", color: "bg-violet-500" },
  { key: "user_esp", label: "User ESP", color: "bg-indigo-400" },
  { key: "desktop_handoff", label: "Desktop handoff", color: "bg-emerald-500" },
  // Both come after every other segment in time: they start only once Windows setup is done.
  { key: WAITING_FOR_REALMJOIN_SEGMENT, label: "Waiting for RealmJoin", color: "bg-orange-200" },
  { key: REALMJOIN_SEGMENT, label: "RealmJoin", color: "bg-orange-400" },
  { key: "unattributed", label: "Unattributed", color: "bg-gray-300" },
];

/** The display label of a segment key; an unknown key shows as itself. */
export function timeAttributionSegmentLabel(segmentKey: string): string {
  return TIME_ATTRIBUTION_SEGMENTS.find(s => s.key === segmentKey)?.label ?? segmentKey;
}
