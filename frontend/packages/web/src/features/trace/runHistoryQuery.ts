import dayjs from 'dayjs';
import { interfaceRelativeTimeFormat } from '../../utils/formatting';
import { getLanguage, msg, t } from '../../i18n';

/** The run states the API filters by, in lifecycle order. */
export const RUN_STATES = [
  'Created', 'Queued', 'Running', 'WaitingForApproval', 'WaitingForInput', 'Completed', 'Failed', 'Cancelled', 'TimedOut', 'Capped',
] as const;

export const RUN_STATE_LABELS: Readonly<Record<string, string>> = {
  WaitingForApproval: msg('Awaiting approval'),
  WaitingForInput: msg('Awaiting answer'),
  TimedOut: msg('Timed out'),
  Capped: msg('Capped'),
};

export const RUN_STATE_TONES = {
  Created: 'neutral',
  Queued: 'info',
  Running: 'info',
  WaitingForApproval: 'warning',
  WaitingForInput: 'warning',
  Completed: 'success',
  Failed: 'error',
  Cancelled: 'neutral',
  TimedOut: 'error',
  Capped: 'warning',
} as const;

export type RunSort = 'created_desc' | 'created_asc' | 'duration_desc';
export type RunPeriod = '' | '1h' | '24h' | '7d' | '30d' | 'custom';

export const RUN_SORT_LABELS: Readonly<Record<RunSort, string>> = {
  created_desc: msg('Newest first'),
  created_asc: msg('Oldest first'),
  duration_desc: msg('Longest first'),
};

export const RUN_PERIOD_LABELS: Readonly<Record<Exclude<RunPeriod, ''>, string>> = {
  '1h': msg('Last hour'),
  '24h': msg('Last 24 hours'),
  '7d': msg('Last 7 days'),
  '30d': msg('Last 30 days'),
  custom: msg('Custom range'),
};

const PERIOD_MILLISECONDS: Readonly<Record<Exclude<RunPeriod, '' | 'custom'>, number>> = {
  '1h': 60 * 60 * 1000,
  '24h': 24 * 60 * 60 * 1000,
  '7d': 7 * 24 * 60 * 60 * 1000,
  '30d': 30 * 24 * 60 * 60 * 1000,
};

/** Every filter of the run history screen. The URL query holds exactly these. */
export interface RunHistoryFilters {
  /** Text of the search box (the first 200 characters of the message are searched). */
  q: string;
  agentId: string;
  /** An agent by the name stored on its runs (the API's `agentName`); the Agent select uses the id. */
  agentName: string;
  /** Administrator view only. */
  userId: string;
  states: string[];
  period: RunPeriod;
  /** `YYYY-MM-DD`, only for the custom range (inclusive days in the browser time zone). */
  from: string;
  to: string;
  provider: string;
  model: string;
  hideDelegated: boolean;
  sort: RunSort;
  sessionId: string;
}

export const EMPTY_RUN_FILTERS: RunHistoryFilters = {
  q: '', agentId: '', agentName: '', userId: '', states: [], period: '', from: '', to: '',
  provider: '', model: '', hideDelegated: true, sort: 'created_desc', sessionId: '',
};

const SORTS: readonly string[] = ['created_desc', 'created_asc', 'duration_desc'];
const PERIODS: readonly string[] = ['1h', '24h', '7d', '30d', 'custom'];
const DAY = /^\d{4}-\d{2}-\d{2}$/;

/** Reads the filters from a URL query string; unknown or malformed values are dropped. */
export function parseRunFilters(search: string): RunHistoryFilters {
  const params = new URLSearchParams(search);
  const text = (key: string) => params.get(key)?.trim() ?? '';
  const states = text('state').split(',').map((value) => value.trim())
    .filter((value) => (RUN_STATES as readonly string[]).includes(value));
  const period = PERIODS.includes(text('period')) ? text('period') as RunPeriod : '';
  const from = DAY.test(text('from')) ? text('from') : '';
  const to = DAY.test(text('to')) ? text('to') : '';
  const sort = SORTS.includes(text('sort')) ? text('sort') as RunSort : 'created_desc';
  return {
    q: params.get('q') ?? '',
    agentId: text('agent'),
    agentName: text('agentName'),
    userId: text('user'),
    states: Array.from(new Set(states)),
    // A custom range without a day is no filter.
    period: period === 'custom' && !from && !to ? '' : period,
    from: period === 'custom' ? from : '',
    to: period === 'custom' ? to : '',
    provider: text('provider'),
    model: text('model'),
    hideDelegated: text('delegated') !== '1',
    sort,
    sessionId: text('session'),
  };
}

