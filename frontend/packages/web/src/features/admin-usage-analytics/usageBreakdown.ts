import { t } from '../../i18n';
/**
 * The arithmetic behind the usage tables and charts: sorting, shares of a total, the average cost per session, top N plus "Other",
 * and the aggregation of daily buckets into weeks. Pure functions, so the screens only format and draw.
 */

export type SortDirection = 'asc' | 'desc';

/** A value a column sorts by; null or undefined always sorts last, in either direction. */
export type SortValue = string | number | null | undefined;

/** Sorts a copy of `rows` by `value`; a tie keeps the order the rows came in. */
export function sortRows<T>(rows: readonly T[], value: (row: T) => SortValue, direction: SortDirection): T[] {
  const sign = direction === 'asc' ? 1 : -1;
  return rows
    .map((row, index) => ({ row, index, key: value(row) }))
    .sort((a, b) => {
      const aMissing = a.key == null;
      const bMissing = b.key == null;
      if (aMissing || bMissing) return aMissing === bMissing ? a.index - b.index : aMissing ? 1 : -1;
      const order = typeof a.key === 'string' || typeof b.key === 'string'
        ? String(a.key).localeCompare(String(b.key), undefined, { sensitivity: 'base', numeric: true })
        : (a.key as number) - (b.key as number);
      return order !== 0 ? sign * order : a.index - b.index;
    })
    .map((entry) => entry.row);
}

/** `part` as a fraction of `total` between 0 and 1; 0 when the total is zero or not a number. */
export function shareOf(part: number, total: number): number {
  if (!Number.isFinite(part) || !Number.isFinite(total) || total <= 0) return 0;
  return Math.min(1, Math.max(0, part / total));
}

/** The average cost of one session; null when there is no session to divide by. */
export function averagePerSession(cost: number, sessions: number): number | null {
  return sessions > 0 && Number.isFinite(cost) ? cost / sessions : null;
}

export interface RankedItem {
  key: string;
  label: string;
  value: number;
  /** The row is the sum of the entries that did not make the top N. */
  other?: boolean;
}

/**
 * The `limit` largest items by value and, when more exist, one "Other" item that sums the rest. Items with no value are dropped
 * first, so a list of mostly idle entries does not fill the chart with empty rows.
 */
export function topWithOther(items: readonly RankedItem[], limit: number, otherLabel = t('Other')): RankedItem[] {
  const positive = items.filter((item) => item.value > 0).sort((a, b) => b.value - a.value);
  if (positive.length <= limit) return positive;
  const head = positive.slice(0, limit);
  const rest = positive.slice(limit);
  return [...head, { key: '__other__', label: otherLabel, value: rest.reduce((sum, item) => sum + item.value, 0), other: true }];
}

/** The cost per provider and model, chat, embedding and media generation alike, so the items add up to the total spend. */
/**
 * The name of a model as a person says it ("Claude Opus 4.1", "Gemini 2.5 Flash"), short enough for a phone. A model of
 * another family keeps its provider and id; with no model named, the provider is all that is known.
 */
export function readableModelName(provider: string, modelId: string): string {
  const id = modelId.trim();
  if (!id || id.toLowerCase() === 'unknown') {
    return provider ? t('{provider} (model not named)', { provider: providerName(provider) }) : t('Unknown model');
  }
  const claude = /^claude-(opus|sonnet|haiku|fable)-(\d+)(?:-(\d{1,2}))?(?:-\d{8})?$/i.exec(id);
  if (claude) return `Claude ${capital(claude[1])} ${claude[3] ? `${claude[2]}.${claude[3]}` : claude[2]}`;
  if (/^gemini-/i.test(id)) return id.split('-').map(capital).join(' ');
  return [provider, id].filter(Boolean).join(' / ');
}

const capital = (word: string) => word.charAt(0).toUpperCase() + word.slice(1);

const providerName = (provider: string) => (/gemini|google/i.test(provider) ? 'Gemini' : /anthropic/i.test(provider) ? 'Claude' : provider);

export function modelSpendItems(report: {
  byModel: readonly { provider: string; modelId: string; totalCost: number }[];
  byGeneration?: readonly { provider: string; modelId?: string | null; cost: number }[];
}): RankedItem[] {
  const items = new Map<string, RankedItem>();
  const add = (provider: string, modelId: string, cost: number) => {
    const key = `${provider}|${modelId}`;
    const known = items.get(key);
    if (known) known.value += cost;
    else items.set(key, { key, label: readableModelName(provider, modelId), value: cost });
  };
  for (const row of report.byModel) add(row.provider, row.modelId, row.totalCost);
  for (const row of report.byGeneration ?? []) add(row.provider, row.modelId || t('unknown'), row.cost);
  return [...items.values()];
}

