/**
 * The two lines of the session list's Started cell: the clock time, and the day as "Today",
 * "Yesterday" or the locale's date. Calendar days are compared in the browser's time zone, the same
 * zone the time is printed in.
 */
export function startedLabel(startedAt: string, now: Date = new Date()): { time: string; day: string } {
  const started = new Date(startedAt);
  const time = started.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  const dayStart = (d: Date) => new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime();
  // Rounded: a day with a daylight-saving switch is 23 or 25 hours long.
  const daysAgo = Math.round((dayStart(now) - dayStart(started)) / 86_400_000);
  const day = daysAgo === 0 ? "Today" : daysAgo === 1 ? "Yesterday" : started.toLocaleDateString();
  return { time, day };
}
