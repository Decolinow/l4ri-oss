import type { LariStatusTone } from '../../utils/labels';
import type { StatusSeverity } from '../../types';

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

function unit(value: number, name: string): string {
  return `${value} ${name}${value === 1 ? '' : 's'}`;
}

/** "6 hours", "3 days", "30 minutes": the largest whole unit; a duration of 0 or less is "No limit". */
export function describeSeconds(seconds: number | null | undefined, zeroLabel = 'No limit'): string {
  if (seconds == null) return 'Off';
  if (seconds <= 0) return zeroLabel;
  if (seconds < 120) return unit(Math.round(seconds), 'second');
  const minutes = seconds / 60;
  if (minutes < 120) return unit(Math.round(minutes), 'minute');
  const hours = minutes / 60;
  if (hours < 48) return unit(Math.round(hours * 10) / 10, 'hour');
  return unit(Math.round((hours / 24) * 10) / 10, 'day');
}

/** "12 minutes ago", "3 hours ago": the age of a time against `now`. */
export function describeAge(iso: string, now: number = Date.now()): string {
  const seconds = Math.max(0, (now - new Date(iso).getTime()) / 1000);
  if (seconds < 60) return 'less than a minute ago';
  return `${describeSeconds(seconds)} ago`;
}
