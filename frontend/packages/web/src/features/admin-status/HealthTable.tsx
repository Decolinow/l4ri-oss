import React from 'react';
import { Card, Flex, Typography } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariTable } from '../../design-system/components/LariTable';
import { useFormatters } from '../../hooks/useFormatters';
import type { SystemStatusHealth, SystemStatusHealthItem, SystemStatusThresholds } from '../../types';
import { severityTone } from './statusSeverity';

const STATE_LABEL: Record<SystemStatusHealthItem['state'], string> = {
  healthy: 'Healthy',
  degraded: 'Degraded',
  unhealthy: 'Not reachable',
  unknown: 'Not probed yet',
};

/**
 * The dependencies of this API process as probed in the background: state, latency, and the last time the process saw the service
 * healthy. The probes run on a timer, so what the table shows does not depend on how many screens are open.
 */
export function HealthTable({
  health,
  thresholds,
}: {
  health: SystemStatusHealth;
  thresholds: SystemStatusThresholds | null;
}) {
  const { formatDate } = useFormatters();
  const when = (iso: string | null) => (iso ? formatDate(iso, 'datetime', undefined, { dateStyle: 'medium', timeStyle: 'medium' }) : null);

  return (
    <Card size="small" title="Dependencies" data-testid="status-health">
      <Flex vertical gap="small">
        {health.items.length === 0 ? (
          <Typography.Text type="secondary">No dependency is probed on this host.</Typography.Text>
        ) : (
          <LariTable<SystemStatusHealthItem>
            size="small"
            rowKey="name"
            pagination={false}
            dataSource={health.items}
            columns={[
              { title: 'Service', dataIndex: 'displayName', key: 'displayName' },
              {
                title: 'State',
                key: 'state',
                render: (_value: unknown, item: SystemStatusHealthItem) => (
                  <LariStatusTag status={STATE_LABEL[item.state]} tone={severityTone(item.severity)} />
                ),
              },
              {
                title: 'Latency',
                key: 'latency',
                render: (_value: unknown, item: SystemStatusHealthItem) => (item.latencyMs == null ? '-' : `${item.latencyMs} ms`),
              },
              {
                title: 'Last healthy',
                key: 'lastHealthy',
                render: (_value: unknown, item: SystemStatusHealthItem) => when(item.lastHealthyAt) ?? (item.state === 'unknown' ? '-' : 'Not since start'),
              },
              {
                title: 'Detail',
                key: 'detail',
                render: (_value: unknown, item: SystemStatusHealthItem) => item.detail ?? '-',
              },
            ]}
          />
        )}
        <Typography.Text type="secondary">
          {`Probed every ${health.probesRunEverySeconds} seconds by this API process.`}
          {health.lastHealthyIsSinceProcessStart ? ' Last healthy is the last time this process saw the service healthy: it restarts with the process and is kept per replica.' : ''}
          {thresholds ? ` Amber above ${thresholds.latencyAmberMs} ms.` : ''}
        </Typography.Text>
      </Flex>
    </Card>
  );
}
