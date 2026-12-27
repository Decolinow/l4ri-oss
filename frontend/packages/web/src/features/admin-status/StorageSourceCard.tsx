import React from 'react';
import { Card, Flex, Progress, Statistic, Typography } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { useAdminFormatters } from '../../hooks/useFormatters';
import type { StorageSourceCard as StorageSourceCardData, SystemStatusHealthItem } from '../../types';
import type { LariStatusTone } from '../../utils/labels';
import { severityTone } from './statusSeverity';
import { formatStorageValue } from './storageFormat';
import { storageNoteText } from './storageNote';
import { StorageTableView } from './StorageTable';
import { LariSectionTitle } from '../../design-system/components/LariSectionTitle';
import { msg, t } from '../../i18n';

const STATE_LABEL: Record<StorageSourceCardData['state'], string> = {
  ok: msg('Ok'),
  partial: msg('Partial'),
  unavailable: msg('Unavailable'),
  notConfigured: msg('Not configured'),
};

const SEVERITY_LABEL: Record<StorageSourceCardData['severity'], string> = {
  ok: msg('Ok'),
  amber: msg('Attention'),
  red: msg('Critical'),
  unknown: msg('Ok'),
};

const HEALTH_LABEL: Record<SystemStatusHealthItem['state'], string> = {
  healthy: msg('Healthy'),
  degraded: msg('Degraded'),
  unhealthy: msg('Not reachable'),
  unknown: msg('Not probed yet'),
};

function cardTone(card: StorageSourceCardData): LariStatusTone {
  if (card.state === 'unavailable') return 'error';
  if (card.state === 'notConfigured') return 'neutral';
  if (card.state === 'partial') return 'warning';
  return severityTone(card.severity);
}

function tagOf(card: StorageSourceCardData): string {
  return t(card.state === 'ok' ? SEVERITY_LABEL[card.severity] : STATE_LABEL[card.state]);
}

/** The state and colour of the more serious of the two scopes, for the attributes of the merged card. */
function worse(first: StorageSourceCardData, second?: StorageSourceCardData): StorageSourceCardData {
  if (!second) return first;
  const rank = (card: StorageSourceCardData) => (card.state === 'unavailable' || card.severity === 'red' ? 3 : card.state === 'partial' || card.severity === 'amber' ? 2 : 1);
  return rank(second) > rank(first) ? second : first;
}

/** What one scope of a service holds: the health row, the note, the totals, the figure against its limit and the tables. */
function ScopeBody({ card, health }: { card: StorageSourceCardData; health?: SystemStatusHealthItem }) {
  const { formatNumber, formatDate } = useAdminFormatters();
  const percent = card.limit && card.limit.max > 0 ? Math.min(100, Math.round((card.limit.used / card.limit.max) * 100)) : null;

  return (
    <Flex vertical gap="small">
      {health && (
        <Flex gap="small" align="center" wrap data-testid={`storage-health-${card.key}`}>
          <Typography.Text type="secondary">{t('Health')}</Typography.Text>
          <LariStatusTag status={t(HEALTH_LABEL[health.state])} tone={severityTone(health.severity)} />
          <Typography.Text type="secondary">
            {health.latencyMs == null ? '' : `${health.latencyMs} ms`}
            {health.lastHealthyAt
              ? `${health.latencyMs == null ? '' : ', '}${t('last healthy {date}', { date: formatDate(health.lastHealthyAt, 'datetime', undefined, { dateStyle: 'medium', timeStyle: 'medium' }) })}`
              : ''}
          </Typography.Text>
        </Flex>
      )}
      {card.note && <Typography.Text type="secondary">{storageNoteText(card.note)}</Typography.Text>}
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
            {t('{label}: {used} of {max}', { label: card.limit.label, used: formatStorageValue(card.limit.used, card.limit.unit, formatNumber), max: formatStorageValue(card.limit.max, card.limit.unit, formatNumber) })}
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
 * with a "Your organization" and an "Install-wide" part, each with the state and colour the server decided; a service reported by one side
 * only has no sub-headings. The install-wide part carries the health row of the service (the same tracker as the Status tab). The card
 * is generic: a new source needs no change here.
 */
export function StorageSourceCard({ tenant, host, health }: { tenant?: StorageSourceCardData; host?: StorageSourceCardData; health?: SystemStatusHealthItem }) {
  const main = host ?? tenant;
  if (!main) return null;
  const both = Boolean(tenant && host);
  const decisive = worse(main, host && tenant ? tenant : undefined);
  const parts: Array<{ scope: string; card: StorageSourceCardData; health?: SystemStatusHealthItem }> = [
    ...(tenant ? [{ scope: t('Your organization'), card: tenant, health: undefined }] : []),
    ...(host ? [{ scope: t('Install-wide'), card: host, health }] : []),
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
            {both && <LariSectionTitle className="lari-u-margin-0">{part.scope}</LariSectionTitle>}
            <ScopeBody card={part.card} health={part.health} />
          </Flex>
        ))}
      </div>
    </Card>
  );
}
