import { Card, Statistic } from 'antd';
import { ReactNode } from 'react';

export interface LariMetricCardProps {
  title: ReactNode;
  value: string | number;
  icon?: ReactNode;
  trend?: ReactNode;
  suffix?: ReactNode;
  className?: string;
}

/**
 * Consistent metric tile for admin and vertical overview screens. Put several in a `LariMetricGrid` so they share the row in
 * equal widths and one height; the explanation under the value (`trend`) is a secondary line.
 */
export function LariMetricCard({
  title,
  value,
  icon,
  trend,
  suffix,
  className,
}: LariMetricCardProps) {
  return (
    <Card className={['lari-metric-card', className].filter(Boolean).join(' ')} size="small">
      <Statistic
        title={title}
        value={value}
        prefix={icon}
        suffix={suffix}
      />
      {trend ? <div className="lari-metric-card__detail">{trend}</div> : null}
    </Card>
  );
}
