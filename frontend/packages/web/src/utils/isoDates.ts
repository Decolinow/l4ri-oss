import { getLanguage } from '../i18n';
import { formatDate } from './formatting';

const ISO_DATE_TIME = /\b\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(Z|[+-]\d{2}:?\d{2})?/g;

/**
 * Raw ISO date-times inside a sentence or a value, as a person reads them. One with an offset is an instant and reads in
 * `timeZone` (the browser's when not given); one without is a wall-clock time and keeps its figures.
 */
export function readableDates(text: string, timeZone?: string): string {
  return text.replace(ISO_DATE_TIME, (value: string, offset: string | undefined) => (offset
    ? formatDate(value, getLanguage(), 'datetime', timeZone)
    : formatDate(`${value}Z`, getLanguage(), 'datetime', 'UTC')) || value);
}
