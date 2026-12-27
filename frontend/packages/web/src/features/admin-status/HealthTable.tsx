import React from 'react';
import { Card, Flex, Typography } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { useAdminFormatters } from '../../hooks/useFormatters';
import type { SystemStatusHealth, SystemStatusHealthItem, SystemStatusThresholds } from '../../types';
import { severityTone } from './statusSeverity';
import { msg, t } from '../../i18n';

const STATE_LABEL: Record<SystemStatusHealthItem['state'], string> = {
  healthy: msg('Healthy'),
  degraded: msg('Degraded'),
  unhealthy: msg('Not reachable'),
  unknown: msg('Not probed yet'),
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
  const { formatDate } = useAdminFormatters();
  const when = (iso: string | null) => (iso ? formatDate(iso, 'datetime', undefined, { dateStyle: 'medium', timeStyle: 'medium' }) : null);

  return (
    <Card size="small" title={t('Dependencies')} data-testid="status-health">
      <Flex vertical gap="small">
        {health.items.length === 0 ? (
          <Typography.Text type="secondary">{t('No dependency is probed on this server.')}</Typography.Text>
        ) : (
          <LariDataTable<SystemStatusHealthItem>
            layout="table"
            aria-label={t('Dependencies')}
            items={health.items}
            getKey={(item) => item.name}
            itemNoun={t('dependencies')}
            columns={[
              { header: t('Service'), key: 'displayName', render: (item) => item.displayName },
              {
                header: t('State'),
                key: 'state',
                kind: 'status',
                render: (item) => <LariStatusTag status={t(STATE_LABEL[item.state])} tone={severityTone(item.severity)} />,
              },
              {
                header: t('Latency'),
                key: 'latency',
                kind: 'number',
                render: (item) => (item.latencyMs == null ? '-' : `${item.latencyMs} ms`),
              },
              {
                header: t('Last healthy'),
                key: 'lastHealthy',
                kind: 'date',
                render: (item) => when(item.lastHealthyAt) ?? (item.state === 'unknown' ? '-' : t('Not since start')),
              },
              { header: t('Detail'), key: 'detail', render: (item) => item.detail ?? '-' },
            ]}
          />
        )}
        <Typography.Text type="secondary">
          {t('Probed every {seconds} seconds by this API process.', { seconds: health.probesRunEverySeconds })}
          {health.lastHealthyIsSinceProcessStart ? ` ${t('Last healthy is the last time this process saw the service healthy: it restarts with the process and is kept per replica.')}` : ''}
          {thresholds ? ` ${t('Amber above {ms} ms.', { ms: thresholds.latencyAmberMs })}` : ''}
        </Typography.Text>
      </Flex>
    </Card>
  );
}