/** The URL query that holds the filters; defaults are left out so a clean screen has a clean address. */
export function serializeRunFilters(filters: RunHistoryFilters): string {
  const params = new URLSearchParams();
  if (filters.q.trim()) params.set('q', filters.q.trim());
  if (filters.agentId) params.set('agent', filters.agentId);
  if (filters.agentName) params.set('agentName', filters.agentName);
  if (filters.userId) params.set('user', filters.userId);
  if (filters.states.length > 0) params.set('state', filters.states.join(','));
  if (filters.period) params.set('period', filters.period);
  if (filters.period === 'custom') {
    if (filters.from) params.set('from', filters.from);
    if (filters.to) params.set('to', filters.to);
  }
  if (filters.provider) params.set('provider', filters.provider);
  if (filters.model) params.set('model', filters.model);
  if (!filters.hideDelegated) params.set('delegated', '1');
  if (filters.sort !== 'created_desc') params.set('sort', filters.sort);
  if (filters.sessionId) params.set('session', filters.sessionId);
  return params.toString();
}

/** True when the text box would be refused by the API (it accepts 2 to 100 characters). */
export function isSearchTextUsable(text: string): boolean {
  const length = text.trim().length;
  return length >= 2 && length <= 100;
}

export function hasActiveFilters(filters: RunHistoryFilters): boolean {
  return Boolean(
    filters.q.trim() || filters.agentId || filters.agentName || filters.userId || filters.states.length > 0
    || filters.period || filters.provider || filters.model || !filters.hideDelegated || filters.sessionId,
  );
}

/** The `from` and `to` instants of the period (UTC ISO), relative to `now` for the presets. */
export function resolvePeriod(filters: RunHistoryFilters, now: Date = new Date()): { from?: string; to?: string } {
  if (filters.period === '') return {};
  if (filters.period !== 'custom') {
    return { from: new Date(now.getTime() - PERIOD_MILLISECONDS[filters.period]).toISOString() };
  }
  const result: { from?: string; to?: string } = {};
  if (filters.from) result.from = dayjs(filters.from).startOf('day').toDate().toISOString();
  // `to` is exclusive on the API: the chosen last day is included, so the range ends at the next midnight.
  if (filters.to) result.to = dayjs(filters.to).add(1, 'day').startOf('day').toDate().toISOString();
  return result;
}

export type RunCountMode = 'none' | 'estimate';

/** The API query for one page: `cursor` continues a list, `count` is asked on the first page only. */
export function buildRunsQuery(
  filters: RunHistoryFilters,
  options: { limit: number; cursor?: string | null; count?: RunCountMode; now?: Date },
): URLSearchParams {
  const params = new URLSearchParams();
  params.set('limit', String(options.limit));
  if (options.cursor) params.set('cursor', options.cursor);
  if (filters.sort !== 'created_desc') params.set('sort', filters.sort);
  if (isSearchTextUsable(filters.q)) params.set('q', filters.q.trim());
  if (filters.agentId) params.set('agentId', filters.agentId);
  if (filters.agentName) params.set('agentName', filters.agentName);
  if (filters.userId) params.set('userId', filters.userId);
  for (const state of filters.states) params.append('state', state);
  const period = resolvePeriod(filters, options.now);
  if (period.from) params.set('from', period.from);
  if (period.to) params.set('to', period.to);
  if (filters.provider) params.set('provider', filters.provider);
  if (filters.model) params.set('model', filters.model);
  if (filters.sessionId) params.set('sessionId', filters.sessionId);
  if (filters.hideDelegated) params.set('includeChildren', 'false');
  if (options.count && options.count !== 'none') params.set('count', options.count);
  return params;
}

export interface RunFilterChip {
  /** The filter keys the chip clears. */
  key: 'q' | 'agent' | 'user' | 'state' | 'period' | 'model' | 'session' | 'hideDelegated';
  /** A state chip removes just that state. */
  state?: string;
  label: string;
}

export interface RunChipNames {
  agent?: string;
  user?: string;
}

