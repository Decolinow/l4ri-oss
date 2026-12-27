import { Typography } from 'antd';
import { useAdminFormatters, useFormatters } from '../../hooks/useFormatters';

/** The same date on one line ("Dec 9, 18:15"), for text outside a table: the year only when it is not the current one. */
export function useShortDateTime() {
  const { formatDate } = useAdminFormatters();
  return (value: string | number | Date) => formatDate(value, 'datetime', undefined, {
    ...(new Date(value).getFullYear() === new Date().getFullYear() ? {} : { year: 'numeric' as const }),
    month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23',
  });
}

/**
 * A date and time for a table cell on two lines (the date, then the time in secondary text), so a date column stays narrow and is
 * never cut off. The full instant is the tooltip of the cell. Renders "—" for a missing or invalid value. The date follows the
 * tenant regional format; `display` writes it in the one pattern of the Administration screens (`Dec 9, 2026`, `18:15:29`).
 */
export function LariDateTimeCell({ value, display = false }: { value?: string | number | Date | null; display?: boolean }) {
  const tenant = useFormatters();
  const admin = useAdminFormatters();
  const { formatDate } = display ? admin : tenant;
  // The year is left out in the current one and the seconds always, so a date reads the same in every table.
  const thisYear = !!value && new Date(value).getFullYear() === new Date().getFullYear();
  const date = value ? formatDate(value, 'date', undefined, thisYear ? { month: 'short', day: 'numeric' } : undefined) : '';
  if (!date) return <>—</>;
  return (
    <span className="lari-datetime-cell" title={formatDate(value)}>
      <span>{date}</span>
      <Typography.Text type="secondary" className="lari-datetime-cell__time">{formatDate(value, 'time', undefined, { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })}</Typography.Text>
    </span>
  );
}
