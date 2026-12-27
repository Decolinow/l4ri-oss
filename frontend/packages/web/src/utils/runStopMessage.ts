import { getLanguage, t } from '../i18n';
import { formatMoney } from './formatting';

/** Why the runtime stopped a run, in the reader's language; undefined for any other line. */
export function localizeRunStop(message: string): string | undefined {
  const limit = /^Run stopped: (iteration|tool call) limit \((\d+)\) reached\.$/.exec(message);
  if (limit) {
    return limit[1] === 'iteration'
      ? t('Run stopped: the limit of {count} steps was reached.', { count: limit[2] })
      : t('Run stopped: the limit of {count} tool calls was reached.', { count: limit[2] });
  }
  if (message === 'Run exceeded its maximum execution duration.') return t('The run took longer than allowed.');
  if (message === 'Run cancelled.') return t('The run was cancelled.');
  const ceiling = /^brand_budget_exceeded: The brand-(day|week|month) cost cap ([\d.]+) would be exceeded \(([\d.]+)\)\.(?: \(([A-Z]{3})\))?$/.exec(message);
  if (ceiling) {
    const [, period, limit, total, currency = 'BRL'] = ceiling;
    const values = { cap: formatMoney(Number(limit), currency, getLanguage()), total: formatMoney(Number(total), currency, getLanguage()) };
    if (period === 'day') return t('The daily spending ceiling of the brand is {cap}, and this request would take the spend to {total}.', values);
    if (period === 'week') return t('The weekly spending ceiling of the brand is {cap}, and this request would take the spend to {total}.', values);
    return t('The monthly spending ceiling of the brand is {cap}, and this request would take the spend to {total}.', values);
  }
  return undefined;
}
