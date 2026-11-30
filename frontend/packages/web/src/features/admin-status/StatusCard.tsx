import React, { ReactNode } from 'react';
import { Card, Flex, Statistic, Typography } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariClampedText } from '../../design-system/components/LariClampedText';

export type StatusTone = 'success' | 'warning' | 'error' | 'neutral' | 'info';

/** One card of the Status tab: a title, a state tag, a main line and optional detail lines. Same tile language as Usage analytics. */
export function StatusCard({
  id,
  title,
  icon,
  tone,
  state,
  value,
  lines = [],
}: {
  id: string;
  title: string;
  icon: ReactNode;
  tone: StatusTone;
  state: string;
  value: string;
  lines?: string[];
}) {
  return (
    <Card size="small" className="usage-metrics__tile lari-status-card" data-testid={`status-card-${id}`} data-tone={tone}>
      <Statistic title={title} value={value} prefix={icon} />
      <Flex vertical gap={4} className="lari-status-card__body">
        <span><LariStatusTag status={state} tone={tone} /></span>
        {lines.map((line) => <Typography.Text key={line} type="secondary"><LariClampedText text={line} lines={2} maxWidth={420} /></Typography.Text>)}
      </Flex>
    </Card>
  );
}

export function plural(count: number, one: string, many: string = `${one}s`) {
  return `${count} ${count === 1 ? one : many}`;
}
