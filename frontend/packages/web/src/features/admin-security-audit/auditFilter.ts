import { tn } from '../../i18n';

export const ALL_EVENTS = 'all';

export interface AuditFilter {
  /** One event type, or `all`. A picked type wins over the sign-in switch. */
  eventFilter: string;
  hideSignIns: boolean;
  /** Leaves out the events that only record that somebody looked. */
  hideViews?: boolean;
  /** Free text matched against the identifier, the detail and the event's label. */
  query: string;
  /** Keeps only events that came from exactly this address. */
  sourceIp?: string;
  /** First and last day to keep, both included and whole in the reader's time zone. */
  from?: Date | null;
  to?: Date | null;
}

const startOfDay = (date: Date, daysLater = 0) => new Date(date.getFullYear(), date.getMonth(), date.getDate() + daysLater);

/**
 * The query of the audit API for these filters, so that the server searches the whole trail and not only the events loaded.
 * `labels` pairs each action with the name the reader sees: the server does not translate, so it is told which actions match.
 */
export function auditSearchParams(filter: AuditFilter, labels: readonly (readonly [string, string])[]): URLSearchParams {
  const params = new URLSearchParams();
  if (filter.eventFilter !== ALL_EVENTS) params.set('action', filter.eventFilter);
  else {
    if (filter.hideSignIns) params.set('excludeSignIns', 'true');
    if (filter.hideViews) params.set('excludeViews', 'true');
  }
  if (filter.from) params.set('from', startOfDay(filter.from).toISOString());
  if (filter.to) params.set('before', startOfDay(filter.to, 1).toISOString());
  if (filter.sourceIp?.trim()) params.set('sourceIp', filter.sourceIp.trim());
  const needle = filter.query.trim();
  if (needle) {
    params.set('q', needle);
    const lower = needle.toLowerCase();
    for (const [action, label] of labels) {
      if (`${action} ${label}`.toLowerCase().includes(lower)) params.append('textAction', action);
    }
  }
  return params;
}

/** How many events of the whole trail the filters keep, when the server counted them. */
export function describeAuditMatches(narrowed: boolean, total: number | undefined): string | undefined {
  if (!narrowed || total === undefined) return undefined;
  return tn(total, '{count} event matches the filters.', '{count} events match the filters.', { count: total });
}
