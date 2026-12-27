import React from 'react';
import { Card, Statistic, Tooltip, Typography } from 'antd';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { LariMoney } from '../../design-system/components/LariMoney';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { describeChange, type UsageKpis } from './usageKpis';
import { t } from '../../i18n';

/**
 * The four figures an operator reads first, above any table: what was spent (with the change against the period before), how many
 * sessions there were, how many tokens, and which agent cost the most. The change reads as text ("+25% vs previous period") and not
 * as a colour alone: a higher spend is not good or bad by itself, so it is never painted red or green.
 */
export function UsageKpiStrip({ kpis, comparing }: { kpis: UsageKpis; comparing: boolean }) {
  const { formatNumber } = useAdminFormatters();
  const change = describeChange(kpis.change);
  return (
    <div className="usage-kpis" role="group" aria-label={t('Usage summary')} data-testid="usage-kpis">
      <Card size="small" className="usage-kpis__tile">
        <Statistic
          title={t('Spend')}
          value={kpis.spend}
          prefix={<lariIcons.money aria-hidden />}
          formatter={() => <LariMoney amount={kpis.spend} currency={kpis.currency} />}
        />
        <Typography.Text type="secondary" className="usage-kpis__detail" data-testid="usage-kpi-change">
          {change ?? (comparing ? t('Comparing with the previous period…') : t('No spend in the previous period to compare with'))}
        </Typography.Text>
      </Card>
      <Card size="small" className="usage-kpis__tile">
        <Statistic title={t('Sessions')} value={formatNumber(kpis.sessions)} prefix={<lariIcons.conversation aria-hidden />} />
        <Typography.Text type="secondary" className="usage-kpis__detail">{t('Created in the range')}</Typography.Text>
      </Card>
      <Card size="small" className="usage-kpis__tile">
        <Statistic title={t('Tokens')} value={formatNumber(kpis.tokens)} prefix={<lariIcons.tokens aria-hidden />} />
        <Typography.Text type="secondary" className="usage-kpis__detail">{t('Input and output, all calls')}</Typography.Text>
      </Card>
      <Card size="small" className="usage-kpis__tile">
        <Statistic
          title={t('Top agent')}
          value={kpis.topAgent?.name ?? '—'}
          prefix={<lariIcons.agent aria-hidden />}
          formatter={() => (
            <Tooltip title={kpis.topAgent?.name}>
              <span className="usage-kpis__name">{kpis.topAgent?.name ?? '—'}</span>
            </Tooltip>
          )}
        />
        <Typography.Text type="secondary" className="usage-kpis__detail">
          {kpis.topAgent ? t('{percent}% of the spend', { percent: Math.round(kpis.topAgent.share * 100) }) : t('Nothing priced yet')}
        </Typography.Text>
      </Card>
    </div>
  );
}