export interface CostPoint {
  /** First day (YYYY-MM-DD) of the range the day or week covers. */
  date: string;
  /** Last day (YYYY-MM-DD) the point covers; equals `date` for a day. */
  endDate: string;
  cost: number;
  tokens: number;
  sessions: number;
}

export type CostGranularity = 'day' | 'week';

/** Up to this many days the chart has one bar per day; beyond it one per week, so 90 days stay 13 readable bars. */
export const MAX_DAILY_POINTS = 45;

const DAY_MS = 86_400_000;
const parseDay = (value: string): number => Date.parse(`${value}T00:00:00Z`);
const formatDay = (ms: number): string => new Date(ms).toISOString().slice(0, 10);

/** The Monday on or before `ms` (UTC). */
const mondayOf = (ms: number): number => {
  const weekday = (new Date(ms).getUTCDay() + 6) % 7;
  return ms - weekday * DAY_MS;
};

interface DailyLike { date: string; totalCost: number; totalTokens: number; sessionCount: number }

/**
 * The chart points of a report: every day of the range (a day with no usage is a zero, so the time axis is continuous), summed
 * per week when the range has more than {@link MAX_DAILY_POINTS} days. `since` and `until` widen the span to the requested range.
 */
export function buildCostSeries(
  buckets: readonly DailyLike[],
  range?: { since?: string | null; until?: string | null },
): { points: CostPoint[]; granularity: CostGranularity } {
  const valid = buckets.filter((bucket) => Number.isFinite(parseDay(bucket.date)));
  if (valid.length === 0) return { points: [], granularity: 'day' };
  const byDay = new Map<number, DailyLike>();
  for (const bucket of valid) {
    const key = parseDay(bucket.date);
    const existing = byDay.get(key);
    byDay.set(key, existing
      ? { ...existing, totalCost: existing.totalCost + bucket.totalCost, totalTokens: existing.totalTokens + bucket.totalTokens, sessionCount: existing.sessionCount + bucket.sessionCount }
      : bucket);
  }
  const keys = [...byDay.keys()];
  let first = Math.min(...keys);
  let last = Math.max(...keys);
  const since = range?.since ? parseDay(range.since.slice(0, 10)) : NaN;
  const until = range?.until ? parseDay(range.until.slice(0, 10)) : NaN;
  if (Number.isFinite(since)) first = Math.min(first, since);
  if (Number.isFinite(until)) last = Math.max(last, until);
  // A range of years would make thousands of bars: never widen past a year, keep the data itself.
  if (last - first > 366 * DAY_MS) { first = Math.min(...keys); last = Math.max(...keys); }

  const days: CostPoint[] = [];
  for (let day = first; day <= last; day += DAY_MS) {
    const bucket = byDay.get(day);
    days.push({ date: formatDay(day), endDate: formatDay(day), cost: bucket?.totalCost ?? 0, tokens: bucket?.totalTokens ?? 0, sessions: bucket?.sessionCount ?? 0 });
  }
  if (days.length <= MAX_DAILY_POINTS) return { points: days, granularity: 'day' };

  const weeks = new Map<number, CostPoint>();
  for (const point of days) {
    const start = mondayOf(parseDay(point.date));
    // A week cut by the start of the range is named by its first day in the range, not by a Monday before it.
    const week = weeks.get(start) ?? { date: point.date, endDate: point.date, cost: 0, tokens: 0, sessions: 0 };
    week.cost += point.cost;
    week.tokens += point.tokens;
    week.sessions += point.sessions;
    week.endDate = point.date;
    weeks.set(start, week);
  }
  return { points: [...weeks.values()], granularity: 'week' };
}

/** "Nice" tick values from 0 to the top of the axis: `count` steps of a round size (1, 2 or 5 times a power of ten). */
export function niceTicks(max: number, count = 4): number[] {
  if (!Number.isFinite(max) || max <= 0) return [0, 1];
  const rough = max / count;
  const exponent = Math.floor(Math.log10(rough));
  const base = 10 ** exponent;
  const fraction = rough / base;
  const step = (fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10) * base;
  const ticks: number[] = [];
  const precision = Math.max(0, -exponent + 1);
  for (let index = 0; index * step < max + step * 0.999; index += 1) ticks.push(Number((index * step).toFixed(precision)));
  return ticks;
}
