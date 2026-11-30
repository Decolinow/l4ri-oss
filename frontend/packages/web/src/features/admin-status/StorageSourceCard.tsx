import React from 'react';
import { Card, Flex, Progress, Statistic, Typography } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { useFormatters } from '../../hooks/useFormatters';
import type { StorageSourceCard as StorageSourceCardData, SystemStatusHealthItem } from '../../types';
import type { LariStatusTone } from '../../utils/labels';
import { severityTone } from './statusSeverity';
import { formatStorageValue } from './storageFormat';
import { StorageTableView } from './StorageTable';

const STATE_LABEL: Record<StorageSourceCardData['state'], string> = {
  ok: 'Ok',
  partial: 'Partial',
  unavailable: 'Unavailable',
  notConfigured: 'Not configured',
};

const SEVERITY_LABEL: Record<StorageSourceCardData['severity'], string> = {
  ok: 'Ok',
  amber: 'Attention',
  red: 'Critical',
  unknown: 'Ok',
};

const HEALTH_LABEL: Record<SystemStatusHealthItem['state'], string> = {
  healthy: 'Healthy',
  degraded: 'Degraded',
  unhealthy: 'Not reachable',
  unknown: 'Not probed yet',
};

function cardTone(card: StorageSourceCardData): LariStatusTone {
  if (card.state === 'unavailable') return 'error';
  if (card.state === 'notConfigured') return 'neutral';
  if (card.state === 'partial') return 'warning';
  return severityTone(card.severity);
}

function tagOf(card: StorageSourceCardData): string {
  return card.state === 'ok' ? SEVERITY_LABEL[card.severity] : STATE_LABEL[card.state];
}

/** The state and colour of the more serious of the two scopes, for the attributes of the merged card. */
function worse(first: StorageSourceCardData, second?: StorageSourceCardData): StorageSourceCardData {
  if (!second) return first;
  const rank = (card: StorageSourceCardData) => (card.state === 'unavailable' || card.severity === 'red' ? 3 : card.state === 'partial' || card.severity === 'amber' ? 2 : 1);
  return rank(second) > rank(first) ? second : first;
}

/** What one scope of a service holds: the health row, the note, the totals, the figure against its limit and the tables. */
function ScopeBody({ card, health }: { card: StorageSourceCardData; health?: SystemStatusHealthItem }) {
  const { formatNumber, formatDate } = useFormatters();
  const percent = card.limit && card.limit.max > 0 ? Math.min(100, Math.round((card.limit.used / card.limit.max) * 100)) : null;

  return (
    <Flex vertical gap="small">
      {health && (
        <Flex gap="small" align="center" wrap data-testid={`storage-health-${card.key}`}>
          <Typography.Text type="secondary">Health</Typography.Text>
          <LariStatusTag status={HEALTH_LABEL[health.state]} tone={severityTone(health.severity)} />
          <Typography.Text type="secondary">
            {health.latencyMs == null ? '' : `${health.latencyMs} ms`}
            {health.lastHealthyAt
              ? `${health.latencyMs == null ? '' : ', '}last healthy ${formatDate(health.lastHealthyAt, 'datetime', undefined, { dateStyle: 'medium', timeStyle: 'medium' })}`
              : ''}
          </Typography.Text>
        </Flex>
      )}
      {card.note && <Typography.Text type="secondary">{card.note}</Typography.Text>}
      {card.totals.length > 0 && (
        <div className="usage-metrics lari-status-counts">
          {card.totals.map((metric) => (
            <Card key={metric.key} size="small" className="usage-metrics__tile">
              <Statistic title={metric.label} value={formatStorageValue(metric.value, metric.unit, formatNumber)} />
            </Card>
          ))}
        </div>
      )}
      {card.limit && percent !== null && (
        <Flex vertical gap={4} data-testid={`storage-limit-${card.key}`}>
          <Typography.Text>
            {`${card.limit.label}: ${formatStorageValue(card.limit.used, card.limit.unit, formatNumber)} of ${formatStorageValue(card.limit.max, card.limit.unit, formatNumber)}`}
          </Typography.Text>
          <Progress percent={percent} status={card.severity === 'red' ? 'exception' : 'normal'} size="small" />
        </Flex>
      )}
      {card.tables.map((table) => <StorageTableView key={table.key} table={table} />)}
    </Flex>
  );
}

/**
 * One card per service of the Storage and health view. A service the tenant and the install both report (Neo4j, MongoDB) is one card
 * with a "Your tenant" and an "Install-wide" part, each with the state and colour the server decided; a service reported by one side
 * only has no sub-headings. The install-wide part carries the health row of the service (the same tracker as the Status tab). The card
 * is generic: a new source needs no change here.
 */
export function StorageSourceCard({ tenant, host, health }: { tenant?: StorageSourceCardData; host?: StorageSourceCardData; health?: SystemStatusHealthItem }) {
  const main = host ?? tenant;
  if (!main) return null;
  const both = Boolean(tenant && host);
  const decisive = worse(main, host && tenant ? tenant : undefined);
  const parts: Array<{ scope: string; card: StorageSourceCardData; health?: SystemStatusHealthItem }> = [
    ...(tenant ? [{ scope: 'Your tenant', card: tenant, health: undefined }] : []),
    ...(host ? [{ scope: 'Install-wide', card: host, health }] : []),
  ];

  return (
    <Card
      size="small"
      title={main.displayName}
      extra={(
        <Flex gap="small" wrap>
          {parts.map((part) => (
            <span key={part.scope} className="lari-storage-scope-tag">
              {both && <Typography.Text type="secondary">{`${part.scope} `}</Typography.Text>}
              <LariStatusTag status={tagOf(part.card)} tone={cardTone(part.card)} />
            </span>
          ))}
        </Flex>
      )}
      data-testid={`storage-card-${main.key}`}
      data-state={decisive.state}
      data-severity={decisive.severity}
    >
      <div className="lari-storage-scopes">
        {parts.map((part) => (
          <Flex vertical gap="small" key={part.scope} component="section" aria-label={both ? `${main.displayName}: ${part.scope}` : undefined}>
            {both && <Typography.Title level={5} className="lari-u-margin-0">{part.scope}</Typography.Title>}
            <ScopeBody card={part.card} health={part.health} />
          </Flex>
        ))}
      </div>
    </Card>
  );
}
