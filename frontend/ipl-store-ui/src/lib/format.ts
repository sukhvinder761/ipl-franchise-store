/** One formatter for every rupee amount in the app: ₹1,999.00 (Indian digit grouping, always two decimals). */
const inrFormatter = new Intl.NumberFormat('en-IN', { style: 'currency', currency: 'INR', minimumFractionDigits: 2, maximumFractionDigits: 2 });
export const formatInr = (amount: number): string => inrFormatter.format(amount);

export const DEFAULT_TIME_ZONE = 'Asia/Kolkata';

/** Timestamps are stored in UTC and shown in the shopper's zone (IST by default). */
export function formatDateTime(utcIso: string, timeZone = DEFAULT_TIME_ZONE): string {
  // dateStyle/timeStyle cannot be combined with timeZoneName, so the fields are listed explicitly.
  return new Intl.DateTimeFormat('en-IN', {
    day: 'numeric', month: 'short', year: 'numeric', hour: 'numeric', minute: '2-digit', hour12: true, timeZone, timeZoneName: 'short',
  }).format(new Date(utcIso));
}

/** IST is UTC+05:30 with no daylight saving, so a fixed offset is exact. */
const IST_OFFSET_MINUTES = 330;

/**
 * Converts a calendar date picked in IST (yyyy-mm-dd) to the UTC instant at the start or end of that IST day.
 * Example: 2026-04-01 (IST) starts at 2026-03-31T18:30:00.000Z.
 */
export function istDayToUtc(date: string, edge: 'start' | 'end'): string {
  const [y, m, d] = date.split('-').map(Number);
  const midnightUtc = Date.UTC(y, m - 1, d) - IST_OFFSET_MINUTES * 60_000;
  return new Date(edge === 'start' ? midnightUtc : midnightUtc + 86_400_000 - 1).toISOString();
}
