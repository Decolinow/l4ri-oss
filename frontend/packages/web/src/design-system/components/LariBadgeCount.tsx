import React from 'react';
import { Tag } from 'antd';
import { useFormatters } from '../../hooks/useFormatters';

export interface LariBadgeCountProps {
  count: number;
  /** Counts above this show as `<overflow>+`; the full count stays in the `title`. Default 99. */
  overflow?: number;
}

/** A neutral count chip (`7`, `99+`) formatted with the tenant locale. */
export function LariBadgeCount({ count, overflow = 99 }: LariBadgeCountProps) {
  const { formatNumber } = useFormatters();
  const safe = Number.isFinite(count) && count > 0 ? Math.trunc(count) : 0;
  const capped = safe > overflow;
  return (
    <Tag
      className="lari-badge-count lari-u-font-variant-numeric-tabular-nums"
      title={capped ? formatNumber(safe) : undefined}
    >
      {capped ? `${formatNumber(overflow)}+` : formatNumber(safe)}
    </Tag>
  );
}
