import { Typography } from 'antd';
import { useFormatters } from '../../hooks/useFormatters';

/**
 * A date and time for a table cell on two lines (the date, then the time in secondary text), so a date column stays narrow and is
 * never cut off. The full instant is the tooltip of the cell. Renders "—" for a missing or invalid value.
 */
export function LariDateTimeCell({ value }: { value?: string | number | Date | null }) {
  const { formatDate } = useFormatters();
  const date = value ? formatDate(value, 'date') : '';
  if (!date) return <>—</>;
  return (
    <span className="lari-datetime-cell" title={formatDate(value)}>
      <span>{date}</span>
      <Typography.Text type="secondary" className="lari-datetime-cell__time">{formatDate(value, 'time')}</Typography.Text>
    </span>
  );
}
