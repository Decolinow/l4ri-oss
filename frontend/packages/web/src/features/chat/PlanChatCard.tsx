import React, { useEffect, useState } from 'react';
import { Button, Card, Flex, Progress, Typography } from 'antd';
import { useApiRequest } from '../../hooks/useApiRequest';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { t } from '../../i18n';
import type { ToolCall } from '../../types/chat';
import {
  attentionOf, badgeOf, estimatedOf, isFinished, jsonBody, PERMISSIONS, PLAN_BADGE_LABELS, PLAN_BADGE_TONES, planUrl, progressOf, readPlan,
  type Plan,
} from '../plans/plansApi';
import { PlanApproveButtons } from '../plans/planDecisionButtons';
import { PlanWriteTools } from '../plans/PlanWriteTools';
import { useCanUse } from '../admin/useCanUse';
import { LariMoney } from '../../design-system/components/LariMoney';

const POLL_MS = 10_000;

/** The plan a `plan_start` call created, read from its answer; null for every other call. */
export function planIdOfCall(toolName: string, result: string | undefined): string | null {
  if (toolName !== 'plan_start') return null;
  return /plan_[0-9a-f]{32}/i.exec(result ?? '')?.[0] ?? null;
}

/** The plans asked for by the calls of one message. */
export function planIdsOf(toolCalls: readonly ToolCall[]): string[] {
  const ids = toolCalls.map((call) => planIdOfCall(call.toolName, call.result));
  return [...new Set(ids.filter((id): id is string => id !== null))];
}

/**
 * A plan inside the conversation. While it waits for approval the card shows its tasks, what they may change, the estimated cost and
 * the limit, so it can be approved here; anything else is decided on the plan.
 */
export function PlanChatCard({ planId, onOpenPlan }: { planId: string; onOpenPlan?: (planId: string) => void }) {
  const request = useApiRequest();
  const [plan, setPlan] = useState<Plan | null>(null);
  const finished = plan !== null && isFinished(plan.status);
  const can = useCanUse();
  const [busy, setBusy] = useState(false);
  const [failure, setFailure] = useState('');
  const approvable = plan?.status === 'AwaitingApproval' && can(PERMISSIONS.plansApprove) && plan.canApprove !== false;

  const approve = async () => {
    setBusy(true);
    setFailure('');
    try {
      await request(planUrl(planId, '/approve'), jsonBody('POST', { version: plan!.version }));
    } catch (error) {
      setFailure(error instanceof Error ? error.message : t('Could not change the plan.'));
    }
    try {
      setPlan(readPlan(await request(planUrl(planId))));
    } catch {
      // The poll reads it again.
    }
    setBusy(false);
  };

  useEffect(() => {
    let active = true;
    const load = () => request(planUrl(planId))
      .then((data) => { if (active) setPlan(readPlan(data)); })
      .catch(() => undefined);
    void load();
    const timer = finished ? undefined : window.setInterval(load, POLL_MS);
    return () => {
      active = false;
      window.clearInterval(timer);
    };
  }, [finished, planId, request]);

  const { done, total } = plan ? progressOf(plan) : { done: 0, total: 0 };
  const attention = plan ? attentionOf(plan) : '';
  return (
    <Card size="small" data-testid="plan-chat-card" title={plan?.title ?? t('Plan')} extra={plan && (
      <LariStatusTag status={badgeOf(plan)} labels={PLAN_BADGE_LABELS} toneMap={PLAN_BADGE_TONES} />
    )}>
      <Flex vertical gap="small" align="flex-start">
        {plan && plan.status === 'AwaitingApproval' && (
          <>
            <ol className="lari-plan-chat-tasks">{plan.tasks.map((task) => <li key={task.id}>{task.title}</li>)}</ol>
            <Typography.Text>
              {t('Estimated cost')}: <LariMoney amount={estimatedOf(plan)} currency="USD" />
              {' · '}{t('Cost limit')}: <LariMoney amount={plan.limits?.maxPlanCostUsd ?? 0} currency="USD" />
            </Typography.Text>
            <PlanWriteTools plan={plan} />
          </>
        )}
        {plan && plan.status !== 'AwaitingApproval' && (
          <>
            <Typography.Text>{t('{done} of {total} tasks done', { done, total })}</Typography.Text>
            <Progress percent={total ? Math.round((done / total) * 100) : 0} showInfo={false} aria-label={t('Progress')} />
            {attention && <Typography.Text type="warning">{attention}</Typography.Text>}
          </>
        )}
        {failure && <Typography.Text type="danger">{failure}</Typography.Text>}
        <Flex gap="small" wrap>
          {approvable && <PlanApproveButtons plan={plan!} busy={busy} onApprove={() => void approve()} />}
          {onOpenPlan && (
            <Button type={approvable ? 'default' : 'primary'} onClick={() => onOpenPlan(planId)}>{t('Open the plan')}</Button>
          )}
        </Flex>
      </Flex>
    </Card>
  );
}
