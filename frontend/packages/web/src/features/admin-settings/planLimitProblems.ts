import { t } from '../../i18n';

/**
 * One line per limit the server refused ("MaxTasks must be between 1 and 100."), named as the form names it. A problem that
 * is not about a range is shown as the server wrote it.
 */
export function invalidLimitLines(problems: unknown, fields: readonly { name: string; label: string }[]): string[] {
  if (!Array.isArray(problems)) return [];
  return problems.flatMap((problem) => {
    const message = (problem as { message?: unknown } | null)?.message;
    if (typeof message !== 'string' || !message) return [];
    const range = /^(\w+) must be between (.+) and (.+)\.$/.exec(message);
    const field = range && fields.find((candidate) => candidate.name.toLowerCase() === range[1].toLowerCase());
    if (!range || !field) return [t(message)];
    const bound = (text: string) => {
      const span = /^(\d+) (minutes|hours|days)$/.exec(text);
      if (!span) return text;
      return span[2] === 'days' ? t('{count} days', { count: span[1] }) : span[2] === 'hours' ? t('{count} hours', { count: span[1] }) : t('{count} minutes', { count: span[1] });
    };
    return [t('{field}: must be between {min} and {max}.', { field: t(field.label), min: bound(range[2]), max: bound(range[3]) })];
  });
}
