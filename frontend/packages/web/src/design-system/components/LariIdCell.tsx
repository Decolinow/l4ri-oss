import { LariCopyChip } from './LariCopyChip';

export interface LariIdCellProps {
  /** The raw identifier (a production id, a channel id, a user id). It is copied and shown in the tooltip in full. */
  value: string | null | undefined;
  /** What the value is, for the accessible name of the copy control ("production id"). */
  label: string;
  /** Longer values are shortened in the middle (`prod_01abc…9xyz`); the default keeps 24 characters. */
  maxLength?: number;
  className?: string;
}

/** A value of `maxLength` characters or fewer is returned as is; a longer one keeps its head and its tail around an ellipsis. */
export function shortenId(value: string, maxLength = 24): string {
  if (value.length <= maxLength) return value;
  const tail = Math.max(4, Math.floor(maxLength / 4));
  const head = Math.max(4, maxLength - tail - 1);
  return `${value.slice(0, head)}…${value.slice(-tail)}`;
}

/**
 * A machine identifier in a list or a title: monospace, on one line, shortened in the middle when it is long, with the full
 * value in the tooltip and one click away on the copy control. It never breaks inside the token, so a narrow column cannot
 * split an id over two lines.
 */
export function LariIdCell({ value, label, maxLength = 24, className }: LariIdCellProps) {
  if (!value) return <span className="lari-id-cell lari-id-cell--empty">-</span>;
  return (
    <LariCopyChip
      value={value}
      display={shortenId(value, maxLength)}
      label={label}
      className={['lari-id-cell', className].filter(Boolean).join(' ')}
    />
  );
}
