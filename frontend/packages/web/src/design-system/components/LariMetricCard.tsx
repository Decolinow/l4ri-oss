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

/** Consistent metric tile for admin and vertical overview screens. */
export function LariMetricCard({
  title,
  value,
  icon,
  trend,
  suffix,
  className,
}: LariMetricCardProps) {
  return (
    <Card className={className} size="small">
      <Statistic
        title={title}
        value={value}
        prefix={icon}
        suffix={suffix}
      />
      {trend}
    </Card>
  );
}