/** The active filters as removable chips. The caller passes the readable names of the chosen agent and user. */
export function buildRunFilterChips(filters: RunHistoryFilters, names: RunChipNames = {}): RunFilterChip[] {
  const chips: RunFilterChip[] = [];
  if (filters.q.trim()) chips.push({ key: 'q', label: t('Text: {text}', { text: filters.q.trim() }) });
  if (filters.agentId || filters.agentName) {
    chips.push({ key: 'agent', label: t('Agent: {name}', { name: names.agent || filters.agentName || t('unknown agent') }) });
  }
  if (filters.userId) chips.push({ key: 'user', label: t('User: {name}', { name: names.user || t('unknown user') }) });
  for (const state of filters.states) {
    chips.push({ key: 'state', state, label: t('State: {state}', { state: t(RUN_STATE_LABELS[state] ?? state) }) });
  }
  if (filters.period) {
    const label = filters.period === 'custom'
      ? t('Period: {from} to {to}', { from: filters.from || t('any'), to: filters.to || t('now') })
      : t('Period: {period}', { period: t(RUN_PERIOD_LABELS[filters.period]) });
    chips.push({ key: 'period', label });
  }
  if (filters.provider || filters.model) {
    chips.push({ key: 'model', label: t('Model: {model}', { model: [filters.provider, filters.model].filter(Boolean).join(' / ') }) });
  }
  if (filters.sessionId) chips.push({ key: 'session', label: t('Session: this chat session') });
  if (!filters.hideDelegated) chips.push({ key: 'hideDelegated', label: t('Delegated runs shown') });
  return chips;
}

/**
 * The chips worth showing next to the filters. On a wide screen the search, agent, state and period are in the filter row and show their
 * own value, so a chip would only repeat them; what needs a chip is what the row does not show: the chat session (it has no control) and,
 * while "More filters" is closed, the user, the model and the hidden delegated runs.
 */
export function nonObviousRunFilterChips(chips: RunFilterChip[], moreFiltersOpen: boolean): RunFilterChip[] {
  return chips.filter((chip) => chip.key === 'session'
    || (!moreFiltersOpen && (chip.key === 'user' || chip.key === 'model' || chip.key === 'hideDelegated')));
}

/** How many of the filters behind "More filters" are active: user, model and hidden delegated runs. */
export function countMoreFilters(filters: RunHistoryFilters): number {
  return [filters.userId, filters.provider || filters.model, !filters.hideDelegated].filter(Boolean).length;
}

/** Filters without the one a chip stands for. */
export function removeRunFilter(filters: RunHistoryFilters, chip: RunFilterChip): RunHistoryFilters {
  switch (chip.key) {
    case 'q': return { ...filters, q: '' };
    case 'agent': return { ...filters, agentId: '', agentName: '' };
    case 'user': return { ...filters, userId: '' };
    case 'state': return { ...filters, states: filters.states.filter((state) => state !== chip.state) };
    case 'period': return { ...filters, period: '', from: '', to: '' };
    case 'model': return { ...filters, provider: '', model: '' };
    case 'session': return { ...filters, sessionId: '' };
    case 'hideDelegated': return { ...filters, hideDelegated: true };
  }
}

/**
 * Relative time ("5 minutes ago"); the exact time belongs in a tooltip. The words are in the user's interface language,
 * whatever the regional format: `locale` is kept for callers and is not used for the words.
 */
export function formatRelativeTime(value: string | null | undefined, _locale: string, now: number = Date.now()): string {
  if (!value) return '';
  const timestamp = Date.parse(value);
  if (!Number.isFinite(timestamp)) return '';
  const difference = Math.round((timestamp - now) / 1000);
  const seconds = Math.abs(difference);
  const relative = interfaceRelativeTimeFormat({ numeric: 'auto' });
  if (seconds < 60) return relative.format(0, 'second');
  if (seconds < 3600) return relative.format(Math.round(difference / 60), 'minute');
  if (seconds < 86400) return relative.format(Math.round(difference / 3600), 'hour');
  if (seconds < 30 * 86400) return relative.format(Math.round(difference / 86400), 'day');
  if (seconds < 365 * 86400) return relative.format(Math.round(difference / (30 * 86400)), 'month');
  return relative.format(Math.round(difference / (365 * 86400)), 'year');
}

/** 12 ms, 3.4 s, 2 min 5 s: short and exact enough to compare runs. */
export function formatRunDuration(durationMs: number | null | undefined): string {
  if (durationMs === null || durationMs === undefined || !Number.isFinite(durationMs) || durationMs < 0) return '';
  if (durationMs < 1000) return `${Math.round(durationMs)} ms`;
  const seconds = durationMs / 1000;
  if (seconds < 60) {
    const shown = seconds < 10
      ? new Intl.NumberFormat(getLanguage(), { minimumFractionDigits: 1, maximumFractionDigits: 1 }).format(seconds)
      : String(Math.round(seconds));
    return `${shown} s`;
  }
  const minutes = Math.floor(seconds / 60);
  const rest = Math.round(seconds - minutes * 60);
  if (minutes < 60) return rest === 0 ? `${minutes} min` : `${minutes} min ${rest} s`;
  const hours = Math.floor(minutes / 60);
  const restMinutes = minutes - hours * 60;
  return restMinutes === 0 ? `${hours} h` : `${hours} h ${restMinutes} min`;
}
