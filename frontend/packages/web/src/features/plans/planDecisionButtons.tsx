import React from 'react';
import { Button, Flex } from 'antd';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { useUsdToBrlRate } from '../../utils/reais';
import { t } from '../../i18n';
import { estimatedOf, type Plan } from './plansApi';

/** Approve (saying what it costs and where it stops) and reject. */
export function PlanApproveButtons({ plan, busy, onApprove, onReject, className }: {
  plan: Plan;
  busy: boolean;
  onApprove: () => void;
  onReject?: () => void;
  className?: string;
}) {
  const { formatCost } = useAdminFormatters();
  const rate = useUsdToBrlRate();
  const money = (dollars: number) => (rate === null ? formatCost(dollars, 'USD') : formatCost(dollars * rate, 'BRL'));
  return (
    <Flex gap="small" wrap className={className}>
      <Button type="primary" loading={busy} onClick={onApprove} className="lari-plan-approve">
        {t('Approve plan (estimated {estimated} · limit {limit})', {
          estimated: money(estimatedOf(plan)), limit: money(plan.limits?.maxPlanCostUsd ?? 0),
        })}
      </Button>
      {onReject && <Button disabled={busy} onClick={onReject}>{t('Reject')}</Button>}
    </Flex>
  );
}
