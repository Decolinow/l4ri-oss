import type { LariStatusTone } from '../../utils/labels';
import type { StatusSeverity } from '../../types';
import { getLanguage, t, tn } from '../../i18n';

/** The server decides the severity; the screen only maps it to the tone of the status tag. */
export function severityTone(severity: StatusSeverity): LariStatusTone {
  switch (severity) {
    case 'ok':
      return 'success';
    case 'amber':
      return 'warning';
    case 'red':
      return 'error';
    default:
      return 'neutral';
  }
}

/** The number without grouping, with the decimal mark of the interface language. */
const amount = (value: number) => ({ count: value.toLocaleString(getLanguage(), { useGrouping: false }) });

/** "6 hours", "3 days", "30 minutes": the largest whole unit; a duration of 0 or less is "No limit". */
export function describeSeconds(seconds: number | null | undefined, zeroLabel?: string): string {
  if (seconds == null) return t('Off');
  if (seconds <= 0) return zeroLabel ?? t('No limit');
  if (seconds < 120) return tn(Math.round(seconds), '{count} second', '{count} seconds', amount(Math.round(seconds)));
  const minutes = seconds / 60;
  if (minutes < 120) return tn(Math.round(minutes), '{count} minute', '{count} minutes', amount(Math.round(minutes)));
  const hours = minutes / 60;
  if (hours < 48) {
    const rounded = Math.round(hours * 10) / 10;
    return tn(rounded, '{count} hour', '{count} hours', amount(rounded));
  }
  const days = Math.round((hours / 24) * 10) / 10;
  return tn(days, '{count} day', '{count} days', amount(days));
}

/** "12 minutes ago", "3 hours ago": the age of a time against `now`. */
export function describeAge(iso: string, now: number = Date.now()): string {
  const seconds = Math.max(0, (now - new Date(iso).getTime()) / 1000);
  if (seconds < 60) return t('less than a minute ago');
  return t('{duration} ago', { duration: describeSeconds(seconds) });
}
